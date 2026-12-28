namespace OrderLink.Core;

public enum LineKind { Goods, GiftCard, Shipping, Adjustment }

/// <summary>One line of an order or refund. Net is before tax, after discounts, for the whole quantity.</summary>
public sealed record MoneyLine(string Description, string? Sku, int Quantity, decimal Net, decimal Tax, LineKind Kind);

/// <summary>A paid shop order in the shop's own currency, whether it came from a webhook or the daily check.</summary>
public sealed record ShopOrder(
    long Id,
    string Name,
    DateTimeOffset Date,
    string Currency,
    bool IsTest,
    decimal Total,
    IReadOnlyList<MoneyLine> Lines);

/// <summary>A refund. MoneyReturned is what really went back to the customer, not what the items were worth.</summary>
public sealed record ShopRefund(
    long Id,
    long OrderId,
    DateTimeOffset Date,
    string? Currency,
    bool IsTest,
    decimal MoneyReturned,
    bool MoneyStillMoving,
    IReadOnlyList<MoneyLine> Lines);

/// <summary>The message on the queue. The order itself stays in blob storage; the message only points at it.</summary>
public sealed record WorkItem(string Key, string Topic, string BlobName, int Attempt = 0);

public static class Topics
{
    public const string OrderPaid = "orders/paid";
    public const string RefundCreated = "refunds/create";

    // Used when the daily check finds something the webhooks missed.
    public const string OrderFound = "daily-check/order";
    public const string RefundFound = "daily-check/refund";
}

public static class Keys
{
    public static string Order(long id) => $"order-{id}";
    public static string Refund(long id) => $"refund-{id}";

    /// <summary>The reference written on the invoice or credit note. It is what stops a second one being made.</summary>
    public static string Reference(string key) => $"shopify-{key}";
}

/// <summary>Trying again later may work: the other system is down, busy or slow.</summary>
public sealed class TryAgainLaterException(string message, TimeSpan? retryAfter = null, Exception? inner = null)
    : Exception(message, inner)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Trying again will give the same answer, so a person has to look.</summary>
public sealed class NeedsPersonException(string message) : Exception(message);
