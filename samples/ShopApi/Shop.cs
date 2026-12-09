using System;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sinew;
using Sinew.Messaging;

namespace ShopApi;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(PlaceOrder))]
[JsonSerializable(typeof(OrderReceipt))]
[JsonSerializable(typeof(ProductDto))]
[JsonSerializable(typeof(GetProduct))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(StockChecked))]
internal sealed partial class ShopJson : JsonSerializerContext;

public sealed record OrderReceipt(Guid OrderId);

[Message("shop.stock-checked", Version = 1)]
public sealed record StockChecked(Guid Id, string Sku) : IEvent;

public static class StockCheckedSignal
{
    public static SemaphoreSlim Handled { get; } = new(0);
}

public sealed class StockCheckedHandler : IEventHandler<StockChecked>
{
    public ValueTask HandleAsync(StockChecked message, CancellationToken ct)
    {
        StockCheckedSignal.Handled.Release();
        return ValueTask.CompletedTask;
    }
}

public sealed record ProductDto(string Sku, string Name);

[Access(Policy = "Orders.Place", Callers = CallerKinds.User)]
public sealed record PlaceOrder(Guid CartId, string City) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(command.CartId));
}

public sealed class PlaceOrderValidator : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct) =>
        new(string.IsNullOrWhiteSpace(message.City) ? ValidationResult.Invalid("city", "City is required.") : ValidationResult.Valid);
}

[Access(Callers = CallerKinds.User)]
public sealed record GetProduct(string Sku) : IQuery<ProductDto>;

public sealed class GetProductHandler : IQueryHandler<GetProduct, ProductDto>
{
    public ValueTask<ProductDto> HandleAsync(GetProduct query, CancellationToken ct) =>
        query.Sku == "SKU-1"
            ? new(new ProductDto("SKU-1", "Kettle"))
            : throw new DispatchFailedException(new DispatchProblem(FailureKind.NotFound, "no-such-product", "No such product"));
}

internal sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Claims", out var header))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim>();
        foreach (var pair in header.ToString().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            claims.Add(new Claim(parts[0], parts[1]));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Header"));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "Header")));
    }
}
