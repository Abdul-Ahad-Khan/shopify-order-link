using System.Text;
using System.Text.Json;
using OrderLink.Core;
using OrderLink.Core.Shopify;

namespace OrderLink.Tests;

public sealed class WebhookTests : IDisposable
{
    private readonly World world = new();
    private static readonly byte[] Body = """{"id":1}"""u8.ToArray();

    public void Dispose() => world.Dispose();

    private Task<int> Receive(byte[] body, string? signature, string topic = Topics.OrderPaid, string shop = "example-store.myshopify.com", string? id = "abc") =>
        world.Receiver.ReceiveAsync(body, new WebhookHeaders(signature, topic, shop, id), default);

    [Fact]
    public void Signature_matches_a_value_worked_out_elsewhere()
    {
        // printf '{"id":1}' | openssl dgst -sha256 -hmac 'secret' -binary | base64
        Assert.Equal("A971iWIMgT8Zj9A9eWfikrFj7wQ16/Qwcc4OlRl2PLc=", WebhookSignature.Sign(Body, "secret"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 at all")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public async Task A_wrong_signature_is_refused_and_nothing_is_kept(string? signature)
    {
        Assert.Equal(401, await Receive(Body, signature));
        Assert.Empty(world.Store.Files);
        Assert.Empty(world.Store.Queue);
    }

    [Fact]
    public async Task One_changed_byte_is_refused()
    {
        var signature = WebhookSignature.Sign(Body, World.Secret);
        Assert.Equal(401, await Receive("""{"id":2}"""u8.ToArray(), signature));
    }

    [Fact]
    public async Task An_empty_secret_never_lets_anything_in()
    {
        world.Settings.ShopifyClientSecret = "";
        Assert.Equal(500, await Receive(Body, WebhookSignature.Sign(Body, "")));
        Assert.False(WebhookSignature.IsGenuine(Body, WebhookSignature.Sign(Body, ""), "", null));
    }

    [Fact]
    public async Task The_old_secret_still_works_while_it_is_being_changed()
    {
        world.Settings.ShopifyPreviousClientSecret = "old secret";
        Assert.Equal(200, await Receive(Body, WebhookSignature.Sign(Body, "old secret")));
        world.Settings.ShopifyPreviousClientSecret = null;
        Assert.Equal(401, await Receive(Body, WebhookSignature.Sign(Body, "old secret")));
    }

    [Fact]
    public async Task Another_shop_is_refused() =>
        Assert.Equal(403, await Receive(Body, WebhookSignature.Sign(Body, World.Secret), shop: "other.myshopify.com"));

    [Fact]
    public async Task A_topic_the_link_does_not_use_is_accepted_but_ignored()
    {
        Assert.Equal(200, await Receive(Body, WebhookSignature.Sign(Body, World.Secret), topic: "products/update"));
        Assert.Empty(world.Store.Queue);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("nonsense")]
    [InlineData("{}")]
    [InlineData("""{"id":"text"}""")]
    public async Task A_genuine_message_without_an_id_is_refused(string text)
    {
        var body = Encoding.UTF8.GetBytes(text);
        Assert.Equal(400, await Receive(body, WebhookSignature.Sign(body, World.Secret)));
    }

    [Fact]
    public async Task The_message_is_saved_byte_for_byte_before_it_is_queued()
    {
        var body = Encoding.UTF8.GetBytes("""{ "id" : 42,  "name":"\u00e9" }""");
        await Receive(body, WebhookSignature.Sign(body, World.Secret), id: "delivery-1");
        var item = Assert.Single(world.Store.Queue).Item;
        Assert.Equal("orders-paid/order-42/delivery-1.json", item.BlobName);
        Assert.Equal(body, world.Store.Files[item.BlobName]);
    }

    [Theory]
    [InlineData("../../reports/latest")]
    [InlineData("a/b")]
    [InlineData(null)]
    public async Task A_strange_webhook_id_can_not_choose_the_file_path(string? id)
    {
        await Receive(Body, WebhookSignature.Sign(Body, World.Secret), id: id);
        Assert.Matches("^orders-paid/order-1/[0-9a-f]{64}\\.json$", Assert.Single(world.Store.Files).Key);
    }

    [Fact]
    public async Task If_the_queue_is_down_Shopify_hears_about_it_and_the_repeat_gets_through()
    {
        var (id, json) = world.Shop.AddOrder(new());
        var message = JsonSerializer.SerializeToElement(json);
        world.Store.QueueIsDown = true;
        await Assert.ThrowsAsync<IOException>(() => world.SendAsync(Topics.OrderPaid, message, "same-id"));
        world.Store.QueueIsDown = false;
        Assert.Equal(200, await world.SendAsync(Topics.OrderPaid, message, "same-id"));
        await world.WorkAsync();
        Assert.NotNull(world.InvoiceFor(id));
    }
}
