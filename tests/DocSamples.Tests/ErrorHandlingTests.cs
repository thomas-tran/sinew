using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DocSamples.ErrorHandling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sinew;
using Sinew.Testing;

namespace DocSamples.Tests;

public class ErrorHandlingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedGateway(int outages, string? declineReason = null) : IPaymentGateway
    {
        public int Calls { get; private set; }

        public ValueTask<GatewayResponse> AuthorizeAsync(Guid orderId, decimal amount, CancellationToken ct)
        {
            Calls++;
            if (Calls <= outages)
            {
                throw new HttpRequestException("connection reset");
            }

            return new(declineReason is null
                ? new GatewayResponse(true, "auth-1", null)
                : new GatewayResponse(false, null, declineReason));
        }
    }

    private static ValueTask<TestHost> StartAsync(ScriptedGateway gateway) =>
        TestHost.StartAsync(
            s => s.AddDocSamplesModule(),
            services: s =>
            {
                s.AddSingleton<IPaymentGateway>(gateway);
                s.AddSingleton<PaymentAudit>();
            });

    private static async ValueTask<T> InScopeAsync<T>(TestHost host, Func<IDispatcher, ValueTask<T>> run)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ICallerContextAccessor>().Set(TestCaller.System("test"));
        return await run(scope.ServiceProvider.GetRequiredService<IDispatcher>());
    }

    // #region test-outage
    [Fact]
    public async Task An_unexpected_exception_reaches_SendAsync_unchanged_and_TrySendAsync_maps_it_to_Error()
    {
        await using var host = await StartAsync(new ScriptedGateway(outages: 2));
        var command = new AuthorizePayment(Guid.NewGuid(), 120.50m);

        await Assert.ThrowsAsync<HttpRequestException>(async () => await host.SendAsync(command, ct: Ct));
        var result = await host.TrySendAsync(command, ct: Ct);

        Assert.Equal(FailureKind.Error, result.Failure);
        Assert.Equal("unhandled-exception", result.Problem!.Code);
        Assert.DoesNotContain("connection reset", result.Problem.Detail, StringComparison.Ordinal);
    }
    // #endregion test-outage

    // #region test-declined
    [Fact]
    public async Task A_declined_card_is_an_expected_failure_with_the_same_kind_on_both_paths()
    {
        await using var host = await StartAsync(new ScriptedGateway(outages: 0, declineReason: "Insufficient funds"));
        var command = new AuthorizePayment(Guid.NewGuid(), 120.50m);

        var thrown = await Assert.ThrowsAsync<DispatchFailedException>(async () => await host.SendAsync(command, ct: Ct));
        var value = await host.TrySendAsync(command, ct: Ct);

        Assert.Equal(FailureKind.Conflict, thrown.Kind);
        Assert.Equal(FailureKind.Conflict, value.Failure);
        Assert.Equal("card-declined", value.Problem!.Code);
        Assert.Equal(409, value.Problem.Status);
    }
    // #endregion test-declined

    [Fact]
    public async Task The_caller_helper_describes_each_outcome()
    {
        await using var approved = await StartAsync(new ScriptedGateway(0));
        await using var declined = await StartAsync(new ScriptedGateway(0, "Insufficient funds"));
        await using var down = await StartAsync(new ScriptedGateway(1));
        var command = new AuthorizePayment(Guid.NewGuid(), 10m);

        Assert.Equal("Authorized auth-1", await InScopeAsync(approved, d => Payments.TryAuthorizeAsync(d, command, Ct)));
        Assert.Equal("Declined: Insufficient funds", await InScopeAsync(declined, d => Payments.TryAuthorizeAsync(d, command, Ct)));
        Assert.Equal("Error unhandled-exception", await InScopeAsync(down, d => Payments.TryAuthorizeAsync(d, command, Ct)));
    }

    [Fact]
    public async Task The_finally_hook_sees_the_exception_that_ended_the_dispatch_or_none()
    {
        var gateway = new ScriptedGateway(outages: 1);
        await using var host = await StartAsync(gateway);
        var id = Guid.NewGuid();

        await Assert.ThrowsAsync<HttpRequestException>(async () => await host.SendAsync(new AuthorizePayment(id, 10m), ct: Ct));
        await host.SendAsync(new AuthorizePayment(id, 10m), ct: Ct);

        Assert.Equal([$"{id}:HttpRequestException", $"{id}:none"], host.Services.GetRequiredService<PaymentAudit>().Entries);
    }

    // #region test-retry
    [Fact]
    public async Task A_caller_side_retry_succeeds_once_the_outage_clears_and_gives_up_after_the_last_attempt()
    {
        var gateway = new ScriptedGateway(outages: 2);
        await using var host = await StartAsync(gateway);
        var command = new AuthorizePayment(Guid.NewGuid(), 120.50m);
        var clock = new FakeTimeProvider();

        var receipt = await InScopeAsync(host, d => Payments.AuthorizeWithRetryAsync(d, command, 3, TimeSpan.Zero, clock, Ct));
        Assert.Equal("auth-1", receipt.AuthorizationId);
        Assert.Equal(3, gateway.Calls);

        var failing = new ScriptedGateway(outages: 5);
        await using var failingHost = await StartAsync(failing);
        await Assert.ThrowsAsync<HttpRequestException>(
            async () => await InScopeAsync(failingHost, d => Payments.AuthorizeWithRetryAsync(d, command, 2, TimeSpan.Zero, clock, Ct)));
        Assert.Equal(2, failing.Calls);
    }
    // #endregion test-retry

    [Fact]
    public async Task Caller_cancellation_is_never_mapped_to_a_failure()
    {
        await using var host = await StartAsync(new ScriptedGateway(0));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await host.TrySendAsync(new AuthorizePayment(Guid.NewGuid(), 10m), ct: cts.Token));
    }
}
