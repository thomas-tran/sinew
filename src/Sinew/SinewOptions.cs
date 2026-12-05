using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;

namespace Sinew;

/// <summary>Options for the dispatcher. Configure through <see cref="ServiceCollectionExtensions.AddSinew"/>.</summary>
public sealed class SinewOptions
{
    private readonly List<Action<IServiceCollection>> _serviceRegistrations = [];
    private int _maxNestingDepth = 16;

    /// <summary>The deepest a handler may dispatch from within a handler. Stops accidental recursion. Default 16.</summary>
    public int MaxNestingDepth
    {
        get => _maxNestingDepth;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxNestingDepth = value;
        }
    }

    /// <summary>How handlers of events without <see cref="PublishStrategyAttribute"/> run. Default <see cref="PublishStrategy.Sequential"/>.</summary>
    public PublishStrategy DefaultPublishStrategy { get; set; } = PublishStrategy.Sequential;

    // The callback given to AddSinew only receives these options, so a companion package that must register services
    // (Sinew.Compat.MediatR) queues them here and AddSinew applies them once that callback has returned.
    internal void ConfigureServices(Action<IServiceCollection> register)
    {
        ArgumentNullException.ThrowIfNull(register);
        _serviceRegistrations.Add(register);
    }

    // Drains the queue: AddSinew may run several times against the same options and must not register twice.
    internal void ApplyServiceRegistrations(IServiceCollection services)
    {
        var pending = _serviceRegistrations.ToArray();
        _serviceRegistrations.Clear();
        foreach (var register in pending)
        {
            register(services);
        }
    }
}
