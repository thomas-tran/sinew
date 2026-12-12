using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Sinew.Generators;

namespace Sinew.Analyzers;

/// <summary>
/// SNW0201: a handler, behavior or hook blocks a thread on a task. Under load the blocked threads exhaust the thread
/// pool, and the continuations that would unblock them have no thread to run on.
/// </summary>
/// <remarks>
/// Limit: a task that is known to be complete, for example <c>a.Result</c> after <c>await Task.WhenAll(a, b)</c>, does
/// not block, but the analyzer does not track completion and reports it. Suppress it at that line with a comment.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BlockingOnAsyncAnalyzer : DiagnosticAnalyzer
{
    public const string DiagnosticId = "SNW0201";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Blocking on async in a handler",
        "Blocking on an async call in '{0}'. This can exhaust the thread pool under load.",
        "Sinew",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Handlers, behaviors and hooks run on the thread pool. Blocking a thread on a task with Result, Wait, GetAwaiter().GetResult() or Task.WaitAll/WaitAny ties the thread up until the task completes. Await the task instead.");

    // The contracts a user type implements to take part in a dispatch, matched by name like the generator does.
    private static readonly ImmutableArray<(string Name, int Arity)> StageContracts =
    [
        ("ICommandHandler", 1),
        ("ICommandHandler", 2),
        ("IQueryHandler", 2),
        ("IStreamQueryHandler", 2),
        ("IEventHandler", 1),
        ("IBehavior", 2),
        ("IStreamBehavior", 2),
        ("IValidator", 1),
        ("IResourceAuthorizer", 1),
        ("IBeforeHandler", 1),
        ("IAfterHandler", 2),
        ("IFinallyHandler", 1),
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Rule];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var task = context.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
        var genericTask = context.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
        var genericValueTask = context.Compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1");
        if (task is null)
        {
            return;
        }

        var blocking = new BlockingCalls(task, genericTask, genericValueTask);

        context.RegisterOperationAction(operation => Check(operation, operation.Operation, blocking.IsBlockingResult), OperationKind.PropertyReference);
        context.RegisterOperationAction(operation => Check(operation, operation.Operation, blocking.IsBlockingCall), OperationKind.Invocation);
    }

    private static void Check(OperationAnalysisContext context, IOperation operation, System.Func<IOperation, bool> isBlocking)
    {
        if (context.ContainingSymbol.ContainingType is not { } type || !isBlocking(operation) || !IsPipelineStage(type))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), type.Name));
    }

    internal static bool IsPipelineStage(INamedTypeSymbol type) =>
        type.AllInterfaces.Any(contract => StageContracts.Any(stage => SymbolMatching.IsSinew(contract, stage.Name, stage.Arity)));

    private sealed class BlockingCalls(INamedTypeSymbol task, INamedTypeSymbol? genericTask, INamedTypeSymbol? genericValueTask)
    {
        public bool IsBlockingResult(IOperation operation) =>
            operation is IPropertyReferenceOperation { Property: { Name: "Result" } property }
            && (Is(property.ContainingType, genericTask) || Is(property.ContainingType, genericValueTask));

        public bool IsBlockingCall(IOperation operation)
        {
            if (operation is not IInvocationOperation { TargetMethod: var method })
            {
                return false;
            }

            return method.Name switch
            {
                "Wait" => !method.IsStatic && Is(method.ContainingType, task),
                "WaitAll" or "WaitAny" => method.IsStatic && Is(method.ContainingType, task),
                "GetResult" => IsTaskAwaiter(method.ContainingType),
                _ => false,
            };
        }

        private static bool Is(INamedTypeSymbol type, INamedTypeSymbol? expected) =>
            SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, expected);

        // The awaiters of Task, ValueTask and their ConfigureAwait forms. Matched by name because the awaiter types are
        // not exposed as well-known types, and a user type with another namespace is never one of them.
        private static bool IsTaskAwaiter(INamedTypeSymbol type) =>
            type.ContainingNamespace is { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
            && type.Name is "TaskAwaiter" or "ValueTaskAwaiter" or "ConfiguredTaskAwaiter" or "ConfiguredValueTaskAwaiter";
    }
}
