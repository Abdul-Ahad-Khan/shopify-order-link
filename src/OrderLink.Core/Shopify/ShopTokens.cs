using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace OrderLink.Core.Shopify;

/// <summary>Gets the 24-hour access token for the shop and keeps it until shortly before it runs out.</summary>
public sealed class ShopTokens(IHttpClientFactory clients, LinkSettings settings, TimeProvider clock)
{
    private sealed record Token([property: JsonPropertyName("access_token")] string Value, [property: JsonPropertyName("expires_in")] int Seconds);

    private readonly SemaphoreSlim gate = new(1, 1);
    private string? current;
    private DateTimeOffset goodUntil;

    public async Task<string> GetAsync(CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            if (current is not null && clock.GetUtcNow() < goodUntil) return current;

            using var client = clients.CreateClient();
            using var response = await client.PostAsync(new Uri(settings.ShopUri(), "admin/oauth/access_token"), new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.ShopifyClientId,
                ["client_secret"] = settings.ShopifyClientSecret
            }), stop);
            response.EnsureSuccessStatusCode();
            var token = (await response.Content.ReadFromJsonAsync<Token>(stop))!;
            goodUntil = clock.GetUtcNow().AddSeconds(token.Seconds) - TimeSpan.FromMinutes(5);
            return current = token.Value;
        }
        finally
        {
            gate.Release();
        }
    }
}
