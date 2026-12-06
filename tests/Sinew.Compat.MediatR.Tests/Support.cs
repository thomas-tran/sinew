using System;
using System.Threading.Tasks;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using CompatTests.Shop;
using Sinew;
using Sinew.Testing;

namespace CompatTests;

internal static class ShopHost
{
    public static ValueTask<TestHost> StartAsync(
        Action<MediatRServiceConfiguration>? mediatr = null,
        Action<IServiceCollection>? services = null,
        Action<SinewOptions>? sinew = null) =>
        TestHost.StartAsync(
            modules: s => s.AddTestsModule(),
            configure: o =>
            {
                o.UseMediatRCompatibility(mediatr);
                sinew?.Invoke(o);
            },
            services: s =>
            {
                s.AddSingleton<ShopLog>();
                s.AddSingleton<AuditLog>();
                s.AddSingleton<ProductCatalog>();
                s.AddSingleton<TokenBox>();
                s.AddScoped<ScopeMarker>();
                services?.Invoke(s);
            });

    /// <summary>Runs <paramref name="run"/> in a DI scope with a caller, as a web request or a message consumer would.</summary>
    public static async Task<T> InScopeAsync<T>(this TestHost host, Func<IMediator, Task<T>> run)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCaller.System("compat-tests"));
        return await run(scope.ServiceProvider.GetRequiredService<IMediator>());
    }

    public static async Task InScopeAsync(this TestHost host, Func<IMediator, Task> run) =>
        await host.InScopeAsync(async mediator =>
        {
            await run(mediator);
            return 0;
        });
}
