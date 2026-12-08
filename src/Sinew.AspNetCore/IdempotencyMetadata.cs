using System;

namespace Sinew.AspNetCore;

/// <summary>Endpoint metadata set by <c>WithIdempotency</c>: the route stores a receipt for each Idempotency-Key.</summary>
/// <param name="RequireKey">Whether a request without the header is refused.</param>
/// <param name="Window">How long a receipt is kept, or <see langword="null"/> for the messaging default.</param>
internal sealed record IdempotencyMetadata(bool RequireKey, TimeSpan? Window);
