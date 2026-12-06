using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Sinew.Messaging.Tests.Batching;

public class LeaseKeeperTests
{
    private sealed class CountingReceived : IReceivedMessage
    {
        private readonly System.Threading.Channels.Channel<bool> _renewed = System.Threading.Channels.Channel.CreateUnbounded<bool>();
        private int _renewals;

        public Exception? Failure { get; set; }

        public int Renewals => Volatile.Read(ref _renewals);

        public ValueTask CompleteAsync(CancellationToken ct) => default;

        public ValueTask RetryLaterAsync(TimeSpan? delay, CancellationToken ct) => default;

        public ValueTask RejectAsync(string reason, CancellationToken ct) => default;

        public ValueTask RenewLeaseAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _renewals);
            _renewed.Writer.TryWrite(true);
            return Failure is { } failure ? throw failure : default;
        }

        public async Task NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _renewed.Reader.ReadAsync(guard.Token);
        }
    }

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Every_held_message_is_renewed_on_each_interval()
    {
        var time = new FakeTimeProvider();
        var keeper = new LeaseKeeper(time, Interval, null, "c");
        var a = new CountingReceived();
        var b = new CountingReceived();
        keeper.Add(a);
        keeper.Add(b);

        time.Advance(Interval);
        await a.NextAsync();
        await b.NextAsync();
        time.Advance(Interval);
        await a.NextAsync();
        await b.NextAsync();

        Assert.Equal(2, a.Renewals);
        Assert.Equal(2, b.Renewals);
    }

    [Fact]
    public async Task A_removed_message_is_not_renewed_and_the_loop_ends_when_nothing_is_held()
    {
        var time = new FakeTimeProvider();
        var keeper = new LeaseKeeper(time, Interval, null, "c");
        var a = new CountingReceived();
        keeper.Add(a);
        time.Advance(Interval);
        await a.NextAsync();

        keeper.Remove(a);
        time.Advance(Interval);
        await keeper.WhenIdleAsync();

        Assert.Equal(1, a.Renewals);
    }

    [Fact]
    public async Task A_message_added_after_the_loop_ended_starts_a_new_one()
    {
        var time = new FakeTimeProvider();
        var keeper = new LeaseKeeper(time, Interval, null, "c");
        var first = new CountingReceived();
        keeper.Add(first);
        keeper.Remove(first);
        time.Advance(Interval);
        await keeper.WhenIdleAsync();

        var second = new CountingReceived();
        keeper.Add(second);
        time.Advance(Interval);
        await second.NextAsync();

        Assert.Equal(1, second.Renewals);
    }

    [Fact]
    public async Task A_failing_renewal_does_not_stop_the_loop_or_the_other_messages()
    {
        var time = new FakeTimeProvider();
        var keeper = new LeaseKeeper(time, Interval, null, "c");
        var failing = new CountingReceived { Failure = new InvalidOperationException("lock lost") };
        var healthy = new CountingReceived();
        keeper.Add(failing);
        keeper.Add(healthy);

        time.Advance(Interval);
        await healthy.NextAsync();
        time.Advance(Interval);
        await healthy.NextAsync();

        Assert.Equal(2, failing.Renewals);
    }
}
