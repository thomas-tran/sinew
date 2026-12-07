using System;
using System.ComponentModel;
using System.Reflection;
using Sinew.Infrastructure;

namespace Sinew.Tests;

/// <summary>
/// Generator-facing types stay public because generated code in the user's assembly calls them, but they are hidden from
/// IntelliSense so adopters do not discover them as API.
/// </summary>
public class PublicSurfaceTests
{
    [Theory]
    [InlineData(typeof(SinewModuleAttribute))]
    [InlineData(typeof(DispatchScope))]
    public void Generator_facing_type_is_hidden_from_editor(Type type)
    {
        var attribute = type.GetCustomAttribute<EditorBrowsableAttribute>();

        Assert.NotNull(attribute);
        Assert.Equal(EditorBrowsableState.Never, attribute.State);
    }
}
