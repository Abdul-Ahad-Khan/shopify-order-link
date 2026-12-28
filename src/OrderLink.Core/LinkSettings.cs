namespace OrderLink.Core;

public sealed class LinkSettings
{
    /// <summary>The shop's permanent address, such as example-store.myshopify.com.</summary>
    public string ShopDomain { get; set; } = "";
    public string ShopifyApiVersion { get; set; } = "2026-10";
    public string ShopifyClientId { get; set; } = "";

    /// <summary>Signs the webhooks and also gets the access token for the daily check.</summary>
    public string ShopifyClientSecret { get; set; } = "";

    /// <summary>Only while changing the secret: Shopify can sign with the old one for up to an hour.</summary>
    public string? ShopifyPreviousClientSecret { get; set; }

    /// <summary>For testing against the stand-in shop. Leave empty to use https://{ShopDomain}.</summary>
    public string? ShopBaseUrl { get; set; }
    public bool IncludeTestOrders { get; set; }

    public string AccountingBaseUrl { get; set; } = "";
    public string AccountingApiKey { get; set; } = "";

    /// <summary>All shop sales go to one customer, so no personal details are copied into the accounts.</summary>
    public string CustomerName { get; set; } = "Online shop sales";
    public string SalesAccount { get; set; } = "4000";
    public string ShippingAccount { get; set; } = "4010";
    public string GiftCardAccount { get; set; } = "2200";
    public string RefundAdjustmentAccount { get; set; } = "4090";

    /// <summary>How long to wait before each new try. After the last one a person has to look.</summary>
    public string RetryDelays { get; set; } = "00:01:00,00:05:00,00:15:00,01:00:00,04:00:00";
    public int DailyCheckDays { get; set; } = 7;

    /// <summary>Changes newer than this are left for the next check, because their webhook may still be on its way.</summary>
    public TimeSpan DailyCheckGrace { get; set; } = TimeSpan.FromMinutes(30);

    public IReadOnlyList<TimeSpan> Delays() =>
        RetryDelays.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(TimeSpan.Parse).ToList();

    public Uri ShopUri() => new(string.IsNullOrWhiteSpace(ShopBaseUrl) ? $"https://{ShopDomain}/" : ShopBaseUrl.TrimEnd('/') + "/");

    public string AccountFor(LineKind kind) => kind switch
    {
        LineKind.Goods => SalesAccount,
        LineKind.Shipping => ShippingAccount,
        LineKind.GiftCard => GiftCardAccount,
        _ => RefundAdjustmentAccount
    };
}
