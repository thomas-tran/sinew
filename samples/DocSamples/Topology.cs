using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sinew.Messaging;

namespace DocSamples.Topology;

public static class TopologyFile
{
    // #region write-topology
    // In Program.cs, between Build() and Run():
    //     if (TopologyFile.TryWrite(app, args)) return;
    // No hosted service has started at that point, and creating the transport does not connect to the broker.
    public static bool TryWrite(IHost host, string[] args)
    {
        if (args is not ["--write-topology", var path])
        {
            return false;
        }

        File.WriteAllText(path, host.Services.GetRequiredService<MessagingTopology>().ToJson());
        return true;
    }
    // #endregion write-topology
}
