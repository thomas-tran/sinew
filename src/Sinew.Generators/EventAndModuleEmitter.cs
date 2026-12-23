using System;
using System.Collections.Generic;
using System.Linq;

namespace Sinew.Generators;

/// <summary>Emits event routes and the module registration that wires everything into DI.</summary>
internal static class EventAndModuleEmitter
{
    private const string Task = "global::System.Threading.Tasks.ValueTask";
    private const string Ct = "global::System.Threading.CancellationToken";
    private const string Services = "global::Microsoft.Extensions.DependencyInjection.IServiceCollection";

    public static string EmitEventRoute(EventPlan plan)
    {
        var evt = plan.Event.Fqn;
        var className = Naming.EventRouteClass(evt);
        var strategy = plan.Event.PublishStrategy is { } value ? $"(global::Sinew.PublishStrategy){Naming.EnumValue(value)}" : "null";

        var w = new SourceWriter();
        Naming.WriteHeader(w);
        w.Line("namespace Sinew.Generated;");
        w.Line();
        w.Line(Naming.GeneratedCodeAttribute);
        using (w.Block($"internal sealed class {className} : global::Sinew.Infrastructure.EventRoute<{evt}>"))
        {
            w.Line($"public static readonly {className} Instance = new();");
            w.Line();
            w.Line($"private {className}()");
            w.Line($"    : base({Naming.Literal(Naming.RouteId(evt))}, {strategy}, {Naming.AccessArguments(plan.Event.Access)},");
            w.Line($"        pipeline: {Naming.StringList(PipelineStages.For(plan))})");
            w.Line("{");
            w.Line("}");
            w.Line();
            w.Line($"protected override int HandlerCount => {plan.Handlers.Length};");
            w.Line();
            w.Line($"protected override {Task} InvokeHandlerAsync(int index, {evt} evt, global::System.IServiceProvider services, {Ct} ct) => index switch");
            w.Line("{");
            for (var i = 0; i < plan.Handlers.Length; i++)
            {
                var handler = plan.Handlers[i];
                var instance = handler.Receiver($"global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<{handler.Type}>(services)");
                w.Line($"    {i} => {instance}.HandleAsync(evt, ct),");
            }

            w.Line("    _ => throw new global::System.ArgumentOutOfRangeException(nameof(index)),");
            w.Line("};");
        }

        return w.ToString();
    }

    /// <summary>The routes of this assembly as assembly attributes, so a tool can read them from metadata without running code.</summary>
    public static string EmitManifest(GenerationPlan plan)
    {
        var w = new SourceWriter();
        Naming.WriteHeader(w);

        var routes = plan.Routes
            .Select(r => ManifestAttribute(r.Message, r.Validators.Length > 0, r.Authorizers.Length > 0, PipelineStages.For(r)))
            .Concat(plan.Events.Select(e => ManifestAttribute(e.Event, hasValidation: false, hasResourceAuthorizer: false, PipelineStages.For(e))))
            .OrderBy(entry => entry.Id, StringComparer.Ordinal);
        foreach (var route in routes)
        {
            w.Line(route.Line);
        }

        return w.ToString();
    }

    private static (string Id, string Line) ManifestAttribute(MessageFact message, bool hasValidation, bool hasResourceAuthorizer, IReadOnlyList<string> pipeline)
    {
        var id = Naming.RouteId(message.Fqn);
        var line = $"[assembly: global::Sinew.Infrastructure.SinewRoute({Naming.Literal(id)}, global::Sinew.Infrastructure.RouteKind.{Naming.KindName(message.Kind)}, {Naming.AccessArguments(message.Access)}, "
            + $"{Naming.Bool(hasValidation)}, {Naming.Bool(hasResourceAuthorizer)}, new string[] {{ {string.Join(", ", pipeline.Select(Naming.Literal))} }})]";
        return (id, line);
    }

    public static string EmitModule(GenerationPlan plan)
    {
        var w = new SourceWriter();
        Naming.WriteHeader(w);
        w.Line($"[assembly: global::Sinew.SinewModule({Naming.Literal(plan.ModuleName)})]");
        w.Line();
        w.Line("namespace Microsoft.Extensions.DependencyInjection;");
        w.Line();
        w.Line(Naming.GeneratedCodeAttribute);
        using (w.Block($"public static class {plan.ModuleName}ModuleServiceCollectionExtensions"))
        {
            w.Line($"/// <summary>Registers the handlers, hooks and routes of the {plan.ModuleName} module. Call it after AddSinew().</summary>");
            using (w.Block($"public static {Services} Add{plan.ModuleName}Module(this {Services} services)"))
            {
                var registrations = Registrations(plan).ToList();
                foreach (var registration in registrations)
                {
                    // The Lifetime member names are the TryAdd method suffixes: TryAddScoped, TryAddSingleton, TryAddTransient.
                    w.Line($"global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAdd{registration.Lifetime}<{registration.Type}>(services);");
                }

                foreach (var statement in BatchHandlerPlanner.Registrations(plan.BatchHandlers, registrations.Select(r => r.Type)))
                {
                    w.Line(statement);
                }

                foreach (var route in plan.Routes)
                {
                    w.Line($"global::Sinew.ServiceCollectionExtensions.AddSinewRoute(services, global::Sinew.Generated.{Naming.RouteClass(route.Message.Fqn)}.Instance);");
                }

                foreach (var evt in plan.Events)
                {
                    w.Line($"global::Sinew.ServiceCollectionExtensions.AddSinewEventRoute(services, global::Sinew.Generated.{Naming.EventRouteClass(evt.Event.Fqn)}.Instance);");
                }

                w.Line("return services;");
            }
        }

        return w.ToString();
    }

    // A type is registered once, so every ImplRef of one type carries the same lifetime and Distinct keeps a single entry.
    private static IEnumerable<ImplRef> Registrations(GenerationPlan plan) =>
        plan.Routes.SelectMany(r => r.Registered)
            .Concat(plan.Events.SelectMany(e => e.Handlers))
            .Select(r => new ImplRef(r.Type, null, r.Lifetime))
            .Distinct()
            .OrderBy(r => r.Type, StringComparer.Ordinal);
}
