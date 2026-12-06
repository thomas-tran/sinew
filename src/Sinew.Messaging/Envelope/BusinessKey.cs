namespace Sinew.Messaging;

/// <summary>
/// A business identifier that follows a flow of messages: a name that says what it identifies and the value, for example
/// <c>OrderNumber</c> and <c>SO-1001</c>. It is carried in the envelope, copied from a handled message to the messages its handler
/// stages, and exposed on <see cref="ConsumeContext.BusinessKey"/>. It is not the message ID and takes no part in deduplication.
/// </summary>
/// <param name="Name">What the value identifies. 1 to <see cref="EnvelopeFormat.MaxIdLength"/> characters, no control characters.</param>
/// <param name="Value">The identifier. The same limits as <paramref name="Name"/>.</param>
public readonly record struct BusinessKey(string Name, string Value);
