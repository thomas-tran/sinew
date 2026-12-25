using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Store.CosmosDb.Tests;

/// <summary>What happens to one request between the Cosmos DB client and the emulator.</summary>
/// <param name="request">The request.</param>
/// <param name="send">Sends it to the emulator.</param>
/// <returns>What the client receives.</returns>
public delegate Task<HttpResponseMessage> Fault(HttpRequestMessage request, Func<Task<HttpResponseMessage>> send);

/// <summary>Sits between the Cosmos DB client and the emulator, so a test can lose, refuse or delay a request at the HTTP level.</summary>
public sealed class FaultHandler : DelegatingHandler
{
    private Fault? _script;

    /// <summary>Runs for every request while it is set.</summary>
    public Fault? Script
    {
        get => Volatile.Read(ref _script);
        set => Volatile.Write(ref _script, value);
    }

    /// <summary>Whether the request is a transactional batch.</summary>
    /// <param name="request">The request.</param>
    /// <returns><see langword="true"/> for a batch.</returns>
    public static bool IsBatch(HttpRequestMessage request) => request.Headers.Contains("x-ms-cosmos-is-batch-request");

    /// <summary>Whether the request creates one document.</summary>
    /// <param name="request">The request.</param>
    /// <returns><see langword="true"/> for a create.</returns>
    public static bool IsCreate(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && !IsBatch(request) && !request.Headers.Contains("x-ms-documentdb-isquery") && !request.Headers.Contains("x-ms-documentdb-query")
        && request.RequestUri!.AbsolutePath.EndsWith("/docs", StringComparison.Ordinal) && request.Content?.Headers.ContentType?.MediaType != "application/query+json";

    /// <summary>Applies <paramref name="fault"/> to the first <paramref name="times"/> requests that match, and lets the rest through.</summary>
    /// <param name="times">How many.</param>
    /// <param name="match">Which.</param>
    /// <param name="fault">What happens to them.</param>
    /// <returns>Counts the requests that matched.</returns>
    public Func<int> Fail(int times, Predicate<HttpRequestMessage> match, Fault fault)
    {
        var seen = 0;
        Script = (request, send) => match(request) && Interlocked.Increment(ref seen) <= times ? fault(request, send) : send();
        return () => Volatile.Read(ref seen);
    }

    /// <summary>The service applies the request and the connection breaks before the answer arrives.</summary>
    /// <param name="request">The request.</param>
    /// <param name="send">Sends it.</param>
    /// <returns>Never.</returns>
    public static async Task<HttpResponseMessage> LoseResponse(HttpRequestMessage request, Func<Task<HttpResponseMessage>> send)
    {
        using var applied = await send();
        throw new HttpRequestException("The connection was reset (injected).");
    }

    /// <summary>The service applies the request, and a proxy answers that it timed out.</summary>
    /// <param name="request">The request.</param>
    /// <param name="send">Sends it.</param>
    /// <returns>408.</returns>
    public static async Task<HttpResponseMessage> TimeOutAfterApplying(HttpRequestMessage request, Func<Task<HttpResponseMessage>> send)
    {
        using var applied = await send();
        return Answer(request, HttpStatusCode.RequestTimeout);
    }

    /// <summary>The request never reaches the service.</summary>
    /// <param name="request">The request.</param>
    /// <param name="send">Not called.</param>
    /// <returns>408.</returns>
    public static Task<HttpResponseMessage> TimeOutBeforeApplying(HttpRequestMessage request, Func<Task<HttpResponseMessage>> send) =>
        Task.FromResult(Answer(request, HttpStatusCode.RequestTimeout));

    /// <summary>The partition is out of request units.</summary>
    /// <param name="request">The request.</param>
    /// <param name="send">Not called.</param>
    /// <returns>429.</returns>
    public static Task<HttpResponseMessage> Throttle(HttpRequestMessage request, Func<Task<HttpResponseMessage>> send)
    {
        var response = Answer(request, HttpStatusCode.TooManyRequests);
        response.Headers.Add("x-ms-retry-after-ms", "1");
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Script is { } script
            ? script(request, () => base.SendAsync(request, cancellationToken))
            : base.SendAsync(request, cancellationToken);
    }

    private static HttpResponseMessage Answer(HttpRequestMessage request, HttpStatusCode status) => new(status)
    {
        RequestMessage = request,
        Content = new StringContent("""{"code":"Injected","message":"Injected by the test."}""", Encoding.UTF8, "application/json"),
    };
}
