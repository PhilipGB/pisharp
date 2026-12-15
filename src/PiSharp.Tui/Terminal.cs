using System.Text;
using System.Runtime.InteropServices;

namespace PiSharp.Tui;

public interface ITerminal
{
    void Start(Action<string> onInput, Action onResize);
    void Stop();
    void Write(string data);
    int Columns { get; }
    int Rows { get; }
    bool KittyProtocolActive { get; }
    void MoveBy(int lines);
    void HideCursor();
    void ShowCursor();
    void ClearLine();
    void ClearFromCursor();
    void ClearScreen();
    void SetTitle(string title);
    void SetProgress(bool active);
    void SetProgramStatus(string status);
    Task DrainInput(int maxMs = 1000, int idleMs = 50);
}

public sealed class FakeTerminal : ITerminal
{
    private readonly StringBuilder _writes = new();
    private Action<string>? _onInput;
    private Action? _onResize;
    public List<string> Writes { get; } = new();
    public int Columns { get; set; }
    public int Rows { get; set; }
    public bool KittyProtocolActive { get; set; }
    public bool Started { get; private set; }
    public bool Stopped { get; private set; }
    public FakeTerminal(int columns = 80, int rows = 24) { Columns = columns; Rows = rows; }
    public void Start(Action<string> onInput, Action onResize) { _onInput = onInput; _onResize = onResize; Started = true; Stopped = false; }
    public void Stop() { Stopped = true; Started = false; }
    public void Write(string data) { Writes.Add(data); _writes.Append(data); }
    public void EmitInput(string data) => _onInput?.Invoke(data);
    public void Resize(int columns, int rows) { Columns = columns; Rows = rows; _onResize?.Invoke(); }
    public void MoveBy(int lines) { if (lines < 0) Write($"\x1b[{-lines}A"); else if (lines > 0) Write($"\x1b[{lines}B"); }
    public void HideCursor() => Write("\x1b[?25l");
    public void ShowCursor() => Write("\x1b[?25h");
    public void ClearLine() => Write("\r\x1b[2K");
    public void ClearFromCursor() => Write("\x1b[J");
    public void ClearScreen() => Write("\x1b[2J\x1b[H");
    public void SetTitle(string title) => Write($"\x1b]0;{title}\x07");
    public void SetProgress(bool active) => Write(active ? "\x1b]9;4;3\x07" : "\x1b]9;4;0\x07");
    public void SetProgramStatus(string status) { }
    public Task DrainInput(int maxMs = 1000, int idleMs = 50) => Task.CompletedTask;
    public async Task WaitForInput(int timeoutMs = 5000)
    {
        if (_onInput is null) return;
        await Task.CompletedTask;
    }
}

public sealed class ProcessTerminal : ITerminal
{
    [DllImport("libc", SetLastError = true)] private static extern int tcgetattr(int fd, IntPtr termios);
    [DllImport("libc", SetLastError = true)] private static extern int tcsetattr(int fd, int optionalActions, IntPtr termios);
    [DllImport("libc")] private static extern void cfmakeraw(IntPtr termios);
    private Action<string>? _onInput;
    private Action? _onResize;
    private bool _started;
    private string? _savedStty;
    private IntPtr _savedTermios = IntPtr.Zero;
    public int Columns => Console.WindowWidth > 0 ? Console.WindowWidth : 80;
    public int Rows => Console.WindowHeight > 0 ? Console.WindowHeight : 24;
    public bool KittyProtocolActive => false;
    private static string RunStty(string args, bool redirectOutput = false)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("stty", args) { RedirectStandardOutput = redirectOutput, UseShellExecute = false };
            var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return "";
            var output = redirectOutput ? p.StandardOutput.ReadToEnd() : "";
            p.WaitForExit(1000);
            return p.HasExited ? output.Trim() : "";
        }
        catch { return ""; }
    }
    public void Start(Action<string> onInput, Action onResize)
    {
        _onInput = onInput; _onResize = onResize; _started = true;
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                var saved = Marshal.AllocHGlobal(64);
                if (tcgetattr(0, saved) == 0)
                {
                    _savedTermios = saved;
                    var raw = Marshal.AllocHGlobal(64);
                    var bytes = new byte[64];
                    Marshal.Copy(saved, bytes, 0, 64);
                    Marshal.Copy(bytes, 0, raw, 64);
                    cfmakeraw(raw);
                    tcsetattr(0, 0, raw);
                    Marshal.FreeHGlobal(raw);
                }
                else Marshal.FreeHGlobal(saved);
            }
            else
            {
                var saved = RunStty("-g", redirectOutput: true);
                if (!string.IsNullOrEmpty(saved)) _savedStty = saved;
                RunStty("raw -echo");
            }
        }
        catch { }
        try { Console.Out.Write("\x1b[?2004h"); Console.Out.Flush(); } catch { }
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; _onInput?.Invoke("\x03"); };
        _ = Task.Run(async () =>
        {
            try
            {
                Stream stdin = OperatingSystem.IsWindows()
                    ? Console.OpenStandardInput()
                    : new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)0, ownsHandle: false), FileAccess.Read, 4096, isAsync: false);
                var buf = new byte[4096];
                while (_started)
                {
                    var n = await stdin.ReadAsync(buf, 0, buf.Length);
                    if (n <= 0) break;
                    _onInput?.Invoke(Encoding.UTF8.GetString(buf, 0, n));
                }
            }
            catch { }
        });
    }
    public void Stop()
    {
        _started = false;
        try { Console.Out.Write("\x1b[?2004l\x1b[?25h\x1b[?1049l"); Console.Out.Flush(); } catch { }
        try
        {
            if (_savedTermios != IntPtr.Zero)
            {
                tcsetattr(0, 0, _savedTermios);
                Marshal.FreeHGlobal(_savedTermios);
                _savedTermios = IntPtr.Zero;
            }
            else if (_savedStty is not null) RunStty(_savedStty);
            else if (OperatingSystem.IsWindows()) RunStty("sane");
        }
        catch { }
    }
    public void Write(string data) { try { Console.Out.Write(data); Console.Out.Flush(); } catch { } }
    public void MoveBy(int lines) { if (lines < 0) Write($"\x1b[{-lines}A"); else if (lines > 0) Write($"\x1b[{lines}B"); }
    public void HideCursor() => Write("\x1b[?25l");
    public void ShowCursor() => Write("\x1b[?25h");
    public void ClearLine() => Write("\r\x1b[2K");
    public void ClearFromCursor() => Write("\x1b[J");
    public void ClearScreen() => Write("\x1b[2J\x1b[H");
    public void SetTitle(string title) => Write($"\x1b]0;{title}\x07");
    public void SetProgress(bool active) => Write(active ? "\x1b]9;4;3\x07" : "\x1b]9;4;0\x07");
    public void SetProgramStatus(string status) { }
    public Task DrainInput(int maxMs = 1000, int idleMs = 50) => Task.CompletedTask;
}
