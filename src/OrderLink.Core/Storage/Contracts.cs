namespace OrderLink.Core.Storage;

public enum EventState
{
    /// <summary>The invoice or credit note is in the accounting system.</summary>
    Done,
    /// <summary>A try failed and the next one is booked.</summary>
    Retrying,
    /// <summary>Waiting for a person.</summary>
    NeedsAttention,
    /// <summary>A person dealt with it outside the link.</summary>
    HandledByHand,
    /// <summary>Nothing to do, for example a test order.</summary>
    Skipped,
    /// <summary>A refund whose money hasn't settled yet, or was paid in another currency. The daily check picks it up.</summary>
    LeftForDailyCheck
}

/// <summary>Where one order or refund stands. This is what the status page shows.</summary>
public sealed record EventRecord(
    string Key, string Topic, string BlobName, string Title, EventState State, int Attempts,
    string? Reason, string? AccountingId, DateTimeOffset UpdatedAt, DateTimeOffset? NextTry = null)
{
    public bool IsClosed => State is EventState.Done or EventState.HandledByHand;
}

/// <summary>Keeps the shop's messages exactly as they arrived.</summary>
public interface IInbox
{
    Task SaveAsync(string blobName, byte[] body, CancellationToken stop);
    Task<byte[]> ReadAsync(string blobName, CancellationToken stop);
}

public interface ILedger
{
    Task<EventRecord?> FindAsync(string key, CancellationToken stop);
    /// <summary>Saves the record, unless the stored one is already closed.</summary>
    Task SaveAsync(EventRecord record, CancellationToken stop);
    Task<IReadOnlyList<EventRecord>> ListAsync(CancellationToken stop);
}

public interface IWorkQueue
{
    Task SendAsync(WorkItem item, TimeSpan? delay, CancellationToken stop);
}

public interface IReportStore
{
    Task SaveAsync(CheckReport report, CancellationToken stop);
    Task<CheckReport?> LatestAsync(CancellationToken stop);
}
