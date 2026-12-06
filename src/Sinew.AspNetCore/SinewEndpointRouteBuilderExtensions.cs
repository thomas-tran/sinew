using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Routing;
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

        var services = endpoints.ServiceProvider;
        var descriptor = RouteChecks.RequireBindable(services, typeof(TMessage), pattern);
        var json = services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var endpoint = new MessageEndpoint<TMessage, TResult>(
            descriptor.Id,
            MessageBinder<TMessage>.Create(json, fromBody: HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method)),
            typeof(TResult) == typeof(Unit) ? null : JsonMetadata.For<TResult>(json),
            dispatch,
            services.GetService<IHostEnvironment>()?.IsDevelopment() ?? false);

        RequestDelegate handler = endpoint.HandleAsync;
        return new RouteHandlerBuilder([endpoints.MapMethods(pattern, [method], handler)]);
    }
}
