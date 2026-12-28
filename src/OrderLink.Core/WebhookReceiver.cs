using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OrderLink.Core.Shopify;
using OrderLink.Core.Storage;

namespace OrderLink.Core;

public sealed record WebhookHeaders(string? Signature, string? Topic, string? ShopDomain, string? WebhookId);

/// <summary>
/// Checks and saves a webhook, then queues it. The accounting system is not touched here,
/// because Shopify waits only five seconds and treats a slow answer as a failure.
/// </summary>
public sealed partial class WebhookReceiver(IInbox inbox, IWorkQueue queue, LinkSettings settings, ILogger<WebhookReceiver> log)
{
    /// <returns>The HTTP status to answer with. Anything outside 200-299 makes Shopify send it again.</returns>
    public async Task<int> ReceiveAsync(byte[] body, WebhookHeaders headers, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(settings.ShopifyClientSecret))
        {
            log.LogError("No Shopify secret is set, so no webhook can be checked");
            return 500;
        }

        if (!WebhookSignature.IsGenuine(body, headers.Signature, settings.ShopifyClientSecret, settings.ShopifyPreviousClientSecret))
        {
            log.LogWarning("Refused a webhook with a wrong signature");
            return 401;
        }

        if (!string.Equals(headers.ShopDomain, settings.ShopDomain, StringComparison.OrdinalIgnoreCase))
        {
            log.LogWarning("Refused a webhook from another shop");
            return 403;
        }

        if (headers.Topic is not (Topics.OrderPaid or Topics.RefundCreated))
        {
            log.LogInformation("Ignored a webhook on a topic the link doesn't use");
            return 200;
        }

        if (ReadId(body) is not { } id) return 400;

        // The signature covers the body only, not the headers. So what makes an event unique is the order or
        // refund number inside the body, and the webhook id is only used to name the saved file.
        var key = headers.Topic == Topics.OrderPaid ? Keys.Order(id) : Keys.Refund(id);
        var blob = $"{headers.Topic.Replace('/', '-')}/{key}/{SafeName(headers.WebhookId, body)}.json";

        // Save first, then queue. If queueing fails Shopify gets an error and sends the webhook again.
        await inbox.SaveAsync(blob, body, stop);
        await queue.SendAsync(new WorkItem(key, headers.Topic, blob), null, stop);
        log.LogInformation("Saved and queued {Key}", key);
        return 200;
    }

    private static long? ReadId(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var number)
                ? number : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string SafeName(string? webhookId, byte[] body) =>
        webhookId is not null && PlainName().IsMatch(webhookId)
            ? webhookId
            : Convert.ToHexStringLower(SHA256.HashData(webhookId is null ? body : Encoding.UTF8.GetBytes(webhookId)));

    [GeneratedRegex("^[A-Za-z0-9-]{1,100}$")]
    private static partial Regex PlainName();
}
