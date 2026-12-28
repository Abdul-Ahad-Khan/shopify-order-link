using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrderLink.Core;
using OrderLink.Core.Accounting;
using OrderLink.Core.Shopify;
using OrderLink.Core.Storage;

var builder = FunctionsApplication.CreateBuilder(args);
var settings = builder.Configuration.GetSection("Link").Get<LinkSettings>() ?? new LinkSettings();
var storage = builder.Configuration["AzureWebJobsStorage"] ?? throw new InvalidOperationException("AzureWebJobsStorage is not set.");

builder.Services
    .AddSingleton(settings)
    .AddSingleton(TimeProvider.System)
    .AddSingleton(new BlobServiceClient(storage))
    .AddSingleton(new TableClient(storage, StorageNames.Ledger))
    // The queue trigger expects Base64, which the storage library doesn't use unless told to.
    .AddSingleton(new QueueClient(storage, StorageNames.Queue, new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 }))
    .AddSingleton<IInbox, BlobInbox>()
    .AddSingleton<ILedger, TableLedger>()
    .AddSingleton<IWorkQueue, WorkQueue>()
    .AddSingleton<IReportStore, BlobReports>()
    .AddSingleton<ShopTokens>()
    .AddTransient<WebhookReceiver>()
    .AddTransient<EventProcessor>()
    .AddTransient<DailyCheck>()
    .AddSingleton<StorageSetup>()
    .AddHostedService<CreateStorageOnStart>();

builder.Services.AddHttpClient<IShop, ShopClient>(client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient<IAccounting, AccountingClient>(client =>
{
    client.BaseAddress = new Uri(settings.AccountingBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.Add("X-Api-Key", settings.AccountingApiKey);
});

builder.Build().Run();

internal sealed class CreateStorageOnStart(StorageSetup setup) : IHostedService
{
    public Task StartAsync(CancellationToken stop) => setup.CreateAsync(stop);
    public Task StopAsync(CancellationToken stop) => Task.CompletedTask;
}
