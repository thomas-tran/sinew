using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tool.Tests;

/// <summary>What <c>sinew quarantine</c> sends, what it prints and which exit code it returns, against a stand-in for the endpoints.</summary>
public class QuarantineCommandTests
{
    private const string Url = "https://inventory.example.com/sinew/quarantine";

    private sealed record CliResult(int ExitCode, string Output, string Error);

    private sealed class FakeServer(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request, body));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Problem(HttpStatusCode status, string detail) =>
        new(status) { Content = new StringContent($$"""{"status":{{(int)status}},"detail":"{{detail}}"}""", Encoding.UTF8, "application/problem+json") };

    private static string Item(string id, string status = "active", string? tenant = null, string? resolvedBy = null, string? note = null) =>
        $$"""
        {"quarantineId":"{{id}}","consumer":"inventory","tenant":{{(tenant is null ? "null" : $"\"{tenant}\"")}},"messageId":"message-{{id}}","reason":"bad-sku","description":"The SKU is not in the catalogue.","deliveryCount":3,"status":"{{status}}","quarantinedAt":"2026-12-09T08:15:02+00:00","resolvedAt":{{(resolvedBy is null ? "null" : "\"2026-12-09T09:00:00+00:00\"")}},"resolvedBy":{{(resolvedBy is null ? "null" : $"\"{resolvedBy}\"")}},"resolutionNote":{{(note is null ? "null" : $"\"{note}\"")}}}
        """;

    private static CliResult Run(FakeServer? server, IReadOnlyDictionary<string, string>? environment, params string[] args)
    {
        var output = new StringWriter { NewLine = "\n" };
        var error = new StringWriter { NewLine = "\n" };
        var exitCode = SinewCli.RunAsync(args, output, error, new NoDotNetHost(), server, name => environment is not null && environment.TryGetValue(name, out var value) ? value : null).GetAwaiter().GetResult();
        return new CliResult(exitCode, output.ToString(), error.ToString());
    }

    private static readonly IReadOnlyDictionary<string, string> Token = new Dictionary<string, string> { ["SINEW_TOKEN"] = "secret-token" };

    [Fact]
    public void List_asks_the_endpoint_for_the_active_records_with_the_filters_in_the_query_string()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url, "--consumer", "inventory", "--reason", "bad sku", "--tenant", "acme", "--status", "all", "--max", "5");

        Assert.Equal(0, result.ExitCode);
        var call = Assert.Single(server.Calls);
        Assert.Equal(HttpMethod.Get, call.Request.Method);
        Assert.Equal($"{Url}?consumer=inventory&reason=bad%20sku&tenant=acme&status=all&max=5", call.Request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void List_without_filters_sends_no_query_string()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        Run(server, Token, "quarantine", "list", "--url", $"{Url}/");

        Assert.Equal(Url, Assert.Single(server.Calls).Request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void List_prints_one_row_per_record_and_a_count()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, $"[{Item("q-1")},{Item("q-2", tenant: "acme")}]"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("ID", lines[0], StringComparison.Ordinal);
        Assert.Contains("CONSUMER", lines[0], StringComparison.Ordinal);
        Assert.Contains("REASON", lines[0], StringComparison.Ordinal);
        Assert.Matches(@"q-1\s+inventory\s+bad-sku\s+-\s+3\s+active\s+2026-12-09 08:15:02Z", lines[1]);
        Assert.Matches(@"q-2\s+inventory\s+bad-sku\s+acme\s+3\s+active", lines[2]);
        Assert.Equal("2 quarantined messages.", lines[3]);
    }

    [Fact]
    public void List_of_nothing_says_so_and_still_succeeds()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("No quarantined messages.\n", result.Output);
    }

    [Fact]
    public void List_with_json_prints_the_response_body_unchanged()
    {
        var body = $"[{Item("q-1")}]";
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, body));

        var result = Run(server, Token, "quarantine", "list", "--url", Url, "--json");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(body + "\n", result.Output);
    }

    [Fact]
    public void Show_prints_the_fields_of_one_record_and_who_resolved_it()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, Item("q-1", "discarded", resolvedBy: "ops-1", note: "customer cancelled")));

        var result = Run(server, Token, "quarantine", "show", "q-1", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"{Url}/q-1", Assert.Single(server.Calls).Request.RequestUri!.AbsoluteUri);
        Assert.Contains("q-1 (discarded)", result.Output, StringComparison.Ordinal);
        Assert.Contains("inventory", result.Output, StringComparison.Ordinal);
        Assert.Contains("The SKU is not in the catalogue.", result.Output, StringComparison.Ordinal);
        Assert.Contains("ops-1", result.Output, StringComparison.Ordinal);
        Assert.Contains("customer cancelled", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_of_a_record_that_does_not_exist_is_exit_1_with_the_servers_reason()
    {
        var server = new FakeServer((_, _) => Problem(HttpStatusCode.NotFound, "There is no quarantined message 'q-9'."));

        var result = Run(server, Token, "quarantine", "show", "q-9", "--url", Url);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("There is no quarantined message 'q-9'.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_ID_is_escaped_in_the_path()
    {
        var server = new FakeServer((_, _) => Problem(HttpStatusCode.NotFound, "none"));

        Run(server, Token, "quarantine", "show", "a/b c", "--url", Url);

        Assert.Equal($"{Url}/a%2Fb%20c", Assert.Single(server.Calls).Request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public void Replay_posts_to_the_replay_path_and_reports_a_handled_message_as_success()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, """{"outcome":"Handled"}"""));

        var result = Run(server, Token, "quarantine", "replay", "q-1", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        var call = Assert.Single(server.Calls);
        Assert.Equal(HttpMethod.Post, call.Request.Method);
        Assert.Equal($"{Url}/q-1/replay", call.Request.RequestUri!.AbsoluteUri);
        Assert.Contains("handled", result.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(200, "StillFailing", "still fails")]
    [InlineData(404, "NotFound", "No quarantined message")]
    [InlineData(409, "NotActive", "already")]
    [InlineData(409, "UnknownConsumer", "does not run the consumer")]
    [InlineData(409, "Unreadable", "cannot read")]
    [InlineData(409, "AlreadyInOutbox", "already holds a message with its ID")]
    public void Replay_that_did_not_handle_the_message_is_exit_1_and_says_what_to_do(int status, string outcome, string expectedText)
    {
        var server = new FakeServer((_, _) => Json((HttpStatusCode)status, $$"""{"outcome":"{{outcome}}"}"""));

        var result = Run(server, Token, "quarantine", "replay", "q-1", "--url", Url);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(expectedText, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Replay_that_put_an_outbox_row_back_is_a_success_and_says_the_relay_sends_it()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, """{"outcome":"Released"}"""));

        var result = Run(server, Token, "quarantine", "replay", "q-1", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("back in the outbox", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_with_an_outcome_this_version_does_not_know_is_exit_2_and_prints_it()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, """{"outcome":"Postponed"}"""));

        var result = Run(server, Token, "quarantine", "replay", "q-1", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Postponed", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Discard_without_a_note_posts_no_body_and_succeeds_on_204()
    {
        var server = new FakeServer((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));

        var result = Run(server, Token, "quarantine", "discard", "q-1", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        var call = Assert.Single(server.Calls);
        Assert.Equal($"{Url}/q-1/discard", call.Request.RequestUri!.AbsoluteUri);
        Assert.Contains("q-1", result.Output, StringComparison.Ordinal);
        Assert.True(string.IsNullOrEmpty(call.Body));
    }

    [Fact]
    public void Discard_with_a_note_sends_it_as_json()
    {
        var server = new FakeServer((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));

        Run(server, Token, "quarantine", "discard", "q-1", "--url", Url, "--note", "customer \"cancelled\"");

        var call = Assert.Single(server.Calls);
        Assert.Equal("application/json", call.Request.Content!.Headers.ContentType!.MediaType);
        using var body = System.Text.Json.JsonDocument.Parse(call.Body!);
        Assert.Equal("customer \"cancelled\"", body.RootElement.GetProperty("note").GetString());
    }

    [Fact]
    public void Discard_of_a_record_that_is_not_active_is_exit_1_with_the_servers_reason()
    {
        var server = new FakeServer((_, _) => Problem(HttpStatusCode.NotFound, "It does not exist or was already resolved."));

        var result = Run(server, Token, "quarantine", "discard", "q-1", "--url", Url);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("already resolved", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_bearer_token_is_read_from_the_environment_and_sent_as_the_authorization_header()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.Equal("Bearer secret-token", Assert.Single(server.Calls).Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public void The_token_can_come_from_another_variable_named_on_the_command_line()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));
        var environment = new Dictionary<string, string> { ["INVENTORY_TOKEN"] = "other-token", ["SINEW_TOKEN"] = "secret-token" };

        Run(server, environment, "quarantine", "list", "--url", Url, "--token-env", "INVENTORY_TOKEN");

        Assert.Equal("Bearer other-token", Assert.Single(server.Calls).Request.Headers.Authorization!.ToString());
    }

    [Fact]
    public void A_token_variable_that_is_not_set_is_an_error_and_nothing_is_sent()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url, "--token-env", "MISSING_TOKEN");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("MISSING_TOKEN", result.Error, StringComparison.Ordinal);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public void Without_the_default_variable_no_authorization_header_is_sent()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        Run(server, new Dictionary<string, string>(), "quarantine", "list", "--url", Url);

        Assert.Null(Assert.Single(server.Calls).Request.Headers.Authorization);
    }

    [Fact]
    public void There_is_no_option_that_puts_the_token_on_the_command_line()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url, "--token", "secret-token");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--token", result.Error, StringComparison.Ordinal);
        Assert.Empty(server.Calls);
    }

    [Theory]
    [InlineData("http://inventory.example.com/sinew/quarantine")]
    [InlineData("http://10.0.0.5/sinew/quarantine")]
    public void A_token_is_never_sent_over_plain_http_to_a_remote_host(string url)
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, "quarantine", "list", "--url", url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("https", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(server.Calls);
    }

    [Theory]
    [InlineData("http://localhost:5000/sinew/quarantine")]
    [InlineData("http://127.0.0.1:5000/sinew/quarantine")]
    [InlineData("http://[::1]:5000/sinew/quarantine")]
    public void Plain_http_is_allowed_to_the_local_machine(string url)
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, "quarantine", "list", "--url", url);

        Assert.Equal(0, result.ExitCode);
        Assert.Single(server.Calls);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://inventory.example.com/q")]
    [InlineData("/sinew/quarantine")]
    public void A_url_that_is_not_http_or_https_is_refused(string url)
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, "quarantine", "list", "--url", url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--url", result.Error, StringComparison.Ordinal);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public void A_401_tells_the_operator_which_variable_to_set()
    {
        var server = new FakeServer((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = Run(server, new Dictionary<string, string>(), "quarantine", "list", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("401", result.Error, StringComparison.Ordinal);
        Assert.Contains("SINEW_TOKEN", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_403_shows_the_reason_the_server_gave()
    {
        var server = new FakeServer((_, _) => Problem(HttpStatusCode.Forbidden, "The caller has no sub claim."));

        var result = Run(server, Token, "quarantine", "replay", "q-1", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("403", result.Error, StringComparison.Ordinal);
        Assert.Contains("The caller has no sub claim.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_redirect_is_reported_and_not_followed()
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri("https://login.example.com/signin");
        var server = new FakeServer((_, _) => response);

        var result = Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("https://login.example.com/signin", result.Error, StringComparison.Ordinal);
        Assert.Single(server.Calls);
    }

    [Fact]
    public void A_bad_filter_shows_the_validation_errors_of_the_server()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.BadRequest, """{"status":400,"errors":{"status":["Use active, replayed, discarded or all."]}}"""));

        var result = Run(server, Token, "quarantine", "list", "--url", Url, "--status", "archived");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Use active, replayed, discarded or all.", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_server_error_is_exit_2_with_the_status()
    {
        var server = new FakeServer((_, _) => Problem(HttpStatusCode.InternalServerError, "The message store does not support quarantine."));

        var result = Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("500", result.Error, StringComparison.Ordinal);
        Assert.Contains("does not support quarantine", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_server_that_cannot_be_reached_is_exit_2_and_names_the_url()
    {
        var server = new FakeServer((_, _) => throw new HttpRequestException("Connection refused"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(Url, result.Error, StringComparison.Ordinal);
        Assert.Contains("Connection refused", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_404_without_a_problem_body_means_the_url_is_not_the_quarantine_endpoint()
    {
        var server = new FakeServer((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = Run(server, Token, "quarantine", "replay", "q-1", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--url", result.Error, StringComparison.Ordinal);
        Assert.Contains("MapSinewQuarantine", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_response_that_is_not_the_expected_json_is_exit_2()
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "<html>hello</html>"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("not the response", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("quarantine")]
    [InlineData("quarantine", "list")]
    [InlineData("quarantine", "purge", "--url", Url)]
    [InlineData("quarantine", "show", "--url", Url)]
    [InlineData("quarantine", "replay", "--url", Url)]
    [InlineData("quarantine", "discard", "--url", Url)]
    [InlineData("quarantine", "list", "q-1", "--url", Url)]
    public void A_command_with_missing_or_unknown_parts_is_exit_2_with_usage_and_sends_nothing(params string[] args)
    {
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));

        var result = Run(server, Token, args);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("quarantine", result.Error, StringComparison.Ordinal);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public void Help_describes_the_quarantine_commands_and_the_token_variable()
    {
        var result = Run(null, null, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("quarantine list", result.Output, StringComparison.Ordinal);
        Assert.Contains("quarantine replay", result.Output, StringComparison.Ordinal);
        Assert.Contains("quarantine discard", result.Output, StringComparison.Ordinal);
        Assert.Contains("SINEW_TOKEN", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_command_does_not_run_any_build()
    {
        var host = new RecordingHost();
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, "[]"));
        var output = new StringWriter();

        await SinewCli.RunAsync(["quarantine", "list", "--url", Url], output, new StringWriter(), host, server, _ => null);

        Assert.Empty(host.Calls);
    }

    [Fact]
    public void Show_does_not_print_control_characters_a_server_put_in_a_field()
    {
        var item = Item("q-1").Replace("The SKU is not in the catalogue.", "\\u001b[2J\\u001b[31mfake\\u0007");
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, item));

        var result = Run(server, Token, "quarantine", "show", "q-1", "--url", Url);

        Assert.DoesNotContain('\u001b', result.Output);
        Assert.DoesNotContain('\u0007', result.Output);
        Assert.Contains("fake", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void List_does_not_print_control_characters_a_server_put_in_a_cell()
    {
        var item = Item("q-1").Replace("\"inventory\"", "\"inv\\u001b[31mentory\"");
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, $"[{item}]"));

        var result = Run(server, Token, "quarantine", "list", "--url", Url);

        Assert.DoesNotContain('\u001b', result.Output);
    }

    [Fact]
    public void A_problem_detail_with_control_characters_is_printed_without_them()
    {
        var server = new FakeServer((_, _) => Problem(HttpStatusCode.NotFound, "gone\\u001b]0;pwned\\u0007"));

        var result = Run(server, Token, "quarantine", "show", "q-1", "--url", Url);

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain('\u001b', result.Error);
        Assert.DoesNotContain('\u0007', result.Error);
    }

    [Fact]
    public void Credentials_in_the_url_are_not_printed_in_an_error()
    {
        var server = new FakeServer((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = Run(server, Token, "quarantine", "list", "--url", "https://ops:hunter2@inventory.example.com/sinew/quarantine");

        Assert.Equal(2, result.ExitCode);
        Assert.DoesNotContain("hunter2", result.Error, StringComparison.Ordinal);
        Assert.Contains("inventory.example.com", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://ops:hunter2@inventory.example.com/sinew/quarantine")]
    [InlineData("ftp://ops:hunter2@inventory.example.com/sinew/quarantine")]
    public void Credentials_in_a_refused_url_are_not_printed(string url)
    {
        var result = Run(null, Token, "quarantine", "list", "--url", url);

        Assert.Equal(2, result.ExitCode);
        Assert.DoesNotContain("hunter2", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_option_given_as_name_equals_value_prints_only_the_name()
    {
        var result = Run(null, Token, "quarantine", "list", "--url", Url, "--token=hunter2");

        Assert.Equal(2, result.ExitCode);
        Assert.DoesNotContain("hunter2", result.Error, StringComparison.Ordinal);
        Assert.Contains("--token", result.Error, StringComparison.Ordinal);
    }

    /// <summary>Lists the given records and answers each replay with the outcome scripted for its ID, or Handled.</summary>
    private static FakeServer Quarantine(string[] ids, Dictionary<string, string>? outcomes = null) => new((request, _) =>
    {
        if (request.Method == HttpMethod.Get)
        {
            return Json(HttpStatusCode.OK, $"[{string.Join(',', ids.Select(id => Item(id)))}]");
        }

        var outcome = outcomes?.GetValueOrDefault(request.RequestUri!.Segments[^2].TrimEnd('/')) ?? "Handled";
        return Json(outcome is "NotActive" or "Unreadable" ? HttpStatusCode.Conflict : HttpStatusCode.OK, $$"""{"outcome":"{{outcome}}"}""");
    });

    private static string[] Replayed(FakeServer server) =>
        [.. server.Calls.Where(c => c.Request.Method == HttpMethod.Post).Select(c => c.Request.RequestUri!.Segments[^2].TrimEnd('/'))];

    [Fact]
    public void Replay_all_replays_the_active_records_that_match_oldest_first_and_counts_them()
    {
        var server = Quarantine(["q-1", "q-2", "q-3"]);

        var result = Run(server, Token, "quarantine", "replay", "--all", "--consumer", "inventory", "--reason", "bad-sku", "--max", "50", "--rate", "1000", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal($"{Url}?consumer=inventory&reason=bad-sku&max=50", server.Calls[0].Request.RequestUri!.AbsoluteUri);
        Assert.Equal(["q-1", "q-2", "q-3"], Replayed(server));
        Assert.EndsWith("3 of 3 messages replayed.\n", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_all_does_not_print_control_characters_a_server_put_in_an_id()
    {
        var server = Quarantine(["q-\\u001b[2J1"]);

        var result = Run(server, Token, "quarantine", "replay", "--all", "--rate", "1000", "--url", Url);

        Assert.DoesNotContain('\u001b', result.Output);
        Assert.DoesNotContain('\u001b', result.Error);
    }

    [Fact]
    public void Replay_all_stops_at_the_first_failure_and_says_how_many_were_not_tried()
    {
        var server = Quarantine(["q-1", "q-2", "q-3", "q-4"], new() { ["q-2"] = "StillFailing" });

        var result = Run(server, Token, "quarantine", "replay", "--all", "--rate", "1000", "--url", Url);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["q-1", "q-2"], Replayed(server));
        Assert.Contains("1 of 4 messages replayed, 1 failed. Stopped after 1 failure; 2 not tried.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_all_goes_on_until_the_number_of_failures_given()
    {
        var server = Quarantine(["q-1", "q-2", "q-3", "q-4"], new() { ["q-1"] = "StillFailing", ["q-3"] = "Unreadable" });

        var result = Run(server, Token, "quarantine", "replay", "--all", "--stop-after", "2", "--rate", "1000", "--url", Url);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(["q-1", "q-2", "q-3"], Replayed(server));
        Assert.Contains("1 of 4 messages replayed, 2 failed. Stopped after 2 failures; 1 not tried.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_all_does_not_count_a_record_someone_else_resolved_as_a_failure()
    {
        var server = Quarantine(["q-1", "q-2"], new() { ["q-1"] = "NotActive" });

        var result = Run(server, Token, "quarantine", "replay", "--all", "--rate", "1000", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("1 of 2 messages replayed, 1 already resolved.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_all_waits_between_two_replays()
    {
        var server = Quarantine(["q-1", "q-2", "q-3"]);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Run(server, Token, "quarantine", "replay", "--all", "--rate", "5", "--url", Url);

        // Two waits of 200 ms. A timer may fire a little early.
        Assert.True(watch.Elapsed > TimeSpan.FromMilliseconds(350), $"Took {watch.Elapsed}.");
    }

    [Fact]
    public void Replay_all_says_when_more_messages_may_be_waiting()
    {
        var result = Run(Quarantine(["q-1", "q-2"]), Token, "quarantine", "replay", "--all", "--max", "2", "--rate", "1000", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("Only the oldest 2 were read; more may be waiting. Run the command again, or raise --max.", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Replay_all_of_nothing_is_a_success()
    {
        var result = Run(Quarantine([]), Token, "quarantine", "replay", "--all", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("No quarantined messages.\n", result.Output);
    }

    [Theory]
    [InlineData("--all takes no message ID", "replay", "q-1", "--all")]
    [InlineData("--all is an option of 'replay'", "discard", "q-1", "--all")]
    [InlineData("--rate", "replay", "--all", "--rate", "0")]
    [InlineData("--rate", "replay", "--all", "--rate", "fast")]
    [InlineData("--rate needs --all", "replay", "q-1", "--rate", "5")]
    [InlineData("--stop-after", "replay", "--all", "--stop-after", "0")]
    [InlineData("--status", "replay", "--all", "--status", "all")]
    [InlineData("--group is an option of 'list'", "replay", "q-1", "--group")]
    [InlineData("--group", "list", "--group", "--json")]
    public void Options_that_do_not_fit_are_exit_2_and_nothing_is_sent(string expected, params string[] args)
    {
        var server = Quarantine(["q-1"]);

        var result = Run(server, Token, ["quarantine", .. args, "--url", Url]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(expected, result.Error, StringComparison.Ordinal);
        Assert.Empty(server.Calls);
    }

    [Fact]
    public void List_grouped_counts_the_records_with_one_cause_largest_group_first()
    {
        var other = Item("q-4").Replace("bad-sku", "RetriesExhausted", StringComparison.Ordinal).Replace("The SKU is not in the catalogue.", "The database is down.", StringComparison.Ordinal);
        var server = new FakeServer((_, _) => Json(HttpStatusCode.OK, $"[{other},{Item("q-1")},{Item("q-2", tenant: "acme")}]"));

        var result = Run(server, Token, "quarantine", "list", "--group", "--url", Url);

        Assert.Equal(0, result.ExitCode);
        var lines = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Matches(@"^COUNT\s+CONSUMER\s+REASON\s+OLDEST\s+FIRST ID\s+DESCRIPTION", lines[0]);
        Assert.Matches(@"^2\s+inventory\s+bad-sku\s+2026-12-09 08:15:02Z\s+q-1\s+The SKU is not in the catalogue\.", lines[1]);
        Assert.Matches(@"^1\s+inventory\s+RetriesExhausted\s+2026-12-09 08:15:02Z\s+q-4\s+The database is down\.", lines[2]);
        Assert.Equal("3 quarantined messages in 2 groups.", lines[3]);
    }

    [Fact]
    public void List_grouped_says_when_it_may_not_have_seen_every_record()
    {
        var server = Quarantine(["q-1", "q-2"]);

        var result = Run(server, Token, "quarantine", "list", "--group", "--max", "2", "--url", Url);

        Assert.Contains("Only the oldest 2 were read; raise --max to count more.", result.Output, StringComparison.Ordinal);
    }

    private sealed class NoDotNetHost : IDotNetHost
    {
        public HostResult Run(IReadOnlyList<string> arguments) => throw new InvalidOperationException("The quarantine commands call an endpoint, so dotnet must not be started.");
    }

    private sealed class RecordingHost : IDotNetHost
    {
        public List<IReadOnlyList<string>> Calls { get; } = [];

        public HostResult Run(IReadOnlyList<string> arguments)
        {
            Calls.Add(arguments);
            return new HostResult(0, string.Empty);
        }
    }
}
