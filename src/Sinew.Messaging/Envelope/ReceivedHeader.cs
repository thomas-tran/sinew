using System.Diagnostics.CodeAnalysis;
using Attributes = Sinew.Messaging.EnvelopeFormat.Attributes;

namespace Sinew.Messaging;

/// <summary>
/// Reads a message through a wire profile and checks what the profile read. A profile maps names and is not trusted to check values:
/// they reach database columns, log lines and the headers of the messages the handler sends.
/// </summary>
internal static class ReceivedHeader
{
    private const string Start = "envelope attribute '";

    public static bool TryReadChecked(
        this IWireProfile profile, IncomingEnvelope envelope, [NotNullWhen(true)] out ReceivedWire? received, [NotNullWhen(false)] out string? failure)
    {
        if (!profile.TryRead(envelope, out received, out failure))
        {
            return false;
        }

        if (TryCheck(received.Header, out failure))
        {
            return true;
        }

        received = null;
        return false;
    }

    private static bool TryCheck(EnvelopeHeader header, [NotNullWhen(false)] out string? failure) =>
        Id(Start + Attributes.Id + "'", header.Id, out failure)
        && OptionalId(Start + Attributes.CorrelationId + "'", header.CorrelationId, out failure)
        && OptionalId(Start + Attributes.CausationId + "'", header.CausationId, out failure)
        && OptionalId(Start + Attributes.Tenant + "'", header.Tenant, out failure)
        && OptionalId(Start + Attributes.BusinessKeyName + "'", header.BusinessKey?.Name, out failure)
        && OptionalId(Start + Attributes.BusinessKeyValue + "'", header.BusinessKey?.Value, out failure)
        && Text(Start + Attributes.Source + "'", header.Source, out failure)
        && Text(Start + Attributes.Type + "'", header.Contract.Name, out failure)
        && Text(Start + Attributes.DataContentType + "'", header.ContentType, out failure)
        && Text(Start + Attributes.Subject + "'", header.Subject, out failure)
        && Text(Start + Attributes.OrderingKey + "'", header.OrderingKey, out failure)
        && Text(Start + Attributes.ClaimCheck + "'", header.ClaimCheck, out failure)
        && Text(Start + Attributes.OriginSubject + "'", header.OriginSubject, out failure);

    private static bool Id(string subject, string value, [NotNullWhen(false)] out string? failure) =>
        IdRules.TryCheck(subject, value, out failure);

    private static bool OptionalId(string subject, string? value, [NotNullWhen(false)] out string? failure)
    {
        failure = null;
        return value is null || Id(subject, value, out failure);
    }

    private static bool Text(string subject, string? value, [NotNullWhen(false)] out string? failure)
    {
        failure = null;
        return value is null || IdRules.TryCheckText(subject, value, out failure);
    }
}
