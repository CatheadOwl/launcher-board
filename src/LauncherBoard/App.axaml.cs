using System.Linq;
using System.Globalization;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using FluentAvalonia.Styling;
using LauncherBoard.Engine;
using LauncherBoard.UI;

namespace LauncherBoard;

public partial class App : Application
{
    static Mutex? _singleInstance;
    static CancellationTokenSource? _showCts;
    static CancellationTokenSource? _bridgeCts;
    static readonly HostingNotices _hostingNotices = new();

    public static ConfigStore Store { get; private set; } = null!;
    public static SettingsService SettingsStore { get; private set; } = null!;
    public static StatusService Status { get; private set; } = null!;
    public static PinStore Pins { get; private set; } = null!;
    public static ModeStore Modes { get; private set; } = null!;
    public static ScriptRegistrar Registrar { get; private set; } = null!;
    public static IEmbedRunner Embed { get; private set; } = null!;
    public static IHostRunner Hosting { get; private set; } = null!;
    public static TrayController Tray { get; private set; } = null!;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // 单实例:同档第二个实例唤起第一个的面板后自退,免得双托盘图标各配各的清单;
        // 档位名进互斥/事件(--profile dev/release 并存)——跨档不撞名,dev 期双驻是既定现象。
        // (macOS has no cross-process named mutex: each process gets its own naming
        // session, isNew always reports true and two boards stack with two tray icons.
        // Ownership there is probed through the show pipe - a board that answers owns it.)
        bool isSecond;
        if (OperatingSystem.IsWindows())
        {
            _singleInstance = new Mutex(true, AppConfig.MutexName, out var isNew);
            isSecond = !isNew;
            if (isSecond)
            {
                // Ping the running board's show pipe and leave (best effort: a board that is
                // still starting up may not be listening yet, the connect timeout covers it)
                try { ShowSignal.Ping(AppConfig.ShowEventName); } catch { }
            }
        }
        else
        {
            // Second on non-Windows = the ping above answered; no board answering = first
            try { ShowSignal.Ping(AppConfig.ShowEventName); isSecond = true; }
            catch { isSecond = false; }
        }
        if (isSecond)
            Environment.Exit(0); // 第二实例没有任何资源要清理,立即退,免得僵尸进程迷惑人

        // 面板托盘常驻:窗口全关不算退,真退出只在托盘菜单
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Show pipe: one connection = one "show the panel" ping. Posted to the UI thread,
        // so a ping racing startup lands after Tray is assigned (the dispatcher drains
        // only once this startup method returns).
        _showCts = new CancellationTokenSource();
        _ = ShowSignal.ServeAsync(AppConfig.ShowEventName,
            () => { if (!_exiting) Dispatcher.UIThread.Post(() => Tray.ShowPanel()); }, _showCts.Token);

        // 设置先于清单定位加载(theme/configPath 是外观与定位的前置;优先序 --config > settings > home)
        SettingsStore = SettingsService.Default();
        SettingsStore.Load();
        ApplyTheme(SettingsStore.Settings.Theme);
        ApplyLanguage(SettingsStore.Settings.Language);

        // Identity self-heal on the live seam: the first Get() below persists
        // minted uuids for entries missing one - before Status/StartAll/UI ever key on them
        Store = new ConfigStore(ConfigLocator.Resolve(AppConfig.ConfigPath ?? SettingsStore.Settings.ConfigPath), healIds: true);
        // Registration commit target: home follows the profile; the
        // manifest path is passed per call because the settings page hot-swaps Store.Path
        Registrar = new ScriptRegistrar(ConfigLocator.HomeDirFor(AppConfig.Profile));
        // 线程契约:引擎层不碰 UI 框架,跨线程 marshal 在组装方注入
        Status = new StatusService(Store, Platform.Current, a => Dispatcher.UIThread.Post(a),
            () => SettingsStore.Settings.ProbeIntervalSeconds);
        Pins = PinStore.Default();
        Pins.Load();
        // 每卡启动模式偏好:生效模式 = 用户覆写 ?? 清单声明
        Modes = ModeStore.Default();
        Modes.Load();
        // Identity migration BEFORE any pins/modes consumer: the first Get()
        // heals the manifest ids in, then the sidecar stores rekey their legacy 组名/条目名
        // keys - the tray menu builds below (Tray.Init) and would otherwise OrderedPinned-
        // prune the not-yet-rekeyed alias pins as orphans (acceptance-day bug)
        var (_, healItems, _) = Store.Get();
        if (ManifestWriter.IdsComplete(Store.Path))
        {
            var aliasToId = healItems.ToDictionary(i => i.Alias, i => i.Id, StringComparer.Ordinal);
            Pins.Rekey(aliasToId);
            Modes.Rekey(aliasToId, healItems.Select(i => i.Id).ToList());
        }
        // 内嵌条目 runner:状态事件桥进 StatusService(覆写口),
        // UI 的 Started 订阅在各窗;marshal 与 StatusService 同款
        Embed = IEmbedRunner.Create(a => Dispatcher.UIThread.Post(a)); // 平台分流住缝内(IEmbedRunner.Create),组装方不问 OS
        Embed.StateChanged += (id, st) => Status.SetEmbedState(id, st);
        // 托管条目 runner:覆写口与 embed 同港——
        // 托管卡状态是第一方事件推送,轮询不再管它(轮询只服务外开普通条目)
        Hosting = IHostRunner.Create(a => Dispatcher.UIThread.Post(a));
        Hosting.StateChanged += (id, st) => Status.SetEmbedState(id, st);
        // Hosting notices: the pure sequencer derives the two notice moments
        // from the event stream; the mute gate (settings.json pref) rides here at the
        // adapter, the toast lives in UI.HostingNotifier. Events arrive marshaled on
        // the UI thread (same wire as the Status override above).
        Hosting.StateChanged += (id, st) =>
        {
            if (_hostingNotices.Feed(id, st.Note.Code) is { } kind && SettingsStore.Settings.NotificationsEnabled)
                HostingNotifier.Send(kind, id);
        };
        Tray = new TrayController(Store, Status, Pins);

        // Login-item follow: a registration whose exe is gone is pointed at this one, a
        // registration that still names a live copy is left alone (Engine/Autostart).
        // Best effort - a failure here never blocks startup.
        try { Autostart.Follow(Platform.Current, AppConfig.Profile); }
        catch (Exception e) { Console.Error.WriteLine($"[launcher-board] autostart path refresh failed: {e.Message}"); }

        // avares URI 按程序集名解析:AssemblyName 是 launcher-board(小写),别写成 LauncherBoard
        using var iconStream = AssetLoader.Open(new Uri("avares://launcher-board/Assets/icon.png"));
        // Tray icon composition (base + running badge + dev dot) moved into TrayController -
        // the status-pulse hook lives there; Init takes the base bitmap instead of a frozen WindowIcon
        Tray.Init(new Avalonia.Media.Imaging.Bitmap(iconStream));

        Status.Start();
        // 自启托管:板面起来即按 after/延迟错峰拉起托管项——
        // 不声明的条目零变化;轮询活起来再拉,状态事件即刻有港可进。
        // 呈现面 = 生效模式(内嵌偏好 ?? 清单声明):内嵌生效条目走 ConPTY 面,槽不自动
        // 弹开(点卡片再看);无头条目照旧管道捕获。settings = 清单 Settings(解释器映射)
        var (manifestSettings, manifestItems, _) = Store.Get();
        Hosting.StartAll(manifestItems, manifestSettings, it => Modes.IsEmbed(it));
        // Hosting control bridge: the board is the sole hosting-runtime owner,
        // external clients (CLI hosting verbs) forward here; profile suffix keeps dev/release apart
        _bridgeCts = new CancellationTokenSource();
        _ = HostingBridge.ServeAsync(HostingBridge.PipeNameFor(AppConfig.Profile),
            command => HostingBridge.Handle(Hosting, Store, command), _bridgeCts.Token);
        base.OnFrameworkInitializationCompleted();
    }

    /* 主题三态(设置页):system = 跟随系统(FA PreferSystemTheme),
     * light/dark = Avalonia RequestedThemeVariant 覆盖;设置页切换时即时调用。 */
    public static void ApplyTheme(string? theme)
    {
        var fa = Current!.Styles.OfType<FluentAvaloniaTheme>().FirstOrDefault();
        if (fa is not null) fa.PreferSystemTheme = theme is "system" or null;
        Current.RequestedThemeVariant = theme switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    /* Language selection: the ResX satellite for CurrentUICulture
     * carries the wording (language is an adapter property). "system"
     * restores the OS default captured at process start - without the snapshot, a
     * previous en-US/zh-CN pick could never be undone (the reported "follow system
     * has no effect" bug). Hot-swap route (an INPC-notification hot-swap service was rejected):
     * re-dump the table into Application.Resources so every {DynamicResource} reader
     * updates live; the tray lives outside any visual root, so it refreshes itself
     * explicitly. Called at startup (before any window / tray is built) and on the
     * settings-page switch; the UI thread's CurrentUICulture needs the explicit set
     * alongside the appdomain default for worker threads. */
    static readonly CultureInfo SystemUICulture = CultureInfo.CurrentUICulture; // process start = OS default

    public static void ApplyLanguage(string? lang)
    {
        var ci = lang switch
        {
            "zh-CN" => new CultureInfo("zh-CN"),
            "en-US" => new CultureInfo("en-US"),
            _ => SystemUICulture,
        };
        CultureInfo.DefaultThreadCurrentUICulture = ci;
        CultureInfo.CurrentUICulture = ci;
        Strings.PopulateResources(Current!.Resources);
        Tray?.RefreshLanguage();
    }

    static volatile bool _exiting;

    public static void RequestExit()
    {
        _exiting = true;
        _showCts?.Cancel(); // stop the show pipe listener; its handle dies with the process, no Dispose race with the listener thread
        Tray.Dispose();
        try { Embed.StopAll(); } catch { } // embed 条目生命周期随板面——退出先收口控制台会话
        try { Hosting.StopAll(); } catch { } // 托管项随板面收口,强杀兜底由 job 兜住
        _bridgeCts?.Cancel(); // 桥随板面撤(CLI 侧从此得到 board-not-running)
        Status.Stop();
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
}
