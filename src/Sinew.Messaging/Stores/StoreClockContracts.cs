using System;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Messaging;

/// <summary>
/// An optional capability of an <see cref="IMessageStore"/> on a database server: the server's own clock. The store does not use it for
/// leases or due times, which follow the <see cref="TimeProvider"/> of the calling host. The host compares the two to find a host whose
/// clock is wrong (<see cref="MessagingHostOptions.ClockProbeInterval"/>).
/// </summary>
public interface IStoreClock
{
    /// <summary>Reads the clock of the database server. One round trip that touches no table.</summary>
    /// <param name="ct">Cancels the query.</param>
    /// <returns>The server's current time.</returns>
    ValueTask<DateTimeOffset> GetStoreTimeAsync(CancellationToken ct);
}
