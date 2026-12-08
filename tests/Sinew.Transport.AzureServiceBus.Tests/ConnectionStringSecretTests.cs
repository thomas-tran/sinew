using System;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Messaging;

namespace Sinew.Transport.AzureServiceBus.Tests;

/// <summary>Release gate 3: a connection string that is refused or malformed is never echoed back in the exception that surfaces.</summary>
public sealed class ConnectionStringSecretTests
{
    private const string Key = "k3yM4t3rial8d1cQ";

    private static readonly string RealNamespace =
        $"Endpoint=sb://contoso.servicebus.windows.net/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey={Key}";

    private static ArgumentException Refused(Action<SinewMessagingBuilder> register)
    {
        ArgumentException? refusal = null;
        new ServiceCollection().AddSinewMessaging(b =>
        {
            b.UseInMemoryStore();
            refusal = Assert.Throws<ArgumentException>(() => register(b));

            // AddSinewMessaging insists on a transport once the callback returns; a valid one lets the refusal be the only failure.
            b.UseAzureServiceBus("example.servicebus.windows.net", new NoCredential());
        });
        return refusal!;
    }

    [Fact]
    public void A_connection_string_given_as_the_namespace_is_refused_without_echoing_the_key()
    {
        var error = Refused(b => b.UseAzureServiceBus(RealNamespace));

        Assert.DoesNotContain(Key, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_connection_string_for_a_real_namespace_is_refused_by_the_emulator_overload_without_echoing_the_key()
    {
        var error = Refused(b => b.UseAzureServiceBusEmulator(RealNamespace));

        Assert.DoesNotContain(Key, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void A_malformed_emulator_connection_string_fails_when_the_transport_is_built_without_echoing_the_key()
    {
        var services = new ServiceCollection();
        services.AddSinewMessaging(b => b.UseInMemoryStore().UseAzureServiceBusEmulator($"UseDevelopmentEmulator=true;SharedAccessKey={Key}"));
        using var provider = services.BuildServiceProvider();

        var error = Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<AzureServiceBusTransport>());

        Assert.DoesNotContain(Key, error.ToString(), StringComparison.Ordinal);
    }

    private sealed class NoCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) => new("t", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) => new(GetToken(requestContext, cancellationToken));
    }
}
