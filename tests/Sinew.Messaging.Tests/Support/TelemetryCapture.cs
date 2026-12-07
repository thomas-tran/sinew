using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Sinew.Messaging.Tests;

/// <summary>
/// Everything a log provider is handed, as text: the formatted message, the structured values, the open scopes and the whole exception
/// (type, message, stack). A test that asserts "no secret appears" searches <see cref="Everything"/>, so a value cannot hide in a place the
/// formatted message does not show.
/// </summary>
internal sealed class LogCapture : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;

    public ConcurrentQueue<LogLine> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CaptureLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    public string Everything => string.Join('\n', Lines.Select(line => line.Text));

    public IReadOnlyList<LogLine> With(int eventId) => [.. Lines.Where(line => line.EventId == eventId)];

    internal sealed record LogLine(string Category, LogLevel Level, int EventId, string Text, string ExceptionType);

    private sealed class CaptureLogger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => owner._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new StringBuilder(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                foreach (var (key, value) in values)
                {
                    text.Append(' ').Append(key).Append('=').Append(value);
                }
            }

            owner._scopes?.ForEachScope(
                static (scope, builder) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                    {
                        foreach (var (key, value) in pairs)
                        {
                            builder.Append(' ').Append(key).Append('=').Append(value);
                        }
                    }
                    else
                    {
                        builder.Append(' ').Append(scope);
                    }
                },
                text);
            if (exception is not null)
            {
                text.Append(' ').Append(exception);
            }

            owner.Lines.Enqueue(new LogLine(category, logLevel, eventId.Id, text.ToString(), exception?.GetType().Name ?? string.Empty));
        }
    }
}

/// <summary>Collects every span the library starts, with its tags, events, baggage and status, as text a test can search.</summary>
internal sealed class ActivityCapture : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<string> _spans = new();

    public ActivityCapture()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Sinew", StringComparison.Ordinal),
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => _spans.Enqueue(Describe(activity)),
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<string> Spans => [.. _spans];

    public string Everything => string.Join('\n', _spans);

    public void Dispose() => _listener.Dispose();

    private static string Describe(Activity activity)
    {
        var text = new StringBuilder();
        text.Append(activity.OperationName).Append(' ').Append(activity.DisplayName).Append(' ').Append(activity.StatusDescription);
        foreach (var tag in activity.TagObjects)
        {
            text.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
        }

        foreach (var baggage in activity.Baggage)
        {
            text.Append(' ').Append(baggage.Key).Append('=').Append(baggage.Value);
        }

        foreach (var evt in activity.Events)
        {
            text.Append(' ').Append(evt.Name);
            foreach (var tag in evt.Tags)
            {
                text.Append(' ').Append(tag.Key).Append('=').Append(tag.Value);
            }
        }

        return text.ToString();
    }
}
