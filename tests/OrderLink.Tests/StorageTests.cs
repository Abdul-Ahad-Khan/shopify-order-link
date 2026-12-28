using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using OrderLink.Core;
using OrderLink.Core.Storage;

namespace OrderLink.Tests;

/// <summary>Runs only when a setting is there, because these tests need another program to be running.</summary>
public sealed class FactWhenAttribute : FactAttribute
{
    public FactWhenAttribute(params string[] settings)
    {
        var missing = settings.Where(s => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(s))).ToList();
        if (missing.Count > 0) Skip = $"Set {string.Join(" and ", missing)} to run this test. The README says how.";
    }
}

/// <summary>The real storage code against Azurite, Microsoft's storage emulator.</summary>
public sealed class StorageTests : IAsyncLifetime
{
    private const string Setting = "AZURITE_CONNECTION";
    private readonly string storage = Environment.GetEnvironmentVariable(Setting) ?? "UseDevelopmentStorage=true";
    private readonly TableClient table;
    private readonly BlobServiceClient blobs;
    private readonly QueueClient queue;
    private readonly string key = $"order-{Random.Shared.NextInt64()}";

    public StorageTests()
    {
        table = new TableClient(storage, "Tests" + Guid.NewGuid().ToString("N"));
        blobs = new BlobServiceClient(storage);
        queue = new QueueClient(storage, "tests-" + Guid.NewGuid().ToString("N"));
    }

    public async Task InitializeAsync() { if (Environment.GetEnvironmentVariable(Setting) is { Length: > 0 }) await new StorageSetup(blobs, queue, table).CreateAsync(default); }
    public async Task DisposeAsync() { if (Environment.GetEnvironmentVariable(Setting) is { Length: > 0 }) { await table.DeleteAsync(); await queue.DeleteAsync(); } }

    private EventRecord Record(EventState state) => new(key, Topics.OrderPaid, "file.json", "Order #1", state, 2, "why", "INV-1",
        new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 1, 9, 5, 0, TimeSpan.Zero));

    [FactWhen(Setting)]
    public async Task The_ledger_gives_back_what_was_saved()
    {
        var ledger = new TableLedger(table);
        await ledger.SaveAsync(Record(EventState.Retrying), default);
        Assert.Equal(Record(EventState.Retrying), await ledger.FindAsync(key, default));
        Assert.Null(await ledger.FindAsync("order-0", default));
        Assert.Single(await ledger.ListAsync(default));
    }

    [FactWhen(Setting)]
    public async Task A_late_failure_never_hides_a_success()
    {
        var ledger = new TableLedger(table);
        await Task.WhenAll(Enumerable.Range(0, 5).Select(i => ledger.SaveAsync(Record(i == 2 ? EventState.Done : EventState.Retrying), default)));
        await ledger.SaveAsync(Record(EventState.NeedsAttention), default);
        Assert.Equal(EventState.Done, (await ledger.FindAsync(key, default))!.State);
    }

    [FactWhen(Setting)]
    public async Task The_first_copy_of_a_message_is_never_overwritten()
    {
        var inbox = new BlobInbox(blobs);
        await inbox.SaveAsync($"tests/{key}.json", [1, 2, 3], default);
        await inbox.SaveAsync($"tests/{key}.json", [9], default);
        Assert.Equal([1, 2, 3], await inbox.ReadAsync($"tests/{key}.json", default));
    }

    [FactWhen(Setting)]
    public async Task A_delayed_message_stays_hidden()
    {
        await new WorkQueue(queue).SendAsync(new WorkItem(key, Topics.OrderPaid, "file.json", 1), TimeSpan.FromMinutes(1), default);
        Assert.Null((await queue.ReceiveMessageAsync()).Value);
        Assert.Equal(1, (await queue.GetPropertiesAsync()).Value.ApproximateMessagesCount);
    }
}
