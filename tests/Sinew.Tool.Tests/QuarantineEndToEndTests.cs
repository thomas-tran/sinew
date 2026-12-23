using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sinew.AspNetCore;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.Tool.Tests;

/// <summary>
/// <c>sinew quarantine</c> against the real endpoints, in memory. The two halves are written apart, so this is the check that they agree on
/// the addresses, the status codes and the JSON.
/// </summary>
public class QuarantineEndToEndTests
{
    private const string Policy = "Quarantine.Admin";
    private const string Address = "http://localhost/sinew/quarantine";

    private sealed record CliResult(int ExitCode, string Output, string Error);

    /// <summary>A bearer token <c>ops-*</c> is an operator, any other token is a signed-in user without the role, no token is anonymous.</summary>
    private sealed class BearerHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Bearer";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var token = header["Bearer ".Length..];
            var claims = new List<Claim> { new("sub", token) };
            if (token.StartsWith("ops-", StringComparison.Ordinal))
            {
                claims.Add(new Claim("role", "quarantine-admin"));
            }

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName)));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
    }

    private sealed class NoDotNetHost : IDotNetHost
    {
        public HostResult Run(IReadOnlyList<string> arguments) => throw new InvalidOperationException("The quarantine commands call an endpoint, so dotnet must not be started.");
    }

    private sealed class Service : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private Service(WebApplication app) => _app = app;

        public static async Task<Service> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddAuthentication(BearerHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, BearerHandler>(BearerHandler.SchemeName, null);
            builder.Services.AddAuthorizationBuilder().AddPolicy(Policy, p => p.RequireAuthenticatedUser().RequireClaim("role", "quarantine-admin"));
            builder.Services.AddSinewMessaging(m =>
            {
                m.ServiceName = "shop";
                m.UseInMemoryStore();
                m.UseInMemoryTransport();
                m.ConfigureRelay(relay => relay.UnreadableRows = UnreadableRowPolicy.Quarantine);
            });

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapSinewQuarantine(Policy);
            await app.StartAsync();
            return new Service(app);
        }

        public async Task AddAsync(string id, string consumer = "inventory", string? tenant = null)
        {
            var ct = TestContext.Current.CancellationToken;
            await using var transaction = await _app.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(ct);
            await ((IQuarantineTransaction)transaction).AddQuarantineAsync(
                new QuarantineEntry
                {
                    QuarantineId = id,
                    Consumer = consumer,
                    Tenant = tenant,
                    MessageId = $"message-{id}",
                    Reason = "bad-sku",
                    Description = "The SKU is not in the catalogue.",
                    DeliveryCount = 3,
                    Envelope = new byte[] { 1, 2, 3 },
                    Payload = Encoding.UTF8.GetBytes("card=4111111111111111"),
                },
                ct);
            await transaction.CommitAsync(ct);
        }

        /// <summary>Stages a damaged outbox row and runs a relay cycle, which parks it.</summary>
        public async Task ParkDamagedOutboxRowAsync()
        {
            var ct = TestContext.Current.CancellationToken;
            await using (var transaction = await _app.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(ct))
            {
                await transaction.StageAsync(OutboxRow("m-1", new byte[] { 0xFF }), ct);
                await transaction.CommitAsync(ct);
            }

            var cycle = await _app.Services.GetRequiredService<OutboxRelay>().RunOnceAsync(ct);
            Assert.Equal(1, cycle.Parked);
        }

        /// <summary>Adds the record of a parked outbox row whose envelope an operator repaired, in the form the runbook documents.</summary>
        public async Task AddRepairedOutboxRowAsync(string id)
        {
            var header = new EnvelopeHeader { Id = "m-2", Source = "shop", Contract = new ContractKey("shop.order-placed", 1), Time = DateTimeOffset.UnixEpoch, ContentType = "application/json" };
            var envelope = $$"""
                { "envelope": "{{Convert.ToBase64String(EnvelopeFormat.Write(header))}}", "v": 1, "messageId": "m-2", "messageType": "shop.order-placed",
                  "contractVersion": 1, "destination": "orders", "shard": 0, "payloadHash": "", "dueAt": "2026-12-05T10:00:00.0000000+00:00" }
                """;
            var ct = TestContext.Current.CancellationToken;
            await using var transaction = await _app.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(ct);
            await ((IQuarantineTransaction)transaction).AddQuarantineAsync(
                new QuarantineEntry
                {
                    QuarantineId = id,
                    Consumer = "sinew.outbox-relay",
                    MessageId = "m-2",
                    Reason = RejectReason.UnreadableOutboxRow,
                    Envelope = Encoding.UTF8.GetBytes(envelope),
                    Payload = new byte[] { 1 },
                },
                ct);
            await transaction.CommitAsync(ct);
        }

        private static OutboxMessage OutboxRow(string id, byte[] envelope) => new()
        {
            MessageId = id,
            MessageType = "shop.order-placed",
            ContractVersion = 1,
            Destination = "orders",
            Envelope = envelope,
            Payload = new byte[] { 1 },
            PayloadHash = new byte[16],
            DueAt = DateTimeOffset.UnixEpoch,
        };

        public CliResult Run(string? token, params string[] args)
        {
            var output = new StringWriter { NewLine = "\n" };
            var error = new StringWriter { NewLine = "\n" };
            var exitCode = SinewCli.RunAsync(args, output, error, new NoDotNetHost(), _app.GetTestServer().CreateHandler(), name => name == "SINEW_TOKEN" ? token : null).GetAwaiter().GetResult();
            return new CliResult(exitCode, output.ToString(), error.ToString());
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    [Fact]
    public async Task List_shows_what_the_service_parked_and_never_its_payload()
    {
        await using var service = await Service.StartAsync();
        await service.AddAsync("q-1");
        await service.AddAsync("q-2", tenant: "acme");

        var result = service.Run("ops-1", "quarantine", "list", "--url", Address);

        Assert.Equal(0, result.ExitCode);
        Assert.Matches(@"q-1\s+inventory\s+bad-sku\s+-\s+3\s+active", result.Output);
        Assert.Matches(@"q-2\s+inventory\s+bad-sku\s+acme\s+3\s+active", result.Output);
        Assert.Contains("2 quarantined messages.", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("4111", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_with_json_is_the_servers_array_and_a_filter_narrows_it()
    {
        await using var service = await Service.StartAsync();
        await service.AddAsync("q-1", tenant: "acme");
        await service.AddAsync("q-2", tenant: "globex");

        var result = service.Run("ops-1", "quarantine", "list", "--url", Address, "--tenant", "globex", "--json");

        Assert.Equal(0, result.ExitCode);
        using var document = JsonDocument.Parse(result.Output);
        Assert.Equal("q-2", Assert.Single(document.RootElement.EnumerateArray()).GetProperty("quarantineId").GetString());
    }

    [Fact]
    public async Task Replay_all_resolves_what_can_be_replayed_and_leaves_the_rest_active()
    {
        await using var service = await Service.StartAsync();
        await service.AddRepairedOutboxRowAsync("q-1");
        await service.AddAsync("q-2", consumer: "not-here");

        var replay = service.Run("ops-1", "quarantine", "replay", "--all", "--rate", "100", "--url", Address);
        var left = service.Run("ops-1", "quarantine", "list", "--group", "--url", Address);

        Assert.Equal(1, replay.ExitCode);
        Assert.Contains("1 of 2 messages replayed, 1 failed.", replay.Output, StringComparison.Ordinal);
        Assert.Contains("q-2", left.Output, StringComparison.Ordinal);
        Assert.Contains("1 quarantined message in 1 group.", left.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_prints_one_record()
    {
        await using var service = await Service.StartAsync();
        await service.AddAsync("q-1");

        var result = service.Run("ops-1", "quarantine", "show", "q-1", "--url", Address);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("q-1 (active)", result.Output, StringComparison.Ordinal);
        Assert.Contains("message-q-1", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_of_a_missing_record_is_exit_1_with_the_servers_reason()
    {
        await using var service = await Service.StartAsync();

        var result = service.Run("ops-1", "quarantine", "show", "q-9", "--url", Address);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("q-9", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discard_resolves_the_record_against_the_tokens_subject_with_the_note()
    {
        await using var service = await Service.StartAsync();
        await service.AddAsync("q-1");

        var discard = service.Run("ops-7", "quarantine", "discard", "q-1", "--note", "customer cancelled", "--url", Address);
        var show = service.Run("ops-7", "quarantine", "show", "q-1", "--url", Address);
        var again = service.Run("ops-7", "quarantine", "discard", "q-1", "--url", Address);

        Assert.Equal(0, discard.ExitCode);
        Assert.Contains("q-1 (discarded)", show.Output, StringComparison.Ordinal);
        Assert.Contains("by ops-7", show.Output, StringComparison.Ordinal);
        Assert.Contains("customer cancelled", show.Output, StringComparison.Ordinal);
        Assert.Equal(1, again.ExitCode);
        Assert.Contains("already resolved", again.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_damaged_outbox_row_is_listed_is_not_released_and_can_be_discarded()
    {
        await using var service = await Service.StartAsync();
        await service.ParkDamagedOutboxRowAsync();

        var list = service.Run("ops-1", "quarantine", "list", "--reason", "UnreadableOutboxRow", "--url", Address, "--json");
        using var document = JsonDocument.Parse(list.Output);
        var id = Assert.Single(document.RootElement.EnumerateArray()).GetProperty("quarantineId").GetString()!;
        var replay = service.Run("ops-1", "quarantine", "replay", id, "--url", Address);
        var discard = service.Run("ops-1", "quarantine", "discard", id, "--url", Address);

        Assert.Equal(1, replay.ExitCode);
        Assert.Contains("cannot read", replay.Error, StringComparison.Ordinal);
        Assert.Equal(0, discard.ExitCode);
    }

    [Fact]
    public async Task A_repaired_outbox_row_is_released_once()
    {
        await using var service = await Service.StartAsync();
        await service.AddRepairedOutboxRowAsync("q-1");

        var replay = service.Run("ops-1", "quarantine", "replay", "q-1", "--url", Address);
        var again = service.Run("ops-1", "quarantine", "replay", "q-1", "--url", Address);

        Assert.Equal(0, replay.ExitCode);
        Assert.Contains("back in the outbox", replay.Output, StringComparison.Ordinal);
        Assert.Equal(1, again.ExitCode);
    }

    [Fact]
    public async Task Replay_of_a_record_whose_consumer_the_service_does_not_run_is_exit_1_and_the_record_stays_active()
    {
        await using var service = await Service.StartAsync();
        await service.AddAsync("q-1", consumer: "ghost");

        var replay = service.Run("ops-1", "quarantine", "replay", "q-1", "--url", Address);
        var show = service.Run("ops-1", "quarantine", "show", "q-1", "--url", Address);

        Assert.Equal(1, replay.ExitCode);
        Assert.Contains("does not run the consumer", replay.Error, StringComparison.Ordinal);
        Assert.Contains("q-1 (active)", show.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Replay_of_an_unknown_ID_is_exit_1()
    {
        await using var service = await Service.StartAsync();

        var result = service.Run("ops-1", "quarantine", "replay", "q-9", "--url", Address);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("No quarantined message", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_token_the_service_answers_401_and_the_tool_says_which_variable_to_set()
    {
        await using var service = await Service.StartAsync();
        await service.AddAsync("q-1");

        var result = service.Run(null, "quarantine", "list", "--url", Address);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("401", result.Error, StringComparison.Ordinal);
        Assert.Contains("SINEW_TOKEN", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_signed_in_user_the_policy_does_not_admit_is_refused_and_changes_nothing()
    {
        await using var service = await Service.StartAsync();
        await service.AddAsync("q-1");

        var refused = service.Run("alice", "quarantine", "discard", "q-1", "--url", Address);
        var still = service.Run("ops-1", "quarantine", "show", "q-1", "--url", Address);

        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("403", refused.Error, StringComparison.Ordinal);
        Assert.Contains("q-1 (active)", still.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_url_that_is_not_the_mapped_address_is_told_apart_from_a_missing_record()
    {
        await using var service = await Service.StartAsync();

        var result = service.Run("ops-1", "quarantine", "replay", "q-1", "--url", "http://localhost/sinew/quarantin");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("MapSinewQuarantine", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bad_filter_shows_the_servers_validation_message()
    {
        await using var service = await Service.StartAsync();

        var result = service.Run("ops-1", "quarantine", "list", "--url", Address, "--status", "archived");

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Use active, replayed, discarded or all.", result.Error, StringComparison.Ordinal);
    }
}
