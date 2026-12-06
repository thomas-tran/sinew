using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging;

/// <summary>
/// The <see cref="ILogger"/> scope that puts a message's identifiers on every log entry written while it is handled or sent, so a
/// search by correlation ID finds the application's own logs and the framework's. Only identifiers go in: the business key and the
/// payload can hold personal data, and a log is kept longer and read by more people than a trace.
/// </summary>
internal static class MessagingLogScope
{
    public static IDisposable? Begin(ILogger? logger, EnvelopeHeader header, string? consumer = null)
    {
        if (logger is null)
        {
            return null;
        }

        var state = new List<KeyValuePair<string, object?>>(3) { new("MessageId", header.Id) };
        if (header.CorrelationId is { } correlation)
        {
            state.Add(new KeyValuePair<string, object?>("CorrelationId", correlation));
        }

        if (consumer is not null)
        {
            state.Add(new KeyValuePair<string, object?>("Consumer", consumer));
        }

        return logger.BeginScope(state);
    }
}
