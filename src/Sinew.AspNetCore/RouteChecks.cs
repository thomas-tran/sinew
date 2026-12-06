using System;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;

namespace Sinew.AspNetCore;

/// <summary>
/// Checks at mapping time what the compile-time analyzer SNW0101 will check once it exists, so a route that must not
/// be reachable over HTTP fails at startup and not on the first request.
/// </summary>
internal static class RouteChecks
{
    private const CallerKinds HttpCallers = CallerKinds.User | CallerKinds.Service;

    public static RouteDescriptor RequireBindable(IServiceProvider services, Type messageType, string pattern)
    {
        var table = services.GetService<RouteTable>()
            ?? throw new InvalidOperationException(
                $"Cannot map {messageType} at '{pattern}': Sinew is not registered. Call services.AddSinew() and the generated Add{{Module}}Module() before building the application.");

        var route = table.FindRoute(messageType)
            ?? throw new InvalidOperationException(
                $"Cannot map {messageType} at '{pattern}': it has no route. Check that it has a handler and that the generated Add{{Module}}Module() of its project is called.");
        var descriptor = route.Descriptor;

        if (descriptor.Access != AccessLevel.Protected)
        {
            throw new InvalidOperationException(
                $"Cannot map {messageType} at '{pattern}': it has no [Access] attribute, so it is internal and callable only in-process. Add [Access(Policy = \"...\")] to decide who may call it over HTTP.");
        }

        if ((descriptor.Callers & HttpCallers) == 0)
        {
            throw new InvalidOperationException(
                $"Cannot map {messageType} at '{pattern}': [Access] allows {descriptor.Callers}, but an HTTP request is always a User or Service caller. Add CallerKinds.User or CallerKinds.Service, or do not map it to HTTP.");
        }

        if (descriptor.Policy is not null && services.GetService<IServiceProviderIsService>()?.IsService(typeof(IAccessPolicyEvaluator)) != true)
        {
            throw new InvalidOperationException(
                $"Cannot map {messageType} at '{pattern}': it names policy '{descriptor.Policy}' but no IAccessPolicyEvaluator is registered, so every call would be denied. Call services.AddSinewAspNetCore().");
        }

        return descriptor;
    }
}
