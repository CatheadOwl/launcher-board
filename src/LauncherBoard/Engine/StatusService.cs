using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* "Running" semantic predicate - the green-light contract (settled
 * 2026-11-12): probe Up family / EmbedRunning / HostRunning count; HostRestarting
 * still counts, the entry's life is inside the auto-restart window. Probe
 * failures are unknown (null), never running. Consumers: the nav Running filter
 * view and every running count. Distinct from HostRunner.IsRunning(id), which is
 * the process-holder truth driving the start/stop button face. */
public sealed record ItemStatus(bool? Running, StatusNote Note)
{
    public bool IsRunning => Running == true || Note.Code == StatusNoteCode.HostRestarting;
}

/* 轮询快照(线程契约):后台单写者循环,间隔来自设置(默认 5s,限幅 1–60s),
 * 每 tick 并发探测、锁内换快照。
 * 本类属引擎层——不得引用 UI 框架(Avalonia);跨线程通知经构造注入的 marshal 交给组装方(App)决定,
 * UI 层传入 Dispatcher.UIThread.Post,控制台模式(--live)传 null 同步调用。
 * 事件 Updated 由 marshal 决定在哪个线程上发;订阅方(VM 突变)只应发生在 UI 线程。 */
public sealed class StatusService
{
    readonly ConfigStore _store;
    readonly IPlatformAdapter _plat;
    readonly Action<Action>? _marshal;
    readonly Func<int>? _intervalSeconds;
    readonly object _lock = new();
    readonly Dictionary<string, ItemStatus> _snapshot = new();
    readonly Dictionary<string, ItemStatus> _embedState = new(); // 内嵌条目第一方状态:事件推送,不进轮询
    CancellationTokenSource? _cts;

    public event Action? Updated;

    public StatusService(ConfigStore store, IPlatformAdapter platform,
        Action<Action>? marshal = null, Func<int>? intervalSeconds = null)
    {
        _store = store;
        _plat = platform;
        _marshal = marshal;
        _intervalSeconds = intervalSeconds; // 每 tick 重读设置:设置页改了下个 tick 生效
    }

    public IReadOnlyDictionary<string, ItemStatus> Snapshot
    {
        get { lock (_lock) { return new Dictionary<string, ItemStatus>(_snapshot); } }
    }

    public ItemStatus? Get(string id)
    {
        lock (_lock) { return _snapshot.GetValueOrDefault(id); }
    }

    /* 内嵌条目状态上报口(EmbedRunner 事件桥,UI 线程经 marshal 到达):
     * 立即并入快照并广播;轮询 tick 不再探测这些条目,覆写跨 tick 存活。 */
    public void SetEmbedState(string id, ItemStatus st)
    {
        lock (_lock) _embedState[id] = st;
        lock (_lock)
        {
            _snapshot[id] = st;
        }
        RaiseUpdated();
    }

    /* 单条探测的分发口:--live 与轮询循环共用,别再各写一份 switch */
    public static async Task<ItemStatus> ProbeAsync(IPlatformAdapter plat, FlatItem it)
    {
        var st = it.Status;
        if (st is null) return new ItemStatus(null, new StatusNote(StatusNoteCode.NotConfigured));
        try
        {
            if (st.Port is int p)
            {
                var on = await plat.ProbePort(p);
                return new ItemStatus(on, new StatusNote(on ? StatusNoteCode.PortUp : StatusNoteCode.PortDown, p.ToString()));
            }
            if (st.Process is string pn)
            {
                var on = await plat.ProbeProcess(pn);
                return on is null
                    ? new ItemStatus(null, new StatusNote(StatusNoteCode.TasklistFailed))
                    : new ItemStatus(on, new StatusNote(on == true ? StatusNoteCode.ProcessUp : StatusNoteCode.ProcessDown, pn));
            }
            var r = await plat.ProbeCmdline(st.Name!, st.Cmdline!);
            var arg = $"{st.Name} *{st.Cmdline}*";
            return r is null
                ? new ItemStatus(null, new StatusNote(StatusNoteCode.CimFailed))
                : new ItemStatus(r, new StatusNote(r == true ? StatusNoteCode.CmdlineUp : StatusNoteCode.CmdlineDown, arg));
        }
        catch (Exception e)
        {
            return new ItemStatus(null, new StatusNote(StatusNoteCode.ProbeError, Detail: e.Message));
        }
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
    }

    public async Task ProbeNowAsync()
    {
        try { await ProbeAllAsync(); } catch { /* 单轮失败下轮再来 */ }
    }

    async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await ProbeNowAsync();
            var seconds = Math.Clamp(_intervalSeconds?.Invoke() ?? 5, 1, 60);
            try { await Task.Delay(seconds * 1000, ct); }
            catch (TaskCanceledException) { break; }
        }
    }

    async Task ProbeAllAsync()
    {
        var (_, items, _) = _store.Get();
        HashSet<string> embedIds;
        lock (_lock) embedIds = _embedState.Keys.ToHashSet();
        // 各任务返回结果、WhenAll 后再建表——并行探测共享一个普通 Dictionary 会竞态(曾把循环永久卡死)
        // 内嵌条目跳过探测(状态第一方):覆写只在 tick 合并时回填
        var results = await Task.WhenAll(items.Where(i => i.Enabled && !embedIds.Contains(i.Id))
            .Select(async it => (it.Id, Status: await ProbeAsync(_plat, it))));
        var dict = results.ToDictionary(r => r.Id, r => r.Status);
        var presentIds = items.Select(i => i.Id).ToHashSet();
        lock (_lock)
        {
            _snapshot.Clear();
            foreach (var kv in dict) _snapshot[kv.Key] = kv.Value;
            // 内嵌覆写回填(条目已删的丢弃);这一步必须在 Clear 之后,否则被探测循环清掉
            foreach (var kv in _embedState)
                if (presentIds.Contains(kv.Key)) _snapshot[kv.Key] = kv.Value;
        }
        // BOARD_TRACE=1 时每 tick 打一行探测结果(排查"状态不更新"用,默认无声)
        if (Environment.GetEnvironmentVariable("BOARD_TRACE") == "1")
            Console.Error.WriteLine("[trace] probe " + DateTime.Now.ToString("HH:mm:ss") + "  "
                + string.Join(", ", dict.Select(kv => $"{kv.Key}={(kv.Value.Running?.ToString() ?? "?")}")));
        RaiseUpdated();
    }

    private void RaiseUpdated()
    {
        var raise = () => Updated?.Invoke();
        if (_marshal is not null) _marshal(raise);
        else raise();
    }
}
