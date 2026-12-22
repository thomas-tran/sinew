using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;

namespace Sinew.Generators;

/// <summary>Emits the pipeline of one command or query route as straight-line C# with no reflection.</summary>
internal static class RouteEmitter
{
    private const string Task = "global::System.Threading.Tasks.ValueTask";
    private const string Ct = "global::System.Threading.CancellationToken";
    private const string Scope = "global::Sinew.Infrastructure.DispatchScope";
    private const string Infra = "global::Sinew.Infrastructure";

    public static string Emit(RoutePlan plan)
    {
        var m = plan.Message;
        var w = new SourceWriter();
        Naming.WriteHeader(w);
        if (plan.ResultAnnotationsDiffer)
        {
            // The compiler counts string and string? as one type, so a handler may differ from its message in the annotation alone.
            // The warning would then land in generated code the user cannot edit.
            w.Line("#pragma warning disable CS8619");
            w.Line();
        }

        w.Line("namespace Sinew.Generated;");
        w.Line();
        w.Line(Naming.GeneratedCodeAttribute);

        var isStream = m.Kind == MessageKind.StreamQuery;
        var baseClass = isStream ? $"{Infra}.StreamRoute<{m.Fqn}, {m.ResultFqn}>" : $"{Infra}.Route<{m.Fqn}, {m.ResultFqn}>";
        using (w.Block($"internal sealed class {Naming.RouteClass(m.Fqn)} : {baseClass}"))
        {
            w.Line($"public static readonly {Naming.RouteClass(m.Fqn)} Instance = new();");
            w.Line();
            EmitConstructor(w, plan);

            if (plan.Validators.Length > 0)
            {
                w.Line();
                EmitValidation(w, plan);
            }

            if (plan.Authorizers.Length > 0)
            {
                w.Line();
                EmitAuthorization(w, plan);
            }

            w.Line();
            if (isStream)
            {
                EmitStreamInvokeStage(w, plan);
                w.Line();
                EmitStreamHandlerCall(w, plan);
            }
            else
            {
                EmitInvokeStage(w, plan);
                w.Line();
                EmitHandlerCall(w, plan);
            }
        }

        return w.ToString();
    }

    private static void EmitConstructor(SourceWriter w, RoutePlan plan)
    {
        var m = plan.Message;
        w.Line($"private {Naming.RouteClass(m.Fqn)}()");
        w.Line($"    : base(new {Infra}.RouteDescriptor(");
        w.Line($"        {Naming.Literal(Naming.RouteId(m.Fqn))}, {Infra}.RouteKind.{Naming.KindName(m.Kind)}, {Naming.AccessArguments(m.Access)},");
        w.Line($"        hasValidation: {Naming.Bool(plan.Validators.Length > 0)}, hasResourceAuthorizer: {Naming.Bool(plan.Authorizers.Length > 0)},");
        w.Line($"        pipeline: {Naming.StringList(PipelineStages.For(plan))}))");
        w.Line("{");
        w.Line("}");
    }

    private static void EmitValidation(SourceWriter w, RoutePlan plan)
    {
        var m = plan.Message;
        using (w.Block($"protected override async {Task}<global::Sinew.ValidationResult> ValidateAsync({m.Fqn} message, {Scope} scope, {Ct} ct)"))
        {
            for (var i = 0; i < plan.Validators.Length; i++)
            {
                if (i > 0)
                {
                    w.Line("if (!result.IsValid)");
                    w.Line("{");
                    w.Line("    return result;");
                    w.Line("}");
                    w.Line();
                }

                var declare = i == 0 ? "var " : string.Empty;
                w.Line($"{declare}result = await {Resolve(plan.Validators[i])}.ValidateAsync(message, ct).ConfigureAwait(false);");
            }

            w.Line("return result;");
        }
    }

    private static void EmitAuthorization(SourceWriter w, RoutePlan plan)
    {
        var m = plan.Message;
        using (w.Block($"protected override async {Task}<global::Sinew.AuthorizationOutcome> AuthorizeResourceAsync({m.Fqn} message, global::Sinew.ICallerContext caller, {Scope} scope, {Ct} ct)"))
        {
            for (var i = 0; i < plan.Authorizers.Length; i++)
            {
                w.Line($"var outcome{i} = await {Resolve(plan.Authorizers[i])}.AuthorizeAsync(message, caller, ct).ConfigureAwait(false);");
                w.Line($"if (outcome{i} != global::Sinew.AuthorizationOutcome.Allow)");
                w.Line("{");
                w.Line($"    return outcome{i};");
                w.Line("}");
                w.Line();
            }

            w.Line("return global::Sinew.AuthorizationOutcome.Allow;");
        }
    }

    private static string Resolve(ImplRef impl) => impl.Receiver($"scope.GetRequiredService<{impl.Type}>()");

    private static void EmitInvokeStage(SourceWriter w, RoutePlan plan)
    {
        var m = plan.Message;
        var signature = $"public override {Task}<{m.ResultFqn}> InvokeStage(int stage, {m.Fqn} message, {Scope} scope, {Ct} ct)";

        if (plan.Behaviors.Length == 0)
        {
            w.Line($"{signature} =>");
            w.Line("    InvokeHandlerAsync(message, scope, ct);");
            return;
        }

        w.Line($"{signature} => stage switch");
        w.Line("{");
        for (var i = 0; i < plan.Behaviors.Length; i++)
        {
            w.Line($"    {i} => {Resolve(plan.Behaviors[i])}.HandleAsync(message, new global::Sinew.Next<{m.Fqn}, {m.ResultFqn}>(this, scope, {i + 1}), ct),");
        }

        w.Line("    _ => InvokeHandlerAsync(message, scope, ct),");
        w.Line("};");
    }

    private static void EmitStreamInvokeStage(SourceWriter w, RoutePlan plan)
    {
        var m = plan.Message;
        var signature = $"public override global::System.Collections.Generic.IAsyncEnumerable<{m.ResultFqn}> InvokeStage(int stage, {m.Fqn} message, {Scope} scope, {Ct} ct)";

        if (plan.Behaviors.Length == 0)
        {
            w.Line($"{signature} =>");
            w.Line("    InvokeHandlerAsync(message, scope, ct);");
            return;
        }

        // Each behavior gets a delegate for the rest of the pipeline. One allocation per stage per stream, not per item.
        w.Line($"{signature} => stage switch");
        w.Line("{");
        for (var i = 0; i < plan.Behaviors.Length; i++)
        {
            w.Line($"    {i} => {Resolve(plan.Behaviors[i])}.HandleAsync(message, (next, nextCt) => InvokeStage({i + 1}, next, scope, nextCt), ct),");
        }

        w.Line("    _ => InvokeHandlerAsync(message, scope, ct),");
        w.Line("};");
    }

    private static void EmitStreamHandlerCall(SourceWriter w, RoutePlan plan)
    {
        var m = plan.Message;
        var hasBefore = plan.BeforeHooks.Length > 0;
        var hasFinally = plan.FinallyHooks.Length > 0;
        var sequence = $"global::System.Collections.Generic.IAsyncEnumerable<{m.ResultFqn}>";
        var call = $"{Resolve(plan.Handler)}.HandleAsync(message, ct)";

        // The innermost method is the handler, with the before hooks in front of it when there are any.
        var core = hasFinally ? "HookedAsync" : "InvokeHandlerAsync";
        if (hasBefore)
        {
            using (w.Block($"private static async {sequence} {core}({m.Fqn} message, {Scope} scope, [global::System.Runtime.CompilerServices.EnumeratorCancellation] {Ct} ct)"))
            {
                EmitStreamBody(w, plan, call);
            }
        }
        else
        {
            w.Line($"private static {sequence} {core}({m.Fqn} message, {Scope} scope, {Ct} ct) =>");
            w.Line($"    {call};");
        }

        if (!hasFinally)
        {
            return;
        }

        // Finally hooks run when the stream ends however it ends. The helper sees the failure; the iterator above cannot catch it.
        w.Line();
        w.Line($"private static {sequence} InvokeHandlerAsync({m.Fqn} message, {Scope} scope, {Ct} ct) =>");
        w.Line($"    {Infra}.RouteSupport.WithFinally(HookedAsync(message, scope, ct), failure => FinallyAsync(message, scope, failure), ct);");
        w.Line();
        using (w.Block($"private static async {Task} FinallyAsync({m.Fqn} message, {Scope} scope, global::System.Exception? failure)"))
        {
            EmitFinallyHooks(w, plan);
        }
    }

    private static void EmitStreamBody(SourceWriter w, RoutePlan plan, string call)
    {
        // Before hooks run once, when the stream starts; the items then pass through untouched.
        for (var i = 0; i < plan.BeforeHooks.Length; i++)
        {
            w.Line($"if ({Infra}.RouteSupport.ShouldEndStream(await {Resolve(plan.BeforeHooks[i])}.BeforeAsync(message, ct).ConfigureAwait(false)))");
            w.Line("{");
            w.Line("    yield break;");
            w.Line("}");
            w.Line();
        }

        w.Line($"await foreach (var item in global::System.Threading.Tasks.TaskAsyncEnumerableExtensions.ConfigureAwait({call}, false))");
        w.Line("{");
        w.Line("    yield return item;");
        w.Line("}");
    }

    private static void EmitHandlerCall(SourceWriter w, RoutePlan plan)
    {
        var m = plan.Message;
        var hasHooks = plan.BeforeHooks.Length + plan.AfterHooks.Length + plan.FinallyHooks.Length > 0;
        var signature = $"{Task}<{m.ResultFqn}> InvokeHandlerAsync({m.Fqn} message, {Scope} scope, {Ct} ct)";
        var call = $"{Resolve(plan.Handler)}.HandleAsync(message, ct)";
        var isVoid = m.Kind == MessageKind.CommandWithoutResult;

        if (!hasHooks)
        {
            w.Line($"private static {signature} =>");
            w.Line(isVoid ? $"    {Infra}.RouteSupport.ToUnit({call});" : $"    {call};");
            return;
        }

        using (w.Block($"private static async {signature}"))
        {
            if (plan.FinallyHooks.Length > 0)
            {
                w.Line("global::System.Exception? failure = null;");
                using (w.Block("try"))
                {
                    EmitHookedBody(w, plan, call, isVoid);
                }

                w.Line("catch (global::System.Exception ex)");
                w.Line("{");
                w.Line("    failure = ex;");
                w.Line("    throw;");
                w.Line("}");
                using (w.Block("finally"))
                {
                    EmitFinallyHooks(w, plan);
                }
            }
            else
            {
                EmitHookedBody(w, plan, call, isVoid);
            }
        }
    }

    private static void EmitHookedBody(SourceWriter w, RoutePlan plan, string call, bool isVoid)
    {
        var m = plan.Message;
        for (var i = 0; i < plan.BeforeHooks.Length; i++)
        {
            w.Line($"if ({Infra}.RouteSupport.ShouldStop<{m.ResultFqn}>(await {Resolve(plan.BeforeHooks[i])}.BeforeAsync(message, ct).ConfigureAwait(false), out var stopped{i}))");
            w.Line("{");
            w.Line($"    return stopped{i}!;");
            w.Line("}");
            w.Line();
        }

        if (isVoid)
        {
            w.Line($"await {call}.ConfigureAwait(false);");
            w.Line("var result = default(global::Sinew.Unit);");
        }
        else
        {
            w.Line($"var result = await {call}.ConfigureAwait(false);");
        }

        foreach (var hook in plan.AfterHooks)
        {
            w.Line($"await {Resolve(hook)}.AfterAsync(message, result, ct).ConfigureAwait(false);");
        }

        w.Line("return result;");
    }

    private static void EmitFinallyHooks(SourceWriter w, RoutePlan plan)
    {
        var routeId = Naming.Literal(Naming.RouteId(plan.Message.Fqn));
        foreach (var hook in plan.FinallyHooks)
        {
            using (w.Block("try"))
            {
                w.Line($"await {Resolve(hook)}.FinallyAsync(message, failure, global::System.Threading.CancellationToken.None).ConfigureAwait(false);");
            }

            w.Line("catch (global::System.Exception hookFailure)");
            w.Line("{");
            w.Line($"    scope.ReportFinallyHookFailure({routeId}, {Naming.Literal(Naming.RouteId(hook.Type))}, hookFailure);");
            w.Line("}");
        }
    }
}

internal static class Naming
{
    public const string GeneratedCodeAttribute = "[global::System.CodeDom.Compiler.GeneratedCode(\"Sinew.Generators\", \"1.0\")]";

    public static void WriteHeader(SourceWriter w)
    {
        w.Line("// <auto-generated>Generated by Sinew.Generators. Changes are lost on rebuild.</auto-generated>");
        w.Line("#nullable enable");
        w.Line();
    }

    /// <summary>The name of the matching <c>RouteKind</c> member.</summary>
    public static string KindName(MessageKind kind) => kind switch
    {
        MessageKind.Query => "Query",
        MessageKind.StreamQuery => "Stream",
        MessageKind.Event => "Event",
        _ => "Command",
    };

    public static string RouteId(string fqn) => fqn.Replace("global::", string.Empty);

    public static string RouteClass(string fqn) => Identifier(fqn) + "_Route";

    public static string EventRouteClass(string fqn) => Identifier(fqn) + "_EventRoute";

    public static string RouteFile(string fqn) => FileName(Identifier(fqn), "_Route.g.cs");

    public static string EventRouteFile(string fqn) => FileName(Identifier(fqn), "_EventRoute.g.cs");

    // A file system limits one file name to 255 characters, and with EmitCompilerGeneratedFiles a longer one fails the build (CS0016).
    // The limit here is lower because editors and other tools may still limit the whole path to 260.
    private const int MaxFileNameLength = 120;

    // Only the file name is shortened. The class keeps its full name, so a stack trace still names the message.
    private static string FileName(string identifier, string suffix)
    {
        if (identifier.Length + suffix.Length <= MaxFileNameLength)
        {
            return identifier + suffix;
        }

        var ending = "_" + StableHash(identifier) + suffix;
        return identifier.Substring(0, MaxFileNameLength - ending.Length) + ending;
    }

    // string.GetHashCode differs from one process to the next, which would rename the file on every build.
    private static string StableHash(string text)
    {
        using var sha = SHA256.Create();
        return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(text)).Take(8).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
    }

    public static string Literal(string? value) => value is null ? "null" : SymbolDisplay.FormatLiteral(value, quote: true);

    /// <summary>A collection expression of string literals, for a parameter typed as a list.</summary>
    public static string StringList(IReadOnlyList<string> values) => "[" + string.Join(", ", values.Select(Literal)) + "]";

    public static string Bool(bool value) => value ? "true" : "false";

    /// <summary>The access level, policy and caller kinds, in the order the route constructors take them.</summary>
    public static string AccessArguments(AccessFact? access) => access is null
        ? "global::Sinew.Infrastructure.AccessLevel.Internal, null, global::Sinew.CallerKinds.None"
        : $"global::Sinew.Infrastructure.AccessLevel.Protected, {Literal(access.Policy)}, (global::Sinew.CallerKinds){EnumValue(access.Callers)}";

    /// <summary>An enum constant for a cast. A negative value needs parentheses, or <c>(T)-1</c> parses as a subtraction.</summary>
    public static string EnumValue(int value) =>
        value < 0 ? "(" + value.ToString(CultureInfo.InvariantCulture) + ")" : value.ToString(CultureInfo.InvariantCulture);

    // Injective on valid type names: "." becomes "_" and a literal "_" becomes "_5f_" like any other escaped character, so N.A_B and N_A.B
    // stay distinct. The escape starts with a digit, which no identifier does, so it cannot be read as "." plus a name.
    // Colliding hint names would make AddSource throw and drop every route.
    private static string Identifier(string fqn)
    {
        var builder = new StringBuilder();
        foreach (var c in RouteId(fqn))
        {
            builder.Append(c switch
            {
                '.' => "_",
                _ when char.IsLetterOrDigit(c) => c.ToString(),
                _ => $"_{(int)c:x}_",
            });
        }

        return builder.ToString();
    }
}
