using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;

namespace OrderLink.Core.Storage;

public static class StorageNames
{
    public const string Queue = "order-events";
    public const string PoisonQueue = "order-events-poison";
    public const string Inbox = "inbox";
    public const string Reports = "reports";
    public const string Ledger = "OrderEvents";
}

/// <summary>Creates the queue, containers and table once, when the app starts.</summary>
public sealed class StorageSetup(BlobServiceClient blobs, QueueClient queue, TableClient table)
{
    public async Task CreateAsync(CancellationToken stop)
    {
        await blobs.GetBlobContainerClient(StorageNames.Inbox).CreateIfNotExistsAsync(cancellationToken: stop);
        await blobs.GetBlobContainerClient(StorageNames.Reports).CreateIfNotExistsAsync(cancellationToken: stop);
        await queue.CreateIfNotExistsAsync(cancellationToken: stop);
        await table.CreateIfNotExistsAsync(stop);
    }
}

public sealed class BlobInbox(BlobServiceClient blobs) : IInbox
{
    private readonly BlobContainerClient container = blobs.GetBlobContainerClient(StorageNames.Inbox);

    public async Task SaveAsync(string blobName, byte[] body, CancellationToken stop)
    {
        try
        {
            await container.GetBlobClient(blobName).UploadAsync(new BinaryData(body), new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } // never overwrite what arrived first
            }, stop);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412)
        {
            // The same delivery again. The first copy stays.
        }
    }

    public async Task<byte[]> ReadAsync(string blobName, CancellationToken stop) =>
        (await container.GetBlobClient(blobName).DownloadContentAsync(stop)).Value.Content.ToArray();
}

public sealed class WorkQueue(QueueClient queue) : IWorkQueue
{
    public Task SendAsync(WorkItem item, TimeSpan? delay, CancellationToken stop) =>
        queue.SendMessageAsync(BinaryData.FromObjectAsJson(item), visibilityTimeout: delay, cancellationToken: stop);
}

public sealed class TableLedger(TableClient table) : ILedger
{
    private const string Partition = "events";

    public async Task<EventRecord?> FindAsync(string key, CancellationToken stop)
    {
        var found = await table.GetEntityIfExistsAsync<TableEntity>(Partition, key, cancellationToken: stop);
        return found.HasValue ? ToRecord(found.Value!) : null;
    }

    public async Task SaveAsync(EventRecord record, CancellationToken stop)
    {
        // Two copies of the same event can run at once. The ETag makes sure a late failure never hides a success.
        for (var tries = 0; ; tries++)
        {
            try
            {
                var found = await table.GetEntityIfExistsAsync<TableEntity>(Partition, record.Key, cancellationToken: stop);
                if (!found.HasValue)
                    await table.AddEntityAsync(ToEntity(record), stop);
                else if (!ToRecord(found.Value!).IsClosed)
                    await table.UpdateEntityAsync(ToEntity(record), found.Value!.ETag, TableUpdateMode.Replace, stop);
                return;
            }
            catch (RequestFailedException e) when (e.Status is 409 or 412 && tries < 5)
            {
            }
        }
    }

    public async Task<IReadOnlyList<EventRecord>> ListAsync(CancellationToken stop)
    {
        var records = new List<EventRecord>();
        await foreach (var entity in table.QueryAsync<TableEntity>(e => e.PartitionKey == Partition, cancellationToken: stop))
            records.Add(ToRecord(entity));
        return records.OrderByDescending(r => r.UpdatedAt).ToList();
    }

    private static TableEntity ToEntity(EventRecord r) => new(Partition, r.Key)
    {
        ["Topic"] = r.Topic,
        ["BlobName"] = r.BlobName,
        ["Title"] = r.Title,
        ["State"] = r.State.ToString(),
        ["Attempts"] = r.Attempts,
        ["Reason"] = r.Reason,
        ["AccountingId"] = r.AccountingId,
        ["UpdatedAt"] = r.UpdatedAt,
        ["NextTry"] = r.NextTry
    };

    private static EventRecord ToRecord(TableEntity e) => new(
        e.RowKey, e.GetString("Topic"), e.GetString("BlobName"), e.GetString("Title"),
        Enum.Parse<EventState>(e.GetString("State")), e.GetInt32("Attempts") ?? 0,
        e.GetString("Reason"), e.GetString("AccountingId"),
        e.GetDateTimeOffset("UpdatedAt") ?? default, e.GetDateTimeOffset("NextTry"));
}

public sealed class BlobReports(BlobServiceClient blobs) : IReportStore
{
    private readonly BlobContainerClient container = blobs.GetBlobContainerClient(StorageNames.Reports);

    public async Task SaveAsync(CheckReport report, CancellationToken stop)
    {
        var json = BinaryData.FromObjectAsJson(report, new JsonSerializerOptions(JsonSerializerOptions.Web) { WriteIndented = true });
        await container.GetBlobClient($"{report.RanAt:yyyy-MM-dd-HHmmss}.json").UploadAsync(json, overwrite: true, stop);
        await container.GetBlobClient("latest.json").UploadAsync(json, overwrite: true, stop);
    }

    public async Task<CheckReport?> LatestAsync(CancellationToken stop)
    {
        try
        {
            var blob = await container.GetBlobClient("latest.json").DownloadContentAsync(stop);
            return blob.Value.Content.ToObjectFromJson<CheckReport>(JsonSerializerOptions.Web);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            return null;
        }
    }
}
