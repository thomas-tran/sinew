using System;
using System.Globalization;

namespace Sinew.Messaging;

/// <summary>Identifies a message contract on the wire: the stable wire name and its contract version.</summary>
/// <param name="Name">The wire name from <c>[Message]</c>, for example <c>orders.order-placed</c>. Never a CLR type name.</param>
/// <param name="Version">The contract version. Zero means the producer did not say (a foreign producer without <c>dataschema</c>).</param>
public readonly record struct ContractKey(string Name, int Version)
{
    private const string SchemaPrefix = "urn:sinew:contract:";

    /// <summary>The CloudEvents <c>dataschema</c> value that selects the reader for this contract.</summary>
    public string DataSchema => SchemaPrefix + Name + ":" + Version.ToString(CultureInfo.InvariantCulture);

    /// <summary>Parses a <c>dataschema</c> value written by <see cref="DataSchema"/>.</summary>
    /// <param name="dataSchema">The attribute value.</param>
    /// <param name="name">The wire name the value must carry.</param>
    /// <param name="key">The parsed key.</param>
    /// <returns><see langword="true"/> when the value names <paramref name="name"/> and a positive integer version.</returns>
    public static bool TryParseDataSchema(string dataSchema, string name, out ContractKey key)
    {
        ArgumentNullException.ThrowIfNull(dataSchema);
        ArgumentNullException.ThrowIfNull(name);

        key = default;
        var expectedPrefix = SchemaPrefix + name + ":";
        if (!dataSchema.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(dataSchema.AsSpan(expectedPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version < 1)
        {
            return false;
        }

        key = new ContractKey(name, version);
        return true;
    }

    /// <inheritdoc />
    public override string ToString() => Name + ":" + Version.ToString(CultureInfo.InvariantCulture);
}
