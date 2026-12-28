using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace OrderLink.Core.Shopify;

public sealed record OrderSummary(long Id, string Name, string Currency, bool IsTest, bool IsPaid, decimal Total, decimal Refunded);

/// <summary>What the daily check reads from the shop. It never changes anything there.</summary>
public interface IShop
{
    Task<IReadOnlyList<OrderSummary>> OrdersUpdatedBetweenAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken stop);
    Task<bool> OrderExistsAsync(long id, CancellationToken stop);
    Task<ShopOrder> OrderAsync(long id, CancellationToken stop);
    Task<IReadOnlyList<long>> RefundIdsAsync(long orderId, CancellationToken stop);
    Task<ShopRefund> RefundAsync(long id, CancellationToken stop);
}

/// <summary>Reads orders through Shopify's GraphQL Admin API. Amounts are always taken in the shop's own currency.</summary>
public sealed class ShopClient(HttpClient http, LinkSettings settings, ShopTokens tokens, TimeProvider clock) : IShop
{
    private static readonly TimeSpan[] ThrottleWaits = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    public async Task<IReadOnlyList<OrderSummary>> OrdersUpdatedBetweenAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken stop)
    {
        var filter = $"updated_at:>='{from.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}' AND updated_at:<='{to.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}'";
        var found = new List<OrderSummary>();
        await foreach (var page in PagesAsync(ShopQueries.Orders, new() { ["filter"] = filter }, d => d.GetProperty("orders"), stop))
            found.AddRange(Nodes(page).Select(o => new OrderSummary(
                Id(o), o.GetProperty("name").GetString()!, o.GetProperty("currencyCode").GetString()!, o.GetProperty("test").GetBoolean(),
                o.GetProperty("displayFinancialStatus").GetString() is "PAID" or "PARTIALLY_REFUNDED" or "REFUNDED",
                Amount(o, "totalPriceSet"), Amount(o, "totalRefundedSet"))));
        return found;
    }

    public async Task<bool> OrderExistsAsync(long id, CancellationToken stop) =>
        (await AskAsync(ShopQueries.OrderExists, new() { ["id"] = Gid("Order", id) }, stop)).GetProperty("order").ValueKind == JsonValueKind.Object;

    public async Task<ShopOrder> OrderAsync(long id, CancellationToken stop)
    {
        JsonElement order = default;
        var lines = new List<MoneyLine>();
        await foreach (var page in PagesAsync(ShopQueries.Order, new() { ["id"] = Gid("Order", id) },
            d => (order = Present(d, "order", id)).GetProperty("lineItems"), stop))
        {
            var taxesIncluded = order.GetProperty("taxesIncluded").GetBoolean();
            lines.AddRange(Nodes(page).Select(l => WebhookReader.Line(
                l.GetProperty("name").GetString()!, l.GetProperty("sku").GetString(), l.GetProperty("quantity").GetInt32(),
                Amount(l, "originalUnitPriceSet") * l.GetProperty("quantity").GetInt32() - Discounts(l), Taxes(l), taxesIncluded,
                l.GetProperty("isGiftCard").GetBoolean() ? LineKind.GiftCard : LineKind.Goods)));
        }

        lines.AddRange(Nodes(Whole(order, "shippingLines")).Select(s => WebhookReader.Line(
            "Shipping: " + s.GetProperty("title").GetString(), null, 1, Amount(s, "originalPriceSet") - Discounts(s), Taxes(s),
            order.GetProperty("taxesIncluded").GetBoolean(), LineKind.Shipping)));

        return new ShopOrder(id, order.GetProperty("name").GetString()!, order.GetProperty("processedAt").GetDateTimeOffset(),
            order.GetProperty("currencyCode").GetString()!, order.GetProperty("test").GetBoolean(), Amount(order, "totalPriceSet"), lines);
    }

    public async Task<IReadOnlyList<long>> RefundIdsAsync(long orderId, CancellationToken stop) =>
        Present(await AskAsync(ShopQueries.RefundIds, new() { ["id"] = Gid("Order", orderId) }, stop), "order", orderId)
            .GetProperty("refunds").EnumerateArray().Select(Id).ToList();

    public async Task<ShopRefund> RefundAsync(long id, CancellationToken stop)
    {
        var refund = Present(await AskAsync(ShopQueries.Refund, new() { ["id"] = Gid("Refund", id) }, stop), "refund", id);
        var order = refund.GetProperty("order");
        var lines = new List<MoneyLine>();

        lines.AddRange(Nodes(Whole(refund, "refundLineItems")).Select(l => new MoneyLine(
            "Refund: " + l.GetProperty("lineItem").GetProperty("name").GetString(), l.GetProperty("lineItem").GetProperty("sku").GetString(),
            l.GetProperty("quantity").GetInt32(), Amount(l, "subtotalSet"), Amount(l, "totalTaxSet"),
            l.GetProperty("lineItem").GetProperty("isGiftCard").GetBoolean() ? LineKind.GiftCard : LineKind.Goods)));
        lines.AddRange(Nodes(Whole(refund, "refundShippingLines")).Select(l => new MoneyLine(
            "Refund: shipping", null, 1, Amount(l, "subtotalAmountSet"), Amount(l, "taxAmountSet"), LineKind.Shipping)));
        lines.AddRange(Nodes(Whole(refund, "orderAdjustments")).Select(a => new MoneyLine(
            "Refund adjustment", null, 1, -Amount(a, "amountSet"), -Amount(a, "taxAmountSet"), LineKind.Adjustment)));

        var payments = Nodes(Whole(refund, "transactions")).Where(t => t.GetProperty("kind").GetString() == "REFUND").ToList();
        return new ShopRefund(id, Id(order), refund.GetProperty("processedAt").GetDateTimeOffset(),
            order.GetProperty("currencyCode").GetString(), order.GetProperty("test").GetBoolean(),
            payments.Where(t => t.GetProperty("status").GetString() == "SUCCESS").Sum(t => Amount(t, "amountSet")),
            payments.Any(t => t.GetProperty("status").GetString() is "PENDING" or "AWAITING_RESPONSE" or "UNKNOWN"),
            lines.Where(l => l.Net != 0 || l.Tax != 0).ToList());
    }

    private async IAsyncEnumerable<JsonElement> PagesAsync(string query, Dictionary<string, object?> variables,
        Func<JsonElement, JsonElement> list, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken stop)
    {
        while (true)
        {
            var page = list(await AskAsync(query, variables, stop));
            yield return page;
            var info = page.GetProperty("pageInfo");
            if (!info.GetProperty("hasNextPage").GetBoolean()) yield break;
            variables["after"] = info.GetProperty("endCursor").GetString();
        }
    }

    private async Task<JsonElement> AskAsync(string query, Dictionary<string, object?> variables, CancellationToken stop)
    {
        for (var tries = 0; ; tries++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.ShopUri(), $"admin/api/{settings.ShopifyApiVersion}/graphql.json"))
            {
                Content = JsonContent.Create(new { query, variables })
            };
            request.Headers.Add("X-Shopify-Access-Token", await tokens.GetAsync(stop));
            using var response = await http.SendAsync(request, stop);

            var busy = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
            if (!busy)
            {
                response.EnsureSuccessStatusCode();
                var answer = await response.Content.ReadFromJsonAsync<JsonElement>(stop);
                // GraphQL answers 200 even when it refuses, so the errors have to be read from the body.
                if (!answer.TryGetProperty("errors", out var errors)) return answer.GetProperty("data");
                if (!errors.GetRawText().Contains("THROTTLED")) throw new InvalidOperationException($"The shop refused the query: {errors.GetRawText()}");
            }
            if (tries == ThrottleWaits.Length) throw new HttpRequestException("The shop stayed too busy to answer.");
            await Task.Delay(ThrottleWaits[tries], clock, stop);
        }
    }

    private static string Gid(string type, long id) => $"gid://shopify/{type}/{id}";
    private static IEnumerable<JsonElement> Nodes(JsonElement connection) => connection.GetProperty("nodes").EnumerateArray();
    private static long Id(JsonElement node) => long.Parse(node.GetProperty("legacyResourceId").GetString()!, CultureInfo.InvariantCulture);

    private static JsonElement Present(JsonElement data, string name, long id) =>
        data.GetProperty(name) is { ValueKind: JsonValueKind.Object } found ? found : throw new InvalidOperationException($"The shop has no {name} {id}.");

    private static JsonElement Whole(JsonElement parent, string name) =>
        parent.GetProperty(name) is var list && !list.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean()
            ? list : throw new InvalidOperationException($"There are more {name} than the link reads.");

    private static decimal Amount(JsonElement parent, string set) =>
        decimal.Parse(parent.GetProperty(set).GetProperty("shopMoney").GetProperty("amount").GetString()!, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static decimal Taxes(JsonElement line) => line.GetProperty("taxLines").EnumerateArray().Sum(t => Amount(t, "priceSet"));
    private static decimal Discounts(JsonElement line) => line.GetProperty("discountAllocations").EnumerateArray().Sum(d => Amount(d, "allocatedAmountSet"));
}
