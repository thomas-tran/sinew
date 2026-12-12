using System;
using Microsoft.AspNetCore.Http;

namespace Sinew.AspNetCore;

/// <summary>Reads and checks the <c>Idempotency-Key</c> header, and builds the receipt scope of a route and caller.</summary>
internal static class IdempotencyKey
{
    public const string Header = "Idempotency-Key";

    private const int MaxLength = 255;

    /// <summary>The key, or <see langword="null"/> when there is none and none is required.</summary>
    /// <param name="request">The request.</param>
    /// <param name="required">Whether a missing header is a failure.</param>
    /// <param name="failure">Set when the header is missing but required, repeated or malformed.</param>
    public static string? Read(HttpRequest request, bool required, out HttpFailure? failure)
    {
        failure = null;
        if (!request.Headers.TryGetValue(Header, out var values))
        {
            if (required)
            {
                failure = HttpFailure.BadRequest(Header, "Idempotency-Key is required on this route.");
            }

            return null;
        }

        if (values.Count != 1)
        {
            failure = HttpFailure.BadRequest(Header, "Send the Idempotency-Key header once.");
            return null;
        }

        var key = values.ToString();

        // Printable ASCII without spaces: the key is stored and compared as text, and control characters or look-alike
        // Unicode would make two keys that look the same differ.
        if (key.Length is 0 or > MaxLength || !IsPrintableAscii(key))
        {
            failure = HttpFailure.BadRequest(Header, $"Idempotency-Key must be 1 to {MaxLength} printable ASCII characters without spaces.");
            return null;
        }

        return key;
    }

    /// <summary>
    /// The receipt scope: the route and the caller. A key therefore means something only to the caller that sent it, and a replay never
    /// shows one caller another's response. The tenant is added by the executor.
    /// </summary>
    public static string Scope(string routeId, ICallerContext caller) =>
        $"http|{routeId}|{caller.Kind}|{caller.UserId ?? caller.ServiceId}|{caller.ActingFor}";

    private static bool IsPrintableAscii(string value)
    {
        foreach (var c in value)
        {
            if (c is < '!' or > '~')
            {
                return false;
            }
        }

        return true;
    }
}
