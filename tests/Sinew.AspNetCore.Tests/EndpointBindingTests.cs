using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Features;

namespace Sinew.AspNetCore.Tests;

public class EndpointBindingTests
{
    private static readonly Guid Order = Guid.Parse("7b1d2c3e-0000-4000-8000-000000000001");
    private static readonly Guid OtherOrder = Guid.Parse("9c2d2c3e-0000-4000-8000-000000000002");

    private static Task<ShopApp> StartAsync() => ShopApp.StartAsync(app =>
    {
        app.MapQuery<SearchOrders, string>("/orders");
        app.MapQuery<FilterOrders, string>("/orders/filter");
        app.MapQuery<GetOrderStatus, string>("/orders/{orderId}/status");
        app.MapCommand<ChangeShippingAddress, string>("/orders/{orderId}/shipping-address", method: "put");
        app.MapCommand<AddToCart>("/cart/items");
        app.MapCommand<PlaceOrder, OrderReceipt>("/orders");
    });

    private static async Task<string> TextAsync(HttpResponseMessage response) =>
        await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    private static async Task<string?> ResultAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<string>(TestContext.Current.CancellationToken);

    private static async Task<JsonElement> ErrorsAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await TextAsync(response)).GetProperty("errors");

    private static Task<HttpResponseMessage> PostRawAsync(ShopApp app, string path, string body, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, MediaTypeHeaderValue.Parse(contentType)) };
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);
        return app.Client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Query_string_binds_strings_numbers_booleans_and_repeated_values_into_arrays()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders?status=open&page=2&openOnly=true&tags=gift&tags=express", ShopApp.Shopper);

        Assert.Equal("status=open;page=2;open=True;tags=gift|express", await ResultAsync(response));
    }

    [Theory]
    [InlineData("state=1", "state=Packed;express=False;also=")]
    [InlineData("state=0&also=1&also=0", "state=Open;express=False;also=Packed|Open")]
    public async Task Query_string_binds_an_enum_from_its_number(string query, string expected)
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/orders/filter?{query}", ShopApp.Shopper);

        Assert.Equal(expected, await ResultAsync(response));
    }

    [Theory]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData("true")]
    public async Task Query_string_binds_a_boolean_without_regard_to_case(string value)
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/orders/filter?express={value}", ShopApp.Shopper);

        Assert.Equal("state=Open;express=True;also=", await ResultAsync(response));
    }

    [Fact]
    public async Task Query_string_enum_that_is_neither_a_known_name_nor_a_number_answers_400()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders/filter?state=Shipped", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Query_parameters_that_are_absent_keep_the_defaults_of_the_message()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders", ShopApp.Shopper);

        Assert.Equal("status=;page=0;open=False;tags=", await ResultAsync(response));
    }

    [Fact]
    public async Task Query_parameter_names_match_the_property_without_regard_to_case()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders?STATUS=open&OpenOnly=true", ShopApp.Shopper);

        Assert.Equal("status=open;page=0;open=True;tags=", await ResultAsync(response));
    }

    [Fact]
    public async Task Query_value_that_is_not_a_number_answers_400_naming_the_field()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders?page=abc", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotEmpty((await ErrorsAsync(response)).GetProperty("page").EnumerateArray());
    }

    [Fact]
    public async Task Query_value_that_does_not_fit_the_property_type_answers_400()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders?page=99999999999", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Repeated_query_value_for_a_single_property_answers_400()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders?page=1&page=2", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Route_value_that_is_not_a_guid_answers_400()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync("/orders/not-a-guid/status", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Route_value_wins_over_a_query_parameter_of_the_same_name()
    {
        await using var app = await StartAsync();

        var response = await app.GetAsync($"/orders/{OwnOrdersOnly.OwnedOrder}/status?orderId={OwnOrdersOnly.ForbiddenOrder}", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Body_is_bound_and_route_values_are_applied_on_top()
    {
        await using var app = await StartAsync();

        var response = await app.SendAsync(HttpMethod.Put, $"/orders/{Order}/shipping-address", ShopApp.Shopper, new { City = "Hue" });

        Assert.Equal($"{Order}:Hue", await ResultAsync(response));
    }

    [Fact]
    public async Task Route_and_body_with_the_same_value_are_accepted()
    {
        await using var app = await StartAsync();

        var response = await app.SendAsync(HttpMethod.Put, $"/orders/{Order}/shipping-address", ShopApp.Shopper, new { OrderId = Order.ToString("N"), City = "Hue" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Route_and_body_with_different_values_answer_400_instead_of_picking_one()
    {
        await using var app = await StartAsync();

        var response = await app.SendAsync(HttpMethod.Put, $"/orders/{Order}/shipping-address", ShopApp.Shopper, new { OrderId = OtherOrder, City = "Hue" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotEmpty((await ErrorsAsync(response)).GetProperty("orderId").EnumerateArray());
    }

    [Fact]
    public async Task Missing_required_member_answers_400()
    {
        await using var app = await StartAsync();

        var response = await PostRawAsync(app, "/cart/items", $$"""{"cartId":"{{Order}}"}""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Invalid", JsonElement.Parse(await TextAsync(response)).GetProperty("failure").GetString());
    }

    [Fact]
    public async Task Body_sent_without_a_content_length_is_still_read()
    {
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/cart/items")
        {
            Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes($$"""{"cartId":"{{Order}}","sku":"SKU-1"}"""))),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        request.Headers.TransferEncodingChunked = true;
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);

        var response = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Body_sent_without_a_content_length_or_a_transfer_encoding_is_still_read()
    {
        await using var app = await ShopApp.StartAsync(app =>
        {
            app.Use((context, next) =>
            {
                context.Request.Headers.Remove("Transfer-Encoding");
                context.Request.ContentLength = null;
                context.Features.Set<IHttpRequestBodyDetectionFeature>(new StreamedBody());
                return next(context);
            });
            app.MapCommand<AddToCart>("/cart/items");
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/cart/items")
        {
            Content = new UnknownLengthContent($$"""{"cartId":"{{Order}}","sku":"SKU-1"}"""),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json");
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);

        var response = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_json_properties_are_ignored()
    {
        await using var app = await StartAsync();

        var response = await PostRawAsync(app, "/cart/items", $$"""{"cartId":"{{Order}}","sku":"SKU-1","coupon":"FREE"}""");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task Malformed_json_answers_400()
    {
        await using var app = await StartAsync();

        var response = await PostRawAsync(app, "/cart/items", "{ not json");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{\"cartId\":5,\"sku\":\"SKU-1\"}")]
    [InlineData("{\"cartId\":\"" + "7b1d2c3e-0000-4000-8000-000000000001" + "\"}")]
    public async Task A_body_the_serializer_rejects_answers_400_without_serializer_internals(string body)
    {
        await using var app = await StartAsync();

        var response = await PostRawAsync(app, "/cart/items", body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var text = (await ErrorsAsync(response)).GetRawText();
        Assert.DoesNotContain("System.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Sinew.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("LineNumber", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BytePositionInLine", text, StringComparison.Ordinal);
        Assert.DoesNotContain("JSON deserialization", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Json_array_instead_of_an_object_answers_400()
    {
        await using var app = await StartAsync();

        var response = await PostRawAsync(app, "/cart/items", "[1,2]");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Body_nested_deeper_than_the_serializer_allows_answers_400()
    {
        await using var app = await StartAsync();
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", 100)) + "1" + new string('}', 100);

        var response = await PostRawAsync(app, "/cart/items", deep);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Body_that_is_not_json_answers_415()
    {
        await using var app = await StartAsync();

        var response = await PostRawAsync(app, "/cart/items", "cartId=1", "application/x-www-form-urlencoded");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("invalid", problem.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Command_without_a_body_binds_the_route_values_alone()
    {
        await using var app = await StartAsync();

        var response = await app.SendAsync(HttpMethod.Put, $"/orders/{Order}/shipping-address", ShopApp.Shopper);

        // City is not a required member, so it stays null; enforcing non-nullable constructor parameters is the serializer option's job.
        Assert.Equal($"{Order}:", await ResultAsync(response));
    }

    [Fact]
    public async Task Query_string_is_not_bound_on_a_post()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync($"/orders?city=Hanoi&cartId={Order}", null, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.NotEmpty((await ErrorsAsync(response)).GetProperty("City").EnumerateArray());
    }

    [Fact]
    public async Task Unauthenticated_request_with_a_bad_body_is_told_to_authenticate_not_what_is_wrong_with_its_input()
    {
        await using var app = await StartAsync();

        var response = await app.PostAsync("/cart/items", new { Sku = "SKU-1" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private sealed class StreamedBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    // What an HTTP/2 or HTTP/3 client sends for a streamed body: neither Content-Length nor Transfer-Encoding.
    private sealed class UnknownLengthContent(string json) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(json)).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task Unauthenticated_request_is_denied_without_reading_its_body()
    {
        var body = new ReadCountingStream();
        await using var app = await ShopApp.StartAsync(app =>
        {
            app.Use((context, next) =>
            {
                body.Inner = context.Request.Body;
                context.Request.Body = body;
                return next(context);
            });
            app.MapCommand<AddToCart>("/cart/items");
        });

        var response = await app.PostAsync("/cart/items", new { CartId = Order, Sku = "SKU-1" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, body.Reads);
    }

    private sealed class ReadCountingStream : Stream
    {
        public Stream Inner { get; set; } = Null;

        public int Reads { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            return Inner.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return Inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
