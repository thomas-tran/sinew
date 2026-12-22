using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.AspNetCore.Tests;

/// <summary>Reads the document that <c>Microsoft.AspNetCore.OpenApi</c> generates for an application with mapped messages.</summary>
public class OpenApiDocumentTests
{
    private static Task<ShopApp> StartAsync(Action<WebApplication> map, Action<IServiceCollection>? services = null) =>
        ShopApp.StartAsync(
            web =>
            {
                web.MapOpenApi();
                map(web);
            },
            s =>
            {
                s.AddOpenApi();
                services?.Invoke(s);
            });

    private static async Task<JsonElement> DocumentAsync(ShopApp app)
    {
        var response = await app.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> DocumentAsync(Action<WebApplication> map, Action<IServiceCollection>? services = null)
    {
        await using var app = await StartAsync(map, services);
        return await DocumentAsync(app);
    }

    private static JsonElement Operation(JsonElement document, string path, string method)
    {
        Assert.True(document.TryGetProperty("paths", out var paths) && paths.TryGetProperty(path, out _), $"{path} is not in the document: {document}");
        return paths.GetProperty(path).GetProperty(method);
    }

    private static async Task<JsonElement> OperationAsync(Action<WebApplication> map, string path, string method, Action<IServiceCollection>? services = null) =>
        Operation(await DocumentAsync(map, services), path, method);

    /// <summary>Every parameter as <c>in:name</c>, with <c>!</c> after a required one.</summary>
    private static string[] Parameters(JsonElement operation) =>
        operation.TryGetProperty("parameters", out var parameters)
            ? [.. parameters.EnumerateArray().Select(p => $"{p.GetProperty("in").GetString()}:{p.GetProperty("name").GetString()}{(IsRequired(p) ? "!" : "")}")]
            : [];

    private static JsonElement Parameter(JsonElement operation, string name) =>
        operation.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);

    private static bool IsRequired(JsonElement element) => element.TryGetProperty("required", out var required) && required.GetBoolean();

    private static string? BodySchema(JsonElement content) =>
        content.GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString();

    [Fact]
    public async Task Command_with_a_body_documents_the_message_and_its_result()
    {
        var document = await DocumentAsync(web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"));
        var operation = Operation(document, "/orders", "post");

        Assert.Empty(Parameters(operation));
        Assert.Equal("#/components/schemas/PlaceOrder", BodySchema(operation.GetProperty("requestBody")));
        Assert.Equal("#/components/schemas/OrderReceipt", BodySchema(operation.GetProperty("responses").GetProperty("200")));
        var properties = document.GetProperty("components").GetProperty("schemas").GetProperty("PlaceOrder").GetProperty("properties");
        Assert.Equal(["cartId", "city"], properties.EnumerateObject().Select(p => p.Name).Order());
    }

    [Fact]
    public async Task Query_documents_the_route_and_query_parameters_and_no_body()
    {
        var operation = await OperationAsync(web => web.MapQuery<SearchOrders, string>("/orders/{status}"), "/orders/{status}", "get");

        Assert.Equal(["path:status!", "query:openOnly", "query:page", "query:tags"], Parameters(operation).Order());
        Assert.Equal("array", Parameter(operation, "tags").GetProperty("schema").GetProperty("type").GetString());
        Assert.False(operation.TryGetProperty("requestBody", out _));
    }

    [Fact]
    public async Task Query_parameter_is_required_only_when_the_binder_refuses_a_request_without_it()
    {
        await using var app = await StartAsync(web => web.MapQuery<BrowseCatalog, string>("/catalog"));
        var operation = Operation(await DocumentAsync(app), "/catalog", "get");

        var withoutCategory = await app.GetAsync("/catalog?pageSize=5", ShopApp.Shopper);
        var onlyCategory = await app.GetAsync("/catalog?category=kettles", ShopApp.Shopper);

        Assert.Equal(["query:category!", "query:maxPrice", "query:pageSize", "query:state"], Parameters(operation).Order());
        Assert.Equal(20, Parameter(operation, "pageSize").GetProperty("schema").GetProperty("default").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, withoutCategory.StatusCode);
        Assert.Equal(HttpStatusCode.OK, onlyCategory.StatusCode);
    }

    [Fact]
    public async Task Constructor_parameters_are_required_when_the_serializer_enforces_them()
    {
        var operation = await OperationAsync(
            web => web.MapQuery<SearchOrders, string>("/orders"),
            "/orders",
            "get",
            s => s.ConfigureHttpJsonOptions(o => o.SerializerOptions.RespectRequiredConstructorParameters = true));

        Assert.Equal(["query:openOnly!", "query:page!", "query:status!", "query:tags!"], Parameters(operation).Order());
    }

    [Fact]
    public async Task Command_with_a_route_value_and_a_body_documents_both()
    {
        var operation = await OperationAsync(
            web => web.MapCommand<ChangeShippingAddress, string>("/orders/{orderId}/address", method: "PUT"), "/orders/{orderId}/address", "put");

        Assert.Equal(["path:orderId!"], Parameters(operation));
        Assert.Equal("uuid", Parameter(operation, "orderId").GetProperty("schema").GetProperty("format").GetString());
        Assert.Equal("#/components/schemas/ChangeShippingAddress", BodySchema(operation.GetProperty("requestBody")));
    }

    [Fact]
    public async Task Body_is_required_only_when_the_binder_refuses_a_request_without_it()
    {
        await using var app = await StartAsync(web =>
        {
            web.MapCommand<AddToCart>("/carts/items");
            web.MapCommand<AddToCart>("/carts/{cartId}/items/{sku}", method: "PUT");
        });
        var document = await DocumentAsync(app);

        var requiredInBody = await app.PostAsync("/carts/items", body: null, ShopApp.Shopper);
        var requiredInRoute = await app.SendAsync(HttpMethod.Put, $"/carts/{Guid.NewGuid()}/items/SKU-1", ShopApp.Shopper);

        Assert.True(IsRequired(Operation(document, "/carts/items", "post").GetProperty("requestBody")));
        Assert.False(IsRequired(Operation(document, "/carts/{cartId}/items/{sku}", "put").GetProperty("requestBody")));
        Assert.Equal(HttpStatusCode.BadRequest, requiredInBody.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, requiredInRoute.StatusCode);
    }

    [Fact]
    public async Task Command_without_a_result_whose_properties_are_all_in_the_route_documents_204_and_no_body()
    {
        var operation = await OperationAsync(web => web.MapCommand<CancelOrder>("/orders/{orderId}/cancel"), "/orders/{orderId}/cancel", "post");

        Assert.Equal(["path:orderId!"], Parameters(operation));
        Assert.False(operation.TryGetProperty("requestBody", out _));
        Assert.False(operation.GetProperty("responses").GetProperty("204").TryGetProperty("content", out _));
        Assert.False(operation.GetProperty("responses").TryGetProperty("200", out _));
    }

    [Fact]
    public async Task Failures_are_documented_as_problem_json_and_415_only_where_a_body_is_read()
    {
        var document = await DocumentAsync(web =>
        {
            web.MapCommand<PlaceOrder, OrderReceipt>("/orders");
            web.MapQuery<GetProduct, ProductDto?>("/products/{sku}");
        });
        static string[] Failures(JsonElement operation) =>
            [.. operation.GetProperty("responses").EnumerateObject().Where(r => r.Value.GetProperty("content").TryGetProperty("application/problem+json", out _)).Select(r => r.Name).Order()];

        Assert.Equal(["400", "401", "403", "404", "409", "415", "500", "503", "504"], Failures(Operation(document, "/orders", "post")));
        Assert.Equal(["400", "401", "403", "404", "409", "500", "503", "504"], Failures(Operation(document, "/products/{sku}", "get")));
    }

    [Fact]
    public async Task Parameters_of_a_group_prefix_are_documented_even_when_the_message_has_no_such_property()
    {
        var operation = await OperationAsync(
            web => web.MapGroup("/shops/{shop}/orders/{orderId}").MapQuery<GetOrderStatus, string>("/status"), "/shops/{shop}/orders/{orderId}/status", "get");

        Assert.Equal(["path:orderId!", "path:shop!"], Parameters(operation).Order());
        Assert.Equal("string", Parameter(operation, "shop").GetProperty("schema").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Route_parameter_is_named_as_in_the_pattern()
    {
        var operation = await OperationAsync(web => web.MapQuery<GetOrderStatus, string>("/orders/{ORDERID:guid}/status"), "/orders/{ORDERID}/status", "get");

        Assert.Equal(["path:ORDERID!"], Parameters(operation));
    }

    [Theory]
    [InlineData(false, "header:Idempotency-Key")]
    [InlineData(true, "header:Idempotency-Key!")]
    public async Task Idempotent_route_documents_the_key_header(bool requireKey, string expected)
    {
        var operation = await OperationAsync(web => web.MapCommand<ReserveStock, Reservation>("/stock").WithIdempotency(requireKey), "/stock", "post");

        Assert.Equal([expected], Parameters(operation));
        Assert.Equal(255, Parameter(operation, "Idempotency-Key").GetProperty("schema").GetProperty("maxLength").GetInt32());
    }

    [Fact]
    public async Task Last_WithIdempotency_decides_whether_the_key_is_required_as_it_does_for_a_request()
    {
        var operation = await OperationAsync(
            web => web.MapCommand<ReserveStock, Reservation>("/stock").WithIdempotency(requireKey: true).WithIdempotency(), "/stock", "post");

        Assert.Equal(["header:Idempotency-Key"], Parameters(operation));
    }

    [Fact]
    public async Task Excluded_route_is_not_in_the_document()
    {
        var document = await DocumentAsync(web =>
        {
            web.MapCommand<PlaceOrder, OrderReceipt>("/orders").ExcludeFromDescription();
            web.MapQuery<GetProduct, ProductDto?>("/products/{sku}");
        });

        Assert.Equal(["/products/{sku}"], document.GetProperty("paths").EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task Builder_conventions_reach_the_operation()
    {
        var operation = await OperationAsync(
            web => web.MapQuery<GetProduct, ProductDto?>("/products/{sku}").WithTags("Catalog").WithSummary("One product").WithDescription("By SKU").WithName("getProduct"),
            "/products/{sku}",
            "get");

        Assert.Equal("Catalog", Assert.Single(operation.GetProperty("tags").EnumerateArray()).GetString());
        Assert.Equal("One product", operation.GetProperty("summary").GetString());
        Assert.Equal("By SKU", operation.GetProperty("description").GetString());
        Assert.Equal("getProduct", operation.GetProperty("operationId").GetString());
    }

    [Fact]
    public async Task Route_without_tags_is_grouped_with_the_other_minimal_api_endpoints()
    {
        var document = await DocumentAsync(web =>
        {
            web.MapGet("/ping", () => "pong");
            web.MapQuery<GetProduct, ProductDto?>("/products/{sku}");
        });

        Assert.Equal(
            Operation(document, "/ping", "get").GetProperty("tags")[0].GetString(),
            Operation(document, "/products/{sku}", "get").GetProperty("tags")[0].GetString());
    }

    [Fact]
    public async Task Operation_id_is_the_route_id()
    {
        var operation = await OperationAsync(web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"), "/orders", "post");

        Assert.Equal(typeof(PlaceOrder).FullName, operation.GetProperty("operationId").GetString());
    }

    [Fact]
    public async Task Route_mapped_without_AddSinewAspNetCore_is_documented_but_has_no_operation_id()
    {
        await using var app = await ShopApp.StartAsync(
            web =>
            {
                web.MapOpenApi();
                web.MapQuery<GetProduct, ProductDto?>("/products/{sku}");
            },
            s => s.AddOpenApi(),
            addSinewAspNetCore: false);

        var operation = Operation(await DocumentAsync(app), "/products/{sku}", "get");

        Assert.Equal(["path:sku!"], Parameters(operation));
        Assert.False(operation.TryGetProperty("operationId", out _));
    }

    [Fact]
    public async Task Message_mapped_twice_keeps_operation_ids_unique_and_both_routes_working()
    {
        await using var app = await StartAsync(web =>
        {
            web.MapQuery<GetProduct, ProductDto?>("/products/{sku}");
            web.MapQuery<GetProduct, ProductDto?>("/v2/products/{sku}");
        });
        var document = await DocumentAsync(app);

        var second = await app.GetAsync("/v2/products/SKU-1", ShopApp.Shopper);

        Assert.Equal(typeof(GetProduct).FullName, Operation(document, "/products/{sku}", "get").GetProperty("operationId").GetString());
        Assert.False(Operation(document, "/v2/products/{sku}", "get").TryGetProperty("operationId", out _));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
    }

    [Fact]
    public async Task Route_is_documented_with_only_a_source_generated_context()
    {
        var operation = await OperationAsync(
            web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"), "/orders", "post", SourceGeneratedJsonTests.UseOnlyTheGeneratedContext);

        Assert.Equal("#/components/schemas/PlaceOrder", BodySchema(operation.GetProperty("requestBody")));
    }

    [Fact]
    public async Task Body_that_is_not_json_is_still_answered_by_the_binder_with_a_problem()
    {
        await using var app = await StartAsync(web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/orders") { Content = new FormUrlEncodedContent([new("cartId", "1")]) };
        request.Headers.Add(TestAuthHandler.Header, ShopApp.Shopper);

        var response = await app.Client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }
}
