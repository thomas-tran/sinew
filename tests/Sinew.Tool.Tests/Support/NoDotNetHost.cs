using System;
using System.Collections.Generic;

namespace Sinew.Tool.Tests.Support;

/// <summary>Fails a test that starts <c>dotnet</c> although it passes only files.</summary>
internal sealed class NoDotNetHost : IDotNetHost
{
    public HostResult Run(IReadOnlyList<string> arguments) => throw new InvalidOperationException("The tests pass assemblies, so dotnet must not be started.");
}
