using System.Reflection;
using PiSharp.Core;
using Xunit;

namespace PiSharp.Architecture.Tests;

public sealed class ArchitectureTests
{
    private static readonly Assembly Core = typeof(VersionInfo).Assembly;

    [Fact]
    public void CoreDoesNotReferenceCliTuiOrHostProjects()
    {
        var refs = Core.GetReferencedAssemblies().Select(a => a.Name).Where(n => n is not null).ToList();
        Assert.DoesNotContain(refs, n => n!.StartsWith("PiSharp.Cli", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, n => n!.StartsWith("PiSharp.Tui", StringComparison.Ordinal));
        Assert.DoesNotContain(refs, n => n!.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
    }

    [Fact]
    public void CoreOnlyReferencesAllowedAssemblies()
    {
        var allowedPrefixes = new[]
        {
            "System", "netstandard", "mscorlib", "Microsoft.Agents.AI", "Microsoft.Extensions.AI",
            "Microsoft.Extensions.Logging", "Microsoft.Extensions.Abstractions", "Microsoft.Extensions.DependencyInjection",
        };
        foreach (var name in Core.GetReferencedAssemblies().Select(a => a.Name ?? ""))
        {
            if (name.StartsWith("PiSharp.Core", StringComparison.Ordinal)) continue;
            Assert.True(allowedPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)), $"unexpected core reference: {name}");
        }
    }

    [Fact]
    public void CoreSourceDoesNotReadReferenceCheckout()
    {
        var root = FindRepoRoot();
        var coreDir = Path.Combine(root, "src", "PiSharp.Core");
        foreach (var file in Directory.EnumerateFiles(coreDir, "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("reference/pi", text);
            Assert.DoesNotContain(".oracle", text);
        }
    }

    [Fact]
    public void CliDependsOnCoreAndCoreDoesNotDependOnCli()
    {
        var root = FindRepoRoot();
        var coreProj = File.ReadAllText(Path.Combine(root, "src", "PiSharp.Core", "PiSharp.Core.csproj"));
        Assert.DoesNotContain("PiSharp.Cli", coreProj);
        var cliProj = File.ReadAllText(Path.Combine(root, "src", "PiSharp.Cli", "PiSharp.Cli.csproj"));
        Assert.Contains("PiSharp.Core", cliProj);
    }

    [Fact]
    public void MafAdapterIsPresentAndUsesAIAgent()
    {
        var piAgent = Core.GetType("PiSharp.Core.Maf.PiAgent");
        Assert.NotNull(piAgent);
        Assert.True(typeof(Microsoft.Agents.AI.AIAgent).IsAssignableFrom(piAgent));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PiSharp.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
