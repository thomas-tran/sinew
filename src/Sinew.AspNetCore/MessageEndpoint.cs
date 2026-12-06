using System;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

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

    public async Task HandleAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var authenticated = HttpCaller.IsAuthenticated(context.User);
        var caller = HttpCaller.From(context.User, RequestDeadline.From(context, context.RequestServices.GetRequiredService<TimeProvider>()));
        if (caller is not null)
        {
            context.RequestServices.GetRequiredService<ICallerContextAccessor>().Set(caller);
        }

        var bound = await binder.BindAsync(context, ct).ConfigureAwait(false);
        if (bound.Failure is { } bindFailure)
        {
            // Without a caller the route would deny the request, so do not tell it what is wrong with its input.
            await ProblemWriter.WriteAsync(context, caller is null ? HttpFailure.Denied(authenticated) : bindFailure, routeId).ConfigureAwait(false);
            return;
        }

        DispatchResult<TResult> result;
        try
        {
            result = await dispatch(context.RequestServices.GetRequiredService<IDispatcher>(), bound.Message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            context.Response.StatusCode = ClientClosedRequest;
            return;
        }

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
