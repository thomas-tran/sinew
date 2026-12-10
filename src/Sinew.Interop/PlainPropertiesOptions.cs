using System.Collections.Generic;
using Sinew.Messaging;

namespace Sinew.Interop;

/// <summary>Where <see cref="PlainPropertiesProfile"/> looks for the message type, in the order of <see cref="PlainPropertiesOptions.TypeSources"/>.</summary>
public enum TypeSource
{
    /// <summary>The property named by <see cref="PlainPropertiesOptions.MessageTypeProperty"/>.</summary>
    MessageTypeProperty,

    /// <summary>The broker's native subject, which some systems use as the operation name.</summary>
    NativeSubject,
}

/// <summary>Settings of <see cref="PlainPropertiesProfile"/>. Every default is a plain name; change the ones your partner uses.</summary>
public sealed class PlainPropertiesOptions
{
    /// <summary>The property that holds the message ID. Default <c>MessageId</c>. On read, the broker's native message ID is used when the property is missing.</summary>
    public string MessageIdProperty { get; set; } = "MessageId";

    /// <summary>The property that holds the message type, which is the contract's wire name. Default <c>MessageType</c>.</summary>
    public string MessageTypeProperty { get; set; } = "MessageType";

    /// <summary>The property that holds the correlation ID. Default <c>CorrelationId</c>. On read, the broker's native correlation ID is used when the property is missing.</summary>
    public string CorrelationIdProperty { get; set; } = "CorrelationId";

    /// <summary>The property that holds the causation ID. Default <c>CausationId</c>.</summary>
    public string CausationIdProperty { get; set; } = "CausationId";

    /// <summary>The property that holds the UTC time the message was created. Default <c>Timestamp</c>.</summary>
    public string TimeProperty { get; set; } = "Timestamp";

    /// <summary>The property that names the producing system. Default <c>Producer</c>.</summary>
    public string ProducerProperty { get; set; } = "Producer";

    /// <summary>
    /// The property that holds the contract version, or <see langword="null"/> to neither write nor read one. Default <c>ContractVersion</c>.
    /// Without a version on a received message, the contract is found by name, which works while the name has one registered version.
    /// </summary>
    public string? ContractVersionProperty { get; set; } = "ContractVersion";

    /// <summary>
    /// The property that holds the tenant, or <see langword="null"/> (the default) when the other side has none. A message staged with a
    /// tenant is then refused at staging, because writing it without the tenant would lose it.
    /// </summary>
    public string? TenantProperty { get; set; }

    /// <summary>The property that holds a claim check pointer. Default <c>ClaimCheck</c>. The pointer is carried, never resolved: Sinew has no blob store.</summary>
    public string ClaimCheckProperty { get; set; } = "ClaimCheck";

    /// <summary>
    /// The producer name written to <see cref="ProducerProperty"/>, from configuration, or <see langword="null"/> to write the service name
    /// (the envelope source). Partners often know the producer by a name that differs from the service name.
    /// </summary>
    public string? ProducerName { get; set; }

    /// <summary>The source of a received message that has no producer property. Default <c>unknown</c>.</summary>
    public string UnknownProducer { get; set; } = "unknown";

    /// <summary>The media type of a received message whose broker gave none. Default <c>application/json</c>.</summary>
    public string DefaultContentType { get; set; } = "application/json";

    /// <summary>
    /// Also sets the broker's native subject (to the contract's wire name, the operation the message performs) and native correlation ID,
    /// in addition to the properties. Default <see langword="true"/>. Adapters without those fields ignore them.
    /// </summary>
    public bool WriteNativeProperties { get; set; } = true;

    /// <summary>
    /// Writes <c>{}</c> for a message with no payload and reads <c>{}</c> as no payload, for systems that cannot accept or send a
    /// zero-byte body. Default <see langword="false"/>. When on, a contract whose real payload is exactly <c>{}</c> arrives as empty, so
    /// use it only with a codec that decodes an empty payload.
    /// </summary>
    public bool EmptyBodyAsObject { get; set; }

    /// <summary>
    /// Where the message type of a received message comes from, in order. The first source that has a value sets the type; a later
    /// source that has a different value is an error. Default: the type property, then the native subject.
    /// </summary>
    public IList<TypeSource> TypeSources { get; } = [TypeSource.MessageTypeProperty, TypeSource.NativeSubject];

    /// <summary>
    /// Property names that carry a business key on a received message. The first one present becomes the business key, named by the
    /// property. A business key is always written as a property named by the key, whether or not it is listed here. Default none.
    /// </summary>
    public IList<string> BusinessKeyProperties { get; } = [];

    /// <summary>
    /// The most headers a received message may carry and the longest name and value, checked before anything else is read. A message over
    /// a limit is refused; nothing is truncated. Default <see cref="EnvelopeLimits.Default"/>, the limits of the CloudEvents profile.
    /// </summary>
    public EnvelopeLimits Limits { get; set; } = EnvelopeLimits.Default;

    internal PlainPropertiesOptions Clone()
    {
        var copy = (PlainPropertiesOptions)MemberwiseClone();
        return copy;
    }
}
