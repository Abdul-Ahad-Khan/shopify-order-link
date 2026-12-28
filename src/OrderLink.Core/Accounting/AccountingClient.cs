using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OrderLink.Core.Accounting;

public sealed record DocumentLine(string Description, string? ItemCode, int Quantity, decimal NetAmount, decimal TaxAmount, string AccountCode);

public sealed record NewInvoice(string Reference, string Number, string Customer, DateOnly Date, string Currency,
    decimal Total, IReadOnlyList<DocumentLine> Lines);

public sealed record NewCreditNote(string Reference, string InvoiceId, DateOnly Date, string Currency,
    decimal Total, IReadOnlyList<DocumentLine> Lines);

public sealed record Invoice(string Id, string Reference, string Number, DateOnly Date, string Currency, decimal Total,
    IReadOnlyList<CreditNote> CreditNotes);

public sealed record CreditNote(string Id, string Reference, decimal Total);

/// <summary>What the link needs from an accounting system. Write one of these per system.</summary>
public interface IAccounting
{
    Task<Invoice?> FindInvoiceAsync(string reference, CancellationToken stop);
    Task<string> CreateInvoiceAsync(NewInvoice invoice, CancellationToken stop);
    Task<string> CreateCreditNoteAsync(NewCreditNote note, CancellationToken stop);
    Task<IReadOnlyList<Invoice>> InvoicesSinceAsync(DateOnly date, CancellationToken stop);
}

/// <summary>Talks to the stand-in accounting system in this repository.</summary>
public sealed class AccountingClient(HttpClient http) : IAccounting
{
    private sealed record Created(string Id);
    private sealed record Problem(string Message);

    public async Task<Invoice?> FindInvoiceAsync(string reference, CancellationToken stop) =>
        (await SendAsync<List<Invoice>>(HttpMethod.Get, $"api/invoices?reference={Uri.EscapeDataString(reference)}", null, stop)).SingleOrDefault();

    public async Task<IReadOnlyList<Invoice>> InvoicesSinceAsync(DateOnly date, CancellationToken stop) =>
        await SendAsync<List<Invoice>>(HttpMethod.Get, $"api/invoices?since={date:yyyy-MM-dd}", null, stop);

    public async Task<string> CreateInvoiceAsync(NewInvoice invoice, CancellationToken stop) =>
        (await SendAsync<Created>(HttpMethod.Post, "api/invoices", invoice, stop)).Id;

    public async Task<string> CreateCreditNoteAsync(NewCreditNote note, CancellationToken stop) =>
        (await SendAsync<Created>(HttpMethod.Post, "api/credit-notes", note, stop)).Id;

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken stop)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType());

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, stop);
        }
        catch (HttpRequestException e)
        {
            throw new TryAgainLaterException("The accounting system could not be reached.", inner: e);
        }
        catch (OperationCanceledException e) when (!stop.IsCancellationRequested)
        {
            throw new TryAgainLaterException("The accounting system took too long to answer.", inner: e);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return await response.Content.ReadFromJsonAsync<T>(stop) ?? throw new TryAgainLaterException("The accounting system sent an empty answer.");

            var code = (int)response.StatusCode;
            // A 409 means the reference is already there. The next try finds that document and stops.
            if (code >= 500 || response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict)
                throw new TryAgainLaterException($"The accounting system answered {code}.", RetryAfter(response));
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new TryAgainLaterException($"The accounting system refused the link's key ({code}). Check the key in the settings.");

            throw new NeedsPersonException($"The accounting system refused it ({code}): {await ReasonAsync(response, stop)}");
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);

    private static async Task<string> ReasonAsync(HttpResponseMessage response, CancellationToken stop)
    {
        var text = await response.Content.ReadAsStringAsync(stop);
        try { text = JsonSerializer.Deserialize<Problem>(text, JsonSerializerOptions.Web)?.Message ?? text; }
        catch (JsonException) { }
        return text.Length > 300 ? text[..300] : text;
    }
}
