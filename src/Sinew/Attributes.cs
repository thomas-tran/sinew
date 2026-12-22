using System;
using System.ComponentModel;

namespace Sinew;

/// <summary>
/// Applies an open generic <see cref="IBehavior{TMessage, TResult}"/> to every route in the assembly whose
/// message satisfies the behavior's constraints. Events have no behaviors. Lower <see cref="Order"/> runs first; ties are broken by type name.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ApplyBehaviorAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="behaviorType">An open generic type such as <c>typeof(Timing&lt;,&gt;)</c>.</param>
    public ApplyBehaviorAttribute(Type behaviorType) => BehaviorType = behaviorType;

    /// <summary>The open generic behavior.</summary>
    public Type BehaviorType { get; }

    /// <summary>Position in the chain. Lower runs first.</summary>
    public int Order { get; set; }

    /// <summary>Limits the behavior to messages in this namespace or a namespace below it, matched by whole segments (<c>Shop.Orders</c> includes <c>Shop.Orders.Returns</c> but not <c>Shop.OrdersLegacy</c>). A trailing <c>.*</c> is allowed. Empty means all.</summary>
    public string Namespace { get; set; } = string.Empty;
}

/// <summary>Applies an open generic <see cref="IBehavior{TMessage, TResult}"/> to this message's route.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true, Inherited = false)]
public sealed class UseAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="behaviorType">An open generic type such as <c>typeof(Timing&lt;,&gt;)</c>.</param>
    public UseAttribute(Type behaviorType) => BehaviorType = behaviorType;

    /// <summary>The open generic behavior.</summary>
    public Type BehaviorType { get; }

    /// <summary>Position in the chain. Lower runs first.</summary>
    public int Order { get; set; }
}

/// <summary>Marks an assembly as containing Sinew routes. Emitted by the source generator.</summary>
/// <remarks>Public because generated code in the user's assembly applies it; hidden from IntelliSense because no one writes it by hand.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class SinewModuleAttribute : Attribute
{
    /// <summary>Creates the attribute.</summary>
    /// <param name="name">The module name; the generated registration method is <c>Add{name}Module</c>.</param>
    public SinewModuleAttribute(string name) => Name = name;

    /// <summary>The module name.</summary>
    public string Name { get; }
}
