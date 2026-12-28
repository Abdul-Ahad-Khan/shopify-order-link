namespace OrderLink.Core;

public enum CheckAction
{
    /// <summary>The link put it on the queue itself.</summary>
    SentAgain,
    /// <summary>It is already waiting for a person or for its next try.</summary>
    AlreadyKnown,
    /// <summary>Only a person can settle this.</summary>
    NeedsAttention
}

public sealed record CheckFinding(string What, string Problem, CheckAction Action);

public sealed record CheckReport(DateTimeOffset RanAt, DateTimeOffset From, DateTimeOffset To,
    int OrdersChecked, int OrdersMatching, IReadOnlyList<CheckFinding> Findings);
