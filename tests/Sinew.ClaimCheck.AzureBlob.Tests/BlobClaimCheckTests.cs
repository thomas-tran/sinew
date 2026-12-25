using System;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;
using Sinew.Transport.InMemory;

namespace Sinew.ClaimCheck.AzureBlob.Tests;

[Message("reports.report-ready")]
public sealed record ReportReady(string Body) : IIntegrationEvent;

public sealed class ReportProbe
{
    public TaskCompletionSource<ReportReady> Handled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed class ArchiveReportHandler(ReportProbe probe) : IEventHandler<ReportReady>
{
    public ValueTask HandleAsync(ReportReady evt, CancellationToken ct)
    {
        probe.Handled.TrySetResult(evt);
        return default;
    }
}

[Message("partners.partner-order")]
public sealed record PartnerOrder(string Reference);

[JsonSerializable(typeof(ReportReady))]
[JsonSerializable(typeof(PartnerOrder))]
internal sealed partial class ReportsJsonContext : JsonSerializerContext;

public class BlobClaimCheckTests(AzuriteFixture azurite)
{
    private static readonly string Name = new('a', 64);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static IHost Host(BlobContainerClient container)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSinew().AddBlobClaimCheckTestsModule();
        builder.Services.AddSingleton<ReportProbe>();
        builder.Services.AddSinewMessaging(m =>
        {
            m.UseInMemoryStore();
            m.UseInMemoryTransport();
            m.MaxPayloadBytes = 8 * 1024 * 1024;
            m.AddContract(ReportsJsonContext.Default.ReportReady, destination: "reports");
            m.UseAzureBlobClaimCheck(_ => container);
            m.Subscribe("reports", "archive");
            m.UseHost();
        });
        return builder.Build();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_message_larger_than_the_broker_accepts_crosses_through_the_container_and_is_handled_whole()
    {
        var container = azurite.NewContainer();
        await container.CreateAsync(cancellationToken: Ct);
        using var host = Host(container);
        await host.StartAsync(Ct);
        var body = new string('r', 5 * 1024 * 1024);
        await using (var transaction = await host.Services.GetRequiredService<IMessageStore>().BeginTransactionAsync(Ct))
        {
            await host.Services.GetRequiredService<MessageStager>().StageAsync(transaction, new ReportReady(body), null, Ct);
            await transaction.CommitAsync(Ct);
        }

        var handled = await host.Services.GetRequiredService<ReportProbe>().Handled.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(body.Length, handled.Body.Length);
        await host.StopAsync(Ct);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_missing_container_stops_the_host_from_starting_and_is_named()
    {
        var container = azurite.NewContainer();
        using var host = Host(container);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(Ct));

        Assert.Contains(container.Name, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task A_container_that_disappears_is_a_failure_and_not_a_missing_payload()
    {
        var store = new AzureBlobClaimCheckStore(azurite.NewContainer());

        await Assert.ThrowsAsync<RequestFailedException>(() => store.GetAsync(Name, 100, Ct).AsTask());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task An_emptied_blob_reads_as_no_bytes_so_the_consumer_refuses_it()
    {
        var container = azurite.NewContainer();
        await container.CreateAsync(cancellationToken: Ct);
        await container.UploadBlobAsync(Name, BinaryData.FromBytes(Array.Empty<byte>()), Ct);

        var read = await new AzureBlobClaimCheckStore(container).GetAsync(Name, 100, Ct);

        Assert.Equal(0, read?.Length);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Storing_a_payload_again_restarts_its_age_for_a_lifecycle_rule()
    {
        var container = azurite.NewContainer();
        await container.CreateAsync(cancellationToken: Ct);
        var store = new AzureBlobClaimCheckStore(container);
        await store.PutAsync(Name, new byte[] { 1 }, Ct);
        var first = await container.GetBlobClient(Name).GetPropertiesAsync(cancellationToken: Ct);

        await store.PutAsync(Name, new byte[] { 1 }, Ct);

        var second = await container.GetBlobClient(Name).GetPropertiesAsync(cancellationToken: Ct);
        Assert.NotEqual(first.Value.ETag, second.Value.ETag);
    }

    [Theory]
    [InlineData("http://account.blob.core.windows.net/payloads")]
    [InlineData("https://account.blob.core.windows.net")]
    [InlineData("https://account.blob.core.windows.net/payloads/folder")]
    [InlineData("https://account.blob.core.windows.net/payloads?sv=2024&sig=topsecret")]
    [InlineData("payloads")]
    public void A_uri_that_is_not_a_plain_https_container_is_refused_without_repeating_it(string uri)
    {
        var ex = Assert.Throws<ArgumentException>(() => Register(m => m.UseAzureBlobClaimCheck(new Uri(uri, UriKind.RelativeOrAbsolute))));

        Assert.DoesNotContain("topsecret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_container_uri_is_accepted_and_calls_nothing_at_registration() =>
        Register(m => m.UseAzureBlobClaimCheck(new Uri("https://account.blob.core.windows.net/payloads")));

    private static void Register(Action<SinewMessagingBuilder> configure) =>
        new ServiceCollection().AddSinew().AddSinewMessaging(m =>
        {
            m.UseInMemoryStore();
            m.UseInMemoryTransport();
            m.AddContract(ReportsJsonContext.Default.ReportReady, destination: "reports");
            configure(m);
        });
}
