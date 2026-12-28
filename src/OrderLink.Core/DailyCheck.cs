using System.Text.Json;
using Microsoft.Extensions.Logging;
using OrderLink.Core.Accounting;
using OrderLink.Core.Shopify;
using OrderLink.Core.Storage;

namespace OrderLink.Core;

/// <summary>
/// Compares the shop with the accounting system. Webhooks can be lost, so anything missing is put on the queue again.
/// Differences in money are only reported, because the link can't know which side is right.
/// </summary>
public sealed class DailyCheck(
    IShop shop, IAccounting accounting, ILedger ledger, IInbox inbox, IWorkQueue queue, IReportStore reports,
    LinkSettings settings, TimeProvider clock, ILogger<DailyCheck> log)
{
    public async Task<CheckReport> RunAsync(CancellationToken stop)
    {
        var now = clock.GetUtcNow();
        var from = now.AddDays(-settings.DailyCheckDays);
        var to = now - settings.DailyCheckGrace;

        var orders = (await shop.OrdersUpdatedBetweenAsync(from, to, stop))
            .Where(o => o.IsPaid && (!o.IsTest || settings.IncludeTestOrders)).ToList();
        var findings = new List<CheckFinding>();
        var matching = 0;

        foreach (var order in orders)
        {
            var problems = findings.Count;
            try
            {
                await CompareAsync(order, findings, stop);
            }
            catch (InvalidOperationException e)
            {
                // One order that can't be read must not stop the check of all the others.
                findings.Add(new CheckFinding($"Order {order.Name}", $"The check couldn't read it: {e.Message}", CheckAction.NeedsAttention));
            }
            if (findings.Count == problems) matching++;
        }

        // The other direction: an invoice for a shop order that the shop doesn't have.
        var known = orders.Select(o => Keys.Reference(Keys.Order(o.Id))).ToHashSet();
        foreach (var invoice in await accounting.InvoicesSinceAsync(DateOnly.FromDateTime(from.UtcDateTime).AddDays(1), stop))
        {
            if (!invoice.Reference.StartsWith(Keys.Reference("order-"), StringComparison.Ordinal) || known.Contains(invoice.Reference)) continue;
            var id = long.Parse(invoice.Reference[Keys.Reference("order-").Length..]);
            if (await shop.OrderExistsAsync(id, stop)) continue;
            findings.Add(new CheckFinding($"Invoice {invoice.Id}", $"There is no order {invoice.Number} in the shop for this invoice.", CheckAction.NeedsAttention));
        }

        var report = new CheckReport(now, from, to, orders.Count, matching, findings);
        await reports.SaveAsync(report, stop);
        log.LogInformation("Daily check: {Matching} of {Checked} orders match, {Findings} findings", matching, orders.Count, findings.Count);
        return report;
    }

    private async Task CompareAsync(OrderSummary order, List<CheckFinding> findings, CancellationToken stop)
    {
        var invoice = await accounting.FindInvoiceAsync(Keys.Reference(Keys.Order(order.Id)), stop);

        if (invoice is null)
            findings.Add(await MissingOrderAsync(order, stop));
        else if (invoice.Total != order.Total || invoice.Currency != order.Currency)
            findings.Add(new CheckFinding($"Order {order.Name}", FormattableString.Invariant(
                $"The shop says {order.Total:0.00} {order.Currency}, the invoice says {invoice.Total:0.00} {invoice.Currency}."), CheckAction.NeedsAttention));

        if (order.Refunded != (invoice?.CreditNotes.Sum(c => c.Total) ?? 0m))
            await CompareRefundsAsync(order, invoice, findings, stop);
    }

    private async Task<CheckFinding> MissingOrderAsync(OrderSummary order, CancellationToken stop)
    {
        var what = $"Order {order.Name}";
        var record = await ledger.FindAsync(Keys.Order(order.Id), stop);
        if (KnownProblem(what, "Paid in the shop but has no invoice.", record) is { } finding) return finding;

        await SendAgainAsync(Keys.Order(order.Id), Topics.OrderFound, await shop.OrderAsync(order.Id, stop), stop);
        return new CheckFinding(what, "Paid in the shop but had no invoice.", CheckAction.SentAgain);
    }

    private async Task CompareRefundsAsync(OrderSummary order, Invoice? invoice, List<CheckFinding> findings, CancellationToken stop)
    {
        var what = $"Refund on {order.Name}";
        var credited = invoice?.CreditNotes.Select(c => c.Reference).ToHashSet() ?? [];
        var found = findings.Count;

        foreach (var id in await shop.RefundIdsAsync(order.Id, stop))
        {
            if (credited.Contains(Keys.Reference(Keys.Refund(id)))) continue;
            var refund = await shop.RefundAsync(id, stop);
            if (refund.MoneyStillMoving || refund.MoneyReturned == 0) continue;

            var problem = FormattableString.Invariant($"{refund.MoneyReturned:0.00} {order.Currency} went back to the customer without a credit note.");
            var record = await ledger.FindAsync(Keys.Refund(id), stop);
            if (KnownProblem(what, problem, record) is { } finding)
            {
                findings.Add(finding);
                continue;
            }
            await SendAgainAsync(Keys.Refund(id), Topics.RefundFound, refund, stop);
            findings.Add(new CheckFinding(what, problem, CheckAction.SentAgain));
        }

        if (findings.Count == found && invoice is not null)
            findings.Add(new CheckFinding(what, FormattableString.Invariant(
                $"The shop refunded {order.Refunded:0.00} {order.Currency}, the credit notes come to {invoice.CreditNotes.Sum(c => c.Total):0.00}."), CheckAction.NeedsAttention));
    }

    private static CheckFinding? KnownProblem(string what, string problem, EventRecord? record) => record?.State switch
    {
        EventState.NeedsAttention or EventState.Retrying => new CheckFinding(what, problem, CheckAction.AlreadyKnown),
        // The ledger says it was sent, yet it isn't there: somebody removed it. Making it again could be wrong.
        EventState.Done => new CheckFinding(what, problem + $" The link made {record.AccountingId}, so it was removed or changed there.", CheckAction.NeedsAttention),
        EventState.HandledByHand => new CheckFinding(what, problem + " It was marked as handled by hand.", CheckAction.AlreadyKnown),
        _ => null
    };

    private async Task SendAgainAsync<T>(string key, string topic, T found, CancellationToken stop)
    {
        var blob = $"{topic.Replace('/', '-')}/{key}-{clock.GetUtcNow():yyyyMMddHHmmss}.json";
        await inbox.SaveAsync(blob, JsonSerializer.SerializeToUtf8Bytes(found, JsonSerializerOptions.Web), stop);
        await queue.SendAsync(new WorkItem(key, topic, blob), null, stop);
    }
}
