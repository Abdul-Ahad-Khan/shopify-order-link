using System.Text.Json;
using System.Text.Json.Nodes;
using OrderLink.Core;
using OrderLink.Core.Accounting;
using OrderLink.Core.Shopify;
using OrderLink.StandIns;

// Two stand-ins in one small web app: a shop and an accounting system. Everything is made up and kept in memory.
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System).AddSingleton<FakeShop>().AddSingleton<FakeAccounting>().AddHttpClient();
var app = builder.Build();
var config = app.Configuration;

// ---- Accounting system ----
var accounting = app.MapGroup("/accounting/api").AddEndpointFilter(async (context, next) =>
    context.HttpContext.Request.Headers["X-Api-Key"] == config["AccountingApiKey"] ? await next(context) : Results.Json(new { message = "Wrong key." }, statusCode: 401));

accounting.MapGet("/invoices", (string? reference, DateOnly? since, FakeAccounting books) => books.Find(reference, since));
accounting.MapPost("/invoices", (NewInvoice invoice, FakeAccounting books) => WithTrouble(books, () => books.Add(invoice)));
accounting.MapPost("/credit-notes", (NewCreditNote note, FakeAccounting books) => WithTrouble(books, () => books.Add(note)));
app.MapGet("/", (FakeAccounting books) => Results.Content(books.Page(), "text/html; charset=utf-8"));

static IResult WithTrouble(FakeAccounting books, Func<IResult> save)
{
    switch (books.NextTrouble())
    {
        case FakeAccounting.Trouble.Down:
            return Results.StatusCode(503);
        case FakeAccounting.Trouble.SavesThenFails: // the nasty one: the invoice exists, but the caller is told it failed
            save();
            return Results.StatusCode(500);
        default:
            return save();
    }
}

// ---- Shop ----
app.MapPost("/shop/admin/oauth/access_token", async (HttpRequest request) =>
{
    var form = await request.ReadFormAsync();
    return form["grant_type"] == "client_credentials" && form["client_id"] == config["ClientId"] && form["client_secret"] == config["ClientSecret"]
        ? Results.Json(new { access_token = "demo-access-token", scope = "read_orders", expires_in = 86399 })
        : Results.StatusCode(401);
}).DisableAntiforgery();

app.MapPost("/shop/admin/api/{version}/graphql.json", (JsonElement body, HttpRequest request, FakeShop shop) =>
    request.Headers["X-Shopify-Access-Token"] == "demo-access-token"
        ? Results.Json(new JsonObject { ["data"] = shop.Answer(body.GetProperty("query").GetString()!, body.GetProperty("variables")) })
        : Results.StatusCode(401));

// ---- Buttons for the demo and the tests ----
app.MapPost("/demo/orders", async (NewOrder wanted, int? copies, bool? lost, FakeShop shop, IHttpClientFactory http) =>
{
    var (id, json) = shop.AddOrder(wanted);
    return Results.Json(new { id, name = json["name"]!.GetValue<string>(), answers = await DeliverAsync(http, Topics.OrderPaid, json, lost == true ? 0 : copies ?? 1) });
});

app.MapPost("/demo/orders/{orderId:long}/refunds", async (long orderId, NewRefund wanted, int? copies, bool? lost, FakeShop shop, IHttpClientFactory http) =>
    shop.AddRefund(orderId, wanted) is { } refund
        ? Results.Json(new { id = refund.Id, answers = await DeliverAsync(http, Topics.RefundCreated, refund.Json, lost == true ? 0 : copies ?? 1) })
        : Results.NotFound());

app.MapPost("/demo/orders/{orderId:long}/settle", (long orderId, FakeShop shop) => shop.SettleRefunds(orderId) ? Results.Ok() : Results.NotFound());
app.MapPost("/demo/accounting/trouble", (FakeAccounting.Trouble kind, int times, FakeAccounting books) => books.Misbehave(kind, times));
app.MapPost("/demo/accounting/items/{code}", (string code, bool blocked, FakeAccounting books) => books.BlockItem(code, blocked));
app.MapDelete("/demo/accounting/invoices/{reference}", (string reference, FakeAccounting books) => books.RemoveInvoice(reference) ? Results.Ok() : Results.NotFound());

app.Run();

// Signs and sends a webhook the way Shopify does. Every copy keeps the same webhook id, as a real repeat would.
async Task<List<int>> DeliverAsync(IHttpClientFactory http, string topic, JsonObject json, int copies)
{
    var body = JsonSerializer.SerializeToUtf8Bytes(json);
    var webhookId = Guid.NewGuid().ToString();
    using var client = http.CreateClient();
    var sends = Enumerable.Range(0, copies).Select(async _ =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, config["WebhookUrl"]) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Shopify-Topic", topic);
        request.Headers.Add("X-Shopify-Hmac-Sha256", WebhookSignature.Sign(body, config["ClientSecret"]!));
        request.Headers.Add("X-Shopify-Shop-Domain", config["ShopDomain"]);
        request.Headers.Add("X-Shopify-API-Version", "2026-10");
        request.Headers.Add("X-Shopify-Webhook-Id", webhookId);
        using var response = await client.SendAsync(request);
        return (int)response.StatusCode;
    });
    return [.. await Task.WhenAll(sends)];
}

namespace OrderLink.StandIns
{
    /// <summary>Lets the tests start this app in memory.</summary>
    public sealed class StandInsMarker;
}
