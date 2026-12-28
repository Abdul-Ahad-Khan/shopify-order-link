using System.Net;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using OrderLink.Core;
using OrderLink.Core.Storage;

namespace OrderLink.Functions;

public sealed class ReceiveWebhook(WebhookReceiver receiver)
{
    private const int MaxBytes = 10 * 1024 * 1024;

    // Anonymous, because Shopify can't send a function key. The signature is the check.
    [Function("ReceiveWebhook")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "shopify/webhooks")] HttpRequestData request, CancellationToken stop)
    {
        var body = await ReadAsync(request.Body, stop);
        if (body is null) return request.CreateResponse(HttpStatusCode.RequestEntityTooLarge);

        var status = await receiver.ReceiveAsync(body, new WebhookHeaders(
            Header("X-Shopify-Hmac-Sha256"), Header("X-Shopify-Topic"), Header("X-Shopify-Shop-Domain"), Header("X-Shopify-Webhook-Id")), stop);
        return request.CreateResponse((HttpStatusCode)status);

        string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }

    private static async Task<byte[]?> ReadAsync(Stream body, CancellationToken stop)
    {
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(buffer, stop)) > 0)
        {
            if (copy.Length + read > MaxBytes) return null;
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }
}

public sealed class ProcessEvent(EventProcessor processor)
{
    [Function("ProcessEvent")]
    public Task Run([QueueTrigger(StorageNames.Queue)] WorkItem item, CancellationToken stop) => processor.ProcessAsync(item, stop);
}

public sealed class CatchCrashes(EventProcessor processor)
{
    // Azure Functions moves a message here by itself after five crashes.
    [Function("CatchCrashes")]
    public Task Run([QueueTrigger(StorageNames.PoisonQueue)] WorkItem item, CancellationToken stop) => processor.GiveUpAsync(item, stop);
}

public sealed class DailyCheckFunctions(DailyCheck check, ILogger<DailyCheckFunctions> log)
{
    [Function("DailyCheck")]
    public async Task Run([TimerTrigger("%DailyCheckSchedule%")] TimerInfo timer, CancellationToken stop)
    {
        if (timer.IsPastDue) log.LogWarning("The daily check is running late");
        await check.RunAsync(stop);
    }
}

public sealed class StatusFunctions(ILedger ledger, IWorkQueue queue, IReportStore reports, DailyCheck check, TimeProvider clock)
{
    [Function("Status")]
    public async Task<HttpResponseData> Show(
        [HttpTrigger(AuthorizationLevel.Function, "get", Route = "status")] HttpRequestData request, CancellationToken stop)
    {
        var page = StatusPage.Html(await ledger.ListAsync(stop), await reports.LatestAsync(stop), clock.GetUtcNow(), request.Query["code"]);
        var response = request.CreateResponse(HttpStatusCode.OK);
        response.Headers.Add("Content-Type", "text/html; charset=utf-8");
        response.Headers.Add("Cache-Control", "no-store");
        response.Headers.Add("Referrer-Policy", "no-referrer"); // the address holds the function key
        response.Headers.Add("Content-Security-Policy", "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'");
        await response.WriteStringAsync(page, stop);
        return response;
    }

    [Function("TryAgain")]
    public Task<HttpResponseData> TryAgain(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "status/{key}/try-again")] HttpRequestData request, string key, CancellationToken stop) =>
        ChangeAsync(request, key, async record =>
        {
            // Saved before it is queued, so this can't overwrite the result of a very quick try.
            await ledger.SaveAsync(record with { State = EventState.Retrying, Reason = "Sent again by a person.", UpdatedAt = clock.GetUtcNow(), NextTry = clock.GetUtcNow() }, stop);
            try
            {
                await queue.SendAsync(new WorkItem(record.Key, record.Topic, record.BlobName), null, stop);
            }
            catch
            {
                await ledger.SaveAsync(record, CancellationToken.None);
                throw;
            }
        }, stop);

    [Function("HandledByHand")]
    public Task<HttpResponseData> HandledByHand(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "status/{key}/handled")] HttpRequestData request, string key, CancellationToken stop) =>
        ChangeAsync(request, key, record =>
            ledger.SaveAsync(record with { State = EventState.HandledByHand, UpdatedAt = clock.GetUtcNow(), NextTry = null }, stop), stop);

    [Function("CheckNow")]
    public async Task<HttpResponseData> CheckNow(
        [HttpTrigger(AuthorizationLevel.Function, "post", Route = "daily-check")] HttpRequestData request, CancellationToken stop)
    {
        await check.RunAsync(stop);
        return BackToPage(request);
    }

    private async Task<HttpResponseData> ChangeAsync(HttpRequestData request, string key, Func<EventRecord, Task> change, CancellationToken stop)
    {
        // Only something that is waiting for a person can be changed by one.
        if (await ledger.FindAsync(key, stop) is not { State: EventState.NeedsAttention } record)
            return request.CreateResponse(HttpStatusCode.NotFound);
        await change(record);
        return BackToPage(request);
    }

    private static HttpResponseData BackToPage(HttpRequestData request)
    {
        var response = request.CreateResponse(HttpStatusCode.SeeOther);
        var code = request.Query["code"];
        response.Headers.Add("Location", "/api/status" + (code is null ? "" : "?code=" + Uri.EscapeDataString(code)));
        return response;
    }
}
