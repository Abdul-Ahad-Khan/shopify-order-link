using System.Text;
using System.Text.Json;
using OrderLink.Core;
using OrderLink.Core.Accounting;
using OrderLink.Core.Shopify;
using OrderLink.Core.Storage;
using OrderLink.StandIns;

namespace OrderLink.Tests;

public sealed class OrderTests : IDisposable
{
    private readonly World world = new();
    public void Dispose() => world.Dispose();

    [Fact]
    public async Task A_paid_order_becomes_one_invoice()
    {
        var id = await world.OrderAsync();
        await world.WorkAsync();

        Assert.Equal(30.00m, world.InvoiceFor(id)!.Total);
        var record = world.Record(Keys.Order(id));
        Assert.Equal(EventState.Done, record.State);
        Assert.Equal("INV-0001", record.AccountingId);
        Assert.Equal("Order #1001", record.Title);
    }

    [Fact]
    public async Task The_same_webhook_five_times_still_makes_one_invoice()
    {
        var (id, json) = world.Shop.AddOrder(new());
        for (var i = 0; i < 5; i++) await world.SendAsync(Topics.OrderPaid, JsonSerializer.SerializeToElement(json), "same-id");
        await world.WorkAsync();
        Assert.Single(world.Books.Find(null, null));
        Assert.Single(world.Store.Files);
    }

    [Fact]
    public async Task Two_copies_running_at_the_same_moment_make_one_invoice()
    {
        var (id, json) = world.Shop.AddOrder(new());
        for (var i = 0; i < 8; i++) await world.SendAsync(Topics.OrderPaid, JsonSerializer.SerializeToElement(json));
        // All at once: several look for the invoice before any of them has made it. The accounts accept a
        // reference only once, so the slower ones are refused, try again later and find the first one's invoice.
        var copies = Enumerable.Range(0, 8).Select(_ => world.Store.TakeDue()!).ToList();
        await Task.WhenAll(copies.Select(copy => Task.Run(() => world.Processor.ProcessAsync(copy, default))));
        await world.WorkAfterAsync(TimeSpan.FromMinutes(1));

        Assert.Single(world.Books.Find(null, null));
        Assert.Equal(EventState.Done, world.Record(Keys.Order(id)).State);
        Assert.Empty(world.Store.Queue);
    }

    [Fact]
    public void Tax_inside_the_price_and_discounts_are_taken_apart()
    {
        var (_, json) = world.Shop.AddOrder(new("basket"));
        var order = WebhookReader.ReadOrder(JsonSerializer.SerializeToUtf8Bytes(json));
        Assert.Collection(order.Lines,
            mugs => Assert.Equal((2, 45.00m, 9.00m, LineKind.Goods), (mugs.Quantity, mugs.Net, mugs.Tax, mugs.Kind)),
            towel => Assert.Equal((1, 10.00m, 2.00m, LineKind.Goods), (towel.Quantity, towel.Net, towel.Tax, towel.Kind)),
            shipping => Assert.Equal((1, 5.00m, 1.00m, LineKind.Shipping), (shipping.Quantity, shipping.Net, shipping.Tax, shipping.Kind)));
        Assert.Equal(72.00m, DocumentMaker.Invoice(order, world.Settings).Total);
    }

    [Fact]
    public void A_gift_card_is_money_owed_not_a_sale()
    {
        var (_, json) = world.Shop.AddOrder(new("giftcard", 50m));
        var invoice = DocumentMaker.Invoice(WebhookReader.ReadOrder(JsonSerializer.SerializeToUtf8Bytes(json)), world.Settings);
        Assert.Equal("2200", Assert.Single(invoice.Lines).AccountCode);
    }

    [Fact]
    public void No_customer_details_reach_the_accounts()
    {
        var (_, json) = world.Shop.AddOrder(new());
        var body = JsonSerializer.SerializeToUtf8Bytes(json);
        Assert.Contains("sample.customer@example.com", Encoding.UTF8.GetString(body));
        var invoice = JsonSerializer.Serialize(DocumentMaker.Invoice(WebhookReader.ReadOrder(body), world.Settings));
        Assert.DoesNotContain("sample.customer", invoice);
        Assert.DoesNotContain("\"Sample\"", invoice);
    }

    [Fact]
    public async Task A_test_order_is_skipped()
    {
        var id = await world.OrderAsync("test");
        await world.WorkAsync();
        Assert.Null(world.InvoiceFor(id));
        Assert.Equal(EventState.Skipped, world.Record(Keys.Order(id)).State);
    }

    [Fact]
    public async Task An_order_that_does_not_add_up_goes_to_a_person_and_no_invoice_is_made()
    {
        var id = await world.OrderAsync("wrong");
        await world.WorkAsync();
        Assert.Null(world.InvoiceFor(id));
        var record = world.Record(Keys.Order(id));
        Assert.Equal(EventState.NeedsAttention, record.State);
        Assert.Contains("lines come to 30.00 EUR but the shop's total is 38.00", record.Reason);
        Assert.Empty(world.Store.Queue);
    }

    [Fact]
    public async Task A_message_that_can_not_be_read_goes_to_a_person()
    {
        await world.SendAsync(Topics.OrderPaid, """{"id":9,"name":"#9"}"""u8.ToArray());
        await world.WorkAsync();
        Assert.Equal(EventState.NeedsAttention, world.Record("order-9").State);
    }
}

public sealed class RefundTests : IDisposable
{
    private readonly World world = new();
    public void Dispose() => world.Dispose();

    [Fact]
    public async Task A_part_refund_with_shipping_becomes_one_credit_note()
    {
        var order = await world.OrderAsync("basket");
        await world.RefundAsync(order, new NewRefund(Quantity: 1, Shipping: true));
        await world.WorkAsync();
        // One mug (22.50 + 4.50) and shipping (5.00 + 1.00). Shipping is in the message twice and must count once.
        Assert.Equal(33.00m, Assert.Single(world.InvoiceFor(order)!.CreditNotes).Total);
    }

    [Fact]
    public async Task Money_kept_back_lowers_the_credit_note()
    {
        var order = await world.OrderAsync();
        await world.RefundAsync(order, new NewRefund(KeptBack: 4.00m));
        await world.WorkAsync();
        Assert.Equal(26.00m, Assert.Single(world.InvoiceFor(order)!.CreditNotes).Total);
    }

    [Fact]
    public async Task A_refund_that_arrives_before_its_order_waits_for_it()
    {
        var order = await world.OrderAsync(lost: true);
        var refund = await world.RefundAsync(order);
        await world.WorkAsync();
        Assert.Equal(EventState.Retrying, world.Record(Keys.Refund(refund)).State);

        await world.SendAsync(Topics.OrderPaid, JsonSerializer.SerializeToElement(await OrderJson(order)));
        await world.WorkAsync();
        await world.WorkAfterAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(EventState.Done, world.Record(Keys.Refund(refund)).State);
        Assert.Equal("Refund on #1001", world.Record(Keys.Refund(refund)).Title);
        Assert.Equal(30.00m, Assert.Single(world.InvoiceFor(order)!.CreditNotes).Total);
    }

    // The same order as a webhook, written from what the daily check reads.
    private async Task<object> OrderJson(long id)
    {
        var o = await world.ShopReader.OrderAsync(id, default);
        return new
        {
            id,
            name = o.Name,
            currency = o.Currency,
            processed_at = o.Date,
            total_price = "30.00",
            taxes_included = false,
            line_items = new[] { new { name = "Coffee mug", quantity = 1, price = "25.00", tax_lines = new[] { new { price = "5.00" } } } }
        };
    }

    [Fact]
    public async Task The_same_refund_twice_makes_one_credit_note()
    {
        var order = await world.OrderAsync();
        var (_, json) = world.Shop.AddRefund(order, new NewRefund())!.Value;
        for (var i = 0; i < 3; i++) await world.SendAsync(Topics.RefundCreated, JsonSerializer.SerializeToElement(json));
        await world.WorkAsync();
        Assert.Single(world.InvoiceFor(order)!.CreditNotes);
    }

    [Fact]
    public async Task A_refund_still_at_the_bank_is_left_and_the_daily_check_finishes_it()
    {
        var order = await world.OrderAsync();
        var refund = await world.RefundAsync(order, new NewRefund(Status: "pending"));
        await world.WorkAsync();
        Assert.Empty(world.InvoiceFor(order)!.CreditNotes);
        Assert.Equal(EventState.LeftForDailyCheck, world.Record(Keys.Refund(refund)).State);

        world.Clock.Advance(TimeSpan.FromHours(3));
        world.Shop.SettleRefunds(order);
        world.Clock.Advance(TimeSpan.FromHours(3));
        await world.Check.RunAsync(default);
        await world.WorkAsync();
        Assert.Equal(30.00m, Assert.Single(world.InvoiceFor(order)!.CreditNotes).Total);
        Assert.Equal(EventState.Done, world.Record(Keys.Refund(refund)).State);
    }

    [Fact]
    public async Task A_refund_paid_in_another_currency_is_left_for_the_daily_check()
    {
        var order = await world.OrderAsync();
        var (refund, json) = world.Shop.AddRefund(order, new NewRefund())!.Value;
        var text = json.ToJsonString().Replace("\"currency\":\"EUR\"", "\"currency\":\"USD\"").Replace("\"amount\":\"30.00\"", "\"amount\":\"33.10\"");
        await world.SendAsync(Topics.RefundCreated, Encoding.UTF8.GetBytes(text));
        await world.WorkAsync();
        Assert.Equal(EventState.LeftForDailyCheck, world.Record(Keys.Refund(refund)).State);

        world.Clock.Advance(TimeSpan.FromHours(1));
        await world.Check.RunAsync(default);
        await world.WorkAsync();
        Assert.Equal(30.00m, Assert.Single(world.InvoiceFor(order)!.CreditNotes).Total);
    }

    [Fact]
    public async Task A_return_without_money_needs_no_credit_note()
    {
        var order = await world.OrderAsync();
        var refund = await world.RefundAsync(order, new NewRefund(KeptBack: 30.00m));
        await world.WorkAsync();
        Assert.Equal(EventState.Skipped, world.Record(Keys.Refund(refund)).State);
    }
}
