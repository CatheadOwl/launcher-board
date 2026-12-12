using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Devolutions.Terminal.Connection;
using FluentAvalonia.Styling;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Windowing;
using LauncherBoard.Engine;
using LauncherBoard.Model;

namespace LauncherBoard.UI;

/* 唯一的主面板。窗口壳 = FAAppWindow(FAControlsGallery 同款):
 * FA 内建标题栏(32px 透明拖拽带 + 图标/标题文字)+ Win11 Mica 背景——"原生感"的来源,不是控件能补的。
 * 拖拽带:FA 的 TitleBar 角色 → HTCAPTION 路径在 Avalonia 12.1.4 Windows 引擎上不通
 * (avalonia-docs#979,NC 指针事件到不了系统移动循环,稳定版 12.1.4 仍坏,修复只在夜间版),
 * 故 OnApplyTemplate 里剥掉 DefaultTitleBar 的角色、拖拽改走本类 OnPointerPressed 的托管 BeginMoveDrag。
 * TitleBar.BackgroundColor=Transparent 是另一处实测修复:FA3 下 TitleBarBackground 资源解析不到,
 * DefaultTitleBar 背景为 null 不参与客户端命中,拖拽区只剩图标+标题文字的字形(~80px)。
 * 不用自绘 TitleBarHost:FA3 NavigationView 内容区根画满 Layer 背景,
 * 自绘层放 Nav 之下穿不透、放之上盖汉堡按钮,都拖不动(曾以自绘 TitleBarHost 实测全窗不可拖,故弃)。
 * 刷新纪律:5s 轮询 tick 只对既有行 VM 做原位状态更新(ItemRow.Update,值变了才发通知),
 * 绝不整体替换 ItemsSource——否则滚动位置每 5s 归零、全列表视觉抖动。
 * 结构级重建(Rebuild)只发生在:窗口打开、切导航/搜索、条目结构签名变化(配置增删改);
 * pin toggle 走 RenderRows——rowSig 感知顺序变化换一次 ItemsSource(用户主动动作,滚动归零可接受)。
 * 点关闭 = 缩回托盘;真退出只在托盘菜单。 */
public partial class MainWindow : FAAppWindow
{
    readonly Dictionary<string, ItemRow> _rowById = new();
    string _structureSig = "";
    string _rowSig = "";
    bool _initialized;

    /* ===== Hosting overview page =====
     * A standalone nav item (routing by reference equality) + in-place row-VM updates
     * (the main-panel discipline): full rebuilds happen only on page enter / structure
     * change / language switch; ticks only Update.
     * The Tag is a NUL-prefixed sentinel - a group name can collide with almost any
     * string, but NUL cannot enter a TOML group name. */
    const string HostingNavTag = "\u0001hosting";
    const string RunningNavTag = "\u0002running";
    FANavigationViewItem? _hostingNavItem;
    FANavigationViewItem? _runningNavItem;
    readonly Dictionary<string, HostingRow> _hostRows = new();

    /* ===== Universal filter view (the pane-top search, nav-pane law) =====
     * Typing shows cross-group results on the main panel from any page; clearing
     * restores the page the query started from; clicking any nav item just clears
     * (no restore - ItemInvoked is user navigation, programmatic re-seating fires
     * none, which is why the settings jump below can keep a query alive). */
    Page _preSearchPage = Page.Main;
    bool _searchWasActive;

    public MainWindow()
    {
        InitializeComponent();
        // ExtendsContentIntoTitleBar 保持默认 false:FA 自动给 32px 拖拽带 + ContentMargin 让位(见类注释)
        // 拖拽带实测量刑(WM_NCHITTEST 扫描):FA3 下 TitleBarBackground 资源解析不到,DefaultTitleBar
        // 背景为 null 不参与命中,拖拽区只剩图标+标题文字的字形(~80px)。官方 API 钉透明背景,
        // 让面板整条可命中(SetTitleBarColors 写入窗口资源,优先级高于主题),Mica 依旧透底。
        TitleBar.BackgroundColor = Colors.Transparent;
        TitleBar.InactiveBackgroundColor = Colors.Transparent;
        // hint 提前到显示前:OnOpened 再设可能错过 backdrop 应用时机(OnOpened 再确认一次)
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Mica };
        Closing += (_, e) => { e.Cancel = true; Hide(); };
        App.Status.Updated += () => Dispatcher.UIThread.Post(OnTick);
        Search.TextChanged += SearchTextChanged; // 普通 .NET 事件,XAML 特性挂不上,在代码里订阅
        Nav.ItemInvoked += NavItemInvoked;       // FA TypedEventHandler 同款,XAML 挂不上
        // 设置页事件:ValueChanged 是 FA 的 TypedEventHandler、ToggleButton 系只有 IsCheckedChanged——
        // 都不是 XAML 特性能挂的形状,一律代码里订阅
        AutoStartToggle.IsCheckedChanged += AutoStartToggled;
        NotifyToggle.IsCheckedChanged += NotifyToggled;
        ProbeInterval.ValueChanged += ProbeIntervalChanged;
        ThemeChoice.SelectionChanged += ThemeSelectionChanged;
        ScaleChoice.SelectionChanged += ScaleSelectionChanged;
        LanguageChoice.SelectionChanged += LanguageSelectionChanged;
        // 界面缩放启动应用(App.ApplyTheme 启动先例同款):NormalizeScale 守手写异常值
        ApplyUiScale(AppSettings.NormalizeScale(App.SettingsStore.Settings.UiScale));
        Opened += (_, _) => { Rebuild(structureChanged: true); _initialized = true; };
        // Accessibility reads of the navigation pane must never reach the third-party
        // repeater peers unguarded. The repeaters are template parts that join the tree
        // on their own schedule inside a layout pass, so the guard runs after every pass:
        // by then each one is in the tree, and no read is serviced until the pass returns.
        LayoutUpdated += (_, _) => RepeaterPeerGuard.GuardTree(this);
        // 内嵌终端槽:ConnectionReady 建控件并展开槽位——
        // 托盘冷启动的条目也开得进面板;面板窗全程单实例(关闭=Hide),订阅无多窗泄漏面
        App.Embed.ConnectionReady += (id, conn) => Dispatcher.UIThread.Post(() => OnEmbedConnectionReady(id, conn));
        // 托管×内嵌面:HostRunner 的内嵌呈现 spawn 同样经 ConnectionReady 建槽——
        // 单一持有者:连接归 HostRunner,槽只是视图;重启再入即换装新控件
        App.Hosting.ConnectionReady += (id, conn) => Dispatcher.UIThread.Post(() => OnHostConnectionReady(id, conn));
        // 拖拽登记:整窗是落点。DragOver 只裁决光标(单文件且
        // 过 StartLine.IsRegistrable = Copy,否则 None);Drop 弹一步窗。TextBox 自身的
        // 文本落放先标 Handled,路由到窗这里只剩未认领的拖拽,互不干扰。
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, PanelDragOver);
        DragDrop.AddDropHandler(this, PanelDrop);
    }

    /* 拖拽带托管拖拽(avalonia-docs#979 配套):
     * OnApplyTemplate 把 FA 模板 DefaultTitleBar 的 TitleBar 角色剥成 None(必须 LocalValue——
     * Style 压不过模板的 Template 优先级,实测踩中),拖拽带回归 HTCLIENT、客户端事件可达;
     * 左键按下走官方 BeginMoveDrag(SC_MOVE 系统循环,贴边吸附照旧);
     * 双击(计时 <500ms)切最大化/还原;右键由 FA 的 WM_RBUTTONUP 接管弹系统菜单,这里不管。 */
    readonly System.Diagnostics.Stopwatch _lastTitlePress = System.Diagnostics.Stopwatch.StartNew();

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        // FA 模板的 DefaultTitleBar 自带 ElementRole=TitleBar → HTCAPTION;Avalonia 12.1.4 的
        // Windows NC 指针路径接不上系统移动循环(整带拖不动),故剥成 None 走客户端托管拖拽。
        // LocalValue 优先级高于模板内的 Template 值,必定生效。
        if (e.NameScope.Find<Panel>("DefaultTitleBar") is { } titleBar)
            WindowDecorationProperties.SetElementRole(titleBar, WindowDecorationsElementRole.None);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var pt = e.GetCurrentPoint(this);
        if (pt.Position.Y < TitleBar.Height && pt.Properties.IsLeftButtonPressed && e.Source is not Button)
        {
            if (_lastTitlePress.ElapsedMilliseconds < 500)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                _lastTitlePress.Restart();
                e.Handled = true;
                return;
            }
            _lastTitlePress.Restart();
            BeginMoveDrag(e);
            e.Handled = true;
            return;
        }
        base.OnPointerPressed(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // FAControlsGallery 同款:Win11 开 Mica(高对比度主题除外)
        if (IsWindows11 && ActualThemeVariant != FluentAvaloniaTheme.HighContrastTheme)
        {
            Background = Brushes.Transparent;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Mica };
        }
        // 证据驱动:实际达到的透明级别落盘(Mica 没生效时别靠截图猜)
        _ = Task.Run(async () =>
        {
            await Task.Delay(1200);
            var line = $"{DateTime.Now:HH:mm:ss} actual ActualTransparencyLevel = {ActualTransparencyLevel} (hint = Mica)\n";
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "launcher-board-ui.log"), line);
        });
    }

    static string StructureSig(IReadOnlyList<FlatItem> items, IReadOnlyList<Failure> errors) =>
        string.Join("|", items.Select(i => $"{i.Id}:{(i.Enabled ? 1 : 0)}:{i.Desc?.GetHashCode()}"))
        + "#" + errors.Count + "@" + (errors.Count > 0 ? errors[0].Describe() : "");

    /* Poll tick: structure unchanged -> status-only in-place updates (zero scroll or
     * layout churn); while the hosting page is visible only its rows update */
    void OnTick()
    {
        if (!_initialized) return;
        var (_, items, errors) = App.Store.Get();
        if (StructureSig(items, errors) != _structureSig)
        {
            if (HostingPage.IsVisible) { RenderHostingPage(); return; } // page self-rebuild, nav untouched (settings precedent)
            Rebuild(structureChanged: true);
            return;
        }
        if (HostingPage.IsVisible) { UpdateHostingRows(); return; }
        var snap = App.Status.Snapshot;
        UpdateRunningBadge(snap);
        // Running filter view: membership is status-driven - the row set re-evaluates
        // every tick (RenderRows' rowSig guard degrades this to an in-place update
        // when nothing crossed the green-light line); the pure-INPC path would leave
        // ghost rows for entries that stopped running.
        if (RunningViewActive()) { RenderRows(structureChanged: false); return; }
        foreach (var r in _rowById.Values) r.Update(snap.GetValueOrDefault(r.Item.Id), App.Hosting.IsRunning(r.Item.Id));
        UpdateStatLine(snap);
    }

    void Rebuild(bool structureChanged)
    {
        // While the settings page is selected, leave the nav and the list alone (the
        // gallery's official warning: the built-in settings item has a null Tag and the
        // auto-reselection below would read that as "selection lost" and yank to the
        // first item); returning to the main panel re-runs Rebuild via NavSelectionChanged.
        // The hosting overview page follows the same law: it renders itself, and the nav
        // rebuild waits for the Rebuild that runs when the main panel comes back.
        if (ReferenceEquals(Nav.SelectedItem, Nav.SettingsItem)) return;
        if (HostingPage.IsVisible) { RenderHostingPage(); return; }

        var (_, items, errors) = App.Store.Get();
        _structureSig = StructureSig(items, errors);
        if (structureChanged) _rowById.Clear(); // 条目变了,旧 VM 全作废

        var groups = items.Where(i => i.Enabled).Select(i => i.Group).Distinct().ToList();
        var navSig = string.Join("|", groups);
        if ((string?)Nav.Tag != navSig)
        {
            Nav.Tag = navSig;
            Nav.MenuItems.Clear();
            Nav.MenuItems.Add(MakeNavItem(Strings.GroupTitleAll, "", "\uE80F")); // Home
            Nav.MenuItems.Add(_hostingNavItem = MakeNavItem(Strings.HostingPageTitle, HostingNavTag, "\uE8FD"));
            // Third filter view; the separator below it is the filter-block /
            // custom-group divide (Microsoft To Do sidebar IA, settled 2026-11-12):
            // above = computed views, below = manifest containers
            Nav.MenuItems.Add(_runningNavItem = MakeNavItem(Strings.RunningPageTitle, RunningNavTag, "\uE768"));
            Nav.MenuItems.Add(new FANavigationViewItemSeparator());
            for (var i = 0; i < groups.Count; i++)
                Nav.MenuItems.Add(MakeNavItem(groups[i], groups[i], GroupGlyph(i)));
        }
        var selected = Nav.SelectedItem as FANavigationViewItem;
        var selectedTag = selected?.Tag as string;
        var hostingSelected = selected is not null && ReferenceEquals(selected, _hostingNavItem);
        var runningSelected = selected is not null && ReferenceEquals(selected, _runningNavItem);
        if (Nav.SelectedItem is null || selectedTag is null
            || (!hostingSelected && !runningSelected && selectedTag != "" && !groups.Contains(selectedTag)))
            Nav.SelectedItem = Nav.MenuItems.OfType<FANavigationViewItem>().First();

        // InfoBar:只在内容变化时赋值,避免无谓的绑定刷新
        var lastErr = errors.Count > 0 ? FailureText.Text(errors[^1]) : null; // code -> localized sentence at the UI edge
        if (CfgWarn.Message != lastErr) CfgWarn.Message = lastErr;
        CfgWarn.IsOpen = errors.Count > 0;

        RenderRows(structureChanged);
    }

    /* Segoe Fluent Icons 字形池:组图标按序取,同组永远同一个图标 */
    static readonly string[] GroupGlyphPool =
    {
        "\uE8B7", // Folder
        "\uE73A", // CheckList
        "\uE71D", // Globe
        "\uE77B", // Contact
        "\uE70F", // Edit
        "\uE8A5", // Document
        "\uE8FD", // Diagnostic
    };

    static string GroupGlyph(int index) => GroupGlyphPool[index % GroupGlyphPool.Length];

    static FANavigationViewItem MakeNavItem(string header, string tag, string glyph)
    {
        return new FANavigationViewItem
        {
            Content = header,
            Tag = tag,
            IconSource = new FAFontIconSource { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") }
        };
    }

    /* Page routing: the built-in settings gear = the settings page; the hosting nav
     * item = the hosting overview page; everything else falls back to the main
     * panel. The hosting item routes by reference equality (the Tag is display-only),
     * so a colliding group name can never be misread as the page. */
    void NavSelectionChanged(object? sender, FANavigationViewSelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.SelectedItem, Nav.SettingsItem)) { ShowPage(Page.Settings); return; }
        if (_hostingNavItem is not null && ReferenceEquals(e.SelectedItem, _hostingNavItem))
        {
            // The hosting page is not visible yet: borrow a Rebuild so the nav headers
            // (Tag force-cleared by a language switch) and the main-panel rows catch
            // up first, then switch pages
            Rebuild(structureChanged: false);
            ShowPage(Page.Hosting);
            return;
        }
        ShowPage(Page.Main);
        Rebuild(structureChanged: false);
    }

    /* Mutually exclusive page switch: main panel / settings / hosting overview;
     * entering a page refreshes it (the settings precedent) */
    enum Page { Main, Settings, Hosting }

    void ShowPage(Page p)
    {
        MainContent.IsVisible = p == Page.Main;
        SettingsPage.IsVisible = p == Page.Settings;
        HostingPage.IsVisible = p == Page.Hosting;
        if (p == Page.Settings) RefreshSettingsPanel();
        if (p == Page.Hosting) RenderHostingPage();
    }

    /* ===== Hosting overview page rendering =====
     * One screen lists everything: the board autostart status + every hosted entry
     * (across groups). Full rebuild = page enter / structure change / language switch
     * (the render is idempotent); ticks go through UpdateHostingRows in-place updates
     * (the main-panel discipline - the list is small, the discipline is not). */
    void RenderHostingPage()
    {
        var (_, items, _) = App.Store.Get();
        var hosted = items.Where(i => i.Enabled && i.Hosting is not null).ToList();

        // Overview first item: the board's own autostart status (registry read; the toggle
        // lives in Settings, this page is read-only)
        var auto = false;
        try { auto = Platform.Current.AutoStart; } catch { }
        BoardAutostartState.Text = Strings.T(auto ? "Hosting.AutostartOn" : "Hosting.AutostartOff");

        var snap = App.Status.Snapshot;
        var rows = new List<HostingRow>();
        var fresh = new Dictionary<string, HostingRow>();
        foreach (var i in hosted)
        {
            var r = _hostRows.TryGetValue(i.Id, out var existing) ? existing : new HostingRow(i);
            r.Update(snap.GetValueOrDefault(i.Id), App.Hosting.IsRunning(i.Id), App.Hosting.RestartCount(i.Id));
            fresh[i.Id] = r;
            rows.Add(r);
        }
        _hostRows.Clear();
        foreach (var kv in fresh) _hostRows[kv.Key] = kv.Value;
        HostRows.ItemsSource = rows;
        HostRowsScroll.IsVisible = hosted.Count > 0;
        HostingEmpty.IsVisible = hosted.Count == 0;
        UpdateHostingHeader();
        // Capability banner (core fact): where startup hosting has no implementation the
        // page says so - the rows stay visible with their buttons disabled
        var hostingSupported = PlatformCapabilities.Hosting;
        if (HostingUnsupportedBar.IsOpen != !hostingSupported) HostingUnsupportedBar.IsOpen = !hostingSupported;
        if (!hostingSupported) HostingUnsupportedBar.Message = ItemRow.HostingUnsupportedReasonText;
    }

    void UpdateHostingRows()
    {
        var snap = App.Status.Snapshot;
        foreach (var r in _hostRows.Values)
        {
            r.Update(snap.GetValueOrDefault(r.Item.Id), App.Hosting.IsRunning(r.Item.Id), App.Hosting.RestartCount(r.Item.Id));
            if (r.TailOpen) r.SetTailText(App.Hosting.Tail(r.Item.Id)); // the engine buffer dies with the child; the VM keeps the last capture
        }
        UpdateHostingHeader();
    }

    void UpdateHostingHeader()
    {
        var snap = App.Status.Snapshot;
        var running = _hostRows.Values.Count(r => snap.GetValueOrDefault(r.Item.Id)?.IsRunning == true);
        HostingSub.Text = Strings.T("Hosting.Stat", _hostRows.Count, running);
    }

    /* Hosting start/stop (shared by the overview page and the main-panel hosted card):
     * direct in-process HostRunner connection, never the bridge (the bridge
     * serves off-board CLI clients only). State flows back through StateChanged ->
     * the Status override port into the tick; one extra in-place refresh here gives
     * immediate feedback. Start = the manual GAVE UP reset (reset-failed twin). */
    void HostAction(string id)
    {
        var (settings, items, _) = App.Store.Get();
        if (App.Hosting.IsRunning(id)) _ = App.Hosting.StopAsync(id);
        else
        {
            var it = items.FirstOrDefault(i => i.Id == id); // fresh read: the VM may hold a pre-edit snapshot
            if (it is null || it.Hosting is null) return;   // gone from the manifest / hosting undeclared: nobody to start
            // presentation face = effective mode (embed preference ?? manifest declaration);
            // the holder, limiter and sweep are identical on both faces
            App.Hosting.Start(it, settings, App.Modes.IsEmbed(it));
        }
        UpdateHostingRows();
        SyncHostedMainRows();
    }

    /* Immediate main-panel hosted-card button sync (no waiting for the next tick) */
    void SyncHostedMainRows()
    {
        var snap = App.Status.Snapshot;
        foreach (var r in _rowById.Values)
            r.Update(snap.GetValueOrDefault(r.Item.Id), App.Hosting.IsRunning(r.Item.Id));
    }

    void HostActionClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is HostingRow r) HostAction(r.Item.Id);
    }

    void CardHostActionClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ItemRow r) HostAction(r.Item.Id);
    }

    /* Tail toggle: opening reads the ring buffer once; incremental refresh rides the
     * tick (UpdateHostingRows) */
    void HostTailClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not HostingRow r) return;
        r.SetTail(!r.TailOpen);
        if (r.TailOpen) r.SetTailText(App.Hosting.Tail(r.Item.Id));
    }

    /* 每次进设置页都回填:自启读注册表现状(系统态为准),其余读设置快照。
     * 回填期间压住事件——程序性赋值不该反向写注册表/设置文件。 */
    bool _loadingSettingsUi;

    void RefreshSettingsPanel()
    {
        _loadingSettingsUi = true;
        try
        {
            var s = App.SettingsStore.Settings;
            var auto = false;
            try { auto = Platform.Current.AutoStart; } catch { }
            AutoStartToggle.IsChecked = auto;
            NotifyToggle.IsChecked = s.NotificationsEnabled;
            // The notify base is Windows-only in this build: elsewhere the toggle is
            // disabled and says why, instead of promising banners
            NotifyToggle.IsEnabled = HostingNotifier.IsSupported;
            DisabledHint.Set(NotifyToggle, HostingNotifier.IsSupported ? null : Strings.T("Settings.NotificationsUnsupported"));
            ProbeInterval.Value = Math.Clamp(s.ProbeIntervalSeconds, 1, 60);
            ThemeChoice.SelectedIndex = s.Theme switch { "light" => 1, "dark" => 2, _ => 0 };
            LanguageChoice.SelectedIndex = s.Language switch { "zh-CN" => 1, "en-US" => 2, _ => 0 };
            ScaleChoice.SelectedIndex = AppSettings.NormalizeScale(s.UiScale) switch { 1.25 => 1, 1.5 => 2, _ => 0 };
            ConfigPathText.Text = App.Store.Path;
        }
        finally { _loadingSettingsUi = false; }
    }

    void AutoStartToggled(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi) return;
        var on = AutoStartToggle.IsChecked == true;
        try { Autostart.Set(Platform.Current, on, AppConfig.Profile); }
        catch (Exception ex)
        {
            AutoStartToggle.IsChecked = !on; // 写系统失败:回退开关,不假装成功
            Console.Error.WriteLine($"[launcher-board] autostart setting failed: {ex.Message}");
        }
    }

    /* Global mute: one bool in settings.json, gates the whole notify
     * base (hosting notices today, the gaps disconnect toast when it wires in). */
    void NotifyToggled(object? sender, RoutedEventArgs e)
    {
        if (_loadingSettingsUi) return;
        var s = App.SettingsStore.Settings;
        var on = NotifyToggle.IsChecked == true;
        if (s.NotificationsEnabled == on) return;
        s.NotificationsEnabled = on;
        App.SettingsStore.Save();
    }

    void ProbeIntervalChanged(object? sender, FANumberBoxValueChangedEventArgs e)
    {
        if (_loadingSettingsUi) return;
        var raw = ProbeInterval.Value;
        var v = (int)Math.Clamp(raw is double d ? d : 5, 1, 60);
        var s = App.SettingsStore.Settings;
        if (s.ProbeIntervalSeconds == v) return;
        s.ProbeIntervalSeconds = v;
        App.SettingsStore.Save();
    }

    void ThemeSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettingsUi || ThemeChoice.SelectedItem is not ComboBoxItem { Tag: string t }) return;
        var s = App.SettingsStore.Settings;
        if (s.Theme == t) return;
        s.Theme = t;
        App.SettingsStore.Save();
        App.ApplyTheme(t);
    }

    void ScaleSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettingsUi || ScaleChoice.SelectedItem is not ComboBoxItem { Tag: string t }
            || !double.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, out var raw)) return;
        var v = AppSettings.NormalizeScale(raw);
        var s = App.SettingsStore.Settings;
        if (s.UiScale == v) return;
        s.UiScale = v;
        App.SettingsStore.Save();
        ApplyUiScale(v);
    }

    /* Language pick: persist, then hot-swap in place -
     * App.ApplyLanguage re-dumps the string table into Application.Resources so every
     * {DynamicResource} text updates live; the tray refreshes itself inside it. What
     * DynamicResource cannot reach is re-rendered here: page header / footer /
     * visible rows via Rebuild, all row notes (off-screen rows too), and the settings
     * panel. Known boundary: dialogs already open keep their wording (short-lived). */
    void LanguageSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingSettingsUi || LanguageChoice.SelectedItem is not ComboBoxItem { Tag: string t }) return;
        var s = App.SettingsStore.Settings;
        if (s.Language == t) return;
        s.Language = t;
        App.SettingsStore.Save();
        App.ApplyLanguage(t);
        Nav.Tag = null; // nav item headers are code-built strings: force the pane rebuild
        RefreshSettingsPanel();
        Rebuild(structureChanged: false); // no-op while the settings page is showing
        if (HostingPage.IsVisible) RenderHostingPage(); // badges/labels are code-side strings: rebuild in place
        foreach (var r in _rowById.Values)
            r.Update(App.Status.Snapshot.GetValueOrDefault(r.Item.Id), App.Hosting.IsRunning(r.Item.Id));
    }

    /* 界面缩放(整窗 zoom):ScaleTransform 压 ZoomRoot 根,
     * 文字/图标/卡片同步重排;= 1.0 清 Transform 不背无谓变换;窗口最小尺寸同步放大防内容挤死。
     * 已知边界:弹层(右键菜单/气泡)是独立可视根不跟随,内嵌终端字号归控件自己 */
    void ApplyUiScale(double f)
    {
        ZoomRoot.LayoutTransform = f == 1.0 ? null : new ScaleTransform(f, f);
        MinWidth = 720 * f;
        MinHeight = 500 * f;
    }

    /* ===== 内嵌终端 =====
     * 每张 embed 卡片 toggle 自己的终端槽(卡下展开,多卡可同时展开互不占地):
     * 未跑 = 启动并展开;开 = 收起(进程照跑);收 = 展开。停止只在槽头 ✕
     * (StopAsync = 控制台会话关闭 = 进程树终止,「关窗即停」内嵌同款)。
     * 控件每条目一份缓存(_termControls),重开 = 同实例重挂——同一可视实例不能挂两个父,
     * ItemsSource 换装前先 SetTerm(null) 清场、换装后回填(RenderRows)。 */
    readonly Dictionary<string, Devolutions.Terminal.TermControl> _termControls = new();
    readonly HashSet<string> _termOpenIds = new();
    // 用户主动动作(卡片/按钮)发起的托管内嵌启动 = ConnectionReady 时开槽;
    // boot 的 StartAll 拉起不弹槽(槽保持收起,点卡片再看)
    readonly HashSet<string> _hostEmbedAutoOpen = new();

    void ActivateEmbed(FlatItem it)
    {
        if (!App.Embed.IsRunning(it.Id))
        {
            var (settings, _, _) = App.Store.Get();
            App.Embed.Start(it, settings); // ConnectionReady → 建控件 + 开槽
            return;
        }
        ToggleSlot(it.Id);
    }

    /// <summary>槽位开关(开 → 收,收 → 开);进程存续与槽位无关(收起不停)。</summary>
    void ToggleSlot(string id)
    {
        if (_termOpenIds.Remove(id)) ApplyTermState(id);   // 开 → 收(进程照跑)
        else { _termOpenIds.Add(id); ApplyTermState(id); } // 收 → 开
    }

    /// <summary>托管×内嵌:启动动词的同一面——不在跑则经 HostAction 以内嵌呈现 spawn
    /// (ConnectionReady 自动开槽);在跑且有槽即翻槽;在跑无槽(boot 拉起/重启后)
    /// 即绑现成连接开槽。单一持有者:连接归 HostRunner,槽只是视图。</summary>
    void ActivateHostEmbed(FlatItem it)
    {
        if (!App.Hosting.IsRunning(it.Id))
        {
            _hostEmbedAutoOpen.Add(it.Id);
            HostAction(it.Id);
            return;
        }
        if (_termControls.ContainsKey(it.Id)) ToggleSlot(it.Id);
        else BindHostSlot(it.Id);
    }

    /// <summary>HostRunner 内嵌呈现 spawn 的接槽点:建控件;重启再入(同 id 新连接)换装;
    /// 用户主动启动或槽已开着 = 展开,boot 拉起 = 保持收起。</summary>
    void OnHostConnectionReady(string id, IRestartableTerminalConnection conn)
    {
        var (_, items, _) = App.Store.Get();
        if (!items.Any(i => i.Id == id)
            || App.Hosting.Plan(id) is not { } cmd) return; // 配置里已没了/已停,没人认领
        if (_termControls.Remove(id, out var stale))
            _ = stale.CloseAsync(); // 重启再入:旧连接的控件退场(连接已随 WaitExit 收尾)
        _termControls[id] = EmbedTerminalHost.Create(conn, cmd);
        if (_termOpenIds.Contains(id) || _hostEmbedAutoOpen.Remove(id))
        {
            _termOpenIds.Add(id);
            ApplyTermState(id);
        }
    }

    /// <summary>在跑但无控件(boot 拉起/槽关着重启完):绑现成连接直接开槽。</summary>
    void BindHostSlot(string id)
    {
        if (App.Hosting.Get(id) is not { } conn || App.Hosting.Plan(id) is not { } cmd) return;
        _termControls[id] = EmbedTerminalHost.Create(conn, cmd);
        _termOpenIds.Add(id);
        ApplyTermState(id);
    }

    void OnEmbedConnectionReady(string id, Devolutions.Terminal.Connection.IRestartableTerminalConnection conn)
    {
        if (!_termControls.ContainsKey(id))
        {
            var (_, items, _) = App.Store.Get();
            var it = items.FirstOrDefault(i => i.Id == id);
            if (it is null || App.Embed.Plan(id) is not { } cmd)
            { _ = App.Embed.StopAsync(id); return; } // 配置里已没了/已停,没人认领
            _termControls[id] = EmbedTerminalHost.Create(conn, cmd);
            _termOpenIds.Add(id); // 启动即展开(主动动作)
        }
        ApplyTermState(id);
    }

    void ApplyTermState(string id)
    {
        if (_rowById.TryGetValue(id, out var row))
            row.SetTerm(_termControls.GetValueOrDefault(id), _termOpenIds.Contains(id));
    }

    /// <summary>槽头停止钮的分流:托管条目 = 托管契约(HostRunner job 整树收口,限流不记
    /// 崩溃);纯内嵌条目 = 既有会话关闭路径。两条路都同槽清理。</summary>
    async Task StopSlot(string id, bool hosted)
    {
        _termOpenIds.Remove(id);
        if (hosted) await App.Hosting.StopAsync(id);
        else await App.Embed.StopAsync(id);
        if (_termControls.Remove(id, out var c))
            try { await c.CloseAsync(); } catch { /* 连接已收,尽力而为 */ }
        ApplyTermState(id);
    }

    void EmbedStopClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ItemRow r)
            _ = StopSlot(r.Item.Id, hosted: r.Item.Hosting is not null);
    }

    async void BrowseConfigClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Strings.T("Picker.ConfigTitle"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(Strings.T("Picker.ConfigType")) { Patterns = ["*.toml"] }],
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;
        var s = App.SettingsStore.Settings;
        if (s.ConfigPath == path) return;
        s.ConfigPath = path;
        App.SettingsStore.Save();
        App.Store.SetPath(path); // 热换;坏路径走既有"解析失败带错误"语义
        _ = App.Status.ProbeNowAsync();
        ConfigPathText.Text = App.Store.Path;
    }

    string? CurrentGroup() =>
        (Nav.SelectedItem as FANavigationViewItem)?.Tag as string is { } t && t != "" ? t : null;

    /* Default group for the new-entry dialogs: the group view the dialog opens from.
     * Only a real group view carries a default - search is its own view (a query IS
     * the view), the Running filter has no group, and other pages have no New button;
     * everything else falls back to the draft's own first-group default. */
    string? ViewDefaultGroup()
    {
        if (CurrentPage() != Page.Main) return null;
        if (!string.IsNullOrEmpty(Search.Text?.Trim())) return null;
        if (RunningViewActive()) return null;
        return CurrentGroup();
    }

    /* The Running filter view is identified by nav-item reference equality (the
     * sentinel Tag is display-only, same law as the hosting page) - CurrentGroup
     * must never see the sentinel, so callers gate on this first. */
    bool RunningViewActive() =>
        Nav.SelectedItem is FANavigationViewItem s && ReferenceEquals(s, _runningNavItem);

    /* Nav badge = live running count on the Running filter item (FA InfoBadge value
     * form, To Do-style); removed at zero. Rides RenderRows / the poll tick - the
     * only two places the count can move. */
    void UpdateRunningBadge(IReadOnlyDictionary<string, ItemStatus> snap)
    {
        if (_runningNavItem is null) return;
        var n = snap.Values.Count(s => s.IsRunning);
        if (n > 0)
        {
            if (_runningNavItem.InfoBadge is not FAInfoBadge { Value: var v } || v != n)
                _runningNavItem.InfoBadge = new FAInfoBadge { Value = n };
        }
        else if (_runningNavItem.InfoBadge is not null)
            _runningNavItem.InfoBadge = null;
    }

    /* Page-header count = the same snapshot the rows read. Rides RenderRows and the poll
     * tick - the same two places as the nav badge: a tick that flips a row's light has to
     * move the count with it, or the header keeps announcing the count of the last rebind.
     * _rowById holds exactly the rows on screen, so its count is the "shown" figure. */
    void UpdateStatLine(IReadOnlyDictionary<string, ItemStatus> snap) =>
        GroupSub.Text = Strings.T("Main.Stat", _rowById.Count, snap.Values.Count(s => s.IsRunning));

    /* structureChanged = the row VMs were just recreated wholesale (config write path):
     * the ItemsSource swap is then mandatory even when the id sequence is unchanged
     * (field-only edit, no-op save) - skipping it leaves the screen bound to orphaned
     * old VMs while ticks and terminal slots land on the invisible new ones: rows
     * freeze and embed launch seems to do nothing until a search reshuffle re-swaps. */
    void RenderRows(bool structureChanged)
    {
        var (_, items, _) = App.Store.Get();
        var snap = App.Status.Snapshot;
        var filter = Search.Text?.Trim();
        // Search = the universal filter view: cross-group over all enabled entries,
        // no composition with the other views (a query IS the view); otherwise the
        // nav selection decides (All / Running / group).
        var searchActive = !string.IsNullOrEmpty(filter);
        var runningView = !searchActive && RunningViewActive();
        var group = searchActive || runningView ? null : CurrentGroup();
        var rows = new List<object>();
        var fresh = new Dictionary<string, ItemRow>();
        var shown = 0;
        // Detach source = what the view is actually bound to (ItemsSource), not the
        // _rowById bookkeeping - the screen itself is the truth for "which VMs hold the
        // terminal controls", so detachment cannot depend on bookkeeping staying in sync.
        var stale = Rows.ItemsSource?.OfType<ItemRow>().ToList() ?? [];

        var enabled = items.Where(i => i.Enabled).ToList();
        // Running filter view: the universe narrows to the green-light subset first
        // (membership law = ItemStatus.IsRunning); pins, group sections and the
        // search filter layer on top of that. Search view: universe stays full
        // (cross-group), FilterMatch does the narrowing.
        var scoped = searchActive ? enabled
            : runningView ? enabled.Where(i => snap.GetValueOrDefault(i.Id)?.IsRunning == true).ToList()
            : enabled;
        var byId = scoped.ToDictionary(i => i.Id); // id = uuid 身份正本,全局唯一;别名 = 组名/条目名
        // Pin existence is judged against the FULL manifest snapshot (items, disabled
        // included) - passing the scoped view subset here would prune live pins off
        // disk; view membership is a local projection on the returned order.
        var pinnedIds = App.Pins.OrderedPinned(items.Select(i => i.Id).ToList())
            .Where(byId.ContainsKey).ToList();
        var pinnedSet = pinnedIds.ToHashSet();
        var pinnedItems = pinnedIds.Select(id => byId[id]).Where(i => FilterMatch(i, filter)).ToList();

        ItemRow MakeRow(FlatItem i)
        {
            // 复用已有 VM:原位更新状态,保住滚动位置
            var row = _rowById.TryGetValue(i.Id, out var existing) ? existing : new ItemRow(i, snap.GetValueOrDefault(i.Id));
            row.Update(snap.GetValueOrDefault(i.Id), App.Hosting.IsRunning(i.Id));
            row.SetPinned(pinnedSet.Contains(i.Id));
            fresh[i.Id] = row;
            return row;
        }

        if (group is null)
        {
            // 「全部」视图:已置顶区单列在所有分组前,条目移出原分组(置顶 = 挪位,不重复出现)
            if (pinnedItems.Count > 0)
            {
                rows.Add(new GroupHeaderRow(Strings.PinnedHeader));
                shown += pinnedItems.Count;
                foreach (var i in pinnedItems) rows.Add(MakeRow(i));
            }
            foreach (var g in scoped.Where(i => !pinnedSet.Contains(i.Id)).GroupBy(i => i.Group))
            {
                var matches = g.Where(i => FilterMatch(i, filter)).ToList();
                if (matches.Count == 0) continue;
                rows.Add(new GroupHeaderRow(g.Key));
                shown += matches.Count;
                foreach (var i in matches) rows.Add(MakeRow(i));
            }
        }
        else
        {
            // 组视图:同组内置顶(pins 序在前),不设独立分区头
            var pinnedInGroup = pinnedItems.Where(i => i.Group == group).ToList();
            var matches = scoped.Where(i => i.Group == group && !pinnedSet.Contains(i.Id) && FilterMatch(i, filter)).ToList();
            shown += pinnedInGroup.Count + matches.Count;
            foreach (var i in pinnedInGroup) rows.Add(MakeRow(i));
            foreach (var i in matches) rows.Add(MakeRow(i));
        }

        _rowById.Clear();
        foreach (var kv in fresh) _rowById[kv.Key] = kv.Value;

        // Swap only when the row sequence really changed - a full rebind resets scroll,
        // so the in-place fast path (5s tick, search typing) never comes through here.
        // structureChanged overrides the guard: the VMs behind these ids were recreated
        // wholesale, so the screen must follow even when the sequence is identical
        // (field-only edit / no-op save) - skipping the swap orphans the visible old VMs
        // while ticks and terminal slots land on the invisible new ones.
        var sig = string.Join("|", rows.OfType<ItemRow>().Select(r => r.Item.Id));
        if (structureChanged || sig != _rowSig)
        {
            // Terminal controls are single-visual-parent instances: detach from the stale
            // VMs (the ones currently bound on screen - not the fresh ones, which hold
            // nothing) before rebinding, or the reattach hits "already has a visual parent".
            foreach (var r in stale) r.SetTerm(null, false);
            _rowSig = sig;
            Rows.ItemsSource = rows;
            foreach (var kv in _rowById)
                if (_termControls.TryGetValue(kv.Key, out var c))
                    kv.Value.SetTerm(c, _termOpenIds.Contains(kv.Key));
        }

        // 页头:视图标题 + 存活统计(纯文本赋值,值没变时属性系统自己短路)
        GroupTitle.Text = searchActive ? Strings.SearchResultsTitle
            : group ?? (runningView ? Strings.RunningPageTitle : Strings.GroupTitleAll);
        UpdateStatLine(snap);
        RunningEmpty.IsVisible = runningView && shown == 0;
        SearchEmpty.IsVisible = searchActive && shown == 0;
        UpdateRunningBadge(snap);
    }

    static bool FilterMatch(FlatItem i, string? filter) =>
        string.IsNullOrEmpty(filter)
        || i.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || (i.Desc?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false);

    /* The page the content area currently shows (nav selection is NOT the truth:
     * the search view renders the main panel while any item stays selected). */
    Page CurrentPage() =>
        SettingsPage.IsVisible ? Page.Settings
        : HostingPage.IsVisible ? Page.Hosting
        : Page.Main;

    void SearchTextChanged(object? sender, EventArgs e)
    {
        var active = !string.IsNullOrEmpty(Search.Text);
        if (active && !_searchWasActive) _preSearchPage = CurrentPage(); // query starts
        if (!active && _searchWasActive) RestorePreSearchPage();         // query cleared
        _searchWasActive = active;
        if (active)
        {
            // Jump the content area to the main panel. Settings cannot render
            // results: re-seat the selection to the first item - a programmatic
            // set fires no ItemInvoked, so the query survives the jump.
            if (ReferenceEquals(Nav.SelectedItem, Nav.SettingsItem))
                Nav.SelectedItem = Nav.MenuItems.OfType<FANavigationViewItem>().First();
            else if (!MainContent.IsVisible)
                ShowPage(Page.Main);
        }
        RenderRows(structureChanged: false);
    }

    void RestorePreSearchPage()
    {
        var p = _preSearchPage;
        _preSearchPage = Page.Main;
        if (p == Page.Settings && !ReferenceEquals(Nav.SelectedItem, Nav.SettingsItem))
            Nav.SelectedItem = Nav.SettingsItem;
        else if (p == Page.Hosting && !HostingPage.IsVisible)
        {
            Rebuild(structureChanged: false); // hosting-enter discipline: borrow a Rebuild first
            ShowPage(Page.Hosting);
        }
        // Main (or already-there): the selected view re-renders via RenderRows below
    }

    /* User navigation = leaving search: clear the query, no page restore (the
     * clicked item routes anyway). Clearing through the TextChanged path keeps
     * _searchWasActive as the single source of the query-active state. The
     * FooterMenuItems verb items (SelectsOnInvoked=False) are not navigation at
     * all: pure verbs, early-out before the search clear - verbs must never
     * touch the panel's view state. */
    void NavItemInvoked(object? sender, FANavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is FANavigationViewItem nvi)
        {
            if (ReferenceEquals(nvi, NewLineNavItem)) { _ = ShowNewLineDialog(); return; }
            if (ReferenceEquals(nvi, RefreshNavItem)) { RefreshAll(); return; }
            if (ReferenceEquals(nvi, OpenConfigNavItem)) { OpenManifest(); return; }
        }
        _preSearchPage = Page.Main;
        if (_searchWasActive)
        {
            _searchWasActive = false;
            Search.Clear();
        }
    }

    void SearchKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Search.Clear(); e.Handled = true; break;
            case Key.Enter:
            {
                var first = Rows.ItemsSource?.OfType<ItemRow>().FirstOrDefault();
                if (first is not null) LaunchRow(first.Item);
                e.Handled = true; break;
            }
        }
    }

    void LaunchRow(FlatItem it)
    {
        // Presentation-axis routing (pure-core HostingPolicy): hosted entries never take
        // the external-window path - headless (default) = hosting start/stop; embed =
        // single-holder law, the hosted entry starts through the hosting contract with the
        // embed presentation (HostRunner ConPTY face) and the slot is just the view;
        // plain entries are unchanged
        switch (HostingPolicy.Axis(it.Hosting is not null, App.Modes.IsEmbed(it)))
        {
            case PresentationAxis.Embed:
                if (it.Hosting is not null) ActivateHostEmbed(it);
                else ActivateEmbed(it);
                return;
            case PresentationAxis.HeadlessHosting:
                HostAction(it.Id);
                return;
            default:
                try
                {
                    var (settings, _, _) = App.Store.Get();
                    Platform.Current.Launch(it, settings);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[launcher-board] launch failed {it.Id}: {ex.Message}");
                }
                return;
        }
    }

    void CardLaunchClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is ItemRow r) LaunchRow(r.Item);
    }

    void RowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Control)?.DataContext is ItemRow r) LaunchRow(r.Item);
    }

    /* Refresh verb body (the old header button is gone; the FooterMenuItems verb
     * item routes here through ItemInvoked): forced manifest reread + immediate
     * full probe - the two global halves the tooltip names. */
    void RefreshAll()
    {
        App.Store.Refresh(true);
        _ = App.Status.ProbeNowAsync();
    }

    /* Open-config verb body (the old header button is gone; the FooterMenuItems
     * verb item routes here through ItemInvoked). The platform adapter picks the editor. */
    void OpenManifest()
    {
        try { Platform.Current.OpenText(App.Store.Path); }
        catch (Exception ex) { Console.Error.WriteLine($"[launcher-board] open config failed: {ex.Message}"); }
    }

    /* 行菜单:右键唤出(启动 / 置顶 toggle / 复制命令行 / 在文件夹中显示)。
     * 挂卡面与槽头各自的 ContextRequested(XAML 特性),不再挂在 Rows.PointerReleased 判
     * e.Source——官方上下文缝的语义:右键释放后 raise、沿可视树冒泡、
     * 子级标 Handled 祖先自动让路。终端内容区不在任何挂点之下,右键主权天然归终端,
     * 无需 v3 的 OwnsPointer 可视树挡板;将来终端侧接线只管自己标 Handled。 */
    void CardContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not ItemRow r) return;
        e.Handled = true;
        ShowRowMenu(r, (Control)sender!);
    }

    void ShowRowMenu(ItemRow r, Control anchor)
    {
        var (settings, _, _) = App.Store.Get();
        var menu = new MenuFlyout();

        /* Grouping rule: launch verbs & mode prefs |
         * pin pref | read-only info | write cases. One Separator between groups,
         * destructive actions last. Toggle items keep a constant label; the check
         * state carries the meaning (WinUI toggle idiom). */
        var mLaunch = new MenuItem { Header = Strings.Launch };
        mLaunch.Click += (_, _) => LaunchRow(r.Item);
        menu.Items.Add(mLaunch);

        // Embed toggle: checked = effective mode is embed; click flips the preference now.
        // Where the platform has no embedded terminal (core capability fact) the toggle
        // stays visible but disabled and its tooltip says why
        var embedSupported = PlatformCapabilities.Embed;
        var mEmbed = new MenuItem
        {
            Header = Strings.EmbedLaunch,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = embedSupported && App.Modes.IsEmbed(r.Item),
            IsEnabled = embedSupported,
        };
        if (!embedSupported) DisabledHint.Set(mEmbed, StatusText.Text(ItemRow.EmbedUnsupported));
        mEmbed.Click += (_, _) => App.Modes.SetEmbed(r.Item.Id, !App.Modes.IsEmbed(r.Item));
        menu.Items.Add(mEmbed);

        menu.Items.Add(new Separator());

        var mPin = new MenuItem
        {
            Header = Strings.Pin,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = App.Pins.IsPinned(r.Item.Id),
        };
        mPin.Click += (_, _) => { App.Pins.Toggle(r.Item.Id); RenderRows(structureChanged: false); };
        menu.Items.Add(mPin);

        menu.Items.Add(new Separator());

        var mCopy = new MenuItem { Header = Strings.CopyCmdline };
        mCopy.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clip)
                await clip.SetTextAsync(StartLine.Describe(r.Item, settings));
        };
        menu.Items.Add(mCopy);

        if (r.Item.File is { } f)
        {
            var mReveal = new MenuItem { Header = Strings.RevealInFolder };
            mReveal.Click += (_, _) =>
            {
                // The platform adapter owns the file manager (Explorer / Finder)
                try { Platform.Current.Reveal(f); }
                catch (Exception ex) { Console.Error.WriteLine($"[launcher-board] reveal failed: {ex.Message}"); }
            };
            menu.Items.Add(mReveal);
        }

        menu.Items.Add(new Separator());

        // 编辑/删除(写用例 UI 面与 CLI 面同批)
        var mEdit = new MenuItem { Header = Strings.Edit };
        mEdit.Click += (_, _) => _ = ShowEditDialog(r.Item);
        menu.Items.Add(mEdit);

        var mDelete = new MenuItem { Header = Strings.Delete };
        mDelete.Click += (_, _) => _ = ConfirmDelete(r.Item);
        menu.Items.Add(mDelete);

        menu.ShowAt(anchor, true);
    }

    /* ===== 拖拽登记=====
     * 登记主路径:脚本拖进主面板 → 一步窗定基本情况(托管与否是窗内首字段,无
     * 前置问句链)→ 确认即原子录入(托管 copy + ManifestWriter 唯一
     * 写缝,写失败回滚删 copy;取消零痕迹)。多文件/文件夹与文档类在落点即拒。 */
    void PanelDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = DropCandidate(e.DataTransfer) is null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    async void PanelDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DropCandidate(e.DataTransfer) is { } path)
        {
            await ShowRegisterDialog(path);
            return;
        }
        // 光标已示 None 仍落下:说明拒绝理由,而不是无声吞掉
        var files = e.DataTransfer.TryGetFiles();
        if (files is not { Length: > 0 }) return;
        var message = files.Length > 1
            ? Strings.T("Dialog.MultiFile")
            : Strings.T("Dialog.NotRegistrable", Path.GetFileName(files[0].TryGetLocalPath() ?? "?"));
        await ShowNotice(Strings.T("Dialog.CannotRegister"), message);
    }

    /* Single file whose extension passes the StartLine route table = registrable;
     * anything else (multi, folders, documents) is None at DragOver. */
    static string? DropCandidate(IDataTransfer data)
    {
        if (data.TryGetFiles() is not { Length: 1 } files) return null;
        var path = files[0].TryGetLocalPath();
        return path is not null && StartLine.IsRegistrable(path) ? path : null;
    }

    async Task ShowRegisterDialog(string sourcePath)
    {
        var (_, items, _) = App.Store.Get();
        var draft = new RegisterDraft(
            sourcePath,
            items.Where(i => i.Enabled).Select(i => i.Group).Distinct().ToList(),
            (group, name) => items.Any(i => i.Group == group && i.Name == name),
            File.Exists,
            App.Registrar.ScriptsDir,
            defaultGroup: ViewDefaultGroup());
        var dialog = new FAContentDialog
        {
            Title = Strings.RegisterTitle,
            Content = new RegisterPanel { DataContext = draft },
            PrimaryButtonText = Strings.Register,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary,
        };
        // 窗内即时报的按钮面:阻塞错误存在时登记钮禁用(错误清单在窗内 FAInfoBar)
        dialog.Bind(FAContentDialog.IsPrimaryButtonEnabledProperty,
            new Binding(nameof(RegisterDraft.CanRegister)) { Source = draft });
        // FA3: the parameterless ShowAsync resolves the dialog host through a TopLevel
        // locator that comes up empty for a tray-owned window (lifetime.MainWindow is
        // never set) - the real-drag smoke crashed the process on exactly that. Pass
        // the window's own TopLevel explicitly.
        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) != FAContentDialogResult.Primary) return; // 取消零痕迹
        var result = App.Registrar.Register(App.Store.Path, draft.ToRegistration());
        if (result.Ok)
        {
            // 写缝落盘后 mtime 已变:下一次 Get() 自然重读,面板立即跟上,零刷新代码
            Rebuild(structureChanged: true);
            _ = App.Status.ProbeNowAsync();
        }
        else await ShowNotice(Strings.T("Dialog.RegisterFailed"), result.Failure is { } f ? FailureText.Text(f) : Strings.T("Dialog.UnknownError"));
    }

    /* ===== new 录入模式=====
     * 同一登记窗体的第三形态(RegisterDraft.ForNewLine):敲一行 Win32 命令行,拆词预览
     * 即窗内所见,确认经 LineRegistrar 落 manifest-only run/args 条目——不经托管库
     * (生成包装文件被否,run/args 条目本是一等公民)。 */
    async Task ShowNewLineDialog()
    {
        var (_, items, _) = App.Store.Get();
        var draft = RegisterDraft.ForNewLine(
            items.Where(i => i.Enabled).Select(i => i.Group).Distinct().ToList(),
            (group, name) => items.Any(i => i.Group == group && i.Name == name),
            ViewDefaultGroup());
        var dialog = new FAContentDialog
        {
            Title = Strings.NewLineTitle,
            Content = new RegisterPanel { DataContext = draft },
            PrimaryButtonText = Strings.Register,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary,
        };
        dialog.Bind(FAContentDialog.IsPrimaryButtonEnabledProperty,
            new Binding(nameof(RegisterDraft.CanRegister)) { Source = draft });
        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) != FAContentDialogResult.Primary) return; // 取消零痕迹
        var result = LineRegistrar.Register(App.Store.Path, draft.ToLineRegistration());
        if (result.Ok)
        {
            // 写缝落盘后 mtime 已变:下一次 Get() 自然重读,面板立即跟上,零刷新代码
            Rebuild(structureChanged: true);
            _ = App.Status.ProbeNowAsync();
        }
        else await ShowNotice(Strings.T("Dialog.RegisterFailed"), result.Failure is { } f ? FailureText.Text(f) : Strings.T("Dialog.UnknownError"));
    }

    /* ===== 条目编辑=====
     * 行菜单「编辑」:与拖拽登记同一个窗体组件的 edit 模式(RegisterDraft.ForEdit,
     * 托管/文件段隐藏、端口段出现),确认经 ItemEditor.Edit 走唯一写缝。重名/迁移冲突
     * 窗内即时报,落盘拒绝(盘上现读现改)走 ShowNotice。 */
    async Task ShowEditDialog(FlatItem item)
    {
        var (_, items, _) = App.Store.Get();
        var draft = RegisterDraft.ForEdit(
            item,
            items.Where(i => i.Enabled).Select(i => i.Group).Distinct().ToList(),
            (group, name) => items.Any(i => i.Group == group && i.Name == name && i.Id != item.Id),
            items.ToList()); // survivors' entries: after-reference validation, uuid/alias dual form
        var dialog = new FAContentDialog
        {
            Title = Strings.EditTitle,
            Content = new RegisterPanel { DataContext = draft },
            PrimaryButtonText = Strings.Save,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Primary,
        };
        dialog.Bind(FAContentDialog.IsPrimaryButtonEnabledProperty,
            new Binding(nameof(RegisterDraft.CanRegister)) { Source = draft });
        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) != FAContentDialogResult.Primary) return;
        var result = ItemEditor.Edit(App.Store.Path, item.Group, item.Name, draft.ToItemPatch());
        if (result.Ok)
        {
            // 改名/移组不触碰 uuid(挂靠记账全存活);别名/分组变了走
            // 全量重建,行内容随 row.Update 原位跟上;mtime 热重载同登记
            Rebuild(structureChanged: true);
            _ = App.Status.ProbeNowAsync();
        }
        else await ShowNotice(Strings.T("Dialog.EditFailed"), result.Failure is { } f ? FailureText.Text(f) : Strings.T("Dialog.UnknownError"));
    }

    /* 行菜单「删除」:普通条目直接确认;托管条目多问一句「脚本文件是否一并删」
     * (默认不删,原文件类条目永不删)。清单行先走写缝,成功才动文件。 */
    async Task ConfirmDelete(FlatItem item)
    {
        var scriptsDir = App.Registrar.ScriptsDir;
        var managed = ItemEditor.IsManagedCopy(item, scriptsDir);
        object content = managed
            ? new StackPanel { Spacing = 12, Children =
            {
                new TextBlock { Text = Strings.T("Dialog.DeleteConfirmManaged", item.Id), TextWrapping = TextWrapping.Wrap },
                new CheckBox { Content = Strings.T("Dialog.DeleteScriptToo") },
            } }
            : Strings.T("Dialog.DeleteConfirmPlain", item.Id);
        var dialog = new FAContentDialog
        {
            Title = Strings.DeleteTitle,
            Content = content,
            PrimaryButtonText = Strings.Delete,
            CloseButtonText = Strings.Cancel,
            DefaultButton = FAContentDialogButton.Close, // 破坏性动作:回车不触发删除
        };
        if (await dialog.ShowAsync(TopLevel.GetTopLevel(this)) != FAContentDialogResult.Primary) return;
        var purge = managed && dialog.Content is StackPanel { Children: [_, CheckBox { IsChecked: true }] };
        var result = ItemEditor.Delete(App.Store.Path, item, scriptsDir, purge);
        if (result.Ok)
        {
            Rebuild(structureChanged: true);
            _ = App.Status.ProbeNowAsync();
        }
        else await ShowNotice(Strings.T("Dialog.DeleteFailed"), result.Failure is { } f ? FailureText.Text(f) : Strings.T("Dialog.UnknownError"));
    }

    // Instance (not static): FA3 dialogs need the caller's TopLevel explicitly - see
    // the note in ShowRegisterDialog.
    Task ShowNotice(string title, string message) =>
        new FAContentDialog { Title = title, Content = message, CloseButtonText = Strings.Ok }
            .ShowAsync(TopLevel.GetTopLevel(this));
}
