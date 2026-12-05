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
        var strategy = plan.Event.PublishStrategy is { } value ? $"(global::Sinew.PublishStrategy){value}" : "null";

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
            w.Line($"    : base({Naming.Literal(Naming.RouteId(evt))}, {strategy}, {Naming.AccessArguments(plan.Event.Access)})");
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
                foreach (var type in RegisteredTypes(plan))
                {
                    w.Line($"global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddScoped<{type}>(services);");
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

    private static IEnumerable<string> RegisteredTypes(GenerationPlan plan) =>
        plan.Routes
            .SelectMany(r => new[] { r.Handler }
                .Concat(r.Validators)
                .Concat(r.Authorizers)
                .Concat(r.BeforeHooks)
                .Concat(r.AfterHooks)
                .Concat(r.FinallyHooks)
                .Select(i => i.Type)
                .Concat(r.Behaviors))
            .Concat(plan.Events.SelectMany(e => e.Handlers).Select(i => i.Type))
            .Distinct()
            .OrderBy(t => t, StringComparer.Ordinal);
}
