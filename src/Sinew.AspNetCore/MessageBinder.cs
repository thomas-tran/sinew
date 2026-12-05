using System;
using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Sinew.AspNetCore;

/// <summary>The message read from a request, or the reason it could not be read.</summary>
internal readonly struct BindResult<TMessage>
{
    private readonly TMessage? _message;

    private BindResult(TMessage? message, HttpFailure? failure)
    {
        _message = message;
        Failure = failure;
    }

    public HttpFailure? Failure { get; }

    public TMessage Message => _message is { } message
        ? message
        : throw new InvalidOperationException("The request did not bind to a message. Check Failure first.");

    public static BindResult<TMessage> Success(TMessage message) => new(message, null);

    public static BindResult<TMessage> Fail(HttpFailure failure) => new(default, failure);
}

/// <summary>
/// Builds a message from route values and the JSON body. It assembles one JSON object and deserializes it with the
/// message's <see cref="JsonTypeInfo{T}"/>, so binding uses the same converters, required-member checks and
/// source-generated metadata as any other System.Text.Json call, with no reflection of its own.
/// </summary>
internal sealed class MessageBinder<TMessage>
    where TMessage : IMessage
{
    private readonly JsonTypeInfo<TMessage> _typeInfo;
    private readonly int _maxDepth;

    private MessageBinder(JsonTypeInfo<TMessage> typeInfo, int maxDepth)
    {
        _typeInfo = typeInfo;
        _maxDepth = maxDepth;
    }

    public static MessageBinder<TMessage> Create(JsonSerializerOptions options)
    {
        var typeInfo = JsonMetadata.For<TMessage>(options);

        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            throw new InvalidOperationException($"{typeof(TMessage)} must serialize as a JSON object to be bound from a request.");
        }

        return new MessageBinder<TMessage>(typeInfo, options.MaxDepth == 0 ? 64 : options.MaxDepth);
    }

    public async ValueTask<BindResult<TMessage>> BindAsync(HttpContext context, CancellationToken ct)
    {
        JsonDocument? body = null;
        try
        {
            if (HasBody(context.Request))
            {
                if (!context.Request.HasJsonContentType())
                {
                    return BindResult<TMessage>.Fail(new HttpFailure(StatusCodes.Status415UnsupportedMediaType, FailureKind.Invalid, "The request body must be application/json."));
                }

                body = await ParseBodyAsync(context.Request, ct).ConfigureAwait(false);
            }

            return Assemble(context, body);
        }
        catch (JsonException ex)
        {
            return BindResult<TMessage>.Fail(HttpFailure.BadRequest(ex.Path ?? "$", ex.Message));
        }
        finally
        {
            body?.Dispose();
        }
    }

    private static bool HasBody(HttpRequest request) =>
        request.ContentLength > 0 || (request.ContentLength is null && request.Headers.ContainsKey("Transfer-Encoding"));

    private async Task<JsonDocument> ParseBodyAsync(HttpRequest request, CancellationToken ct) =>
        await JsonDocument.ParseAsync(request.Body, new JsonDocumentOptions { MaxDepth = _maxDepth }, ct).ConfigureAwait(false);

    private BindResult<TMessage> Assemble(HttpContext context, JsonDocument? body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (body is not null && !WriteBody(writer, body.RootElement, context.Request.RouteValues))
            {
                return BindResult<TMessage>.Fail(HttpFailure.BadRequest("$", "The request body must be a JSON object."));
            }

            WriteRouteValues(writer, context.Request.RouteValues);
            writer.WriteEndObject();
        }

        var message = JsonSerializer.Deserialize(buffer.WrittenSpan, _typeInfo);
        return message is null
            ? BindResult<TMessage>.Fail(HttpFailure.BadRequest("$", "The request could not be read."))
            : BindResult<TMessage>.Success(message);
    }

    // A route value wins over a body property of the same name; it is written afterwards, so the body copy is skipped.
    private bool WriteBody(Utf8JsonWriter writer, JsonElement root, RouteValueDictionary routeValues)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in root.EnumerateObject())
        {
            if (!IsBoundFromRoute(property.Name, routeValues))
            {
                property.WriteTo(writer);
            }
        }

        return true;
    }

    private bool IsBoundFromRoute(string jsonName, RouteValueDictionary routeValues)
    {
        foreach (var property in _typeInfo.Properties)
        {
            if (string.Equals(property.Name, jsonName, StringComparison.OrdinalIgnoreCase))
            {
                return routeValues.ContainsKey(property.Name);
            }
        }

        return false;
    }

    private void WriteRouteValues(Utf8JsonWriter writer, RouteValueDictionary routeValues)
    {
        foreach (var property in _typeInfo.Properties)
        {
            if (routeValues.TryGetValue(property.Name, out var value) && value?.ToString() is { } text)
            {
                writer.WritePropertyName(property.Name);
                JsonValues.Write(writer, text, property.PropertyType);
            }
        }
    }
}
