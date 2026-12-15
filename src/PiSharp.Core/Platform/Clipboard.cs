using System.Diagnostics;
using System.Text;

namespace PiSharp.Core.Platform;

public interface INativeClipboard
{
    Task<string?> GetTextAsync();
    Task SetTextAsync(string text);
}

public static class Clipboard
{
    private const int MaxOsc52EncodedLength = 100_000;

    private static string? Env(IReadOnlyDictionary<string, string?>? env, string key)
    {
        if (env is not null) return env.TryGetValue(key, out var v) ? v : null;
        return Environment.GetEnvironmentVariable(key);
    }

    public static async Task<byte[]?> RunClipboardCommandAsync(
        string command, IReadOnlyList<string> args, string? input = null, int timeoutMs = 5000, int maxBufferBytes = 50 * 1024 * 1024)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command,
                RedirectStandardInput = true,
                RedirectStandardOutput = input is null,
                RedirectStandardError = false,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = OperatingSystem.IsWindows() ? Path.GetPathRoot(Environment.SystemDirectory) ?? "/" : "/",
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return null;
            var outputTask = input is null ? ReadAllWithLimitAsync(proc.StandardOutput.BaseStream, maxBufferBytes, timeoutMs, proc) : null;
            if (input is not null)
            {
                try
                {
                    var bytes = Encoding.UTF8.GetBytes(input);
                    await proc.StandardInput.BaseStream.WriteAsync(bytes);
                    await proc.StandardInput.BaseStream.FlushAsync();
                    proc.StandardInput.Close();
                }
                catch { }
            }
            else
            {
                try { proc.StandardInput.Close(); } catch { }
            }
            var finished = proc.WaitForExit(timeoutMs);
            if (!finished)
            {
                try { proc.Kill(true); } catch { }
                return null;
            }
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0) return null;
            if (outputTask is null)
            {
                try { proc.StandardOutput.Close(); } catch { }
                return [];
            }
            return await outputTask;
        }
        catch { return null; }
    }

    private static async Task<byte[]?> ReadAllWithLimitAsync(Stream stream, int maxBytes, int timeoutMs, Process proc)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            while (true)
            {
                var n = await stream.ReadAsync(buffer, cts.Token);
                if (n == 0) break;
                if (ms.Length + n > maxBytes)
                {
                    try { proc.Kill(true); } catch { }
                    return null;
                }
                ms.Write(buffer, 0, n);
            }
            return ms.ToArray();
        }
        catch
        {
            try { proc.Kill(true); } catch { }
            return null;
        }
    }

    private static bool IsRemoteSession(IReadOnlyDictionary<string, string?>? env) =>
        !string.IsNullOrEmpty(Env(env, "SSH_CONNECTION")) || !string.IsNullOrEmpty(Env(env, "SSH_CLIENT")) ||
        !string.IsNullOrEmpty(Env(env, "MOSH_CONNECTION")) || Env(env, "PI_CLIPBOARD_OSC52") == "1";

    private static bool EmitOsc52(string text, Action<string>? writeStdout)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        if (encoded.Length > MaxOsc52EncodedLength) return false;
        if (writeStdout is not null) writeStdout($"\x1b]52;c;{encoded}\x07");
        else Console.Out.Write($"\x1b]52;c;{encoded}\x07");
        return true;
    }

    private static async Task<bool> CopyViaWindowsClipboardAsync(
        string text, Func<string, IReadOnlyList<string>, string?, int, int, Task<byte[]?>> run)
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"pi-wsl-clip-{Guid.NewGuid()}.txt");
        try
        {
            await File.WriteAllTextAsync(tmpFile, text, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows()) { try { File.SetUnixFileMode(tmpFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { } }
            var wslPathBytes = await run("wslpath", ["-w", tmpFile], null, 1000, 50 * 1024 * 1024);
            var winPath = wslPathBytes is null ? "" : Encoding.UTF8.GetString(wslPathBytes).Trim();
            if (string.IsNullOrEmpty(winPath)) return false;
            var escaped = winPath.Replace("'", "''");
            var script = $"Set-Clipboard -Value ([System.IO.File]::ReadAllText('{escaped}', [System.Text.Encoding]::UTF8))";
            var result = await run("powershell.exe", ["-NoProfile", "-Command", script], null, 5000, 50 * 1024 * 1024);
            return result is not null;
        }
        catch { return false; }
        finally
        {
            try { File.Delete(tmpFile); } catch { }
        }
    }

    public static async Task<string?> ReadClipboardTextAsync(
        string? platform = null,
        IReadOnlyDictionary<string, string?>? env = null,
        INativeClipboard? nativeClipboard = null,
        Func<string, IReadOnlyList<string>, string?, int, int, Task<byte[]?>>? runCommand = null)
    {
        var p = platform ?? PlatformPaths.HostPlatform;
        runCommand ??= (cmd, args, input, timeout, maxBytes) => RunClipboardCommandAsync(cmd, args, input, timeout, maxBytes);
        var commands = new List<(string Command, string[] Args)>();
        if (!string.IsNullOrEmpty(Env(env, "TERMUX_VERSION"))) commands.Add(("termux-clipboard-get", []));
        if (p == "linux")
        {
            if (!string.IsNullOrEmpty(Env(env, "WAYLAND_DISPLAY"))) commands.Add(("wl-paste", ["--no-newline", "--type", "text"]));
            if (!string.IsNullOrEmpty(Env(env, "DISPLAY")))
            {
                commands.Add(("xclip", ["-selection", "clipboard", "-out"]));
                commands.Add(("xsel", ["--clipboard", "--output"]));
            }
        }
        foreach (var (command, args) in commands)
        {
            var bytes = await runCommand(command, args, null, 5000, 50 * 1024 * 1024);
            if (bytes is not null)
            {
                var text = Encoding.UTF8.GetString(bytes);
                return text.Length > 0 ? text : null;
            }
        }
        try
        {
            var native = nativeClipboard?.GetTextAsync();
            if (native is null) return null;
            var value = await native;
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch { return null; }
    }

    public static async Task CopyToClipboardAsync(
        string text,
        string? platform = null,
        IReadOnlyDictionary<string, string?>? env = null,
        INativeClipboard? nativeClipboard = null,
        Action<string>? writeStdout = null,
        Func<string, IReadOnlyList<string>, string?, int, int, Task<byte[]?>>? runCommand = null)
    {
        var p = platform ?? PlatformPaths.HostPlatform;
        runCommand ??= (cmd, args, input, timeout, maxBytes) => RunClipboardCommandAsync(cmd, args, input, timeout, maxBytes);
        var copied = false;
        if (p != "linux")
        {
            try
            {
                if (nativeClipboard is not null)
                {
                    await nativeClipboard.SetTextAsync(text);
                    copied = true;
                }
            }
            catch { }
        }
        if (!copied)
        {
            var commands = new List<(string Command, string[] Args)>();
            if (p == "darwin") commands.Add(("pbcopy", []));
            else if (p == "win32") commands.Add(("clip", []));
            else
            {
                if (!string.IsNullOrEmpty(Env(env, "TERMUX_VERSION"))) commands.Add(("termux-clipboard-set", []));
                if (!string.IsNullOrEmpty(Env(env, "WAYLAND_DISPLAY"))) commands.Add(("wl-copy", ["-t", "text/plain"]));
                if (!string.IsNullOrEmpty(Env(env, "DISPLAY")))
                {
                    commands.Add(("xclip", ["-selection", "clipboard"]));
                    commands.Add(("xsel", ["--clipboard", "--input"]));
                }
            }
            foreach (var (command, args) in commands)
            {
                if (await runCommand(command, args, text, 5000, 50 * 1024 * 1024) is not null)
                {
                    copied = true;
                    break;
                }
            }
        }
        var osc52Emitted = false;
        if (!copied && PlatformWsl.IsWSL(p, env))
        {
            if (!string.IsNullOrEmpty(Env(env, "WT_SESSION"))) osc52Emitted = EmitOsc52(text, writeStdout);
            copied = osc52Emitted || await CopyViaWindowsClipboardAsync(text, runCommand);
        }
        var headless = p == "linux" && string.IsNullOrEmpty(Env(env, "DISPLAY")) &&
            string.IsNullOrEmpty(Env(env, "WAYLAND_DISPLAY")) && string.IsNullOrEmpty(Env(env, "TERMUX_VERSION"));
        var oversized = false;
        if (!osc52Emitted && (IsRemoteSession(env) || (!copied && headless)))
        {
            if (EmitOsc52(text, writeStdout)) copied = true;
            else oversized = true;
        }
        if (copied) return;
        if (oversized) throw new InvalidOperationException("Clipboard unavailable: text exceeds the OSC 52 size limit");
        if (!string.IsNullOrEmpty(Env(env, "TERMUX_VERSION")))
            throw new InvalidOperationException("Clipboard unavailable: install the Termux:API app and `termux-api` package");
        if (p == "linux")
        {
            if (!string.IsNullOrEmpty(Env(env, "WAYLAND_DISPLAY")))
                throw new InvalidOperationException("Clipboard unavailable: install `wl-clipboard` (`wl-copy`) or check Wayland access");
            if (!string.IsNullOrEmpty(Env(env, "DISPLAY")))
                throw new InvalidOperationException("Clipboard unavailable: install `xclip` or `xsel`, or check X11 access");
        }
        throw new InvalidOperationException("Clipboard unavailable");
    }
}
