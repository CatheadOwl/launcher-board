using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Unicode;
using Devolutions.Terminal.Connection;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* Startup-hosting runner: spawns hosting-declared entries and owns them for the board's
 * lifetime - the third form (declared hosting = board's own children). SINGLE HOLDER
 * per entry, regardless of presentation (2026-11-13 model):
 * the presentation face only picks the spawn shape -
 *
 *   headless (default) -> pipes + CREATE_NO_WINDOW, output lands in the ring buffer
 *   embed-presented    -> ConPTY pseudoconsole, SAME suspended three-step + job assign;
 *                         the connection (HostPtyConnection) rides ConnectionReady to the
 *                         UI and the embedded terminal is just a view onto HostRunner's
 *                         child (recipe + job sweep verified live on the
 *                         pseudoconsole face)
 *
 * Spawn recipe = the frozen suspended three-step: CreateProcessW(CREATE_SUSPENDED) -> AssignProcessToJobObject
 * (kill-on-close job per entry) -> ResumeThread. The suspension closes the grandchild escape window a
 * plain Process.Start + Assign route would leave open. Command line = StartLine.DescribeEmbed
 * (the bare-CreateProcess face: extension routing, lnk resolution, document-class guards) -
 * hosting and embed share the "no cmd start shell" property.
 *
 * Embed-presented spawn face MUST pin STARTF_USESTDHANDLES + null std handles (the
 * redirected-parent guard, terminal#15814): a redirected parent would otherwise leak
 * its std handles to the child and the VT stream would bypass conhost entirely.
 *
 * Limiter (systemd StartLimit* congruent): Exited-driven auto-restarts inside a
 * rolling window (60s/3 default, manifest restart{window,max} overrides, max = 0 = off);
 * exceeding the limit enters the GAVE UP terminal state; a manual Start resets it
 * (systemd reset-failed twin). Clean exit (code 0) never auto-restarts.
 *
 * Ordering (pure core, probed): StartAll sorts the after-graph (hosted deps
 * only - edges to non-hosted entries are dead ends by declaration semantics) topologically
 * and starts entries when their hosted dependencies are up, after their own delay.
 *
 * Engine speaks no UI: cross-thread notification via the constructor-injected marshal
 * (StatusService / EmbedRunner precedent). Job-assign failure degrades with a visible
 * JobAssignFailed note (nested-job environments), not a refusal. Shared state reporting
 * rides the same StatusService override port. */

/// <summary>Neutral seam: Windows = suspended-three-step implementation, else no-op station.</summary>
public interface IHostRunner
{
    /// <summary>(entry id, status) - starting/running/restarting/gave up/stopped, marshaled out.</summary>
    event Action<string, ItemStatus>? StateChanged;

    /// <summary>(entry id, connection) - the embed-presented spawn's live terminal connection,
    /// raised once per spawn (an auto-restart raises it again for the same id). Headless
    /// spawns never raise it.</summary>
    event Action<string, IRestartableTerminalConnection>? ConnectionReady;

    bool IsRunning(string id);

    /// <summary>Manual start of one entry; resets a GAVE UP limiter (reset-failed twin).
    /// embedPresented picks the spawn face (ConPTY view vs headless pipes) - the holder,
    /// limiter and sweep are identical either way. Default false = headless (the CLI face).</summary>
    void Start(FlatItem it, Settings settings, bool embedPresented = false);

    /// <summary>Board launch: after-graph ordering + per-entry delays. The embedPresented
    /// selector picks each entry's spawn face (null = all headless).</summary>
    void StartAll(IEnumerable<FlatItem> items, Settings settings, Func<FlatItem, bool>? embedPresented = null);

    /// <summary>Auto-restarts recorded in the entry's current rolling window (the hosting overview restart
    /// count; 0 when nothing restarted, resets on manual Start with the limiter).</summary>
    int RestartCount(string id);

    /// <summary>Graceful stop: TerminateJobObject sweep, tree included (2ms). Works
    /// identically on both presentation faces (verified live on the ConPTY face).</summary>
    Task StopAsync(string id);

    /// <summary>Board exit sweep (third form): every hosted tree dies with the board.</summary>
    void StopAll();

    /// <summary>Last captured output tail (tail window); null when nothing captured for the id.
    /// Embed-presented entries tee their VT stream into the same buffer.</summary>
    string? Tail(string id);

    /// <summary>Embed-presented live connection reference; null when headless or not running
    /// (EmbedRunner.Get twin - the UI binds the terminal slot through this seam).</summary>
    IRestartableTerminalConnection? Get(string id);

    /// <summary>Resolved command line (line + cwd) of a running entry; null when not running.</summary>
    (string Line, string? Cwd)? Plan(string id);

    /// <summary>Assembly seam: the suspended three-step implementation where the capability holds, the refusal station elsewhere (PlatformCapabilities is the single source of the fact).</summary>
    static IHostRunner Create(Action<Action>? marshal = null) =>
        PlatformCapabilities.Hosting ? new HostRunner(marshal) : new UnsupportedHostRunner(marshal);
}

/// <summary>
/// Rolling-window restart limiter, pure decision core (probed without spawning anything).
/// window/max from the manifest hosting.restart (defaults 60/3); max = 0 = off (the runner
/// never auto-restarts, exits land as plain Exited - GAVE UP is "tried and gave up").
/// </summary>
public sealed class RestartLimiter
{
    readonly int _windowSeconds;
    readonly int _maxRestarts;
    readonly List<DateTimeOffset> _restarts = new();

    public RestartLimiter(int windowSeconds, int maxRestarts) => (_windowSeconds, _maxRestarts) = (windowSeconds, maxRestarts);

    /// <summary>False for max = 0: the whole auto-restart machine is off.</summary>
    public bool Enabled => _maxRestarts > 0;

    /// <summary>GAVE UP entered; only a manual Start (Reset) clears it.</summary>
    public bool Exhausted { get; private set; }

    /// <summary>Restarts recorded inside the current window (pruned as they age out);
    /// the tail window's restart-count display reads this.</summary>
    public int Restarts => _restarts.Count;

    /// <summary>Manual start: clear the window and any GAVE UP (reset-failed twin).</summary>
    public void Reset()
    {
        _restarts.Clear();
        Exhausted = false;
    }

    /// <summary>
    /// Record a restart attempt at now. True = go; false = limit reached, enter GAVE UP
    /// (the 4th crash inside the window does not restart - no storm).
    /// </summary>
    public bool TryRestart(DateTimeOffset now)
    {
        if (!Enabled) return false;
        _restarts.RemoveAll(t => t < now.AddSeconds(-_windowSeconds));
        if (_restarts.Count >= _maxRestarts) { Exhausted = true; return false; }
        _restarts.Add(now);
        return true;
    }
}

/// <summary>
/// Presentation-axis routing for a card action, pure (probed): a hosted entry never
/// takes the external-window launch path; its presentation face is headless hosting
/// (default) or an embedded terminal (hosting x embed allowed - identity axis and
/// presentation axis are orthogonal over a SINGLE holder; the holder never changes
/// with the presentation). Plain entries keep the legacy external/embed pair.
/// </summary>
public enum PresentationAxis { External, Embed, HeadlessHosting }

public static class HostingPolicy
{
    /// <summary>hosted = the entry declares hosting; embedEffective = user override ??
    /// manifest declaration (ModeStore.IsEmbed at the caller). Probed 4-cell table.</summary>
    public static PresentationAxis Axis(bool hosted, bool embedEffective) => hosted
        ? (embedEffective ? PresentationAxis.Embed : PresentationAxis.HeadlessHosting)
        : (embedEffective ? PresentationAxis.Embed : PresentationAxis.External);
}

/// <summary>Board-launch ordering, pure (probed): hosted entries in dependency order.</summary>
public static class HostingOrder
{
    /// <summary>
    /// Topological order over hosted entries' after-edges that target hosted entries
    /// (edges to non-hosted entries are dead ends). Null on a cycle - load-time
    /// validation already refuses one, so null here is belt only.
    /// Deterministic: ties keep manifest order.
    /// </summary>
    public static List<FlatItem>? Sort(IReadOnlyList<FlatItem> hosted)
    {
        var ids = hosted.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var byId = hosted.ToDictionary(i => i.Id, StringComparer.Ordinal);
        // After refs travel as typed (uuid or legacy 组名/条目名 alias): resolve against
        // the hosted set itself - a ref to a non-hosted entry is a dead end either way,
        // its uuid never orders this sort.
        var byAlias = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var it in hosted) byAlias.TryAdd(it.Alias, it.Id);
        List<string> Refs(FlatItem it) => (it.Hosting!.After ?? new List<string>())
            .Select(r => ids.Contains(r) ? r : byAlias.GetValueOrDefault(r, ""))
            .Where(ids.Contains)
            .ToList();
        var deps = hosted.ToDictionary(i => i.Id, Refs);

        var order = new List<FlatItem>(hosted.Count);
        var state = new Dictionary<string, int>(); // 1 = in current path, 2 = emitted
        foreach (var it in hosted)
            if (!Visit(it)) return null; // cycle (belt - load validation refuses one first)
        return order;

        bool Visit(FlatItem it)
        {
            switch (state.GetValueOrDefault(it.Id))
            {
                case 1: return false; // in the current path = cycle
                case 2: return true;  // already emitted
            }
            state[it.Id] = 1;
            foreach (var dep in deps[it.Id])
                if (!Visit(byId[dep])) return false;
            state[it.Id] = 2;
            order.Add(it);
            return true;
        }
    }
}

/// <summary>
/// Tail decoding for raw child captures: the headless pipe and the embed VT tee both land
/// bytes in one ring buffer, and the tail window wants text. Modern tools emit UTF-8
/// whatever the console says; the Windows built-ins on a legacy console emit the console
/// code page (CP936/GBK on a zh-CN system). One hardcoded decoder garbles one of the two,
/// so a capture that is valid UTF-8 reads as UTF-8, and otherwise lines classify on their
/// own: '\n' never occurs inside a multi-byte character of UTF-8 or of any Windows DBCS
/// code page, so only the lines that are not valid UTF-8 fall back to the legacy decoder -
/// one legacy line never drags its valid UTF-8 neighbours into mojibake. Pure core, probed.
/// </summary>
internal static class CaptureDecode
{
    /// <summary>Stands in for a char the capture itself cut (a read boundary split it);
    /// the next read completes it.</summary>
    internal const char Pending = '\uFFFD';

    static CaptureDecode() =>
        // GBK and the other console code pages sit outside the core encodings
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Decoder for a console code page (936 = GBK on a zh-CN system). Latin-1 -
    /// total over the byte range, so it never throws - when the system names a page the
    /// provider does not carry.</summary>
    internal static Encoding CodePage(int codePage)
    {
        try { return Encoding.GetEncoding(codePage); }
        catch (ArgumentException) { return Encoding.Latin1; }
    }

    /// <summary>Decode the whole ring at read time, never per chunk: a read boundary can
    /// fall inside a character. <paramref name="legacy"/> decodes the lines that prove not
    /// to be UTF-8.</summary>
    internal static string Decode(ReadOnlySpan<byte> data, Encoding legacy)
    {
        // Boundary cuts belong to the capture, not to the stream's encoding: the ring wrap
        // can drop the lead byte of the oldest char, a read boundary can split the newest
        // one - neither may count against UTF-8 validity.
        while (!data.IsEmpty && (data[0] & 0xC0) == 0x80) data = data[1..];
        var cut = TrailingCut(data);
        var body = data[..^cut];
        return Utf8.IsValid(body) ? ReadUtf8(body, data[^cut..], legacy) : ReadLines(data, legacy);
    }

    /// <summary>A UTF-8-validated body plus the cut tail it left hanging. A split char
    /// waits as Pending once the body shows the stream is UTF-8; an ASCII-only body proves
    /// nothing, so the tail reads as legacy instead - a Western console's accented final
    /// letter must not turn into a replacement char.</summary>
    static string ReadUtf8(ReadOnlySpan<byte> body, ReadOnlySpan<byte> cut, Encoding legacy)
    {
        var text = Encoding.UTF8.GetString(body);
        if (cut.IsEmpty) return text;
        return Ascii.IsValid(body) ? text + legacy.GetString(cut) : text + Pending;
    }

    /// <summary>A capture that is not UTF-8 as a whole: each line picks its own decoder.</summary>
    static string ReadLines(ReadOnlySpan<byte> data, Encoding legacy)
    {
        var sb = new StringBuilder(data.Length + 32);
        while (!data.IsEmpty)
        {
            var nl = data.IndexOf((byte)'\n');
            var line = nl < 0 ? data : data[..(nl + 1)];
            data = data[line.Length..];
            var cut = TrailingCut(line);
            sb.Append(Utf8.IsValid(line[..^cut]) ? ReadUtf8(line[..^cut], line[^cut..], legacy) : legacy.GetString(line));
        }
        return sb.ToString();
    }

    /// <summary>Bytes of an unfinished UTF-8 sequence hanging off the end (0 = the buffer
    /// ends on a char boundary): a lead byte plus at most the two continuation bytes a
    /// 4-byte char can be missing its tail after.</summary>
    static int TrailingCut(ReadOnlySpan<byte> data)
    {
        for (var k = 1; k <= 3 && k <= data.Length; k++)
        {
            var b = data[^k];
            if ((b & 0xC0) == 0x80) continue; // continuation byte: its lead is further back
            var need = b >= 0xF0 ? 3 : b >= 0xE0 ? 2 : b >= 0xC0 ? 1 : 0; // bytes the lead expects after it
            return need >= k ? k : 0; // fewer present than expected: cut mid-char
        }
        return 0;
    }
}

[SupportedOSPlatform("windows")]
public sealed class HostRunner : IHostRunner
{
    const uint CREATE_SUSPENDED = 0x00000004;
    const uint CREATE_NO_WINDOW = 0x08000000;
    const uint STARTF_USESTDHANDLES = 0x00000100;
    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    const int JobObjectExtendedLimitInformation = 9;
    const uint INFINITE = 0xFFFFFFFF;

    sealed class Entry
    {
        public required FlatItem Item;
        public required Settings Settings; // respawn path needs the interpreter mapping (DescribeEmbed)
        public required IntPtr Job;      // kill-on-close job, one per entry (the entry IS the job boundary)
        public required IntPtr Process;  // child process handle, wait + exit-code source
        public required IntPtr ReadEnd;  // stdout+stderr capture pipe (parent side); Zero on the embed face
        public required RestartLimiter Limiter;
        public required CaptureBuffer Log;
        public bool AssignOk;
        // embed-presented face (Zero/null on the headless face):
        public IntPtr HPC;               // pseudoconsole handle - ResizePseudoConsole + WaitExit close
        public IntPtr PcInputWrite;      // input feed pipe (control keystrokes)
        public IntPtr PcOutputRead;      // output drain pipe (adapter pump)
        public HostPtyConnection? Connection; // the view handed to the UI via ConnectionReady/Get
        public (string Line, string? Cwd) Cmd;
        public bool EmbedPresented;
        /// <summary>Set by the manual stop paths before terminating: the exit waiter must
        /// not read the terminate code (1) as a crash - a manual stop never auto-restarts
        /// (systemctl-stop semantics; restart policy owns crashes only). Without this the
        /// limiter immediately respawns the just-stopped child (caught by a
        /// crash-loop probe; the bridge probe masked it by reading IsRunning inside the
        /// 3ms window before the respawn landed).</summary>
        public volatile bool StopRequested;
    }

    /// <summary>Legacy decoder for captures that prove not to be UTF-8 (CaptureDecode): the
    /// system OEM code page, the default of the fresh console a headless child runs under
    /// (CP936 on a zh-CN system). The board's own console is no reference - a GUI process
    /// has none, and the child never inherits one here.</summary>
    static readonly Encoding LegacyConsole = CaptureDecode.CodePage((int)Native.GetOEMCP());

    /// <summary>Lossy last-N-bytes capture (the tail window reads this, not a full terminal).
    /// Bytes in, text out: decoded over the whole ring at read time (CaptureDecode), never
    /// per chunk - a read boundary can fall inside a character.</summary>
    sealed class CaptureBuffer(int capacity = 32 * 1024)
    {
        readonly object _lock = new();
        readonly byte[] _buf = new byte[capacity];
        int _count;

        public void Append(ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                var take = Math.Min(data.Length, _buf.Length);
                var tail = data[^take..];
                var overflow = _count + take - _buf.Length;
                if (overflow > 0)
                {
                    Array.Copy(_buf, overflow, _buf, 0, _count - overflow);
                    _count -= overflow;
                }
                tail.CopyTo(_buf.AsSpan(_count));
                _count += take;
            }
        }

        public string Tail()
        {
            lock (_lock) return CaptureDecode.Decode(_buf.AsSpan(0, _count), LegacyConsole);
        }
    }

    readonly object _lock = new();
    readonly Dictionary<string, Entry> _entries = new();
    readonly Dictionary<string, RestartLimiter> _limiters = new(StringComparer.Ordinal);
    readonly Action<Action>? _marshal;

    public event Action<string, ItemStatus>? StateChanged;
    public event Action<string, IRestartableTerminalConnection>? ConnectionReady;

    public HostRunner(Action<Action>? marshal = null) => _marshal = marshal;

    public bool IsRunning(string id)
    {
        lock (_lock) return _entries.ContainsKey(id);
    }

    public string? Tail(string id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id)?.Log.Tail();
    }

    public int RestartCount(string id)
    {
        lock (_lock) return _limiters.GetValueOrDefault(id)?.Restarts ?? 0;
    }

    public IRestartableTerminalConnection? Get(string id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id)?.Connection;
    }

    public (string Line, string? Cwd)? Plan(string id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id)?.Cmd;
    }

    public void Start(FlatItem it, Settings settings, bool embedPresented = false)
    {
        if (it.Hosting is null) return; // not a hosting declaration - the runner owns declared entries only
        lock (_lock)
        {
            if (_entries.ContainsKey(it.Id)) return; // already running: manual start is a no-op (embed Start precedent)
            // reset-failed twin: a manual start clears the GAVE UP terminal state
            (_limiters.TryGetValue(it.Id, out var l) ? l : _limiters[it.Id] = MakeLimiter(it)).Reset();
        }
        Spawn(it, settings, embedPresented);
    }

    public void StartAll(IEnumerable<FlatItem> items, Settings settings, Func<FlatItem, bool>? embedPresented = null)
    {
        var hosted = items.Where(i => i.Hosting is not null).ToList();
        var order = HostingOrder.Sort(hosted);
        if (order is null) return; // cycle survived validation? belt - refuse the whole launch, nothing half-ordered
        var hostedById = hosted.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var up = new Dictionary<string, Task>(StringComparer.Ordinal); // dep start completion signals

        foreach (var it in order)
        {
            var deps = (it.Hosting!.After ?? new List<string>()).Where(hostedById.ContainsKey).ToList();
            var depWait = deps.Count == 0 ? Task.CompletedTask : Task.WhenAll(deps.Select(d => up[d]));
            var embed = embedPresented?.Invoke(it) ?? false; // presentation face, fixed at spawn
            var start = Task.Run(async () =>
            {
                await depWait.ConfigureAwait(false);
                var delay = it.Hosting!.Delay ?? 0;
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                Start(it, settings, embed); // manual path also (re)builds the limiter - one spawn path, one limiter owner
            });
            up[it.Id] = start;
        }
    }

    void Spawn(FlatItem it, Settings settings, bool embedPresented)
    {
        (string Line, string? Cwd) cmd;
        try { cmd = StartLine.DescribeEmbed(it, settings); } // bare-CreateProcess face; lnk/document guards throw here
        catch (Exception e)
        {
            Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(false, new StatusNote(StatusNoteCode.StartFailed, Detail: e.Message))));
            return;
        }

        if (embedPresented) SpawnEmbedPresented(it, settings, cmd);
        else SpawnHeadless(it, settings, cmd);
    }

    void SpawnHeadless(FlatItem it, Settings settings, (string Line, string? Cwd) cmd)
    {
        IntPtr job = IntPtr.Zero, readEnd = IntPtr.Zero, writeEnd = IntPtr.Zero;
        try
        {
            job = CreateKillOnCloseJob();

            // stdout+stderr capture: one pipe, write end inherited by the child
            if (!Native.CreatePipe(out readEnd, out writeEnd, IntPtr.Zero, 0))
                throw new InvalidOperationException($"CreatePipe failed: {Marshal.GetLastWin32Error()}");
            if (!Native.SetHandleInformation(writeEnd, Native.HANDLE_FLAG_INHERIT, Native.HANDLE_FLAG_INHERIT))
                throw new InvalidOperationException($"SetHandleInformation failed: {Marshal.GetLastWin32Error()}");

            // suspended three-step: spawn held -> assign (escape-window closer) -> resume
            var spawn = Native.SpawnSuspended(cmd.Line, cmd.Cwd, writeEnd, CREATE_SUSPENDED | CREATE_NO_WINDOW);
            // The child's inherited copy exists from creation; CLOSE the parent's write end
            // for real (nulling the local alone leaks the handle and the pipe never EOFs -
            // the exit waiter then deadlocks on CloseHandle(readEnd) behind the pump's
            // blocked ReadFile; caught by a crash-loop probe, invisible to the
            // bridge probe whose ping child never exits on its own).
            Native.CloseHandle(writeEnd);
            writeEnd = IntPtr.Zero;
            var assignOk = Native.AssignProcessToJobObject(job, spawn.hProcess);
            Native.ResumeThread(spawn.hThread);
            Native.CloseHandle(spawn.hThread);

            var limiter = _limiters.TryGetValue(it.Id, out var l) ? l : _limiters[it.Id] = MakeLimiter(it);
            var entry = new Entry { Item = it, Settings = settings, Job = job, Process = spawn.hProcess, ReadEnd = readEnd, Limiter = limiter, Log = new CaptureBuffer(), AssignOk = assignOk, Cmd = cmd };
            lock (_lock) _entries[it.Id] = entry;
            job = IntPtr.Zero; readEnd = IntPtr.Zero; // ownership moved into the entry

            if (!assignOk)
                Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(null,
                    new StatusNote(StatusNoteCode.JobAssignFailed)))); // degraded: alive but no kill-on-close backstop
            _ = Task.Run(() => PumpCapture(entry));
            _ = Task.Run(() => WaitExit(entry));
            // No Starting phase: the spawn path is synchronous - resumed and owned means running
            // (句柄即身份). The Exited event corrects within ms if the child died instantly.
            Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(true, new StatusNote(StatusNoteCode.HostRunning))));
        }
        catch (Exception e)
        {
            if (job != IntPtr.Zero) Native.CloseHandle(job);
            if (readEnd != IntPtr.Zero) Native.CloseHandle(readEnd);
            if (writeEnd != IntPtr.Zero) Native.CloseHandle(writeEnd);
            Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(false, new StatusNote(StatusNoteCode.StartFailed, Detail: e.Message))));
        }
    }

    /// <summary>Embed-presented face: ConPTY spawn through the SAME suspended three-step +
    /// kill-on-close job as the headless face (single-holder law - the presentation never
    /// changes the holder; recipe + job sweep verified live on the
    /// pseudoconsole face). The pseudoconsole replaces the capture pipes; the VT stream
    /// tees into the same ring buffer so the hosting page tail stays live.</summary>
    void SpawnEmbedPresented(FlatItem it, Settings settings, (string Line, string? Cwd) cmd)
    {
        IntPtr job = IntPtr.Zero, hPC = IntPtr.Zero, inRead = IntPtr.Zero, inWrite = IntPtr.Zero, outRead = IntPtr.Zero, outWrite = IntPtr.Zero;
        HostPtyConnection? conn = null;
        try
        {
            job = CreateKillOnCloseJob();

            // pseudoconsole pipes (conhost owns its ends; the parent closes them right
            // after CreatePseudoConsole - the EOF law, capture-pipe bug twin)
            if (!Native.CreatePipe(out inRead, out inWrite, IntPtr.Zero, 0))
                throw new InvalidOperationException($"CreatePipe in failed: {Marshal.GetLastWin32Error()}");
            if (!Native.CreatePipe(out outRead, out outWrite, IntPtr.Zero, 0))
                throw new InvalidOperationException($"CreatePipe out failed: {Marshal.GetLastWin32Error()}");
            var rc = Native.CreatePseudoConsole(new Native.COORD { X = Native.PtyCols, Y = Native.PtyRows }, inRead, outWrite, 0, out hPC);
            if (rc != 0) throw new InvalidOperationException($"CreatePseudoConsole failed: 0x{rc:X8}");
            Native.CloseHandle(inRead); inRead = IntPtr.Zero;
            Native.CloseHandle(outWrite); outWrite = IntPtr.Zero;

            // suspended three-step on the pseudoconsole face: the spawn helper pins the
            // redirected-parent guard (USESTDHANDLES + null stds) so the VT stream can
            // never bypass conhost, even when the board's own stdout is redirected
            var spawn = Native.SpawnSuspended(cmd.Line, cmd.Cwd, IntPtr.Zero, CREATE_SUSPENDED, hPC);
            var assignOk = Native.AssignProcessToJobObject(job, spawn.hProcess);
            Native.ResumeThread(spawn.hThread);
            Native.CloseHandle(spawn.hThread);

            var limiter = _limiters.TryGetValue(it.Id, out var l) ? l : _limiters[it.Id] = MakeLimiter(it);
            var entry = new Entry
            {
                Item = it, Settings = settings, Job = job, Process = spawn.hProcess,
                ReadEnd = IntPtr.Zero, Limiter = limiter, Log = new CaptureBuffer(), AssignOk = assignOk,
                HPC = hPC, PcInputWrite = inWrite, PcOutputRead = outRead, Cmd = cmd, EmbedPresented = true,
            };
            conn = new HostPtyConnection(hPC, inWrite, outRead, Native.PtyCols, Native.PtyRows)
            {
                // hosted restart through the contract: stop + start with the limiter reset
                RestartHandler = () => { entry.StopRequested = true; Restart(it, settings, embedPresented: true); return Task.CompletedTask; },
            };
            conn.OutputReceived += (_, data) => entry.Log.Append(data.Span); // tee -> hosting page tail
            entry.Connection = conn;
            lock (_lock) _entries[it.Id] = entry;
            job = IntPtr.Zero; hPC = IntPtr.Zero; inWrite = IntPtr.Zero; outRead = IntPtr.Zero; // ownership moved into the entry

            if (!assignOk)
                Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(null,
                    new StatusNote(StatusNoteCode.JobAssignFailed))));
            conn.StartPump();
            _ = Task.Run(() => WaitExit(entry));
            Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(true, new StatusNote(StatusNoteCode.HostRunning))));
            Raise(() => ConnectionReady?.Invoke(it.Id, conn));
        }
        catch (Exception e)
        {
            if (job != IntPtr.Zero) Native.CloseHandle(job);
            if (hPC != IntPtr.Zero) Native.ClosePseudoConsole(hPC);
            if (inRead != IntPtr.Zero) Native.CloseHandle(inRead);
            if (inWrite != IntPtr.Zero) Native.CloseHandle(inWrite);
            if (outRead != IntPtr.Zero) Native.CloseHandle(outRead);
            if (outWrite != IntPtr.Zero) Native.CloseHandle(outWrite);
            Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(false, new StatusNote(StatusNoteCode.StartFailed, Detail: e.Message))));
        }
    }

    /// <summary>Auto-restart path shared by WaitExit and the adapter's RestartAsync -
    /// resets the limiter (manual-start twin) and respawns on the same presentation face.</summary>
    void Restart(FlatItem it, Settings settings, bool embedPresented)
    {
        lock (_lock)
        {
            (_limiters.TryGetValue(it.Id, out var l) ? l : _limiters[it.Id] = MakeLimiter(it)).Reset();
        }
        Spawn(it, settings, embedPresented);
    }

    IntPtr CreateKillOnCloseJob()
    {
        var job = Native.CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new InvalidOperationException($"CreateJobObjectW failed: {Marshal.GetLastWin32Error()}");
        var info = new Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!Native.SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf(info)))
            throw new InvalidOperationException($"SetInformationJobObject failed: {Marshal.GetLastWin32Error()}");
        return job;
    }

    RestartLimiter MakeLimiter(FlatItem it)
    {
        var r = it.Hosting!.Restart;
        return new RestartLimiter(r?.Window ?? 60, r?.Max ?? 3);
    }

    void PumpCapture(Entry e)
    {
        var buf = new byte[4096];
        while (Native.ReadFile(e.ReadEnd, buf, buf.Length, out var read, IntPtr.Zero) && read > 0)
            e.Log.Append(buf.AsSpan(0, read));
    }

    void WaitExit(Entry e)
    {
        Native.WaitForSingleObject(e.Process, INFINITE);
        Native.GetExitCodeProcess(e.Process, out var code);
        var icode = unchecked((int)code);
        e.Connection?.NotifyExited(icode); // control lifecycle: Exited + SessionExited fire with the real code
        // Retire only the process this waiter waited on. A restart that already put a new process
        // under the same id must stay tracked: the old one exits on its own schedule, and on a slow
        // machine that is after the new one is up.
        lock (_lock) ((ICollection<KeyValuePair<string, Entry>>)_entries).Remove(new(e.Item.Id, e));
        Native.CloseHandle(e.Process);
        if (e.EmbedPresented)
        {
            // embed face teardown order is load-bearing: conhost holds the drain pipe's
            // write end, so the pump's ReadFile only returns once the pseudoconsole closes -
            // ClosePseudoConsole FIRST (conhost exits -> pending read hits EOF, the bug-2
            // twin would deadlock on CloseHandle behind the in-flight read), then detach the
            // managed wrappers, then the raw handles
            Native.ClosePseudoConsole(e.HPC);
            e.Connection?.Detach();
            Native.CloseHandle(e.PcOutputRead);
            Native.CloseHandle(e.PcInputWrite);
        }
        else
        {
            Native.CloseHandle(e.ReadEnd);
        }
        Native.CloseHandle(e.Job); // kill-on-close fires here on process exit; handle bookkeeping only

        // Manual stop already raised Stopped and owns the aftermath: no crash reading,
        // no respawn (the terminate exit code is not a crash).
        if (e.StopRequested) return;

        // Clean exit never auto-restarts (user closed it / script finished); crash = limit or GAVE UP
        if (code != 0 && e.Limiter.Enabled)
        {
            if (e.Limiter.TryRestart(DateTimeOffset.Now))
            {
                Raise(() => StateChanged?.Invoke(e.Item.Id, new ItemStatus(null, new StatusNote(StatusNoteCode.HostRestarting))));
                Spawn(e.Item, e.Settings, e.EmbedPresented); // respawn on the SAME face; NO limiter reset here -
                                                             // auto-restart must accumulate toward GAVE UP
                                                             // (the reset-failed twin is the adapter's
                                                             // RestartHandler manual path only)
                return;
            }
            Raise(() => StateChanged?.Invoke(e.Item.Id, new ItemStatus(false, new StatusNote(StatusNoteCode.GaveUp))));
            return;
        }
        // embed OnExited convention: NTSTATUS (>= 0x80000000) in hex, small codes decimal
        var arg = code == 0 ? null : code > int.MaxValue ? $"0x{code:X8}" : code.ToString();
        Raise(() => StateChanged?.Invoke(e.Item.Id, new ItemStatus(false, new StatusNote(StatusNoteCode.Exited, Arg: arg))));
    }

    public async Task StopAsync(string id)
    {
        Entry? e;
        lock (_lock) { if (!_entries.Remove(id, out e)) return; }
        e.StopRequested = true; // the terminate code is not a crash: no auto-restart on stop
        Native.TerminateJobObject(e.Job, 1); // tree included; the exit waiter cleans handles up
        Raise(() => StateChanged?.Invoke(id, new ItemStatus(false, new StatusNote(StatusNoteCode.Stopped))));
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public void StopAll()
    {
        Entry[] entries;
        lock (_lock)
        {
            entries = _entries.Values.ToArray();
            _entries.Clear();
        }
        foreach (var e in entries)
        {
            e.StopRequested = true; // board-exit sweep: same no-respawn law as a manual stop
            try { Native.TerminateJobObject(e.Job, 1); } catch { /* best effort - board exit sweep */ }
        }
    }

    void Raise(Action a)
    {
        if (_marshal is { } m) m(a);
        else a();
    }

    internal static class Native
    {
        public const uint CREATE_SUSPENDED = 0x00000004;
        public const uint CREATE_NO_WINDOW = 0x08000000;
        public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
        public const uint HANDLE_FLAG_INHERIT = 0x00000001;
        public const int PtyCols = 120; // pseudoconsole face initial size (the control resizes live)
        public const int PtyRows = 30;

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW
        {
            public int cb;
            public string? lpReserved;
            public string? lpDesktop;
            public string? lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars;
            public int dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct STARTUPINFOEXW
        {
            public STARTUPINFOW StartupInfo;
            public IntPtr lpAttributeList;
        }

        public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        public const UIntPtr PROC_THREAD_ATTRIBUTE_HANDLE_LIST = (UIntPtr)0x00020002;
        public const UIntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = (UIntPtr)0x00020016;

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetInformationJobObject(
            IntPtr hJob, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpInfo, int cbInfo);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcessW(
            string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
            string? lpCurrentDirectory, IntPtr lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool InitializeProcThreadAttributeList(
            IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool UpdateProcThreadAttribute(
            IntPtr lpAttributeList, uint dwFlags, UIntPtr Attribute, IntPtr lpValue,
            IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint ResumeThread(IntPtr hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, IntPtr lpPipeAttributes, int nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, int nNumberOfBytesToRead,
            out int lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll")]
        public static extern uint GetOEMCP();

        /// <summary>Suspended spawn -> job assign -> resume (the escape-window closer).
        /// Assign failure degrades instead of refusing (nested-job environments).
        /// With a capture pipe the spawn goes out as STARTUPINFOEX + HANDLE_LIST pinned to
        /// exactly that write end: bInheritHandles=true would otherwise let CONCURRENT spawns
        /// inherit each other's pipe write ends (StartAll fires them in parallel) - the stray
        /// open write end keeps the exited child's pipe from EOF, its capture pump blocks in
        /// ReadFile forever, and WaitExit then freezes on CloseHandle(readEnd) behind the
        /// pending I/O: no restart decision, no events, no notifications (the boot-time arc
        /// that a live run caught; single-spawn probes never collide).
        /// With a pseudoconsole the spawn face is the embed presentation (verified
        /// live): USESTDHANDLES + null std handles pin the redirected-parent
        /// guard (terminal#15814 - otherwise a redirected parent leaks its std handles to the
        /// child and the VT stream bypasses conhost), the PSEUDOCONSOLE attribute rides the
        /// same attribute list, and nothing inherits (bInheritHandles=false - the concurrent
        /// spawn race is structurally impossible on this face). Both faces are verified to
        /// coexist with the HANDLE_LIST face (live-tested).</summary>
        public static (IntPtr hProcess, IntPtr hThread, bool assignOk) SpawnSuspended(
            string commandLine, string? cwd, IntPtr stdOutWriteEnd, uint extraFlags, IntPtr pseudoConsole = default)
        {
            var pipe = stdOutWriteEnd != IntPtr.Zero;
            var pty = pseudoConsole != IntPtr.Zero;
            IntPtr attrList = IntPtr.Zero, handleBuf = IntPtr.Zero, siPtr = IntPtr.Zero;
            try
            {
                if (pipe || pty)
                {
                    var si = new STARTUPINFOEXW();
                    si.StartupInfo.cb = Marshal.SizeOf<STARTUPINFOEXW>(); // EX size - plain size fails with ERROR_INVALID_PARAMETER
                    var size = IntPtr.Zero;
                    var slots = pipe ? 1 : 1;
                    InitializeProcThreadAttributeList(IntPtr.Zero, slots, 0, ref size); // size query
                    attrList = Marshal.AllocHGlobal(size);
                    if (!InitializeProcThreadAttributeList(attrList, slots, 0, ref size))
                        throw new InvalidOperationException($"InitializeProcThreadAttributeList failed: {Marshal.GetLastWin32Error()}");
                    if (pipe)
                    {
                        si.StartupInfo.dwFlags = (int)STARTF_USESTDHANDLES; // stdout+stderr -> capture pipe
                        si.StartupInfo.hStdInput = IntPtr.Zero;
                        si.StartupInfo.hStdOutput = stdOutWriteEnd;
                        si.StartupInfo.hStdError = stdOutWriteEnd;
                        handleBuf = Marshal.AllocHGlobal(IntPtr.Size);
                        Marshal.WriteIntPtr(handleBuf, stdOutWriteEnd);
                        if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handleBuf,
                                (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                            throw new InvalidOperationException($"UpdateProcThreadAttribute failed: {Marshal.GetLastWin32Error()}");
                    }
                    else
                    {
                        // embed face: the pseudoconsole is the child's stdio; the null-pin guard
                        // blocks the kernel's redirected-parent handle replication (terminal#15814)
                        si.StartupInfo.dwFlags = (int)STARTF_USESTDHANDLES;
                        si.StartupInfo.hStdInput = IntPtr.Zero;
                        si.StartupInfo.hStdOutput = IntPtr.Zero;
                        si.StartupInfo.hStdError = IntPtr.Zero;
                        if (!UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, pseudoConsole,
                                (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                            throw new InvalidOperationException($"UpdateProcThreadAttribute PSEUDOCONSOLE failed: {Marshal.GetLastWin32Error()}");
                    }
                    si.lpAttributeList = attrList;
                    siPtr = Marshal.AllocHGlobal(Marshal.SizeOf<STARTUPINFOEXW>());
                    Marshal.StructureToPtr(si, siPtr, false);
                }
                else
                {
                    var si = new STARTUPINFOW();
                    si.cb = Marshal.SizeOf<STARTUPINFOW>();
                    siPtr = Marshal.AllocHGlobal(Marshal.SizeOf<STARTUPINFOW>());
                    Marshal.StructureToPtr(si, siPtr, false);
                }
                var cmd = new StringBuilder(commandLine);
                var flags = CREATE_SUSPENDED | extraFlags | (pipe || pty ? EXTENDED_STARTUPINFO_PRESENT : 0);
                if (!CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero,
                        pipe, // inherit only when the capture pipe exists; the embed face inherits nothing
                        flags, IntPtr.Zero, cwd, siPtr, out var pi))
                    throw new InvalidOperationException($"CreateProcessW failed: {Marshal.GetLastWin32Error()}");
                return (pi.hProcess, pi.hThread, true); // assign happens at the call site where the job lives
            }
            finally
            {
                if (siPtr != IntPtr.Zero) Marshal.FreeHGlobal(siPtr);
                if (handleBuf != IntPtr.Zero) Marshal.FreeHGlobal(handleBuf);
                if (attrList != IntPtr.Zero) DeleteProcThreadAttributeList(attrList);
                if (attrList != IntPtr.Zero) Marshal.FreeHGlobal(attrList);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct COORD
        {
            public short X, Y;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern void ClosePseudoConsole(IntPtr hPC);
    }
}

/* Non-Windows station: interface present, capability absent. IsRunning stays false and
 * nothing is ever held, but a start request is never a silent no-op - each hosted entry
 * surfaces the HostingUnsupported status note on its card (the same event channel the
 * Windows lifecycle speaks on), so the panel and the CLI both hear the refusal. */
sealed class UnsupportedHostRunner : IHostRunner
{
    readonly Action<Action>? _marshal;

    public UnsupportedHostRunner(Action<Action>? marshal = null) => _marshal = marshal;

    public event Action<string, ItemStatus>? StateChanged;
    // Explicit implementation + empty accessors (CS0067): no connection can ever be ready
    event Action<string, IRestartableTerminalConnection>? IHostRunner.ConnectionReady { add { } remove { } }
    public bool IsRunning(string id) => false;
    public void Start(FlatItem it, Settings settings, bool embedPresented = false) => Refuse(it);
    public void StartAll(IEnumerable<FlatItem> items, Settings settings, Func<FlatItem, bool>? embedPresented = null)
    {
        foreach (var it in items.Where(i => i.Hosting is not null && i.Enabled)) Refuse(it);
    }
    public Task StopAsync(string id) => Task.CompletedTask;
    public void StopAll() { }
    public string? Tail(string id) => null;
    public int RestartCount(string id) => 0;
    public IRestartableTerminalConnection? Get(string id) => null;
    public (string Line, string? Cwd)? Plan(string id) => null;

    void Refuse(FlatItem it) =>
        Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(null, new StatusNote(StatusNoteCode.HostingUnsupported))));

    void Raise(Action a)
    {
        if (_marshal is { } m) m(a);
        else a();
    }
}
