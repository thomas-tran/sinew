using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sinew.Tests.Shop;

public sealed record OrderReceipt(Guid OrderId);

public sealed record ProductDto(string Sku, string Name);

/// <summary>Records what ran and in which order, so tests can assert the pipeline without mocks.</summary>
public sealed class CallLog
{
    private readonly List<string> _entries = [];
    private readonly object _gate = new();

    public IReadOnlyList<string> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public void Add(string entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }
}

[Access(Policy = "Orders.Place", Callers = CallerKinds.User | CallerKinds.Service)]
public sealed record PlaceOrder(Guid CartId, string City) : ICommand<OrderReceipt>;

public sealed class PlaceOrderHandler(CallLog log) : ICommandHandler<PlaceOrder, OrderReceipt>
{
    public ValueTask<OrderReceipt> HandleAsync(PlaceOrder command, CancellationToken ct)
    {
        log.Add("handler");
        return new(new OrderReceipt(command.CartId));
    }
}

public sealed class PlaceOrderValidator(CallLog log) : IValidator<PlaceOrder>
{
    public ValueTask<ValidationResult> ValidateAsync(PlaceOrder message, CancellationToken ct)
    {
        log.Add("validator");
        return new(string.IsNullOrWhiteSpace(message.City)
            ? ValidationResult.Invalid(nameof(PlaceOrder.City), "City is required.")
            : ValidationResult.Valid);
    }
}

public sealed record CancelOrder(Guid OrderId) : ICommand;

public sealed class CancelOrderHandler(CallLog log) : ICommandHandler<CancelOrder>
{
    public ValueTask HandleAsync(CancelOrder command, CancellationToken ct)
    {
        log.Add("cancel");
        return default;
    }
}

public sealed record GetProduct(string Sku) : IQuery<ProductDto?>;

public sealed class GetProductHandler : IQueryHandler<GetProduct, ProductDto?>
{
    public ValueTask<ProductDto?> HandleAsync(GetProduct query, CancellationToken ct) =>
        new(query.Sku == "SKU-1" ? new ProductDto("SKU-1", "Kettle") : null);
}
