using System;
using System.Linq;

namespace Sinew.Messaging.Tests.Encryption;

public class PayloadAadTests
{
    private static readonly Guid Id = Guid.Parse("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3d");
    private static readonly ContractKey Contract = new("orders.order-placed", 1);
    private static readonly PayloadEncryption Encryption = new("k1", PayloadEncryption.AesGcm256, 1);

    private static readonly DateTimeOffset Expiry = new(2026, 12, 5, 10, 20, 30, TimeSpan.Zero);

    private static byte[] Build(
        Guid? id = null, ContractKey? contract = null, string? tenant = "seller-42", DateTimeOffset? expiresAt = null, PayloadEncryption? encryption = null) =>
        PayloadAad.Build((id ?? Id).ToString("D"), contract ?? Contract, tenant, expiresAt, encryption ?? Encryption);

    private static byte[] BuildV2(DateTimeOffset? expiresAt) => Build(expiresAt: expiresAt, encryption: Encryption with { Version = 2 });

    [Fact]
    public void Build_binds_any_string_id_not_only_a_uuid()
    {
        var a = PayloadAad.Build("order-8841/evt-1", Contract, null, null, Encryption);
        var b = PayloadAad.Build("order-8841/evt-2", Contract, null, null, Encryption);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Build_is_deterministic()
    {
        Assert.Equal(Build(), Build());
    }

    [Fact]
    public void Build_differs_when_the_message_id_differs()
    {
        Assert.NotEqual(Build(), Build(id: Guid.Parse("0192f3c1-7d2e-7a10-9c4b-5e8f0a1b2c3e")));
    }

    [Fact]
    public void Build_differs_when_the_contract_name_differs()
    {
        Assert.NotEqual(Build(), Build(contract: new ContractKey("orders.order-shipped", 1)));
    }

    [Fact]
    public void Build_differs_when_the_contract_version_differs()
    {
        Assert.NotEqual(Build(), Build(contract: new ContractKey("orders.order-placed", 2)));
    }

    [Fact]
    public void Build_differs_when_the_tenant_differs()
    {
        Assert.NotEqual(Build(), Build(tenant: "seller-7"));
    }

    [Fact]
    public void Build_tells_no_tenant_from_an_empty_tenant()
    {
        Assert.NotEqual(Build(tenant: null), Build(tenant: string.Empty));
    }

    [Fact]
    public void Build_differs_when_the_key_id_differs()
    {
        Assert.NotEqual(Build(), Build(encryption: Encryption with { KeyId = "k2" }));
    }

    [Fact]
    public void Build_differs_when_the_algorithm_differs()
    {
        Assert.NotEqual(Build(), Build(encryption: Encryption with { Algorithm = "OTHER" }));
    }

    [Fact]
    public void Build_differs_when_the_scheme_version_differs()
    {
        Assert.NotEqual(Build(), Build(encryption: Encryption with { Version = 2 }));
    }

    [Fact]
    public void Build_cannot_be_fooled_by_moving_characters_between_adjacent_fields()
    {
        var a = Build(contract: new ContractKey("ab", 1), encryption: Encryption with { KeyId = "c" });
        var b = Build(contract: new ContractKey("a", 1), encryption: Encryption with { KeyId = "bc" });

        Assert.False(a.SequenceEqual(b));
    }

    [Fact]
    public void Build_for_version_2_differs_when_the_expiry_differs_or_is_removed()
    {
        Assert.NotEqual(BuildV2(Expiry), BuildV2(Expiry.AddMilliseconds(1)));
        Assert.NotEqual(BuildV2(Expiry), BuildV2(null));
    }

    [Fact]
    public void Build_for_version_1_leaves_the_expiry_out()
    {
        Assert.Equal(Build(expiresAt: null), Build(expiresAt: Expiry));
    }

    [Fact]
    public void Build_for_version_2_appends_an_expiry_flag_and_the_expiry_in_utc_ticks()
    {
        var v1 = Convert.ToHexString(Build()).ToLowerInvariant();
        var withVersion2 = v1.Replace("4132353647434d00000001", "4132353647434d00000002", StringComparison.Ordinal);

        Assert.Equal(withVersion2 + "01" + "08df52b96366ab00", Convert.ToHexString(BuildV2(Expiry)).ToLowerInvariant());
        Assert.Equal(withVersion2 + "00", Convert.ToHexString(BuildV2(null)).ToLowerInvariant());
    }

    [Fact]
    public void Build_matches_the_documented_layout()
    {
        // "SNWENC1" magic, then length-prefixed (big-endian uint32) UTF-8 key id and algorithm, scheme version (int32 BE),
        // message id as length-prefixed UTF-8 text (canonical lowercase hyphenated form for a UUID), length-prefixed contract name, contract version (int32 BE), then a tenant
        // flag byte (1 when present) followed by the length-prefixed tenant.
        var expected =
            "534e57454e4331" +
            "00000002" + "6b31" +
            "00000007" + "4132353647434d" +
            "00000001" +
            "00000024" + "30313932663363312d376432652d376131302d396334622d356538663061316232633364" +
            "00000013" + "6f72646572732e6f726465722d706c61636564" +
            "00000001" +
            "01" + "00000009" + "73656c6c65722d3432";

        Assert.Equal(expected, Convert.ToHexString(Build()).ToLowerInvariant());
    }
}
