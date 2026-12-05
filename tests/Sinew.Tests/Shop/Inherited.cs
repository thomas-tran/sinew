using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

/// <summary>Messages that belong to a customer. Checks written once against this interface must apply to every message that has it.</summary>
public interface ICustomerOwned : IMessage
{
    string CustomerId { get; }
}

[Access(Callers = CallerKinds.All)]
public sealed record GetCustomerNote(string CustomerId) : IQuery<string>, ICustomerOwned;

public sealed class GetCustomerNoteHandler(CallLog log) : IQueryHandler<GetCustomerNote, string>
{
    public ValueTask<string> HandleAsync(GetCustomerNote query, CancellationToken ct)
    {
        log.Add("handler");
        return new("note");
    }
}

[Access(Callers = CallerKinds.All)]
public sealed record GetCustomerPreferences(string CustomerId) : IQuery<string>, ICustomerOwned;

public sealed class GetCustomerPreferencesHandler(CallLog log) : IQueryHandler<GetCustomerPreferences, string>
{
    public ValueTask<string> HandleAsync(GetCustomerPreferences query, CancellationToken ct)
    {
        log.Add("handler");
        return new("preferences");
    }
}

public sealed class RejectBlankCustomer : IValidator<ICustomerOwned>
{
    public ValueTask<ValidationResult> ValidateAsync(ICustomerOwned message, CancellationToken ct) =>
        new(string.IsNullOrWhiteSpace(message.CustomerId) ? ValidationResult.Invalid("customerId", "required") : ValidationResult.Valid);
}

public sealed class DenyForeignCustomers : IResourceAuthorizer<ICustomerOwned>
{
    public ValueTask<AuthorizationOutcome> AuthorizeAsync(ICustomerOwned message, ICallerContext caller, CancellationToken ct) =>
        new(message.CustomerId == caller.UserId ? AuthorizationOutcome.Allow : AuthorizationOutcome.Deny);
}

/// <summary>Republishes itself from a handler running in a child scope, to reach the nesting limit through parallel fan-out.</summary>
[PublishStrategy(PublishStrategy.Parallel)]
public sealed record Echo(int Level) : IEvent;

public sealed class EchoHandler(IDispatcher dispatcher, CallLog log) : IEventHandler<Echo>
{
    public async ValueTask HandleAsync(Echo evt, CancellationToken ct)
    {
        log.Add("echo:" + evt.Level);
        await dispatcher.PublishAsync(new Echo(evt.Level + 1), ct);
    }
}
