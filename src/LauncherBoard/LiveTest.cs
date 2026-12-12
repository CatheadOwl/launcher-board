using System.Diagnostics;
using LauncherBoard.Engine;
using LauncherBoard.Model;

namespace LauncherBoard;

/* 实弹测试(--live <组名/条目名>):真启动一个条目,盯探测翻转,
 * 绿之后由人关窗,工具盯到翻灰即 PASS——「启动 → 存活 → 关窗即停」全链路实机验证。
 * 启动前探测已绿则拒测(可能是旧实例,不代杀)。合成自测见 Verify(--verify)。 */
public static class LiveTest
{
    public static int Run(string id)
    {
        var store = new ConfigStore(ConfigLocator.Resolve(AppConfig.ConfigPath), healIds: true);
        var (settings, items, _) = store.Get();
        var it = EntryAddressing.Resolve(items, id.Trim()); // uuid or alias
        if (it is null)
        {
            Console.Error.WriteLine($"[live] no such entry {id}. Available: {string.Join(" / ", items.Select(i => i.Alias))}");
            return 2;
        }
        if (it.Status is null) { Console.Error.WriteLine("[live] entry has no status, nothing to observe"); return 2; }

        var last = Probe(it);
        if (last == true)
        {
            Console.Error.WriteLine("[live] probe already green - looks like an old instance or another program; stop it first, I won't kill for you.");
            return 2;
        }

        Console.WriteLine($"[live] firing {it.Alias} -> {StartLine.Describe(it, settings)}");
        Platform.Current.Launch(it, settings);

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromMinutes(3))
        {
            var r = Probe(it);
            if (r != last) { Console.WriteLine($"[live] {sw.Elapsed.TotalSeconds:F0}s  running={r}"); last = r; }
            if (last == true) break;
            Thread.Sleep(2000);
        }
        if (last != true) { Console.Error.WriteLine("[live] probe not green within 3 minutes - start failed or first run too slow (npm install)"); return 1; }

        Console.WriteLine("[live] green. Now close that window (closing stops it); watching until it goes gray (10-minute cap)...");
        while (sw.Elapsed < TimeSpan.FromMinutes(10))
        {
            var r = Probe(it);
            if (r != last) { Console.WriteLine($"[live] {sw.Elapsed.TotalSeconds:F0}s  running={r}"); last = r; }
            if (last == false) { Console.WriteLine("[live] PASS: start -> alive -> window close stops it, full chain holds"); return 0; }
            Thread.Sleep(2000);
        }
        Console.Error.WriteLine("[live] no shutdown within 10 minutes - maybe still in use; observation ended (entry still running, close it yourself)");
        return 1;
    }

    /* 探测分发统一走 StatusService.ProbeAsync(--live 与轮询共用,别再各写一份) */
    static bool? Probe(FlatItem it) =>
        StatusService.ProbeAsync(Platform.Current, it).GetAwaiter().GetResult().Running;
}
