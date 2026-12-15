using PiSharp.Core.Paths;

namespace PiSharp.Core.Config;

public static class AuthGuidance
{
    private const string UnknownProvider = "unknown";

    public static string GetDocsPath() => PiPaths.ResolvePath(Path.Combine(PiPaths.GetPackageDir(), "docs"));

    public static string GetProviderLoginHelp()
    {
        var docs = GetDocsPath();
        return "Use /login to log into a provider via OAuth or API key. See:\n" +
            $"  {Path.Combine(docs, "providers.md")}\n" +
            $"  {Path.Combine(docs, "models.md")}";
    }

    public static string FormatNoModelsAvailableMessage() => $"No models available. {GetProviderLoginHelp()}";

    public static string FormatNoModelSelectedMessage() => $"No model selected.\n\n{GetProviderLoginHelp()}\n\nThen use /model to select a model.";

    public static string FormatNoApiKeyFoundMessage(string provider)
    {
        var display = provider == UnknownProvider ? "the selected model" : provider;
        return $"No API key found for {display}.\n\n{GetProviderLoginHelp()}";
    }
}
