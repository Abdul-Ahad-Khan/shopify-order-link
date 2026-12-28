using System.Net;
using System.Text;
using OrderLink.Core.Accounting;

namespace OrderLink.StandIns;

/// <summary>
/// A small accounting system kept in memory. It checks what a real one would check, and it can be told to misbehave.
/// </summary>
public sealed class FakeAccounting
{
    public enum Trouble { None, Down, SavesThenFails }

    private sealed record Stored(string Id, NewInvoice Invoice, List<(string Id, NewCreditNote Note)> Credits);

    private static readonly HashSet<string> KnownAccounts = ["4000", "4010", "4090", "2200"];
    private readonly Lock gate = new();
    private readonly List<Stored> invoices = [];
    private readonly HashSet<string> blockedItems = [];
    private Trouble trouble;
    private int troubleLeft;
    private int refused;

    public void Misbehave(Trouble kind, int times) { lock (gate) { trouble = kind; troubleLeft = times; } }
    public void BlockItem(string code, bool blocked) { lock (gate) { if (blocked) blockedItems.Add(code); else blockedItems.Remove(code); } }
    public bool RemoveInvoice(string reference) { lock (gate) return invoices.RemoveAll(i => i.Invoice.Reference == reference) > 0; }

    public Trouble NextTrouble()
    {
        lock (gate)
        {
            if (troubleLeft <= 0) return Trouble.None;
            troubleLeft--;
            refused++;
            return trouble;
        }
    }

    public List<Invoice> Find(string? reference, DateOnly? since)
    {
        lock (gate)
            return invoices.Where(i => (reference is null || i.Invoice.Reference == reference) && (since is null || i.Invoice.Date >= since))
                .Select(i => new Invoice(i.Id, i.Invoice.Reference, i.Invoice.Number, i.Invoice.Date, i.Invoice.Currency, i.Invoice.Total,
                    i.Credits.Select(c => new CreditNote(c.Id, c.Note.Reference, c.Note.Total)).ToList())).ToList();
    }

    public IResult Add(NewInvoice invoice)
    {
        lock (gate)
        {
            if (invoices.Any(i => i.Invoice.Reference == invoice.Reference)) return Refuse(409, "This reference is already used.");
            if (Mistake(invoice.Lines, invoice.Total) is { } mistake) return Refuse(422, mistake);
            var id = $"INV-{invoices.Count + 1:0000}";
            invoices.Add(new Stored(id, invoice, []));
            return Results.Json(new { id }, statusCode: 201);
        }
    }

    public IResult Add(NewCreditNote note)
    {
        lock (gate)
        {
            if (invoices.SingleOrDefault(i => i.Id == note.InvoiceId) is not { } target) return Refuse(404, "There is no such invoice.");
            if (invoices.SelectMany(i => i.Credits).Any(c => c.Note.Reference == note.Reference)) return Refuse(409, "This reference is already used.");
            if (note.Currency != target.Invoice.Currency) return Refuse(422, "The currency differs from the invoice.");
            if (target.Credits.Sum(c => c.Note.Total) + note.Total > target.Invoice.Total) return Refuse(422, "The credit notes would be more than the invoice.");
            if (Mistake(note.Lines, note.Total) is { } mistake) return Refuse(422, mistake);
            var id = $"CN-{invoices.Sum(i => i.Credits.Count) + 1:0000}";
            target.Credits.Add((id, note));
            return Results.Json(new { id }, statusCode: 201);
        }
    }

    private string? Mistake(IReadOnlyList<DocumentLine> lines, decimal total)
    {
        if (lines.Count == 0) return "There are no lines.";
        if (lines.FirstOrDefault(l => !KnownAccounts.Contains(l.AccountCode)) is { } wrong) return $"There is no account {wrong.AccountCode}.";
        if (lines.FirstOrDefault(l => l.ItemCode is not null && blockedItems.Contains(l.ItemCode)) is { } blocked) return $"Item {blocked.ItemCode} doesn't exist in the accounts.";
        return lines.Sum(l => l.NetAmount + l.TaxAmount) == total ? null : "The lines don't add up to the total.";
    }

    private static IResult Refuse(int status, string message) => Results.Json(new { message }, statusCode: status);

    public string Page()
    {
        var html = new StringBuilder("""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><title>Stand-in accounts</title><style>
            body{font:16px/1.5 system-ui,sans-serif;margin:0;background:#f4f5f7;color:#1d2433}main{max-width:960px;margin:0 auto;padding:32px 20px}
            table{width:100%;border-collapse:collapse;background:#fff;border:1px solid #dde1e8}th,td{text-align:left;padding:10px 12px;border-bottom:1px solid #e8ebf0;vertical-align:top}
            th{font-size:13px;color:#4b5468}.n{text-align:right}</style></head><body><main><h1>Stand-in accounts</h1>
            """);
        lock (gate)
        {
            html.Append($"<p>Invoices: {invoices.Count}. Credit notes: {invoices.Sum(i => i.Credits.Count)}. Calls failed on purpose: {refused}.</p>")
                .Append("<table><tr><th>Document</th><th>Order</th><th>Lines</th><th class=\"n\">Total</th></tr>");
            foreach (var i in Enumerable.Reverse(invoices))
            {
                Row(i.Id, i.Invoice.Number, i.Invoice.Lines, i.Invoice.Total, i.Invoice.Currency);
                foreach (var (id, note) in i.Credits) Row(id, i.Invoice.Number, note.Lines, -note.Total, note.Currency);
            }
        }
        return html.Append("</table></main></body></html>").ToString();

        void Row(string id, string number, IReadOnlyList<DocumentLine> lines, decimal total, string currency) =>
            html.Append($"<tr><td>{id}</td><td>{WebUtility.HtmlEncode(number)}</td><td>")
                .AppendJoin("<br>", lines.Select(l => WebUtility.HtmlEncode(FormattableString.Invariant($"{l.Quantity} x {l.Description}: {l.NetAmount:0.00} + {l.TaxAmount:0.00} tax ({l.AccountCode})"))))
                .Append(FormattableString.Invariant($"</td><td class=\"n\">{total:0.00} {currency}</td></tr>"));
    }
}
