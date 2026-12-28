using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OrderLink.Core;
using OrderLink.Core.Accounting;
using OrderLink.Core.Shopify;
using OrderLink.Core.Storage;
using OrderLink.StandIns;

namespace OrderLink.Tests;

/// <summary>
/// The whole link with a clock the test controls. Storage is in memory; the shop and the accounts are the real
/// stand-ins, called over HTTP. The Azure parts are tested in StorageTests and EndToEndTests.
/// </summary>
public sealed class World : IDisposable
{
    public const string Secret = "demo-secret-for-the-stand-in-shop";
    private readonly WebApplicationFactory<StandInsMarker> app;

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    public LinkSettings Settings { get; } = new()
    {
        ShopDomain = "example-store.myshopify.com",
        ShopifyClientId = "demo-client-id",
        ShopifyClientSecret = Secret,
        ShopBaseUrl = "http://localhost/shop",
        AccountingApiKey = "demo-accounting-key"
    };
    public MemoryStore Store { get; }
    public FakeShop Shop { get; }
    public FakeAccounting Books { get; }
    public WebhookReceiver Receiver { get; }
    public EventProcessor Processor { get; }
    public DailyCheck Check { get; }
    public IAccounting Accounting { get; }
    public IShop ShopReader { get; }

    public World()
    {
        app = new WebApplicationFactory<StandInsMarker>().WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<TimeProvider>(Clock)));
        Shop = app.Services.GetRequiredService<FakeShop>();
        Books = app.Services.GetRequiredService<FakeAccounting>();
        Store = new MemoryStore(Clock);

        var books = app.CreateClient();
        books.BaseAddress = new Uri("http://localhost/accounting/");
        books.DefaultRequestHeaders.Add("X-Api-Key", Settings.AccountingApiKey);
        Accounting = new AccountingClient(books);
        ShopReader = new ShopClient(app.CreateClient(), Settings, new ShopTokens(new Clients(app), Settings, Clock), Clock);

        Receiver = new WebhookReceiver(Store, Store, Settings, NullLogger<WebhookReceiver>.Instance);
        Processor = new EventProcessor(Store, Store, Store, Accounting, Settings, Clock, NullLogger<EventProcessor>.Instance);
        Check = new DailyCheck(ShopReader, Accounting, Store, Store, Store, Store, Settings, Clock, NullLogger<DailyCheck>.Instance);
    }

    public Task<int> SendAsync(string topic, JsonElement json, string? webhookId = null) => SendAsync(topic, JsonSerializer.SerializeToUtf8Bytes(json), webhookId);

    public Task<int> SendAsync(string topic, byte[] body, string? webhookId = null) =>
        Receiver.ReceiveAsync(body, new WebhookHeaders(WebhookSignature.Sign(body, Secret), topic, Settings.ShopDomain, webhookId ?? Guid.NewGuid().ToString()), default);

    public async Task<long> OrderAsync(string kind = "simple", decimal price = 25m, string sku = "MUG-01", bool lost = false)
    {
        var (id, json) = Shop.AddOrder(new NewOrder(kind, price, sku));
        if (!lost) Assert.Equal(200, await SendAsync(Topics.OrderPaid, JsonSerializer.SerializeToElement(json)));
        return id;
    }

    public async Task<long> RefundAsync(long orderId, NewRefund? wanted = null, bool lost = false)
    {
        var (id, json) = Shop.AddRefund(orderId, wanted ?? new NewRefund())!.Value;
        if (!lost) Assert.Equal(200, await SendAsync(Topics.RefundCreated, JsonSerializer.SerializeToElement(json)));
        return id;
    }

    /// <summary>Handles everything that is due now, but doesn't move the clock.</summary>
    public async Task WorkAsync()
    {
        while (Store.TakeDue() is { } item) await Processor.ProcessAsync(item, default);
    }

    public async Task WorkAfterAsync(TimeSpan time)
    {
        Clock.Advance(time);
        await WorkAsync();
    }

    public EventRecord Record(string key) => Store.Records[key];
    public Invoice? InvoiceFor(long orderId) => Books.Find(Keys.Reference(Keys.Order(orderId)), null).SingleOrDefault();

    public void Dispose() => app.Dispose();

    private sealed class Clients(WebApplicationFactory<StandInsMarker> app) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => app.CreateClient();
    }
}

public sealed class MemoryStore(TimeProvider clock) : IInbox, ILedger, IWorkQueue, IReportStore
{
    private readonly Lock gate = new();
    private readonly List<(DateTimeOffset Due, WorkItem Item)> queue = [];

    public Dictionary<string, byte[]> Files { get; } = [];
    public Dictionary<string, EventRecord> Records { get; } = [];
    public List<CheckReport> Reports { get; } = [];
    public IReadOnlyList<(DateTimeOffset Due, WorkItem Item)> Queue => queue;
    public bool QueueIsDown { get; set; }

    public WorkItem? TakeDue()
    {
        lock (gate)
        {
            var index = queue.FindIndex(q => q.Due <= clock.GetUtcNow());
            if (index < 0) return null;
            var item = queue[index].Item;
            queue.RemoveAt(index);
            return item;
        }
    }

    Task IInbox.SaveAsync(string blobName, byte[] body, CancellationToken stop) { lock (gate) Files.TryAdd(blobName, body); return Task.CompletedTask; }
    public Task<byte[]> ReadAsync(string blobName, CancellationToken stop) { lock (gate) return Task.FromResult(Files[blobName]); }
    public Task<EventRecord?> FindAsync(string key, CancellationToken stop) { lock (gate) return Task.FromResult(Records.GetValueOrDefault(key)); }
    public Task<IReadOnlyList<EventRecord>> ListAsync(CancellationToken stop) => Task.FromResult<IReadOnlyList<EventRecord>>([.. Records.Values]);
    Task IReportStore.SaveAsync(CheckReport report, CancellationToken stop) { Reports.Add(report); return Task.CompletedTask; }
    public Task<CheckReport?> LatestAsync(CancellationToken stop) => Task.FromResult(Reports.LastOrDefault());

    Task ILedger.SaveAsync(EventRecord record, CancellationToken stop)
    {
        lock (gate)
            if (!(Records.TryGetValue(record.Key, out var old) && old.IsClosed)) Records[record.Key] = record;
        return Task.CompletedTask;
    }

    public Task SendAsync(WorkItem item, TimeSpan? delay, CancellationToken stop)
    {
        if (QueueIsDown) throw new IOException("The queue is down.");
        lock (gate) queue.Add((clock.GetUtcNow() + (delay ?? TimeSpan.Zero), item));
        return Task.CompletedTask;
    }
}
