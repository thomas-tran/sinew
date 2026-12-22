using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Sinew.AspNetCore;

/// <summary>Binds commands and queries to minimal API endpoints.</summary>
public static class SinewEndpointRouteBuilderExtensions
{
    /// <summary>Binds a command that returns nothing to an endpoint. Success is 204 No Content.</summary>
    /// <typeparam name="TCommand">The command. It needs <see cref="AccessAttribute"/>: routes are internal by default.</typeparam>
    /// <param name="endpoints">The endpoint route builder, or a route group.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <param name="method">The HTTP method: POST (default), PUT, PATCH, DELETE or GET.</param>
    /// <returns>The builder for the endpoint.</returns>
    public static RouteHandlerBuilder MapCommand<TCommand>(this IEndpointRouteBuilder endpoints, string pattern, string method = "POST")
        where TCommand : ICommand =>
        Map<TCommand, Unit>(
            endpoints,
            pattern,
            method,
            static (dispatcher, command, ct) => dispatcher.TrySendAsync(command, ct));

    /// <summary>Binds a command that returns a result to an endpoint. Success is 200 OK with the result as JSON.</summary>
    /// <typeparam name="TCommand">The command. It needs <see cref="AccessAttribute"/>: routes are internal by default.</typeparam>
    /// <typeparam name="TResult">The result type of the command.</typeparam>
    /// <param name="endpoints">The endpoint route builder, or a route group.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <param name="method">The HTTP method: POST (default), PUT, PATCH, DELETE or GET.</param>
    /// <returns>The builder for the endpoint.</returns>
    public static RouteHandlerBuilder MapCommand<TCommand, TResult>(this IEndpointRouteBuilder endpoints, string pattern, string method = "POST")
        where TCommand : ICommand<TResult> =>
        Map<TCommand, TResult>(
            endpoints,
            pattern,
            method,
            static (dispatcher, command, ct) => dispatcher.TrySendAsync<TResult>(command, ct));

    /// <summary>Binds a query to a GET endpoint. Success is 200 OK with the result as JSON.</summary>
    /// <typeparam name="TQuery">The query. It needs <see cref="AccessAttribute"/>: routes are internal by default.</typeparam>
    /// <typeparam name="TResult">The result type of the query.</typeparam>
    /// <param name="endpoints">The endpoint route builder, or a route group.</param>
    /// <param name="pattern">The route pattern.</param>
    /// <returns>The builder for the endpoint.</returns>
    public static RouteHandlerBuilder MapQuery<TQuery, TResult>(this IEndpointRouteBuilder endpoints, string pattern)
        where TQuery : IQuery<TResult> =>
        Map<TQuery, TResult>(
            endpoints,
            pattern,
            "GET",
            static (dispatcher, query, ct) => dispatcher.TrySendAsync<TResult>(query, ct));

    /// <summary>
    /// Makes the route idempotent on the <c>Idempotency-Key</c> request header. A repeat with the same key and the same request returns
    /// the stored response with <c>Idempotent-Replayed: true</c> and does not run the handler; the same key with a different request is
    /// 409. Needs <c>AddSinewMessaging()</c>, whose store keeps the receipts. Only a success is stored: a failed request leaves the key
    /// free, so the client retries with the same key.
    /// </summary>
    /// <param name="builder">The builder returned by <c>MapCommand</c>.</param>
    /// <param name="requireKey"><see langword="true"/> to answer 400 when the header is missing. Default <see langword="false"/>: a request without a key runs normally.</param>
    /// <param name="window">How long a receipt is kept, or <see langword="null"/> for <c>IdempotencyOptions.DefaultWindow</c> (24 hours).</param>
    /// <returns>The same builder.</returns>
    public static RouteHandlerBuilder WithIdempotency(this RouteHandlerBuilder builder, bool requireKey = false, TimeSpan? window = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (window is { } w && w <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(window), window, "The idempotency window must be positive.");
        }

        return builder.WithMetadata(new IdempotencyMetadata(requireKey, window));
    }

    private static RouteHandlerBuilder Map<TMessage, TResult>(
        IEndpointRouteBuilder endpoints,
        string pattern,
        string method,
        Func<IDispatcher, TMessage, CancellationToken, ValueTask<DispatchResult<TResult>>> dispatch)
        where TMessage : IMessage
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentException.ThrowIfNullOrWhiteSpace(method);

        var verb = NormalizeMethod(method);
        var services = endpoints.ServiceProvider;
        var descriptor = RouteChecks.RequireBindable(services, typeof(TMessage), pattern);
        var json = services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var fromBody = ReadsBody(verb);
        var binder = MessageBinder<TMessage>.Create(json, pattern, fromBody);
        var endpoint = new MessageEndpoint<TMessage, TResult>(
            descriptor.Id,
            binder,
            typeof(TResult) == typeof(Unit) ? null : JsonMetadata.For<TResult>(json),
            dispatch,
            services.GetService<IHostEnvironment>()?.IsDevelopment() ?? false);

        // A lambda and not the method group: the API explorer tags an operation with the type that declares its handler, unless the compiler generated it.
        RequestDelegate handler = context => endpoint.HandleAsync(context);
        var builder = new RouteHandlerBuilder([endpoints.MapMethods(pattern, [verb], handler)]);
        DocumentRequest(builder, handler.Method, descriptor.Id, binder.Describe);
        return DocumentResponses<TResult>(builder, fromBody);
    }

    // The API explorer skips an endpoint without a MethodInfo, and MapMethods adds one only for a Delegate, not for a RequestDelegate.
    // The body is described as a parameter and not with IAcceptsMetadata, which would make routing answer 415 before the binder can write its problem.
    private static void DocumentRequest(RouteHandlerBuilder builder, MethodInfo handler, string routeId, Func<RoutePattern, IEnumerable<RequestParameter>> describe)
    {
        builder.WithMetadata(handler, new RouteIdMetadata(routeId));

        // Finally, because the group prefixes and WithIdempotency are known only once every convention has run.
        builder.Finally(endpoint =>
        {
            foreach (var parameter in describe(((RouteEndpointBuilder)endpoint).RoutePattern))
            {
                endpoint.Metadata.Add(parameter);
            }

            if (endpoint.Metadata.OfType<IdempotencyMetadata>().LastOrDefault() is { } idempotency)
            {
                endpoint.Metadata.Add(RequestParameter.FromIdempotencyKey(idempotency.RequireKey));
            }
        });
    }

    // The statuses of the table in docs/guide/http.md that the route can produce. 429 is left out until a rate limit stage exists.
    private static RouteHandlerBuilder DocumentResponses<TResult>(RouteHandlerBuilder builder, bool fromBody)
    {
        _ = typeof(TResult) == typeof(Unit)
            ? builder.Produces(StatusCodes.Status204NoContent)
            : builder.Produces<TResult>(StatusCodes.Status200OK);

        builder
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        if (fromBody)
        {
            builder.ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
        }

        return builder
            .ProducesProblem(StatusCodes.Status500InternalServerError)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout);
    }

    // The binding rules are fixed per method (docs/guide/http.md): GET and DELETE read the query string, POST, PUT and PATCH the body.
    private static string NormalizeMethod(string method)
    {
        var verb = method.ToUpperInvariant();
        return verb is "GET" or "DELETE" or "POST" or "PUT" or "PATCH"
            ? verb
            : throw new ArgumentException($"{method} has no binding rule. Use GET, DELETE, POST, PUT or PATCH.", nameof(method));
    }

    private static bool ReadsBody(string verb) => verb is "POST" or "PUT" or "PATCH";
}
