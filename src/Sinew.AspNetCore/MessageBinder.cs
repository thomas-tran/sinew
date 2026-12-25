using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;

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
/// Builds a message from route values, the query string (GET and DELETE) or the JSON body (POST, PUT and PATCH). It
/// assembles one JSON object and deserializes it with the message's <see cref="JsonTypeInfo{T}"/>, so binding uses the
/// same converters, required-member checks and source-generated metadata as any other System.Text.Json call, with no
/// reflection of its own. Properties are matched by their JSON name, without regard to case.
/// </summary>
internal sealed class MessageBinder<TMessage>
    where TMessage : IMessage
{
    private readonly JsonTypeInfo<TMessage> _typeInfo;
    private readonly bool _fromBody;
    private readonly int _maxDepth;

    private MessageBinder(JsonTypeInfo<TMessage> typeInfo, bool fromBody, int maxDepth)
    {
        _typeInfo = typeInfo;
        _fromBody = fromBody;
        _maxDepth = maxDepth;
    }

    /// <exception cref="InvalidOperationException">The message is not a JSON object, or the pattern names a parameter it has no property for.</exception>
    public static MessageBinder<TMessage> Create(JsonSerializerOptions options, string pattern, bool fromBody)
    {
        var typeInfo = JsonMetadata.For<TMessage>(options);
        if (typeInfo.Kind != JsonTypeInfoKind.Object)
        {
            throw new InvalidOperationException($"{typeof(TMessage)} must serialize as a JSON object to be bound from a request.");
        }

        RequireProperties(typeInfo, pattern);
        return new MessageBinder<TMessage>(typeInfo, fromBody, options.MaxDepth == 0 ? 64 : options.MaxDepth);
    }

    // A parameter nothing binds to would silently be ignored. Parameters of a route group's prefix are not visible here and are bound at runtime.
    private static void RequireProperties(JsonTypeInfo<TMessage> typeInfo, string pattern)
    {
        foreach (var parameter in RoutePatternFactory.Parse(pattern).Parameters)
        {
            if (!typeInfo.Properties.Any(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"Cannot map {typeof(TMessage)} at '{pattern}': route parameter {{{parameter.Name}}} has no property of that name. Properties: {string.Join(", ", typeInfo.Properties.Select(p => p.Name))}.");
            }
        }
    }

    /// <summary>What <see cref="BindAsync"/> reads from a request that matched <paramref name="pattern"/>, for the API description.</summary>
    /// <param name="pattern">The whole pattern, with the prefixes of the route groups.</param>
    public IEnumerable<RequestParameter> Describe(RoutePattern pattern)
    {
        foreach (var parameter in pattern.Parameters)
        {
            yield return RequestParameter.FromRoute(parameter.Name, Find(parameter.Name));
        }

        var unbound = _typeInfo.Properties.Where(p => IsDeserialized(p) && pattern.GetParameter(p.Name) is null).ToArray();
        if (!_fromBody)
        {
            foreach (var property in unbound.Where(p => JsonValues.IsQueryBindable(p.PropertyType)))
            {
                yield return RequestParameter.FromQuery(property);
            }
        }
        else if (unbound.Length > 0)
        {
            yield return RequestParameter.FromBody(typeof(TMessage), required: unbound.Any(p => p.IsRequired));
        }
    }

    // The serializer skips a value for a computed property.
    private static bool IsDeserialized(JsonPropertyInfo property) => property.Set is not null || property.AssociatedParameter is not null;

    /// <summary>
    /// A SHA-256 of the message serialized with its own type info. Two requests that bind to the same message hash alike, whatever
    /// their whitespace, property order or casing, so a client that re-serializes a retry is not reported as reusing its key.
    /// </summary>
    public byte[] Hash(TMessage message) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(message, _typeInfo));

    public async ValueTask<BindResult<TMessage>> BindAsync(HttpContext context, CancellationToken ct)
    {
        JsonDocument? body = null;
        try
        {
            if (_fromBody && HasBody(context.Request))
            {
                if (!context.Request.HasJsonContentType())
                {
                    return BindResult<TMessage>.Fail(new HttpFailure(StatusCodes.Status415UnsupportedMediaType, FailureKind.Invalid, "The request body must be application/json.", Code: "invalid"));
                }

                body = await JsonDocument.ParseAsync(context.Request.Body, new JsonDocumentOptions { MaxDepth = _maxDepth }, ct).ConfigureAwait(false);
            }

            return AssembleChecked(context.Request, body);
        }
        catch (JsonException ex)
        {
            // The serializer's message names CLR types and byte positions, so the client gets a fixed one; the key stays the JSON path.
            var path = ex.Path ?? "$";
            return BindResult<TMessage>.Fail(HttpFailure.BadRequest(path, path == "$" ? "The request body is not valid." : "The value is not valid."));
        }
        finally
        {
            body?.Dispose();
        }
    }

    // HTTP/2 and HTTP/3 stream a body with neither Content-Length nor Transfer-Encoding, so the server's own detection decides when the length is unknown.
    private static bool HasBody(HttpRequest request) => request.ContentLength switch
    {
        > 0 => true,
        0 => false,
        _ => request.HttpContext.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody ?? request.Headers.ContainsKey("Transfer-Encoding"),
    };

    // A converter, a validating constructor and a string that is not valid Unicode each throw their own type, always because of what the client sent.
    private BindResult<TMessage> AssembleChecked(HttpRequest request, JsonDocument? body)
    {
        try
        {
            return Assemble(request, body);
        }
#pragma warning disable CA1031 // Nothing here does I/O: the request is in memory, so any other exception is about its content.
        catch (Exception ex) when (ex is not (JsonException or OutOfMemoryException))
#pragma warning restore CA1031
        {
            throw new JsonException("The request could not be read.", ex);
        }
    }

    private BindResult<TMessage> Assemble(HttpRequest request, JsonDocument? body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        HttpFailure? failure;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            failure = body is null ? null : WriteBody(writer, body.RootElement, request.RouteValues);
            failure ??= WriteRouteValues(writer, request.RouteValues);
            if (failure is null && !_fromBody)
            {
                failure = WriteQuery(writer, request);
            }

            if (failure is null)
            {
                writer.WriteEndObject();
            }
        }

        if (failure is not null)
        {
            return BindResult<TMessage>.Fail(failure);
        }

        var message = JsonSerializer.Deserialize(buffer.WrittenSpan, _typeInfo);
        return message is null
            ? BindResult<TMessage>.Fail(HttpFailure.BadRequest("$", "The request could not be read."))
            : BindResult<TMessage>.Success(message);
    }

    // A body property that is also a route value must say the same thing; otherwise the request is ambiguous and is
    // refused instead of letting one source win silently. The route value is written afterwards, so the body copy is skipped.
    private HttpFailure? WriteBody(Utf8JsonWriter writer, JsonElement root, RouteValueDictionary routeValues)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return HttpFailure.BadRequest("$", "The request body must be a JSON object.");
        }

        foreach (var member in root.EnumerateObject())
        {
            var property = Find(member.Name);
            if (property is not null && routeValues.TryGetValue(property.Name, out var routeValue))
            {
                if (!SameValue(routeValue?.ToString(), member.Value, property.PropertyType))
                {
                    return HttpFailure.BadRequest(property.Name, "The value in the request body differs from the value in the route.");
                }

                continue;
            }

            member.WriteTo(writer);
        }

        return null;
    }

    private HttpFailure? WriteRouteValues(Utf8JsonWriter writer, RouteValueDictionary routeValues)
    {
        foreach (var property in _typeInfo.Properties)
        {
            if (routeValues.TryGetValue(property.Name, out var value) && value?.ToString() is { } text)
            {
                writer.WritePropertyName(property.Name);
                if (!JsonValues.TryWrite(writer, text, property.PropertyType))
                {
                    return HttpFailure.BadRequest(property.Name, "The value is not valid.");
                }
            }
        }

        return null;
    }

    // Only properties the route did not bind, and only simple values or arrays of them: a complex property has no
    // single way to be spelled in a query string, so it stays unbound instead of being guessed.
    private HttpFailure? WriteQuery(Utf8JsonWriter writer, HttpRequest request)
    {
        foreach (var property in _typeInfo.Properties)
        {
            if (request.RouteValues.ContainsKey(property.Name)
                || !request.Query.TryGetValue(property.Name, out var values)
                || !JsonValues.IsQueryBindable(property.PropertyType))
            {
                continue;
            }

            writer.WritePropertyName(property.Name);
            if (!JsonValues.TryWriteValues(writer, values, property.PropertyType))
            {
                return HttpFailure.BadRequest(property.Name, "The value is not valid.");
            }
        }

        return null;
    }

    private JsonPropertyInfo? Find(string jsonName)
    {
        foreach (var property in _typeInfo.Properties)
        {
            if (string.Equals(property.Name, jsonName, StringComparison.OrdinalIgnoreCase))
            {
                return property;
            }
        }

        return null;
    }

    // Guids have several spellings of one value; everything else is compared as the text the client wrote.
    private static bool SameValue(string? routeText, JsonElement bodyValue, Type propertyType)
    {
        var bodyText = bodyValue.ValueKind == JsonValueKind.String ? bodyValue.GetString() : bodyValue.GetRawText();
        if ((Nullable.GetUnderlyingType(propertyType) ?? propertyType) == typeof(Guid)
            && Guid.TryParse(routeText, out var fromRoute)
            && Guid.TryParse(bodyText, out var fromBody))
        {
            return fromRoute == fromBody;
        }

        return string.Equals(routeText, bodyText, StringComparison.Ordinal);
    }
}
