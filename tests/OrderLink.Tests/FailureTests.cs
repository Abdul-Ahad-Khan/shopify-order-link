using OrderLink.Core;
using OrderLink.Core.Storage;
using OrderLink.StandIns;

namespace OrderLink.Tests;

public sealed class FailureTests : IDisposable
{
    private readonly World world = new();
    public void Dispose() => world.Dispose();

    [Fact]
    public async Task When_the_accounts_are_down_the_order_waits_longer_each_time_and_then_goes_in()
    {
        world.Books.Misbehave(FakeAccounting.Trouble.Down, 2);
        var id = await world.OrderAsync();
        await world.WorkAsync();
        Assert.Equal(EventState.Retrying, world.Record(Keys.Order(id)).State);
        Assert.Equal(TimeSpan.FromMinutes(1), world.Store.Queue.Single().Due - world.Clock.GetUtcNow());

        await world.WorkAfterAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(5), world.Store.Queue.Single().Due - world.Clock.GetUtcNow());

        await world.WorkAfterAsync(TimeSpan.FromMinutes(5));
        var record = world.Record(Keys.Order(id));
        Assert.Equal((EventState.Done, 3), (record.State, record.Attempts));
        Assert.Null(record.Reason);
        Assert.Single(world.Books.Find(null, null));
    }

    [Fact]
    public async Task If_the_invoice_was_saved_but_the_answer_was_an_error_no_second_one_is_made()
    {
        world.Books.Misbehave(FakeAccounting.Trouble.SavesThenFails, 1);
        var id = await world.OrderAsync();
        await world.WorkAsync();
        Assert.Equal(EventState.Retrying, world.Record(Keys.Order(id)).State);
        Assert.Single(world.Books.Find(null, null));

        await world.WorkAfterAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(EventState.Done, world.Record(Keys.Order(id)).State);
        Assert.Single(world.Books.Find(null, null));
    }

    [Fact]
    public async Task The_same_goes_for_a_credit_note()
    {
        var order = await world.OrderAsync();
        await world.WorkAsync();
        world.Books.Misbehave(FakeAccounting.Trouble.SavesThenFails, 1);
        var refund = await world.RefundAsync(order);
        await world.WorkAsync();
        await world.WorkAfterAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(EventState.Done, world.Record(Keys.Refund(refund)).State);
        Assert.Single(world.InvoiceFor(order)!.CreditNotes);
    }

    [Fact]
    public async Task After_the_last_try_a_person_is_asked_and_can_send_it_again()
    {
        world.Books.Misbehave(FakeAccounting.Trouble.Down, 6);
        var id = await world.OrderAsync();
        for (var i = 0; i < 10; i++) await world.WorkAfterAsync(TimeSpan.FromHours(5));

        var record = world.Record(Keys.Order(id));
        Assert.Equal((EventState.NeedsAttention, 6), (record.State, record.Attempts));
        Assert.StartsWith("Gave up after 6 tries.", record.Reason);
        Assert.Empty(world.Store.Queue);

        await world.Store.SendAsync(new WorkItem(record.Key, record.Topic, record.BlobName), null, default);
        await world.WorkAsync();
        Assert.Equal(EventState.Done, world.Record(Keys.Order(id)).State);
    }

    [Fact]
    public async Task A_mistake_that_a_retry_can_not_fix_goes_to_a_person_at_once()
    {
        world.Books.BlockItem("NEW-99", true);
        var id = await world.OrderAsync(sku: "NEW-99");
        await world.WorkAsync();
        var record = world.Record(Keys.Order(id));
        Assert.Equal((EventState.NeedsAttention, 1), (record.State, record.Attempts));
        Assert.Contains("Item NEW-99 doesn't exist", record.Reason);
        Assert.Empty(world.Store.Queue);
    }

    [Fact]
    public async Task One_broken_order_does_not_hold_up_the_next()
    {
        world.Books.BlockItem("NEW-99", true);
        await world.OrderAsync(sku: "NEW-99");
        var good = await world.OrderAsync();
        await world.WorkAsync();
        Assert.NotNull(world.InvoiceFor(good));
    }

    [Fact]
    public async Task A_message_that_keeps_crashing_the_function_reaches_a_person()
    {
        var id = await world.OrderAsync();
        var item = world.Store.TakeDue()!;
        world.Store.Files.Clear();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => world.Processor.ProcessAsync(item, default));
        await world.Processor.GiveUpAsync(item, default);
        Assert.Equal(EventState.NeedsAttention, world.Record(Keys.Order(id)).State);
    }

    [Fact]
    public async Task What_a_person_handled_is_left_alone()
    {
        world.Books.BlockItem("NEW-99", true);
        var id = await world.OrderAsync(sku: "NEW-99");
        await world.WorkAsync();
        var record = world.Record(Keys.Order(id));
        world.Store.Records[record.Key] = record with { State = EventState.HandledByHand };
        world.Books.BlockItem("NEW-99", false);
        await world.Store.SendAsync(new WorkItem(record.Key, record.Topic, record.BlobName), null, default);
        await world.WorkAsync();
        Assert.Empty(world.Books.Find(null, null));
    }
}
