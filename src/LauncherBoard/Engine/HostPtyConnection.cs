using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Devolutions.Terminal.Connection;

namespace LauncherBoard.Engine;

/* HostPtyConnection: the terminal-control adapter over a HostRunner-OWNED pseudoconsole -
 * the embed presentation face of a hosting-declared entry (single-holder law: the process
 * stays HostRunner's child, job-held and restart-limited; this adapter is only the VIEW).
 *
 * Ownership law (the load-bearing lines): HostRunner spawns through the suspended
 * three-step (suspend -> job assign -> resume, verified live),
 * keeps hPC and the process handle, and closes ALL native handles in its WaitExit
 * cleanup. This adapter pumps the output pipe and feeds input; Close/Dispose detach
 * and never kill - the kill authority is HostRunner.StopAsync's TerminateJobObject,
 * and the slot-header stop routes there (live-tested: the job sweep works identically
 * on a pseudoconsole child).
 *
 * Spawn-side contract (from the same live test): the spawn face must pin
 * STARTF_USESTDHANDLES + null std handles (redirected-parent guard, terminal#15814 -
 * otherwise a redirected parent leaks its std handles to the child and the VT stream
 * bypasses conhost); the pseudoconsole attribute coexists with the three-step, with
 * or without a HANDLE_LIST (the list form requires bInheritHandles=TRUE). */

[SupportedOSPlatform("windows")]
public sealed class HostPtyConnection : IRestartableTerminalConnection
{
    readonly IntPtr _hPC;          // pseudoconsole (owned by HostRunner, closed in WaitExit)
    readonly FileStream _input;    // feed pipe: control keystrokes -> conhost -> child
    readonly FileStream _output;   // drain pipe: conhost -> VT bytes -> OutputReceived
    readonly object _lock = new();
    volatile bool _running = true;
    volatile bool _disposed;
    int _exitCode;
    TerminalExitInfo? _exitInfo;

    /// <summary>HostRunner-injected restart (stop + start, reset-failed twin); the control's
    /// restart affordance rides this instead of respawning on its own.</summary>
    public Func<Task>? RestartHandler { get; set; }

    public bool IsRunning => _running;
    public int Columns { get; private set; }
    public int Rows { get; private set; }

    /// <summary>VT bytes from conhost. HostRunner subscribes this as the Tail tee (the
    /// hosting page's ring buffer stays live for embed-presented entries too).</summary>
    public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
    public event EventHandler<int>? Exited;
    public event EventHandler<Exception>? Faulted;
    public event EventHandler<TerminalExitInfo>? SessionExited;

    public HostPtyConnection(IntPtr hPC, IntPtr pcInputWrite, IntPtr pcOutputRead, int cols, int rows)
    {
        _hPC = hPC;
        _input = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(pcInputWrite, ownsHandle: false),
            FileAccess.Write, bufferSize: 4 * 1024, isAsync: false);
        _output = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(pcOutputRead, ownsHandle: false),
            FileAccess.Read, bufferSize: 64 * 1024, isAsync: false);
        Columns = cols;
        Rows = rows;
    }

    /// <summary>Start the output pump. HostRunner calls this right after the spawn lands
    /// (the process is already resumed - this connection has no start phase).</summary>
    public void StartPump()
    {
        var buf = new byte[64 * 1024];
        _ = Task.Run(() =>
        {
            try
            {
                int n;
                while ((n = _output.Read(buf, 0, buf.Length)) > 0)
                {
                    var chunk = new ReadOnlyMemory<byte>(buf, 0, n).ToArray();
                    OutputReceived?.Invoke(this, chunk);
                }
            }
            catch (ObjectDisposedException) { /* detach or cleanup path - normal */ }
            catch (Exception e) { if (!_disposed) Faulted?.Invoke(this, e); }
        });
    }

    // ---- ITerminalConnection: the control drives these ----------------------------

    /// <summary>The process was spawned by HostRunner before this connection exists -
    /// a control-side start is a no-op against an already-live connection.</summary>
    public Task StartAsync(TerminalLaunchOptions options, CancellationToken ct) => Task.CompletedTask;
    public Task StartAsync(string commandLine, string? cwd, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

    public void Write(ReadOnlySpan<byte> data) { if (!_running) return; try { _input.Write(data); _input.Flush(); } catch (Exception e) { Faulted?.Invoke(this, e); } }
    public void Write(string text) { Write(System.Text.Encoding.UTF8.GetBytes(text)); }
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) { Write(data.Span); return ValueTask.CompletedTask; }

    public void Resize(int cols, int rows)
    {
        var hr = HostRunner.Native.ResizePseudoConsole(_hPC, new HostRunner.Native.COORD { X = (short)cols, Y = (short)rows });
        if (hr == 0) { Columns = cols; Rows = rows; }
    }

    // ---- IRestartableTerminalConnection -------------------------------------------

    /// <summary>Hosted restart through the hosting contract (stop + start, limiter reset) -
    /// never a connection-level respawn; the restart policy stays the runner's decision.</summary>
    public async Task RestartAsync(TerminalLaunchOptions? options, CancellationToken ct)
    {
        if (RestartHandler is null) throw new NotSupportedException("hosted restart needs the runner handler");
        await RestartHandler().ConfigureAwait(false);
    }

    /// <summary>Detach only. Native handles (hPC, both pipe ends) belong to HostRunner's
    /// WaitExit cleanup - closing them here would race the job sweep and the exit waiter.</summary>
    public Task CloseAsync(CancellationToken ct) { Detach(); return Task.CompletedTask; }
    public ValueTask DisposeAsync() { Detach(); return ValueTask.CompletedTask; }

    /// <summary>Detach only; internal so the runner can call it after its own cleanup
    /// closed the native side. Native handles (hPC, both pipe ends) belong to HostRunner's
    /// WaitExit cleanup - closing them here would race the job sweep and the exit waiter.</summary>
    internal void Detach()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        try { _input.Dispose(); } catch { /* best effort */ }
        try { _output.Dispose(); } catch { /* best effort */ }
    }

    /// <summary>HostRunner's WaitExit reports the real exit code (single waiter law: the
    /// process handle belongs to the runner; this adapter never waits it).</summary>
    public void NotifyExited(int code)
    {
        _exitCode = code;
        _running = false;
        // record ctor (compiler-harvested): (Process, ExitCode, Reason, clean-flag, at) -
        // member semantics behind the unknown enum are defaulted, the code is the truth
        _exitInfo = new TerminalExitInfo(null, code, default, code == 0, DateTimeOffset.Now);
        Exited?.Invoke(this, code);
        SessionExited?.Invoke(this, _exitInfo);
    }

    // ---- passive surface (the control reads these; honest defaults) ---------------

    public TerminalConnectionCapabilities Capabilities => default;
    public TerminalConnectionState State => default;
    public TerminalProcessMetadata? ProcessMetadata => null;
    public TerminalExitInfo? LastExitInfo => _exitInfo;
}
