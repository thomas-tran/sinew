using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.AspNetCore;
using Sinew.Messaging;

namespace DocSamples.HttpPage;

// #region messages
public sealed record OrderReceipt(Guid OrderId);

[Access(Policy = "Orders.Place", Callers = CallerKinds.User)]
public sealed record PlaceOrder(Guid CartId, string City) : ICommand<OrderReceipt>;

[Access(Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record GetOrderStatus(Guid OrderId) : IQuery<string>;

[Access(Callers = CallerKinds.User)]
public sealed record CancelOrder(Guid OrderId) : ICommand;

[Access(Callers = CallerKinds.User)]
public sealed record ChangeShippingAddress(Guid OrderId, string City) : ICommand<string>;
// #endregion messages

public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct) => new(new OrderReceipt(Guid.CreateVersion7()));
}

public sealed class GetOrderStatusHandler : IQueryHandler<GetOrderStatus, string>
{
    public ValueTask<string> HandleAsync(GetOrderStatus query, CancellationToken ct) => new("packed");
}

public sealed class ChangeShippingAddressHandler : ICommandHandler<ChangeShippingAddress, string>
{
    public ValueTask<string> HandleAsync(ChangeShippingAddress command, CancellationToken ct) => new($"{command.OrderId}:{command.City}");
}

// #region domain-failure
public sealed class CancelOrderHandler : ICommandHandler<CancelOrder>
{
    public ValueTask HandleAsync(CancelOrder command, CancellationToken ct) =>
        // The binding answers 409 Conflict with this detail and writes the code as the `code` extension.
        throw new DispatchFailedException(
            new DispatchProblem(FailureKind.Conflict, "order-shipped", "Shipped orders are returned, not cancelled."));
}
// #endregion domain-failure

// #region controller
[ApiController]
[Authorize]
[Route("api/orders")]
public sealed class OrdersController(IDispatcher dispatcher) : ControllerBase
{
    [HttpPost]
    public async Task<ActionResult<OrderReceipt>> PlaceAsync(PlaceOrder command, CancellationToken ct)
    {
        var result = await dispatcher.TrySendAsync(command, ct);
        return result.Problem is { } problem
            ? Problem(statusCode: problem.Status, detail: problem.Kind == FailureKind.Invalid ? problem.Detail : null)
            : result.Value!;
    }
}
// #endregion controller

public static class Wiring
{
    // #region services
    public static void AddShopServices(IServiceCollection services)
    {
        services.AddAuthentication();
        services.AddAuthorizationBuilder()
            .AddPolicy("Orders.Place", p => p.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"));
        services.AddProblemDetails();

        services
            .AddSinew()
            .AddDocSamplesModule()    // generated, one per project that has handlers
            .AddSinewAspNetCore();    // evaluates [Access(Policy = ...)] with IAuthorizationService
    }
    // #endregion services

    // #region map-routes
    public static void MapShopRoutes(WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapCommand<PlaceOrder, OrderReceipt>("/orders");                    // POST, 200 with the receipt
        app.MapQuery<GetOrderStatus, string>("/orders/{orderId}/status");       // GET, 200 with the status
        app.MapCommand<CancelOrder>("/orders/{orderId}", method: "DELETE");     // DELETE, 204
        app.MapCommand<ChangeShippingAddress, string>(
            "/orders/{orderId}/shipping-address", method: "PUT");               // PUT, route value plus JSON body
    }
    // #endregion map-routes

    // #region use-sinew-caller
    public static void MapControllersAndHandlers(WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseSinewCaller();   // controllers and hand-written handlers dispatch as the authenticated caller

        app.MapControllers();
        app.MapGet("/api/orders/{orderId:guid}/status", async (Guid orderId, IDispatcher dispatcher, CancellationToken ct) =>
                await dispatcher.SendAsync(new GetOrderStatus(orderId), ct))
            .RequireAuthorization();
    }
    // #endregion use-sinew-caller

    // #region route-group
    public static void MapGrouped(IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/orders").WithTags("Orders").RequireAuthorization();

        orders.MapCommand<PlaceOrder, OrderReceipt>("/");
        orders.MapQuery<GetOrderStatus, string>("/{orderId}/status");
    }
    // #endregion route-group

    // #region request-timeout
    public static void AddDeadline(IServiceCollection services, WebApplication app)
    {
        services.AddRequestTimeouts(options =>
            options.DefaultPolicy = new RequestTimeoutPolicy { Timeout = TimeSpan.FromSeconds(30) });

        app.UseRequestTimeouts();   // without this the timer never starts and no deadline is set

        // A shorter limit for one route: the caller's deadline is 5 seconds from the request start.
        app.MapQuery<GetOrderStatus, string>("/orders/{orderId}/status").WithRequestTimeout(TimeSpan.FromSeconds(5));
    }
    // #endregion request-timeout


    // #region customise-problem
    public static void CustomiseProblems(IServiceCollection services) =>
        services.AddProblemDetails(options =>
            options.CustomizeProblemDetails = context =>
                context.ProblemDetails.Extensions["supportUrl"] = "https://shop.example/support");
    // #endregion customise-problem
}
