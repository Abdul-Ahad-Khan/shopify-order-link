using System.Globalization;
using System.Text.Json;

namespace OrderLink.Core.Shopify;

/// <summary>Turns the JSON of the orders/paid and refunds/create webhooks into the link's own records.</summary>
public static class WebhookReader
{
    public static ShopOrder ReadOrder(byte[] json) => Read(json, root =>
    {
        var taxesIncluded = root.TryGetProperty("taxes_included", out var t) && t.ValueKind == JsonValueKind.True;
        var lines = new List<MoneyLine>();

        foreach (var item in Items(root, "line_items"))
        {
            var quantity = item.GetProperty("quantity").GetInt32();
            var gross = Money(item, "price") * quantity - Discounts(item);
            var isGiftCard = item.TryGetProperty("gift_card", out var g) && g.ValueKind == JsonValueKind.True;
            lines.Add(Line(Text(item, "name") ?? Text(item, "title") ?? "Item", Text(item, "sku"), quantity,
                gross, Taxes(item), taxesIncluded, isGiftCard ? LineKind.GiftCard : LineKind.Goods));
        }

        foreach (var shipping in Items(root, "shipping_lines"))
        {
            if (shipping.TryGetProperty("is_removed", out var removed) && removed.ValueKind == JsonValueKind.True) continue;
            lines.Add(Line("Shipping: " + (Text(shipping, "title") ?? "standard"), null, 1,
                Money(shipping, "price") - Discounts(shipping), Taxes(shipping), taxesIncluded, LineKind.Shipping));
        }

        return new ShopOrder(
            root.GetProperty("id").GetInt64(),
            Text(root, "name") ?? throw new FormatException("The order has no name."),
            Date(root, "processed_at") ?? Date(root, "created_at") ?? throw new FormatException("The order has no date."),
            Text(root, "currency") ?? throw new FormatException("The order has no currency."),
            root.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.True,
            Money(root, "total_price"),
            lines);
    });

    public static ShopRefund ReadRefund(byte[] json) => Read(json, root =>
    {
        var lines = new List<MoneyLine>();

        foreach (var item in Items(root, "refund_line_items"))
        {
            item.TryGetProperty("line_item", out var original);
            var known = original.ValueKind == JsonValueKind.Object;
            var isGiftCard = known && original.TryGetProperty("gift_card", out var g) && g.ValueKind == JsonValueKind.True;
            var name = known ? Text(original, "name") ?? Text(original, "title") : null;
            lines.Add(new MoneyLine("Refund: " + (name ?? "item"), known ? Text(original, "sku") : null,
                item.GetProperty("quantity").GetInt32(), Money(item, "subtotal"), Money(item, "total_tax"),
                isGiftCard ? LineKind.GiftCard : LineKind.Goods));
        }

        // Shopify moved refunded shipping from order_adjustments to refund_shipping_lines in version 2024-10,
        // but its documented example still shows both. Counting both would refund the shipping twice.
        var shipping = Items(root, "refund_shipping_lines").ToList();
        foreach (var line in shipping)
            lines.Add(new MoneyLine("Refund: shipping", null, 1,
                SetMoney(line, "subtotal_amount_set"), SetMoney(line, "tax_amount_set"), LineKind.Shipping));

        foreach (var adjustment in Items(root, "order_adjustments"))
        {
            var isShipping = Text(adjustment, "kind") == "shipping_refund";
            if (isShipping && shipping.Count > 0) continue;

            // Adjustments are signed the other way round: -5.00 means 5.00 more went back to the customer.
            lines.Add(new MoneyLine(isShipping ? "Refund: shipping" : "Refund adjustment", null, 1,
                -(OptionalSetMoney(adjustment, "amount_set") ?? Money(adjustment, "amount")),
                -(OptionalSetMoney(adjustment, "tax_amount_set") ?? Money(adjustment, "tax_amount")),
                isShipping ? LineKind.Shipping : LineKind.Adjustment));
        }

        var payments = Items(root, "transactions").Where(x => Text(x, "kind") == "refund").ToList();
        var returned = payments.Where(x => Text(x, "status") == "success").ToList();
        var currencies = returned.Select(x => Text(x, "currency")).Distinct().ToList();

        return new ShopRefund(
            root.GetProperty("id").GetInt64(),
            root.GetProperty("order_id").GetInt64(),
            Date(root, "processed_at") ?? Date(root, "created_at") ?? throw new FormatException("The refund has no date."),
            currencies.Count == 1 ? currencies[0] : null,
            payments.Count > 0 && payments.All(x => x.TryGetProperty("test", out var test) && test.ValueKind == JsonValueKind.True),
            returned.Sum(x => Money(x, "amount")),
            payments.Any(x => Text(x, "status") is "pending" or "awaiting_response" or "unknown"),
            lines.Where(l => l.Net != 0 || l.Tax != 0).ToList());
    });

    private static T Read<T>(byte[] json, Func<JsonElement, T> read)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return read(document.RootElement);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            throw new NeedsPersonException($"The shop's message could not be read: {e.Message}");
        }
    }

    internal static MoneyLine Line(string name, string? sku, int quantity, decimal amount, decimal tax, bool taxesIncluded, LineKind kind) =>
        new(name, string.IsNullOrWhiteSpace(sku) ? null : sku, quantity, taxesIncluded ? amount - tax : amount, tax, kind);

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static decimal Discounts(JsonElement line) => Items(line, "discount_allocations").Sum(x => Money(x, "amount"));
    private static decimal Taxes(JsonElement line) => Items(line, "tax_lines").Sum(x => Money(x, "price"));

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? Date(JsonElement parent, string name) =>
        Text(parent, name) is { } text ? DateTimeOffset.Parse(text, CultureInfo.InvariantCulture) : null;

    // Shopify sends most amounts as text ("19.99") but the ones on refund lines as numbers (19.99).
    private static decimal Money(JsonElement parent, string name)
    {
        var value = parent.GetProperty(name);
        return value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : decimal.Parse(value.GetString() ?? throw new FormatException($"{name} is empty."), NumberStyles.Number, CultureInfo.InvariantCulture);
    }

    private static decimal SetMoney(JsonElement parent, string name) => OptionalSetMoney(parent, name) ?? 0m;

    private static decimal? OptionalSetMoney(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var set) && set.ValueKind == JsonValueKind.Object ? Money(set.GetProperty("shop_money"), "amount") : null;
}
