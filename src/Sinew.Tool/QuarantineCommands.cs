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

    private static readonly string[] ValueOptions = ["--url", "--consumer", "--reason", "--tenant", "--status", "--max", "--note", "--rate", "--stop-after", "--token-env"];
    private static readonly string[] ReplayAllOptions = ["--rate", "--stop-after"];
    private static readonly string[] FlagOptions = ["--json", "--all", "--group"];

    // The endpoint returns this many records when --max is not given.
    private const int DefaultMax = 100;
    private const double DefaultRate = 10;
    private const double MaxRate = 1000;

    internal const string CommandSummary = """
          sinew quarantine list [--consumer <name>] [--reason <code>] [--tenant <id>] [--status active|replayed|discarded|all] [--max <n>] [--json | --group] --url <endpoint>
          sinew quarantine show <id> [--json] --url <endpoint>
          sinew quarantine replay <id> --url <endpoint>
          sinew quarantine replay --all [--consumer <name>] [--reason <code>] [--tenant <id>] [--max <n>] [--rate <per second>] [--stop-after <failures>] --url <endpoint>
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
        RequireFittingOptions(command, arguments);
        var all = arguments.Flag("--all");
        var wantsId = command != "list" && !all;
        if (arguments.Positional.Count != (wantsId ? 1 : 0))
        {
            throw new ToolException($"{(wantsId ? $"'{command}' needs exactly one message ID" : all ? "--all takes no message ID" : "'list' takes no message ID")}.{Environment.NewLine}{Usage}");
        }

        var pace = ReadPace(arguments);
        var url = ReadUrl(arguments);
        var token = ReadToken(arguments);
        var service = new Endpoint(url, token, this);
        return command switch
        {
            "list" => await service.ListAsync(arguments, output).ConfigureAwait(false),
            "show" => await service.ShowAsync(arguments.Positional[0], arguments.Flag("--json"), output, error).ConfigureAwait(false),
            "replay" when all => await service.ReplayAllAsync(arguments, pace, output, error).ConfigureAwait(false),
            "replay" => await service.ReplayAsync(arguments.Positional[0], output, error).ConfigureAwait(false),
            _ => await service.DiscardAsync(arguments.Positional[0], arguments.Value("--note"), output, error).ConfigureAwait(false),
        };
    }

    /// <summary>How fast to replay many messages, and how many failures end the run.</summary>
    private readonly record struct Pace(TimeSpan Interval, int StopAfter);

    private static void RequireFittingOptions(string command, CliArguments arguments)
    {
        if (arguments.Flag("--all") && command != "replay")
        {
            throw new ToolException($"--all is an option of 'replay'.{Environment.NewLine}{Usage}");
        }

        if (arguments.Flag("--group") && command != "list")
        {
            throw new ToolException($"--group is an option of 'list'.{Environment.NewLine}{Usage}");
        }

        if (arguments.Flag("--group") && arguments.Flag("--json"))
        {
            throw new ToolException("--group prints a table. Use it without --json, or group the output of --json yourself.");
        }

        if (arguments.Flag("--all") && arguments.Value("--status") is not null)
        {
            throw new ToolException("--status does not apply to 'replay --all': only active messages can be replayed.");
        }

        if (!arguments.Flag("--all") && ReplayAllOptions.FirstOrDefault(option => arguments.Value(option) is not null) is { } alone)
        {
            throw new ToolException($"{alone} needs --all.{Environment.NewLine}{Usage}");
        }
    }

    private static Pace ReadPace(CliArguments arguments)
    {
        var rate = DefaultRate;
        if (arguments.Value("--rate") is { } rateText
            && (!double.TryParse(rateText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out rate) || rate is not (>= 0.01 and <= MaxRate)))
        {
            throw new ToolException($"--rate is the most messages to replay per second: a number from 0.01 to {MaxRate:0}, for example 5 or 0.5.");
        }

        var stopAfter = 1;
        if (arguments.Value("--stop-after") is { } stopText
            && (!int.TryParse(stopText, NumberStyles.None, CultureInfo.InvariantCulture, out stopAfter) || stopAfter < 1))
        {
            throw new ToolException("--stop-after is the number of failures that end the run: a whole number of at least 1.");
        }

        return new Pace(TimeSpan.FromSeconds(1 / rate), stopAfter);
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
            var response = await FetchListAsync(arguments).ConfigureAwait(false);
            if (arguments.Flag("--json"))
            {
                output.WriteLine(response.Body);
                return 0;
            }

            var items = Read<QuarantineItem[]>(response);
            if (arguments.Flag("--group"))
            {
                WriteGroups(items, MaxOf(arguments), output);
            }
            else
            {
                WriteTable(items, output);
            }

            return 0;
        }

        // The endpoint validates --max, so once it has answered, a value that was given is a number.
        private static int MaxOf(CliArguments arguments) =>
            int.TryParse(arguments.Value("--max"), NumberStyles.None, CultureInfo.InvariantCulture, out var given) ? given : DefaultMax;

        private async Task<Response> FetchListAsync(CliArguments arguments)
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
            return response.Status == HttpStatusCode.OK ? response : throw Failure(response);
        }

        public async Task<int> ReplayAllAsync(CliArguments arguments, Pace pace, TextWriter output, TextWriter error)
        {
            var items = Read<QuarantineItem[]>(await FetchListAsync(arguments).ConfigureAwait(false));
            if (items.Length == 0)
            {
                output.WriteLine("No quarantined messages.");
                return 0;
            }

            // One at a time and oldest first, so messages of one ordering key are replayed in the order they were parked.
            var (replayed, failed, tried) = (0, 0, 0);
            foreach (var item in items)
            {
                if (tried++ > 0)
                {
                    await Task.Delay(pace.Interval).ConfigureAwait(false);
                }

                switch (await ReplayOneAsync(item.QuarantineId, output, error).ConfigureAwait(false))
                {
                    case ReplayResult.Replayed:
                        replayed++;
                        break;
                    case ReplayResult.Failed:
                        failed++;
                        break;
                }

                if (failed == pace.StopAfter)
                {
                    break;
                }
            }

            var resolved = tried - replayed - failed;
            var summary = $"{replayed} of {items.Length} messages replayed"
                + (resolved > 0 ? $", {resolved} already resolved" : string.Empty)
                + (failed > 0 ? $", {failed} failed" : string.Empty) + ".";
            output.WriteLine(tried == items.Length ? summary : $"{summary} Stopped after {failed} {(failed == 1 ? "failure" : "failures")}; {items.Length - tried} not tried.");
            if (tried == items.Length && items.Length >= MaxOf(arguments))
            {
                output.WriteLine($"Only the oldest {items.Length} were read; more may be waiting. Run the command again, or raise --max.");
            }

            return failed == 0 ? 0 : 1;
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

        public async Task<int> ReplayAsync(string id, TextWriter output, TextWriter error) =>
            await ReplayOneAsync(id, output, error).ConfigureAwait(false) == ReplayResult.Replayed ? 0 : 1;

        private async Task<ReplayResult> ReplayOneAsync(string id, TextWriter output, TextWriter error)
        {
            var response = await SendAsync(HttpMethod.Post, $"{Path(id)}/replay", null).ConfigureAwait(false);
            if (response.Code is not (200 or 404 or 409) || ReadOutcome(response) is not { } outcome)
            {
                throw Failure(response);
            }

            // The ID of a bulk replay comes from the server's list, not from the command line.
            var shown = Display.Safe(id);
            switch (outcome)
            {
                case "Handled":
                    output.WriteLine($"Replayed {shown}: the consumer handled it and the record is resolved.");
                    return ReplayResult.Replayed;
                case "Released":
                    output.WriteLine($"Released {shown}: the message is back in the outbox and the relay sends it. The record is resolved.");
                    return ReplayResult.Replayed;
                case "AlreadyInOutbox":
                    error.WriteLine($"'{shown}' was not released: the outbox already holds a message with its ID. Discard the record if that message replaces it.");
                    return ReplayResult.Failed;
                case "StillFailing":
                    error.WriteLine($"The consumer still fails '{shown}'. It stays quarantined. Fix the cause and replay it again, or discard it.");
                    return ReplayResult.Failed;
                case "NotFound":
                    error.WriteLine($"No quarantined message '{shown}'.");
                    return ReplayResult.AlreadyResolved;
                case "NotActive":
                    error.WriteLine($"Message '{shown}' was already replayed or discarded.");
                    return ReplayResult.AlreadyResolved;
                case "UnknownConsumer":
                    error.WriteLine($"The service at {_root} does not run the consumer that rejected '{shown}'. Call the service that owns that consumer.");
                    return ReplayResult.Failed;
                case "Unreadable":
                    error.WriteLine($"This version of the service cannot read the stored message '{shown}' (written by a newer version, or damaged). Discard it, or replay it after upgrading the service. An outbox row can be repaired first (see the outbox runbook).");
                    return ReplayResult.Failed;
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

    private enum ReplayResult
    {
        Replayed,
        Failed,

        /// <summary>Someone else replayed or discarded it first, or retention deleted it afterwards. There is nothing left to do.</summary>
        AlreadyResolved,
    }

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
        Display.WriteTable(output, header, items
            .Select(i => new[] { i.QuarantineId, i.Consumer, i.Reason, i.Tenant is { Length: > 0 } ? i.Tenant : "-", i.DeliveryCount.ToString(CultureInfo.InvariantCulture), i.Status, Time(i.QuarantinedAt) }));
        output.WriteLine(items.Length == 1 ? "1 quarantined message." : $"{items.Length} quarantined messages.");
    }

    // The description says why, without message content, so records with one cause usually share it.
    private static void WriteGroups(QuarantineItem[] items, int max, TextWriter output)
    {
        if (items.Length == 0)
        {
            output.WriteLine("No quarantined messages.");
            return;
        }

        var groups = items
            .GroupBy(i => (i.Consumer, i.Reason, i.Description))
            .Select(g => (g.Key, Count: g.Count(), First: g.MinBy(i => i.QuarantinedAt)!))
            .OrderByDescending(g => g.Count)
            .ToArray();
        string[] header = ["COUNT", "CONSUMER", "REASON", "OLDEST", "FIRST ID", "DESCRIPTION"];
        Display.WriteTable(output, header, groups
            .Select(g => new[] { g.Count.ToString(CultureInfo.InvariantCulture), g.Key.Consumer, g.Key.Reason, Time(g.First.QuarantinedAt), g.First.QuarantineId, g.Key.Description ?? "-" }));
        output.WriteLine($"{items.Length} quarantined {(items.Length == 1 ? "message" : "messages")} in {groups.Length} {(groups.Length == 1 ? "group" : "groups")}.");
        if (items.Length >= max)
        {
            output.WriteLine($"Only the oldest {items.Length} were read; raise --max to count more.");
        }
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
