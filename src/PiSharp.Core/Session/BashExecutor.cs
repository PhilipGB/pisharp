using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Core.Json;
using PiSharp.Core.Paths;
using PiSharp.Core.Tools;
using PiSharp.Core.Util;

namespace PiSharp.Core.Session;

public sealed class BashExecutionResult
{
    public required string Output { get; init; }
    public int? ExitCode { get; init; }
    public bool Cancelled { get; init; }
    public bool Truncated { get; init; }
    public string? FullOutputPath { get; init; }
    public string? FullOutputError { get; init; }

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["output"] = Output };
        if (ExitCode is not null) o["exitCode"] = ExitCode.Value;
        o["cancelled"] = Cancelled;
        o["truncated"] = Truncated;
        if (FullOutputPath is not null) o["fullOutputPath"] = FullOutputPath;
        if (FullOutputError is not null) o["fullOutputError"] = FullOutputError;
        return o;
    }
}

public static class BashExecutor
{
    public static async Task<BashExecutionResult> ExecuteAsync(string command, string cwd, Dictionary<string, string>? env = null, Action<string>? onChunk = null, CancellationToken ct = default, string? shellPath = null)
    {
        var output = new List<string>();
        long outputBytes = 0;
        var discarded = false;
        const int maxOutputBytes = Truncate.DefaultMaxBytes * 2;
        FileStream? tempFile = null;
        string? tempPath = null;
        string? tempError = null;
        long totalBytes = 0;
        var decoder = new UTF8Encoding(false).GetDecoder();
        var accepting = true;

        void EnsureTemp()
        {
            if (tempFile is not null || tempError is not null) return;
            try
            {
                tempPath = Path.Combine(Path.GetTempPath(), $"pi-bash-{PiJson.RandomHex(8)}.log");
                tempFile = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                foreach (var chunk in output) tempFile.Write(Encoding.UTF8.GetBytes(chunk));
                tempFile.Flush();
            }
            catch (Exception ex)
            {
                tempError = ex.Message;
                tempPath = null;
                try { tempFile?.Dispose(); } catch { }
                tempFile = null;
            }
        }

        void AppendText(string rawText)
        {
            var text = Ansi.SanitizeChunk(rawText);
            if (text.Length == 0) return;
            if (totalBytes > Truncate.DefaultMaxBytes) EnsureTemp();
            if (tempFile is not null)
            {
                try { tempFile.Write(Encoding.UTF8.GetBytes(text)); tempFile.Flush(); }
                catch (Exception ex) { tempError = ex.Message; tempPath = null; try { tempFile.Dispose(); } catch { } tempFile = null; }
            }
            output.Add(text);
            outputBytes += text.Length;
            while (outputBytes > maxOutputBytes && output.Count > 1)
            {
                var removed = output[0];
                output.RemoveAt(0);
                outputBytes -= removed.Length;
                discarded = true;
            }
            onChunk?.Invoke(text);
        }

        using var proc = new Process();
        var (file, args) = ResolveShell(shellPath);
        proc.StartInfo.FileName = file;
        foreach (var a in args) proc.StartInfo.ArgumentList.Add(a);
        proc.StartInfo.ArgumentList.Add(command);
        proc.StartInfo.WorkingDirectory = cwd;
        proc.StartInfo.RedirectStandardOutput = true;
        proc.StartInfo.RedirectStandardError = true;
        proc.StartInfo.UseShellExecute = false;
        proc.StartInfo.CreateNoWindow = true;
        if (env is not null)
            foreach (var kv in env) proc.StartInfo.Environment[kv.Key] = kv.Value;
        foreach (var k in new[] { "PI_SESSION_ID", "PI_SESSION_FILE", "PI_PROVIDER", "PI_MODEL", "PI_REASONING_LEVEL" })
            if (env is null || !env.ContainsKey(k)) proc.StartInfo.Environment.Remove(k);

        using var reg = ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });
        proc.Start();
        async Task ReadStream(Stream stream)
        {
            var buf = new byte[65536];
            while (true)
            {
                int n;
                try { n = await stream.ReadAsync(buf, CancellationToken.None); }
                catch { break; }
                if (n == 0) break;
                if (!accepting) continue;
                totalBytes += n;
                var chars = new char[decoder.GetCharCount(buf, 0, n)];
                decoder.GetChars(buf, 0, n, chars, 0);
                AppendText(new string(chars));
            }
        }
        var outTask = ReadStream(proc.StandardOutput.BaseStream);
        var errTask = ReadStream(proc.StandardError.BaseStream);
        try { await proc.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { }
        await Task.WhenAll(outTask, errTask);
        try { if (!proc.HasExited) proc.WaitForExit(500); } catch { }
        accepting = false;
        var cancelled = ct.IsCancellationRequested;
        var fullOutput = string.Concat(output);
        var trunc = Truncate.TruncateTail(fullOutput);
        if (trunc.Truncated) EnsureTemp();
        try { tempFile?.Dispose(); } catch { }
        tempFile = null;
        var truncated = discarded || trunc.Truncated;
        return new BashExecutionResult
        {
            Output = trunc.Truncated ? trunc.Content : fullOutput,
            ExitCode = cancelled ? null : (proc.HasExited ? proc.ExitCode : null),
            Cancelled = cancelled,
            Truncated = truncated,
            FullOutputPath = tempError is null ? tempPath : null,
            FullOutputError = truncated && tempError is not null ? tempError : null,
        };
    }

    private static (string File, string[] Args) ResolveShell(string? configured)
    {
        if (!string.IsNullOrEmpty(configured))
        {
            var resolved = PiPaths.NormalizePath(configured);
            if (resolved.Contains(' ')) return ("/bin/bash", ["-c"]);
            return (resolved, ["-c"]);
        }
        if (File.Exists("/bin/bash")) return ("/bin/bash", ["-c"]);
        var path = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        foreach (var dir in path)
        {
            var candidate = Path.Combine(dir, "bash");
            if (File.Exists(candidate)) return (candidate, ["-c"]);
        }
        return ("sh", ["-c"]);
    }
}
