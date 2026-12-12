using System;
using Sinew.Tool;

return await SinewCli.RunAsync(args, Console.Out, Console.Error, new ProcessDotNetHost()).ConfigureAwait(false);
