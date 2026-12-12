using System.Runtime.Versioning;
using Devolutions.Terminal.Connection;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* 内嵌条目 runner:ConPTY 连接的引擎侧持有者——生命周期句柄直读,
 * 状态事件推送,不进 5s 轮询快照(轮询只服务外开条目)。
 * 职责切分(反射侦察定案):连接的**创建与订阅**在这里,启动由 UI 侧 TermControl 驱动
 * (ConnectionFactory 注入 + control.StartAsync——控件全包 启动/渲染/键盘/resize);
 * 命令行 = 内嵌侧映射纯函数 StartLine.DescribeEmbed 的结果,不走 cmd /c start 壳——
 * 子进程句柄即真身,启动竞态/宽匹配坑结构性消失;.lnk 先解析成真身(OS 自带 WScript.Shell COM,
 * ShellLink),文档类/解析失败在 Start 即抛,走既有 Faulted 路径上面板。
 * 引擎层不碰 UI 框架:跨线程通知经构造注入的 marshal 交给组装方(照 StatusService 同款);
 * 连接+传输用现成 Devolutions.Terminal.Connection(包内捆 OpenConsole.exe,MIT——
 * 官方 Avalonia 无终端控件)。
 * 平台缝(照 IPlatformAdapter 同款):ConPTY 仅 Windows,调用方隔中性接口 IEmbedRunner——
 * 守卫/注解只住在缝后,UI 触点零平台仪式(CA1416 结构性消失,非守卫补丁)。 */

/// <summary>内嵌 runner 的中性缝:Windows = ConPTY 实现,其余 = UnsupportedEmbedRunner 空转站位。</summary>
public interface IEmbedRunner
{
    /// <summary>(条目 id, 状态)——启动中/运行中/退出/故障,经 marshal 送出。</summary>
    event Action<string, ItemStatus>? StateChanged;
    /// <summary>(条目 id, 连接)——连接已建未启:UI 开终端标签,ConnectionFactory 注入后由控件 StartAsync。</summary>
    event Action<string, IRestartableTerminalConnection>? ConnectionReady;

    bool IsRunning(string id);

    /// <summary>连接引用(已建未必已启);不存在返回 null。</summary>
    IRestartableTerminalConnection? Get(string id);

    /// <summary>启动前解析的内嵌命令行计划(命令行 + cwd);无此在跑条目返回 null。</summary>
    (string Line, string? Cwd)? Plan(string id);

    void Start(FlatItem it, Settings settings);

    /// <summary>关标签 = 关窗 = 停:Dispose 连接 → 控制台会话关闭 → 进程树终止。</summary>
    Task StopAsync(string id);

    /// <summary>板面退出收口(RequestExit 同步路径):24H2 起伪控制台关闭即返,3s 兜底防老系统卡 UI。</summary>
    void StopAll();

    /// <summary>Assembly seam: the ConPTY implementation where the capability holds, the refusal station elsewhere (PlatformCapabilities is the single source of the fact).</summary>
    static IEmbedRunner Create(Action<Action>? marshal = null) =>
        PlatformCapabilities.Embed ? new EmbedRunner(marshal) : new UnsupportedEmbedRunner(marshal);
}

[SupportedOSPlatform("windows")]
public sealed class EmbedRunner : IEmbedRunner
{
    sealed class Entry
    {
        public required FlatItem Item;
        public required IRestartableTerminalConnection Connection;
        public required (string Line, string? Cwd) Cmd; // DescribeEmbed 产物,启动前解析(UI 建控件时经 Plan 取用)
        public bool Announced; // 首字节输出后只报一次「运行中」
    }

    readonly object _lock = new();
    readonly Dictionary<string, Entry> _entries = new();
    readonly Action<Action>? _marshal;

    /// <summary>(条目 id, 状态)——启动中/运行中/退出/故障,经 marshal 送出。</summary>
    public event Action<string, ItemStatus>? StateChanged;
    /// <summary>(条目 id, 连接)——连接已建未启:UI 开终端标签,ConnectionFactory 注入后由控件 StartAsync。</summary>
    public event Action<string, IRestartableTerminalConnection>? ConnectionReady;

    public EmbedRunner(Action<Action>? marshal = null) => _marshal = marshal;

    public bool IsRunning(string id)
    {
        lock (_lock) return _entries.ContainsKey(id);
    }

    public IRestartableTerminalConnection? Get(string id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id)?.Connection;
    }

    /// <summary>启动前解析的内嵌命令行计划(命令行 + cwd);无此在跑条目返回 null。</summary>
    public (string Line, string? Cwd)? Plan(string id)
    {
        lock (_lock) return _entries.GetValueOrDefault(id) is { } e ? e.Cmd : null;
    }

    public void Start(FlatItem it, Settings settings)
    {
        (string Line, string? Cwd) cmd;
        try { cmd = StartLine.DescribeEmbed(it, settings); } // lnk 解析/文档类守卫——失败走既有故障路径上面板
        catch (Exception e)
        {
            Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(false, new StatusNote(StatusNoteCode.StartFailed, Detail: e.Message))));
            return;
        }
        var conn = new ConPtyConnection();
        lock (_lock)
        {
            if (_entries.ContainsKey(it.Id)) { conn.DisposeAsync().AsTask().Wait(1000); return; }
            _entries[it.Id] = new Entry { Item = it, Connection = conn, Cmd = cmd };
        }
        conn.OutputReceived += OnOutput;
        conn.Exited += (_, code) => OnExited(it.Id, code);
        conn.Faulted += (_, e) => OnFaulted(it.Id, e);
        Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(null, new StatusNote(StatusNoteCode.Starting))));
        Raise(() => ConnectionReady?.Invoke(it.Id, conn));
    }

    void OnOutput(object? sender, ReadOnlyMemory<byte> data)
    {
        // 首字节 = 连接真的活了(控件侧 StartAsync 的完成时序是反射黑盒,以流为准)
        var id = FindId(sender);
        if (id is null) return;
        bool announce;
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var e) || e.Announced) return;
            e.Announced = true;
            announce = true;
        }
        if (announce)
            Raise(() => StateChanged?.Invoke(id, new ItemStatus(true, new StatusNote(StatusNoteCode.EmbedRunning))));
    }

    string? FindId(object? sender)
    {
        if (sender is not IRestartableTerminalConnection conn) return null;
        lock (_lock)
            return _entries.FirstOrDefault(kv => ReferenceEquals(kv.Value.Connection, conn)).Key;
    }

    void OnExited(string id, int code)
    {
        Remove(id);
        // 负数 = NTSTATUS(如 0xC000013A 被Ctrl+C 终止);十进制没人在乎,十六进制才对得上文档
        var note = new StatusNote(StatusNoteCode.Exited,
            Arg: code == 0 ? null : code < 0 ? $"0x{code:X8}" : code.ToString());
        Raise(() => StateChanged?.Invoke(id, new ItemStatus(false, note)));
    }

    void OnFaulted(string id, Exception e)
    {
        Remove(id);
        Raise(() => StateChanged?.Invoke(id, new ItemStatus(false, new StatusNote(StatusNoteCode.StartFailed, Detail: e.Message))));
    }

    void Remove(string id)
    {
        lock (_lock) _entries.Remove(id);
    }

    public async Task StopAsync(string id)
    {
        IRestartableTerminalConnection? conn;
        lock (_lock) { if (!_entries.Remove(id, out var e)) return; conn = e.Connection; }
        try { await conn.DisposeAsync(); } catch { /* 尽力而为 */ }
        Raise(() => StateChanged?.Invoke(id, new ItemStatus(false, new StatusNote(StatusNoteCode.Stopped))));
    }

    public void StopAll()
    {
        IRestartableTerminalConnection[] conns;
        lock (_lock)
        {
            conns = _entries.Values.Select(e => e.Connection).ToArray();
            _entries.Clear();
        }
        foreach (var c in conns)
            try { c.DisposeAsync().AsTask().Wait(3000); } catch { /* 尽力而为 */ }
    }

    void Raise(Action a)
    {
        if (_marshal is { } m) m(a);
        else a();
    }
}

/* Non-Windows station: interface present, capability absent. IsRunning stays false and
 * no connection ever exists, but a start request is never a silent no-op - it surfaces
 * as the EmbedUnsupported status note on the card (the same event channel a Windows
 * start failure takes), so the panel says why nothing opened. */
sealed class UnsupportedEmbedRunner : IEmbedRunner
{
    readonly Action<Action>? _marshal;

    public UnsupportedEmbedRunner(Action<Action>? marshal = null) => _marshal = marshal;

    public event Action<string, ItemStatus>? StateChanged;
    // Explicit implementation + empty accessors (CS0067): no connection can ever be ready
    event Action<string, IRestartableTerminalConnection>? IEmbedRunner.ConnectionReady { add { } remove { } }
    public bool IsRunning(string id) => false;
    public IRestartableTerminalConnection? Get(string id) => null;
    public (string Line, string? Cwd)? Plan(string id) => null;
    public void Start(FlatItem it, Settings settings) =>
        Raise(() => StateChanged?.Invoke(it.Id, new ItemStatus(null, new StatusNote(StatusNoteCode.EmbedUnsupported))));
    public Task StopAsync(string id) => Task.CompletedTask;
    public void StopAll() { }

    void Raise(Action a)
    {
        if (_marshal is { } m) m(a);
        else a();
    }
}
