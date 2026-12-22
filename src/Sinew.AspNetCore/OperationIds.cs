using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;

namespace Sinew.AspNetCore;

/// <summary>Endpoint metadata of a mapped message: the route ID from the manifest, also reported as <c>route</c> in a problem.</summary>
internal sealed record RouteIdMetadata(string RouteId);

/// <summary>
/// Gives each mapped message its route ID as the default operation ID. An endpoint name would do the same, but routing requires those
/// to be unique, so mapping one message at two patterns would fail every request. Here the first mapping gets the ID and later ones
/// get none; <c>WithName</c> sets another.
/// </summary>
internal sealed class OperationIds : IApiDescriptionProvider
{
    public int Order => 0;

    public void OnProvidersExecuting(ApiDescriptionProviderContext context)
    {
    }

    public void OnProvidersExecuted(ApiDescriptionProviderContext context)
    {
        var used = context.Results.Select(NameOf).OfType<string>().ToHashSet();
        foreach (var description in context.Results)
        {
            if (NameOf(description) is null
                && description.ActionDescriptor.EndpointMetadata.OfType<RouteIdMetadata>().LastOrDefault() is { } route
                && used.Add(route.RouteId))
            {
                description.ActionDescriptor.AttributeRouteInfo = new AttributeRouteInfo { Name = route.RouteId };
            }
        }
    }

    private static string? NameOf(ApiDescription description) =>
        description.ActionDescriptor.AttributeRouteInfo?.Name
        ?? description.ActionDescriptor.EndpointMetadata.OfType<IEndpointNameMetadata>().LastOrDefault()?.EndpointName;
}
