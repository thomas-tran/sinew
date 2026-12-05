using System;
using System.Linq;
using System.Threading.Tasks;
using CsCheck;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

/// <summary>Randomised checks of guarantees that must hold for every input. Seeds are fixed so a failure reproduces.</summary>
public class PropertyTests
{
    private const string Seed = "0N0XIzNsQ0O2";
    private static readonly Guid Cart = Guid.Parse("00000000-0000-0000-0000-00000000c001");

    private static readonly Gen<ICallerContext> Callers = Gen.OneOf(
        TestCallers.User(),
        TestCallers.Service(),
        TestCallers.Workload(),
        TestCallers.Device(),
        TestCallers.System());

    [Fact]
    public async Task The_handler_runs_only_when_access_and_validation_both_pass()
    {
        var gen = Gen.Select(Callers, Gen.Bool, Gen.Bool);

        await gen.SampleAsync(
            async (caller, policyAllows, cityGiven) =>
            {
                await using var harness = Harness.Create(
                    caller,
                    configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator(policyAllows ? ["Orders.Place"] : [])));

                var result = await harness.TrySend(new PlaceOrder(Cart, cityGiven ? "Sydney" : " "));

                var kindAllowed = caller.Kind is CallerKind.User or CallerKind.Service;
                var shouldRun = kindAllowed && policyAllows && cityGiven;
                Assert.Equal(shouldRun, harness.Log.Entries.Contains("handler"));
                Assert.Equal(shouldRun, result.IsSuccess);
            },
            seed: Seed,
            iter: 300,
            threads: 1);
    }

    [Fact]
    public async Task Calls_in_one_scope_do_not_affect_each_other()
    {
        var gen = Gen.Bool.List[1, 20];

        await gen.SampleAsync(
            async cityGivenPerCall =>
            {
                await using var harness = Harness.Create(
                    TestCallers.User(),
                    configure: s => s.AddSingleton<IAccessPolicyEvaluator>(new FakePolicyEvaluator("Orders.Place")));

                foreach (var cityGiven in cityGivenPerCall)
                {
                    var result = await harness.TrySend(new PlaceOrder(Cart, cityGiven ? "Sydney" : string.Empty));

                    Assert.Equal(cityGiven, result.IsSuccess);
                }

                Assert.Equal(cityGivenPerCall.Count(given => given), harness.Log.Entries.Count(e => e == "handler"));
            },
            seed: Seed,
            iter: 200,
            threads: 1);
    }
}
