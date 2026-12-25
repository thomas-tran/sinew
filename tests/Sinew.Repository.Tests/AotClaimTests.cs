using System.Xml.Linq;

namespace Sinew.Repository.Tests;

// A package may claim Native AOT and trimming compatibility only after samples/MessagingAot (or samples/ShopApi for the
// ASP.NET Core adapter) published and ran. Dropping a claim here must come with the reason in docs/engineering/stages.md.
public class AotClaimTests
{
    private static readonly string[] Verified =
    [
        "src/Sinew.Messaging/Sinew.Messaging.csproj",
        "src/Stores/Sinew.Store.PostgreSql/Sinew.Store.PostgreSql.csproj",
        "src/Transports/Sinew.Transport.InMemory/Sinew.Transport.InMemory.csproj",
        "src/Transports/Sinew.Transport.AzureStorageQueues/Sinew.Transport.AzureStorageQueues.csproj",
        "src/Sinew.AspNetCore/Sinew.AspNetCore.csproj",
    ];

    public static TheoryData<string> VerifiedPackages() => new(Verified);

    public static TheoryData<string> NotClaimingPackages() =>
    [
        "src/Stores/Sinew.Store.CosmosDb/Sinew.Store.CosmosDb.csproj",
        "src/Stores/Sinew.Store.EntityFrameworkCore/Sinew.Store.EntityFrameworkCore.csproj",
        "src/Sinew.Compat.MediatR/Sinew.Compat.MediatR.csproj",
        "src/Sinew.Testing/Sinew.Testing.csproj",
        "src/Sinew.Testing.Conformance/Sinew.Testing.Conformance.csproj",
        "src/Transports/Sinew.Transport.AzureServiceBus/Sinew.Transport.AzureServiceBus.csproj",
        "src/Transports/Sinew.Transport.AzureEventHubs/Sinew.Transport.AzureEventHubs.csproj",
        "src/Transports/Sinew.Transport.AzureFunctions/Sinew.Transport.AzureFunctions.csproj",
        "src/Transports/Sinew.Transport.RabbitMq/Sinew.Transport.RabbitMq.csproj",
        "src/Providers/Sinew.ClaimCheck.AzureBlob/Sinew.ClaimCheck.AzureBlob.csproj",
        "src/Hosting/Sinew.Hosting.AzureContainerApps/Sinew.Hosting.AzureContainerApps.csproj",
        "src/Hosting/Sinew.Hosting.AzureMonitor/Sinew.Hosting.AzureMonitor.csproj",
        "src/Sinew.Validation/Sinew.Validation.csproj",
    ];

    [Theory]
    [MemberData(nameof(VerifiedPackages))]
    public void Verified_package_declares_AOT_compatible_and_trimmable(string project)
    {
        Assert.Equal("true", Property(project, "IsAotCompatible"));
        Assert.Equal("true", Property(project, "IsTrimmable"));
    }

    [Theory]
    [MemberData(nameof(NotClaimingPackages))]
    public void Package_without_AOT_verification_does_not_claim_it(string project)
    {
        Assert.Equal("false", Property(project, "IsAotCompatible"));
        Assert.NotEqual("true", Property(project, "IsTrimmable"));
    }

    [Fact]
    public void Aot_sample_references_every_verified_messaging_package()
    {
        var sample = File.ReadAllText(RepositoryRoot.Combine("samples/MessagingAot/MessagingAot.csproj"));

        foreach (var project in Verified.Where(p => !p.Contains("AspNetCore", StringComparison.Ordinal)))
        {
            Assert.Contains(Path.GetFileName(project), sample, StringComparison.Ordinal);
        }
    }

    private static string? Property(string project, string name) =>
        XDocument.Load(RepositoryRoot.Combine(project)).Descendants(name).Select(e => e.Value.Trim()).FirstOrDefault();
}
