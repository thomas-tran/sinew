namespace Sinew.Store.EntityFrameworkCore;

/// <summary>Settings for the EF Core message store. Set them before the host starts.</summary>
public sealed class EfCoreStoreOptions
{
    /// <summary>
    /// Whether a handler of the consumer host runs in the DI scope of the store transaction, so the context injected into it, or into
    /// a service it uses, is the context whose transaction also holds the inbox record. Its writes then commit or roll back with the
    /// message. Default <see langword="false"/>, the behaviour of 1.0: the injected context is another instance, and what it saves
    /// stays when the delivery fails and is repeated.
    /// </summary>
    /// <remarks>
    /// The context must not use a retrying execution strategy: EF Core refuses to save inside a transaction that was already open.
    /// Handlers that run in parallel get a scope each and do not share it.
    /// </remarks>
    public bool ShareContextWithHandlers { get; set; }
}
