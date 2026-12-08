using System;
using DocSamples.WarehouseDispatch;

namespace DocSamples.Tests;

public class WarehouseDispatchTests
{
    [Fact]
    public void A_lost_reply_is_recovered_by_the_request_id_and_a_retry_creates_no_second_dispatch()
    {
        var warehouse = new WarehouseSimulator();
        var requestId = Guid.NewGuid();

        var recovered = DispatchWorker.SubmitOrRecover(warehouse, requestId, loseReply: true);
        var retried = DispatchWorker.SubmitOrRecover(warehouse, requestId, loseReply: false);

        Assert.Equal("accepted", recovered.Status);
        Assert.Equal(recovered.WarehouseReference, retried.WarehouseReference);
    }

    [Fact]
    public void A_different_request_id_is_a_different_dispatch()
    {
        var warehouse = new WarehouseSimulator();

        var first = DispatchWorker.SubmitOrRecover(warehouse, Guid.NewGuid(), loseReply: false);
        var second = DispatchWorker.SubmitOrRecover(warehouse, Guid.NewGuid(), loseReply: false);

        Assert.NotEqual(first.WarehouseReference, second.WarehouseReference);
    }
}
