using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OrderLink.StandIns;

public sealed record NewOrder(string Kind = "simple", decimal Price = 25.00m, string Sku = "MUG-01");
public sealed record NewRefund(int Quantity = 1, bool Shipping = false, string Status = "success", decimal KeptBack = 0m);

/// <summary>
/// A made-up shop kept in memory. It writes webhooks in the shape Shopify documents for version 2026-10, and
/// answers the link's GraphQL queries. It is not a GraphQL server: it looks at the query's name and returns that shape.
/// </summary>
public sealed class FakeShop(TimeProvider clock)
{
    private const string Currency = "EUR";
    private readonly Lock gate = new();
    private readonly SortedDictionary<long, (JsonObject Json, DateTimeOffset Updated, List<JsonObject> Refunds)> orders = [];
    private long nextOrder = 5_000_000_001;
    private long nextId = 7_000_000_001;
    private int nextNumber = 1001;

    /// <summary>simple: one line. basket: two lines, a discount and shipping, with tax inside the prices.
    /// giftcard: a gift card. test: a test order. wrong: has import duties the lines don't show.</summary>
    public (long Id, JsonObject Json) AddOrder(NewOrder wanted)
    {
        lock (gate)
        {
            var items = new JsonArray();
            var shipping = new JsonArray();
            var taxesIncluded = wanted.Kind == "basket";
            decimal total;

            if (taxesIncluded)
            {
                // Prices include 20% tax: 60.00 - 6.00 discount = 54.00, of which 9.00 is tax.
                items.Add(Item("Coffee mug", "MUG-01", 2, 30.00m, 9.00m, discount: 6.00m));
                items.Add(Item("Tea towel", "TOWEL-01", 1, 12.00m, 2.00m));
                shipping.Add(new JsonObject
                {
                    ["id"] = nextId++,
                    ["title"] = "Standard",
                    ["price"] = Text(6.00m),
                    ["discounted_price"] = Text(6.00m),
                    ["is_removed"] = false,
                    ["discount_allocations"] = new JsonArray(),
                    ["tax_lines"] = new JsonArray(Tax(1.00m))
                });
                total = 72.00m;
            }
            else if (wanted.Kind == "giftcard")
            {
                items.Add(Item("Gift card", null, 1, wanted.Price, 0m, giftCard: true));
                total = wanted.Price;
            }
            else
            {
                var tax = Math.Round(wanted.Price * 0.20m, 2);
                items.Add(Item("Coffee mug", wanted.Sku, 1, wanted.Price, tax));
                total = wanted.Price + tax + (wanted.Kind == "wrong" ? 8.00m : 0m);
            }

            var id = nextOrder++;
            var now = clock.GetUtcNow();
            var order = new JsonObject
            {
                ["id"] = id,
                ["admin_graphql_api_id"] = $"gid://shopify/Order/{id}",
                ["name"] = $"#{nextNumber++}",
                ["created_at"] = Date(now),
                ["processed_at"] = Date(now),
                ["updated_at"] = Date(now),
                ["currency"] = Currency,
                ["presentment_currency"] = Currency,
                ["financial_status"] = "paid",
                ["taxes_included"] = taxesIncluded,
                ["test"] = wanted.Kind == "test",
                ["total_price"] = Text(total),
                ["customer"] = new JsonObject { ["first_name"] = "Sample", ["last_name"] = "Customer", ["email"] = "sample.customer@example.com" },
                ["line_items"] = items,
                ["shipping_lines"] = shipping,
                ["refunds"] = new JsonArray()
            };
            orders[id] = (order, now, []);
            return (id, order);
        }
    }

    public (long Id, JsonObject Json)? AddRefund(long orderId, NewRefund wanted)
    {
        lock (gate)
        {
            if (!orders.TryGetValue(orderId, out var order)) return null;
            var item = order.Json["line_items"]![0]!.AsObject();
            var quantity = item["quantity"]!.GetValue<int>();
            var tax = Sum(item["tax_lines"], "price") / quantity * wanted.Quantity;
            var gross = (Amount(item["price"]) * quantity - Sum(item["discount_allocations"], "amount")) / quantity * wanted.Quantity;
            var net = order.Json["taxes_included"]!.GetValue<bool>() ? gross - tax : gross;
            var money = net + tax - wanted.KeptBack;

            var refundShipping = new JsonArray();
            var adjustments = new JsonArray();
            if (wanted.Shipping && order.Json["shipping_lines"]!.AsArray().FirstOrDefault() is { } line)
            {
                refundShipping.Add(new JsonObject { ["id"] = nextId++, ["shipping_line_id"] = line["id"]!.GetValue<long>(), ["subtotal_amount_set"] = Set(5.00m), ["tax_amount_set"] = Set(1.00m) });
                // Shopify's documented example shows the same shipping here as well, so the stand-in does too.
                adjustments.Add(new JsonObject { ["id"] = nextId++, ["amount"] = "-5.00", ["tax_amount"] = "-1.00", ["kind"] = "shipping_refund", ["reason"] = "Shipping refund", ["amount_set"] = Set(-5.00m), ["tax_amount_set"] = Set(-1.00m) });
                money += 6.00m;
            }
            if (wanted.KeptBack != 0)
                adjustments.Add(new JsonObject { ["id"] = nextId++, ["amount"] = Text(wanted.KeptBack), ["tax_amount"] = "0.00", ["kind"] = "refund_discrepancy", ["reason"] = "Refund discrepancy", ["amount_set"] = Set(wanted.KeptBack), ["tax_amount_set"] = Set(0m) });

            var now = clock.GetUtcNow();
            var id = nextId++;
            var refund = new JsonObject
            {
                ["id"] = id,
                ["order_id"] = orderId,
                ["created_at"] = Date(now),
                ["processed_at"] = Date(now),
                ["note"] = "Arrived broken",
                ["refund_line_items"] = new JsonArray(new JsonObject
                {
                    ["id"] = nextId++,
                    ["quantity"] = wanted.Quantity,
                    ["line_item_id"] = item["id"]!.GetValue<long>(),
                    ["restock_type"] = "return",
                    ["subtotal"] = net,
                    ["total_tax"] = tax,
                    ["subtotal_set"] = Set(net),
                    ["total_tax_set"] = Set(tax),
                    ["line_item"] = item.DeepClone()
                }),
                ["refund_shipping_lines"] = refundShipping,
                ["order_adjustments"] = adjustments,
                ["transactions"] = new JsonArray(new JsonObject
                {
                    ["id"] = nextId++,
                    ["order_id"] = orderId,
                    ["kind"] = "refund",
                    ["status"] = wanted.Status,
                    ["amount"] = Text(money),
                    ["currency"] = Currency,
                    ["test"] = order.Json["test"]!.GetValue<bool>()
                })
            };
            order.Refunds.Add(refund);
            orders[orderId] = order with { Updated = now };
            return (id, refund);
        }
    }

    /// <summary>The bank confirms a refund that was still pending.</summary>
    public bool SettleRefunds(long orderId)
    {
        lock (gate)
        {
            if (!orders.TryGetValue(orderId, out var order)) return false;
            foreach (var refund in order.Refunds) refund["transactions"]![0]!["status"] = "success";
            orders[orderId] = order with { Updated = clock.GetUtcNow() };
            return true;
        }
    }

    public JsonNode Answer(string query, JsonElement variables)
    {
        lock (gate)
        {
            if (query.StartsWith("query Orders(", StringComparison.Ordinal)) return OrderPage(variables);
            var id = long.Parse(variables.GetProperty("id").GetString()!.Split('/')[^1], CultureInfo.InvariantCulture);
            if (query.StartsWith("query Refund(", StringComparison.Ordinal))
            {
                var found = orders.Values.SelectMany(o => o.Refunds.Select(r => (Order: o.Json, Refund: r))).FirstOrDefault(x => x.Refund["id"]!.GetValue<long>() == id);
                return new JsonObject { ["refund"] = found.Refund is null ? null : RefundNode(found.Order, found.Refund) };
            }
            if (!orders.TryGetValue(id, out var order)) return new JsonObject { ["order"] = null };
            if (query.StartsWith("query RefundIds(", StringComparison.Ordinal))
                return new JsonObject { ["order"] = new JsonObject { ["refunds"] = Array(order.Refunds.Select(r => new JsonObject { ["legacyResourceId"] = r["id"]!.ToString() })) } };
            if (query.StartsWith("query OrderExists(", StringComparison.Ordinal))
                return new JsonObject { ["order"] = new JsonObject { ["legacyResourceId"] = id.ToString(CultureInfo.InvariantCulture) } };
            return new JsonObject { ["order"] = OrderNode(order.Json) };
        }
    }

    private JsonObject OrderPage(JsonElement variables)
    {
        // Two at a time, so that reading page after page is really used.
        const int pageSize = 2;
        var times = variables.GetProperty("filter").GetString()!.Split('\'').Where(p => p.StartsWith("20", StringComparison.Ordinal))
            .Select(p => DateTimeOffset.Parse(p, CultureInfo.InvariantCulture)).ToList();
        var after = variables.TryGetProperty("after", out var a) && a.ValueKind == JsonValueKind.String ? long.Parse(a.GetString()!, CultureInfo.InvariantCulture) : 0;
        var rest = orders.Where(o => o.Key > after && o.Value.Updated >= times[0] && o.Value.Updated < times[1].AddSeconds(1)).ToList();
        var page = rest.Take(pageSize).ToList();
        return new JsonObject
        {
            ["orders"] = new JsonObject
            {
                ["pageInfo"] = new JsonObject { ["hasNextPage"] = rest.Count > pageSize, ["endCursor"] = page.Count > 0 ? page[^1].Key.ToString(CultureInfo.InvariantCulture) : null },
                ["nodes"] = Array(page.Select(o =>
                {
                    var refunded = o.Value.Refunds.SelectMany(r => r["transactions"]!.AsArray()).Where(t => t!["status"]!.GetValue<string>() == "success").Sum(t => Amount(t!["amount"]));
                    var total = Amount(o.Value.Json["total_price"]);
                    return new JsonObject
                    {
                        ["legacyResourceId"] = o.Key.ToString(CultureInfo.InvariantCulture),
                        ["name"] = o.Value.Json["name"]!.GetValue<string>(),
                        ["currencyCode"] = Currency,
                        ["test"] = o.Value.Json["test"]!.GetValue<bool>(),
                        ["displayFinancialStatus"] = refunded == 0 ? "PAID" : refunded == total ? "REFUNDED" : "PARTIALLY_REFUNDED",
                        ["totalPriceSet"] = Bag(total),
                        ["totalRefundedSet"] = Bag(refunded)
                    };
                }))
            }
        };
    }

    private static JsonObject OrderNode(JsonObject o) => new()
    {
        ["name"] = o["name"]!.GetValue<string>(),
        ["processedAt"] = o["processed_at"]!.GetValue<string>(),
        ["currencyCode"] = Currency,
        ["test"] = o["test"]!.GetValue<bool>(),
        ["taxesIncluded"] = o["taxes_included"]!.GetValue<bool>(),
        ["totalPriceSet"] = Bag(Amount(o["total_price"])),
        ["lineItems"] = List(o["line_items"]!.AsArray().Select(l => new JsonObject
        {
            ["name"] = l!["name"]!.GetValue<string>(),
            ["sku"] = l["sku"]?.GetValue<string>(),
            ["quantity"] = l["quantity"]!.GetValue<int>(),
            ["isGiftCard"] = l["gift_card"]!.GetValue<bool>(),
            ["originalUnitPriceSet"] = Bag(Amount(l["price"])),
            ["discountAllocations"] = Discounts(l),
            ["taxLines"] = TaxLines(l)
        })),
        ["shippingLines"] = List(o["shipping_lines"]!.AsArray().Select(l => new JsonObject
        {
            ["title"] = l!["title"]!.GetValue<string>(),
            ["originalPriceSet"] = Bag(Amount(l["price"])),
            ["discountAllocations"] = Discounts(l),
            ["taxLines"] = TaxLines(l)
        }))
    };

    private static JsonObject RefundNode(JsonObject order, JsonObject r) => new()
    {
        ["processedAt"] = r["processed_at"]!.GetValue<string>(),
        ["order"] = new JsonObject { ["legacyResourceId"] = order["id"]!.ToString(), ["currencyCode"] = Currency, ["test"] = order["test"]!.GetValue<bool>() },
        ["refundLineItems"] = List(r["refund_line_items"]!.AsArray().Select(l => new JsonObject
        {
            ["quantity"] = l!["quantity"]!.GetValue<int>(),
            ["subtotalSet"] = Bag(l["subtotal"]!.GetValue<decimal>()),
            ["totalTaxSet"] = Bag(l["total_tax"]!.GetValue<decimal>()),
            ["lineItem"] = new JsonObject { ["name"] = l["line_item"]!["name"]!.GetValue<string>(), ["sku"] = l["line_item"]!["sku"]?.GetValue<string>(), ["isGiftCard"] = l["line_item"]!["gift_card"]!.GetValue<bool>() }
        })),
        ["refundShippingLines"] = List(r["refund_shipping_lines"]!.AsArray().Select(l => new JsonObject
        {
            ["subtotalAmountSet"] = Bag(Amount(l!["subtotal_amount_set"]!["shop_money"]!["amount"])),
            ["taxAmountSet"] = Bag(Amount(l["tax_amount_set"]!["shop_money"]!["amount"]))
        })),
        ["orderAdjustments"] = List(r["order_adjustments"]!.AsArray().Where(a => a!["kind"]!.GetValue<string>() != "shipping_refund").Select(a => new JsonObject
        {
            ["amountSet"] = Bag(Amount(a!["amount"])),
            ["taxAmountSet"] = Bag(Amount(a["tax_amount"]))
        })),
        ["transactions"] = List(r["transactions"]!.AsArray().Select(t => new JsonObject
        {
            ["kind"] = "REFUND",
            ["status"] = t!["status"]!.GetValue<string>().ToUpperInvariant(),
            ["amountSet"] = Bag(Amount(t["amount"]))
        }))
    };

    private JsonObject Item(string name, string? sku, int quantity, decimal price, decimal tax, decimal discount = 0m, bool giftCard = false) => new()
    {
        ["id"] = nextId++,
        ["title"] = name,
        ["name"] = name,
        ["sku"] = sku,
        ["quantity"] = quantity,
        ["price"] = Text(price),
        ["gift_card"] = giftCard,
        ["total_discount"] = "0.00",
        ["discount_allocations"] = discount == 0 ? new JsonArray() : new JsonArray(new JsonObject { ["amount"] = Text(discount), ["discount_application_index"] = 0 }),
        ["tax_lines"] = tax == 0 ? new JsonArray() : new JsonArray(Tax(tax))
    };

    private static JsonObject Tax(decimal amount) => new() { ["title"] = "VAT", ["price"] = Text(amount), ["rate"] = 0.2 };
    private static JsonObject Set(decimal amount) => new() { ["shop_money"] = new JsonObject { ["amount"] = Text(amount), ["currency_code"] = Currency } };
    private static JsonObject Bag(decimal amount) => new() { ["shopMoney"] = new JsonObject { ["amount"] = Text(amount) } };
    private static JsonArray Discounts(JsonNode line) => Array(line["discount_allocations"]!.AsArray().Select(d => new JsonObject { ["allocatedAmountSet"] = Bag(Amount(d!["amount"])) }));
    private static JsonArray TaxLines(JsonNode line) => Array(line["tax_lines"]!.AsArray().Select(t => new JsonObject { ["priceSet"] = Bag(Amount(t!["price"])) }));
    private static JsonObject List(IEnumerable<JsonObject> nodes) => new() { ["pageInfo"] = new JsonObject { ["hasNextPage"] = false, ["endCursor"] = null }, ["nodes"] = Array(nodes) };
    private static JsonArray Array(IEnumerable<JsonObject> nodes) => new(nodes.ToArray<JsonNode?>());
    private static decimal Sum(JsonNode? list, string name) => list!.AsArray().Sum(x => Amount(x![name]));
    private static decimal Amount(JsonNode? text) => decimal.Parse(text!.GetValue<string>(), CultureInfo.InvariantCulture);
    private static string Text(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    private static string Date(DateTimeOffset time) => time.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
}
