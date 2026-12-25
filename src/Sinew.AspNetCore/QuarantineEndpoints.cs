using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.AspNetCore;

/// <summary>One quarantined message as the operator endpoints return it. The payload and the envelope are never part of it.</summary>
internal sealed record QuarantineItem(
    string QuarantineId,
    string Consumer,
    string? Tenant,
    string? MessageId,
    string Reason,
    string? Description,
    int DeliveryCount,
    string Status,
    DateTimeOffset QuarantinedAt,
    DateTimeOffset? ResolvedAt,
    string? ResolvedBy,
    string? ResolutionNote);

internal sealed record ReplayResponse(string Outcome);

internal sealed record DiscardRequest(string? Note);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(QuarantineItem))]
[JsonSerializable(typeof(QuarantineItem[]))]
[JsonSerializable(typeof(ReplayResponse))]
[JsonSerializable(typeof(DiscardRequest))]
internal sealed partial class QuarantineJson : JsonSerializerContext;

/// <summary>The handlers behind <see cref="SinewQuarantineEndpointRouteBuilderExtensions.MapSinewQuarantine"/>.</summary>
internal static class QuarantineEndpoints
{
    private const string RouteName = "Sinew.Quarantine";

    internal const int DefaultMax = 100;
    internal const int MaxMax = 1000;
    internal const int MaxNoteLength = 1000;

    // A discard body is a note of at most MaxNoteLength characters; even with every character escaped it fits.
    private const int MaxBodyBytes = 8 * 1024;

    public static void Map(RouteGroupBuilder group, string policy)
    {
        group.MapGet(string.Empty, Guarded(ListAsync, policy));
        group.MapGet("/{id}", Guarded(ShowAsync, policy));
        group.MapPost("/{id}/replay", Guarded(SameOrigin(ReplayAsync), policy));
        group.MapPost("/{id}/discard", Guarded(SameOrigin(DiscardAsync), policy));
    }

    // The authorization middleware already applied the policy, unless the endpoint also carries AllowAnonymous metadata (from an outer
    // group, say), which makes the middleware skip every policy. The handler checks again so that metadata cannot open these endpoints.
    private static RequestDelegate Guarded(RequestDelegate handler, string policy) => async context =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var authorization = context.RequestServices.GetRequiredService<IAuthorizationService>();
        if ((await authorization.AuthorizeAsync(context.User, policy).ConfigureAwait(false)).Succeeded)
        {
            await handler(context).ConfigureAwait(false);
            return;
        }

        AccessDenial.Report(context, RouteName, AccessDenial.PolicyDenied);
        await ProblemWriter.WriteAsync(context, HttpFailure.Denied(HttpCaller.IsAuthenticated(context.User)), RouteName).ConfigureAwait(false);
    };

    // A page on another origin can make a browser post here with the operator's cookie. It cannot add an Authorization header without this
    // service allowing it through CORS, so a request that has one was meant. Tools that are not browsers do not send Sec-Fetch-Site.
    private static RequestDelegate SameOrigin(RequestDelegate handler) => async context =>
    {
        var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site is "" or "same-origin" or "none" || context.Request.Headers.ContainsKey("Authorization"))
        {
            await handler(context).ConfigureAwait(false);
            return;
        }

        AccessDenial.Report(context, RouteName, AccessDenial.CrossSiteRequest);
        await TypedResults.Problem(
            detail: "The request came from a page of another origin and carries no Authorization header, so it could have been forged. Call this endpoint from its own origin, or with a token.",
            statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context).ConfigureAwait(false);
    };

    /// <summary>The HTTP status of a replay outcome. A replay that ran but did not succeed is still a 200: the body says what happened.</summary>
    internal static int StatusOf(ReplayOutcome outcome) => outcome switch
    {
        ReplayOutcome.Handled or ReplayOutcome.StillFailing or ReplayOutcome.Released => StatusCodes.Status200OK,
        ReplayOutcome.NotFound => StatusCodes.Status404NotFound,
        ReplayOutcome.NotActive or ReplayOutcome.UnknownConsumer or ReplayOutcome.Unreadable or ReplayOutcome.AlreadyInOutbox => StatusCodes.Status409Conflict,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "This replay outcome has no HTTP status."),
    };

    private static async Task ListAsync(HttpContext context)
    {
        if (!TryReadQuery(context.Request.Query, out var query, out var errors))
        {
            await TypedResults.ValidationProblem(errors).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var records = await Service(context).ListAsync(query, context.RequestAborted).ConfigureAwait(false);
        await context.Response.WriteAsJsonAsync([.. records.Select(ToItem)], QuarantineJson.Default.QuarantineItemArray, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task ShowAsync(HttpContext context)
    {
        var id = Id(context);
        var record = await Service(context).GetAsync(id, context.RequestAborted).ConfigureAwait(false);
        if (record is null)
        {
            await NotFoundAsync(context, $"There is no quarantined message '{id}'.").ConfigureAwait(false);
            return;
        }

        await context.Response.WriteAsJsonAsync(ToItem(record), QuarantineJson.Default.QuarantineItem, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task ReplayAsync(HttpContext context)
    {
        if (Actor(context.User) is not { } actor)
        {
            await NoActorAsync(context).ConfigureAwait(false);
            return;
        }

        var outcome = await Service(context).ReplayAsync(Id(context), actor, context.RequestAborted).ConfigureAwait(false);
        context.Response.StatusCode = StatusOf(outcome);
        await context.Response.WriteAsJsonAsync(new ReplayResponse(outcome.ToString()), QuarantineJson.Default.ReplayResponse, cancellationToken: context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task DiscardAsync(HttpContext context)
    {
        if (Actor(context.User) is not { } actor)
        {
            await NoActorAsync(context).ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyAsync(context.Request.Body, context.RequestAborted).ConfigureAwait(false);
        if (!TryReadNote(body, out var note, out var errors))
        {
            await TypedResults.ValidationProblem(errors).ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        var id = Id(context);
        if (await Service(context).DiscardAsync(id, actor, note, context.RequestAborted).ConfigureAwait(false))
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        await NotFoundAsync(context, $"There is no active quarantined message '{id}': it does not exist or was already resolved.").ConfigureAwait(false);
    }

    // A body marks this 404 as the endpoint's own answer. A client that called the wrong URL gets a bare 404 from the router.
    private static Task NotFoundAsync(HttpContext context, string detail) =>
        TypedResults.Problem(detail: detail, statusCode: StatusCodes.Status404NotFound).ExecuteAsync(context);

    private static QuarantineService Service(HttpContext context) => context.RequestServices.GetRequiredService<QuarantineService>();

    // Every endpoint of this group has an {id} segment.
    private static string Id(HttpContext context) => (string)context.Request.RouteValues["id"]!;

    // The subject is what Sinew records as the actor. A caller with no subject is refused instead of recorded as "unknown": an audit
    // trail that cannot say who replayed a message is worse than a refusal.
    private static string? Actor(ClaimsPrincipal user)
    {
        foreach (var identity in user.Identities)
        {
            if (!identity.IsAuthenticated)
            {
                continue;
            }

            var subject = identity.FindFirst(ClaimNames.Subject)?.Value ?? identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrWhiteSpace(subject))
            {
                return subject;
            }
        }

        return null;
    }

    private static Task NoActorAsync(HttpContext context)
    {
        AccessDenial.Report(context, RouteName, AccessDenial.NoSubject);
        return TypedResults.Problem(
            detail: "The caller has no 'sub' claim, so the replay or discard could not be recorded against anyone. Sign in with an identity that has a subject.",
            statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(context);
    }

    private static QuarantineItem ToItem(QuarantineRecord record) => new(
        record.Entry.QuarantineId,
        record.Entry.Consumer,
        record.Entry.Tenant,
        record.Entry.MessageId,
        record.Entry.Reason,
        record.Entry.Description,
        record.Entry.DeliveryCount,
        record.Status.ToString().ToLowerInvariant(),
        record.QuarantinedAt,
        record.ResolvedAt,
        record.ResolvedBy,
        record.ResolutionNote);

    private static bool TryReadQuery(IQueryCollection query, out QuarantineQuery result, out Dictionary<string, string[]> errors)
    {
        errors = [];
        QuarantineStatus? status = QuarantineStatus.Active;
        if (query.TryGetValue("status", out var rawStatus))
        {
            if (string.Equals(rawStatus, "all", StringComparison.OrdinalIgnoreCase))
            {
                status = null;
            }
            else if (ParseStatus(rawStatus.ToString()) is { } parsed)
            {
                status = parsed;
            }
            else
            {
                errors["status"] = ["Use active, replayed, discarded or all."];
            }
        }

        var max = DefaultMax;
        if (query.TryGetValue("max", out var rawMax)
            && (!int.TryParse(rawMax, NumberStyles.None, CultureInfo.InvariantCulture, out max) || max is < 1 or > MaxMax))
        {
            errors["max"] = [$"Use a whole number from 1 to {MaxMax}."];
        }

        result = new QuarantineQuery
        {
            Consumer = Text(query, "consumer"),
            Reason = Text(query, "reason"),

            // An empty tenant is meaningful: it selects the records that have none. An absent one means every tenant.
            Tenant = query.TryGetValue("tenant", out var tenant) ? tenant.ToString() : null,
            Status = status,
            MaxRecords = max,
            IncludeEnvelopeAndPayload = false,
        };
        return errors.Count == 0;
    }

    // Enum.TryParse would also take a number or a comma list, which are not statuses.
    private static QuarantineStatus? ParseStatus(string text)
    {
        foreach (var status in Enum.GetValues<QuarantineStatus>())
        {
            if (string.Equals(status.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                return status;
            }
        }

        return null;
    }

    private static string? Text(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value.ToString() : null;

    private static async Task<byte[]?> ReadBodyAsync(Stream body, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        int read;
        while ((read = await body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static bool TryReadNote(byte[]? body, out string? note, out Dictionary<string, string[]> errors)
    {
        note = null;
        errors = [];
        if (body is null)
        {
            errors["body"] = [$"The request body is larger than {MaxBodyBytes} bytes."];
            return false;
        }

        if (body.Length == 0)
        {
            return true;
        }

        try
        {
            note = JsonSerializer.Deserialize(body, QuarantineJson.Default.DiscardRequest)?.Note;
        }
        catch (JsonException)
        {
            errors["body"] = ["The body is not valid JSON. Send {\"note\":\"why\"} or no body."];
            return false;
        }

        if (note is { Length: > MaxNoteLength })
        {
            errors["note"] = [$"The note is longer than {MaxNoteLength} characters."];
            return false;
        }

        return true;
    }
}
