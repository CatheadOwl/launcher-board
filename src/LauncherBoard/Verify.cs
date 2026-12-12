using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia.Automation.Peers;
using Devolutions.Terminal.Connection;
using LauncherBoard.Engine;
using LauncherBoard.Model;
using LauncherBoard.UI;

namespace LauncherBoard;

/* 自测:不实弹启动,逐行 PASS/FAIL,失败非零退出。
 * node verify.mjs 的精神延续到 C# 侧。探针名为英文(非用户 UI 面统一英文)。 */
public static class Verify
{
    static int _fail;

    public static int Run()
    {
        var cfgPath = ConfigLocator.ResolveInRepo("launchers.test.toml");
        Console.WriteLine($"[verify] test config: {cfgPath}");

        var (settings, items, errors) = new ConfigStore(cfgPath).Get();
        Check("load: 14 valid entries (4 bad entries dropped)", items.Count == 14,
            $"got {items.Count}; validation report {errors.Count}: {string.Join(" | ", errors.Select(e => e.Describe()))}");
        Check("load: enabled:false entries stay in the manifest", items.Any(i => !i.Enabled));

        /* Fixture gate: every probe below indexes byName[...] with
         * names that only exist in launchers.test.toml. On a distributed copy (no fixture
         * up the tree - ResolveInRepo falls back to <cwd>) the manifest is missing or
         * unparseable and items come back empty: land the two load FAILs, then stop with
         * a clean failure exit instead of dying on a KeyNotFoundException that buries the
         * real diagnostic. Same degrade-gracefully spirit as the published-tree skips
         * of the arch guards below. */
        if (items.Count == 0)
        {
            Console.WriteLine("[verify] fixture gate: no entries loaded - the probe chain needs the test manifest, stopping after the load checks");
            Console.WriteLine($"[verify] {_fail} checks failed");
            return 1;
        }

        var byName = items.ToDictionary(i => i.Name);

        // Extension mapping (the Windows table). On macOS Describe dispatches to the mac
        // table, so the Windows expectations are skipped there; the mac table itself is
        // pinned in the "mac platform" section below.
        if (OperatingSystem.IsMacOS())
        {
            foreach (var name in new[] { "pyitem", "ps1item", "mjsitem", "jsitem", "batitem", "lnkitem", "exeitem", "runitem" })
                Check($"map: {name} -> Windows table skipped on macOS", true);
        }
        else
        {
            MapCheck(settings, byName, "pyitem", "py C:\\x\\a.py");
            MapCheck(settings, byName, "ps1item", "powershell -NoProfile -ExecutionPolicy Bypass -File C:\\x\\a.ps1");
            MapCheck(settings, byName, "mjsitem", "node C:\\x\\a.mjs");
            MapCheck(settings, byName, "jsitem", "node C:\\x\\a.js");
            MapCheck(settings, byName, "batitem", "C:\\x\\a.bat");
            MapCheck(settings, byName, "lnkitem", "C:\\x\\a.lnk");
            MapCheck(settings, byName, "exeitem", "C:\\x\\a.exe");
            MapCheck(settings, byName, "runitem", "node \"a b.js\"");
        }

        // start 行拼装规则
        var titleItem = byName["titleitem"];
        var line = StartLine.Build(titleItem, settings);
        Check("start line: title always quoted",
            line.StartsWith("start \"my title\" ", StringComparison.Ordinal), line);
        Check("start line: args with whitespace get quoted", line.Contains(" \"a b.js\"", StringComparison.Ordinal), line);

        Check("cwd: explicit override wins (passed through verbatim, legacy-consistent)",
            StartLine.EffectiveCwd(byName["cwditem"]) == "C:/custom",
            StartLine.EffectiveCwd(byName["cwditem"]) ?? "(null)");
        // EffectiveCwd keeps the Windows table on every OS, so the default-dir expectation
        // is a Path.GetDirectoryName product on a backslash literal - Windows-shaped, pinned off macOS
        if (!OperatingSystem.IsMacOS())
        {
            Check("cwd: default = the script's own directory",
                StartLine.EffectiveCwd(byName["defaultcwd"]) == "C:\\x\\dir",
                StartLine.EffectiveCwd(byName["defaultcwd"]) ?? "(null)");
        }
        else Check("cwd: default = the script's own directory: skipped on macOS", true);

        // 三级探测
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var on = Probes.CheckPort(port).GetAwaiter().GetResult();
        Check("port probe: listening -> true", on);
        listener.Stop();
        Thread.Sleep(120);
        var off = Probes.CheckPort(port).GetAwaiter().GetResult();
        Check("port probe: stopped listening -> false", !off);

        // Process / cmdline probes (tasklist / PowerShell CIM, Windows tools; skipped on
        // macOS, whose ps probes run live in the "mac platform" section below).
        if (OperatingSystem.IsWindows())
        {
            var peOn = Probes.CheckProcess("explorer.exe").GetAwaiter().GetResult();
            Check("process probe: explorer.exe -> true", peOn == true, peOn?.ToString() ?? "null");
            var peOff = Probes.CheckProcess("zz-no-such-proc-xyz.exe").GetAwaiter().GetResult();
            Check("process probe: missing name -> false", peOff == false, peOff?.ToString() ?? "null");

            // The probe answers a timeout with null: unknown, not wrong. On a fresh machine the
            // first PowerShell starts can outrun its 8 second budget — two in a row did on a clean
            // CI runner — so an unknown answer is asked again, up to five times, before the check
            // is judged. What is asserted is the match, not which start warmed the shell up.
            static bool? CmdlineProbe(string name, string marker)
            {
                bool? answer = null;
                for (var attempt = 0; answer is null && attempt < 5; attempt++)
                    answer = Probes.CheckCmdline(name, marker).GetAwaiter().GetResult();
                return answer;
            }

            var cmOn = CmdlineProbe("explorer.exe", "explorer");
            Check("cmdline probe: explorer.exe *explorer* -> true", cmOn == true, cmOn?.ToString() ?? "null");
            var cmOff = CmdlineProbe("explorer.exe", "zzqx-nope-913");
            Check("cmdline probe: junk marker -> false", cmOff == false, cmOff?.ToString() ?? "null");
        }
        else
        {
            foreach (var n in new[] { "process probe: explorer.exe -> true", "process probe: missing name -> false",
                                      "cmdline probe: explorer.exe *explorer* -> true", "cmdline probe: junk marker -> false" })
                Check($"{n} skipped (non-Windows)", true);
        }

        // 设置持久化
        var tmpDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-{Guid.NewGuid():N}");
        try
        {
            var svc = new SettingsService(Path.Combine(tmpDir, "settings.json"));
            svc.Load();
            Check("settings: missing file -> defaults (5s/system/1.0/null)",
                svc.Settings.ProbeIntervalSeconds == 5 && svc.Settings.Theme == "system"
                && svc.Settings.UiScale == 1.0 && svc.Settings.ConfigPath is null,
                $"{svc.Settings.ProbeIntervalSeconds}/{svc.Settings.Theme}/{svc.Settings.UiScale}/{svc.Settings.ConfigPath ?? "null"}");
            svc.Settings.ProbeIntervalSeconds = 7;
            svc.Settings.Theme = "dark";
            svc.Settings.UiScale = 1.25;
            svc.Settings.ConfigPath = "C:/x/launchers.toml";
            svc.Save();
            var svc2 = new SettingsService(Path.Combine(tmpDir, "settings.json"));
            svc2.Load();
            Check("settings: save/reload keeps all four keys",
                svc2.Settings.ProbeIntervalSeconds == 7 && svc2.Settings.Theme == "dark"
                && svc2.Settings.UiScale == 1.25 && svc2.Settings.ConfigPath == "C:/x/launchers.toml",
                $"{svc2.Settings.ProbeIntervalSeconds}/{svc2.Settings.Theme}/{svc2.Settings.UiScale}/{svc2.Settings.ConfigPath ?? "null"}");
            File.WriteAllText(Path.Combine(tmpDir, "settings.json"),
                """{"probeIntervalSeconds":9,"theme":"light","uiScale":1.5,"futureField":true}""");
            var svc3 = new SettingsService(Path.Combine(tmpDir, "settings.json"));
            svc3.Load();
            Check("settings: unknown fields ignored, known fields kept",
                svc3.Settings.ProbeIntervalSeconds == 9 && svc3.Settings.Theme == "light" && svc3.Settings.UiScale == 1.5,
                $"{svc3.Settings.ProbeIntervalSeconds}/{svc3.Settings.Theme}/{svc3.Settings.UiScale}");
        }
        catch (Exception e) { Check("settings: persistence round-trip", false, e.Message); }
        finally { try { Directory.Delete(tmpDir, true); } catch { } }

        // 界面缩放档位守卫(AppSettings.NormalizeScale):合法档位保留,
        // 手写 settings.json 的异常值回 1.0,不放大到不可用
        Check("settings: scale guard keeps 1.0/1.25/1.5",
            AppSettings.NormalizeScale(1.0) == 1.0 && AppSettings.NormalizeScale(1.25) == 1.25
            && AppSettings.NormalizeScale(1.5) == 1.5);
        Check("settings: scale guard resets 0.9/99/NaN to 1.0",
            AppSettings.NormalizeScale(0.9) == 1.0 && AppSettings.NormalizeScale(99) == 1.0
            && AppSettings.NormalizeScale(double.NaN) == 1.0);

        // 置顶持久化(~/.launcher-board/pins.json)
        var pinsDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-pins-{Guid.NewGuid():N}");
        try
        {
            var pins = new PinStore(Path.Combine(pinsDir, "pins.json"));
            pins.Load();
            Check("pins: missing file -> empty list", pins.OrderedPinned(["a", "b"]).Count == 0);
            pins.Toggle("b");
            pins.Toggle("a"); // 头插 → [a, b]:后 pin 的在前
            Check("pins: newest pin goes first", pins.OrderedPinned(["a", "b"]).SequenceEqual(["a", "b"]),
                string.Join(",", pins.OrderedPinned(["a", "b"])));
            Check("pins: IsPinned", pins.IsPinned("a") && pins.IsPinned("b") && !pins.IsPinned("c"));
            pins.Toggle("b"); // 重 pin = 取消再置顶移到头部 → [b, a](免拖拽重排手势)
            pins.Toggle("b");
            Check("pins: re-pin moves to front", pins.OrderedPinned(["a", "b"]).SequenceEqual(["b", "a"]),
                string.Join(",", pins.OrderedPinned(["a", "b"])));
            var pins2 = new PinStore(Path.Combine(pinsDir, "pins.json"));
            pins2.Load();
            Check("pins: save/reload keeps order", pins2.OrderedPinned(["a", "b"]).SequenceEqual(["b", "a"]),
                string.Join(",", pins2.OrderedPinned(["a", "b"])));
            // Existence boundary: OrderedPinned's input is the FULL manifest id set
            // (unpinned ids are fine, only off-manifest ids prune). A no-orphan read
            // must not rewrite the file - view filtering can never produce a write.
            var pinsText = File.ReadAllText(Path.Combine(pinsDir, "pins.json"));
            Check("pins: full-set input, no orphan -> no rewrite",
                pins2.OrderedPinned(["a", "b", "x"]).SequenceEqual(["b", "a"])
                && File.ReadAllText(Path.Combine(pinsDir, "pins.json")) == pinsText);
            Check("pins: orphan ids pruned and saved", pins2.OrderedPinned(["a", "c"]).SequenceEqual(["a"]),
                string.Join(",", pins2.OrderedPinned(["a", "c"])));
            var pins3 = new PinStore(Path.Combine(pinsDir, "pins.json"));
            pins3.Load();
            Check("pins: pruning persisted", pins3.OrderedPinned(["a", "c"]).Count == 1 && !pins3.IsPinned("b"));
            File.WriteAllText(Path.Combine(pinsDir, "pins.json"), "{not json");
            pins3.Load();
            Check("pins: corrupt file -> empty list", pins3.OrderedPinned(["a", "c"]).Count == 0);
            pins3.Toggle("a");
            var pins4 = new PinStore(Path.Combine(pinsDir, "pins.json"));
            pins4.Load();
            Check("pins: next Save self-heals after corruption", pins4.OrderedPinned(["a", "c"]).SequenceEqual(["a"]));
        }
        catch (Exception e) { Check("pins: persistence round-trip", false, e.Message); }
        finally { try { Directory.Delete(pinsDir, true); } catch { } }

        // One-shot yaml -> toml migration (auto, keep .bak)
        var migDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-mig-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(migDir);
            File.WriteAllText(Path.Combine(migDir, "launchers.yaml"), """
                # legacy yaml with comments (must survive only in .bak)
                settings:
                  python: 'py'
                groups:
                  - name: g
                    items:
                      - name: a
                        file: C:/x/a.cmd
                        status: { port: 8080 }
                      - name: b
                        run: node
                        args: ['x.js']
                      - name: off
                        file: C:/x/off.cmd
                        enabled: false
                """);
            ConfigLocator.MigrateLegacyYaml(migDir);
            var migToml = Path.Combine(migDir, "launchers.toml");
            Check("migration: yaml-only site converts to toml, original kept as .bak",
                File.Exists(migToml) && File.Exists(Path.Combine(migDir, "launchers.yaml.bak"))
                && !File.Exists(Path.Combine(migDir, "launchers.yaml")));
            var migText = File.ReadAllText(migToml);
            Check("migration: status entry lands house-shaped, computed isValid never written",
                migText.Contains("port = 8080") && !migText.Contains("isValid"),
                !migText.Contains("port = 8080") ? "port line missing" : "isValid leaked");
            var (_, migItems, migErrors) = new ConfigStore(migToml).Get();
            Check("migration: converted toml parses for real, 3 entries, zero errors",
                migItems.Count == 3 && migErrors.Count == 0 && migItems.Any(i => !i.Enabled),
                $"entries {migItems.Count}; errors {string.Join(" | ", migErrors.Select(e => e.Describe()))}");
            var stamp = File.GetLastWriteTimeUtc(migToml);
            File.WriteAllText(Path.Combine(migDir, "launchers.yaml"), "broken: [");
            ConfigLocator.MigrateLegacyYaml(migDir);
            Check("migration: existing toml not reconverted (idempotent)", File.GetLastWriteTimeUtc(migToml) == stamp);
            File.Delete(migToml);
            ConfigLocator.MigrateLegacyYaml(migDir);
            Check("migration: broken yaml skipped silently (no toml, yaml stays)",
                !File.Exists(migToml) && File.Exists(Path.Combine(migDir, "launchers.yaml")));
        }
        catch (Exception e) { Check("migration: round-trip", false, e.Message); }
        finally { try { Directory.Delete(migDir, true); } catch { } }

        // SetPath 热换(设置页)
        var store2 = new ConfigStore(cfgPath);
        store2.Get();
        store2.SetPath(Path.Combine(Path.GetTempPath(), "launcher-board-verify-no-such.toml"));
        var (_, gone, goneErrs) = store2.Get();
        Check("SetPath: switching to a missing path clears the old manifest", gone.Count == 0, $"items={gone.Count}");
        Check("SetPath: a missing manifest reports ManifestNotFound with the path, not a parse failure",
            goneErrs.Count == 1 && goneErrs[0].Code == FailureCode.ManifestNotFound && goneErrs[0].Detail == store2.Path,
            string.Join(" | ", goneErrs.Select(e => e.Describe())));
        store2.SetPath(cfgPath);
        var (_, back, _) = store2.Get();
        Check("SetPath: switching back reloads", back.Count == 14, $"items={back.Count}");

        // A missing manifest is not a parse failure. A fresh home on the Mac showed
        // "Parse failed, keeping the last good snapshot: Could not find a part of the
        // path ..." - a fault sentence where the reader needs "create the file here".
        // The path is the whole story, so it is its own code with the path in Detail;
        // the snapshot semantics stay the same as for a broken file.
        var mnDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(mnDir);
        try
        {
            // Fresh home: the home directory itself does not exist yet
            var mnFreshPath = Path.Combine(mnDir, "no-such-home", "launchers.toml");
            var (_, mnFreshItems, mnFreshErrs) = new ConfigStore(mnFreshPath).Get();
            Check("missing manifest: a fresh store is empty and reports ManifestNotFound with the path",
                mnFreshItems.Count == 0 && mnFreshErrs.Count == 1
                && mnFreshErrs[0].Code == FailureCode.ManifestNotFound && mnFreshErrs[0].Detail == mnFreshPath,
                $"{mnFreshItems.Count} items; {string.Join(" | ", mnFreshErrs.Select(e => e.Describe()))}");

            // Running store: the file is moved away under it
            var mnPath = Path.Combine(mnDir, "launchers.toml");
            File.WriteAllText(mnPath, "[[groups]]\nname = \"web\"\n  [[groups.items]]\n  name = \"one\"\n  run = \"true\"\n");
            var mnStore = new ConfigStore(mnPath);
            var (_, mnLoaded, mnLoadedErrs) = mnStore.Get();
            File.Delete(mnPath);
            var (_, mnKept, mnKeptErrs) = mnStore.Get();
            Check("missing manifest: a file removed under a running store keeps the last good snapshot and reports ManifestNotFound",
                mnLoaded.Count == 1 && mnLoadedErrs.Count == 0 && mnKept.Count == 1
                && mnKeptErrs.Count == 1 && mnKeptErrs[0].Code == FailureCode.ManifestNotFound && mnKeptErrs[0].Detail == mnPath,
                $"loaded {mnLoaded.Count} items / {mnLoadedErrs.Count} errors; after delete {mnKept.Count} items; {string.Join(" | ", mnKeptErrs.Select(e => e.Describe()))}");

            // Control: a file that exists but does not parse stays ParseFailed - the two must not collapse
            File.WriteAllText(mnPath, "broken: [");
            var (_, mnStill, mnBrokenErrs) = mnStore.Get();
            Check("missing manifest: a broken file is still ParseFailed with the snapshot kept",
                mnStill.Count == 1 && mnBrokenErrs.Count == 1 && mnBrokenErrs[0].Code == FailureCode.ParseFailed,
                $"{mnStill.Count} items; {string.Join(" | ", mnBrokenErrs.Select(e => e.Describe()))}");

            // CLI edge: list prints the code text on stderr, no data rows, and still exits 0
            File.Delete(mnPath);
            var (mnOut, mnErr, mnRc) = RunCli("list", "--config", mnPath);
            Check("missing manifest: list = exit 0, the not-found line on stderr, no data rows",
                mnRc == 0 && mnErr.Contains("manifest not found at") && mnErr.Contains(mnPath)
                && mnOut.Split('\n').Count(l => l.Contains('\t')) == 0,
                $"rc={mnRc}; out={mnOut.Trim()}; err={mnErr.Trim()}");
        }
        catch (Exception e) { Check("missing manifest: probe exception", false, e.Message); }
        finally { try { Directory.Delete(mnDir, true); } catch { } }

        // 自启 Run 键 round-trip(不动用户真实开启态)
        if (OperatingSystem.IsWindows())
        {
            const string runPath = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Run";
            string? RunValue() => Microsoft.Win32.Registry.GetValue(runPath, "launcher-board", null) as string;
            var win = (IPlatformAdapter)new WindowsPlatform();
            if (!win.AutoStart)
            {
                try
                {
                    win.SetAutoStart(true, []);
                    var val = RunValue();
                    Check("autostart: Run key written, value = quoted exe path",
                        win.AutoStart && val == $"\"{Environment.ProcessPath}\"", val ?? "(null)");
                    Check("autostart: the registered exe reads back as the follow target",
                        win.AutoStartTarget == Environment.ProcessPath, win.AutoStartTarget ?? "(null)");
                    win.SetAutoStart(true, ["--profile", "t"]);
                    var withArgs = RunValue();
                    Check("autostart: Run value carries the registration arguments after the exe",
                        withArgs == $"\"{Environment.ProcessPath}\" --profile t"
                        && win.AutoStartTarget == Environment.ProcessPath,
                        withArgs ?? "(null)");
                    win.SetAutoStart(false, []);
                    Check("autostart: Run key removed again", !win.AutoStart && win.AutoStartTarget is null);
                }
                catch (Exception e) { Check("autostart: Run key round-trip", false, e.Message); }
            }
            else
            {
                Check("autostart: round-trip skipped (currently enabled, real registration untouched)", true);
            }

            // Startup follow against the real registration, read-only by construction: the
            // probe runs only when the registration names a live exe or there is none, and
            // in both cases Follow must leave the value byte-identical. A stale
            // registration (exe gone) is left to the app - following it here would point
            // the user's login item at the self-test host.
            var before = RunValue();
            var named = WindowsPlatform.ExeOf(before);
            if (before is null || (named is not null && File.Exists(named)))
            {
                try
                {
                    Autostart.Follow(win, "dev");
                    var after = RunValue();
                    Check("autostart: startup follow leaves a registration that names a live exe (or none at all) untouched",
                        before == after, $"{before ?? "(none)"} -> {after ?? "(none)"}");
                }
                catch (Exception e) { Check("autostart: startup follow probe", false, e.Message); }
            }
            else
            {
                Check("autostart: startup follow probe skipped (registration names a missing exe)", true);
            }

            Check("autostart: Run value = quoted exe, then the arguments",
                WindowsPlatform.Command(@"C:\app\launcher-board.exe", []) == "\"C:\\app\\launcher-board.exe\""
                && WindowsPlatform.Command(@"C:\app\launcher-board.exe", ["--profile", "dev"])
                    == "\"C:\\app\\launcher-board.exe\" --profile dev");
            Check("autostart: the exe reads back out of a Run value (quoted, bare, empty)",
                WindowsPlatform.ExeOf("\"C:\\app dir\\launcher-board.exe\" --profile dev") == @"C:\app dir\launcher-board.exe"
                && WindowsPlatform.ExeOf(@"C:\app\launcher-board.exe") == @"C:\app\launcher-board.exe"
                && WindowsPlatform.ExeOf("  ") is null
                && WindowsPlatform.ExeOf(null) is null);
        }

        // The policy half of the registration use cases (every platform, fake adapter): the
        // argument derivation, the follow predicate, and which path the switch and the follow take
        Check("autostart: registration arguments = the profile switch, none without a profile",
            Autostart.ArgumentsFor(null).Length == 0
            && Autostart.ArgumentsFor("dev").SequenceEqual(new[] { "--profile", "dev" }));
        Check("autostart: follows only when the registered exe is gone",
            !Autostart.ShouldFollow(targetLive: true) && Autostart.ShouldFollow(targetLive: false));
        var autoFake = new AutostartProbePlatform();
        Autostart.Set(autoFake, true, "dev");
        Check("autostart: the switch registers the exe with the profile's arguments",
            autoFake.Calls.Count == 1 && autoFake.Calls[0] == (true, "--profile dev"), Describe(autoFake));
        autoFake.Calls.Clear();
        Autostart.Set(autoFake, false, null);
        Check("autostart: the switch removes the item, without arguments",
            autoFake.Calls.Count == 1 && autoFake.Calls[0] == (false, ""), Describe(autoFake));
        autoFake.Calls.Clear();
        autoFake.Registered = false;                 // nothing registered
        Autostart.Follow(autoFake, "dev");
        autoFake.Registered = true;
        autoFake.Target = Environment.ProcessPath;   // a registration that still names a live copy
        Autostart.Follow(autoFake, "dev");
        autoFake.Target = null;                      // a registration that cannot be read
        Autostart.Follow(autoFake, "dev");
        Check("autostart: follow re-registers an unreadable item only - never a live one, never when nothing is registered",
            autoFake.Calls.Count == 1 && autoFake.Calls[0] == (true, "--profile dev"), Describe(autoFake));
        autoFake.Calls.Clear();
        autoFake.Target = Path.Combine(Path.GetTempPath(), "launcher-board-verify-gone-" + Guid.NewGuid().ToString("N") + ".exe");
        Autostart.Follow(autoFake, null);
        Check("autostart: follow re-registers an item whose exe is gone, without arguments when no profile is in play",
            autoFake.Calls.Count == 1 && autoFake.Calls[0] == (true, ""), Describe(autoFake));

        static string Describe(AutostartProbePlatform p) =>
            string.Join(" | ", p.Calls.Select(c => $"{c.Enabled} [{c.Arguments}]"));

        // 档位派生(--profile dev/release 并存)
        Check("profile: no-profile mutex/event names = legacy literals (release build unchanged)",
            AppConfig.MutexNameFor(null) == @"Local\launcher-board.tray" &&
            AppConfig.ShowEventNameFor(null) == @"Local\launcher-board.show");
        Check("profile: dev mutex/event names carry the .dev suffix",
            AppConfig.MutexNameFor("dev") == @"Local\launcher-board.tray.dev" &&
            AppConfig.ShowEventNameFor("dev") == @"Local\launcher-board.show.dev");
        Check("profile: cross-profile names differ (dev != rel)",
            AppConfig.MutexNameFor("dev") != AppConfig.MutexNameFor("rel") &&
            AppConfig.ShowEventNameFor("dev") != AppConfig.ShowEventNameFor("rel"));
        Check("profile: home follows profile (.launcher-board / .launcher-board-dev)",
            ConfigLocator.HomeDirFor(null).EndsWith(".launcher-board", StringComparison.Ordinal) &&
            ConfigLocator.HomeDirFor("dev").EndsWith(".launcher-board-dev", StringComparison.Ordinal),
            $"{ConfigLocator.HomeDirFor(null)} | {ConfigLocator.HomeDirFor("dev")}");
        Check("profile: manifest resolution honors the profile parameter (headless CLI seam)",
            ConfigLocator.Resolve(null, "dev").EndsWith(
                ".launcher-board-dev" + Path.DirectorySeparatorChar + "launchers.toml", StringComparison.Ordinal) &&
            ConfigLocator.Resolve(null).EndsWith(
                ".launcher-board" + Path.DirectorySeparatorChar + "launchers.toml", StringComparison.Ordinal),
            $"{ConfigLocator.Resolve(null, "dev")} | {ConfigLocator.Resolve(null)}");

        // dev 种子清单可装载(生成器落临时目录,ConfigStore 真解析防种子烂掉)
        try
        {
            var seedDir = Path.Combine(Path.GetTempPath(), "launcher-board-verify-seed-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(seedDir);
            try
            {
                var seedManifest = Path.Combine(seedDir, "launchers.toml");
                File.WriteAllText(seedManifest, DevSeed.Manifest(Path.Combine(seedDir, "seed-scripts").Replace('\\', '/')));
                var (_, seedItems, seedErrors) = new ConfigStore(seedManifest).Get();
                Check("dev seed: manifest loads with zero validation errors (11 entries, mixed group + two hosted demo groups)",
                    seedItems.Count == 11 && seedErrors.Count == 0,
                    $"entries {seedItems.Count}; errors {string.Join(" | ", seedErrors.Select(e => e.Describe()))}");
                var crash = seedItems.Single(i => i.Alias == "hosted-crash/crash-boom");
                Check("dev seed: crash demo declares the restart policy (window 30 / max 3)",
                    crash.Hosting?.Restart?.Window == 30 && crash.Hosting.Restart.Max == 3,
                    $"{crash.Hosting?.Restart?.Window}/{crash.Hosting?.Restart?.Max}");
                var second = seedItems.Single(i => i.Alias == "hosted-order/order-second");
                var third = seedItems.Single(i => i.Alias == "hosted-order/order-third");
                Check("dev seed: order chain after-refs resolve in-seed with delays",
                    second.Hosting?.After is ["hosted-order/order-first"] && second.Hosting.Delay == 3 &&
                    third.Hosting?.After is ["hosted-order/order-second"] && third.Hosting.Delay == 3,
                    $"{string.Join(",", second.Hosting?.After ?? [])}@{second.Hosting?.Delay} | {string.Join(",", third.Hosting?.After ?? [])}@{third.Hosting?.Delay}");
                var hosted = seedItems.Where(i => i.Hosting is not null).ToList();
                var topo = HostingOrder.Sort(hosted);
                Check("dev seed: hosting order topologically sorts all four hosted entries",
                    topo is not null && topo.Count == 4 &&
                    topo.Select(i => i.Alias).SequenceEqual([
                        "hosted-crash/crash-boom", "hosted-order/order-first",
                        "hosted-order/order-second", "hosted-order/order-third"]),
                    topo is null ? "cycle (null)" : string.Join(" -> ", topo.Select(i => i.Alias)));
            }
            finally { Directory.Delete(seedDir, true); }
        }
        catch (Exception e) { Check("dev seed: acceptance seed probes threw", false, e.Message); }

        // 每卡启动模式覆写:落盘回读双向 + 缺失回 null
        var modesPath = Path.Combine(Path.GetTempPath(), "launcher-board-verify-modes.json");
        try
        {
            var ms = new ModeStore(modesPath);
            ms.Load(); // 缺失文件 → 空
            Check("modes: no override -> null (manifest decides)", ms.Override("g/x") is null);
            ms.SetEmbed("g/x", true);
            ms.SetEmbed("g/y", false);
            var ms2 = new ModeStore(modesPath);
            ms2.Load();
            Check("modes: override save/reload round-trips (true/false both ways)",
                ms2.Override("g/x") == true && ms2.Override("g/y") == false,
                $"{ms2.Override("g/x")?.ToString() ?? "null"}/{ms2.Override("g/y")?.ToString() ?? "null"}");
            Check("modes: unknown id -> null (manifest decides)", ms2.Override("zz/z") is null);
        }
        finally { try { File.Delete(modesPath); } catch { } }

        // Entry identity: the uuid is the identity root, 组名/条目名 the
        // everyday alias. The heal, its idempotence, the re-mint law, rename stability,
        // the resolver, the sidecar rekeys, and the CLI's dual addressing all pin here.
        var idDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-identity-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(idDir);
            var idManifest = Path.Combine(idDir, "launchers.toml");
            File.WriteAllText(idManifest, string.Join("\r\n", new[]
            {
                "# identity probe fixture - comments must survive the heal",
                "[[groups]]",
                "name = \"web\"",
                "",
                "  [[groups.items]]",
                "  name = \"api\"   # inline comment after the name",
                "  run = \"node api.js\"",
                "",
                "  [[groups.items]]",
                "  name = \"front\"",
                "  run = \"node front.js\"",
                "  hosting = { after = ['web/api'] }", // legacy alias ref: heals to the uuid
            }));
            var idStore = new ConfigStore(idManifest, healIds: true);
            var (_, idItems1, idErrs1) = idStore.Get();
            Check("identity: mint on load heals the manifest (one uuid kv per entry, comments kept)",
                idErrs1.Count == 0 && idItems1.Count == 2
                && idItems1.All(i => Guid.TryParseExact(i.Id, "D", out _))
                && Regex.Matches(File.ReadAllText(idManifest), @"(?m)^\s*id = """).Count == 2
                && File.ReadAllText(idManifest).Contains("# inline comment after the name"),
                $"errs={idErrs1.Count}; items={idItems1.Count}");
            var uuids1 = idItems1.ToDictionary(i => i.Alias, i => i.Id, StringComparer.Ordinal);
            var afterPattern = "after = \\[\"" + Regex.Escape(uuids1["web/api"]) + "\"\\]";
            Check("identity: legacy alias after-ref heals to the uuid on disk",
                Regex.IsMatch(File.ReadAllText(idManifest), afterPattern),
                File.ReadAllText(idManifest).Split('\n').First(l => l.Contains("after =")).Trim());

            var healedText = File.ReadAllText(idManifest);
            var healedMtime = File.GetLastWriteTimeUtc(idManifest);
            idStore.Refresh(force: true); // forced re-read: the heal must find nothing left to do
            var (_, idItems3, _) = idStore.Get();
            Check("identity: heal is idempotent (no rewrite when ids are complete)",
                File.ReadAllText(idManifest) == healedText
                && File.GetLastWriteTimeUtc(idManifest) == healedMtime
                && idItems3.Select(i => i.Id).SequenceEqual(idItems1.Select(i => i.Id)),
                "bytes, mtime or ids drifted");

            // Duplicate id (copy-paste incident): the later occurrence re-mints, first stays
            var dupManifest = Path.Combine(idDir, "dup.toml");
            File.WriteAllText(dupManifest, string.Join("\r\n", new[]
            {
                "[[groups]]", "name = \"d\"", "",
                "  [[groups.items]]", "  name = \"a\"", "  id = \"same-id-twice\"", "  run = \"a.exe\"",
                "",
                "  [[groups.items]]", "  name = \"b\"", "  id = \"same-id-twice\"", "  run = \"b.exe\"",
            }));
            var (_, dupItems, dupErrs) = new ConfigStore(dupManifest, healIds: true).Get();
            Check("identity: duplicate id re-minted (copy-paste incident)",
                dupErrs.Count == 0 && dupItems.Count == 2
                && dupItems.First(i => i.Name == "a").Id == "same-id-twice"
                && dupItems.First(i => i.Name == "b").Id != "same-id-twice",
                string.Join("|", dupItems.Select(i => i.Id)));

            // Rename keeps the uuid: the whole point - pins/modes/after/runtime all survive
            ManifestWriter.UpdateItem(idManifest, "web", "front", new ItemPatch(NewName: "front2"));
            var (_, renamedItems, _) = idStore.Get();
            Check("identity: rename keeps the uuid (alias flips, identity rides)",
                renamedItems.First(i => i.Name == "front2").Id == uuids1["web/front"]
                && renamedItems.All(i => i.Alias != "web/front"),
                string.Join("|", renamedItems.Select(i => $"{i.Alias}={i.Id}")));

            var resolved = EntryAddressing.Resolve(idItems3, uuids1["web/api"]);
            Check("identity: resolver accepts uuid and alias, misses unknown forms",
                resolved?.Name == "api"
                && EntryAddressing.Resolve(idItems3, "web/api")?.Name == "api"
                && EntryAddressing.Resolve(idItems3, "web/ghost") is null
                && EntryAddressing.Resolve(idItems3, "noslash") is null
                && EntryAddressing.AddressShaped("noslash") == false
                && EntryAddressing.AddressShaped(uuids1["web/api"]),
                $"{resolved?.Name ?? "miss"}");

            // Sidecar rekeys: pins keep their order through the alias->uuid swap, modes
            // take their one-time orphan sweep in the same landing
            var pinsPath2 = Path.Combine(idDir, "pins.json");
            var pins = new PinStore(pinsPath2);
            pins.Load();
            pins.Toggle("web/front");           // legacy alias form, listed second
            pins.Toggle(uuids1["web/api"]);     // already the uuid form (re-pinned post-upgrade shape)
            pins.Rekey(new Dictionary<string, string> { ["web/front"] = uuids1["web/front"] });
            var pins2 = new PinStore(pinsPath2);
            pins2.Load();
            Check("identity: pins rekey maps aliases to uuids, order kept, dup-form collapses",
                pins2.OrderedPinned([uuids1["web/api"], uuids1["web/front"]])
                    .SequenceEqual([uuids1["web/api"], uuids1["web/front"]]),
                string.Join("|", pins2.OrderedPinned([uuids1["web/api"], uuids1["web/front"]])));
            var modesPath2 = Path.Combine(idDir, "modes.json");
            var modes = new ModeStore(modesPath2);
            modes.Load();
            modes.SetEmbed("web/front", true);      // legacy alias form
            modes.SetEmbed("d/ghost", false);       // orphan: neither alias nor live uuid
            modes.Rekey(new Dictionary<string, string> { ["web/front"] = uuids1["web/front"] },
                [uuids1["web/api"], uuids1["web/front"]]);
            var modes2 = new ModeStore(modesPath2);
            modes2.Load();
            Check("identity: mode store rekey maps aliases and sweeps orphans in one landing",
                modes2.Override(uuids1["web/front"]) == true
                && modes2.Override("d/ghost") is null
                && modes2.Override(uuids1["web/api"]) is null,
                $"{modes2.Override(uuids1["web/front"])}/{modes2.Override("d/ghost")?.ToString() ?? "null"}");

            // CLI face: list prints uuid + alias columns (uuid first, the canonical form);
            // edit accepts the raw uuid form directly
            var cliIdHome = Path.Combine(idDir, "home");
            var (idListOut, _, idListRc) = RunCli("list", "--config", idManifest, "--home", cliIdHome);
            Check("identity: CLI list prints uuid + alias columns (uuid first)",
                idListRc == 0
                && idListOut.Contains($"{uuids1["web/api"]}\tweb/api\ton\t")
                && idListOut.Contains($"{uuids1["web/front"]}\tweb/front2\ton\t"),
                idListOut.Replace("\t", "<TAB>"));
            var (_, idEditErr, idEditRc) = RunCli("edit", uuids1["web/api"], "--desc", "By uuid.",
                "--config", idManifest, "--home", cliIdHome);
            Check("identity: CLI edit by raw uuid resolves",
                idEditRc == 0 && new ConfigStore(idManifest).Get().Items
                    .First(i => i.Alias == "web/api").Desc == "By uuid.",
                $"rc={idEditRc}; {idEditErr.Trim()}");
        }
        catch (Exception e) { Check("identity: probe exception", false, e.Message); }
        finally { try { Directory.Delete(idDir, true); } catch { } }

        // 内嵌:解析 + 命令行形 + 状态覆写跨轮询存活(探测跳过)
        Check("embed: manifest embed:true parses into FlatItem", byName["embeditem"].Embed);
        // Describe dispatches to the mac table on macOS; the Windows shape is pinned off macOS
        if (!OperatingSystem.IsMacOS())
        {
            Check("embed: command line = pure mapping result (no cmd /c start shell, child handle is the real thing)",
                StartLine.Describe(byName["embeditem"], settings) == "powershell -NoProfile -Command \"embed tick\"",
                StartLine.Describe(byName["embeditem"], settings));
        }
        else Check("embed: command line = pure mapping result: skipped on macOS", true);
        if (OperatingSystem.IsWindows())
        {
            // Same store instance as the service polls: ids minted in memory are
            // instance-local until the heal persists them, so the id key
            // must come from the very snapshot the poller re-reads
            var embedStore = new ConfigStore(cfgPath);
            var embedStatus = new StatusService(embedStore, new WindowsPlatform());
            var embedId = embedStore.Get().Items.First(i => i.Name == "embeditem").Id;
            embedStatus.SetEmbedState(embedId, new ItemStatus(true, new StatusNote(StatusNoteCode.EmbedRunning)));
            try { embedStatus.ProbeNowAsync().GetAwaiter().GetResult(); }
            catch { /* 单轮失败不断言失败——覆写存活才是本断言的靶心 */ }
            var after = embedStatus.Snapshot.GetValueOrDefault(embedId);
            Check("embed: state overwrite survives polling (embed entries skip probing)",
                after?.Running == true && after?.Note.Code == StatusNoteCode.EmbedRunning,
                $"{after?.Running?.ToString() ?? "null"}/{after?.Note?.Describe() ?? "(none)"}");
        }

        // "running" semantic predicate (green-light contract, settled 2026-11-12): full
        // classification sweep over every (Running, Code) shape the producers emit. The
        // exhaustiveness check forces a new StatusNoteCode to gain a row here, so the
        // table and the predicate can never drift apart silently.
        var runningTable = new (ItemStatus St, bool Expect, string Label)[]
        {
            (new ItemStatus(true,  new StatusNote(StatusNoteCode.PortUp)),          true,  "port up"),
            (new ItemStatus(false, new StatusNote(StatusNoteCode.PortDown)),        false, "port down"),
            (new ItemStatus(true,  new StatusNote(StatusNoteCode.ProcessUp)),       true,  "process up"),
            (new ItemStatus(false, new StatusNote(StatusNoteCode.ProcessDown)),     false, "process down"),
            (new ItemStatus(true,  new StatusNote(StatusNoteCode.CmdlineUp)),       true,  "cmdline up"),
            (new ItemStatus(false, new StatusNote(StatusNoteCode.CmdlineDown)),     false, "cmdline down"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.NotConfigured)),   false, "not configured"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.TasklistFailed)),  false, "tasklist failed (unknown, never running)"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.CimFailed)),       false, "cim failed (unknown, never running)"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.ProbeError)),      false, "probe error (unknown, never running)"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.Starting)),        false, "embed starting"),
            (new ItemStatus(true,  new StatusNote(StatusNoteCode.EmbedRunning)),    true,  "embed running"),
            (new ItemStatus(false, new StatusNote(StatusNoteCode.Exited)),          false, "exited"),
            (new ItemStatus(false, new StatusNote(StatusNoteCode.Stopped)),         false, "stopped"),
            (new ItemStatus(false, new StatusNote(StatusNoteCode.StartFailed)),     false, "start failed"),
            (new ItemStatus(true,  new StatusNote(StatusNoteCode.HostRunning)),     true,  "host running"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.HostRestarting)),  true,  "host restarting (inside the window)"),
            (new ItemStatus(false, new StatusNote(StatusNoteCode.GaveUp)),          false, "gave up"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.JobAssignFailed)), false, "job assign failed (transient event shape)"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.EmbedUnsupported)),   false, "embed unsupported on this platform (unknown, never running)"),
            (new ItemStatus(null,  new StatusNote(StatusNoteCode.HostingUnsupported)), false, "hosting unsupported on this platform (unknown, never running)"),
        };
        foreach (var (st, expect, label) in runningTable)
            Check($"running predicate: {label} -> {expect}", st.IsRunning == expect, st.Note.Describe());
        Check("running predicate: table covers every StatusNoteCode",
            runningTable.Select(t => t.St.Note.Code).ToHashSet().SetEquals(Enum.GetValues<StatusNoteCode>()));

        // 内嵌适配器 per-mode 表:内嵌 = 裸 CreateProcess 面,与外开 Describe 分嘴
        FlatItem Emb(string? file = null, string? run = null, string[]? args = null, string? cwd = null) =>
            new() { Id = "v/emb", Group = "v", Name = "emb", File = file, Run = run, Args = args, Cwd = cwd };
        // The embed table is the Windows mouth (macOS refuses the embedded terminal and
        // Describe dispatches to its own table there), so it is pinned off macOS
        if (!OperatingSystem.IsMacOS())
        {
            Check("embed table: exe passes through", StartLine.DescribeEmbed(Emb(file: "C:/x/a.exe"), settings).Line == "C:\\x\\a.exe",
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.exe"), settings).Line);
            Check("embed table: bat taken directly (implicit cmd routing, same shape as external)",
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.bat"), settings).Line == "C:\\x\\a.bat",
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.bat"), settings).Line);
            Check("embed table: py interpreter routing", StartLine.DescribeEmbed(Emb(file: "C:/x/a.py"), settings).Line == "py C:\\x\\a.py",
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.py"), settings).Line);
            Check("embed table: ps1 interpreter routing",
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.ps1"), settings).Line == "powershell -NoProfile -ExecutionPolicy Bypass -File C:\\x\\a.ps1",
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.ps1"), settings).Line);
            Check("embed table: mjs interpreter routing", StartLine.DescribeEmbed(Emb(file: "C:/x/a.mjs"), settings).Line == "node C:\\x\\a.mjs",
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.mjs"), settings).Line);
            Check("embed table: run: escape hatch matches external shape",
                StartLine.DescribeEmbed(byName["runitem"], settings).Line == StartLine.Describe(byName["runitem"], settings));
            // spaced-prog regression: the child receives the raw lpCommandLine;
            // MSYS children self-heal argv[0], non-MSYS CRT children split the first token at the
            // space - the two-mouth law quotes the first segment regardless
            Check("embed table: run entry with spaced prog quotes the first segment",
                StartLine.DescribeEmbed(Emb(run: "C:/Program Files/Git/usr/bin/bash.exe", args: new[] { "-lc", "echo hi" }), settings).Line
                    == "\"C:/Program Files/Git/usr/bin/bash.exe\" -lc \"echo hi\"",
                StartLine.DescribeEmbed(Emb(run: "C:/Program Files/Git/usr/bin/bash.exe", args: new[] { "-lc", "echo hi" }), settings).Line);
            Check("embed table: file entry with spaced exe path quotes itself",
                StartLine.DescribeEmbed(Emb(file: "C:/Program Files/App/tool.exe"), settings).Line == "\"C:\\Program Files\\App\\tool.exe\"",
                StartLine.DescribeEmbed(Emb(file: "C:/Program Files/App/tool.exe"), settings).Line);
            try
            {
                StartLine.DescribeEmbed(Emb(file: "C:/x/a.rdp"), settings);
                Check("embed table: document refused explicitly (.rdp)", false, "no throw");
            }
            catch (NotSupportedException e) { Check("embed table: document refused explicitly (.rdp)", e.Message.Contains("embedding unsupported"), e.Message); }
        }
        else Check("embed table: Windows mouth skipped on macOS", true);

        // .lnk 解析 round-trip:WScript.Shell 合成快捷方式 → DescribeEmbed 解析回真身
        var lnkDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-lnk-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
        {
            try
            {
            Directory.CreateDirectory(lnkDir);
            MakeLink(Path.Combine(lnkDir, "app.lnk"), "C:\\Program Files\\Some App\\tool.exe", "\"C:\\x\\a.mjs\" --flag", lnkDir);
            var app = StartLine.DescribeEmbed(Emb(file: Path.Combine(lnkDir, "app.lnk")), settings);
            Check("embed table: lnk resolves to the real command line (spaced target quoted + raw args)",
                app.Line == "\"C:\\Program Files\\Some App\\tool.exe\" \"C:\\x\\a.mjs\" --flag",
                app.Line);
            Check("embed table: lnk cwd takes the shortcut's own WorkingDirectory", app.Cwd == lnkDir, app.Cwd ?? "(null)");
            // spaced target whose Route keeps args (interpreter routing) - the branch the L113 lesson
            // originally missed: bare prog with routed args under a spaced python setting
            MakeLink(Path.Combine(lnkDir, "py.lnk"), "C:\\Program Files\\Some App\\tool.py", "--flag", lnkDir);
            var spacedPy = new Settings { Python = "C:\\Program Files\\Python312\\python.exe" };
            Check("embed table: lnk spaced target with routed args quotes the first segment",
                StartLine.DescribeEmbed(Emb(file: Path.Combine(lnkDir, "py.lnk")), spacedPy).Line
                    == "\"C:\\Program Files\\Python312\\python.exe\" \"C:\\Program Files\\Some App\\tool.py\" --flag",
                StartLine.DescribeEmbed(Emb(file: Path.Combine(lnkDir, "py.lnk")), spacedPy).Line);
            MakeLink(Path.Combine(lnkDir, "nest.lnk"), Path.Combine(lnkDir, "app.lnk"), "", lnkDir);
            Check("embed table: nested shortcut recurses to the real target",
                StartLine.DescribeEmbed(Emb(file: Path.Combine(lnkDir, "nest.lnk")), settings).Line
                    == "\"C:\\Program Files\\Some App\\tool.exe\" \"C:\\x\\a.mjs\" --flag",
                StartLine.DescribeEmbed(Emb(file: Path.Combine(lnkDir, "nest.lnk")), settings).Line);
            MakeLink(Path.Combine(lnkDir, "doc.lnk"), "C:\\x\\liku.rdp", "", "");
            try
            {
                StartLine.DescribeEmbed(Emb(file: Path.Combine(lnkDir, "doc.lnk")), settings);
                Check("embed table: lnk pointing at a document refused explicitly", false, "no throw");
            }
            catch (NotSupportedException e) { Check("embed table: lnk pointing at a document refused explicitly", e.Message.Contains("embedding unsupported"), e.Message); }
        }
        catch (Exception e) { Check("embed table: lnk resolution round-trip", false, e.Message); }
        finally { try { Directory.Delete(lnkDir, true); } catch { } }
        }

        // ManifestWriter + registration commit: the write seam is the
        // only path that may mutate launchers.toml. Probes pin byte-exact products on a
        // hand-written CRLF manifest (comments/inline comments/blank lines/empty group),
        // the atomic-landing semantics, and the registrar's copy/rollback contract.
        var wDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-writer-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(wDir);
            var wManifest = Path.Combine(wDir, "launchers.toml");
            var orig = string.Join("\r\n", new[]
            {
                "# Hand-written header comment - must survive byte-for-byte.",
                "[settings]",
                "python = 'py'   # inline comment",
                "",
                "[[groups]]",
                "name = \"web\"",
                "",
                "  [[groups.items]]",
                "  name = \"dashboard\"   # inline comment after value",
                "  desc = \"Local web dashboard.\"",
                "  file = 'C:\\Users\\user\\Desktop\\start-dashboard.cmd'",
                "  status = { port = 8080 }",
                "",
                "  [[groups.items]]",
                "  name = \"tunnel\"",
                "  file = 'C:\\Users\\user\\Desktop\\start-tunnel.cmd'",
                "",
                "[[groups]]",
                "name = \"empty\"",
                "",
                "[[groups]]",
                "name = \"misc\"",
                "",
                "  [[groups.items]]",
                "  name = \"cli helper\"",
                "  run = \"npx\"",
                "  args = ['example-cli-helper']", // no trailing newline on purpose (discipline 1)
            });
            var origLines = orig.Split("\r\n");
            File.WriteAllText(wManifest, orig);
            var tunnelFileIdx = Array.IndexOf(origLines, "  file = 'C:\\Users\\user\\Desktop\\start-tunnel.cmd'");
            var emptyNameIdx = Array.IndexOf(origLines, "name = \"empty\"");

            // 1. append into an existing group: byte-exact product, model sees the item in that group
            ManifestWriter.AppendItem(wManifest, "web", "shadow copy", "Shadow py script.", @"C:\s\shadow.py");
            var expectedA = Splice(origLines, tunnelFileIdx, new[]
            {
                "", "  [[groups.items]]", "  name = \"shadow copy\"",
                "  desc = \"Shadow py script.\"", "  file = 'C:\\s\\shadow.py'",
            });
            var gotA = StripId(File.ReadAllText(wManifest));
            Check("write seam: append into existing group = byte-exact product (comments/blanks/inline tables kept)",
                gotA == expectedA, FirstDiff(expectedA, gotA));
            var (_, itemsA, errsA) = new ConfigStore(wManifest).Get();
            var shadow = itemsA.FirstOrDefault(i => i.Name == "shadow copy");
            Check("write seam: appended entry bound to target group with correct fields",
                shadow is not null && shadow.Group == "web" && shadow.File == @"C:\s\shadow.py"
                && shadow.Desc == "Shadow py script." && errsA.Count == 0,
                $"group={shadow?.Group ?? "none"}, file={shadow?.File ?? "none"}, errs={errsA.Count}");

            // 2. new group at EOF on a file with NO trailing newline (discipline 1 backfill)
            var beforeB = File.ReadAllText(wManifest);
            var linesB = StripId(beforeB).Split("\r\n"); // id lines stripped - the oracle below compares the id-less shape
            ManifestWriter.AppendItem(wManifest, "tools", "sync", null, @"C:\s\sync.bat");
            var expectedB = string.Join("\r\n", linesB) + "\r\n" + string.Join("\r\n", new[]
            {
                "", "[[groups]]", "name = \"tools\"", "", "  [[groups.items]]",
                "  name = \"sync\"", "  file = 'C:\\s\\sync.bat'",
            }) + "\r\n";
            var gotB = StripId(File.ReadAllText(wManifest));
            Check("write seam: new group lands at EOF (no trailing newline, discipline-1 backfill) = byte-exact product",
                gotB == expectedB, FirstDiff(expectedB, gotB));
            var (_, itemsB, _) = new ConfigStore(wManifest).Get();
            Check("write seam: new-group entry loads and lands in the new group",
                itemsB.Any(i => i.Group == "tools" && i.Name == "sync" && i.File == @"C:\s\sync.bat"));

            // 3. empty group gets its FIRST item - must bind to that group, not the next one
            ManifestWriter.AppendItem(wManifest, "empty", "first of empty", null, @"C:\s\e.bat");
            var (_, itemsC, _) = new ConfigStore(wManifest).Get();
            Check("write seam: first entry of an empty group binds to that group ([[groups.items]] trap)",
                itemsC.FirstOrDefault(i => i.Name == "first of empty") is { } fe && fe.Group == "empty",
                itemsC.FirstOrDefault(i => i.Name == "first of empty")?.Group ?? "entry missing");

            // 4. duplicate entry name: refused, file bytes untouched
            var beforeD = File.ReadAllBytes(wManifest);
            var threwDup = false;
            try { ManifestWriter.AppendItem(wManifest, "web", "dashboard", null, @"C:\s\x.bat"); }
            catch (ManifestWriteException) { threwDup = true; }
            Check("write seam: duplicate name in group refused, file byte-identical",
                threwDup && File.ReadAllBytes(wManifest).SequenceEqual(beforeD));

            // 5. broken manifest: writer refuses, file untouched
            var brokenBytes = "broken: ["u8.ToArray();
            File.WriteAllBytes(wManifest, brokenBytes);
            var threwBroken = false;
            try { ManifestWriter.AppendItem(wManifest, "g", "x", null, @"C:\s\x.py"); }
            catch (ManifestWriteException) { threwBroken = true; }
            Check("write seam: broken TOML refused (hand edits never clobbered), file untouched",
                threwBroken && File.ReadAllBytes(wManifest).SequenceEqual(brokenBytes));

            // 6. fresh file: first entry ever creates a loadable manifest
            var fresh = Path.Combine(wDir, "fresh.toml");
            ManifestWriter.AppendItem(fresh, "solo", "only", null, @"C:\s\only.ps1");
            var expectedF = string.Join("\r\n", new[]
            {
                "[[groups]]", "name = \"solo\"", "", "  [[groups.items]]",
                "  name = \"only\"", "  file = 'C:\\s\\only.ps1'",
            }) + "\r\n";
            Check("write seam: first entry on a missing manifest creates a fresh file, byte-exact",
                StripId(File.ReadAllText(fresh)) == expectedF, FirstDiff(expectedF, StripId(File.ReadAllText(fresh))));
            var (_, itemsF, errsF) = new ConfigStore(fresh).Get();
            Check("write seam: fresh file loads with zero errors",
                itemsF.Count == 1 && itemsF[0].Alias == "solo/only" && errsF.Count == 0);
            Check("write seam: desc key omitted when empty (no empty string written)",
                !File.ReadAllText(fresh).Contains("desc", StringComparison.Ordinal));

            // 7. hot reload comes free: store snapshot predating the write sees the new item
            //    (sleep = human confirm latency, so the two writes land in distinct mtimes)
            var hotPath = Path.Combine(wDir, "hot.toml");
            File.WriteAllText(hotPath, expectedF);
            var hotStore = new ConfigStore(hotPath);
            var (_, before, _) = hotStore.Get();
            Thread.Sleep(30);
            ManifestWriter.AppendItem(hotPath, "solo", "second", "with desc", @"C:\s\second.cmd");
            var (_, after, _) = hotStore.Get();
            Check("write seam: mtime changes after write, ConfigStore hot-reloads for free (zero refresh code)",
                before.Count == 1 && after.Count == 2 && after.Any(i => i.Name == "second"),
                $"{before.Count} -> {after.Count}");

            // 8. atomic landing leaves no temp litter; BOM state is preserved
            Check("write seam: no .tmp litter after landing (atomic swap)", !Directory.EnumerateFiles(wDir, "*.tmp-*").Any());
            var bomPath = Path.Combine(wDir, "bom.toml");
            File.WriteAllText(bomPath, orig, new System.Text.UTF8Encoding(true));
            ManifestWriter.AppendItem(bomPath, "web", "bom entry", null, @"C:\s\b.py");
            var bomBytes = File.ReadAllBytes(bomPath);
            Check("write seam: BOM header preserved from the source file", bomBytes.Length >= 3 && bomBytes[0] == 0xEF && bomBytes[1] == 0xBB && bomBytes[2] == 0xBF);

            // 9. drag gate table (StartLine route SSOT; macOS answers from its own table below)
            if (OperatingSystem.IsMacOS())
            {
                Check("register gate: Windows table skipped on macOS", true);
                Check("register gate: lnk not hostable (platform-neutral half)", !StartLine.CanHostManaged("a.lnk"));
            }
            else
            {
                Check("register gate: scripts/programs/shortcuts accepted",
                    StartLine.IsRegistrable("a.py") && StartLine.IsRegistrable("a.PS1")
                    && StartLine.IsRegistrable("a.mjs") && StartLine.IsRegistrable("a.js")
                    && StartLine.IsRegistrable("a.exe") && StartLine.IsRegistrable("a.bat")
                    && StartLine.IsRegistrable("a.cmd") && StartLine.IsRegistrable("a.lnk"));
                Check("register gate: documents/extensionless refused",
                    !StartLine.IsRegistrable("a.rdp") && !StartLine.IsRegistrable("a.txt")
                    && !StartLine.IsRegistrable("a.docx") && !StartLine.IsRegistrable("noext"));
                Check("register gate: lnk not hostable in v1 (in-place reference only)",
                    !StartLine.CanHostManaged("a.lnk") && StartLine.CanHostManaged("a.py"));
            }

            // 10. registrar: managed happy path (copy + entry with library path)
            var regHome = Path.Combine(wDir, "home");
            var regManifest = Path.Combine(wDir, "reg.toml");
            File.WriteAllText(regManifest, expectedF); // solo/only preexists
            var reg = new ScriptRegistrar(regHome);
            var srcDir = Path.Combine(wDir, "src");
            Directory.CreateDirectory(srcDir);
            var srcPy = Path.Combine(srcDir, "demo.py");
            File.WriteAllText(srcPy, "print('demo')");
            var ok = reg.Register(regManifest, new Registration(srcPy, true, "solo", "demo", "Demo entry."));
            var libPy = Path.Combine(reg.ScriptsDir, "demo.py");
            var (_, regItems, _) = new ConfigStore(regManifest).Get();
            var demo = regItems.FirstOrDefault(i => i.Name == "demo");
            Check("register: managed = copy into home/scripts + manifest references the library path",
                ok.Ok && File.ReadAllText(libPy) == "print('demo')" && demo is not null
                && demo.Group == "solo" && demo.File == libPy && demo.Desc == "Demo entry.",
                $"{ok.Ok}; {(demo?.File ?? "no entry")}");

            // 11. registrar: manifest write refuses -> copy rolled back, zero trace
            var srcBat = Path.Combine(srcDir, "rollback.bat");
            File.WriteAllText(srcBat, "@echo off");
            File.WriteAllBytes(regManifest, "broken: ["u8.ToArray());
            var brokenBefore = File.ReadAllBytes(regManifest);
            var fail = reg.Register(regManifest, new Registration(srcBat, true, "g", "rollback", null));
            Check("register: manifest write failure rolls back the copy (zero trace)",
                !fail.Ok && !File.Exists(Path.Combine(reg.ScriptsDir, "rollback.bat"))
                && File.ReadAllBytes(regManifest).SequenceEqual(brokenBefore),
                fail.Failure?.Describe() ?? "");
            File.WriteAllText(regManifest, expectedF); // restore for the probes below

            // 12. registrar: in-place reference leaves the filesystem untouched
            var ip = reg.Register(regManifest, new Registration(srcBat, false, "g2", "inplace", null));
            var (_, ipItems, _) = new ConfigStore(regManifest).Get();
            Check("register: in-place = no copy, file = original path",
                ip.Ok && ipItems.FirstOrDefault(i => i.Name == "inplace") is { } inplace
                && inplace.File == srcBat,
                ip.Failure?.Describe() ?? "");

            // 13. registrar: same-name library file = refusal, never a clobber
            File.WriteAllText(Path.Combine(reg.ScriptsDir, "clash.bat"), "OLD");
            var clashSrc = Path.Combine(srcDir, "clash.bat");
            File.WriteAllText(clashSrc, "NEW");
            var clash = reg.Register(regManifest, new Registration(clashSrc, true, "g3", "clash", null));
            var (_, clashItems, _) = new ConfigStore(regManifest).Get();
            Check("register: same-name library file refused, existing file never clobbered",
                !clash.Ok && File.ReadAllText(Path.Combine(reg.ScriptsDir, "clash.bat")) == "OLD"
                && !clashItems.Any(i => i.Name == "clash"),
                clash.Failure?.Describe() ?? "");

            // 14. registrar: source already in the library = reference it, no self-copy
            var again = reg.Register(regManifest, new Registration(libPy, true, "solo", "again", null));
            var (_, againItems, _) = new ConfigStore(regManifest).Get();
            Check("register: source already in the library = referenced directly, no self-copy",
                again.Ok && againItems.FirstOrDefault(i => i.Name == "again") is { } ag && ag.File == libPy
                && File.ReadAllText(libPy) == "print('demo')",
                again.Failure?.Describe() ?? "");
        }
        catch (Exception e) { Check("write seam/register: probe exception", false, e.Message); }
        finally { try { Directory.Delete(wDir, true); } catch { } }

        // One-line registration lexer: Win32Argv.Split implements
        // the CommandLineToArgvW rules; the real API is the ORACLE and the corpus below
        // differential-tests every rule corner (backslash/quote runs, quoted program, empty
        // args, unterminated quotes, tabs, glued tokens). The empty line is excluded on
        // purpose: CommandLineToArgvW returns the current exe path for it, while the lexer's
        // contract is "no tokens" (LineRegistrar refuses with CommandLineEmpty before that).
        string[] lexerLines =
        {
            "ssh -N -L 13390:127.0.0.1:63390 admin@host",
            "npx example-cli-helper",
            "notepad",
            "\"C:\\Program Files\\app.exe\" --flag value",
            "\"C:\\Program Files\\app.exe\"",
            "  spaced   out\t tabs  ",
            "a\"b\"c",
            "\"a\"\"b\"",
            "\"a b\" c",
            "arg\\\"quote",
            "\"arg with \\\" inner\"",
            "bs\\\\\"q",
            "bs\\\\ at end",
            "\"trailing bs\\\"",
            "\"trailing bs\\\\\"",
            "\"trailing bs\\\\\\\\\"",
            "\"unterminated quote",
            "tab\tseparated",
            "\"\"",
            "\"\" arg",
            "\"a b\"  \"\"  c",
            "cmd /c dir > out.txt",
            "\"",
            "-L\"1:2\"",
            " \"leading ws quote\"",
            "\t\"lead tab quote\"",
            "\"quoted\"tail",
            "\"x\"\"y\"",
            "\"ab\"cd",
            "\"ab\"cd\"ef\"",
            "\"\"x",
            "abc\"def ghi",
            "\\\\\"q",
            // rest-token corners (prefixed with "x " so they do NOT ride argv[0]'s verbatim scan)
            "x a\"b\"",
            "x a\\\"b",
            "x a\\\\\"b",
            "x a\\\\\\\"b",
            "x a\\\\\\\\\"b",
            "x \"a\"b\"c\"",
            "x \"a\"\"b\"",
            "x \"a\"\"\"b",
            "x \"a\\\"b",
            "x \"a\\\\\"b",
            "x \"a\\\\\\\"b",
            "x \"a b",
            "x \"\"\"\"",
            "x \"\"\"\"\"",
            "x \\\"a b",
            "x bs\\\\\"q",
        };
        if (OperatingSystem.IsWindows())
        {
            foreach (var argvLine in lexerLines)
            {
                var mine = Win32Argv.Split(argvLine);
                var oracle = OracleArgv(argvLine);
                Check($"argv lex vs oracle: {Vis(argvLine)}",
                    mine.SequenceEqual(oracle),
                    $"mine=[{string.Join(" | ", mine)}] oracle=[{string.Join(" | ", oracle)}]");
            }
        }
        else
        {
            // The oracle lives in shell32; the lexer itself is pure and pinned by the
            // contract checks below on every OS
            foreach (var argvLine in lexerLines)
                Check($"argv lex vs oracle: {Vis(argvLine)} skipped (non-Windows)", true);
        }
        // Pinned contract (holds on every OS, oracle or not).
        Check("argv lex contract: quoting tunnel example splits into run+args",
            Win32Argv.Split("ssh -N -L 13390:127.0.0.1:63390 admin@host")
                .SequenceEqual(new[] { "ssh", "-N", "-L", "13390:127.0.0.1:63390", "admin@host" }),
            string.Join(" | ", Win32Argv.Split("ssh -N -L 13390:127.0.0.1:63390 admin@host")));
        Check("argv lex contract: quoted program keeps its spaces",
            Win32Argv.Split("\"C:\\Program Files\\app.exe\" --flag")
                .SequenceEqual(new[] { "C:\\Program Files\\app.exe", "--flag" }));
        Check("argv lex contract: whitespace-only line -> the oracle's empty argv[0]",
            Win32Argv.Split("   \t  ").SequenceEqual(new[] { "" }));
        Check("argv lex contract: null/empty line -> no tokens",
            Win32Argv.Split(null).Count == 0 && Win32Argv.Split("").Count == 0);

        // Status admission classifier: the totality law over every subset of
        // the four discriminant keys, plus extras riding along - inert keys never change
        // the verdict, only the discriminant intersection does.
        var all = new[] { "port", "process", "name", "cmdline" };
        foreach (var mask in Enumerable.Range(0, 16))
        {
            var subset = all.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
            var expect = subset switch
            {
                [] => StatusFamily.None,
                ["port"] => StatusFamily.Port,
                ["process"] => StatusFamily.Process,
                ["name", "cmdline"] => StatusFamily.NameCmdline,
                _ => StatusFamily.Ambiguous,
            };
            Check($"status shape: Classify({{{string.Join(", ", subset)}}}) == {expect}",
                StatusShape.Classify(subset) == expect);
        }
        Check("status shape: inert extras ride along (port + isValid + tls stays Port)",
            StatusShape.Classify(new[] { "port", "isValid", "tls" }) == StatusFamily.Port);
        Check("status shape: extras-only keys classify as None",
            StatusShape.Classify(new[] { "isValid", "tls" }) == StatusFamily.None);

        // Item editor write seam: UpdateItem / RemoveItem pin the same
        // byte-exact discipline as the append probes above. The round-trip acceptance line
        // leads: hand-written comments survive an edit to a NEIGHBORING entry byte-for-byte.
        var eDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-editor-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(eDir);
            var eManifest = Path.Combine(eDir, "launchers.toml");
            var eOrig = string.Join("\r\n", new[]
            {
                "# header comment - must survive edits byte-for-byte",
                "[settings]",
                "python = 'py'   # inline comment",
                "",
                "[[groups]]",
                "name = \"web\"",
                "",
                "  [[groups.items]]",
                "  name = \"dashboard\"   # inline comment after value",
                "  desc = \"Local web dashboard.\"",
                "  file = 'C:\\Users\\user\\Desktop\\start-dashboard.cmd'",
                "  status = { port = 8080 }",
                "",
                "  [[groups.items]]",
                "  name = \"tunnel\"",
                "  file = 'C:\\Users\\user\\Desktop\\start-tunnel.cmd'",
                "",
                "[[groups]]",
                "name = \"misc\"",
                "",
                "  [[groups.items]]",
                "  name = \"cli helper\"",
                "  run = \"npx\"",
                "  args = ['example-cli-helper']",
                "  status = { process = \"helper.exe\" }", // no trailing newline on purpose
            });
            var eLines = eOrig.Split("\r\n");
            File.WriteAllText(eManifest, eOrig);

            // E1 (acceptance line): desc edit on one entry - every other byte identical
            ManifestWriter.UpdateItem(eManifest, "web", "tunnel", new ItemPatch(NewDesc: "Outbound tunnel."));
            var tunnelNameIdx = Array.IndexOf(eLines, "  name = \"tunnel\"");
            var expectE1 = Splice(eLines, tunnelNameIdx, new[] { "  desc = \"Outbound tunnel.\"" });
            var gotE1 = File.ReadAllText(eManifest);
            Check("item editor: desc edit on one entry leaves every other byte identical (round-trip law)",
                gotE1 == expectE1, FirstDiff(expectE1, gotE1));

            // E2: port rewrite keeps the inline shape and its surroundings
            ManifestWriter.UpdateItem(eManifest, "web", "dashboard", new ItemPatch(Port: 9090));
            var expectE2 = expectE1.Replace("status = { port = 8080 }", "status = { port = 9090 }");
            var gotE2 = File.ReadAllText(eManifest);
            Check("item editor: port rewrite = inline status table re-valued in place",
                gotE2 == expectE2, FirstDiff(expectE2, gotE2));

            // E3: clearing the probe removes exactly the status line
            ManifestWriter.UpdateItem(eManifest, "web", "dashboard", new ItemPatch(ClearStatus: true));
            var e3Lines = expectE2.Split("\r\n");
            var expectE3 = string.Join("\r\n", e3Lines.Where(l => l != "  status = { port = 9090 }"));
            var gotE3 = File.ReadAllText(eManifest);
            Check("item editor: clear status = exactly the status line removed",
                gotE3 == expectE3, FirstDiff(expectE3, gotE3));

            // E4: rename rewrites the name value, comments on other lines untouched
            ManifestWriter.UpdateItem(eManifest, "web", "tunnel", new ItemPatch(NewName: "tunnel2"));
            var expectE4 = expectE3.Replace("  name = \"tunnel\"", "  name = \"tunnel2\"");
            var gotE4 = File.ReadAllText(eManifest);
            Check("item editor: rename = name value rewritten in place, comment lines kept",
                gotE4 == expectE4, FirstDiff(expectE4, gotE4));

            // E5 (2026-11-03): status swap is DIRECT - a process probe
            // becomes a port probe in one whole-line value replacement, no clear-and-
            // reconfigure intermediate. The entry is the EOF line without trailing
            // newline: the swap must not add one.
            ManifestWriter.UpdateItem(eManifest, "misc", "cli helper", new ItemPatch(Port: 1));
            var expectE5 = expectE4.Replace("status = { process = \"helper.exe\" }", "status = { port = 1 }");
            var gotE5 = File.ReadAllText(eManifest);
            Check("item editor: process probe -> port probe = direct whole-line swap, EOF newline untouched",
                gotE5 == expectE5, FirstDiff(expectE5, gotE5));

            // E6: move into a NEW group - the same node relocates, group created at EOF,
            // the source group stays behind (an empty [[groups]] is legal house shape).
            // Expected built on the E5 product: the item block leaves misc (the blank that
            // preceded its header stays, now separating misc from the next group), the new
            // group lands with its own blank, the relocated node keeps its trailing state.
            ManifestWriter.UpdateItem(eManifest, "misc", "cli helper", new ItemPatch(NewGroup: "tools"));
            var e5Lines = expectE5.Split("\r\n");
            var helperIdx = Array.IndexOf(e5Lines, "  name = \"cli helper\"");
            var expectE6 = string.Join("\r\n",
                e5Lines.Take(helperIdx - 1)
                .Concat(new[] { "[[groups]]", "name = \"tools\"", "", "  [[groups.items]]" })
                .Concat(e5Lines.Skip(helperIdx)));
            var gotE6 = File.ReadAllText(eManifest);
            Check("item editor: group move = node relocated to a fresh EOF group, source group stays",
                gotE6 == expectE6, FirstDiff(expectE6, gotE6));
            var (_, itemsE6, errsE6) = new ConfigStore(eManifest).Get();
            Check("item editor: moved entry binds to the new group and loads clean",
                itemsE6.Any(i => i.Alias == "tools/cli helper") && !itemsE6.Any(i => i.Group == "misc") && errsE6.Count == 0,
                $"errs={errsE6.Count}");

            // E7: rename collision = refused, bytes untouched
            var beforeE7 = File.ReadAllBytes(eManifest);
            Failure? e7Failure = null;
            try { ManifestWriter.UpdateItem(eManifest, "web", "dashboard", new ItemPatch(NewName: "tunnel2")); }
            catch (ManifestWriteException ex) { e7Failure = ex.Failure; }
            Check("item editor: rename onto an existing name refused (EntryExists), file untouched",
                e7Failure?.Code == FailureCode.EntryExists && File.ReadAllBytes(eManifest).SequenceEqual(beforeE7),
                e7Failure?.Describe() ?? "no refusal");

            // E8: unknown entry = refused (ItemNotFound), bytes untouched
            Failure? e8Failure = null;
            try { ManifestWriter.UpdateItem(eManifest, "web", "ghost", new ItemPatch(NewDesc: "x")); }
            catch (ManifestWriteException ex) { e8Failure = ex.Failure; }
            Check("item editor: unknown entry refused (ItemNotFound), file untouched",
                e8Failure?.Code == FailureCode.ItemNotFound && File.ReadAllBytes(eManifest).SequenceEqual(beforeE7),
                e8Failure?.Describe() ?? "no refusal");

            // E9: remove = the entry's block goes, all other bytes identical
            var e9Lines = File.ReadAllText(eManifest).Split("\r\n");
            var tunnel2NameIdx = Array.IndexOf(e9Lines, "  name = \"tunnel2\"");
            var expectE9 = string.Join("\r\n",
                e9Lines.Take(tunnel2NameIdx - 1).Concat(e9Lines.Skip(tunnel2NameIdx + 4)));
            ManifestWriter.RemoveItem(eManifest, "web", "tunnel2");
            var gotE9 = File.ReadAllText(eManifest);
            Check("item editor: remove = exactly the entry block deleted, comments elsewhere kept",
                gotE9 == expectE9, FirstDiff(expectE9, gotE9));

            // ---- full-field edits (2026-11-03):
            // scalars, the args array, env in both handwriting forms, the status family.
            // Same byte-exact discipline, sequential chain on a second manifest.
            var fManifest = Path.Combine(eDir, "full.toml");
            var fOrig = string.Join("\r\n", new[]
            {
                "# full-field probes",
                "[[groups]]",
                "name = \"ops\"",
                "",
                "  [[groups.items]]",
                "  name = \"tunnel\"",
                "  desc = \"ssh tunnel\"",
                "  run = \"ssh\"",
                "  args = ['-N', '-L', '13390:127.0.0.1:63390']",
                "  env = { TARGET = 'admin@host' }",
                "  title = \"gateway\"",
                "  mode = \"console\"",
                "  status = { port = 22 }",
                "",
                "  [[groups.items]]",
                "  name = \"worker\"",
                "  run = \"node\"",
                "  args = ['server.mjs']",
                "  cwd = 'D:\\work\\app'",
                "",
                "  [groups.items.env]",
                "  A = '1'   # keep this comment",
                "  B = \"two\"",
                "",
                "  [[groups.items]]",
                "  name = \"after\"",
                "  run = \"after.exe\"", // no trailing newline on purpose
            });
            File.WriteAllText(fManifest, fOrig);
            var expectF0 = fOrig;

            // F1: args element rewrite - that element only, the array's one-line form kept
            ManifestWriter.UpdateItem(fManifest, "ops", "tunnel",
                new ItemPatch(NewArgs: new[] { "-N", "-L", "13391:127.0.0.1:63390" }));
            var expectF1 = expectF0.Replace("'13390:127.0.0.1:63390'", "'13391:127.0.0.1:63390'");
            var gotF1 = File.ReadAllText(fManifest);
            Check("full-field: args element rewrite = that element only, array form kept",
                gotF1 == expectF1, FirstDiff(expectF1, gotF1));

            // F2: cwd insert lands at the canonical slot (after args, before env), path in
            // a literal string (backslash law)
            ManifestWriter.UpdateItem(fManifest, "ops", "tunnel", new ItemPatch(NewCwd: "D:\\new dir"));
            var expectF2 = expectF1.Replace("  env = { TARGET = 'admin@host' }",
                "  cwd = 'D:\\new dir'\r\n  env = { TARGET = 'admin@host' }");
            var gotF2 = File.ReadAllText(fManifest);
            Check("full-field: cwd insert = canonical slot (before env), literal-string path",
                gotF2 == expectF2, FirstDiff(expectF2, gotF2));

            // F3: title rewrite in place
            ManifestWriter.UpdateItem(fManifest, "ops", "tunnel", new ItemPatch(NewTitle: "gate"));
            var expectF3 = expectF2.Replace("title = \"gateway\"", "title = \"gate\"");
            var gotF3 = File.ReadAllText(fManifest);
            Check("full-field: title rewrite = value swapped in place", gotF3 == expectF3, FirstDiff(expectF3, gotF3));

            // F4: env inline = whole-value replace (multi-key, no line comment loss outside
            // the line); mode "" = exactly the mode line removed
            ManifestWriter.UpdateItem(fManifest, "ops", "tunnel", new ItemPatch(NewMode: "",
                NewEnv: new Dictionary<string, string> { ["TARGET"] = "admin@host", ["NEW"] = "x" }));
            var expectF4 = expectF3
                .Replace("  env = { TARGET = 'admin@host' }", "  env = { TARGET = 'admin@host', NEW = 'x' }")
                .Replace("  mode = \"console\"\r\n", "");
            var gotF4 = File.ReadAllText(fManifest);
            Check("full-field: env inline whole-value replace + mode clear = exact lines",
                gotF4 == expectF4, FirstDiff(expectF4, gotF4));

            // F5: env clear (inline) = exactly the env line removed
            ManifestWriter.UpdateItem(fManifest, "ops", "tunnel", new ItemPatch(NewEnv: new Dictionary<string, string>()));
            var expectF5 = string.Join("\r\n", expectF4.Split("\r\n")
                .Where(l => !l.StartsWith("  env = ")));
            var gotF5 = File.ReadAllText(fManifest);
            Check("full-field: env clear (inline) = exactly the env line removed",
                gotF5 == expectF5, FirstDiff(expectF5, gotF5));

            // F6: port probe -> name+cmdline probe = direct whole-line swap, basic strings
            // (the sample handwriting for status)
            ManifestWriter.UpdateItem(fManifest, "ops", "tunnel",
                new ItemPatch(StatusProbeName: "ssh.exe", StatusCmdline: "tunnel"));
            var expectF6 = expectF5.Replace("status = { port = 22 }",
                "status = { name = \"ssh.exe\", cmdline = \"tunnel\" }");
            var gotF6 = File.ReadAllText(fManifest);
            Check("full-field: port -> name+cmdline = direct swap, sample basic-string form",
                gotF6 == expectF6, FirstDiff(expectF6, gotF6));

            // F7: status clear = exactly the status line removed
            ManifestWriter.UpdateItem(fManifest, "ops", "tunnel", new ItemPatch(ClearStatus: true));
            var expectF7 = string.Join("\r\n", expectF6.Split("\r\n")
                .Where(l => !l.StartsWith("  status = ")));
            var gotF7 = File.ReadAllText(fManifest);
            Check("full-field: status clear = exactly the status line removed",
                gotF7 == expectF7, FirstDiff(expectF7, gotF7));

            // F8: mode = 'window' refused (spec: console only until the window gap lands),
            // file untouched
            var beforeF8 = File.ReadAllBytes(fManifest);
            Failure? f8Failure = null;
            try { ManifestWriter.UpdateItem(fManifest, "ops", "tunnel", new ItemPatch(NewMode: "window")); }
            catch (ManifestWriteException ex) { f8Failure = ex.Failure; }
            Check("full-field: mode outside {console, clear} refused (ModeValueInvalid), file untouched",
                f8Failure?.Code == FailureCode.ModeValueInvalid && File.ReadAllBytes(fManifest).SequenceEqual(beforeF8),
                f8Failure?.Describe() ?? "no refusal");

            // F9: env sub-table surgery - set one value, the line's own comment rides on,
            // the sibling line byte-identical
            ManifestWriter.UpdateItem(fManifest, "ops", "worker", new ItemPatch(
                NewEnv: new Dictionary<string, string> { ["A"] = "9", ["B"] = "two" }));
            var expectF9 = expectF7.Replace("  A = '1'", "  A = '9'");
            var gotF9 = File.ReadAllText(fManifest);
            Check("full-field: env sub-table value set = that value only, line comment kept",
                gotF9 == expectF9, FirstDiff(expectF9, gotF9));

            // F10: env sub-table - remove one key (line gone), add one (appended; a value
            // with a single quote takes the escaped basic form), unchanged sibling keeps
            // its bytes AND its hand-written basic-string form
            ManifestWriter.UpdateItem(fManifest, "ops", "worker", new ItemPatch(
                NewEnv: new Dictionary<string, string> { ["B"] = "two", ["C"] = "three'quote" }));
            var f9Lines = expectF9.Split("\r\n");
            var aIdx = Array.FindIndex(f9Lines, l => l.StartsWith("  A = '9'"));
            var bIdx = Array.FindIndex(f9Lines, l => l.StartsWith("  B = "));
            var expectF10 = string.Join("\r\n",
                f9Lines.Take(aIdx).Concat(f9Lines.Skip(aIdx + 1).Take(bIdx - aIdx - 1))
                .Concat(new[] { "  B = \"two\"", "  C = \"three'quote\"" })
                .Concat(f9Lines.Skip(bIdx + 1)));
            var gotF10 = File.ReadAllText(fManifest);
            Check("full-field: env sub-table add/remove = exact lines, sibling form preserved",
                gotF10 == expectF10, FirstDiff(expectF10, gotF10));

            // F11: env sub-table clear = the whole sub-table removed, the follower's blank
            // and column re-served on the predecessor
            ManifestWriter.UpdateItem(fManifest, "ops", "worker", new ItemPatch(NewEnv: new Dictionary<string, string>()));
            var f10Lines = expectF10.Split("\r\n");
            var envHdrIdx = Array.IndexOf(f10Lines, "  [groups.items.env]");
            var afterIdx = Array.IndexOf(f10Lines, "  [[groups.items]]", envHdrIdx);
            var expectF11 = string.Join("\r\n", f10Lines.Take(envHdrIdx).Concat(f10Lines.Skip(afterIdx)));
            var gotF11 = File.ReadAllText(fManifest);
            Check("full-field: env sub-table clear = whole table removed, follower column kept",
                gotF11 == expectF11, FirstDiff(expectF11, gotF11));

            // F12: fresh status on a statusless entry = appended last (house shape), the
            // follower's blank and column re-served
            ManifestWriter.UpdateItem(fManifest, "ops", "worker",
                new ItemPatch(StatusProbeName: "node.exe", StatusCmdline: "server.mjs"));
            var cwdIdx = Array.IndexOf(expectF11.Split("\r\n"), "  cwd = 'D:\\work\\app'");
            var f11Lines = expectF11.Split("\r\n");
            var expectF12 = string.Join("\r\n",
                f11Lines.Take(cwdIdx + 1)
                .Concat(new[] { "  status = { name = \"node.exe\", cmdline = \"server.mjs\" }" })
                .Concat(f11Lines.Skip(cwdIdx + 1)));
            var gotF12 = File.ReadAllText(fManifest);
            Check("full-field: fresh name+cmdline probe = appended last, follower column kept",
                gotF12 == expectF12, FirstDiff(expectF12, gotF12));

            // ---- refusals and sub-table relocation (second probe manifest) ----
            var rManifest = Path.Combine(eDir, "refuse.toml");
            var rOrig = string.Join("\r\n", new[]
            {
                "# refusal + sub-table probes",
                "[[groups]]",
                "name = \"mix\"",
                "",
                "  [[groups.items]]",
                "  name = \"shell\"",
                "  desc = \"file entry\"",
                "  file = 'C:\\x\\run.cmd'",
                "",
                "  [[groups.items]]",
                "  name = \"subbed\"",
                "  run = \"app\"",
                "  desc = \"sub-table status\"",
                "",
                "  [groups.items.status]",
                "  port = 5",
                "",
                "  [[groups.items]]",
                "  name = \"sub2\"",
                "  run = \"app2\"",
                "  desc = \"other sub-table\"",
                "",
                "  [groups.items.env]",
                "  X = 'y'",
                "",
                "  [[groups.items]]",
                "  name = \"badstat\"",
                "  run = \"x.exe\"",
                "  status = { port = 1, process = \"x.exe\" }",
                "",
                "  [[groups.items]]",
                "  name = \"broken\"",
                "  file = 'C:\\x\\a.cmd'",
                "  run = \"dup.exe\"", // no trailing newline on purpose
            });
            File.WriteAllText(rManifest, rOrig);

            // R1: run edit on a file-backed entry refused (RunNotEditable), bytes untouched
            var beforeR1 = File.ReadAllBytes(rManifest);
            Failure? r1Failure = null;
            try { ManifestWriter.UpdateItem(rManifest, "mix", "shell", new ItemPatch(NewRun: "evil.exe")); }
            catch (ManifestWriteException ex) { r1Failure = ex.Failure; }
            Check("full-field: run edit on a file-backed entry refused (RunNotEditable), file untouched",
                r1Failure?.Code == FailureCode.RunNotEditable && File.ReadAllBytes(rManifest).SequenceEqual(beforeR1),
                r1Failure?.Describe() ?? "no refusal");

            // R2: args edit on a file-backed entry refused (ArgsNotEditable)
            Failure? r2Failure = null;
            try { ManifestWriter.UpdateItem(rManifest, "mix", "shell", new ItemPatch(NewArgs: new[] { "x" })); }
            catch (ManifestWriteException ex) { r2Failure = ex.Failure; }
            Check("full-field: args edit on a file-backed entry refused (ArgsNotEditable), file untouched",
                r2Failure?.Code == FailureCode.ArgsNotEditable && File.ReadAllBytes(rManifest).SequenceEqual(beforeR1),
                r2Failure?.Describe() ?? "no refusal");

            // R3: status edit on the sub-table form refused (StatusNotEditable - stays
            // refused), bytes untouched
            Failure? r3Failure = null;
            try { ManifestWriter.UpdateItem(rManifest, "mix", "subbed", new ItemPatch(Port: 80)); }
            catch (ManifestWriteException ex) { r3Failure = ex.Failure; }
            Check("full-field: status edit on the sub-table form refused (StatusNotEditable), file untouched",
                r3Failure?.Code == FailureCode.StatusNotEditable && File.ReadAllBytes(rManifest).SequenceEqual(beforeR1),
                r3Failure?.Describe() ?? "no refusal");

            // R4: status edit on an INVALID inline form (two discriminants) refused
            Failure? r4Failure = null;
            try { ManifestWriter.UpdateItem(rManifest, "mix", "badstat", new ItemPatch(ClearStatus: true)); }
            catch (ManifestWriteException ex) { r4Failure = ex.Failure; }
            Check("full-field: status edit on an invalid inline form refused (StatusNotEditable), file untouched",
                r4Failure?.Code == FailureCode.StatusNotEditable && File.ReadAllBytes(rManifest).SequenceEqual(beforeR1),
                r4Failure?.Describe() ?? "no refusal");

            // R5: an edit on an entry the reader would drop is refused by the product
            // self-check (file+run dual -> ItemAmbiguousTarget), bytes untouched
            Failure? r5Failure = null;
            try { ManifestWriter.UpdateItem(rManifest, "mix", "broken", new ItemPatch(NewDesc: "x")); }
            catch (ManifestWriteException ex) { r5Failure = ex.Failure; }
            Check("full-field: edit landing an entry the reader would drop refused (ManifestSelfCheckFailed), file untouched",
                r5Failure?.Code == FailureCode.ManifestSelfCheckFailed && File.ReadAllBytes(rManifest).SequenceEqual(beforeR1),
                r5Failure?.Describe() ?? "no refusal");

            // P-series: a migration-legacy poisoned entry (one family + inert
            // extra key) is editable again - the UI's full payload (rename + prefilled
            // port) heals it to the house shape; an extras-only inline stays refused and
            // reader-dropped. Separate manifest: R-series pins rManifest bytes and F13
            // below relocates inside it.
            var pManifest = Path.Combine(eDir, "poison.toml");
            File.WriteAllText(pManifest, string.Join("\r\n", new[]
            {
                "[[groups]]",
                "name = \"p\"",
                "",
                "  [[groups.items]]",
                "  name = \"poison\"",
                "  run = \"x.exe\"",
                "  status = { port = 7, isValid = true }",
                "",
                "  [[groups.items]]",
                "  name = \"onlyextra\"",
                "  run = \"y.exe\"",
                "  status = { tls = \"x\" }",
            }));
            ManifestWriter.UpdateItem(pManifest, "p", "poison",
                new ItemPatch(NewName: "healed", Port: 7));
            var expectP1 = string.Join("\r\n", new[]
            {
                "[[groups]]",
                "name = \"p\"",
                "",
                "  [[groups.items]]",
                "  name = \"healed\"",
                "  run = \"x.exe\"",
                "  status = { port = 7 }",
                "",
                "  [[groups.items]]",
                "  name = \"onlyextra\"",
                "  run = \"y.exe\"",
                "  status = { tls = \"x\" }",
            });
            var gotP1 = File.ReadAllText(pManifest);
            Check("UI-payload edit on legacy isValid-poisoned entry heals to house shape, sibling bytes kept",
                gotP1 == expectP1, FirstDiff(expectP1, gotP1));
            var beforeP2 = File.ReadAllBytes(pManifest);
            Failure? p2Failure = null;
            try { ManifestWriter.UpdateItem(pManifest, "p", "onlyextra", new ItemPatch(Port: 80)); }
            catch (ManifestWriteException ex) { p2Failure = ex.Failure; }
            Check("extras-only inline status still refused (StatusNotEditable), file untouched",
                p2Failure?.Code == FailureCode.StatusNotEditable && File.ReadAllBytes(pManifest).SequenceEqual(beforeP2),
                p2Failure?.Describe() ?? "no refusal");
            Check("extras-only entry stays reader-dropped (never reaches the editor)",
                new ConfigStore(pManifest).Get().Items.All(i => i.Name != "onlyextra"));

            // F13: group move relocates the entry's trailing sub-tables as one unit (the
            // phase-1 latent bug: a sub-table left behind re-binds to the NEXT entry).
            // "subbed" (status sub-table) moves to a fresh EOF group; every left-behind
            // entry keeps its blank and column; the relocated pair ends the file clean.
            ManifestWriter.UpdateItem(rManifest, "mix", "subbed", new ItemPatch(NewGroup: "ops2"));
            var expectF13 = string.Join("\r\n", new[]
            {
                "# refusal + sub-table probes",
                "[[groups]]",
                "name = \"mix\"",
                "",
                "  [[groups.items]]",
                "  name = \"shell\"",
                "  desc = \"file entry\"",
                "  file = 'C:\\x\\run.cmd'",
                "",
                "  [[groups.items]]",
                "  name = \"sub2\"",
                "  run = \"app2\"",
                "  desc = \"other sub-table\"",
                "",
                "  [groups.items.env]",
                "  X = 'y'",
                "",
                "  [[groups.items]]",
                "  name = \"badstat\"",
                "  run = \"x.exe\"",
                "  status = { port = 1, process = \"x.exe\" }",
                "",
                "  [[groups.items]]",
                "  name = \"broken\"",
                "  file = 'C:\\x\\a.cmd'",
                "  run = \"dup.exe\"",
                "",
                "[[groups]]",
                "name = \"ops2\"",
                "",
                "  [[groups.items]]",
                "  name = \"subbed\"",
                "  run = \"app\"",
                "  desc = \"sub-table status\"",
                "",
                "  [groups.items.status]",
                "  port = 5",
            }) + "\r\n"; // the relocated port line keeps its own newline (it was mid-file before the move)
            var gotF13 = File.ReadAllText(rManifest);
            Check("full-field: group move takes the trailing sub-table along, neighbors keep blank+column",
                gotF13 == expectF13, FirstDiff(expectF13, gotF13));
            var (f13Items, f13Errs) = ConfigStore.ParseText(gotF13);
            Check("full-field: moved entry still owns its sub-table status (binding intact)",
                f13Errs.Count == 2 && f13Items.Any(i => i.Alias == "ops2/subbed" && i.StatusSubTable && i.Status?.Port == 5)
                    && f13Items.First(i => i.Alias == "mix/sub2").EnvSubTable,
                $"errs={f13Errs.Count} items={f13Items.Count}");

            // F14: remove takes the sub-table with the entry; the emptied group stays
            // (writer-built group: the name line's own newline ends the file, no blank)
            ManifestWriter.RemoveItem(rManifest, "ops2", "subbed");
            var expectF14 = expectF13.Replace(
                "\r\n\r\n  [[groups.items]]\r\n  name = \"subbed\"\r\n  run = \"app\"\r\n  desc = \"sub-table status\"\r\n\r\n  [groups.items.status]\r\n  port = 5\r\n",
                "\r\n");
            var gotF14 = File.ReadAllText(rManifest);
            Check("full-field: remove takes the trailing sub-table, empty group stays",
                gotF14 == expectF14, FirstDiff(expectF14, gotF14));

            // F15: a sub-table status entry's OTHER fields stay editable (title insert on
            // sub2 lands in the item table, ahead of its status sub-table)
            ManifestWriter.UpdateItem(rManifest, "mix", "sub2", new ItemPatch(NewTitle: "t2"));
            var expectF15 = expectF14.Replace("  desc = \"other sub-table\"",
                "  desc = \"other sub-table\"\r\n  title = \"t2\"");
            var gotF15 = File.ReadAllText(rManifest);
            Check("full-field: sub-table status does not block other field edits",
                gotF15 == expectF15, FirstDiff(expectF15, gotF15));


            // E10: ItemEditor facade - delete ordering and managed-purge rules
            var edHome = Path.Combine(eDir, "home");
            var edManifest = Path.Combine(eDir, "ed.toml");
            var edReg = new ScriptRegistrar(edHome);
            var srcPy = Path.Combine(eDir, "temp.py");
            var srcBat = Path.Combine(eDir, "keep.bat");
            File.WriteAllText(srcPy, "print('x')");
            File.WriteAllText(srcBat, "@echo off");
            edReg.Register(edManifest, new Registration(srcPy, true, "g", "temp", null));
            edReg.Register(edManifest, new Registration(srcBat, false, "g", "keep", null));
            var edItems1 = new ConfigStore(edManifest).Get().Items;
            var libCopy = Path.Combine(edReg.ScriptsDir, "temp.py");

            // delete without purge: manifest line gone, the managed copy stays
            var d1 = ItemEditor.Delete(edManifest, edItems1.First(i => i.Alias == "g/temp"), edReg.ScriptsDir, purgeScript: false);
            Check("item editor: delete without purge = manifest line gone, library file stays",
                d1.Ok && File.Exists(libCopy) && !new ConfigStore(edManifest).Get().Items.Any(i => i.Alias == "g/temp"),
                d1.Failure?.Describe() ?? "");

            // delete with purge: the managed copy goes too (fresh source file - the managed
            // copy keeps the SOURCE file name, and the first copy stayed in the library on
            // purpose; its same-name refusal is not the target here)
            var srcPy2 = Path.Combine(eDir, "temp2.py");
            File.WriteAllText(srcPy2, "print('x2')");
            edReg.Register(edManifest, new Registration(srcPy2, true, "g", "temp2", null));
            var edItems2 = new ConfigStore(edManifest).Get().Items;
            var libCopy2 = Path.Combine(edReg.ScriptsDir, "temp2.py");
            var d2 = ItemEditor.Delete(edManifest, edItems2.First(i => i.Alias == "g/temp2"), edReg.ScriptsDir, purgeScript: true);
            Check("item editor: delete --purge-script = managed copy deleted with the entry",
                d2.Ok && !File.Exists(libCopy2) && !new ConfigStore(edManifest).Get().Items.Any(i => i.Alias == "g/temp2"),
                d2.Failure?.Describe() ?? "");

            // purge on an in-place entry = refused, original file never touched
            var d3 = ItemEditor.Delete(edManifest, edItems2.First(i => i.Alias == "g/keep"), edReg.ScriptsDir, purgeScript: true);
            Check("item editor: purge refused for in-place entries (PurgeNotManaged), entry and file stay",
                !d3.Ok && d3.Failure?.Code == FailureCode.PurgeNotManaged && File.Exists(srcBat)
                && new ConfigStore(edManifest).Get().Items.Any(i => i.Alias == "g/keep"),
                d3.Failure?.Describe() ?? "");
        }
        catch (Exception e) { Check("item editor: probe exception", false, e.Message + " @ " + string.Join(" <- ", (e.StackTrace ?? "").Split('\n').Skip(1).Take(4).Select(l => l.Trim()))); }
        finally { try { Directory.Delete(eDir, true); } catch { } }

        // CLI adapter: headless register/list through the real argv
        // surface. --home pins a temp home so the default managed hosting never touches
        // the real per-host home; gates/conflicts are the engine's laws, verbatim.
        var cliDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-cli-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(cliDir);
            var cliHome = Path.Combine(cliDir, "home");
            var cliManifest = Path.Combine(cliDir, "launchers.toml");
            var srcPy = Path.Combine(cliDir, "demo.py");
            File.WriteAllText(srcPy, "print('demo')");

            var (o1, e1, r1) = RunCli("register", srcPy, "--group", "cli", "--name", "demo",
                "--desc", "Demo entry.", "--config", cliManifest, "--home", cliHome);
            var libCopy = Path.Combine(cliHome, "scripts", "demo.py");
            var (_, cliItems, _) = new ConfigStore(cliManifest).Get();
            Check("CLI: register default managed = exit 0 + library path + desc written",
                r1 == 0 && cliItems.Any(i => i.Alias == "cli/demo" && i.File == libCopy && i.Desc == "Demo entry.")
                && File.ReadAllText(libCopy) == "print('demo')",
                $"rc={r1}; {e1.Trim()}");

            // The in-place helper rides the OS registration table: .bat on Windows, .sh on macOS
            var srcBat = Path.Combine(cliDir, OperatingSystem.IsMacOS() ? "helper.sh" : "helper.bat");
            File.WriteAllText(srcBat, OperatingSystem.IsMacOS() ? "#!/bin/sh\n:" : "@echo off");
            var (o2, _, r2) = RunCli("register", srcBat, "--group", "cli", "--in-place",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: register --in-place = original path, no copy; --name defaults to the file name",
                r2 == 0 && new ConfigStore(cliManifest).Get().Items
                    .Any(i => i.Alias == "cli/helper" && i.File == srcBat),
                $"rc={r2}");

            // --in-place so the manifest duplicate check is what refuses (managed would stop
            // earlier at the same-name library file, its own code)
            var (_, e3, r3) = RunCli("register", srcPy, "--group", "cli", "--name", "demo", "--in-place",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: in-group duplicate = exit 1 + English code text", r3 == 1 && e3.Contains("already exists"), e3.Trim());
            var (_, e3b, r3b) = RunCli("register", srcPy, "--group", "cli", "--name", "demo2",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: same-name library file = exit 1 + English code text", r3b == 1 && e3b.Contains("already has a file"), e3b.Trim());

            var docFile = Path.Combine(cliDir, "notes.txt");
            File.WriteAllText(docFile, "not a script");
            var (_, e4, r4) = RunCli("register", docFile, "--group", "cli",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: document = exit 1, registration refused", r4 == 1 && e4.Contains("not a registrable"), e4.Trim());

            var (o5, _, r5) = RunCli("register", srcPy, "--config", cliManifest, "--home", cliHome);
            Check("CLI: missing --group = exit 2 usage error", r5 == 2);

            var missing = Path.Combine(cliDir, "no-such.py");
            var (_, _, r6) = RunCli("register", missing, "--group", "cli",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: missing file = exit 1", r6 == 1);

            if (OperatingSystem.IsWindows())
            {
                var lnk = Path.Combine(cliDir, "tool.lnk");
                MakeLink(lnk, srcBat, "", "");
                var (_, e7, r7) = RunCli("register", lnk, "--group", "cli",
                    "--config", cliManifest, "--home", cliHome);
                Check("CLI: lnk without --in-place = exit 1 (v1 in-place only)",
                    r7 == 1 && e7.Contains("--in-place"), e7.Trim());
                var (_, _, r8) = RunCli("register", lnk, "--group", "cli", "--in-place",
                    "--config", cliManifest, "--home", cliHome);
                Check("CLI: lnk with --in-place = exit 0",
                    r8 == 0 && new ConfigStore(cliManifest).Get().Items.Any(i => i.Alias == "cli/tool"));
            }

            var (o9, _, r9) = RunCli("list", "--config", cliManifest, "--home", cliHome);
            Check("CLI: list = exit 0 with tab-separated rows containing registered entries",
                r9 == 0 && o9.Contains("cli/demo\ton\t") && o9.Contains("cli/helper\ton\t"),
                o9.Replace("\t", "<TAB>"));

            // clig law: --help always exists, exits 0, documents the surface
            var (o10, _, r10) = RunCli("register", "--help");
            Check("CLI: register --help = exit 0 documenting --group/--desc",
                r10 == 0 && o10.Contains("--group") && o10.Contains("--desc"),
                $"rc={r10}");

            // RootCommand ships the library-builtin --version; adding a second one lists it twice
            var (o11, _, r11) = RunCli("--help");
            var versionLines = Regex.Matches(o11, @"(?m)^\s*--version\b").Count;
            Check("CLI: root --help = exit 0 listing --version exactly once",
                r11 == 0 && versionLines == 1,
                $"rc={r11}; --version lines={versionLines}");

            // edit / delete (write-side completeness: CLI and UI surfaces ship in the same batch)
            var (oe1, _, re1) = RunCli("edit", "cli/demo", "--desc", "Updated desc.",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --desc = exit 0, store sees the new description",
                re1 == 0 && new ConfigStore(cliManifest).Get().Items
                    .First(i => i.Alias == "cli/demo").Desc == "Updated desc.",
                $"rc={re1}; {oe1.Trim()}");

            // Identity law: rename flips the alias; the uuid - and every
            // attach point keyed on it (pins/modes/after/runtime) - rides untouched.
            var demoUuid = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/demo").Id;
            var (_, ee2, re2) = RunCli("edit", "cli/demo", "--name", "demo-r",
                "--config", cliManifest, "--home", cliHome);
            var afterRename = new ConfigStore(cliManifest).Get().Items;
            Check("CLI: edit --name = rename lands (uuid stable, alias flipped)",
                re2 == 0 && afterRename.Any(i => i.Alias == "cli/demo-r" && i.Id == demoUuid)
                    && afterRename.All(i => i.Alias != "cli/demo"),
                $"rc={re2}; {ee2.Trim()}");

            var (_, ee3, re3) = RunCli("edit", "cli/helper", "--port", "5050",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --port = status probe added on a statusless entry",
                re3 == 0 && new ConfigStore(cliManifest).Get().Items
                    .First(i => i.Alias == "cli/helper").Status?.Port == 5050,
                $"rc={re3}; {ee3.Trim()}");

            // CLI face: a legacy isValid-poisoned port entry takes an edit
            // again (this exact shape once refused every UI save, rename included)
            var cliPoison = Path.Combine(cliHome, "poison.toml");
            File.WriteAllText(cliPoison, string.Join("\r\n", new[]
            {
                "[[groups]]",
                "name = \"g\"",
                "",
                "  [[groups.items]]",
                "  name = \"poison\"",
                "  file = 'C:/x/p.cmd'",
                "  status = { port = 4174, isValid = true }",
            }));
            var (_, pe, prc) = RunCli("edit", "g/poison", "--port", "4174",
                "--config", cliPoison, "--home", cliHome);
            Check("CLI: edit --port on legacy isValid-poisoned entry = heal lands",
                prc == 0 && !File.ReadAllText(cliPoison).Contains("isValid"),
                $"rc={prc}; {pe.Trim()}");

            var (_, ee4, re4) = RunCli("edit", "cli/no-such", "--desc", "x",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit unknown entry = exit 1 + ItemNotFound text", re4 == 1 && ee4.Contains("not found"), ee4.Trim());

            var (_, _, re5) = RunCli("edit", "cli/helper", "--port", "1", "--clear-status",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --port + --clear-status = exit 2 usage error", re5 == 2);

            var (_, _, re6) = RunCli("edit", "noid", "--desc", "x", "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit malformed id = exit 2 usage error", re6 == 2);

            // full-fields CLI surface: the new flags drive
            // the same seam; a `new`-registered run/args entry is the editing target
            // (cli/helper below is file-backed - the CE8 refusal target uses that).
            var (_, ce0e, ce0) = RunCli("new", "npx example-cli-helper --yes", "--group", "cli", "--name", "runner",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit target = new-registered run/args entry (rc=0)",
                ce0 == 0, $"rc={ce0}; {ce0e.Trim()}");

            // CE1: --env merges into the current map (K=V set + --env-rm removal)
            var (_, ce1e, ce1) = RunCli("edit", "cli/runner", "--env", "TOKEN=abc", "--env", "OLD=",
                "--env-rm", "GONE", "--config", cliManifest, "--home", cliHome);
            var runnerEnv = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Env;
            Check("CLI: edit --env K=V merge + --env-rm = final map through the seam",
                ce1 == 0 && runnerEnv is not null && runnerEnv["TOKEN"] == "abc" && !runnerEnv.ContainsKey("GONE"),
                $"rc={ce1}; {ce1e.Trim()}");

            // CE2: --clear-env empties the map (= key removed), then a fresh --env re-adds
            var (_, _, ce2) = RunCli("edit", "cli/runner", "--clear-env", "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --clear-env = env key removed",
                ce2 == 0 && new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Env is null,
                $"rc={ce2}");
            var (_, _, ce2b) = RunCli("edit", "cli/runner", "--env", "A=1", "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --env on a statusless-env entry inserts the key",
                ce2b == 0 && new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Env is not null,
                $"rc={ce2b}");

            // CE3: --args takes one Win32 command line (same lexer as `new`), replacing
            // the whole array - dash-prefixed values and quoted spaces work
            var (_, ce3e, ce3) = RunCli("edit", "cli/runner", "--args", "-x --verbose",
                "--config", cliManifest, "--home", cliHome);
            var helperArgs = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Args;
            Check("CLI: edit --args command line = whole-array replace (Win32Argv split)",
                ce3 == 0 && helperArgs is [ "-x", "--verbose" ], $"rc={ce3}; args={string.Join("|", helperArgs ?? [])}; {ce3e.Trim()}");
            var (_, ce3be, ce3b) = RunCli("edit", "cli/runner", "--args", "one \"two words\"",
                "--config", cliManifest, "--home", cliHome);
            var helperArgs2 = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Args;
            Check("CLI: edit --args quoted spaces = elements with spaces intact",
                ce3b == 0 && helperArgs2 is ["one", "two words"], $"rc={ce3b}; {ce3be.Trim()}");

            // CE4: --clear-args removes the key; --run rewrites the run value
            var (_, _, ce4) = RunCli("edit", "cli/runner", "--clear-args", "--config", cliManifest, "--home", cliHome);
            var helperAfterClear = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner");
            Check("CLI: edit --clear-args = args key removed",
                ce4 == 0 && helperAfterClear.Args is null, $"rc={ce4}");
            var (_, _, ce4b) = RunCli("edit", "cli/runner", "--run", "npx-cli",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --run = run value rewritten",
                ce4b == 0 && new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Run == "npx-cli",
                $"rc={ce4b}");

            // CE5: --process swaps a port probe directly; --status-name/--status-cmdline pair
            var (_, _, ce5) = RunCli("edit", "cli/runner", "--process", "helper2.exe",
                "--config", cliManifest, "--home", cliHome);
            var helperStatus = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Status;
            Check("CLI: edit --process = direct swap from port probe",
                ce5 == 0 && helperStatus?.Process == "helper2.exe" && helperStatus?.Port is null, $"rc={ce5}");
            var (_, _, ce5b) = RunCli("edit", "cli/runner", "--status-name", "node.exe", "--status-cmdline", "helper.mjs",
                "--config", cliManifest, "--home", cliHome);
            var helperStatus2 = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Status;
            Check("CLI: edit --status-name + --status-cmdline = pair probe set",
                ce5b == 0 && helperStatus2?.Name == "node.exe" && helperStatus2?.Cmdline == "helper.mjs", $"rc={ce5b}");

            // CE6: --cwd / --title / --mode land; --mode rejects non-console values (exit 1)
            var (_, _, ce6) = RunCli("edit", "cli/runner", "--cwd", "D:\\tmp dir", "--title", "Helper", "--mode", "console",
                "--config", cliManifest, "--home", cliHome);
            var helperScalars = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner");
            Check("CLI: edit --cwd/--title/--mode = scalars land (cwd literal-string safe)",
                ce6 == 0 && helperScalars.Cwd == "D:\\tmp dir" && helperScalars.Title == "Helper" && helperScalars.Mode == "console",
                $"rc={ce6}");
            var (_, ce6e, ce6b) = RunCli("edit", "cli/runner", "--mode", "window",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --mode window = exit 1 ModeValueInvalid (window is the v2 gap)",
                ce6b == 1 && ce6e.Contains("mode must be 'console'"), $"rc={ce6b}; {ce6e.Trim()}");

            // CE7: usage laws of the new flags (exit 2)
            var (_, _, ce7) = RunCli("edit", "cli/runner", "--status-name", "x",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --status-name without --status-cmdline = exit 2", ce7 == 2, $"rc={ce7}");
            var (_, _, ce7b) = RunCli("edit", "cli/runner", "--clear-env", "--env", "A=2",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --clear-env + --env = exit 2", ce7b == 2, $"rc={ce7b}");
            var (_, _, ce7c) = RunCli("edit", "cli/runner", "--clear-args", "--args", "x",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --clear-args + --args = exit 2", ce7c == 2, $"rc={ce7c}");
            var (_, _, ce7d) = RunCli("edit", "cli/runner", "--process", "a.exe", "--port", "1",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --process + --port = exit 2 (exclusive status setters)", ce7d == 2, $"rc={ce7d}");

            // CE8: run/args edits refuse on a file-backed entry (exit 1, bytes untouched)
            var (_, ce8e, ce8) = RunCli("edit", "cli/demo-r", "--run", "evil.exe",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --run on a file-backed entry = exit 1 RunNotEditable",
                ce8 == 1 && ce8e.Contains("file-backed"), $"rc={ce8}; {ce8e.Trim()}");

            // CE9: hosting flags merge onto the current declaration through the seam;
            // --clear-hosting removes the block. cli/demo-r is a live entry ref (renamed
            // above) - the CLI resolves the alias to its uuid at write, so
            // the landed declaration carries the uuid.
            var demoRUuid = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/demo-r").Id;
            var (_, ce9e, ce9) = RunCli("edit", "cli/runner", "--hosting-delay", "5",
                "--hosting-after", "cli/demo-r", "--config", cliManifest, "--home", cliHome);
            var ce9Hosting = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Hosting;
            Check("CLI: edit --hosting-delay/--hosting-after on an unhosted entry = declaration lands",
                ce9 == 0 && ce9Hosting is { Delay: 5 } && ce9Hosting.After is [var ce9a0] && ce9a0 == demoRUuid,
                $"rc={ce9}; {ce9e.Trim()}");
            var (_, ce9be, ce9b) = RunCli("edit", "cli/runner", "--hosting-restart-window", "60",
                "--hosting-restart-max", "3", "--config", cliManifest, "--home", cliHome);
            var ce9bHosting = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Hosting;
            Check("CLI: edit --hosting-restart-* merge keeps the untouched members",
                ce9b == 0 && ce9bHosting is { Delay: 5 }
                && ce9bHosting.After is [var ce9a1] && ce9a1 == demoRUuid
                && ce9bHosting.Restart is { Window: 60, Max: 3 },
                $"rc={ce9b}; {ce9be.Trim()}");
            var (_, _, ce9c) = RunCli("edit", "cli/runner", "--clear-hosting-after", "--hosting-delay", "",
                "--config", cliManifest, "--home", cliHome);
            var ce9cHosting = new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Hosting;
            Check("CLI: edit --clear-hosting-after + ''-clear delay = members removed, restart kept",
                ce9c == 0 && ce9cHosting is { Delay: null, After: null }
                && ce9cHosting.Restart is { Window: 60, Max: 3 }, $"rc={ce9c}");
            var (_, _, ce9d) = RunCli("edit", "cli/runner", "--clear-hosting",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --clear-hosting = declaration removed",
                ce9d == 0 && new ConfigStore(cliManifest).Get().Items.First(i => i.Alias == "cli/runner").Hosting is null,
                $"rc={ce9d}");
            var (_, ce9ee, ce9e2) = RunCli("edit", "cli/runner", "--hosting-delay", "5",
                "--hosting-after", "cli/ghost", "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --hosting-after unknown id = exit 1 English refusal",
                ce9e2 == 1 && ce9ee.Contains("references unknown entry"), $"rc={ce9e2}; {ce9ee.Trim()}");
            var (_, _, ce9f) = RunCli("edit", "cli/runner", "--clear-hosting", "--hosting-delay", "5",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --clear-hosting + --hosting-* = exit 2 usage error", ce9f == 2, $"rc={ce9f}");
            var (_, ce9ge, ce9g) = RunCli("edit", "cli/runner", "--hosting-mode", "service",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: edit --hosting-mode service = exit 1 HostingModeInvalid",
                ce9g == 1 && ce9ge.Contains("mode must be 'session'"), $"rc={ce9g}; {ce9ge.Trim()}");

            var (oe7, _, re7) = RunCli("edit", "--help");
            Check("CLI: edit --help = exit 0 documenting --port/--clear-status/--hosting-after",
                re7 == 0 && oe7.Contains("--port") && oe7.Contains("--clear-status")
                && oe7.Contains("--hosting-after") && oe7.Contains("--clear-hosting"), $"rc={re7}");

            // delete: managed entry purged with --purge-script (library file goes; the
            // managed copy keeps the SOURCE file name, so a fresh source avoids the
            // demo.py already registered above)
            var purgeSrc = Path.Combine(cliDir, "purge-me.py");
            File.WriteAllText(purgeSrc, "print('purge')");
            var (_, ed0, rd0) = RunCli("register", purgeSrc, "--group", "cli", "--name", "temp",
                "--config", cliManifest, "--home", cliHome);
            var tempLib = Path.Combine(cliHome, "scripts", "temp.py");
            var (od1, ed1, rd1) = RunCli("delete", "cli/temp", "--purge-script",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: delete --purge-script = entry gone + managed copy deleted",
                rd0 == 0 && rd1 == 0 && !File.Exists(tempLib)
                && !new ConfigStore(cliManifest).Get().Items.Any(i => i.Alias == "cli/temp"),
                $"rd0={rd0} err0={ed0.Trim()} rc={rd1}; out={od1.Trim()} err={ed1.Trim()}");

            // delete without purge on an in-place entry: the original file stays
            var (_, _, rd2) = RunCli("delete", "cli/helper",
                "--config", cliManifest, "--home", cliHome);
            Check("CLI: delete (no purge) = entry gone, original file untouched",
                rd2 == 0 && File.Exists(srcBat) && !new ConfigStore(cliManifest).Get().Items.Any(i => i.Alias == "cli/helper"),
                $"rc={rd2}");

            // --purge-script on an in-place entry = refused, entry stays (cli/tool is the
            // in-place lnk from the register probes; registered on Windows only)
            if (OperatingSystem.IsWindows())
            {
                var (_, ed3, rd3) = RunCli("delete", "cli/tool", "--purge-script",
                    "--config", cliManifest, "--home", cliHome);
                Check("CLI: delete --purge-script on in-place = exit 1 + PurgeNotManaged text, entry stays",
                    rd3 == 1 && ed3.Contains("not a managed copy")
                    && new ConfigStore(cliManifest).Get().Items.Any(i => i.Alias == "cli/tool"),
                    $"rc={rd3}; {ed3.Trim()}");
            }
        }
        catch (Exception e) { Check("CLI: probe exception", false, e.Message); }
        finally { try { Directory.Delete(cliDir, true); } catch { } }

        // One-line registration: the run/args append shape,
        // the LineRegistrar use case, the CLI new subcommand, and the dialog draft. The
        // lexer itself is differential-tested against CommandLineToArgvW above.
        var nlDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-newline-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(nlDir);
            var nlManifest = Path.Combine(nlDir, "launchers.toml");

            // 1. run/args append shape: byte-exact product on a fresh manifest
            ManifestWriter.AppendItem(nlManifest, "tunnel", "ssh tunnel", "Owner's tunnel example.",
                "ssh", new[] { "-N", "-L", "13390:127.0.0.1:63390", "admin@host" });
            var expectedNl = string.Join("\r\n", new[]
            {
                "[[groups]]", "name = \"tunnel\"", "", "  [[groups.items]]",
                "  name = \"ssh tunnel\"", "  desc = \"Owner's tunnel example.\"",
                "  run = \"ssh\"",
                "  args = ['-N', '-L', '13390:127.0.0.1:63390', 'admin@host']",
            }) + "\r\n";
            Check("new line: run/args append = byte-exact product (house shapes, literal-string array)",
                StripId(File.ReadAllText(nlManifest)) == expectedNl, FirstDiff(expectedNl, StripId(File.ReadAllText(nlManifest))));
            var (_, nlItems, nlErrs) = new ConfigStore(nlManifest).Get();
            Check("new line: appended run/args entry loads with zero errors, args intact",
                nlItems.Count == 1 && nlErrs.Count == 0 && nlItems[0].Run == "ssh"
                && nlItems[0].Args is { } a && a.SequenceEqual(new[] { "-N", "-L", "13390:127.0.0.1:63390", "admin@host" }),
                $"errs={nlErrs.Count}; args={string.Join("|", nlItems[0].Args ?? [])}");

            // 2. element with a single quote falls back to the escaped basic form; empty
            //    args list omits the key entirely (run-only entry)
            ManifestWriter.AppendItem(nlManifest, "tunnel", "quoted", null,
                "echo", new[] { "it's", "a" });
            ManifestWriter.AppendItem(nlManifest, "tunnel", "run only", null, "notepad", Array.Empty<string>());
            var gotNl2 = StripId(File.ReadAllText(nlManifest));
            var expectedNl2 = expectedNl + string.Join("\r\n", new[]
            {
                "", "  [[groups.items]]", "  name = \"quoted\"", "  run = \"echo\"",
                "  args = [\"it's\", 'a']", "", "  [[groups.items]]", "  name = \"run only\"",
                "  run = \"notepad\"",
            }) + "\r\n";
            Check("new line: single-quote arg -> basic string, empty args -> key omitted (byte-exact)",
                gotNl2 == expectedNl2, FirstDiff(expectedNl2, gotNl2));
            var (_, nlItems2, _) = new ConfigStore(nlManifest).Get();
            Check("new line: run-only entry loads with null args",
                nlItems2.First(i => i.Name == "run only").Args is null
                && nlItems2.First(i => i.Name == "quoted").Args is { } qa && qa.SequenceEqual(new[] { "it's", "a" }));

            // 3. LineRegistrar: tokenization + default name; blank line refuses untouched
            var nlReg = Path.Combine(nlDir, "reg.toml");
            var okNl = LineRegistrar.Register(nlReg,
                new LineRegistration("ssh -N -L 13390:127.0.0.1:63390 admin@host", "t", "by line", null));
            var (_, nlRegItems, _) = new ConfigStore(nlReg).Get();
            Check("new line: LineRegistrar lands run+args manifest-only (no library copy)",
                okNl.Ok && nlRegItems.Any(i => i.Alias == "t/by line" && i.Run == "ssh"
                    && i.Args is { } la && la.SequenceEqual(new[] { "-N", "-L", "13390:127.0.0.1:63390", "admin@host" })),
                okNl.Failure?.Describe() ?? "");
            // The spaced-program example is OS-shaped: the name comes off the host path rules
            // (a backslash is not a separator on macOS)
            var spacedProg = OperatingSystem.IsMacOS() ? "/usr/local/bin/rg" : "C:\\tools\\rg.exe";
            Check("new line: default entry name = program's file name without extension",
                LineRegistrar.DefaultEntryName(Win32Argv.Split("ssh -N x")) == "ssh"
                && LineRegistrar.DefaultEntryName(Win32Argv.Split($"\"{spacedProg}\" -p")) == "rg"
                && LineRegistrar.DefaultEntryName(Win32Argv.Split("notepad")) == "notepad");
            var nlBefore = File.ReadAllBytes(nlReg);
            var blank = LineRegistrar.Register(nlReg, new LineRegistration("   ", "t", "x", null));
            Check("new line: blank line refused (CommandLineEmpty), manifest byte-untouched",
                !blank.Ok && blank.Failure?.Code == FailureCode.CommandLineEmpty
                && File.ReadAllBytes(nlReg).SequenceEqual(nlBefore),
                blank.Failure?.Describe() ?? "");

            // multiline defense: interior breaks refuse, paste
            // cruft (leading/trailing) trims away and registers fine
            var multi = LineRegistrar.Register(nlReg, new LineRegistration("ssh -L 8080\n-x", "t", "multi", null));
            Check("new line: interior newline refused (CommandLineMultiline), manifest byte-untouched",
                !multi.Ok && multi.Failure?.Code == FailureCode.CommandLineMultiline
                && File.ReadAllBytes(nlReg).SequenceEqual(nlBefore),
                multi.Failure?.Describe() ?? "");
            var trail = LineRegistrar.Register(nlReg, new LineRegistration("notepad\n", "t", "trail nl", null));
            var (_, nlTrailItems, _) = new ConfigStore(nlReg).Get();
            Check("new line: trailing newline is paste cruft (trimmed away, registers fine)",
                trail.Ok && nlTrailItems.Any(i => i.Alias == "t/trail nl" && i.Run == "notepad"),
                trail.Failure?.Describe() ?? "");

            // 4. dialog draft: live validation, preview, payload
            var draft = RegisterDraft.ForNewLine(new[] { "tunnel" }, (g, n) => g == "tunnel" && n == "ssh");
            Check("new-line draft: blank line blocks the button with the empty-line error",
                draft.HasErrors && draft.ErrorsText.Contains(Strings.T("Register.ErrLineEmpty")),
                draft.ErrorsText);
            draft.LineText = "ssh -L 8080:localhost:80\n-x";
            Check("new-line draft: interior newline blocks the button with the single-line error",
                draft.HasErrors && draft.ErrorsText.Contains(Strings.T("Register.ErrLineMultiline")),
                draft.ErrorsText);
            draft.LineText = "ssh -N -L 13390:127.0.0.1:63390 admin@host";
            Check("new-line draft: default name duplicate is caught live",
                draft.SelectedGroup == "tunnel" && draft.HasErrors && draft.EffectiveName == "ssh"
                && draft.ErrorsText.Contains(Strings.T("Register.ErrEntryExists", "tunnel", "ssh")),
                draft.ErrorsText);
            var draft2 = RegisterDraft.ForNewLine(new[] { "tunnel" }, (_, _) => false);
            draft2.LineText = "ssh -N -L 13390:127.0.0.1:63390 admin@host";
            Check("new-line draft: good line clears errors, name defaults to the program",
                !draft2.HasErrors && draft2.EffectiveName == "ssh", draft2.ErrorsText);
            draft2.LineText = "ssh -L 8080:localhost:80 -x\n";
            Check("new-line draft: trailing newline is paste cruft, no error",
                !draft2.HasErrors, draft2.ErrorsText);
            // Same OS-shaped program path as the default-name probe above
            draft2.LineText = $"\"{spacedProg}\" -p 'x'";
            Check("new-line draft: quoted program tokenizes, preview mirrors the house shapes",
                draft2.EffectiveName == "rg" && draft2.LinePreview
                    == $"run = \"{spacedProg}\"\nargs = ['-p', \"'x'\"]",
                draft2.LinePreview);
            var payload = draft2.ToLineRegistration();
            Check("new-line draft: payload = effective identity + raw line for the registrar",
                payload.Group == "tunnel" && payload.Name == "rg"
                && payload.Line == $"\"{spacedProg}\" -p 'x'");

            // view-scoped default group: the dialog preselects the group view it was
            // opened from; a default that is not among the existing groups (search /
            // Running view / All view pass none, a stale name may arrive) falls back
            // to the first existing group
            var scoped = RegisterDraft.ForNewLine(new[] { "tools", "tunnel" }, (_, _) => false, "tunnel");
            Check("new-line draft: view-scoped default group preselects the group view",
                scoped.SelectedGroup == "tunnel", scoped.SelectedGroup ?? "");
            var fallback = RegisterDraft.ForNewLine(new[] { "tools" }, (_, _) => false, "ghost");
            Check("new-line draft: unknown default group falls back to the first existing group",
                fallback.SelectedGroup == "tools", fallback.SelectedGroup ?? "");

            // 4b. edit draft: field parsing, kind mapping,
            // the sub-table lock - the UI laws, pinned headlessly
            var runItem = new FlatItem
            {
                Id = "g/web", Group = "g", Name = "web", Run = "ssh",
                Args = new[] { "-N", "-L", "13390:127.0.0.1:63390" },
                Cwd = "D:\\old dir", Title = "old title", Mode = "console",
                Env = new Dictionary<string, string> { ["OLD"] = "1" },
                Status = new StatusSpec { Port = 22 },
            };
            var ed = RegisterDraft.ForEdit(runItem, new[] { "g" }, (_, _) => false);
            Check("edit draft: run-shaped entry prefilled, shape gate open",
                !ed.RunBacked && ed.StatusEditable && ed.RunText == "ssh"
                && ed.ArgsText == "-N\n-L\n13390:127.0.0.1:63390"
                && ed.EnvText == "OLD=1" && ed.IsPortKind && ed.PortText == "22"
                && !ed.HasErrors, ed.ErrorsText);
            ed.ArgsText = "-N\n-L\n13391:127.0.0.1:63390\n\n";
            ed.EnvText = "OLD=1\nTOKEN=abc\nbroken-line";
            Check("edit draft: malformed env line blocks the button live",
                ed.HasErrors && ed.ErrorsText.Contains(Strings.T("Register.ErrEnvLine")), ed.ErrorsText);
            ed.EnvText = "OLD=1\nTOKEN=abc";
            ed.StatusKindIndex = 3;
            ed.StatusProbeNameText = "node.exe";
            Check("edit draft: name+cmdline kind with a missing marker blocks the button",
                ed.HasErrors && ed.ErrorsText.Contains(Strings.T("Register.ErrProbePair")), ed.ErrorsText);
            ed.StatusCmdlineText = "web.mjs";
            ed.ModeText = "window";
            Check("edit draft: mode outside {console, clear} blocks the button",
                ed.HasErrors && ed.ErrorsText.Contains(Strings.T("Register.ErrModeValue")), ed.ErrorsText);
            ed.ModeText = "";
            var edPatch = ed.ToItemPatch();
            Check("edit draft: payload = final states + one status family member",
                edPatch.NewArgs is { } pa && pa.SequenceEqual(new[] { "-N", "-L", "13391:127.0.0.1:63390" })
                && edPatch.NewEnv is { } pe && pe["TOKEN"] == "abc" && pe["OLD"] == "1"
                && edPatch.NewMode == "" && edPatch.NewCwd == "D:\\old dir"
                && edPatch.StatusProbeName == "node.exe" && edPatch.StatusCmdline == "web.mjs"
                && edPatch.Port is null && !edPatch.ClearStatus, "patch fields");
            ed.StatusKindIndex = 0;
            Check("edit draft: none kind = ClearStatus travels, probe fields do not",
                ed.ToItemPatch() is { ClearStatus: true, Port: null, StatusProcess: null, StatusProbeName: null });

            var fileItem = new FlatItem
            {
                Id = "g/keep", Group = "g", Name = "keep", File = "C:\\x\\keep.cmd",
                StatusSubTable = true, Status = new StatusSpec { Port = 5 },
            };
            var edFile = RegisterDraft.ForEdit(fileItem, new[] { "g" }, (_, _) => false);
            Check("edit draft: file-backed entry = run/args hidden, sub-table status locked",
                edFile.RunBacked && edFile.StatusSubTable && !edFile.StatusEditable && edFile.IsPortKind
                && edFile.RunText.Length == 0 && edFile.ArgsText.Length == 0, edFile.ErrorsText);
            var filePatch = edFile.ToItemPatch();
            Check("edit draft: locked sub-table status sends no status setter at all",
                filePatch is { NewRun: null, NewArgs: null, Port: null, ClearStatus: false, StatusProcess: null, StatusProbeName: null, StatusCmdline: null }
                    && filePatch.NewDesc is { Length: 0 }, "patch fields");

            // 4c. edit draft hosting section: the toggle IS the declaration; after ids
            // validate against the known-id snapshot (unknown / self / malformed block
            // live), numbers validate their domains, and the payload carries the whole
            // final spec with the invisible mode member riding along.
            var hostedItem = new FlatItem
            {
                Id = "g/svc", Group = "g", Name = "svc", Run = "node svc.js",
                Hosting = new HostingSpec
                {
                    Mode = "session",
                    After = ["g/base"],
                    Delay = 2.5,
                    Restart = new RestartPolicy { Window = 30, Max = 1 },
                },
            };
            // Identity law: knownEntries carry uuids; an alias-form ref
            // prefills/validates by alias and resolves to the uuid at payload time.
            var baseEntry = new FlatItem { Id = "uuid-base", Group = "g", Name = "base", Run = "x.exe" };
            var hd = RegisterDraft.ForEdit(hostedItem, ["g"], (_, _) => false, [baseEntry, hostedItem]);
            Check("edit draft: hosted entry prefilled, declaration toggle on",
                hd.HostingDeclared && hd.HostingAfterText == "g/base" && hd.HostingDelayText == "2.5"
                && hd.HostingWindowText == "30" && hd.HostingMaxText == "1" && !hd.HasErrors,
                hd.ErrorsText);
            hd.HostingAfterText = "g/ghost";
            Check("edit draft: unknown after id blocks the button live",
                hd.HasErrors && hd.ErrorsText.Contains(Strings.T("Register.ErrHostingAfter", "g/ghost")),
                hd.ErrorsText);
            hd.HostingAfterText = "g/svc";
            Check("edit draft: self-reference after blocks the button",
                hd.HasErrors && hd.ErrorsText.Contains(Strings.T("Register.ErrHostingAfter", "g/svc")),
                hd.ErrorsText);
            hd.HostingAfterText = "noid";
            Check("edit draft: malformed after id (no group/name) blocks the button",
                hd.HasErrors, hd.ErrorsText);
            hd.HostingAfterText = "g/base";
            hd.HostingDelayText = "-1";
            var hdDelayBad = hd.HasErrors;
            hd.HostingDelayText = "abc";
            Check("edit draft: negative / non-numeric delay blocks the button",
                hdDelayBad && hd.HasErrors
                && hd.ErrorsText.Contains(Strings.T("Register.ErrHostingDelay")), hd.ErrorsText);
            hd.HostingDelayText = "";
            hd.HostingWindowText = "0";
            var hdWindowBad = hd.HasErrors;
            hd.HostingMaxText = "-2";
            Check("edit draft: restart window < 1 / max < 0 block the button",
                hdWindowBad && hd.HasErrors
                && hd.ErrorsText.Contains(Strings.T("Register.ErrHostingRestart")), hd.ErrorsText);
            hd.HostingWindowText = "";
            hd.HostingMaxText = "";
            var hdPatch = hd.ToItemPatch();
            Check("edit draft: hosting payload = final spec, invisible mode member rides along",
                hdPatch.NewHosting is { } hs && hs.Mode == "session" && hs.After is ["uuid-base"]
                && hs.Delay is null && hs.Restart is null && !hdPatch.ClearHosting,
                "patch fields");
            hd.HostingDeclared = false;
            Check("edit draft: unchecked toggle = ClearHosting, no spec travels",
                hd.ToItemPatch() is { ClearHosting: true, NewHosting: null });

            var plainItem = new FlatItem { Id = "g/plain", Group = "g", Name = "plain", Run = "x.exe" };
            var hdPlain = RegisterDraft.ForEdit(plainItem, ["g"], (_, _) => false, [plainItem]);
            Check("edit draft: unhosted entry starts unchecked (ClearHosting idempotent)",
                !hdPlain.HostingDeclared && hdPlain.ToItemPatch() is { ClearHosting: true, NewHosting: null });
            hdPlain.HostingDeclared = true;
            Check("edit draft: checked toggle with empty fields = declared, all defaults",
                hdPlain.ToItemPatch().NewHosting is { } es
                && es.Mode is null && es.After is null && es.Delay is null && es.Restart is null);

            // 5. CLI new: happy path + default name + empty-line refusal
            var nlHome = Path.Combine(nlDir, "home");
            var (no, ne, rn) = RunCli("new", "ssh -N -L 13390:127.0.0.1:63390 admin@host",
                "--group", "cli", "--config", nlManifest, "--home", nlHome);
            var (_, nlCliItems, _) = new ConfigStore(nlManifest).Get();
            Check("CLI: new = exit 0, run+args entry, --name defaults to the program",
                rn == 0 && nlCliItems.Any(i => i.Alias == "cli/ssh" && i.Run == "ssh"
                    && i.Args is { } ca && ca.SequenceEqual(new[] { "-N", "-L", "13390:127.0.0.1:63390", "admin@host" })),
                $"rc={rn}; {ne.Trim()}");
            var (_, ne2, rn2) = RunCli("new", "   ", "--group", "cli", "--config", nlManifest, "--home", nlHome);
            Check("CLI: new with a blank line = exit 1 + English code text",
                rn2 == 1 && ne2.Contains("command line is empty"), $"rc={rn2}; {ne2.Trim()}");
            var (_, ne4, rn4) = RunCli("new", "ssh -L 8080\n-x", "--group", "cli", "--config", nlManifest, "--home", nlHome);
            Check("CLI: new with an interior newline = exit 1 + single-line text",
                rn4 == 1 && ne4.Contains("must be a single line"), $"rc={rn4}; {ne4.Trim()}");
            var (_, _, rn3) = RunCli("new", "ssh", "--config", nlManifest, "--home", nlHome);
            Check("CLI: new without --group = exit 2 usage error", rn3 == 2);
        }
        catch (Exception e) { Check("new line: probe exception", false, e.Message); }
        finally { try { Directory.Delete(nlDir, true); } catch { } }

        // UI adapter: the repeater automation peer guard (RepeaterPeerGuard). In-process on
        // purpose - the defect is a plain managed NullReferenceException; only its delivery
        // (a native accessibility callback) needs a desktop, and that half stays with the
        // on-device checks. The fixture is the third-party repeater itself: no template,
        // no platform, just the control and the peer the platform would get.
        // What this cannot pin: that the panel really calls the tree pass after its layout
        // passes (it needs a layout root) and that a populated repeater still reports its
        // rows (it needs the realization machinery) - both are on-device reads.
        try
        {
            Check("ui guard: the peer cache this guard seeds exists on this Avalonia build",
                RepeaterPeerGuard.Available,
                "Control._automationPeer not found, the guarded peer cannot be installed (see RepeaterPeerGuard)");

            // A tree pass guards what it can reach two ways: a repeater nested below the
            // root, and the root itself when it is a repeater.
            var host = new Avalonia.Controls.Panel();
            var guardedRepeater = new FluentAvalonia.UI.Controls.FAItemsRepeater();
            host.Children.Add(guardedRepeater);
            var rootRepeater = new FluentAvalonia.UI.Controls.FAItemsRepeater();
            RepeaterPeerGuard.GuardTree(host);
            RepeaterPeerGuard.GuardTree(rootRepeater);
            Check("ui guard: a tree pass hands every repeater it reaches the guarded peer before any read",
                ControlAutomationPeer.CreatePeerForElement(guardedRepeater) is RepeaterPeerGuard.GuardedPeer
                && ControlAutomationPeer.CreatePeerForElement(rootRepeater) is RepeaterPeerGuard.GuardedPeer);

            var answered = TryReadChildren(guardedRepeater);
            Check("ui guard: an empty repeater answers an empty children list instead of throwing",
                answered.Error is null && answered.Children.Count == 0,
                answered.Error ?? $"{answered.Children.Count} children");

            // Guarding the same repeater again is a no-op: the peer identity must not
            // change under the platform (it holds the peer it was handed).
            var guardedPeer = ControlAutomationPeer.CreatePeerForElement(guardedRepeater);
            RepeaterPeerGuard.Guard(guardedRepeater);
            Check("ui guard: guarding again keeps the peer the platform already holds",
                ReferenceEquals(guardedPeer, ControlAutomationPeer.CreatePeerForElement(guardedRepeater)));

            // A peer the platform created first is left alone and reported on the failure
            // channel: swapping it would strand the peer the platform holds. Stderr is
            // captured so the diagnostic under test does not read as a suite failure.
            var lateRepeater = new FluentAvalonia.UI.Controls.FAItemsRepeater();
            TryReadChildren(lateRepeater);   // the throwing read is what created the third-party peer
            var latePeerBefore = ControlAutomationPeer.CreatePeerForElement(lateRepeater);
            var (guardedLate, report) = CaptureStderr(() => RepeaterPeerGuard.Guard(lateRepeater));
            Check("ui guard: a repeater whose peer the platform created first is not swapped",
                !guardedLate
                && ReferenceEquals(latePeerBefore, ControlAutomationPeer.CreatePeerForElement(lateRepeater))
                && latePeerBefore is not RepeaterPeerGuard.GuardedPeer);
            Check("ui guard: the skipped list is named on the failure channel",
                report.Contains("accessibility guard skipped", StringComparison.Ordinal), report.Trim());

            // Control for the probe itself: the unguarded third-party peer is what throws.
            // When this flips (a FluentAvalonia release carries the upstream fix), the guard
            // in RepeaterPeerGuard has become redundant and should be dropped.
            var bare = TryReadChildren(new FluentAvalonia.UI.Controls.FAItemsRepeater());
            Check("ui guard: without the guard the third-party peer is the one that throws (upstream FluentAvalonia#773)",
                bare.Error is not null, "no error - the third-party peer has been fixed upstream, drop RepeaterPeerGuard");
        }
        catch (Exception e) { Check("ui guard: probe exception", false, e.ToString()); }

        // UI adapter: the tray's global captions follow the UI culture. The tray menu lives
        // outside any visual root, so the language switch reaches it only through
        // Tray.RefreshLanguage rebuilding from the resource table - a literal in the menu
        // code is culture-invariant and ignores the switch (seen on a Mac whose panel was
        // English under a Chinese tray). Read under two cultures the captions must differ,
        // and an unresolved key answers the same under both, so this also catches a missing
        // or renamed key.
        try
        {
            var cultureBefore = System.Globalization.CultureInfo.CurrentUICulture;
            (string Open, string Reload, string Exit) zh, neutral;
            try
            {
                System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("zh-CN");
                zh = TrayController.GlobalCaptions();
                System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
                neutral = TrayController.GlobalCaptions();
            }
            finally { System.Globalization.CultureInfo.CurrentUICulture = cultureBefore; }

            Check("ui strings: the tray captions follow the UI culture (zh-CN differs from the neutral table)",
                zh.Open != neutral.Open && zh.Reload != neutral.Reload && zh.Exit != neutral.Exit,
                $"zh-CN = {zh.Open} / {zh.Reload} / {zh.Exit}; neutral = {neutral.Open} / {neutral.Reload} / {neutral.Exit}");
        }
        catch (Exception e) { Check("ui strings: probe exception", false, e.ToString()); }

        // UI adapter: a missing manifest reads as a hint, not as a parse failure - the
        // banner sentence comes from the resource table keyed by the code (seen on a Mac
        // with a fresh home: the bar opened with the parse-failure sentence). Each table
        // must answer on its own: a missing or renamed key falls back to the
        // developer-English Describe() under that culture.
        try
        {
            var hintPath = "/fresh/home/.launcher-board/launchers.toml";
            var hintFailure = new Failure(FailureCode.ManifestNotFound, Detail: hintPath);
            var hintCultureBefore = System.Globalization.CultureInfo.CurrentUICulture;
            string zhHint, neutralHint;
            try
            {
                System.Globalization.CultureInfo.CurrentUICulture = new System.Globalization.CultureInfo("zh-CN");
                zhHint = FailureText.Text(hintFailure);
                System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
                neutralHint = FailureText.Text(hintFailure);
            }
            finally { System.Globalization.CultureInfo.CurrentUICulture = hintCultureBefore; }

            Check("ui strings: a missing manifest renders as a hint that names the path, from both tables",
                zhHint != neutralHint && zhHint.Contains(hintPath) && neutralHint.Contains(hintPath)
                && zhHint != hintFailure.Describe() && neutralHint != hintFailure.Describe(),
                $"zh-CN = {zhHint}; neutral = {neutralHint}");
        }
        catch (Exception e) { Check("ui strings: probe exception", false, e.ToString()); }

        // UI adapter: the tray menu leads with the open-panel item. On macOS the status
        // item opens this menu and nothing else, so that item is the only way into the
        // panel and no entry list may push it down. Built in-process on a bare NativeMenu
        // (no tray, no application) with one pinned entry inside one group; the empty
        // manifest is the other shape - its menu must not carry two separators in a row.
        try
        {
            var trayMenuDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-tray-menu-{Guid.NewGuid():N}");
            Directory.CreateDirectory(trayMenuDir);
            try
            {
                var trayMenuPath = Path.Combine(trayMenuDir, "launchers.toml");
                File.WriteAllText(trayMenuPath, "[[groups]]\nname = \"web\"\n  [[groups.items]]\n  name = \"one\"\n  run = \"true\"\n");
                var trayMenuStore = new ConfigStore(trayMenuPath);
                var trayMenuPins = new PinStore(Path.Combine(trayMenuDir, "pins.json"));
                var trayMenuBoard = new TrayController(trayMenuStore, new StatusService(trayMenuStore, Platform.Current), trayMenuPins);
                var (_, trayMenuItems, _) = trayMenuStore.Get();
                trayMenuPins.Toggle(trayMenuItems[0].Id);
                var (openCaption2, reloadCaption2, exitCaption2) = TrayController.GlobalCaptions();

                var fullMenu = new Avalonia.Controls.NativeMenu();
                trayMenuBoard.RebuildMenu(fullMenu);
                var fullHeads = MenuHeads(fullMenu);
                Check("ui tray: open panel leads the menu, the pinned entry and the group follow, reload and exit close it",
                    fullHeads.Length == 8
                    && fullHeads[0] == openCaption2 && fullHeads[1] == "<sep>"
                    && fullHeads[2].EndsWith(" one", StringComparison.Ordinal)
                    && fullHeads[3] == "<sep>" && fullHeads[4] == "web" && fullHeads[5] == "<sep>"
                    && fullHeads[6] == reloadCaption2 && fullHeads[7] == exitCaption2
                    && fullHeads.Count(h => h == openCaption2) == 1,
                    string.Join(" | ", fullHeads));

                var emptyMenu = new Avalonia.Controls.NativeMenu();
                File.WriteAllText(trayMenuPath, "");
                trayMenuBoard.RebuildMenu(emptyMenu);
                var emptyHeads = MenuHeads(emptyMenu);
                Check("ui tray: an empty manifest still leads with open panel and shows no doubled separator",
                    emptyHeads.SequenceEqual(new[] { openCaption2, "<sep>", reloadCaption2, exitCaption2 }),
                    string.Join(" | ", emptyHeads));
            }
            finally { try { Directory.Delete(trayMenuDir, true); } catch { } }
        }
        catch (Exception e) { Check("ui tray: probe exception", false, e.ToString()); }

        // UI adapter: an explanatory tooltip on a disabled control needs ShowOnDisabled.
        // Avalonia's ToolTipService skips a disabled control unless it carries that flag,
        // so a plain SetTip never shows - the greyed Embedded launch item sat unexplained
        // on the Mac for exactly that reason. Pinned on bare controls (no window, no
        // platform); the source guard further down keeps every tooltip attached from
        // code in UI/ routed through the one helper. What this cannot pin: that the tip
        // really opens on a real hover - that read stays with the on-device checks.
        try
        {
            var hintItem = new Avalonia.Controls.MenuItem { Header = "embed", IsEnabled = false };
            DisabledHint.Set(hintItem, "why not");
            var hintButton = new Avalonia.Controls.Button { IsEnabled = false };
            DisabledHint.Set(hintButton, "why not");
            Check("ui hint: a disabled control's explanatory tooltip carries ShowOnDisabled (the service skips a disabled control without it)",
                Avalonia.Controls.ToolTip.GetTip(hintItem) as string == "why not" && Avalonia.Controls.ToolTip.GetShowOnDisabled(hintItem)
                && Avalonia.Controls.ToolTip.GetTip(hintButton) as string == "why not" && Avalonia.Controls.ToolTip.GetShowOnDisabled(hintButton),
                $"item: tip={Avalonia.Controls.ToolTip.GetTip(hintItem)} showOnDisabled={Avalonia.Controls.ToolTip.GetShowOnDisabled(hintItem)}; " +
                $"button: tip={Avalonia.Controls.ToolTip.GetTip(hintButton)} showOnDisabled={Avalonia.Controls.ToolTip.GetShowOnDisabled(hintButton)}");

            var plainItem = new Avalonia.Controls.MenuItem { IsEnabled = false };
            var clearedItem = new Avalonia.Controls.MenuItem { IsEnabled = false };
            DisabledHint.Set(clearedItem, null);
            Check("ui hint: a control without a hint keeps the flag off, and clearing a hint clears the flag with it",
                Avalonia.Controls.ToolTip.GetTip(plainItem) is null && !Avalonia.Controls.ToolTip.GetShowOnDisabled(plainItem)
                && Avalonia.Controls.ToolTip.GetTip(clearedItem) is null && !Avalonia.Controls.ToolTip.GetShowOnDisabled(clearedItem),
                "ShowOnDisabled left on where no hint is");
        }
        catch (Exception e) { Check("ui hint: probe exception", false, e.ToString()); }

        // Architecture guard: the core must stay framework-free. Engine/ and
        // Model/ sources may not pull in Avalonia - a `using Avalonia` directive or an
        // `Avalonia.`-qualified reference is a violation. Source-level scan on purpose: in a
        // single assembly reflection cannot see namespace-scoped dependencies. Prose mentions
        // in comments ("Avalonia 无终端控件") do not match and are allowed. Skipped when the
        // source tree is absent (published exe) - verify is an in-repo self-test by design.
        var coreRoot = Path.Combine(Path.GetDirectoryName(cfgPath)!, "src", "LauncherBoard");
        if (Directory.Exists(Path.Combine(coreRoot, "Engine")))
        {
            var offenders = new List<string>();
            foreach (var sub in new[] { "Engine", "Model" })
                foreach (var f in Directory.EnumerateFiles(Path.Combine(coreRoot, sub), "*.cs", SearchOption.AllDirectories))
                    foreach (var srcLine in File.ReadLines(f))
                        if (srcLine.Contains("using Avalonia", StringComparison.Ordinal)
                            || srcLine.Contains("Avalonia.", StringComparison.Ordinal))
                        {
                            offenders.Add($"{sub}/{Path.GetFileName(f)}: {srcLine.Trim()}");
                            break;
                        }
            Check("arch guard: Engine/Model sources free of Avalonia references (core purity)",
                offenders.Count == 0, string.Join(" | ", offenders.Take(3)));
        }
        else Check("arch guard: source tree absent (published tree), purity probe skipped", true);

        // Zero-CJK guard: string literals outside UI/
        // carry no CJK - failures speak Failure codes, status notes speak StatusNote codes,
        // logs and exception messages speak developer English. UI/ is the language adapter:
        // its Chinese render tables (FailureText / StatusText) and XAML-facing strings are
        // the whole point, so the subtree is exempt; console/log lines inside UI were swept
        // English too but stay unguarded (convention, not lexable rule). Comments are exempt
        // (comment language law: existing prose is not retroactively rewritten). Same
        // source-scan skeleton as the Avalonia purity probe; skipped on the published tree
        // for the same reason.
        if (Directory.Exists(Path.Combine(coreRoot, "Engine")))
        {
            var cjk = new List<string>();
            foreach (var f in Directory.EnumerateFiles(coreRoot, "*.cs", SearchOption.AllDirectories))
            {
                if (Path.GetRelativePath(coreRoot, f).StartsWith("UI", StringComparison.Ordinal)) continue;
                var hit = FirstCjkLiteral(f);
                if (hit is not null) cjk.Add($"{Path.GetRelativePath(coreRoot, f)}: {hit}");
            }
            Check("arch guard: non-UI sources carry zero CJK string literals (core speaks codes)",
                cjk.Count == 0, string.Join(" | ", cjk.Take(3)));
        }
        else Check("arch guard: source tree absent (published tree), CJK probe skipped", true);

        // UI adapter, source half of the disabled-hint probe: a tooltip attached from
        // code goes through DisabledHint only. A direct ToolTip.SetTip is how the
        // greyed item comes back unexplained - the flag that lets the tooltip service
        // show it on a disabled control lives in that one helper. ToolTip.Tip bindings
        // in XAML (enabled controls) are not affected. Same source-scan skeleton as the
        // architecture guards, skipped on the published tree for the same reason.
        if (Directory.Exists(Path.Combine(coreRoot, "UI")))
        {
            var directTips = new List<string>();
            foreach (var f in Directory.EnumerateFiles(Path.Combine(coreRoot, "UI"), "*.cs", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(f) == "DisabledHint.cs") continue;
                foreach (var srcLine in File.ReadLines(f))
                    if (srcLine.Contains("ToolTip.SetTip(", StringComparison.Ordinal))
                    {
                        directTips.Add($"UI/{Path.GetFileName(f)}: {srcLine.Trim()}");
                        break;
                    }
            }
            Check("ui hint: UI sources attach tooltips from code only through DisabledHint (no direct ToolTip.SetTip)",
                directTips.Count == 0, string.Join(" | ", directTips.Take(3)));
        }
        else Check("ui hint: source tree absent (published tree), SetTip guard skipped", true);

        // Hosting declaration schema: the block
        // is inline-table-only with strict keys from day one. Unknown keys at both levels,
        // the sub-table form, bad mode/delay/restart values, dangling after references and
        // after-cycles all refuse the entry (load-time drop, same report semantics as the
        // other structural errors). Entries without hosting are zero-change by construction
        // (the whole suite above is the regression net for that baseline).
        {
            var (hItems, hErrs) = ConfigStore.ParseText(string.Join("\r\n", new[]
            {
                "[[groups]]",
                "name = \"web\"",
                "",
                "  [[groups.items]]",
                "  name = \"api\"",
                "  run = \"node api.js\"",
                "  hosting = { mode = \"session\", delay = 5, restart = { window = 60, max = 3 } }",
                "",
                "  [[groups.items]]",
                "  name = \"front\"",
                "  run = \"node front.js\"",
                "  hosting = { after = [\"web/api\"], delay = 2 }",
                "",
                "  [[groups.items]]",
                "  name = \"plain\"",
                "  run = \"node other.js\"",
            }) + "\r\n");
            Check("hosting: valid declarations bind (mode/after/delay/restart), plain entry untouched",
                hErrs.Count == 0 && hItems.Count == 3
                    && hItems.First(i => i.Alias == "web/api").Hosting is { } ha && ha.Mode == "session" && ha.Delay == 5
                    && ha.Restart is { } hr && hr.Window == 60 && hr.Max == 3
                    && hItems.First(i => i.Alias == "web/front").Hosting?.After is { } af && af[0] == "web/api"
                    && hItems.First(i => i.Alias == "web/plain").Hosting is null,
                $"errs={hErrs.Count} items={hItems.Count}");

            var (uItems, uErrs) = ConfigStore.ParseText(
                "[[groups]]\r\nname = \"g\"\r\n\r\n  [[groups.items]]\r\n  name = \"a\"\r\n  run = \"x.exe\"\r\n  hosting = { mode = \"session\", typo = 1 }\r\n");
            Check("hosting: unknown top-level key refused (entry dropped)",
                uItems.Count == 0 && uErrs.Count == 1 && uErrs[0].Code == FailureCode.HostingUnknownField
                    && uErrs[0].Detail == "typo", string.Join(" | ", uErrs.Select(e => e.Describe())));

            var (rItems, rErrs) = ConfigStore.ParseText(
                "[[groups]]\r\nname = \"g\"\r\n\r\n  [[groups.items]]\r\n  name = \"a\"\r\n  run = \"x.exe\"\r\n  hosting = { restart = { window = 60, maxx = 3 } }\r\n");
            Check("hosting: unknown restart key refused",
                rItems.Count == 0 && rErrs.Count == 1 && rErrs[0].Code == FailureCode.HostingUnknownField
                    && rErrs[0].Detail == "restart.maxx", string.Join(" | ", rErrs.Select(e => e.Describe())));

            var (sItems, sErrs) = ConfigStore.ParseText(
                "[[groups]]\r\nname = \"g\"\r\n\r\n  [[groups.items]]\r\n  name = \"a\"\r\n  run = \"x.exe\"\r\n  hosting = { mode = \"session\" }\r\n\r\n  [groups.items.hosting]\r\n  mode = \"session\"\r\n");
            Check("hosting: sub-table form refused (write seam cannot move it)",
                sItems.Count == 0 && sErrs.Count == 1 && sErrs[0].Code == FailureCode.HostingSubTableForm,
                string.Join(" | ", sErrs.Select(e => e.Describe())));

            var (mItems, mErrs) = ConfigStore.ParseText(
                "[[groups]]\r\nname = \"g\"\r\n\r\n  [[groups.items]]\r\n  name = \"a\"\r\n  run = \"x.exe\"\r\n  hosting = { mode = \"service\" }\r\n");
            Check("hosting: mode outside {session} refused in phase 1",
                mItems.Count == 0 && mErrs.Count == 1 && mErrs[0].Code == FailureCode.HostingModeInvalid,
                string.Join(" | ", mErrs.Select(e => e.Describe())));

            var (dItems, dErrs) = ConfigStore.ParseText(
                "[[groups]]\r\nname = \"g\"\r\n\r\n  [[groups.items]]\r\n  name = \"a\"\r\n  run = \"x.exe\"\r\n  hosting = { delay = -1 }\r\n");
            Check("hosting: negative delay refused",
                dItems.Count == 0 && dErrs.Count == 1 && dErrs[0].Code == FailureCode.HostingDelayInvalid,
                string.Join(" | ", dErrs.Select(e => e.Describe())));

            var (wItems, wErrs) = ConfigStore.ParseText(
                "[[groups]]\r\nname = \"g\"\r\n\r\n  [[groups.items]]\r\n  name = \"a\"\r\n  run = \"x.exe\"\r\n  hosting = { restart = { window = 0, max = 3 } }\r\n");
            Check("hosting: restart window < 1s refused",
                wItems.Count == 0 && wErrs.Count == 1 && wErrs[0].Code == FailureCode.HostingRestartInvalid,
                string.Join(" | ", wErrs.Select(e => e.Describe())));

            var (gItems, gErrs) = ConfigStore.ParseText(string.Join("\r\n", new[]
            {
                "[[groups]]",
                "name = \"g\"",
                "",
                "  [[groups.items]]",
                "  name = \"a\"",
                "  run = \"x.exe\"",
                "  hosting = { after = [\"g/ghost\"] }",
                "",
                "  [[groups.items]]",
                "  name = \"b\"",
                "  run = \"y.exe\"",
                "  hosting = { after = [\"g/b\"] }",
            }) + "\r\n");
            Check("hosting: dangling after refused, self-reference refused (2 errors)",
                gItems.Count == 0 && gErrs.Count == 2
                    && gErrs.Any(e => e.Code == FailureCode.HostingDanglingAfter && e.Detail == "g/ghost")
                    && gErrs.Any(e => e.Code == FailureCode.HostingCycle),
                string.Join(" | ", gErrs.Select(e => e.Describe())));

            var (cItems, cErrs) = ConfigStore.ParseText(string.Join("\r\n", new[]
            {
                "[[groups]]",
                "name = \"g\"",
                "",
                "  [[groups.items]]",
                "  name = \"a\"",
                "  run = \"x.exe\"",
                "  hosting = { after = [\"g/b\"] }",
                "",
                "  [[groups.items]]",
                "  name = \"b\"",
                "  run = \"y.exe\"",
                "  hosting = { after = [\"g/a\"] }",
            }) + "\r\n");
            Check("hosting: two-entry after-cycle refused",
                cItems.Count == 0 && cErrs.Count == 1 && cErrs[0].Code == FailureCode.HostingCycle
                    && (cErrs[0].Detail ?? "").Contains("g/a") && (cErrs[0].Detail ?? "").Contains("g/b"),
                string.Join(" | ", cErrs.Select(e => e.Describe())));
        }

        // Hosting declaration editing through the write seam: whole-value inline swap
        // (the block's only legal form), fresh-key insert at the canonical slot, removal,
        // domain refusals with bytes untouched, the product self-check backstop for a
        // dangling after, the sub-table refusal, and the save-heals law for unknown keys.
        // Same byte-exact oracle discipline as the item editor probes.
        {
            var heDir = Path.Combine(Path.GetTempPath(), $"launcher-board-verify-hosting-edit-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(heDir);
                var heManifest = Path.Combine(heDir, "launchers.toml");
                var heOrig = string.Join("\r\n", new[]
                {
                    "[[groups]]",
                    "name = \"web\"",
                    "",
                    "  [[groups.items]]",
                    "  name = \"api\"",
                    "  run = \"node api.js\"",
                    "  status = { port = 8080 }",
                    "  embed = false",
                    "  enabled = true",
                    "",
                    "  [[groups.items]]",
                    "  name = \"front\"",
                    "  run = \"node front.js\"",
                    "  hosting = { mode = \"session\", delay = 2 }   # keep me",
                    "",
                    "  [[groups.items]]",
                    "  name = \"plain\"",
                    "  run = \"node other.js\"",
                }) + "\r\n";
                File.WriteAllText(heManifest, heOrig);

                // HE1: fresh declaration on an unhosted entry - the line lands at the
                // canonical slot (behind embed, ahead of enabled), every other byte identical
                ManifestWriter.UpdateItem(heManifest, "web", "api", new ItemPatch(NewHosting: new HostingSpec
                {
                    Mode = "session",
                    After = ["web/front"],
                    Delay = 5,
                    Restart = new RestartPolicy { Window = 60, Max = 3 },
                }));
                var heLines = heOrig.Split("\r\n");
                var embedIdx = Array.IndexOf(heLines, "  embed = false");
                var expectHE1 = Splice(heLines, embedIdx,
                    ["  hosting = { mode = \"session\", after = [\"web/front\"], delay = 5, restart = { window = 60, max = 3 } }"]);
                var gotHE1 = File.ReadAllText(heManifest);
                Check("hosting edit: fresh declaration lands at the canonical slot, bytes elsewhere identical",
                    gotHE1 == expectHE1, FirstDiff(expectHE1, gotHE1));

                // HE2: whole-value swap regenerates exactly the value region - the line
                // comment and spacing behind it ride the EOL trivia
                ManifestWriter.UpdateItem(heManifest, "web", "front",
                    new ItemPatch(NewHosting: new HostingSpec { Delay = 3 }));
                var expectHE2 = expectHE1.Replace(
                    "hosting = { mode = \"session\", delay = 2 }   # keep me",
                    "hosting = { delay = 3 }   # keep me");
                var gotHE2 = File.ReadAllText(heManifest);
                Check("hosting edit: whole-value swap keeps the line comment (value region only)",
                    gotHE2 == expectHE2, FirstDiff(expectHE2, gotHE2));

                // HE3: the store reads both edited declarations clean
                var (_, heItems3, heErrs3) = new ConfigStore(heManifest).Get();
                Check("hosting edit: swapped declarations load clean with the new members",
                    heErrs3.Count == 0
                    && heItems3.First(i => i.Alias == "web/front").Hosting is { Delay: 3, Mode: null }
                    && heItems3.First(i => i.Alias == "web/api").Hosting?.After is ["web/front"],
                    $"errs={heErrs3.Count}");

                // HE4: clear removes exactly the hosting line (comment included)
                ManifestWriter.UpdateItem(heManifest, "web", "front", new ItemPatch(ClearHosting: true));
                var he4Lines = expectHE2.Split("\r\n");
                var expectHE4 = string.Join("\r\n",
                    he4Lines.Where(l => l != "  hosting = { delay = 3 }   # keep me"));
                var gotHE4 = File.ReadAllText(heManifest);
                Check("hosting edit: clear = exactly the hosting line removed",
                    gotHE4 == expectHE4, FirstDiff(expectHE4, gotHE4));

                // HE5: member-domain refusals are clean Failure codes, bytes untouched
                var beforeHE5 = File.ReadAllBytes(heManifest);
                var he5Failures = new List<FailureCode>();
                foreach (var bad in new[]
                {
                    new ItemPatch(NewHosting: new HostingSpec { Mode = "service" }),
                    new ItemPatch(NewHosting: new HostingSpec { Delay = -1 }),
                    new ItemPatch(NewHosting: new HostingSpec { Restart = new RestartPolicy { Window = 0, Max = 3 } }),
                })
                    try { ManifestWriter.UpdateItem(heManifest, "web", "api", bad); }
                    catch (ManifestWriteException ex) { he5Failures.Add(ex.Failure.Code); }
                Check("hosting edit: bad mode/delay/restart refused with the hosting codes, file untouched",
                    he5Failures.SequenceEqual(new[]
                    {
                        FailureCode.HostingModeInvalid, FailureCode.HostingDelayInvalid, FailureCode.HostingRestartInvalid,
                    }) && File.ReadAllBytes(heManifest).SequenceEqual(beforeHE5),
                    string.Join(" | ", he5Failures));

                // HE6: a dangling after never lands - the product self-check backstop
                Failure? he6Failure = null;
                try
                {
                    ManifestWriter.UpdateItem(heManifest, "web", "plain",
                        new ItemPatch(NewHosting: new HostingSpec { After = ["web/ghost"] }));
                }
                catch (ManifestWriteException ex) { he6Failure = ex.Failure; }
                Check("hosting edit: dangling after refused by the product self-check, file untouched",
                    he6Failure?.Code == FailureCode.ManifestSelfCheckFailed
                    && File.ReadAllBytes(heManifest).SequenceEqual(beforeHE5),
                    he6Failure?.Describe() ?? "no refusal");

                // HE7: the sub-table shape refuses a setter instead of clobbering it
                var heSub = Path.Combine(heDir, "sub.toml");
                File.WriteAllText(heSub, string.Join("\r\n", new[]
                {
                    "[[groups]]",
                    "name = \"g\"",
                    "",
                    "  [[groups.items]]",
                    "  name = \"a\"",
                    "  run = \"x.exe\"",
                    "",
                    "  [groups.items.hosting]",
                    "  mode = \"session\"",
                }) + "\r\n");
                var he7Before = File.ReadAllBytes(heSub);
                Failure? he7Failure = null;
                try
                {
                    ManifestWriter.UpdateItem(heSub, "g", "a",
                        new ItemPatch(NewHosting: new HostingSpec { Delay = 1 }));
                }
                catch (ManifestWriteException ex) { he7Failure = ex.Failure; }
                Check("hosting edit: sub-table form refused (HostingSubTableForm), file untouched",
                    he7Failure?.Code == FailureCode.HostingSubTableForm
                    && File.ReadAllBytes(heSub).SequenceEqual(he7Before),
                    he7Failure?.Describe() ?? "no refusal");

                // HE8: unknown inline keys heal in the rewrite (save-heals, same law as
                // the status extras)
                var heUnknown = Path.Combine(heDir, "unknown.toml");
                File.WriteAllText(heUnknown, string.Join("\r\n", new[]
                {
                    "[[groups]]",
                    "name = \"g\"",
                    "",
                    "  [[groups.items]]",
                    "  name = \"a\"",
                    "  run = \"x.exe\"",
                    "  hosting = { mode = \"session\", typo = 1 }",
                }) + "\r\n");
                ManifestWriter.UpdateItem(heUnknown, "g", "a",
                    new ItemPatch(NewHosting: new HostingSpec { Mode = "session", Delay = 4 }));
                var he8Got = File.ReadAllText(heUnknown);
                var (_, he8Items, he8Errs) = new ConfigStore(heUnknown).Get();
                Check("hosting edit: unknown inline keys vanish in the house-shape rewrite (save heals)",
                    he8Got.Contains("hosting = { mode = \"session\", delay = 4 }") && !he8Got.Contains("typo")
                    && he8Errs.Count == 0 && he8Items.Count == 1 && he8Items[0].Hosting is { Delay: 4 },
                    FirstDiff("hosting = { mode = \"session\", delay = 4 }", he8Got));
            }
            catch (Exception e) { Check("hosting edit: probe exception", false, e.Message); }
            finally { try { Directory.Delete(heDir, true); } catch { } }
        }

        // HostRunner cores: the limiter and the
        // ordering sort are pure and probed here; the suspended three-step spawn recipe runs
        // live against cmd /c exit 7 (fast, headless, no manifest involved). Non-Windows skips
        // the live part the same way the published-tree probes do.
        {
            var t0 = DateTimeOffset.Now;
            var lim = new RestartLimiter(60, 3);
            var withinWindow = lim.TryRestart(t0) && lim.TryRestart(t0.AddSeconds(1)) && lim.TryRestart(t0.AddSeconds(2));
            var fourth = lim.TryRestart(t0.AddSeconds(3)); // 4th crash inside the window: refused, GAVE UP set
            var gaveUp = !fourth && lim.Exhausted;
            var lim2 = new RestartLimiter(60, 3);
            lim2.TryRestart(t0); lim2.TryRestart(t0.AddSeconds(1));
            var pruned = lim2.TryRestart(t0.AddSeconds(61)); // first restart aged out of the rolling window
            var reset = new RestartLimiter(60, 3);
            reset.TryRestart(t0); reset.TryRestart(t0.AddSeconds(1)); reset.TryRestart(t0.AddSeconds(2));
            var fourthR = reset.TryRestart(t0.AddSeconds(3));
            var wasOut = !fourthR && reset.Exhausted;
            reset.Reset(); // reset-failed twin: manual start clears the terminal state
            var afterReset = !reset.Exhausted && reset.TryRestart(t0.AddSeconds(4));
            var limOff = new RestartLimiter(60, 0); // max = 0: machine off, no restart AND no GAVE UP state
            var offOk = !limOff.Enabled && !limOff.TryRestart(t0) && !limOff.Exhausted;
            Check("hosting runner: limiter = rolling window/count, GAVE UP, reset twin, prune, off",
                withinWindow && gaveUp && pruned && wasOut && afterReset && offOk,
                $"within={withinWindow} gaveUp={gaveUp} pruned={pruned} wasOut={wasOut} afterReset={afterReset} off={offOk}");

            FlatItem Mk(string id, string[] after) => new FlatItem
            {
                Id = id, Group = "g", Name = id.Split('/')[1],
                Hosting = new HostingSpec { After = after.ToList() },
            };
            var chain = HostingOrder.Sort(new List<FlatItem> { Mk("g/a", ["g/b"]), Mk("g/b", ["g/c"]), Mk("g/c", []) })!;
            Check("hosting runner: after-graph topo order (c before b before a)",
                chain.Select(i => i.Id).SequenceEqual(new[] { "g/c", "g/b", "g/a" }),
                string.Join(",", chain.Select(i => i.Id)));
            Check("hosting runner: cycle -> null (belt over load validation)",
                HostingOrder.Sort(new List<FlatItem> { Mk("g/a", ["g/b"]), Mk("g/b", ["g/a"]) }) is null);
            var mixed = HostingOrder.Sort(new List<FlatItem> { Mk("g/a", ["plain/b"]), Mk("g/b", ["g/a"]) })!;
            Check("hosting runner: edge to a non-hosted entry is a dead end (b still orders after a)",
                mixed.Select(i => i.Id).SequenceEqual(new[] { "g/a", "g/b" }),
                string.Join(",", mixed.Select(i => i.Id)));

            if (OperatingSystem.IsWindows())
            {
                // recipe live in the product binary: suspended three-step + kill-on-close job,
                // child = cmd /c exit 7 (instant, headless); exit code must survive the job round-trip
                var job = HostRunner.Native.CreateJobObjectW(IntPtr.Zero, null);
                var recipeOk = false;
                var detail = "";
                try
                {
                    if (job == IntPtr.Zero) throw new InvalidOperationException("CreateJobObjectW failed");
                    var info = new HostRunner.Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.BasicLimitInformation.LimitFlags = HostRunner.Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                    if (!HostRunner.Native.SetInformationJobObject(job, 9, ref info, System.Runtime.InteropServices.Marshal.SizeOf(info)))
                        throw new InvalidOperationException("SetInformationJobObject failed");
                    var spawn = HostRunner.Native.SpawnSuspended("cmd /c exit 7", null, IntPtr.Zero,
                        HostRunner.Native.CREATE_SUSPENDED | HostRunner.Native.CREATE_NO_WINDOW);
                    var assign = HostRunner.Native.AssignProcessToJobObject(job, spawn.hProcess);
                    HostRunner.Native.ResumeThread(spawn.hThread);
                    HostRunner.Native.CloseHandle(spawn.hThread);
                    var wait = HostRunner.Native.WaitForSingleObject(spawn.hProcess, 10000);
                    HostRunner.Native.GetExitCodeProcess(spawn.hProcess, out var code);
                    recipeOk = assign && wait == 0 && code == 7;
                    detail = $"assign={assign} wait={wait} code={code}";
                    HostRunner.Native.CloseHandle(spawn.hProcess);
                }
                catch (Exception e) { detail = e.Message; }
                finally { if (job != IntPtr.Zero) HostRunner.Native.CloseHandle(job); }
                Check("hosting runner: suspended three-step + job, exit code intact",
                    recipeOk, detail);
            }
            else Check("hosting runner: spawn recipe probe skipped (non-Windows)", true);

            // HostingBridge: verb dispatch guards + a real server/client round trip
            // over a random pipe name against a real HostRunner (start a long headless ping, stop
            // it through the bridge - the kill-on-close job guarantees cleanup even on failure).
            Check("hosting bridge: pipe name carries the profile suffix (Mutex convention)",
                HostingBridge.PipeNameFor(null) == @"Local\launcher-board.hosting"
                    && HostingBridge.PipeNameFor("dev") == @"Local\launcher-board.hosting.dev");

            IHostRunner fake = new BridgeProbeRunner();
            var (vSettings, vItems, _) = new ConfigStore(ConfigLocator.ResolveInRepo("launchers.test.toml")).Get();
            var snap = (Func<(Settings, IReadOnlyList<FlatItem>, IReadOnlyList<Failure>)>)(() =>
                (vSettings, vItems, (IReadOnlyList<Failure>)Array.Empty<Failure>()));
            var noDecl = vItems.First(i => i.Hosting is null).Id; // a real fixture id, declared nowhere
            // hostingSupported: true keeps the dispatch table probed on every OS - the
            // platform refusal (the default fact where hosting is absent) is probed below
            var miss = HostingBridge.Handle(fake, snap, "start ghost/none", hostingSupported: true);
            var nodecl = HostingBridge.Handle(fake, snap, $"start {noDecl}", hostingSupported: true); // real entry, no declaration
            var badverb = HostingBridge.Handle(fake, snap, $"dance {noDecl}", hostingSupported: true);
            var badcmd = HostingBridge.Handle(fake, snap, "start", hostingSupported: true);
            Check("hosting bridge dispatch: unknown id / no-declaration / bad verb / bad command all err",
                miss.StartsWith("err entry 'ghost/none' not found", StringComparison.Ordinal)
                    && nodecl.Contains("no hosting declaration") && badverb.Contains("unknown verb")
                    && badcmd.StartsWith("err usage", StringComparison.Ordinal),
                $"{miss} | {nodecl} | {badverb} | {badcmd}");

            if (OperatingSystem.IsWindows())
            {
                var pipe = @"Local\launcher-board.hosting.verify-" + Guid.NewGuid().ToString("N")[..8];
                using var cts = new System.Threading.CancellationTokenSource();
                var runner = new HostRunner();
                var hostItem = new FlatItem
                {
                    Id = "v/long", Group = "v", Name = "long", Run = "ping",
                    Args = new[] { "-n", "30", "127.0.0.1" },
                    Hosting = new HostingSpec(),
                };
                (Settings, IReadOnlyList<FlatItem>, IReadOnlyList<Failure>) Snap() =>
                    (new Settings(), new List<FlatItem> { hostItem }, Array.Empty<Failure>());
                _ = HostingBridge.ServeAsync(pipe, cmd => HostingBridge.Handle(runner, Snap, cmd), cts.Token);
                Thread.Sleep(300); // let the accept loop post its pipe

                var r1 = HostingBridge.Call(pipe, "stop v/long"); // not running yet
                var r2 = HostingBridge.Call(pipe, "start v/long");
                var running = runner.IsRunning("v/long");
                var r3 = HostingBridge.Call(pipe, "start v/long"); // already running
                var r4 = HostingBridge.Call(pipe, "restart v/long");
                // The stopped process exits on its own schedule after a restart, and the restarted
                // one must stay tracked the whole time: its exit waiter may only retire the
                // process it waited on, and on a slow machine that waiter runs after the new one
                // is up. Watch the id across that window before stopping.
                var kept = true;
                for (var until = DateTime.UtcNow.AddMilliseconds(1200); kept && DateTime.UtcNow < until; Thread.Sleep(40))
                    kept = runner.IsRunning("v/long");
                var r5 = HostingBridge.Call(pipe, "stop v/long");
                var stopped = !runner.IsRunning("v/long");
                Check("hosting bridge: start/restart/stop round trip on the running-board path",
                    r1?.Ok == false && r1.Value.Reply.Contains("not running")
                        && r2?.Ok == true && running
                        && r3?.Ok == false && r3.Value.Reply.Contains("already running")
                        && r4?.Ok == true && kept && r5?.Ok == true && stopped,
                    $"{r1?.Reply} | {r2?.Reply} run={running} | {r3?.Reply} | {r4?.Reply} kept={kept} | {r5?.Reply} stop={stopped}");
                cts.Cancel();

                var dead = HostingBridge.Call(@"Local\launcher-board.hosting.no-such-verify", "start x/y", 300);
                Check("hosting bridge: no listener -> null (CLI maps to exit 1 board-not-running)",
                    dead is null);
            }
            else Check("hosting bridge: round-trip probe skipped (non-Windows)", true);
        }

        // Startup-hosting UI face (chain step 4): the presentation-axis table is pure core,
        // the overview row VM is pure glue, and the crash-loop probe runs the real runner
        // end-to-end through exactly the states the hosting overview page displays.
        {
            Check("hosting ui: presentation-axis table (hosted never external; hosting x embed allowed)",
                HostingPolicy.Axis(hosted: true, embedEffective: false) == PresentationAxis.HeadlessHosting
                && HostingPolicy.Axis(hosted: true, embedEffective: true) == PresentationAxis.Embed
                && HostingPolicy.Axis(hosted: false, embedEffective: true) == PresentationAxis.Embed
                && HostingPolicy.Axis(hosted: false, embedEffective: false) == PresentationAxis.External);

            var hostItem = new FlatItem { Id = "v/h", Group = "v", Name = "h", Hosting = new HostingSpec() };
            var row = new HostingRow(hostItem);
            row.Update(null, false, 0);
            var notStarted = row.StateText == Strings.HostingNotStarted && row.ActionGlyph == ItemRow.PlayGlyph
                && !row.IsGaveUp && !row.HasRestarts;
            row.Update(new ItemStatus(true, new StatusNote(StatusNoteCode.HostRunning)), true, 2);
            var runningFace = row.StateText == StatusText.Text(new StatusNote(StatusNoteCode.HostRunning))
                && row.ActionGlyph == ItemRow.StopGlyph && row.HasRestarts && !row.IsGaveUp;
            row.Update(new ItemStatus(false, new StatusNote(StatusNoteCode.GaveUp)), false, 3);
            var gaveUpFace = row.IsGaveUp && row.ActionGlyph == ItemRow.PlayGlyph
                && row.RestartText == Strings.T("Hosting.Restarts", 3);
            Check("hosting ui: overview row state/button-face mapping (not started/running/gave up)",
                notStarted && runningFace && gaveUpFace,
                $"ns={notStarted} run={runningFace} gave={gaveUpFace}");

            // Tail slot: last-20-lines trim (with and without a trailing newline) + the
            // cache-keep law (engine buffer dies with the child, the view keeps the capture)
            var tailLines = string.Join("\n", Enumerable.Range(1, 30).Select(i => $"L{i}")) + "\n";
            var last20 = string.Join("\n", Enumerable.Range(11, 20).Select(i => $"L{i}"));
            var trimOk = HostingRow.TrimTail(tailLines) == last20
                && HostingRow.TrimTail(tailLines.TrimEnd('\n')) == last20;
            row.SetTailText(tailLines);
            var cached = row.TailText == last20 && row.HasTail;
            row.SetTailText(null); // entry exited: engine reports null, the view keeps the tail
            Check("hosting ui: tail view trims to the last 20 lines and keeps the final capture",
                trimOk && cached && row.TailText == last20,
                $"trim={trimOk} cached={cached}");

            if (OperatingSystem.IsWindows())
            {
                // Real crash loop against the real runner: cmd /c exit 5 with a 60s/2 policy
                // must produce the exact event chain the hosting overview page renders, the restart count
                // must ride the limiter to exhaustion, and a manual start must reset it.
                var runner = new HostRunner(); // marshal null = synchronous events, probe-friendly
                var events = new List<StatusNoteCode>();
                var gaveUpSeen = new ManualResetEventSlim(false);
                runner.StateChanged += (id, st) =>
                {
                    lock (events) events.Add(st.Note.Code);
                    if (st.Note.Code == StatusNoteCode.GaveUp) gaveUpSeen.Set();
                };
                var crashItem = new FlatItem
                {
                    Id = "v/crash", Group = "v", Name = "crash", Run = "cmd",
                    Args = new[] { "/c", "exit", "5" },
                    Hosting = new HostingSpec { Restart = new RestartPolicy { Window = 60, Max = 2 } },
                };
                runner.Start(crashItem, new Settings());
                var completed = gaveUpSeen.Wait(15000);
                StatusNoteCode[] expected =
                {
                    StatusNoteCode.HostRunning, StatusNoteCode.HostRestarting, StatusNoteCode.HostRunning,
                    StatusNoteCode.HostRestarting, StatusNoteCode.HostRunning, StatusNoteCode.GaveUp,
                };
                string seq;
                lock (events) seq = string.Join(",", events);
                var exhausted = completed && !runner.IsRunning("v/crash") && runner.RestartCount("v/crash") == 2;
                // reset-failed twin: manual start clears the window (a hanging spawn keeps the
                // count at 0 long enough to read it back without a race)
                var hangItem = new FlatItem
                {
                    Id = "v/crash", Group = "v", Name = "crash", Run = "ping",
                    Args = new[] { "-n", "30", "127.0.0.1" },
                    Hosting = new HostingSpec { Restart = new RestartPolicy { Window = 60, Max = 2 } },
                };
                runner.Start(hangItem, new Settings());
                var resetOk = runner.IsRunning("v/crash") && runner.RestartCount("v/crash") == 0;
                runner.StopAsync("v/crash").GetAwaiter().GetResult();
                Thread.Sleep(400); // respawn race window: a manual stop must not auto-restart (terminate code != crash)
                var stopped = !runner.IsRunning("v/crash") && runner.RestartCount("v/crash") == 0;
                // the notice sequencer rides the same live event stream: two crashes -> two
                // Restarted notices, exhaustion -> one GaveUp (the probe never fires toasts -
                // the sender is adapter-side and unwired in --verify).
                var noticeSeq = new HostingNotices();
                HostingNoticeKind[]? notices;
                lock (events)
                    notices = events.Select(e => noticeSeq.Feed("v/crash", e)).Where(n => n is not null)
                        .Select(n => n!.Value).ToArray();
                Check("hosting runner: crash loop -> exact event chain, count rides to 2, manual start resets, stop stays stopped",
                    seq == string.Join(",", expected) && exhausted && resetOk && stopped,
                    $"seq={seq} exhausted={exhausted} reset={resetOk} stopped={stopped}");
                Check("hosting notify: live crash stream -> notices = Restarted, Restarted, GaveUp",
                    notices.Length == 3
                    && notices[0] == HostingNoticeKind.Restarted && notices[1] == HostingNoticeKind.Restarted
                    && notices[2] == HostingNoticeKind.GaveUp,
                    string.Join(",", notices ?? Array.Empty<HostingNoticeKind>()));
            }
            else Check("hosting runner: crash-loop probe skipped (non-Windows)", true);

            // Embed-presented face live (single-holder law in product binary): the SAME runner
            // spawns a ConPTY child - ConnectionReady carries the view, the VT tee lands in the
            // tail ring buffer, a crash still rides the limiter on this face, and the stop sweeps.
            if (OperatingSystem.IsWindows())
            {
                var ptyRunner = new HostRunner(); // synchronous events (marshal null), probe-friendly
                IRestartableTerminalConnection? seen = null;
                var markerSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var readyCount = 0;
                ptyRunner.ConnectionReady += (id, conn) =>
                {
                    Interlocked.Increment(ref readyCount);
                    Interlocked.Exchange(ref seen, conn);
                    conn.OutputReceived += (_, data) =>
                    {
                        if (System.Text.Encoding.UTF8.GetString(data.Span).Contains("PTY_MARK_42"))
                            markerSeen.TrySetResult(true);
                    };
                };

                // long-lived embed child with an output marker (echo + 30s ping)
                var ptyItem = new FlatItem
                {
                    Id = "v/pty", Group = "v", Name = "pty", Run = "cmd",
                    Args = new[] { "/c", "echo PTY_MARK_42 & ping -n 30 127.0.0.1" },
                    Hosting = new HostingSpec(),
                };
                ptyRunner.Start(ptyItem, new Settings(), embedPresented: true);
                var connOk = markerSeen.Task.Wait(8000)
                    && Interlocked.CompareExchange(ref seen, null, null) is not null
                    && ReferenceEquals(Interlocked.CompareExchange(ref seen, null, null), ptyRunner.Get("v/pty"))
                    && ptyRunner.Plan("v/pty") is not null;
                Thread.Sleep(400); // give the tee a beat to land in the ring buffer
                var tailTee = ptyRunner.Tail("v/pty")?.Contains("PTY_MARK_42") == true;

                // stop on the embed face: the job sweep must take the tree down
                ptyRunner.StopAsync("v/pty").GetAwaiter().GetResult();
                Thread.Sleep(400);
                var sweepOk = !ptyRunner.IsRunning("v/pty");

                // crash chain on the embed face: exit 5 with a 60s/2 policy -> the same
                // event chain the hosting overview page renders, twice-fresh connections (restart re-raises)
                var faceEvents = new List<StatusNoteCode>();
                var faceGaveUp = new ManualResetEventSlim(false);
                ptyRunner.StateChanged += (id, st) =>
                {
                    lock (faceEvents) faceEvents.Add(st.Note.Code);
                    if (st.Note.Code == StatusNoteCode.GaveUp) faceGaveUp.Set();
                };
                var faceCrash = new FlatItem
                {
                    Id = "v/ptycrash", Group = "v", Name = "ptycrash", Run = "cmd",
                    Args = new[] { "/c", "exit", "5" },
                    Hosting = new HostingSpec { Restart = new RestartPolicy { Window = 60, Max = 2 } },
                };
                ptyRunner.Start(faceCrash, new Settings(), embedPresented: true);
                var faceDone = faceGaveUp.Wait(20000);
                string faceSeq;
                lock (faceEvents) faceSeq = string.Join(",", faceEvents);
                StatusNoteCode[] faceExpected =
                {
                    StatusNoteCode.HostRunning, StatusNoteCode.HostRestarting, StatusNoteCode.HostRunning,
                    StatusNoteCode.HostRestarting, StatusNoteCode.HostRunning, StatusNoteCode.GaveUp,
                };
                var faceOk = faceDone && faceSeq == string.Join(",", faceExpected)
                    && !ptyRunner.IsRunning("v/ptycrash");
                Check("hosting runner embed face: connection view + VT tail tee + job sweep on stop",
                    connOk && tailTee && sweepOk,
                    $"conn={connOk} tail={tailTee} sweep={sweepOk}");
                Check("hosting runner embed face: crash chain rides the limiter, restart re-raises ConnectionReady",
                    faceOk && readyCount == 4, // 1 pty + 3 face-crash spawns (initial + 2 restarts)
                    $"seq={faceSeq} ready={readyCount}");
            }
            else Check("hosting runner: embed-face probe skipped (non-Windows)", true);

            // concurrent spawn race (boot-time freeze caught by a live run): StartAll
            // fires its spawns in parallel, and plain bInheritHandles lets the sibling's
            // CreateProcess inherit the racer's pipe write end inside its setup window - the
            // racer's pipe then never EOFs, its capture pump blocks in ReadFile and WaitExit
            // freezes on CloseHandle(readEnd) before the restart decision: no respawn, no
            // terminal event, no notifications. HANDLE_LIST pins inheritance to the capture
            // pipe; both items are no-dep so StartAll spawns them at the same instant, the
            // same shape as a hosting-heavy boot.
            if (OperatingSystem.IsWindows())
            {
                var concurrentOk = true;
                var detail = "";
                for (var round = 0; round < 3 && concurrentOk; round++)
                {
                    var runner = new HostRunner();
                    var done = new ManualResetEventSlim(false);
                    runner.StateChanged += (id, st) =>
                    {
                        if (id == "v/race/flash"
                            && st.Note.Code is StatusNoteCode.Exited or StatusNoteCode.GaveUp or StatusNoteCode.Stopped)
                            done.Set();
                    };
                    var flash = new FlatItem
                    {
                        Id = "v/race/flash", Group = "v", Name = "race-flash",
                        Run = "cmd", Args = new[] { "/c", "exit", "7" },
                        Hosting = new HostingSpec { Restart = new RestartPolicy { Window = 60, Max = 0 } }, // off: one exit, one Exited
                    };
                    var hold = new FlatItem
                    {
                        Id = "v/race/hold", Group = "v", Name = "race-hold",
                        Run = "ping", Args = new[] { "-n", "30", "127.0.0.1" },
                        Hosting = new HostingSpec(),
                    };
                    runner.StartAll(new[] { flash, hold }, new Settings());
                    var got = done.Wait(15000);
                    runner.StopAsync("v/race/hold").GetAwaiter().GetResult();
                    Thread.Sleep(400); // respawn race window: stop must stay stopped
                    var stayed = !runner.IsRunning("v/race/hold");
                    if (!got || !stayed) { concurrentOk = false; detail = $"round {round}: terminal={(got ? "ok" : "timeout")} stay={stayed}"; }
                }
                Check("hosting runner: concurrent spawns keep the racer's exit path alive (no write-end cross-inheritance)",
                    concurrentOk, detail);
            }
            else Check("hosting runner: concurrent spawn probe skipped (non-Windows)", true);

            // Capture decoding (tail window): pure core first - the ring hands raw child
            // bytes to CaptureDecode, which must read a legacy console stream and a UTF-8
            // stream as the same text, keep a mixed stream readable line by line, and treat
            // the capture's own cuts (ring wrap, read boundary) as cuts rather than as an
            // encoding failure. Then the same law through a real headless pipe.
            {
                var gbk = CaptureDecode.CodePage(936);
                const string Hanzi = "\u4E2D\u6587"; // "Chinese" in hanzi: cp936 D6 D0 CE C4 / utf-8 E4 B8 AD E6 96 87
                var fromGbk = CaptureDecode.Decode([0xD6, 0xD0, 0xCE, 0xC4], gbk) == Hanzi;
                var fromUtf8 = CaptureDecode.Decode([0xE4, 0xB8, 0xAD, 0xE6, 0x96, 0x87], gbk) == Hanzi;
                // read boundary splits the newest char: with UTF-8 evidence in the body it waits as Pending
                var splitWaits = CaptureDecode.Decode([0xE4, 0xB8, 0xAD, 0xE6], gbk) == Hanzi[..1] + CaptureDecode.Pending;
                // ASCII-only body carries no UTF-8 proof: a complete legacy pair must not be swallowed as a cut
                var pairKept = CaptureDecode.Decode([0x4F, 0x4B, 0x20, 0xD6, 0xD0], gbk) == "OK " + Hanzi[..1];
                // same rule for a single-byte console: the accented final letter stays a letter
                var accentKept = CaptureDecode.Decode([0x63, 0x61, 0x66, 0xE9], CaptureDecode.CodePage(1252)) == "caf\u00E9";
                // ring wrap dropped the lead byte of the oldest char: orphan continuation byte skipped, no fallback
                var wrapped = CaptureDecode.Decode([0xAD, 0xE4, 0xB8, 0xAD, 0xE4, 0xB8, 0xAD], gbk) == Hanzi[..1] + Hanzi[..1];
                Check("hosting runner: capture decode reads cp936 and utf-8 as the same text, cuts wait, boundary cuts never fall back",
                    fromGbk && fromUtf8 && splitWaits && pairKept && accentKept && wrapped,
                    $"gbk={fromGbk} utf8={fromUtf8} split={splitWaits} pair={pairKept} accent={accentKept} wrap={wrapped}");

                // mixed stream: a legacy line next to a UTF-8 line, each read by its own decoder
                var mixed = CaptureDecode.Decode(
                    [0xD6, 0xD0, 0xCE, 0xC4, 0x0D, 0x0A, 0xE4, 0xB8, 0xAD, 0xE6, 0x96, 0x87, 0x0A, 0x61, 0x62, 0x63, 0x0D, 0x0A], gbk)
                    == Hanzi + "\r\n" + Hanzi + "\nabc\r\n";
                Check("hosting runner: capture decode keeps a mixed stream readable line by line (a legacy line never drags its utf-8 neighbours)",
                    mixed, mixed.ToString());
            }

            if (OperatingSystem.IsWindows())
            {
                // Real headless pipe, real legacy console output: cmd echoes a word that
                // only exists in cp936 (a hanzi + ASCII marker) and then holds the pipe
                // open with a long ping. On a cp936 console the tail must read the hanzi;
                // on any console it must read without replacement characters.
                var legacyRunner = new HostRunner();
                var legacyItem = new FlatItem
                {
                    Id = "v/legacy", Group = "v", Name = "legacy", Run = "cmd",
                    Args = new[] { "/c", "echo \u4E2D\u6587_TAIL_936 & ping -n 30 127.0.0.1 > nul" },
                    Hosting = new HostingSpec(),
                };
                legacyRunner.Start(legacyItem, new Settings());
                string? liveTail = null;
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (DateTime.UtcNow < deadline)
                {
                    liveTail = legacyRunner.Tail("v/legacy");
                    if (liveTail?.Contains("TAIL_936", StringComparison.Ordinal) == true) break;
                    Thread.Sleep(50);
                }
                legacyRunner.StopAsync("v/legacy").GetAwaiter().GetResult();
                var oem = HostRunner.Native.GetOEMCP();
                var liveNoReplacement = liveTail is not null && !liveTail.Contains(CaptureDecode.Pending);
                var liveHanzi = liveTail?.Contains("\u4E2D\u6587_TAIL_936", StringComparison.Ordinal) == true;
                Check("hosting runner: legacy console output reads as text through the real headless pipe",
                    liveNoReplacement && (oem != 936 || liveHanzi),
                    $"oem={oem} tail={liveTail?.Trim()}");
            }
            else Check("hosting runner: live capture-decode probe skipped (non-Windows)", true);

            // notice sequencer, pure matrix: arming, disarm-on-stop (no false notice
            // after a re-manual-start), direct GaveUp, and the plain-first-start silence.
            {
                var n = new HostingNotices();
                var firstSilent = n.Feed("a/x", StatusNoteCode.HostRunning) is null;      // plain first start: silent
                var armed = n.Feed("a/x", StatusNoteCode.HostRestarting) is null;         // crash arms, says nothing yet
                var restarted = n.Feed("a/x", StatusNoteCode.HostRunning) == HostingNoticeKind.Restarted;
                var notTwice = n.Feed("a/x", StatusNoteCode.HostRunning) is null;         // armed flag consumed once
                var m = new HostingNotices();
                m.Feed("b/y", StatusNoteCode.HostRestarting);
                var disarmed = m.Feed("b/y", StatusNoteCode.Stopped) is null              // stop while restart pending: story over
                    && m.Feed("b/y", StatusNoteCode.HostRunning) is null;                 // manual restart: no false notice
                var g = new HostingNotices();
                var directGaveUp = g.Feed("c/z", StatusNoteCode.GaveUp) == HostingNoticeKind.GaveUp;
                m.Feed("d/w", StatusNoteCode.HostRestarting);
                var gaveUpAfterArm = m.Feed("d/w", StatusNoteCode.GaveUp) == HostingNoticeKind.GaveUp;
                Check("hosting notify: sequencer matrix (first-start silence, arm/consume, stop disarm, GaveUp)",
                    firstSilent && armed && restarted && notTwice && disarmed && directGaveUp && gaveUpAfterArm,
                    $"silent={firstSilent} armed={armed} restarted={restarted} once={notTwice} disarm={disarmed} direct={directGaveUp} armedGaveUp={gaveUpAfterArm}");
            }
        }

        /* ===== Platform capability, refusal stations, show signal, macOS platform =====
         * The refusal stations are probed through the Unsupported* classes themselves, so
         * their behavior is pinned on every OS (they are exactly what the factories hand
         * out where the capability is false). The macOS launch / probe / autostart logic
         * is pure and probed everywhere; only the real ps calls sit behind IsMacOS. */
        {
            FlatItem Mk(string id, string? file = null, string? run = null, string[]? args = null, string? cwd = null,
                string? title = null, Dictionary<string, string>? env = null, HostingSpec? hosting = null, bool enabled = true) =>
                new()
                {
                    Id = id, Group = "g", Name = "n-" + id, File = file, Run = run, Args = args, Cwd = cwd, Title = title,
                    Env = env, Hosting = hosting, Enabled = enabled,
                };
            string Flat(string s) => s.Replace("\r", "").Replace("\n", " | ");
            var plain = new Settings();

            // --- refusal stations (the platform answer where a capability is absent)
            var embedStation = new UnsupportedEmbedRunner();
            ItemStatus? embedSeen = null;
            embedStation.StateChanged += (_, st) => embedSeen = st;
            embedStation.Start(byName["pyitem"], settings);
            Check("platform capability: embed refusal station turns a start into the EmbedUnsupported note (never a silent no-op)",
                embedSeen is { Running: null } && embedSeen.Note.Code == StatusNoteCode.EmbedUnsupported,
                embedSeen?.Note.Describe() ?? "no event");
            Check("platform capability: embed refusal station holds nothing",
                !embedStation.IsRunning(byName["pyitem"].Id) && embedStation.Get(byName["pyitem"].Id) is null
                && embedStation.Plan(byName["pyitem"].Id) is null);

            var hostingStation = new UnsupportedHostRunner();
            var hostingSeen = new List<string>();
            hostingStation.StateChanged += (id, st) => hostingSeen.Add(id + ":" + st.Note.Code);
            hostingStation.StartAll(
            [
                Mk("h1", file: "/x/a.sh", hosting: new HostingSpec()),
                Mk("h2", run: "x", hosting: new HostingSpec()),
                Mk("plain", run: "x"),
                Mk("off", run: "x", hosting: new HostingSpec(), enabled: false),
            ], settings, null);
            Check("platform capability: hosting refusal station reports every enabled hosted entry on board launch (plain and disabled untouched)",
                hostingSeen.SequenceEqual(new[] { "h1:HostingUnsupported", "h2:HostingUnsupported" }), string.Join(",", hostingSeen));
            hostingSeen.Clear();
            hostingStation.Start(Mk("h1", file: "/x/a.sh", hosting: new HostingSpec()), settings);
            Check("platform capability: hosting refusal station reports a single start too, and holds nothing",
                hostingSeen.SequenceEqual(new[] { "h1:HostingUnsupported" }) && !hostingStation.IsRunning("h1")
                && hostingStation.Tail("h1") is null && hostingStation.RestartCount("h1") == 0,
                string.Join(",", hostingSeen));

            var refusal = "err " + new StatusNote(StatusNoteCode.HostingUnsupported).Describe();
            // hostingSupported: false = a platform without hosting (the station alone is not
            // the fact - on Windows the station still answers with the live capability true)
            var startReply = HostingBridge.Handle(hostingStation, () => (settings, items, errors), "start " + items[0].Id, hostingSupported: false);
            var junkReply = HostingBridge.Handle(hostingStation, () => (settings, items, errors), "stop no-such-entry", hostingSupported: false);
            Check("platform capability: hosting bridge answers the platform refusal for every verb before any id lookup",
                startReply == refusal && junkReply == refusal, $"{startReply} | {junkReply}");
            var liveReply = HostingBridge.Handle(hostingStation, () => (settings, items, errors), "stop no-such-entry");
            Check("platform capability: the default fact is the live platform (refusal exactly where hosting is absent, id lookup elsewhere)",
                (liveReply == refusal) == !PlatformCapabilities.Hosting, liveReply);
            var assumedReply = HostingBridge.Handle(hostingStation, () => (settings, items, errors), "stop no-such-entry", hostingSupported: true);
            Check("platform capability: with hosting assumed the bridge falls through to id lookup (the probe seam)",
                assumedReply.StartsWith("err entry 'no-such-entry' not found", StringComparison.Ordinal), assumedReply);
            Check("platform capability: factories hand out the real runners exactly where the capability is true",
                (IEmbedRunner.Create() is not UnsupportedEmbedRunner) == PlatformCapabilities.Embed
                && (IHostRunner.Create() is not UnsupportedHostRunner) == PlatformCapabilities.Hosting);
            Check("platform capability: refusal notes never raise a hosting notice",
                new HostingNotices().Feed("h1", StatusNoteCode.HostingUnsupported) is null
                && new HostingNotices().Feed("h1", StatusNoteCode.EmbedUnsupported) is null);

            // --- show signal (real named-pipe round trip, every OS)
            var shows = 0;
            using (var showCts = new CancellationTokenSource())
            {
                var showPipe = "lb-verify-" + Guid.NewGuid().ToString("N")[..8];
                var serving = ShowSignal.ServeAsync(showPipe, () => Interlocked.Increment(ref shows), showCts.Token);
                // Sequential round trips. On Unix a ping queued behind a ping still being
                // handled dies with the old listener (the panel still showed once, and showing
                // is idempotent), so back-to-back pings do not promise two shows there.
                for (var round = 1; round <= 2; round++)
                {
                    ShowSignal.Ping(showPipe);
                    var untilRound = DateTime.UtcNow.AddSeconds(5);
                    while (Volatile.Read(ref shows) < round && DateTime.UtcNow < untilRound) Thread.Sleep(20);
                }
                Check("show signal: two pings -> two shows (named pipe round trip, a second instance wakes the board)",
                    Volatile.Read(ref shows) == 2, $"shows={Volatile.Read(ref shows)}");
                showCts.Cancel();
                var ended = false;
                try { ended = serving.Wait(3000) && serving.IsCompleted; } catch (Exception e) { ended = false; Check("show signal: serve loop faulted", false, e.GetType().Name); }
                Check("show signal: serve loop ends on cancellation", ended);
            }
            var pingOutcome = "no throw";
            try { ShowSignal.Ping("lb-verify-nobody-" + Guid.NewGuid().ToString("N")[..8], 300); }
            catch (TimeoutException) { pingOutcome = "timeout"; }
            catch (Exception e) { pingOutcome = e.GetType().Name; }
            Check("show signal: ping with no board answering times out (launcher-side contract)", pingOutcome == "timeout", pingOutcome);

            // --- platform dispatch (OS-aware facts)
            Check("platform dispatch: the current adapter is the one this OS owns (Windows / macOS / refusal station)",
                (Platform.Current is WindowsPlatform) == OperatingSystem.IsWindows()
                && (Platform.Current is MacPlatform) == OperatingSystem.IsMacOS()
                && (Platform.Current is UnsupportedPlatform) == !(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()));
            Check("platform dispatch: registration gate follows the OS table (shell scripts registrable only on macOS)",
                StartLine.IsRegistrable("a.sh") == OperatingSystem.IsMacOS()
                && StartLine.IsRegistrable("a.bat") != OperatingSystem.IsMacOS());

            // --- macOS launch line, pure
            Check("mac platform: quote wraps in single quotes and escapes embedded quotes",
                MacStartLine.Quote("a b") == "'a b'" && MacStartLine.Quote("it's") == "'it'\\''s'" && MacStartLine.Quote("") == "''",
                MacStartLine.Quote("a b") + " | " + MacStartLine.Quote("it's"));
            var pyPlan = MacStartLine.BuildStartArgs(Mk("py", file: "/Users/me/launchers/serve.py"), plain);
            var jsPlan = MacStartLine.BuildStartArgs(Mk("js", file: "/opt/app/index.mjs"), plain);
            var shPlan = MacStartLine.BuildStartArgs(Mk("sh", file: "/Users/me/launchers/start.command"), plain);
            var binPlan = MacStartLine.BuildStartArgs(Mk("bin", file: "/usr/local/bin/tool"), plain);
            var runPlan = MacStartLine.BuildStartArgs(Mk("run", run: "npm", args: ["run", "dev"]), plain);
            var customPy = MacStartLine.BuildStartArgs(Mk("py2", file: "/x/a.py"), new Settings { Python = "/opt/homebrew/bin/python3.12" });
            Check("mac platform: route table (python3 / node / the file itself / run+args / interpreter override)",
                pyPlan.Prog == "python3" && pyPlan.Args.SequenceEqual(new[] { "/Users/me/launchers/serve.py" })
                && jsPlan.Prog == "node" && jsPlan.Args.SequenceEqual(new[] { "/opt/app/index.mjs" })
                && shPlan.Prog == "/Users/me/launchers/start.command" && shPlan.Args.Count == 0
                && binPlan.Prog == "/usr/local/bin/tool" && binPlan.Args.Count == 0
                && runPlan.Prog == "npm" && runPlan.Args.SequenceEqual(new[] { "run", "dev" })
                && customPy.Prog == "/opt/homebrew/bin/python3.12",
                $"{pyPlan.Prog} | {jsPlan.Prog} | {shPlan.Prog} | {runPlan.Prog} | {customPy.Prog}");
            var refusedTypes = new List<string>();
            foreach (var f in new[] { "a.bat", "a.cmd", "a.lnk", "a.exe", "a.com", "a.ps1" })
                try { MacStartLine.Route("/x/" + f, plain); }
                catch (NotSupportedException) { refusedTypes.Add(f); }
            Check("mac platform: Windows-only file types are refused by the route table", refusedTypes.Count == 6, string.Join(",", refusedTypes));
            var described = MacStartLine.Describe(Mk("run", run: "npm", args: ["run", "dev"]), plain);
            Check("mac platform: describe = the POSIX-quoted argv", described == "'npm' 'run' 'dev'", described);

            var script = MacStartLine.Script(Mk("run", run: "npm", args: ["run", "dev"], cwd: "/tmp/work dir", title: "my title",
                env: new() { ["PORT"] = "8080", ["GREETING"] = "it's \"here\"" }), plain);
            var lines = script.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Check("mac platform: wrapper script = login-shell shebang, window title, cwd, env exports, exec'd argv (LF line ends)",
                lines[0] == "#!/bin/zsh -l"
                && lines[1] == "printf '\\033]0;%s\\007' 'my title'"
                && lines[2] == "cd '/tmp/work dir' || exit 1"
                && lines[^1] == "exec 'npm' 'run' 'dev'"
                && script.Contains("export PORT='8080'\n", StringComparison.Ordinal)
                && script.Contains("export GREETING='it'\\''s \"here\"'\n", StringComparison.Ordinal)
                && !script.Contains('\r'),
                Flat(script));
            var shScript = MacStartLine.Script(Mk("sh", file: "/Users/me/launchers/start.sh"), plain);
            Check("mac platform: file-routed program runs as itself when executable, else through /bin/sh",
                shScript.Contains("if [ -x '/Users/me/launchers/start.sh' ]; then exec '/Users/me/launchers/start.sh'; else exec /bin/sh '/Users/me/launchers/start.sh'; fi\n", StringComparison.Ordinal),
                Flat(shScript));
            var pyScript = MacStartLine.Script(Mk("py", file: "/Users/me/launchers/serve.py"), plain);
            Check("mac platform: interpreter-routed script cds to the file's directory and execs the interpreter",
                pyScript.Contains("cd '/Users/me/launchers' || exit 1\n", StringComparison.Ordinal)
                && pyScript.EndsWith("exec 'python3' '/Users/me/launchers/serve.py'\n", StringComparison.Ordinal),
                Flat(pyScript));
            string? envRefusal = null;
            try { MacStartLine.Script(Mk("badenv", run: "x", env: new() { ["not a name"] = "1" }), plain); }
            catch (NotSupportedException e) { envRefusal = e.Message; }
            Check("mac platform: env key that is not a shell variable name is refused", envRefusal is not null, envRefusal ?? "no refusal");
            Check("mac platform: cwd rule (explicit wins verbatim, default = the file's directory, a run entry has none)",
                MacStartLine.EffectiveCwd(Mk("c1", file: "/a b/c.sh", cwd: "/explicit/dir")) == "/explicit/dir"
                && MacStartLine.EffectiveCwd(Mk("c2", file: "/a b/c.sh")) == "/a b"
                && MacStartLine.EffectiveCwd(Mk("c3", run: "x")) is null
                && !MacStartLine.Script(Mk("c3", run: "x"), plain).Contains("cd ", StringComparison.Ordinal));
            Check("mac platform: registration gate (shell / js / py scripts in, Windows types and documents out)",
                MacStartLine.IsRegistrable("a.sh") && MacStartLine.IsRegistrable("a.command") && MacStartLine.IsRegistrable("a.py")
                && MacStartLine.IsRegistrable("a.js") && MacStartLine.IsRegistrable("a.mjs") && MacStartLine.IsRegistrable("a.cjs")
                && !MacStartLine.IsRegistrable("a.bat") && !MacStartLine.IsRegistrable("a.lnk") && !MacStartLine.IsRegistrable("a.ps1")
                && !MacStartLine.IsRegistrable("a.exe") && !MacStartLine.IsRegistrable("noext") && !MacStartLine.IsRegistrable("a.txt"));

            // --- macOS probes and autostart, pure parsers
            const string PsComm =
                "/sbin/launchd\n" +
                "/usr/libexec/logd\n" +
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome\n" +
                "/opt/homebrew/bin/node\n\n";
            Check("mac platform: process-name match compares the executable base name, case-insensitively",
                MacProbes.MatchProcessName(PsComm, "launchd") && MacProbes.MatchProcessName(PsComm, "Node")
                && MacProbes.MatchProcessName(PsComm, "Google Chrome")
                && !MacProbes.MatchProcessName(PsComm, "chrome") && !MacProbes.MatchProcessName(PsComm, "logd.exe")
                && !MacProbes.MatchProcessName("", "launchd"));
            const string PsPidComm =
                "  501 /usr/local/bin/node\n" +
                "  502 /usr/local/bin/node\n" +
                "  77 /sbin/launchd\n";
            const string PsPidCommand =
                "  501 node /Users/me/gateway.mjs --port 8080\n" +
                "  502 node /Users/me/other.mjs\n" +
                "  77 /sbin/launchd\n";
            Check("mac platform: cmdline probe joins name and command snapshots on pid, marker matched case-insensitively",
                MacProbes.MatchCmdline(PsPidComm, PsPidCommand, "node", "GATEWAY.MJS")
                && !MacProbes.MatchCmdline(PsPidComm, PsPidCommand, "node", "nope")
                && !MacProbes.MatchCmdline(PsPidComm, PsPidCommand, "launchd", "gateway.mjs"));
            var exe = "/Users/me/Applications/launcher-board.app/Contents/MacOS/launcher-board & co";
            var plist = XDocument.Parse(MacAutostart.Plist(exe, [])).Root!.Element("dict")!;
            Check("mac platform: LaunchAgent plist (label, the exe as the single program argument, run at load, XML-escaped)",
                (string?)plist.Element("string") == MacAutostart.Label
                && plist.Element("array")!.Element("string")!.Value == exe
                && plist.Element("true") is { IsEmpty: true } runAtLoad && !plist.Elements("key").Any(k => k.Value == "false"),
                MacAutostart.Plist(exe, []).Trim());
            Check("mac platform: LaunchAgent plist path = ~/Library/LaunchAgents/<label>.plist, label stable",
                MacAutostart.PlistPath.Replace('\\', '/').EndsWith("/Library/LaunchAgents/" + MacAutostart.Label + ".plist", StringComparison.Ordinal)
                && MacAutostart.Label == "io.github.catheadowl.launcher-board",
                MacAutostart.PlistPath);
            var plistWithArgs = XDocument.Parse(MacAutostart.Plist(exe, ["--profile", "dev"])).Root!.Element("dict")!;
            Check("mac platform: LaunchAgent plist carries the registration arguments after the exe, and the exe reads back",
                plistWithArgs.Element("array")!.Elements("string").Select(s => s.Value).SequenceEqual(new[] { exe, "--profile", "dev" })
                && MacAutostart.ExeOf(MacAutostart.Plist(exe, [])) == exe
                && MacAutostart.ExeOf("not a plist") is null,
                MacAutostart.Plist(exe, ["--profile", "dev"]).Trim());

            // --- real ps calls, macOS only
            if (OperatingSystem.IsMacOS())
            {
                var launchdOn = MacProbes.CheckProcess("launchd").GetAwaiter().GetResult();
                Check("mac probe: launchd running -> true", launchdOn == true, launchdOn?.ToString() ?? "null");
                var none = MacProbes.CheckProcess("zz-no-such-proc-xyz").GetAwaiter().GetResult();
                Check("mac probe: missing name -> false", none == false, none?.ToString() ?? "null");
                var cmd = MacProbes.CheckCmdline("launchd", "sbin/launchd").GetAwaiter().GetResult();
                Check("mac probe: launchd *sbin/launchd* -> true", cmd == true, cmd?.ToString() ?? "null");
                var cmdOff = MacProbes.CheckCmdline("launchd", "zzqx-nope-913").GetAwaiter().GetResult();
                Check("mac probe: junk marker -> false", cmdOff == false, cmdOff?.ToString() ?? "null");
            }
            else
            {
                foreach (var n in new[] { "launchd running -> true", "missing name -> false", "launchd *sbin/launchd* -> true", "junk marker -> false" })
                    Check($"mac probe: {n} skipped (non-macOS)", true);
            }
        }

        Console.WriteLine(_fail == 0
            ? "[verify] all checks passed"
            : $"[verify] {_fail} checks failed");
        return _fail == 0 ? 0 : 1;
    }

    /* First CJK character found inside a string/char literal in the given C# source,
     * reported as "line N: <literal content>"; null when clean. A small state machine:
     * line/block comments skipped (the comment language law keeps CJK prose there),
     * escape sequences and @"..." verbatim strings handled. Interpolation holes may hold
     * nested strings - their quotes pair up as exit/re-enter, so hole content is still
     * scanned. A "//" or "/*" inside a literal (e.g. a URL) can only skip a remainder,
     * never invent CJK, so the guard errs on the silent side only. */
    static string? FirstCjkLiteral(string path)
    {
        const int Code = 0, LineC = 1, BlockC = 2, Str = 3, Verb = 4, Chr = 5;
        var text = File.ReadAllText(path);
        var st = Code;
        var line = 1;
        var litLine = 0;
        var lit = new System.Text.StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\n') line++;
            switch (st)
            {
                case Code:
                    if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { st = LineC; i++; }
                    else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*') { st = BlockC; i++; }
                    else if (c == '"')
                    {
                        lit.Clear();
                        litLine = line;
                        st = i > 0 && text[i - 1] == '@' ? Verb : Str;
                    }
                    else if (c == '\'') { st = Chr; lit.Clear(); litLine = line; }
                    break;
                case LineC:
                    if (c == '\n') st = Code;
                    break;
                case BlockC:
                    if (c == '*' && i + 1 < text.Length && text[i + 1] == '/') { st = Code; i++; }
                    break;
                case Str:
                    if (c == '\\' && i + 1 < text.Length) { i++; break; } // skip the escaped char
                    if (c == '\n') { st = Code; break; } // unterminated on this line: resync
                    if (c == '"')
                    {
                        st = Code;
                        if (CjkChar.IsMatch(lit.ToString())) return $"line {litLine}: {lit.ToString().Trim()}";
                        break;
                    }
                    lit.Append(c);
                    break;
                case Verb:
                    if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { i++; lit.Append('"'); break; }
                    if (c == '"')
                    {
                        st = Code;
                        if (CjkChar.IsMatch(lit.ToString())) return $"line {litLine}: {lit.ToString().Trim()}";
                        break;
                    }
                    lit.Append(c);
                    break;
                case Chr:
                    if (c == '\\' && i + 1 < text.Length) { i++; break; }
                    if (c == '\'')
                    {
                        st = Code;
                        if (CjkChar.IsMatch(lit.ToString())) return $"line {litLine}: {lit.ToString().Trim()}";
                    }
                    else lit.Append(c);
                    break;
            }
        }
        return null;
    }

    static readonly Regex CjkChar = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);

    /* Run the CLI adapter in-process with captured stdout/stderr (probe harness).
     * Read the writers AFTER the call: tuple elements evaluate left-to-right, so
     * (so.ToString(), Cli.Run()) would snapshot the strings before anything ran. */
    static (string Out, string Err, int Rc) RunCli(params string[] args)
    {
        var so = new System.IO.StringWriter();
        var se = new System.IO.StringWriter();
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        Console.SetOut(so);
        Console.SetError(se);
        try
        {
            var rc = Cli.Run(args);
            return (so.ToString(), se.ToString(), rc);
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldErr); }
    }

    /* Splice extra lines into a CRLF text right after the given line index (probe oracle
     * for byte-exact write-seam products). */
    static string Splice(string[] lines, int afterIndex, string[] inserted) =>
        string.Join("\r\n", lines.Take(afterIndex + 1).Concat(inserted).Concat(lines.Skip(afterIndex + 1)));

    /* Identity probes' byte-exact oracle: append/new products carry the minted
     * `id = "<uuid>"` kv whose value is random per run - strip those lines before the
     * byte comparison (identity presence/shape pins separately in the identity block). */
    static string StripId(string product) =>
        Regex.Replace(product, @"(?m)^[ \t]*id = ""[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}""(?:\r?\n|$)", "");

    static string FirstDiff(string expect, string got)
    {
        var n = Math.Min(expect.Length, got.Length);
        var i = 0;
        while (i < n && expect[i] == got[i]) i++;
        if (i == n && expect.Length == got.Length) return "identical";
        var ctx = Math.Max(0, i - 24);
        return $"first diff @{i} (expected {expect.Length}B, got {got.Length}B) " +
               $"expected<<{Vis(expect[ctx..Math.Min(expect.Length, i + 24)])}>> got<<{Vis(got[ctx..Math.Min(got.Length, i + 24)])}>>";
    }

    static string Vis(string s) => s.Replace("\r", "<CR>").Replace("\n", "<LF>\n");

    /* The real CommandLineToArgvW, as the lexer oracle (Windows-only; the differential
     * corpus above runs where shell32 exists, the pinned contracts hold everywhere). */
    [System.Runtime.InteropServices.DllImport("shell32.dll", SetLastError = true)]
    private static extern System.IntPtr CommandLineToArgvW(
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string lpCmdline,
        out int pNumArgs);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern System.IntPtr LocalFree(System.IntPtr hMem);

    static string[] OracleArgv(string line)
    {
        var ptr = CommandLineToArgvW(line, out var count);
        if (ptr == System.IntPtr.Zero) return []; // oracle refused - not expected for the corpus
        try
        {
            var args = new string[count];
            for (var i = 0; i < count; i++)
            {
                var p = System.Runtime.InteropServices.Marshal.ReadIntPtr(ptr,
                    i * System.Runtime.InteropServices.Marshal.SizeOf<System.IntPtr>());
                args[i] = System.Runtime.InteropServices.Marshal.PtrToStringUni(p) ?? "";
            }
            return args;
        }
        finally { LocalFree(ptr); }
    }


    static void MapCheck(Settings s, Dictionary<string, FlatItem> byName, string name, string expected)
    {
        var actual = StartLine.Describe(byName[name], s);
        Check($"map: {name} -> {expected}", actual == expected, actual);
    }

    /* One accessibility children read on a repeater, captured instead of thrown: the
     * oracle for the peer guard probes (the platform call is fatal, a probe must not be). */
    static (IReadOnlyList<AutomationPeer> Children, string? Error) TryReadChildren(Avalonia.Controls.Control repeater)
    {
        try { return (ControlAutomationPeer.CreatePeerForElement(repeater).GetChildren(), null); }
        catch (Exception e) { return ([], $"{e.GetType().Name}: {e.Message}"); }
    }

    /* Runs one step with stderr captured: a probe may exercise a path whose contract is a
     * diagnostic line without that line reading as a failure in the suite's own output. */
    static (T Result, string Stderr) CaptureStderr<T>(Func<T> step)
    {
        var old = Console.Error;
        using var buffer = new StringWriter();
        Console.SetError(buffer);
        try { return (step(), buffer.ToString()); }
        finally { Console.SetError(old); }
    }

    /* The shape of a native menu as one head per line, separators included - the oracle
     * for the tray menu order probes (submenus show their header only). */
    static string[] MenuHeads(Avalonia.Controls.NativeMenu menu) => menu.Items.Select(i => i switch
    {
        Avalonia.Controls.NativeMenuItemSeparator => "<sep>",
        Avalonia.Controls.NativeMenuItem { Header: { } h } => h,
        _ => "?",
    }).ToArray();

    /* 测试脚手架:WScript.Shell 合成 .lnk(与运行时 ShellLink.Read 同一 COM 面) */
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void MakeLink(string path, string target, string args, string workdir)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell")!;
        dynamic shell = Activator.CreateInstance(t)!;
        dynamic sc = shell.CreateShortcut(path);
        sc.TargetPath = target;
        sc.Arguments = args;
        sc.WorkingDirectory = workdir;
        sc.Save();
    }

    static void Check(string name, bool ok, string detail = "")
    {
        Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(ok || detail.Length == 0 ? "" : $"   [{detail}]")}");
        if (!ok) _fail++;
    }

    /* Bridge-dispatch probe double: Handle's guard paths never reach the runner; this
     * station just satisfies the interface on every platform (real HostRunner is guarded). */
    sealed class BridgeProbeRunner : IHostRunner
    {
        event Action<string, ItemStatus>? IHostRunner.StateChanged { add { } remove { } }
        event Action<string, IRestartableTerminalConnection>? IHostRunner.ConnectionReady { add { } remove { } }
        public bool IsRunning(string id) => false;
        public void Start(FlatItem it, Settings settings, bool embedPresented = false) { }
        public void StartAll(IEnumerable<FlatItem> items, Settings settings, Func<FlatItem, bool>? embedPresented = null) { }
        public Task StopAsync(string id) => Task.CompletedTask;
        public void StopAll() { }
        public string? Tail(string id) => null;
        public int RestartCount(string id) => 0;
        public IRestartableTerminalConnection? Get(string id) => null;
        public (string Line, string? Cwd)? Plan(string id) => null;
    }

    /* Autostart probe double: records what the use case asks the platform to register.
     * Target feeds the follow decision - a path that exists stands for a live copy. */
    sealed class AutostartProbePlatform : IPlatformAdapter
    {
        public bool Registered { get; set; }
        public string? Target { get; set; }
        public List<(bool Enabled, string Arguments)> Calls { get; } = [];
        public bool AutoStart => Registered;
        public string? AutoStartTarget => Target;
        public void SetAutoStart(bool enabled, string[] arguments) => Calls.Add((enabled, string.Join(' ', arguments)));
        public void Launch(FlatItem item, Settings settings) => throw new NotSupportedException();
        public Task<bool> ProbePort(int port) => throw new NotSupportedException();
        public Task<bool?> ProbeProcess(string name) => throw new NotSupportedException();
        public Task<bool?> ProbeCmdline(string name, string marker) => throw new NotSupportedException();
        public void Reveal(string path) => throw new NotSupportedException();
        public void OpenText(string path) => throw new NotSupportedException();
    }
}
