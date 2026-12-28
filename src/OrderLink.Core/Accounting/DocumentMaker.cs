namespace OrderLink.Core.Accounting;

/// <summary>Order to invoice and refund to credit note. Nothing is made unless the lines add up to the shop's own total.</summary>
public static class DocumentMaker
{
    public static NewInvoice Invoice(ShopOrder order, LinkSettings settings)
    {
        CheckTotal($"Order {order.Name}", order.Lines, order.Total, order.Currency);
        return new NewInvoice(Keys.Reference(Keys.Order(order.Id)), order.Name, settings.CustomerName,
            DateOnly.FromDateTime(order.Date.UtcDateTime), order.Currency, order.Total, Lines(order.Lines, settings));
    }

    public static NewCreditNote CreditNote(ShopRefund refund, Invoice invoice, LinkSettings settings)
    {
        CheckTotal($"The refund on {invoice.Number}", refund.Lines, refund.MoneyReturned, invoice.Currency);
        return new NewCreditNote(Keys.Reference(Keys.Refund(refund.Id)), invoice.Id,
            DateOnly.FromDateTime(refund.Date.UtcDateTime), invoice.Currency, refund.MoneyReturned, Lines(refund.Lines, settings));
    }

    private static void CheckTotal(string what, IReadOnlyList<MoneyLine> lines, decimal expected, string currency)
    {
        var sum = lines.Sum(l => l.Net + l.Tax);
        if (sum != expected)
            throw new NeedsPersonException(FormattableString.Invariant(
                $"{what} doesn't add up: its lines come to {sum:0.00} {currency} but the shop's total is {expected:0.00}. Import duties, cash rounding or an edited order can cause this."));
    }

    private static List<DocumentLine> Lines(IReadOnlyList<MoneyLine> lines, LinkSettings settings) =>
        lines.Select(l => new DocumentLine(l.Description, l.Sku, l.Quantity, l.Net, l.Tax, settings.AccountFor(l.Kind))).ToList();
}
