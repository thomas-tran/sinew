using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew.Messaging;

/// <summary>The DI scope a handler of the consumer host runs in: the one its transaction lives in when the store offers it, else a new one.</summary>
internal readonly struct DeliveryScope : IAsyncDisposable
{
    private readonly AsyncServiceScope? _own;

    private DeliveryScope(IServiceProvider services, AsyncServiceScope? own)
    {
        Services = services;
        _own = own;
    }

    public IServiceProvider Services { get; }

    public static DeliveryScope For(IStoreTransaction? transaction, IServiceScopeFactory scopes)
    {
        if (transaction is IScopedStoreTransaction { Services: { } shared })
        {
            return new DeliveryScope(shared, own: null);
        }

        var own = scopes.CreateAsyncScope();
        return new DeliveryScope(own.ServiceProvider, own);
    }

    public ValueTask DisposeAsync() => _own?.DisposeAsync() ?? default;
}
