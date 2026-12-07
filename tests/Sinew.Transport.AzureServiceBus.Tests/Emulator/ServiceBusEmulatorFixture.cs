using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using Testcontainers.MsSql;
using Testcontainers.ServiceBus;

[assembly: AssemblyFixture(typeof(Sinew.Transport.AzureServiceBus.Tests.Emulator.ServiceBusEmulatorFixture))]

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>
/// One Azure Service Bus emulator (and the SQL Server container it stores its state in) for the whole test assembly, started only when
/// <c>SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA=Y</c> is set. Both images run only with <c>ACCEPT_EULA=Y</c>, which is acceptance of the
/// Service Bus emulator and SQL Server licence terms; the repository does not accept them for you, so set the variable only if you
/// have read and accept them. Without it nothing is pulled or started, and every emulator test is skipped with the reason.
/// Docker being down is a skip too, never a failure. The emulator is not the service: see the guide page for what it does not show.
/// </summary>
public sealed class ServiceBusEmulatorFixture : IAsyncLifetime
{
    /// <summary>The environment variable that records the person's acceptance of the licence terms.</summary>
    public const string AcceptVariable = "SINEW_ACCEPT_SERVICEBUS_EMULATOR_EULA";

    /// <summary>The pinned emulator image. Digest when recorded: sha256:5a96d893b245031740f7d46e0fe5ff282d24b78c4b7d761dd57590f3f010a9b3.</summary>
    public const string EmulatorImage = "mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1";

    /// <summary>The pinned SQL Server image the emulator needs. Same tag as the EF Core store tests use.</summary>
    public const string SqlServerImage = "mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04";

    private ServiceBusContainer? _emulator;
    private MsSqlContainer? _sql;
    private INetwork? _network;
    private string? _connectionString;
    private string? _administrationConnectionString;
    private string? _configDirectory;

    /// <summary>Why the emulator cannot be used, or <see langword="null"/> when it can.</summary>
    public string? Unavailable { get; private set; }

    /// <summary>The emulator's AMQP connection string. It carries the emulator's fixed development key, not a secret.</summary>
    public string ConnectionString => _connectionString ?? throw new InvalidOperationException(Unavailable ?? "The emulator was not started.");

    /// <summary>The connection string of the emulator's management endpoint (port 5300 inside the container).</summary>
    public string AdministrationConnectionString => _administrationConnectionString ?? throw new InvalidOperationException(Unavailable ?? "The emulator was not started.");

    /// <summary>Skips the calling test, with the reason, when the emulator is not available.</summary>
    public void SkipUnlessAvailable()
    {
        if (Unavailable is { } reason)
        {
            Assert.Skip(reason);
        }
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(AcceptVariable), "Y", StringComparison.Ordinal))
        {
            Unavailable = $"The Service Bus emulator tests are opt-in. Set {AcceptVariable}=Y to accept the licence terms of the Service Bus emulator and SQL Server images " +
                          "and run them in Docker.";
            return;
        }

        try
        {
            // The emulator keeps its state in SQL Server and reaches it by network alias, so both share a network. The SA password is
            // generated per run for this throwaway container and is never written down.
            var password = NewPassword();
            // The emulator reads its topology from a file, so the generated JSON goes to a temporary folder that is removed afterwards.
            _configDirectory = Directory.CreateTempSubdirectory("sinew-sb-emulator-").FullName;
            var configPath = Path.Combine(_configDirectory, "Config.json");
            await File.WriteAllTextAsync(configPath, EmulatorTopology.Json());
            _network = new NetworkBuilder().Build();
            _sql = new MsSqlBuilder(SqlServerImage)
                .WithNetwork(_network)
                .WithNetworkAliases("sql")
                .WithPassword(password)
                .Build();
            _emulator = new ServiceBusBuilder(EmulatorImage)
                .WithAcceptLicenseAgreement(true)
                .WithMsSqlContainer(_network, _sql, "sql", password)
                .WithConfig(configPath)
                .Build();
            await _network.CreateAsync();
            await _sql.StartAsync();
            await _emulator.StartAsync();
            _connectionString = _emulator.GetConnectionString();
            _administrationConnectionString = _emulator.GetHttpConnectionString();
        }
        catch (Exception e)
        {
            Unavailable = "The Service Bus emulator did not start (is Docker running Linux containers?): " + e.GetBaseException().Message;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_emulator is not null)
        {
            await _emulator.DisposeAsync();
        }

        if (_sql is not null)
        {
            await _sql.DisposeAsync();
        }

        if (_network is not null)
        {
            await _network.DisposeAsync();
        }

        if (_configDirectory is not null)
        {
            Directory.Delete(_configDirectory, recursive: true);
        }
    }

    /// <summary>A unique name for a queue or topic, so tests share the emulator without sharing state.</summary>
    /// <param name="prefix">A readable prefix.</param>
    /// <returns>A valid entity name.</returns>
    public static string NewName(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N")[..12];

    // SQL Server needs upper case, lower case, digits and a symbol; hex plus a fixed suffix satisfies it.
    private static string NewPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12)) + "aZ9!";
}
