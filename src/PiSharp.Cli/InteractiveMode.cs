using PiSharp.Cli.Cli;
using PiSharp.Core.Config;
using PiSharp.Core.Session;

namespace PiSharp.Cli;

public static class InteractiveMode
{
    public static int Run(AgentSession session, ParsedArgs args, ResourceLoader resources, SettingsManager settings)
    {
        Console.Error.WriteLine("Error: interactive TUI is not implemented in this slice");
        return 1;
    }
}
