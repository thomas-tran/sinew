using System;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Sinew.Infrastructure;
using Sinew.Tests.Shop;
using Sinew.Tests.Support;

namespace Sinew.Tests;

public class ManifestTests
{
    private static IRouteManifest ManifestOf(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection().AddSinew().AddTestsModule();
        configure?.Invoke(services);
        return services.BuildServiceProvider().GetRequiredService<IRouteManifest>();
    }

    private static RouteDescriptor Descriptor(
        string id,
        RouteKind kind = RouteKind.Command,
        AccessLevel access = AccessLevel.Internal,
        string? policy = null,
        CallerKinds callers = CallerKinds.None,
        params string[] pipeline) =>
        new(id, kind, access, policy, callers, pipeline: pipeline);

    [Fact]
    public void Routes_are_sorted_by_route_id_with_ordinal_comparison()
    {
        var ids = ManifestOf().Routes.Select(r => r.Id).ToArray();

        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
    }

    [Fact]
    public void Routes_include_a_protected_command_with_its_policy_callers_and_validation()
    {
        var route = ManifestOf().Routes.Single(r => r.Id == typeof(PlaceOrder).FullName);

        Assert.Equal(RouteKind.Command, route.Kind);
        Assert.Equal(AccessLevel.Protected, route.Access);
        Assert.Equal("Orders.Place", route.Policy);
        Assert.Equal(CallerKinds.User | CallerKinds.Service, route.Callers);
        Assert.True(route.HasValidation);
    }

    [Fact]
    public void Routes_include_stream_queries_with_the_stream_kind()
    {
        var route = ManifestOf().Routes.Single(r => r.Id == typeof(WatchStock).FullName);

        Assert.Equal(RouteKind.Stream, route.Kind);
    }

    [Fact]
    public void Routes_include_a_route_with_a_resource_authorizer()
    {
        var route = ManifestOf().Routes.Single(r => r.Id == typeof(GetOrderStatus).FullName);

        Assert.True(route.HasResourceAuthorizer);
    }

    [Fact]
    public void Routes_list_an_event_once_even_when_its_module_is_registered_twice()
    {
        var manifest = ManifestOf(services => services.AddTestsModule());

        Assert.Single(manifest.Routes, r => r.Id == typeof(OrderPlaced).FullName);
    }

    [Fact]
    public void Routes_carry_the_pipeline_the_generator_wrote()
    {
        var route = ManifestOf().Routes.Single(r => r.Id == typeof(PlaceOrder).FullName);

        Assert.Equal(
            ["Telemetry", "Admission", "Access", $"Validator:{typeof(PlaceOrderValidator).FullName}", $"Handler:{typeof(PlaceOrderHandler).FullName}"],
            route.Pipeline);
    }

    [Fact]
    public void ToJson_is_identical_for_two_containers_that_register_the_same_modules()
    {
        Assert.Equal(ManifestOf().ToJson(), ManifestOf().ToJson());
    }

    [Fact]
    public void ToJson_starts_with_the_schema_and_manifest_version()
    {
        var json = ManifestOf().ToJson();

        Assert.StartsWith("{\n  \"$schema\": \"urn:sinew:manifest:1\",\n  \"manifestVersion\": 1,\n  \"routes\": [", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ToJson_writes_one_protected_route_in_the_documented_shape()
    {
        var manifest = RouteManifest.Create([Descriptor("Shop.Orders.PlaceOrder", RouteKind.Command, AccessLevel.Protected, "Orders.Place", CallerKinds.User | CallerKinds.Service, "Telemetry", "Handler:Shop.Orders.PlaceOrderHandler")]);

        Assert.Equal(
            """
            {
              "$schema": "urn:sinew:manifest:1",
              "manifestVersion": 1,
              "routes": [
                {
                  "id": "Shop.Orders.PlaceOrder",
                  "kind": "command",
                  "access": {
                    "level": "protected",
                    "policy": "Orders.Place",
                    "callers": [
                      "Service",
                      "User"
                    ]
                  },
                  "validation": false,
                  "resourceAuthorizer": false,
                  "pipeline": [
                    "Telemetry",
                    "Handler:Shop.Orders.PlaceOrderHandler"
                  ]
                }
              ]
            }

            """.ReplaceLineEndings("\n"),
            manifest.ToJson());
    }

    [Fact]
    public void ToJson_omits_the_policy_of_a_route_without_one_and_lists_no_callers_for_an_internal_route()
    {
        var json = RouteManifest.Create([Descriptor("Shop.Orders.Ping", RouteKind.Query)]).ToJson();

        Assert.DoesNotContain("\"policy\"", json, StringComparison.Ordinal);
        Assert.Contains("\"callers\": []", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ToJson_does_not_depend_on_the_order_routes_were_registered_in()
    {
        var a = Descriptor("A.First");
        var b = Descriptor("B.Second");

        Assert.Equal(RouteManifest.Create([a, b]).ToJson(), RouteManifest.Create([b, a]).ToJson());
    }

    [Fact]
    public void ToJson_ends_with_one_newline_and_uses_no_carriage_returns()
    {
        var json = ManifestOf().ToJson();

        Assert.EndsWith("}\n", json, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', json);
    }

    [Fact]
    public void Create_merges_the_handlers_of_an_event_that_two_modules_handle_in_name_order()
    {
        var first = Descriptor("Shop.Orders.OrderPlaced", RouteKind.Event, pipeline: ["Telemetry", "Admission", "Access", "Handler:Billing.Charge"]);
        var second = Descriptor("Shop.Orders.OrderPlaced", RouteKind.Event, pipeline: ["Telemetry", "Admission", "Access", "Handler:Audit.Record"]);

        var route = Assert.Single(RouteManifest.Create([first, second]).Routes);

        Assert.Equal(["Telemetry", "Admission", "Access", "Handler:Audit.Record", "Handler:Billing.Charge"], route.Pipeline);
    }

    [Fact]
    public void Create_when_two_routes_share_an_id_and_are_not_events_throws_naming_the_route()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            RouteManifest.Create([Descriptor("Shop.Orders.PlaceOrder"), Descriptor("Shop.Orders.PlaceOrder")]));

        Assert.Contains("Shop.Orders.PlaceOrder", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_when_two_event_routes_disagree_on_access_throws_naming_the_route()
    {
        var open = Descriptor("Shop.Orders.OrderPlaced", RouteKind.Event);
        var closed = Descriptor("Shop.Orders.OrderPlaced", RouteKind.Event, AccessLevel.Protected, "P", CallerKinds.User);

        var ex = Assert.Throws<InvalidOperationException>(() => RouteManifest.Create([open, closed]));

        Assert.Contains("Shop.Orders.OrderPlaced", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_returns_the_routes_that_ToJson_wrote()
    {
        var original = ManifestOf();

        var read = RouteManifestJson.Read(original.ToJson());

        Assert.Equal(original.Routes.Select(Summarize), read.Select(Summarize));
    }

    [Fact]
    public void Read_when_the_manifest_version_is_unknown_throws_naming_the_version()
    {
        var ex = Assert.Throws<FormatException>(() => RouteManifestJson.Read("{ \"manifestVersion\": 7, \"routes\": [] }"));

        Assert.Contains("7", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{ \"manifestVersion\": 1 }")]
    [InlineData("{ \"manifestVersion\": 1, \"routes\": [ { \"id\": \"A\" } ] }")]
    [InlineData("{ \"manifestVersion\": 1, \"routes\": [ { \"id\": \"A\", \"kind\": \"nope\", \"access\": { \"level\": \"internal\", \"callers\": [] }, \"validation\": false, \"resourceAuthorizer\": false, \"pipeline\": [] } ] }")]
    public void Read_when_the_document_is_not_a_manifest_throws_a_format_exception(string json)
    {
        Assert.Throws<FormatException>(() => RouteManifestJson.Read(json));
    }

    [Theory]
    [InlineData("\"policy\": 5,", "[]", "[]")]
    [InlineData("", "[ 5 ]", "[]")]
    [InlineData("", "[ null ]", "[]")]
    [InlineData("", "[]", "[ 5 ]")]
    [InlineData("", "[]", "[ null ]")]
    public void Read_when_a_policy_caller_or_pipeline_entry_has_the_wrong_type_throws_a_format_exception(string policy, string callers, string pipeline)
    {
        var json = $$"""
            { "manifestVersion": 1, "routes": [ { "id": "A", "kind": "command",
              "access": { "level": "protected", {{policy}} "callers": {{callers}} },
              "validation": false, "resourceAuthorizer": false, "pipeline": {{pipeline}} } ] }
            """;

        Assert.Throws<FormatException>(() => RouteManifestJson.Read(json));
    }

    [Fact]
    public void Assembly_route_attributes_describe_the_same_routes_as_the_runtime_manifest()
    {
        var fromAttributes = typeof(PlaceOrder).Assembly.GetCustomAttributes<SinewRouteAttribute>()
            .Select(a => new RouteDescriptor(a.Id, a.Kind, a.Access, a.Policy, a.Callers, a.HasValidation, a.HasResourceAuthorizer, a.Pipeline))
            .OrderBy(r => r.Id, StringComparer.Ordinal);

        Assert.Equal(ManifestOf().Routes.Select(Summarize), fromAttributes.Select(Summarize));
    }

    private static string Summarize(RouteDescriptor route) =>
        $"{route.Id}|{route.Kind}|{route.Access}|{route.Policy}|{(int)route.Callers}|{route.HasValidation}|{route.HasResourceAuthorizer}|{string.Join(',', route.Pipeline)}";
}
