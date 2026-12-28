using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OrderLink.Tests;

/// <summary>
/// The real thing: the Azure Functions host, the storage emulator and the stand-ins, all running from docker compose.
/// Each test makes its own orders, so they can run against a link that has been used before.
/// </summary>
public sealed class EndToEndTests
{
    private const string Setting = "ORDERLINK_URL";
    private const string Key = "demo-key-for-this-computer-only";
    private static readonly HttpClient Link = new(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(Environment.GetEnvironmentVariable(Setting) ?? "http://localhost:7071") };
    private static readonly HttpClient StandIns = new() { BaseAddress = new Uri(Environment.GetEnvironmentVariable("STANDINS_URL") ?? "http://localhost:5080") };

    static EndToEndTests() => StandIns.DefaultRequestHeaders.Add("X-Api-Key", "demo-accounting-key");

    private sealed record Sent(long Id, string? Name, int[] Answers);
    private sealed record Credit(string Id, decimal Total);
    private sealed record Doc(string Id, decimal Total, Credit[] CreditNotes);

    private static async Task<Sent> OrderAsync(object order, string query = "") =>
        (await (await StandIns.PostAsJsonAsync("/demo/orders" + query, order)).Content.ReadFromJsonAsync<Sent>())!;

    private static async Task<Doc[]> InvoicesAsync(long orderId) =>
        (await StandIns.GetFromJsonAsync<Doc[]>($"/accounting/api/invoices?reference=shopify-order-{orderId}"))!;

    private static Task<string> PageAsync() => Link.GetStringAsync("/api/status?code=" + Key);

    private static async Task UntilAsync(string what, Func<Task<bool>> happened)
    {
        var timer = Stopwatch.StartNew();
        while (!await happened())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(60), $"Waited a minute, but {what} didn't happen.");
            await Task.Delay(300);
        }
    }

    [FactWhen(Setting)]
    public async Task Ten_copies_of_one_order_make_one_invoice()
    {
        var order = await OrderAsync(new { kind = "basket" }, "?copies=10");
        Assert.All(order.Answers, a => Assert.Equal(200, a));
        await UntilAsync("the invoice", async () => (await InvoicesAsync(order.Id)).Length > 0);
        await Task.Delay(TimeSpan.FromSeconds(4)); // time enough for a second one, if there were going to be one
        Assert.Equal(72.00m, Assert.Single(await InvoicesAsync(order.Id)).Total);
    }

    [FactWhen(Setting)]
    public async Task Trouble_in_the_accounts_is_retried_and_leaves_one_invoice()
    {
        await StandIns.PostAsync("/demo/accounting/trouble?kind=Down&times=1", null);
        var first = await OrderAsync(new { });
        await UntilAsync("the first invoice", async () => (await InvoicesAsync(first.Id)).Length > 0);

        await StandIns.PostAsync("/demo/accounting/trouble?kind=SavesThenFails&times=1", null);
        var second = await OrderAsync(new { });
        await UntilAsync("the second order to be marked as done", async () => (await PageAsync()).Contains($"Order {second.Name}</td><td><span class=\"good\">"));
        Assert.Single(await InvoicesAsync(first.Id));
        Assert.Single(await InvoicesAsync(second.Id));
    }

    [FactWhen(Setting)]
    public async Task A_refused_order_shows_on_the_page_and_goes_in_after_Try_again()
    {
        var item = "NEW-" + Random.Shared.Next(1000, 9999);
        await StandIns.PostAsync($"/demo/accounting/items/{item}?blocked=true", null);
        var order = await OrderAsync(new { sku = item });
        await UntilAsync("the problem on the page", async () => (await PageAsync()).Contains($"Item {item} doesn&#39;t exist"));
        Assert.Empty(await InvoicesAsync(order.Id));

        await StandIns.PostAsync($"/demo/accounting/items/{item}?blocked=false", null);
        var answer = await Link.PostAsync($"/api/status/order-{order.Id}/try-again?code={Key}", null);
        Assert.Equal(HttpStatusCode.SeeOther, answer.StatusCode);
        await UntilAsync("the invoice", async () => (await InvoicesAsync(order.Id)).Length > 0);
    }

    [FactWhen(Setting)]
    public async Task A_refund_becomes_a_credit_note()
    {
        var order = await OrderAsync(new { kind = "basket" });
        await StandIns.PostAsJsonAsync($"/demo/orders/{order.Id}/refunds?copies=3", new { quantity = 1, shipping = true });
        await UntilAsync("the credit note", async () => (await InvoicesAsync(order.Id)) is [{ CreditNotes.Length: > 0 }]);
        Assert.Equal(33.00m, Assert.Single((await InvoicesAsync(order.Id))[0].CreditNotes).Total);
    }

    [FactWhen(Setting)]
    public async Task The_check_finds_an_order_whose_webhook_was_lost()
    {
        var order = await OrderAsync(new { }, "?lost=true");
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.Empty(await InvoicesAsync(order.Id));
        Assert.Equal(HttpStatusCode.SeeOther, (await Link.PostAsync("/api/daily-check?code=" + Key, null)).StatusCode);
        await UntilAsync("the invoice", async () => (await InvoicesAsync(order.Id)).Length > 0);
    }

    [FactWhen(Setting)]
    public async Task A_forged_webhook_is_refused()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/shopify/webhooks") { Content = JsonContent.Create(new { id = 1 }) };
        request.Headers.Add("X-Shopify-Topic", "orders/paid");
        request.Headers.Add("X-Shopify-Hmac-Sha256", Convert.ToBase64String(new byte[32]));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Link.SendAsync(request)).StatusCode);
    }

    [FactWhen(Setting)]
    public async Task The_page_and_its_buttons_need_the_key()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Link.GetAsync("/api/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Link.PostAsync("/api/daily-check", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Link.PostAsync("/api/status/order-1/handled", null)).StatusCode);
    }

    [FactWhen(Setting, "AZURITE_CONNECTION")]
    public async Task A_message_that_crashes_the_function_ends_on_the_page()
    {
        // Straight onto the poison queue, where Azure Functions puts a message after five crashes.
        var id = Random.Shared.NextInt64(1, 1_000_000);
        var queue = new Azure.Storage.Queues.QueueClient(Environment.GetEnvironmentVariable("AZURITE_CONNECTION"), Core.Storage.StorageNames.PoisonQueue,
            new Azure.Storage.Queues.QueueClientOptions { MessageEncoding = Azure.Storage.Queues.QueueMessageEncoding.Base64 });
        await queue.CreateIfNotExistsAsync();
        await queue.SendMessageAsync(JsonSerializer.Serialize(new Core.WorkItem($"order-{id}", "orders/paid", "missing.json")));
        await UntilAsync("the crash on the page", async () => (await PageAsync()).Contains($"order-{id}"));
    }
}
