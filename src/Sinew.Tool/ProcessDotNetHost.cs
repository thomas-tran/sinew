using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Sinew.Tool;

/// <summary>Starts the <c>dotnet</c> that is on the path and returns what it printed. Arguments are passed as a list, never through a shell.</summary>
internal sealed class ProcessDotNetHost : IDotNetHost
{
    private readonly string _fileName;

    public ProcessDotNetHost(string fileName = "dotnet") => _fileName = fileName;

    public HostResult Run(IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(_fileName) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Start(info);
        var errors = new StringBuilder();
        process.ErrorDataReceived += (_, e) => errors.AppendLine(e.Data);
        process.BeginErrorReadLine();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return new HostResult(process.ExitCode, process.ExitCode == 0 ? output : output + errors);
    }

    private static Process Start(ProcessStartInfo info)
    {
        try
        {
            return Process.Start(info) ?? throw CannotStart(info, "no process was created");
        }
        catch (Win32Exception ex)
        {
            throw CannotStart(info, ex.Message);
        }
    }

    private static ToolException CannotStart(ProcessStartInfo info, string reason) => new($"Could not start '{info.FileName}'. Is .NET on the path? {reason}");
}
