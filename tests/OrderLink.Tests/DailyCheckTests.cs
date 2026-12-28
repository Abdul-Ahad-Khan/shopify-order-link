using OrderLink.Core;
using OrderLink.Core.Accounting;
using OrderLink.Core.Storage;
using OrderLink.StandIns;

namespace OrderLink.Tests;

public sealed class DailyCheckTests : IDisposable
{
    private readonly World world = new();
    public void Dispose() => world.Dispose();

    private async Task<CheckReport> CheckAsync()
    {
        world.Clock.Advance(TimeSpan.FromHours(1));
        var report = await world.Check.RunAsync(default);
        await world.WorkAsync();
        return report;
    }

    [Fact]
    public async Task When_everything_matches_it_says_so()
    {
        for (var i = 0; i < 5; i++) await world.OrderAsync(i % 2 == 0 ? "basket" : "simple"); // five orders over three pages
        await world.WorkAsync();
        var report = await CheckAsync();
        Assert.Equal((5, 5), (report.OrdersChecked, report.OrdersMatching));
        Assert.Empty(report.Findings);
    }

    [Theory]
    [InlineData("simple", 30.00)]
    [InlineData("basket", 72.00)]
    public async Task An_order_whose_webhook_was_lost_is_found_and_invoiced(string kind, decimal total)
    {
        var id = await world.OrderAsync(kind, lost: true);
        var report = await CheckAsync();
        Assert.Equal(CheckAction.SentAgain, Assert.Single(report.Findings).Action);
        Assert.Equal(total, world.InvoiceFor(id)!.Total);
        Assert.Empty((await CheckAsync()).Findings);
    }

    [Fact]
    public async Task The_daily_check_and_the_webhook_read_the_same_order_the_same_way()
    {
        var (id, json) = world.Shop.AddOrder(new("basket"));
        var fromWebhook = Core.Shopify.WebhookReader.ReadOrder(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json));
        var fromShop = await world.ShopReader.OrderAsync(id, default);
        Assert.Equal(fromWebhook.Lines, fromShop.Lines);
        Assert.Equal(fromWebhook with { Lines = [] }, fromShop with { Lines = [] });
    }

    [Fact]
    public async Task A_lost_order_and_its_lost_refund_are_both_put_right()
    {
        var id = await world.OrderAsync("basket", lost: true);
        await world.RefundAsync(id, new NewRefund(Shipping: true), lost: true);
        Assert.Equal(2, (await CheckAsync()).Findings.Count);
        await world.WorkAfterAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(33.00m, Assert.Single(world.InvoiceFor(id)!.CreditNotes).Total);
    }

    [Fact]
    public async Task A_different_total_is_reported_but_never_changed()
    {
        var id = await world.OrderAsync(lost: true);
        await world.Accounting.CreateInvoiceAsync(new NewInvoice(Keys.Reference(Keys.Order(id)), "#1001", "x", new DateOnly(2026, 12, 1), "EUR", 20m,
            [new DocumentLine("Typed by hand", null, 1, 20m, 0m, "4000")]), default);
        var finding = Assert.Single((await CheckAsync()).Findings);
        Assert.Equal((CheckAction.NeedsAttention, "The shop says 30.00 EUR, the invoice says 20.00 EUR."), (finding.Action, finding.Problem));
        Assert.Equal(20m, world.InvoiceFor(id)!.Total);
    }

    [Fact]
    public async Task An_invoice_that_somebody_deleted_is_not_made_again()
    {
        var id = await world.OrderAsync();
        await world.WorkAsync();
        world.Books.RemoveInvoice(Keys.Reference(Keys.Order(id)));
        var finding = Assert.Single((await CheckAsync()).Findings);
        Assert.Equal(CheckAction.NeedsAttention, finding.Action);
        Assert.Contains("INV-0001", finding.Problem);
        Assert.Null(world.InvoiceFor(id));
    }

    [Fact]
    public async Task An_invoice_without_an_order_is_reported()
    {
        await world.Accounting.CreateInvoiceAsync(new NewInvoice("shopify-order-999", "#999", "x", new DateOnly(2026, 12, 1), "EUR", 20m,
            [new DocumentLine("Unknown", null, 1, 20m, 0m, "4000")]), default);
        Assert.Contains("no order #999", Assert.Single((await CheckAsync()).Findings).Problem);
    }

    [Fact]
    public async Task A_problem_a_person_already_has_is_not_queued_twice()
    {
        world.Books.BlockItem("NEW-99", true);
        await world.OrderAsync(sku: "NEW-99");
        await world.WorkAsync();
        var finding = Assert.Single((await CheckAsync()).Findings);
        Assert.Equal(CheckAction.AlreadyKnown, finding.Action);
        Assert.Empty(world.Store.Queue);
    }

    [Fact]
    public async Task A_brand_new_order_is_left_for_the_next_check()
    {
        await world.OrderAsync(lost: true);
        world.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(0, (await world.Check.RunAsync(default)).OrdersChecked);
    }

    [Fact]
    public async Task Test_orders_are_not_missed_invoices()
    {
        await world.OrderAsync("test");
        Assert.Empty((await CheckAsync()).Findings);
    }
}
