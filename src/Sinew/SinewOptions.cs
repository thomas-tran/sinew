using System;

namespace Sinew;

/// <summary>Options for the dispatcher. Configure through <see cref="ServiceCollectionExtensions.AddSinew"/>.</summary>
public sealed class SinewOptions
{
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
}
