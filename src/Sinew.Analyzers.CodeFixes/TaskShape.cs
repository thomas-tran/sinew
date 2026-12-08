using Microsoft.CodeAnalysis;

namespace Sinew.Analyzers.CodeFixes;

/// <summary>The four task types an async method can return.</summary>
internal enum TaskShape
{
    Task,
    TaskOfResult,
    ValueTask,
    ValueTaskOfResult,
}

internal static class TaskShapes
{
    public static bool TryGet(ITypeSymbol type, out TaskShape shape)
    {
        shape = default;
        if (!IsTaskNamespace(type))
        {
            return false;
        }

        switch (type.Name, ((INamedTypeSymbol)type).Arity)
        {
            case ("Task", 0): shape = TaskShape.Task; return true;
            case ("Task", 1): shape = TaskShape.TaskOfResult; return true;
            case ("ValueTask", 0): shape = TaskShape.ValueTask; return true;
            case ("ValueTask", 1): shape = TaskShape.ValueTaskOfResult; return true;
            default: return false;
        }
    }

    public static bool ReturnsValue(this TaskShape shape) => shape is TaskShape.TaskOfResult or TaskShape.ValueTaskOfResult;

    /// <summary>True for the non-generic <c>Task</c> and <c>ValueTask</c> classes, the home of <c>CompletedTask</c> and <c>FromResult</c>.</summary>
    public static bool IsTaskClass(ITypeSymbol type) =>
        type is INamedTypeSymbol { Arity: 0, Name: "Task" or "ValueTask" } && IsTaskNamespace(type);

    private static bool IsTaskNamespace(ITypeSymbol type) =>
        type is INamedTypeSymbol { ContainingNamespace: { Name: "Tasks", ContainingNamespace: { Name: "Threading", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } };
}
