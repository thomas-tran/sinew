using System;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Sinew.AspNetCore;

/// <summary>
/// Derives the deadline of a request from the ASP.NET Core request timeout that applies to its endpoint, so work the
/// client will no longer wait for is refused at admission and reaches the handlers as a deadline they can honour.
/// </summary>
internal static class RequestDeadline
{
    /// <summary>
    /// The deadline, or <see langword="null"/> when no request timeout applies. The timeout middleware starts the timer, so the
    /// deadline is only reported when it is running; a policy configured without <c>UseRequestTimeouts()</c> does nothing.
    /// </summary>
    public static DateTimeOffset? From(HttpContext context, TimeProvider time) =>
        context.Features.Get<IHttpRequestTimeoutFeature>() is not null && TimeoutOf(context) is { } timeout
            ? time.GetUtcNow() + timeout
            : null;

    private static TimeSpan? TimeoutOf(HttpContext context)
    {
        var metadata = context.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<DisableRequestTimeoutAttribute>() is not null)
        {
            return null;
        }

        // WithRequestTimeout(TimeSpan) adds a policy as metadata; [RequestTimeout] and WithRequestTimeout("name") add the attribute.
        if (metadata?.GetMetadata<RequestTimeoutPolicy>() is { } endpointPolicy)
        {
            return endpointPolicy.Timeout;
        }

        var options = context.RequestServices.GetService<IOptions<RequestTimeoutOptions>>()?.Value;
        return metadata?.GetMetadata<RequestTimeoutAttribute>() is { } endpointTimeout
            ? endpointTimeout.Timeout ?? NamedPolicyTimeout(options, endpointTimeout.PolicyName)
            : options?.DefaultPolicy?.Timeout;
    }

    private static TimeSpan? NamedPolicyTimeout(RequestTimeoutOptions? options, string? policyName) =>
        policyName is not null && options is not null && options.Policies.TryGetValue(policyName, out var policy)
            ? policy.Timeout
            : null;
}
