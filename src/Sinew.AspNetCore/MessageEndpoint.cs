using System;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinew.Infrastructure;
using Sinew.Messaging;

namespace Sinew.AspNetCore;

/// <summary>The request delegate of one mapped message: bind, set the caller, dispatch, and write the result or the problem.</summary>
/// <typeparam name="TMessage">The command or query.</typeparam>
/// <typeparam name="TResult">The result, or <see cref="Unit"/> for a command that returns nothing (answered with 204).</typeparam>
internal sealed class MessageEndpoint<TMessage, TResult>(
    string routeId,
    MessageBinder<TMessage> binder,
    JsonTypeInfo<TResult>? resultType,
    Func<IDispatcher, TMessage, CancellationToken, ValueTask<DispatchResult<TResult>>> dispatch,
    bool showErrorDetail)
    where TMessage : IMessage
{
    // nginx's code for a client that closed the connection. Nobody reads the response, so it only labels logs and metrics.
    private const int ClientClosedRequest = 499;

    private const string ReplayedHeader = "Idempotent-Replayed";
    private const string JsonContentType = "application/json; charset=utf-8";

    // One second is a floor for a client's backoff; the first request is usually done by then, or the client learns it is still running.
    private const string RetryAfterSeconds = "1";

    public async Task HandleAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var authenticated = HttpCaller.IsAuthenticated(context.User);
        var caller = HttpCaller.From(
            context.User,
            RequestDeadline.From(context, context.RequestServices.GetRequiredService<TimeProvider>()),
            context.RequestServices.GetService<EntraAppOnlyPolicy>(),
            routeId);
        var accessor = context.RequestServices.GetRequiredService<ICallerContextAccessor>();
        if (caller is not null)
        {
            accessor.Set(caller);
        }
        else if (!accessor.HasCaller)
        {
            // The dispatcher would deny a request with no caller, so refuse it before spending work on its body.
            await ProblemWriter.WriteAsync(context, HttpFailure.Denied(authenticated), routeId).ConfigureAwait(false);
            return;
        }

        var bound = await binder.BindAsync(context, ct).ConfigureAwait(false);
        if (bound.Failure is { } bindFailure)
        {
            // Without a caller the route would deny the request, so do not tell it what is wrong with its input.
            await ProblemWriter.WriteAsync(context, caller is null ? HttpFailure.Denied(authenticated) : bindFailure, routeId).ConfigureAwait(false);
            return;
        }

        if (context.GetEndpoint()?.Metadata.GetMetadata<IdempotencyMetadata>() is { } idempotency && caller is not null)
        {
            await HandleIdempotentAsync(context, idempotency, caller, bound.Message, authenticated, ct).ConfigureAwait(false);
            return;
        }

        await RunPlainAsync(context, bound.Message, authenticated, ct).ConfigureAwait(false);
    }

    // Only callers reach this: an anonymous request takes the plain path and is denied there, so it never touches a receipt and a
    // key cannot be used to probe for another caller's requests. The receipt scope names the route and the caller (the tenant is added
    // by the executor), so a key is private to one caller on one route.
    private async Task HandleIdempotentAsync(
        HttpContext context, IdempotencyMetadata idempotency, ICallerContext caller, TMessage message, bool authenticated, CancellationToken ct)
    {
        var key = IdempotencyKey.Read(context.Request, idempotency.RequireKey, out var keyFailure);
        if (keyFailure is not null)
        {
            await ProblemWriter.WriteAsync(context, keyFailure, routeId).ConfigureAwait(false);
            return;
        }

        if (key is null)
        {
            // No key and none required: an ordinary request, with no receipt.
            await RunPlainAsync(context, message, authenticated, ct).ConfigureAwait(false);
            return;
        }

        var executor = context.RequestServices.GetService<IdempotentExecutor>();
        if (executor is null)
        {
            context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger<MessageEndpoint<TMessage, TResult>>().IdempotencyNotConfigured(routeId);
            await ProblemWriter.WriteAsync(
                context,
                new HttpFailure(StatusCodes.Status500InternalServerError, FailureKind.Error, showErrorDetail ? "The route uses WithIdempotency() but AddSinewMessaging() was not called." : null),
                routeId).ConfigureAwait(false);
            return;
        }

        DispatchProblem? problem = null;
        IdempotencyResult outcome;
        try
        {
            outcome = await executor.ExecuteAsync(
                IdempotencyKey.Scope(routeId, caller),
                key,
                binder.Hash(message),
                async token =>
                {
                    var result = await dispatch(context.RequestServices.GetRequiredService<IDispatcher>(), message, token).ConfigureAwait(false);
                    if (result.Problem is { } failed)
                    {
                        // Declining rolls back the receipt and anything the handler staged, so the client may retry with the same key.
                        problem = failed;
                        return null;
                    }

                    return resultType is null
                        ? StoredResponse.Encode(StatusCodes.Status204NoContent, null, [])
                        : StoredResponse.Encode(StatusCodes.Status200OK, JsonContentType, JsonSerializer.SerializeToUtf8Bytes(result.Value!, resultType));
                },
                idempotency.Window,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            context.Response.StatusCode = ClientClosedRequest;
            return;
        }

        switch (outcome.Status)
        {
            case IdempotencyStatus.Executed:
                await StoredResponse.WriteAsync(context.Response, outcome.Result!.Value, ct).ConfigureAwait(false);
                break;
            case IdempotencyStatus.Replayed:
                await ReplayAsync(context, message, outcome.Result!.Value, authenticated, ct).ConfigureAwait(false);
                break;
            case IdempotencyStatus.RequestMismatch:
                await ProblemWriter.WriteAsync(
                    context,
                    new HttpFailure(StatusCodes.Status409Conflict, FailureKind.Conflict, "The Idempotency-Key was already used with a different request.", Code: "idempotency-key-reused"),
                    routeId).ConfigureAwait(false);
                break;
            case IdempotencyStatus.InProgress:
                context.Response.Headers.RetryAfter = RetryAfterSeconds;
                await ProblemWriter.WriteAsync(
                    context,
                    new HttpFailure(StatusCodes.Status409Conflict, FailureKind.Conflict, "A request with this Idempotency-Key is still being processed. Retry shortly.", Code: "idempotency-key-in-flight"),
                    routeId).ConfigureAwait(false);
                break;
            default:
                await ProblemWriter.WriteAsync(context, HttpFailure.From(problem!, authenticated, showErrorDetail), routeId).ConfigureAwait(false);
                break;
        }
    }

    // The stored response skips the dispatch, so the access steps of one run here: a caller whose access was withdrawn since the first
    // request gets the denial, not the response. Validation is not repeated, because the request hash matches the one that passed it.
    private async Task ReplayAsync(HttpContext context, TMessage message, ReadOnlyMemory<byte> stored, bool authenticated, CancellationToken ct)
    {
        DispatchProblem? denied;
        try
        {
            denied = await context.RequestServices.GetRequiredService<IAccessCheck>().CheckAccessAsync(message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            context.Response.StatusCode = ClientClosedRequest;
            return;
        }

        if (denied is not null)
        {
            await ProblemWriter.WriteAsync(context, HttpFailure.From(denied, authenticated, showErrorDetail), routeId).ConfigureAwait(false);
            return;
        }

        context.Response.Headers[ReplayedHeader] = "true";
        await StoredResponse.WriteAsync(context.Response, stored, ct).ConfigureAwait(false);
    }

    private async Task RunPlainAsync(HttpContext context, TMessage message, bool authenticated, CancellationToken ct)
    {
        DispatchResult<TResult> result;
        try
        {
            result = await dispatch(context.RequestServices.GetRequiredService<IDispatcher>(), message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            context.Response.StatusCode = ClientClosedRequest;
            return;
        }

        await WriteAsync(context, result, authenticated, ct).ConfigureAwait(false);
    }

    private async Task WriteAsync(HttpContext context, DispatchResult<TResult> result, bool authenticated, CancellationToken ct)
    {
        if (result.Problem is { } problem)
        {
            await ProblemWriter.WriteAsync(context, HttpFailure.From(problem, authenticated, showErrorDetail), routeId).ConfigureAwait(false);
        }
        else if (resultType is null)
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        else
        {
            // Value is null only when the handler returned null, which the type info writes as JSON null.
            await context.Response.WriteAsJsonAsync(result.Value!, resultType, contentType: null, ct).ConfigureAwait(false);
        }
    }
}
