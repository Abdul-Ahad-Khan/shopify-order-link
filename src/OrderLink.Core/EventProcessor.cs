using System.Text.Json;
using Microsoft.Extensions.Logging;
using OrderLink.Core.Accounting;
using OrderLink.Core.Shopify;
using OrderLink.Core.Storage;

namespace OrderLink.Core;

/// <summary>Takes one event off the queue and puts it into the accounting system, exactly once.</summary>
public sealed class EventProcessor(
    IInbox inbox, ILedger ledger, IWorkQueue queue, IAccounting accounting,
    LinkSettings settings, TimeProvider clock, ILogger<EventProcessor> log)
{
    private sealed record Outcome(EventState State, string Title, string? AccountingId = null, string? Reason = null);

    public async Task ProcessAsync(WorkItem item, CancellationToken stop)
    {
        var before = await ledger.FindAsync(item.Key, stop);
        if (before is { IsClosed: true })
        {
            log.LogInformation("{Key} is already dealt with, so this copy is ignored", item.Key);
            return;
        }

        var attempt = item.Attempt + 1;
        var title = before?.Title ?? item.Key;
        try
        {
            var outcome = await HandleAsync(item, name => title = name, stop);
            await SaveAsync(item, outcome.State, outcome.Title, attempt, outcome.Reason, outcome.AccountingId, null, stop);
            log.LogInformation("{Key}: {State} on try {Attempt}", item.Key, outcome.State, attempt);
        }
        catch (NeedsPersonException e)
        {
            await SaveAsync(item, EventState.NeedsAttention, title, attempt, e.Message, null, null, stop);
            log.LogWarning("{Key} needs a person: {Reason}", item.Key, e.Message);
        }
        catch (TryAgainLaterException e)
        {
            var delays = settings.Delays();
            if (item.Attempt >= delays.Count)
            {
                await SaveAsync(item, EventState.NeedsAttention, title, attempt, $"Gave up after {attempt} tries. {e.Message}", null, null, stop);
                log.LogWarning("{Key} needs a person after {Attempt} tries: {Reason}", item.Key, attempt, e.Message);
                return;
            }

            var delay = delays[item.Attempt];
            if (e.RetryAfter is { } asked && asked > delay) delay = asked < TimeSpan.FromDays(1) ? asked : TimeSpan.FromDays(1);
            await SaveAsync(item, EventState.Retrying, title, attempt, e.Message, null, clock.GetUtcNow() + delay, stop);
            await queue.SendAsync(item with { Attempt = attempt }, delay, stop);
            log.LogInformation("{Key} failed on try {Attempt}, next try in {Delay}: {Reason}", item.Key, attempt, delay, e.Message);
        }
    }

    /// <summary>For messages that crashed the function itself several times and landed on the poison queue.</summary>
    public async Task GiveUpAsync(WorkItem item, CancellationToken stop)
    {
        var before = await ledger.FindAsync(item.Key, stop);
        await SaveAsync(item, EventState.NeedsAttention, before?.Title ?? item.Key, item.Attempt + 1,
            "The link hit an unexpected error several times. The details are in the function's log.", null, null, stop);
    }

    private async Task<Outcome> HandleAsync(WorkItem item, Action<string> named, CancellationToken stop)
    {
        var body = await inbox.ReadAsync(item.BlobName, stop);
        switch (item.Topic)
        {
            case Topics.OrderPaid:
            case Topics.OrderFound:
                var order = item.Topic == Topics.OrderPaid ? WebhookReader.ReadOrder(body) : Stored<ShopOrder>(body);
                named($"Order {order.Name}");
                return await InvoiceAsync(order, stop);

            case Topics.RefundCreated:
            case Topics.RefundFound:
                var refund = item.Topic == Topics.RefundCreated ? WebhookReader.ReadRefund(body) : Stored<ShopRefund>(body);
                named($"Refund {refund.Id}");
                return await CreditAsync(refund, named, stop);

            default:
                throw new NeedsPersonException($"The link doesn't know what to do with '{item.Topic}'.");
        }
    }

    private async Task<Outcome> InvoiceAsync(ShopOrder order, CancellationToken stop)
    {
        var title = $"Order {order.Name}";
        if (order.IsTest && !settings.IncludeTestOrders)
            return new Outcome(EventState.Skipped, title, Reason: "Test order.");

        var invoice = DocumentMaker.Invoice(order, settings);

        // Look first. An earlier try may have made the invoice and then lost the answer.
        var existing = await accounting.FindInvoiceAsync(invoice.Reference, stop);
        if (existing is not null) return new Outcome(EventState.Done, title, existing.Id);

        return new Outcome(EventState.Done, title, await accounting.CreateInvoiceAsync(invoice, stop));
    }

    private async Task<Outcome> CreditAsync(ShopRefund refund, Action<string> named, CancellationToken stop)
    {
        var title = $"Refund {refund.Id}";
        if (refund.IsTest && !settings.IncludeTestOrders)
            return new Outcome(EventState.Skipped, title, Reason: "Test refund.");
        if (refund.MoneyStillMoving)
            return new Outcome(EventState.LeftForDailyCheck, title, Reason: "The money hasn't reached the customer yet.");
        if (refund.MoneyReturned == 0)
            return new Outcome(EventState.Skipped, title, Reason: "No money went back to the customer.");

        // A refund can overtake its own order, so a missing invoice is worth waiting for.
        var invoice = await accounting.FindInvoiceAsync(Keys.Reference(Keys.Order(refund.OrderId)), stop)
            ?? throw new TryAgainLaterException($"There is no invoice yet for shop order {refund.OrderId}.");
        title = $"Refund on {invoice.Number}";
        named(title);

        var reference = Keys.Reference(Keys.Refund(refund.Id));
        if (invoice.CreditNotes.FirstOrDefault(c => c.Reference == reference) is { } existing)
            return new Outcome(EventState.Done, title, existing.Id);

        // A webhook can give the refund in the customer's currency. The daily check reads it in the shop's own.
        if (refund.Currency != invoice.Currency)
            return new Outcome(EventState.LeftForDailyCheck, title, Reason: $"Refunded in {refund.Currency ?? "more than one currency"}, invoiced in {invoice.Currency}.");

        return new Outcome(EventState.Done, title,
            await accounting.CreateCreditNoteAsync(DocumentMaker.CreditNote(refund, invoice, settings), stop));
    }

    private static T Stored<T>(byte[] body) =>
        JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web) ?? throw new NeedsPersonException("The stored copy is empty.");

    private Task SaveAsync(WorkItem item, EventState state, string title, int attempts, string? reason, string? accountingId, DateTimeOffset? nextTry, CancellationToken stop) =>
        ledger.SaveAsync(new EventRecord(item.Key, item.Topic, item.BlobName, title, state, attempts, reason, accountingId, clock.GetUtcNow(), nextTry), stop);
}
