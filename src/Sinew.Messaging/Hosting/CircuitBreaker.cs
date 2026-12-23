using System;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// When the consumer host stops receiving for a subscription because its handlers keep failing, for example while a database or a remote
/// service is down. Set on <see cref="SubscriptionOptions.CircuitBreaker"/>. The messages stay in the broker and lose no delivery attempts.
/// </summary>
/// <remarks>
/// A delivery counts as failed when its handler, its <see cref="SubscriptionOptions.OnSucceeded"/> hook or the message store threw. A
/// message the consumer refuses (unreadable, no handler, <see cref="RejectMessageException"/>) and a duplicate do not count. Each host
/// instance counts its own deliveries.
/// </remarks>
public sealed class CircuitBreakerOptions
{
    /// <summary>The share of failed deliveries at which receiving is paused, above 0 and at most 1. Default 0.5.</summary>
    public double FailureRatio { get; set; } = 0.5;

    /// <summary>The fewest deliveries in <see cref="SamplingDuration"/> before the ratio is looked at, so one bad message in a quiet hour pauses nothing. Default 20.</summary>
    public int MinimumDeliveries { get; set; } = 20;

    /// <summary>How far back deliveries are counted. Default one minute.</summary>
    public TimeSpan SamplingDuration { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long receiving is paused. Afterwards the receiver starts again: the first delivery that succeeds ends the pause for good, and
    /// the first that fails starts another. Default 30 seconds.
    /// </summary>
    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Chooses the exceptions that count as failures, for example only those of the remote service. <see langword="null"/>, the default,
    /// counts all. An exception that does not count is left out of the ratio altogether.
    /// </summary>
    public Func<Exception, bool>? ShouldCount { get; set; }

    internal void Validate(string parameter)
    {
        if (!(FailureRatio > 0 && FailureRatio <= 1))
        {
            throw new ArgumentOutOfRangeException(parameter, FailureRatio, "CircuitBreaker.FailureRatio must be above 0 and at most 1.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(MinimumDeliveries, 1, parameter);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(SamplingDuration, TimeSpan.Zero, parameter);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(BreakDuration, TimeSpan.Zero, parameter);
    }
}

/// <summary>Counts the outcomes of one subscription and says when to pause it. The supervisor of the receiver does the pausing.</summary>
internal sealed class CircuitBreaker(CircuitBreakerOptions options, TimeProvider time)
{
    private const int BucketCount = 10;

    private enum State
    {
        Closed,
        Open,
        Trial,
    }

    private readonly object _gate = new();
    private readonly Bucket[] _buckets = new Bucket[BucketCount];
    private readonly long _origin = time.GetTimestamp();
    private TaskCompletionSource _opened = NewSignal();
    private State _state;

    public TimeSpan BreakDuration => options.BreakDuration;

    /// <summary>Completes when receiving must pause. <see cref="BeginTrial"/> replaces it.</summary>
    public Task Opened
    {
        get
        {
            lock (_gate)
            {
                return _opened.Task;
            }
        }
    }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            if (_state == State.Trial)
            {
                _state = State.Closed;
            }

            if (_state == State.Closed)
            {
                Current().Total++;
            }
        }
    }

    public void RecordFailure(Exception exception)
    {
        if (options.ShouldCount?.Invoke(exception) == false)
        {
            return;
        }

        lock (_gate)
        {
            if (_state == State.Open)
            {
                return;
            }

            ref var bucket = ref Current();
            bucket.Total++;
            bucket.Failed++;
            if (_state == State.Trial || IsOverLimit())
            {
                _state = State.Open;
                _opened.TrySetResult();
            }
        }
    }

    /// <summary>Called after the pause, before the receiver starts: the next outcome decides.</summary>
    public void BeginTrial()
    {
        lock (_gate)
        {
            _state = State.Trial;
            Array.Clear(_buckets);
            _opened = NewSignal();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private long Slot() => time.GetElapsedTime(_origin).Ticks / Math.Max(1, options.SamplingDuration.Ticks / BucketCount);

    private ref Bucket Current()
    {
        var slot = Slot();
        ref var bucket = ref _buckets[slot % BucketCount];
        if (bucket.Slot != slot)
        {
            bucket = new Bucket { Slot = slot };
        }

        return ref bucket;
    }

    private bool IsOverLimit()
    {
        var oldest = Slot() - BucketCount + 1;
        var total = 0L;
        var failed = 0L;
        foreach (var bucket in _buckets)
        {
            if (bucket.Slot >= oldest)
            {
                total += bucket.Total;
                failed += bucket.Failed;
            }
        }

        return total >= options.MinimumDeliveries && failed >= options.FailureRatio * total;
    }

    private struct Bucket
    {
        public long Slot;
        public long Total;
        public long Failed;
    }
}
