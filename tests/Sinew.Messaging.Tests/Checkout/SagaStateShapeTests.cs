using System.Reflection;
using Xunit;

namespace Sinew.Messaging.Tests.Checkout;

/// <summary>
/// The runtime reads <see cref="SagaState.Id"/> when it saves an instance and when it builds the timeout message, so a handler that
/// assigned it would move where the saga is stored. Only the framework may set it.
/// </summary>
public sealed class SagaStateShapeTests
{
    [Theory]
    [InlineData(nameof(SagaState.Id))]
    [InlineData(nameof(SagaState.Version))]
    public void Handlers_cannot_assign_the_framework_owned_properties(string name)
    {
        var setter = typeof(SagaState).GetProperty(name)!.GetSetMethod(nonPublic: false);

        Assert.Null(setter);
    }
}
