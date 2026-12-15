using PiSharp.Core.Paths;

namespace PiSharp.Core.Session;

public sealed class SessionCwdIssue
{
    public string? SessionFile { get; init; }
    public required string SessionCwd { get; init; }
    public required string FallbackCwd { get; init; }
}

public sealed class MissingSessionCwdError : Exception
{
    public SessionCwdIssue Issue { get; }
    public string ErrorName => "MissingSessionCwdError";

    public MissingSessionCwdError(SessionCwdIssue issue) : base(SessionCwd.FormatMissingSessionCwdError(issue))
    {
        Issue = issue;
    }
}

public sealed record SessionCwdOption(string Label, string? Value);

public static class SessionCwd
{
    public static SessionCwdIssue? GetMissingSessionCwdIssue(SessionManager sessionManager, string fallbackCwd)
    {
        var sessionFile = sessionManager.SessionFile;
        if (sessionFile is null) return null;
        var sessionCwd = sessionManager.Cwd;
        if (string.IsNullOrEmpty(sessionCwd)) return null;
        if (Directory.Exists(sessionCwd) || File.Exists(sessionCwd)) return null;
        return new SessionCwdIssue
        {
            SessionFile = sessionFile,
            SessionCwd = sessionCwd,
            FallbackCwd = fallbackCwd,
        };
    }

    public static string FormatMissingSessionCwdError(SessionCwdIssue issue)
    {
        var sessionFile = issue.SessionFile is not null ? $"\nSession file: {issue.SessionFile}" : "";
        return $"Stored session working directory does not exist: {issue.SessionCwd}{sessionFile}\nCurrent working directory: {issue.FallbackCwd}";
    }

    public static string FormatMissingSessionCwdPrompt(SessionCwdIssue issue) =>
        $"Session cwd does not exist: {issue.SessionCwd}";

    public static List<SessionCwdOption> GetMissingSessionCwdOptions(SessionCwdIssue issue) =>
    [
        new SessionCwdOption($"Continue in {issue.FallbackCwd} (asks again next time)", "continue"),
        new SessionCwdOption($"Fork into {issue.FallbackCwd} (new session ID, original kept)", "fork"),
        new SessionCwdOption("Cancel", null),
    ];

    public static void AssertSessionCwdExists(SessionManager sessionManager, string fallbackCwd)
    {
        var issue = GetMissingSessionCwdIssue(sessionManager, fallbackCwd);
        if (issue is not null) throw new MissingSessionCwdError(issue);
    }
}
