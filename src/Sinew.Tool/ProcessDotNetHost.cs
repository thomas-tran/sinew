using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Sinew.Tool;

/// <summary>Starts the <c>dotnet</c> that is on the path and returns what it printed. Arguments are passed as a list, never through a shell.</summary>
internal sealed class ProcessDotNetHost : IDotNetHost
{
    public HostResult Run(IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new ToolException("Could not start 'dotnet'. Is the .NET SDK on the path?");
        var errors = new StringBuilder();
        process.ErrorDataReceived += (_, e) => errors.AppendLine(e.Data);
        process.BeginErrorReadLine();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return new HostResult(process.ExitCode, process.ExitCode == 0 ? output : output + errors);
    }
}
