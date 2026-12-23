using System;

namespace Sinew.Messaging;

/// <summary>
/// An optional capability of an <see cref="IStoreTransaction"/> that lives in a DI scope of its own, such as one over a <c>DbContext</c>.
/// The consumer host runs the handler of a message in that scope, so a service injected into the handler is the instance the transaction uses.
/// </summary>
public interface IScopedStoreTransaction
{
    /// <summary>
    /// The services of the transaction's scope, or <see langword="null"/> to run the handler in a scope of its own. The transaction owns
    /// the scope and disposes it after the commit or rollback. No other delivery may use the same scope.
    /// </summary>
    IServiceProvider? Services { get; }
}
