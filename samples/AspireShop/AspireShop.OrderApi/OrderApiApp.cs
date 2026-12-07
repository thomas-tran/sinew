using System;
using AspireShop.Common;
using AspireShop.ServiceDefaults;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Sinew;
using Sinew.AspNetCore;
using Sinew.Messaging;

namespace AspireShop.OrderApi;

/// <summary>
/// Builds the order API. It is a method rather than top-level statements so that the end-to-end test can start the same service
/// in its own process with test configuration.
/// </summary>
public static class OrderApiApp
{
    public static readonly ShopService Service = new("order-api", "ordersdb", OrderDatabase.Schema, OrderDatabase.CreateTables);

    /// <summary>Builds the application. <paramref name="configure"/> runs before any service reads configuration.</summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        builder.AddServiceDefaults();

        // #region order-api-services
        builder.AddDevelopmentSignIn();
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(Policies.PlaceOrder, policy => policy.RequireAuthenticatedUser().RequireClaim("scope", "orders.write"))
            .AddPolicy(Policies.ReadOrder, policy => policy.RequireAuthenticatedUser().RequireClaim("scope", "orders.read"));
        builder.Services.AddProblemDetails();
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, OrderApiJson.Default));

        // AddOrderApiModule() is generated from the handlers, validators and authorizers of this project.
        builder.Services.AddSinew().AddOrderApiModule().AddSinewAspNetCore();
        // #endregion order-api-services

        // #region order-api-messaging
        builder.AddShopMessaging(Service, messaging =>
        {
            // OrderPlaced is sent to the saga in the notifications service. encrypt: true makes its payload ciphertext in the outbox,
            // in the queue and in the receiver's inbox.
            messaging.AddContract(ShopJson.Default.OrderPlaced, Destinations.Orders, encrypt: true);

            // The saga's verdict comes back on its own queue and is handled by OrderStatusChangedHandler.
            messaging.AddContract(ShopJson.Default.OrderStatusChanged, Destinations.OrderStatus);
            messaging.Subscribe(Destinations.OrderStatus, "order-status", subscription =>
            {
                subscription.MaxInFlight = 4;
                subscription.QuarantineRejected = true;
            });

            // A receipt lives 48 hours: longer than a shopper app keeps retrying one attempt.
            messaging.ConfigureIdempotency(idempotency => idempotency.DefaultWindow = TimeSpan.FromHours(48));
        });
        // #endregion order-api-messaging

        var app = builder.Build();
        app.UseSignIn();
        app.MapDefaultEndpoints();

        // #region order-api-routes
        // A retry with the same Idempotency-Key and body gets the first response back, and the handler does not run again.
        app.MapCommand<PlaceOrder, OrderReceipt>("/orders").WithIdempotency(requireKey: true, window: TimeSpan.FromHours(48));
        app.MapQuery<GetOrder, OrderView>("/orders/{orderId}");
        // #endregion order-api-routes
        return app;
    }
}
