using System.Threading.Tasks;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

/// <summary>Generic handlers dispatched through the real container: the generator wrote one closed route per closed message type.</summary>
public class GenericHandlerTests
{
    [Fact]
    public async Task Send_dispatches_each_closed_message_to_the_handler_closed_over_its_type_argument()
    {
        await using var harness = Harness.Create();

        var gadget = await harness.Send(Entities.RegisterGadget("G-1"));
        var gizmo = await harness.Send(Entities.RegisterGizmo("Z-1"));

        Assert.Equal(["Gadget/G-1", "Gizmo/Z-1"], new[] { gadget, gizmo });
        Assert.Equal(["register:Gadget:G-1", "register:Gizmo:Z-1"], harness.Log.Entries);
    }

    [Fact]
    public async Task Send_returns_the_result_typed_by_the_message_type_argument()
    {
        await using var harness = Harness.Create();

        var found = await harness.Send(Entities.FindGadget("G-1"));

        Assert.Null(found);
    }

    [Fact]
    public async Task A_closed_generic_message_nobody_wrote_in_source_has_no_route()
    {
        await using var harness = Harness.Create();

        var message = Entities.Infer(new Wildcard("W-1"));

        var result = await harness.TrySend(message);

        Assert.Equal(FailureKind.NotFound, result.Failure);
    }

    [Fact]
    public async Task A_generic_handler_keeps_the_lifetime_declared_on_its_open_type()
    {
        await using var harness = Harness.Create();

        await harness.Send(Entities.RetireGadget("G-1"));
        await harness.Send(Entities.RetireGadget("G-2"));

        Assert.Equal(["retire:Gadget:G-1", "retire:Gadget:G-2"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_runs_the_generic_event_handler_closed_over_the_event()
    {
        await using var harness = Harness.Create();

        await harness.Publish(Entities.GadgetRegistered("G-1"));

        Assert.Equal(["index:Gadget"], harness.Log.Entries);
    }

    [Fact]
    public async Task Publish_runs_a_handler_written_for_a_bare_type_parameter_for_each_event_that_satisfies_its_constraint()
    {
        await using var harness = Harness.Create();

        await harness.Publish(new GadgetRetired("G-1"));

        Assert.Equal(["audit:GadgetRetired"], harness.Log.Entries);
    }
}

// Register<Wildcard> is never written out in this project: Entities.Infer builds it through type inference, so the generator
// has no name to find and no route exists for it.
public sealed record Wildcard(string Sku) : ICatalogEntity;
