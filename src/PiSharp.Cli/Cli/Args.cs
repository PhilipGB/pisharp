using System.Globalization;

namespace PiSharp.Cli.Cli;

public sealed class ParsedArgs
{
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? ApiKey { get; set; }
    public string? SystemPrompt { get; set; }
    public List<string>? AppendSystemPrompt { get; set; }
    public string? Thinking { get; set; }
    public bool Continue { get; set; }
    public bool Resume { get; set; }
    public bool Help { get; set; }
    public bool Version { get; set; }
    public string? Mode { get; set; }
    public string? Name { get; set; }
    public bool NoSession { get; set; }
    public string? Session { get; set; }
    public string? SessionId { get; set; }
    public string? Fork { get; set; }
    public string? SessionDir { get; set; }
    public List<string>? Models { get; set; }
    public List<string>? Tools { get; set; }
    public List<string>? ExcludeTools { get; set; }
    public bool NoTools { get; set; }
    public bool NoBuiltinTools { get; set; }
    public List<string>? Extensions { get; set; }
    public bool NoExtensions { get; set; }
    public bool NoMcp { get; set; }
    public bool Print { get; set; }
    public string? Export { get; set; }
    public bool NoSkills { get; set; }
    public List<string>? Skills { get; set; }
    public List<string>? PromptTemplates { get; set; }
    public bool NoPromptTemplates { get; set; }
    public List<string>? Themes { get; set; }
    public string? UseTheme { get; set; }
    public bool NoThemes { get; set; }
    public bool NoContextFiles { get; set; }
    public object? ListModels { get; set; }
    public bool Offline { get; set; }
    public string? TuiMode { get; set; }
    public bool Verbose { get; set; }
    public bool? ProjectTrustOverride { get; set; }
    public List<string> Messages { get; } = new();
    public List<string> FileArgs { get; } = new();
    public Dictionary<string, object> UnknownFlags { get; } = new();
    public List<string> ResumeFlags { get; } = new();
    public List<(string Type, string Message)> Diagnostics { get; } = new();
}

public static class ArgsParser
{
    public static readonly string[] ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];

    public static bool IsValidThinkingLevel(string value) => ThinkingLevels.Contains(value);

    private static string? NormalizeSessionName(string? value)
    {
        var name = value?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }

    private static readonly HashSet<string> ResumeFlags = new()
    {
        "--tools", "-t", "--exclude-tools", "-xt", "--no-tools", "-nt", "--no-builtin-tools", "-nbt",
        "--extension", "-e", "--no-extensions", "-ne", "--no-mcp", "--skill", "--no-skills", "-ns",
        "--prompt-template", "--no-prompt-templates", "-np", "--theme", "--no-themes", "--no-context-files",
        "-nc", "--system-prompt", "--append-system-prompt", "--approve", "-a", "--no-approve", "-na", "--models",
    };

    private static bool TryTakeValue(string[] args, ref int i, out string value)
    {
        if (i + 1 < args.Length)
        {
            value = args[++i];
            return true;
        }
        value = "";
        return false;
    }

    public static ParsedArgs Parse(string[] args)
    {
        var result = new ParsedArgs();
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            var flagStart = i;
            if (arg == "--")
            {
                foreach (var positional in args.Skip(i + 1))
                {
                    if (positional.StartsWith('@')) result.FileArgs.Add(positional[1..]);
                    else result.Messages.Add(positional);
                }
                break;
            }
            else if (arg is "--help" or "-h") result.Help = true;
            else if (arg is "--version" or "-v") result.Version = true;
            else if (arg == "--mode")
            {
                var mode = i + 1 < args.Length ? args[i + 1] : null;
                if (mode is null || mode.StartsWith('-'))
                {
                    result.Diagnostics.Add(("error", "--mode requires text, json, or rpc"));
                    continue;
                }
                i++;
                if (mode is not ("text" or "json" or "rpc"))
                {
                    result.Diagnostics.Add(("error", $"Invalid mode \"{mode}\". Valid values: text, json, rpc"));
                    continue;
                }
                result.Mode = mode;
            }
            else if (arg is "--continue" or "-c") result.Continue = true;
            else if (arg is "--resume" or "-r") result.Resume = true;
            else if (arg == "--provider" && i + 1 < args.Length) result.Provider = args[++i];
            else if (arg == "--model" && i + 1 < args.Length) result.Model = args[++i];
            else if (arg == "--api-key" && i + 1 < args.Length) result.ApiKey = args[++i];
            else if (arg == "--system-prompt" && i + 1 < args.Length) result.SystemPrompt = args[++i];
            else if (arg == "--append-system-prompt" && i + 1 < args.Length)
            {
                result.AppendSystemPrompt ??= new();
                result.AppendSystemPrompt.Add(args[++i]);
            }
            else if (arg is "--name" or "-n")
            {
                if (i + 1 < args.Length) result.Name = args[++i];
                else result.Diagnostics.Add(("error", "--name requires a value"));
            }
            else if (arg == "--no-session") result.NoSession = true;
            else if (arg == "--session" && i + 1 < args.Length) result.Session = args[++i];
            else if (arg == "--session-id" && i + 1 < args.Length) result.SessionId = args[++i];
            else if (arg == "--fork" && i + 1 < args.Length) result.Fork = args[++i];
            else if (arg == "--session-dir" && i + 1 < args.Length) result.SessionDir = args[++i];
            else if (arg == "--models" && i + 1 < args.Length)
                result.Models = args[++i].Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            else if (arg is "--no-tools" or "-nt") result.NoTools = true;
            else if (arg is "--no-builtin-tools" or "-nbt") result.NoBuiltinTools = true;
            else if ((arg is "--tools" or "-t") && i + 1 < args.Length)
            {
                var tools = args[++i].Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
                var error = GetToolListError(tools);
                if (error is not null) result.Diagnostics.Add(("error", $"{arg}: {error}"));
                else result.Tools = tools;
            }
            else if ((arg is "--exclude-tools" or "-xt") && i + 1 < args.Length)
                result.ExcludeTools = args[++i].Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            else if (arg == "--thinking" && i + 1 < args.Length)
            {
                var level = args[++i];
                if (IsValidThinkingLevel(level)) result.Thinking = level;
                else result.Diagnostics.Add(("warning", $"Invalid thinking level \"{level}\". Valid values: {string.Join(", ", ThinkingLevels)}"));
            }
            else if (arg is "--print" or "-p")
            {
                result.Print = true;
                var next = i + 1 < args.Length ? args[i + 1] : null;
                if (next is not null && !next.StartsWith('@') && (!next.StartsWith('-') || next.StartsWith("---")))
                {
                    result.Messages.Add(next);
                    i++;
                }
            }
            else if (arg == "--export" && i + 1 < args.Length) result.Export = args[++i];
            else if ((arg is "--extension" or "-e") && i + 1 < args.Length)
            {
                result.Extensions ??= new();
                result.Extensions.Add(args[++i]);
            }
            else if (arg is "--no-extensions" or "-ne") result.NoExtensions = true;
            else if (arg == "--no-mcp") result.NoMcp = true;
            else if (arg == "--skill" && i + 1 < args.Length)
            {
                result.Skills ??= new();
                result.Skills.Add(args[++i]);
            }
            else if (arg == "--prompt-template" && i + 1 < args.Length)
            {
                result.PromptTemplates ??= new();
                result.PromptTemplates.Add(args[++i]);
            }
            else if (arg == "--theme" && i + 1 < args.Length)
            {
                result.Themes ??= new();
                result.Themes.Add(args[++i]);
            }
            else if (arg == "--use-theme")
            {
                var themeName = i + 1 < args.Length ? args[i + 1] : null;
                if (themeName is null || themeName.StartsWith('-')) result.Diagnostics.Add(("error", "--use-theme requires a theme name"));
                else { result.UseTheme = themeName; i++; }
            }
            else if (arg is "--no-skills" or "-ns") result.NoSkills = true;
            else if (arg is "--no-prompt-templates" or "-np") result.NoPromptTemplates = true;
            else if (arg == "--no-themes") result.NoThemes = true;
            else if (arg is "--no-context-files" or "-nc") result.NoContextFiles = true;
            else if (arg == "--list-models")
            {
                var next = i + 1 < args.Length ? args[i + 1] : null;
                if (next is not null && !next.StartsWith('-') && !next.StartsWith('@'))
                {
                    result.ListModels = args[++i];
                }
                else result.ListModels = true;
            }
            else if (arg == "--tui-mode")
            {
                var mode = i + 1 < args.Length ? args[i + 1] : null;
                if (mode is "regular" or "fullscreen") { result.TuiMode = mode; i++; }
                else if (mode is null || mode.StartsWith('-')) result.Diagnostics.Add(("error", "--tui-mode requires regular or fullscreen"));
                else { i++; result.Diagnostics.Add(("error", $"Invalid TUI mode \"{mode}\". Valid values: regular, fullscreen")); }
            }
            else if (arg == "--verbose") result.Verbose = true;
            else if (arg is "--approve" or "-a") result.ProjectTrustOverride = true;
            else if (arg is "--no-approve" or "-na") result.ProjectTrustOverride = false;
            else if (arg == "--offline") result.Offline = true;
            else if (arg.StartsWith('@')) result.FileArgs.Add(arg[1..]);
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = arg.IndexOf('=');
                if (eq != -1) result.UnknownFlags[arg[2..eq]] = arg[(eq + 1)..];
                else
                {
                    var flagName = arg[2..];
                    var next = i + 1 < args.Length ? args[i + 1] : null;
                    if (next is not null && !next.StartsWith('-') && !next.StartsWith('@'))
                    {
                        result.UnknownFlags[flagName] = next;
                        i++;
                    }
                    else result.UnknownFlags[flagName] = true;
                }
            }
            else if (arg.StartsWith('-') && !arg.StartsWith("--", StringComparison.Ordinal))
                result.Diagnostics.Add(("error", $"Unknown option: {arg}"));
            else if (!arg.StartsWith('-')) result.Messages.Add(arg);
            if (ResumeFlags.Contains(arg))
                for (var k = flagStart; k <= i; k++) result.ResumeFlags.Add(args[k]);
        }
        return result;
    }

    public static string? GetToolListError(IReadOnlyList<string> entries)
    {
        static bool IsModifier(string e) => e.StartsWith('+') || e.StartsWith('-');
        var modifiers = entries.Where(IsModifier).ToList();
        if (modifiers.Count == 0) return null;
        if (modifiers.Count < entries.Count) return "tool names cannot be mixed with +name or -name entries";
        var pattern = modifiers.FirstOrDefault(e => e.Contains('*'));
        if (pattern is not null) return $"+name and -name entries take exact tool names, not patterns: {pattern}";
        return null;
    }

    public static (string[] Args, string? AgentDir, string? Error) ApplyAgentDirArg(string[] args)
    {
        var rest = new List<string>();
        string? agentDir = null;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                rest.AddRange(args.Skip(i));
                break;
            }
            if (arg != "--agent-dir")
            {
                rest.Add(arg);
                continue;
            }
            agentDir = i + 1 < args.Length ? args[++i] : null;
            if (string.IsNullOrEmpty(agentDir)) return ([], null, "--agent-dir requires a directory");
        }
        return (rest.ToArray(), agentDir, null);
    }

    public static string HelpText(string[]? extensionFlags = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("pi - AI coding assistant with read, bash, edit, write tools");
        sb.AppendLine();
        sb.AppendLine("Usage:");
        sb.AppendLine("  pi [options] [--] [@files...] [messages...]");
        sb.AppendLine();
        sb.AppendLine("Commands:");
        sb.AppendLine("  pi install <source> [-l]     Install extension source and add to settings");
        sb.AppendLine("  pi remove <source> [-l]      Remove extension source from settings");
        sb.AppendLine("  pi uninstall <source> [-l]   Alias for remove");
        sb.AppendLine("  pi update [source|self|pi]   Update pi, extensions, or model catalogs");
        sb.AppendLine("  pi list                      List installed extensions from settings");
        sb.AppendLine("  pi config [-l]               Open TUI to enable/disable package resources (Tab switches scope)");
        sb.AppendLine("  pi auth <command>            Log in or out, print credentials, or check provider readiness");
        sb.AppendLine("  pi mcp <command>             Manage MCP servers");
        sb.AppendLine("  pi <command> --help          Show help for install/remove/uninstall/update/list/config/auth/mcp");
        sb.AppendLine();
        sb.AppendLine("Options:");
        var options = new (string, string)[]
        {
            ("--provider <name>", "Provider to search for --model (requires --model)"),
            ("--model <pattern>", "Model pattern or ID (supports \"provider/id\" and optional \":<thinking>\")"),
            ("--api-key <key>", "API key (defaults to env vars)"),
            ("--system-prompt <text>", "System prompt (default: coding assistant prompt)"),
            ("--append-system-prompt <text>", "Append text or file contents to the system prompt (can be used multiple times)"),
            ("--mode <mode>", "Output mode: text (default), json, or rpc"),
            ("--print, -p", "Non-interactive mode: process prompt and exit"),
            ("--continue, -c", "Continue the most recent session for the current directory"),
            ("--resume, -r", "Pick a session to resume"),
            ("--session <path|id>", "Open a session by file path or full/partial ID"),
            ("--session-id <id>", "Use the current directory's existing session with the ID, creating it otherwise"),
            ("--fork <path|id>", "Fork a session by file path or full/partial ID into the current directory"),
            ("--session-dir <dir>", "Directory for session storage and lookup (overrides PI_CODING_AGENT_SESSION_DIR and the sessionDir setting)"),
            ("--agent-dir <dir>", "Config directory for settings, auth, and resources (overrides PI_CODING_AGENT_DIR)"),
            ("--no-session", "Don't save session (ephemeral)"),
            ("--name, -n <name>", "Set session display name"),
            ("--models <patterns>", "Comma-separated model patterns for Ctrl+P cycling\n                                 Supports globs (anthropic/*, *sonnet*) and fuzzy matching"),
            ("--no-tools, -nt", "Disable all tools by default (built-in and extension)"),
            ("--no-builtin-tools, -nbt", "Disable built-in tools by default but keep extension/custom tools enabled"),
            ("--tools, -t <tools>", "Comma-separated allowlist of tool names or patterns (*) to enable\n                                 Keeps MCP tools unless an entry starts with mcp__\n                                 Only +name/-name entries add to or remove from the defaults"),
            ("--exclude-tools, -xt <tools>", "Comma-separated denylist of tool names or patterns (*) to disable\n                                 Applies to all tools, MCP tools included"),
            ("--thinking <level>", "Set thinking level: off, minimal, low, medium, high, xhigh, max"),
            ("--extension, -e <path>", "Load an extension file or builtin:<name> (can be used multiple times)"),
            ("--no-extensions, -ne", "Disable extension discovery and built-in extensions (explicit -e paths still work)"),
            ("--no-mcp", "Disable built-in MCP support: no servers connect and no MCP tools"),
            ("--skill <path>", "Load a skill file or directory (can be used multiple times)"),
            ("--no-skills, -ns", "Disable skills discovery and loading"),
            ("--prompt-template <path>", "Load a prompt template file or directory (can be used multiple times)"),
            ("--no-prompt-templates, -np", "Disable prompt template discovery and loading"),
            ("--theme <path>", "Load a theme file or directory (can be used multiple times)"),
            ("--use-theme <name[/name]>", "Set the initial interactive theme for this run"),
            ("--no-themes", "Disable theme discovery and loading"),
            ("--no-context-files, -nc", "Disable AGENTS.md and CLAUDE.md discovery and loading"),
            ("--export <file> [output]", "Export session file to HTML and exit"),
            ("--list-models [search]", "List available models (with optional fuzzy search)"),
            ("--verbose", "Force verbose startup (overrides quietStartup setting)"),
            ("--tui-mode <mode>", "TUI mode: fullscreen (default) or regular"),
            ("--approve, -a", "Trust project-local files for this run"),
            ("--no-approve, -na", "Ignore project-local files for this run"),
            ("--offline", "Disable startup network operations (same as PI_OFFLINE=1)"),
            ("--", "End option parsing; treat remaining arguments as messages/files"),
            ("--help, -h", "Show this help"),
            ("--version, -v", "Show version number"),
        };
        foreach (var (flag, desc) in options)
        {
            sb.Append("  ");
            sb.Append(flag.PadRight(31));
            sb.AppendLine(desc);
        }
        sb.AppendLine();
        sb.AppendLine("Extensions can register additional flags (e.g., --plan from plan-mode extension).");
        if (extensionFlags is { Length: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("Extension CLI Flags:");
            foreach (var flag in extensionFlags) sb.AppendLine("  " + flag);
        }
        sb.AppendLine();
        sb.AppendLine("Examples:");
        sb.AppendLine("  # Print a provider API key for an external client");
        sb.AppendLine("  pi auth print-api-key --provider openai");
        sb.AppendLine();
        sb.AppendLine("  # Print an OAuth bearer token for an external client (refreshes if expired)");
        sb.AppendLine("  pi auth print-bearer-token --provider openai-codex");
        sb.AppendLine();
        sb.AppendLine("  # Interactive mode");
        sb.AppendLine("  pi");
        sb.AppendLine();
        sb.AppendLine("  # Interactive mode with initial prompt");
        sb.AppendLine("  pi \"List all .ts files in src/\"");
        sb.AppendLine();
        sb.AppendLine("  # Include files in initial message");
        sb.AppendLine("  pi @prompt.md @image.png \"What color is the sky?\"");
        sb.AppendLine();
        sb.AppendLine("  # Non-interactive mode (process and exit)");
        sb.AppendLine("  pi -p \"List all .ts files in src/\"");
        sb.AppendLine();
        sb.AppendLine("  # Prompt beginning with a dash");
        sb.AppendLine("  pi -p -- \"- Summarize these points\"");
        sb.AppendLine();
        sb.AppendLine("  # Multiple messages (interactive)");
        sb.AppendLine("  pi \"Read package.json\" \"What dependencies do we have?\"");
        sb.AppendLine();
        sb.AppendLine("  # Continue previous session");
        sb.AppendLine("  pi --continue \"What did we discuss?\"");
        sb.AppendLine();
        sb.AppendLine("  # Start a named session");
        sb.AppendLine("  pi --name \"Refactor auth module\"");
        sb.AppendLine();
        sb.AppendLine("  # Use different model");
        sb.AppendLine("  pi --provider openai --model gpt-4o-mini \"Help me refactor this code\"");
        sb.AppendLine();
        sb.AppendLine("  # Use model with provider prefix (no --provider needed)");
        sb.AppendLine("  pi --model openai/gpt-4o \"Help me refactor this code\"");
        sb.AppendLine();
        sb.AppendLine("  # Use model with thinking level shorthand");
        sb.AppendLine("  pi --model sonnet:high \"Solve this complex problem\"");
        sb.AppendLine();
        sb.AppendLine("  # Limit model cycling to specific models");
        sb.AppendLine("  pi --models claude-sonnet,claude-haiku,gpt-4o");
        sb.AppendLine();
        sb.AppendLine("  # Limit to a specific provider with glob pattern");
        sb.AppendLine("  pi --models \"github-copilot/*\"");
        sb.AppendLine();
        sb.AppendLine("  # Cycle models with fixed thinking levels");
        sb.AppendLine("  pi --models sonnet:high,haiku:low");
        sb.AppendLine();
        sb.AppendLine("  # Start with a specific thinking level");
        sb.AppendLine("  pi --thinking high \"Solve this complex problem\"");
        sb.AppendLine();
        sb.AppendLine("  # Read-only mode (no file modifications possible)");
        sb.AppendLine("  pi --tools read,grep,find,ls -p \"Review the code in src/\"");
        sb.AppendLine();
        sb.AppendLine("  # Add codemode to the default tools");
        sb.AppendLine("  pi --tools +codemode");
        sb.AppendLine();
        sb.AppendLine("  # Codemode with only the tools of one MCP server");
        sb.AppendLine("  pi --tools read,bash,codemode,'mcp__radius__*'");
        sb.AppendLine();
        sb.AppendLine("  # Disable one tool while keeping the rest available");
        sb.AppendLine("  pi --exclude-tools ask_question");
        sb.AppendLine();
        sb.AppendLine("  # Export a session file to HTML");
        sb.AppendLine("  pi --export ~/.pi/agent/sessions/--path--/session.jsonl");
        sb.AppendLine("  pi --export session.jsonl output.html");
        sb.AppendLine();
        sb.AppendLine("Environment Variables:");
        var envs = new (string, string)[]
        {
            ("ANTHROPIC_AUTH_TOKEN", "Anthropic bearer auth token"),
            ("ANTHROPIC_API_KEY", "Anthropic Claude API key"),
            ("ANTHROPIC_OAUTH_TOKEN", "Anthropic OAuth token (alternative to API key)"),
            ("ANT_LING_API_KEY", "Ant Ling API key"),
            ("OPENAI_API_KEY", "OpenAI GPT API key"),
            ("AZURE_OPENAI_API_KEY", "Azure OpenAI API key"),
            ("AZURE_OPENAI_BASE_URL", "Azure OpenAI/Cognitive Services base URL (e.g. https://{resource}.openai.azure.com)"),
            ("AZURE_OPENAI_RESOURCE_NAME", "Azure OpenAI resource name (alternative to base URL)"),
            ("AZURE_OPENAI_API_VERSION", "Azure OpenAI API version (default: v1)"),
            ("AZURE_OPENAI_DEPLOYMENT_NAME_MAP", "Azure OpenAI model=deployment map (comma-separated)"),
            ("DEEPSEEK_API_KEY", "DeepSeek API key"),
            ("NVIDIA_API_KEY", "NVIDIA NIM API key"),
            ("GEMINI_API_KEY", "Google Gemini API key"),
            ("GROQ_API_KEY", "Groq API key"),
            ("CEREBRAS_API_KEY", "Cerebras API key"),
            ("XAI_API_KEY", "xAI Grok API key"),
            ("FIREWORKS_API_KEY", "Fireworks API key"),
            ("TOGETHER_API_KEY", "Together AI API key"),
            ("BASETEN_API_KEY", "Baseten API key"),
            ("OPENROUTER_API_KEY", "OpenRouter API key"),
            ("AI_GATEWAY_API_KEY", "Vercel AI Gateway API key"),
            ("ZAI_API_KEY", "ZAI Coding Plan API key (Global)"),
            ("ZAI_CODING_CN_API_KEY", "ZAI Coding Plan API key (China)"),
            ("MISTRAL_API_KEY", "Mistral API key"),
            ("MINIMAX_API_KEY", "MiniMax API key"),
            ("MOONSHOT_API_KEY", "Moonshot AI API key"),
            ("OPENCODE_API_KEY", "OpenCode Zen/OpenCode Go API key"),
            ("KIMI_API_KEY", "Kimi For Coding API key"),
            ("META_API_KEY", "Meta Model API key"),
            ("CLOUDFLARE_API_KEY", "Cloudflare API token (Workers AI and AI Gateway)"),
            ("CLOUDFLARE_ACCOUNT_ID", "Cloudflare account id (required for both)"),
            ("CLOUDFLARE_GATEWAY_ID", "Cloudflare AI Gateway slug (required for AI Gateway)"),
            ("QWEN_TOKEN_PLAN_TEAM_API_KEY", "Qwen Token Plan Team API key (international region)"),
            ("QWEN_TOKEN_PLAN_TEAM_CN_API_KEY", "Qwen Token Plan Team API key (China region)"),
            ("QWEN_TOKEN_PLAN_INDIVIDUAL_API_KEY", "Qwen Token Plan Individual API key (international region)"),
            ("QWEN_TOKEN_PLAN_INDIVIDUAL_CN_API_KEY", "Qwen Token Plan Individual API key (China region)"),
            ("XIAOMI_API_KEY", "Xiaomi MiMo API key (api.xiaomimimo.com billing)"),
            ("XIAOMI_TOKEN_PLAN_CN_API_KEY", "Xiaomi MiMo Token Plan API key (China region)"),
            ("XIAOMI_TOKEN_PLAN_AMS_API_KEY", "Xiaomi MiMo Token Plan API key (Amsterdam region)"),
            ("XIAOMI_TOKEN_PLAN_SGP_API_KEY", "Xiaomi MiMo Token Plan API key (Singapore region)"),
            ("AWS_PROFILE", "AWS profile for Amazon Bedrock"),
            ("AWS_ACCESS_KEY_ID", "AWS access key for Amazon Bedrock"),
            ("AWS_SECRET_ACCESS_KEY", "AWS secret key for Amazon Bedrock"),
            ("AWS_BEARER_TOKEN_BEDROCK", "Bedrock API key (bearer token)"),
            ("AWS_REGION", "AWS region for Amazon Bedrock (e.g., us-east-1)"),
            ("PI_CODING_AGENT_DIR", "Config directory (default: ~/.pi/agent, overridden by --agent-dir)"),
            ("PI_CODING_AGENT_SESSION_DIR", "Session storage directory (overridden by --session-dir)"),
            ("PI_PACKAGE_DIR", "Override package directory (for Nix/Guix store paths)"),
            ("PI_OFFLINE", "Disable startup network operations when set to 1/true/yes"),
            ("PI_SELF_UPDATE_COMMAND", "Command pi update runs to update pi itself ({packageName}, {version}, {installSpec})"),
            ("PI_SHARE_VIEWER_URL", "Base URL for /share command (default: https://pi.dev/session/)"),
        };
        foreach (var (name, desc) in envs)
            sb.AppendLine($"  {name.PadRight(32)} - {desc}");
        sb.AppendLine();
        sb.AppendLine("Built-in Tool Names:");
        sb.AppendLine("  read       - Read file contents");
        sb.AppendLine("  bash       - Execute bash commands");
        sb.AppendLine("  powershell - Execute PowerShell commands on Windows");
        sb.AppendLine("  edit       - Edit files with find/replace");
        sb.AppendLine("  write      - Write files (creates/overwrites)");
        sb.AppendLine("  grep       - Search file contents (read-only, off by default)");
        sb.AppendLine("  find       - Find files by glob pattern (read-only, off by default)");
        sb.AppendLine("  ls         - List directory contents (read-only, off by default)");
        return sb.ToString();
    }
}
