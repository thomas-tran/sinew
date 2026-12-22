using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;

namespace Sinew;

/// <summary>
/// Creates scopes that act as the system, for code that no user or message started: a background service, start-up code or a job.
/// </summary>
public static class SystemScopeExtensions
{
    /// <summary>
    /// Creates a scope whose caller is <see cref="CallerContext.System(string)"/>, and writes the reason to the <c>Sinew.Audit</c>
    /// log category. Dispose the scope when the work is done; create a new one for every run.
    /// </summary>
    /// <param name="scopes">The scope factory.</param>
    /// <param name="reason">Why the system acts, for example the job name. A constant: never personal data, because it is logged.</param>
    /// <returns>The scope. Resolve <see cref="IDispatcher"/> from it.</returns>
    /// <exception cref="ArgumentException">The reason is missing or blank.</exception>
    /// <exception cref="InvalidOperationException">Sinew is not registered.</exception>
    /// <remarks>
    /// The scope does not act for the user of the current request. In a request, dispatch with the caller of the request instead.
    /// </remarks>
    public static AsyncServiceScope CreateSystemScope(this IServiceScopeFactory scopes, string reason)
    {
        ArgumentNullException.ThrowIfNull(scopes);

        var caller = CallerContext.System(reason);
        var scope = scopes.CreateAsyncScope();
        try
        {
            scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(caller);
            scope.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("Sinew.Audit").SystemScopeCreated(reason);
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <inheritdoc cref="CreateSystemScope(IServiceScopeFactory, string)"/>
    /// <param name="services">The service provider, for example <c>host.Services</c>.</param>
    /// <param name="reason">Why the system acts, for example the job name. A constant: never personal data, because it is logged.</param>
    public static AsyncServiceScope CreateSystemScope(this IServiceProvider services, string reason)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetRequiredService<IServiceScopeFactory>().CreateSystemScope(reason);
    }
}
