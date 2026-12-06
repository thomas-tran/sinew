using System;

namespace Sinew.Tool;

/// <summary>A failure the user can fix (a bad argument, a missing file, a build error). The message is shown as is; the exit code is 2.</summary>
internal sealed class ToolException : Exception
{
    public ToolException(string message)
        : base(message)
    {
    }
}
