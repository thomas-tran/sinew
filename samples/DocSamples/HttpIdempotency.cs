using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Sinew;
using Sinew.AspNetCore;
using Sinew.Messaging;

namespace DocSamples.HttpIdempotency;

public sealed record SeatReservation(Guid ReservationId, string Event, int Count);

[Access(Callers = CallerKinds.User)]
public sealed record ReserveSeats(string Event, int Count) : ICommand<SeatReservation>;

public sealed class ReserveSeatsHandler : ICommandHandler<ReserveSeats, SeatReservation>
{
    public ValueTask<SeatReservation> HandleAsync(ReserveSeats command, CancellationToken ct) =>
        new(new SeatReservation(Guid.CreateVersion7(), command.Event, command.Count));
}

public static class Routes
{
    // #region idempotent-route
    public static void Map(IEndpointRouteBuilder app)
    {
        // A retry with the same Idempotency-Key and the same body gets the first response back, and the handler does not run again.
        app.MapCommand<ReserveSeats, SeatReservation>("/reservations")
            .WithIdempotency(requireKey: true, window: TimeSpan.FromHours(48));
    }
    // #endregion idempotent-route
}

public static class Setup
{
    // #region idempotency-options
    public static void Configure(SinewMessagingBuilder messaging)
    {
        messaging.ConfigureIdempotency(options =>
        {
            options.DefaultWindow = TimeSpan.FromHours(72);
            options.ConcurrentWait = TimeSpan.FromSeconds(5);
        });
    }
    // #endregion idempotency-options
}
