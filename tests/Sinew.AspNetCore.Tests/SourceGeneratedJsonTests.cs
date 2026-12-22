using System;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.AspNetCore.Tests;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PlaceOrder))]
[JsonSerializable(typeof(OrderReceipt))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(string))]
internal sealed partial class ShopJsonContext : JsonSerializerContext;

/// <summary>
/// Native AOT applications have no reflection-based serializer, so binding and results must work from a generated context
/// alone. The context lists the ProblemDetails types as an AOT application has to when it replaces the resolver chain.
/// </summary>
public class SourceGeneratedJsonTests
{
    private static readonly Guid Cart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    internal static void UseOnlyTheGeneratedContext(IServiceCollection services) =>
        services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.TypeInfoResolverChain.Clear();
            o.SerializerOptions.TypeInfoResolverChain.Add(ShopJsonContext.Default);
        });

    [Fact]
    public async Task Command_binds_and_answers_with_only_a_source_generated_context()
    {
        await using var app = await ShopApp.StartAsync(web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"), UseOnlyTheGeneratedContext);

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = "Hanoi" }, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Cart, (await response.Content.ReadFromJsonAsync<OrderReceipt>(TestContext.Current.CancellationToken))!.OrderId);
    }

    [Fact]
    public async Task Problem_is_written_with_only_a_source_generated_context()
    {
        await using var app = await ShopApp.StartAsync(web => web.MapCommand<PlaceOrder, OrderReceipt>("/orders"), UseOnlyTheGeneratedContext);

        var response = await app.PostAsync("/orders", new { CartId = Cart, City = "" }, ShopApp.Shopper);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("City is required.", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Message_missing_from_the_generated_context_cannot_be_mapped_and_the_error_says_what_to_add()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var app = await ShopApp.StartAsync(web => web.MapQuery<GetProduct, ProductDto?>("/products/{sku}"), UseOnlyTheGeneratedContext);
        });

        Assert.Contains(nameof(GetProduct), failure.Message, StringComparison.Ordinal);
        Assert.Contains("JsonSerializerContext", failure.Message, StringComparison.Ordinal);
    }
}
