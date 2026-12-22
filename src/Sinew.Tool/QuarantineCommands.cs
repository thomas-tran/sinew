using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Sinew.Tool;

/// <summary>
/// <c>sinew quarantine</c>: lists, reads, replays and discards the messages a service parked, by calling the endpoints the service maps with
/// <c>MapSinewQuarantine</c>. The tool never runs the service's code and never sees its store: the service replays the message through its own
/// handlers and records who asked from the caller's token.
/// </summary>
internal sealed class QuarantineCommands(HttpMessageHandler? handler, Func<string, string?> environment)
{
    private const string DefaultTokenVariable = "SINEW_TOKEN";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly string[] ValueOptions = ["--url", "--consumer", "--reason", "--tenant", "--status", "--max", "--note", "--token-env"];
    private static readonly string[] FlagOptions = ["--json"];

    internal const string CommandSummary = """
          sinew quarantine list [--consumer <name>] [--reason <code>] [--tenant <id>] [--status active|replayed|discarded|all] [--max <n>] [--json] --url <endpoint>
          sinew quarantine show <id> [--json] --url <endpoint>
          sinew quarantine replay <id> --url <endpoint>
          sinew quarantine discard <id> [--note <text>] --url <endpoint>
        """;

    internal const string Usage = $"""
        Usage:
        {CommandSummary}
        """;

    private sealed record Response(HttpStatusCode Status, string Body, string? MediaType, Uri? Location)
    {
        public int Code => (int)Status;

        public bool IsProblem => string.Equals(MediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error)
    {
        if (args.Length == 0)
        {
            throw new ToolException($"Name a quarantine command.{Environment.NewLine}{Usage}");
        }

        if (args.Contains("--token"))
        {
            throw new ToolException($"There is no --token option: a token on the command line ends up in shell history and in process listings. Set the environment variable {DefaultTokenVariable}, or name another variable with --token-env.");
        }

        var command = args[0];
        if (command is not ("list" or "show" or "replay" or "discard"))
        {
            throw new ToolException($"Unknown quarantine command '{command}'.{Environment.NewLine}{Usage}");
        }

        var arguments = CliArguments.Parse(args[1..], ValueOptions, FlagOptions, Usage);
        var wantsId = command != "list";
        if (arguments.Positional.Count != (wantsId ? 1 : 0))
        {
            throw new ToolException($"{(wantsId ? $"'{command}' needs exactly one message ID" : "'list' takes no message ID")}.{Environment.NewLine}{Usage}");
        }

        var url = ReadUrl(arguments);
        var token = ReadToken(arguments);
        var service = new Endpoint(url, token, this);
        return command switch
        {
            "list" => await service.ListAsync(arguments, output).ConfigureAwait(false),
            "show" => await service.ShowAsync(arguments.Positional[0], arguments.Flag("--json"), output, error).ConfigureAwait(false),
            "replay" => await service.ReplayAsync(arguments.Positional[0], output, error).ConfigureAwait(false),
            _ => await service.DiscardAsync(arguments.Positional[0], arguments.Value("--note"), output, error).ConfigureAwait(false),
        };
    }

    private static Uri ReadUrl(CliArguments arguments)
    {
        const string hint = "--url is required: the address the service maps with MapSinewQuarantine, for example https://inventory.example.com/sinew/quarantine.";
        var text = arguments.Value("--url") ?? throw new ToolException(hint);
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            throw new ToolException($"--url '{Display.WithoutUserInfo(text)}' is not an http or https address. {hint}");
        }

        // The token is a credential. Plain http is allowed only to this machine, where nothing crosses a network.
        return url.Scheme == "http" && !url.IsLoopback
            ? throw new ToolException($"--url '{Display.WithoutUserInfo(text)}' uses plain http to another machine, which would send the token in clear text. Use https.")
            : url;
    }

    private string? ReadToken(CliArguments arguments)
    {
        if (arguments.Value("--token-env") is { } variable)
        {
            return environment(variable) is { Length: > 0 } named
                ? named
                : throw new ToolException($"--token-env names '{variable}', but that environment variable is not set or is empty.");
        }

        return environment(DefaultTokenVariable) is { Length: > 0 } token ? token : null;
    }

    /// <summary>One service's endpoints: builds the requests, sends them, and turns the answers into output and an exit code.</summary>
    private sealed class Endpoint(Uri url, string? token, QuarantineCommands owner)
    {
        private readonly string _root = $"{url.Scheme}://{url.Authority}{url.AbsolutePath}".TrimEnd('/');

        public async Task<int> ListAsync(CliArguments arguments, TextWriter output)
        {
            var query = new List<string>();
            foreach (var (option, name) in new[] { ("--consumer", "consumer"), ("--reason", "reason"), ("--tenant", "tenant"), ("--status", "status"), ("--max", "max") })
            {
                if (arguments.Value(option) is { } value)
                {
                    query.Add($"{name}={Uri.EscapeDataString(value)}");
                }
            }

            var response = await SendAsync(HttpMethod.Get, query.Count == 0 ? _root : $"{_root}?{string.Join('&', query)}", null).ConfigureAwait(false);
            if (response.Status != HttpStatusCode.OK)
            {
                throw Failure(response);
            }

            if (arguments.Flag("--json"))
            {
                output.WriteLine(response.Body);
                return 0;
            }

            var items = Read<QuarantineItem[]>(response);
            WriteTable(items, output);
            return 0;
        }

        public async Task<int> ShowAsync(string id, bool json, TextWriter output, TextWriter error)
        {
            var response = await SendAsync(HttpMethod.Get, Path(id), null).ConfigureAwait(false);
            if (response is { Status: HttpStatusCode.NotFound, IsProblem: true })
            {
                error.WriteLine(Detail(response) ?? $"There is no quarantined message '{id}'.");
                return 1;
            }

            if (response.Status != HttpStatusCode.OK)
            {
                throw Failure(response);
            }

            if (json)
            {
                output.WriteLine(response.Body);
                return 0;
            }

            WriteDetails(Read<QuarantineItem>(response), output);
            return 0;
        }

        public async Task<int> ReplayAsync(string id, TextWriter output, TextWriter error)
        {
            var response = await SendAsync(HttpMethod.Post, $"{Path(id)}/replay", null).ConfigureAwait(false);
            if (response.Code is not (200 or 404 or 409) || ReadOutcome(response) is not { } outcome)
            {
                throw Failure(response);
            }

            switch (outcome)
            {
                case "Handled":
                    output.WriteLine($"Replayed {id}: the consumer handled it and the record is resolved.");
                    return 0;
                case "Released":
                    output.WriteLine($"Released {id}: the message is back in the outbox and the relay sends it. The record is resolved.");
                    return 0;
                case "AlreadyInOutbox":
                    error.WriteLine($"'{id}' was not released: the outbox already holds a message with its ID. Discard the record if that message replaces it.");
                    return 1;
                case "StillFailing":
                    error.WriteLine($"The consumer still fails '{id}'. It stays quarantined. Fix the cause and replay it again, or discard it.");
                    return 1;
                case "NotFound":
                    error.WriteLine($"No quarantined message '{id}'.");
                    return 1;
                case "NotActive":
                    error.WriteLine($"Message '{id}' was already replayed or discarded.");
                    return 1;
                case "UnknownConsumer":
                    error.WriteLine($"The service at {_root} does not run the consumer that rejected '{id}'. Call the service that owns that consumer.");
                    return 1;
                case "Unreadable":
                    error.WriteLine($"This version of the service cannot read the stored message '{id}' (written by a newer version, or damaged). Discard it, or replay it after upgrading the service. An outbox row can be repaired first (see the outbox runbook).");
                    return 1;
                default:
                    throw new ToolException($"The service answered with the outcome '{Display.Safe(outcome)}', which this version of the tool does not know. Upgrade the tool.");
            }
        }

        public async Task<int> DiscardAsync(string id, string? note, TextWriter output, TextWriter error)
        {
            var body = note is null ? null : JsonSerializer.Serialize(new DiscardBody(note), JsonOptions);
            var response = await SendAsync(HttpMethod.Post, $"{Path(id)}/discard", body).ConfigureAwait(false);
            if (response.Status == HttpStatusCode.NoContent)
            {
                output.WriteLine($"Discarded {id}.");
                return 0;
            }

            if (response is { Status: HttpStatusCode.NotFound, IsProblem: true })
            {
                error.WriteLine(Detail(response) ?? $"There is no active quarantined message '{id}'.");
                return 1;
            }

            throw Failure(response);
        }

        private string Path(string id) => $"{_root}/{Uri.EscapeDataString(id)}";

        private async Task<Response> SendAsync(HttpMethod method, string address, string? jsonBody)
        {
            using var request = new HttpRequestMessage(method, address);
            if (token is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (jsonBody is not null)
            {
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            }

            try
            {
                return await TransmitAsync(request).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                throw new ToolException($"Could not reach {_root}: {ex.Message}");
            }
            catch (TaskCanceledException)
            {
                throw new ToolException($"{_root} did not answer within {Timeout.TotalSeconds:0} seconds.");
            }
        }

        private async Task<Response> TransmitAsync(HttpRequestMessage request)
        {
            // Redirects are not followed: a redirect to a sign-in page would otherwise look like a success, and the token would follow it.
            using var client = owner.CreateClient();
            using var response = await client.SendAsync(request).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return new Response(response.StatusCode, body, response.Content.Headers.ContentType?.MediaType, response.Headers.Location);
        }

        private ToolException Failure(Response response)
        {
            var detail = Detail(response);
            var reason = detail is null ? string.Empty : $" {detail}";
            return response.Code switch
            {
                >= 300 and < 400 => new ToolException($"{_root} redirected to {Display.Safe(response.Location?.ToString())}. It expects a browser sign-in; send a bearer token in {DefaultTokenVariable} or call the address the service maps.{reason}"),
                401 => new ToolException($"{_root} refused the credentials (401). Set {DefaultTokenVariable} to a bearer token the service accepts, or name another variable with --token-env.{reason}"),
                403 => new ToolException($"{_root} refused this caller (403).{reason}"),
                400 => new ToolException($"{_root} refused the request (400).{reason}"),
                404 when !response.IsProblem && ReadOutcome(response) is null => new ToolException($"Nothing answered like the quarantine endpoints at {_root} (404). Check --url: it is the address the service maps with MapSinewQuarantine, by default /sinew/quarantine."),
                >= 500 => new ToolException($"{_root} failed ({response.Code}).{reason}"),
                _ => new ToolException($"{_root} answered {response.Code}, which this tool did not expect.{reason}"),
            };
        }

        private T Read<T>(Response response)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(response.Body, JsonOptions) ?? throw new JsonException("empty");
            }
            catch (JsonException)
            {
                throw new ToolException($"The answer from {_root} is not the response of the Sinew quarantine endpoints. Check --url.");
            }
        }

        private static string? ReadOutcome(Response response)
        {
            try
            {
                using var document = JsonDocument.Parse(response.Body);
                return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("outcome", out var outcome) && outcome.ValueKind == JsonValueKind.String
                    ? outcome.GetString()
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // The detail of a problem document, or the messages of its validation errors. Anything else is not shown: a body from an
        // unexpected server could be large or not meant for a terminal.
        private static string? Detail(Response response)
        {
            try
            {
                using var document = JsonDocument.Parse(response.Body);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return null;
                }

                var parts = new List<string>();
                if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                {
                    parts.Add(detail.GetString()!);
                }

                if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
                {
                    foreach (var field in errors.EnumerateObject().Where(f => f.Value.ValueKind == JsonValueKind.Array))
                    {
                        parts.AddRange(field.Value.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String).Select(m => $"{field.Name}: {m.GetString()}"));
                    }
                }

                return parts.Count == 0 ? null : Truncate(Display.Safe(string.Join(' ', parts)));
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string Truncate(string text) => text.Length <= 500 ? text : text[..500] + "...";
    }

    private HttpClient CreateClient() =>
        handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout }
            : new HttpClient(handler, disposeHandler: false) { Timeout = Timeout };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed record DiscardBody(string Note);

    private sealed record QuarantineItem(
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

    private static string Time(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static void WriteTable(QuarantineItem[] items, TextWriter output)
    {
        if (items.Length == 0)
        {
            output.WriteLine("No quarantined messages.");
            return;
        }

        string[] header = ["ID", "CONSUMER", "REASON", "TENANT", "DELIVERIES", "STATUS", "QUARANTINED"];
        var rows = items
            .Select(i => new[] { i.QuarantineId, i.Consumer, i.Reason, i.Tenant is { Length: > 0 } ? i.Tenant : "-", i.DeliveryCount.ToString(CultureInfo.InvariantCulture), i.Status, Time(i.QuarantinedAt) }
                .Select(Display.Safe).ToArray())
            .Prepend(header)
            .ToList();
        var widths = Enumerable.Range(0, header.Length).Select(column => rows.Max(row => row[column].Length)).ToArray();
        foreach (var row in rows)
        {
            output.WriteLine(string.Join("  ", row.Select((cell, column) => cell.PadRight(widths[column]))).TrimEnd());
        }

        output.WriteLine(items.Length == 1 ? "1 quarantined message." : $"{items.Length} quarantined messages.");
    }

    private static void WriteDetails(QuarantineItem item, TextWriter output)
    {
        output.WriteLine($"{Display.Safe(item.QuarantineId)} ({Display.Safe(item.Status)})");
        output.WriteLine($"  Consumer:     {Display.Safe(item.Consumer)}");
        output.WriteLine($"  Reason:       {Display.Safe(item.Reason)}");
        output.WriteLine($"  Description:  {Display.Safe(item.Description ?? "-")}");
        output.WriteLine($"  Tenant:       {Display.Safe(item.Tenant is { Length: > 0 } ? item.Tenant : "-")}");
        output.WriteLine($"  Message ID:   {Display.Safe(item.MessageId ?? "-")}");
        output.WriteLine($"  Deliveries:   {item.DeliveryCount.ToString(CultureInfo.InvariantCulture)}");
        output.WriteLine($"  Quarantined:  {Time(item.QuarantinedAt)}");
        output.WriteLine(item.ResolvedAt is { } resolvedAt
            ? $"  Resolved:     {Time(resolvedAt)} by {Display.Safe(item.ResolvedBy ?? "-")}"
            : "  Resolved:     -");
        if (item.ResolutionNote is not null)
        {
            output.WriteLine($"  Note:         {Display.Safe(item.ResolutionNote)}");
        }
    }
}
