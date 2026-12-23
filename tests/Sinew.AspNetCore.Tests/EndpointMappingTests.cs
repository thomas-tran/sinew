using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.AspNetCore.Tests;

public class EndpointMappingTests
{
    private static async Task<InvalidOperationException> MappingFailureAsync(Action<WebApplication> map, bool addSinewAspNetCore = true) =>
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var app = await ShopApp.StartAsync(map, addSinewAspNetCore: addSinewAspNetCore);
        });

    [Fact]
    public async Task Message_without_Access_cannot_be_mapped_because_routes_are_internal_by_default()
    {
        var failure = await MappingFailureAsync(app => app.MapCommand<RecalculateCartTotals>("/carts/{cartId}/totals"));

        Assert.Contains(nameof(RecalculateCartTotals), failure.Message, StringComparison.Ordinal);
        Assert.Contains("[Access]", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Message_only_workloads_may_call_cannot_be_mapped_because_http_callers_are_never_workloads()
    {
        var failure = await MappingFailureAsync(app => app.MapCommand<SyncInventory>("/inventory"));

        Assert.Contains(nameof(SyncInventory), failure.Message, StringComparison.Ordinal);
        Assert.Contains("Workload", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Message_with_a_policy_cannot_be_mapped_when_no_policy_evaluator_is_registered()
    {
        var failure = await MappingFailureAsync(app => app.MapCommand<PlaceOrder, OrderReceipt>("/orders"), addSinewAspNetCore: false);

        Assert.Contains("AddSinewAspNetCore", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Message_cannot_be_mapped_when_sinew_is_not_registered()
    {
        var builder = WebApplication.CreateBuilder();
        await using var app = builder.Build();

        var failure = Assert.Throws<InvalidOperationException>(() => app.MapQuery<GetProduct, ProductDto?>("/products/{sku}"));

        Assert.Contains("AddSinew", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Route_parameter_without_a_matching_property_cannot_be_mapped()
    {
        var failure = await MappingFailureAsync(app => app.MapQuery<GetOrderStatus, string>("/orders/{id}/status"));

        Assert.Contains("{id}", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(GetOrderStatus.OrderId), failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Route_parameter_matches_the_property_without_regard_to_case()
    {
        await using var app = await ShopApp.StartAsync(web => web.MapQuery<GetOrderStatus, string>("/orders/{ORDERID}/status"));

        var response = await app.GetAsync($"/orders/{OwnOrdersOnly.OwnedOrder}/status", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    [InlineData("TRACE")]
    public async Task Command_cannot_be_mapped_to_a_method_that_has_no_binding_rule(string method)
    {
        var failure = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await using var app = await ShopApp.StartAsync(web => web.MapCommand<CancelOrder>("/orders/{orderId}", method));
        });

        Assert.Contains(method, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Endpoint_in_a_route_group_binds_the_parameters_of_the_group_prefix()
    {
        await using var app = await ShopApp.StartAsync(web =>
            web.MapGroup("/orders/{orderId}").MapQuery<GetOrderStatus, string>("/status"));

        var response = await app.GetAsync($"/orders/{OwnOrdersOnly.OwnedOrder}/status", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Endpoint_policy_added_with_RequireAuthorization_runs_before_the_dispatcher()
    {
        await using var app = await ShopApp.StartAsync(web =>
            web.MapGroup("/products").RequireAuthorization("Orders.Place").MapQuery<GetProduct, ProductDto?>("/{sku}"));

        var withoutScope = await app.GetAsync("/products/SKU-1", ShopApp.ShopperWithoutScope);
        var withScope = await app.GetAsync("/products/SKU-1", ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.Forbidden, withoutScope.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withScope.StatusCode);
    }

    [Fact]
    public async Task Builder_conventions_apply_to_the_mapped_endpoint()
    {
        await using var app = await ShopApp.StartAsync(web =>
            web.MapQuery<GetProduct, ProductDto?>("/products/{sku}").WithTags("Catalog"));

        var tags = app.Endpoint("/products/{sku}").Metadata.GetMetadata<ITagsMetadata>();

        Assert.Equal(["Catalog"], tags!.Tags);
    }

    [Fact]
    public async Task Command_with_a_result_documents_the_result_and_the_problem_statuses()
    {
        await using var app = await ShopApp.StartAsync(web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"));

        var produced = app.Endpoint("/orders").Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>();

        var success = Assert.Single(produced, p => p.StatusCode == StatusCodes.Status200OK);
        Assert.Equal(typeof(OrderReceipt), success.Type);
        Assert.Equal(
            [400, 401, 403, 404, 409, 415, 500, 503, 504],
            produced.Where(p => p.StatusCode != StatusCodes.Status200OK).Select(p => p.StatusCode).Order());
    }

    [Fact]
    public async Task Command_without_a_result_documents_204()
    {
        await using var app = await ShopApp.StartAsync(web => web.MapCommand<CancelOrder>("/orders/{orderId}", method: "DELETE"));

        var produced = app.Endpoint("/orders/{orderId}").Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>();

        Assert.Contains(produced, p => p.StatusCode == StatusCodes.Status204NoContent);
        Assert.DoesNotContain(produced, p => p.StatusCode == StatusCodes.Status200OK);
    }
}
