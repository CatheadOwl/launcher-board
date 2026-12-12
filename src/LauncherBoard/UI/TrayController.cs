using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LauncherBoard.Engine;
using LauncherBoard.Model;

namespace LauncherBoard.UI;

/* 托盘:配置驱动的 NativeMenu(已置顶直挂区 + 分组子菜单 + 状态点 + 全局项),左键开唯一主面板。
 * 菜单急切首建并随状态脉搏重建(StatusService.Updated:探测 tick / 内嵌事件 / 手动刷新)——
 * 改 launchers.toml / pin 最迟下个 tick 进菜单。不能等 Opening 再填:Windows 托盘右键路径
 * (Avalonia TrayIconImpl.OnRightClicked)读到 Items.Count==0 直接静默丢弃,而 Opening 在
 * Windows 托盘永不触发(上游已知问题,docs.avaloniaui.net NativeMenu 平台差异)——懒重建
 * 曾使右键永远无声,唯一退出路径(托盘「退出」)随之断死。
 * flyout 已砍:只做唯一主面板。
 * Icon composition (base bitmap + top-right running badge + dev profile dot) lives here
 * too, redrawn on the status pulse - skipped when the running count is unchanged.
 * macOS difference: the status item carries the menu only (Avalonia's native tray wires
 * no click callback there), so clicking the icon opens the menu and the panel is reached
 * through the menu's open-panel item, which leads the menu; the click Command below
 * simply never fires. */
public sealed class TrayController : IDisposable
{
    readonly ConfigStore _store;
    readonly StatusService _status;
    readonly PinStore _pins;
    TrayIcon? _icon;
    NativeMenu? _menu;
    MainWindow? _panel;
    Bitmap? _baseIcon; // composition base: the bitmap must be kept (WindowIcon cannot be decomposed back into a bitmap)
    int _lastBadge = -1;

    public TrayController(ConfigStore store, StatusService status, PinStore pins)
    {
        _store = store;
        _status = status;
        _pins = pins;
    }

    public void Init(Bitmap baseIcon)
    {
        _baseIcon = baseIcon;
        _lastBadge = RunningCount();
        _icon = new TrayIcon { Icon = ComposeIcon(_lastBadge), ToolTipText = ToolTip() };
        _menu = new NativeMenu();
        _icon.Menu = _menu;
        RebuildMenu(_menu); // 右键前必须已有内容(见类注释),Opening 不可依赖
        // 托盘回调全部显式 marshal 到 UI 线程——不依赖"托盘事件恰好来自 UI 线程"的隐式假设
        _icon.Command = new DelegateCommand(_ => OnUI(ShowPanel));
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { _icon });
        _status.Updated += OnStatusUpdated;
    }

    /* 状态脉搏(经 marshal 落 UI 线程):tooltip 与菜单一起刷新。菜单 Clear+回填在同一个
     * UI 线程消息内完成,无中间帧;菜单开着时恰好状态真变了,内容换血即正确行为。
     * The badge redraws only when the running count changed (the common no-op pulse skips it). */
    void OnStatusUpdated()
    {
        if (_icon is null) return; // 已 Dispose(退出链),不再碰任何托盘资源
        _icon.ToolTipText = ToolTip();
        var running = RunningCount();
        if (running != _lastBadge)
        {
            _lastBadge = running;
            _icon.Icon = ComposeIcon(running);
        }
        if (_menu is { } m) RebuildMenu(m);
    }

    /* 语言热换:托盘菜单与 tooltip 活在
     * 可视根之外,DynamicResource 够不着——切语言后按新文化显式重建一遍。 */
    public void RefreshLanguage()
    {
        if (_icon is null) return; // Init 前的启动调用:无处可刷,菜单首建自然取新文化
        _icon.ToolTipText = ToolTip();
        if (_menu is { } m) RebuildMenu(m);
    }

    string ToolTip()
    {
        var (_, items, errors) = _store.Get();
        var running = RunningCount();
        // dev 档辨识:tooltip 带档位标签,与图标角标双保险
        var tip = Strings.T("Tray.Tooltip", DevTag, running, items.Count(i => i.Enabled));
        if (errors.Count > 0) tip += "\n" + FailureText.Text(errors[^1]); // code -> localized sentence at the UI edge
        return tip;
    }

    static string DevTag => AppConfig.Profile is { } p ? $" [{p}]" : "";

    int RunningCount() => _status.Snapshot.Values.Count(s => s.IsRunning);

    /* Base bitmap + running badge at top-right (green #3fb950 = running count, same color
     * language as the row-card dots; all stopped = gray #8b95a3 with 0) + dev-profile red
     * dot at bottom-right (formerly App.DevBadgeIcon, folded in here -
     * same composition machinery, one place per structure).
     * RenderTargetBitmap is a tiny bitmap and the pulse only recomposes on count change. */
    WindowIcon ComposeIcon(int running)
    {
        var bmp = _baseIcon!; // Init 已赋值;退出链在 OnStatusUpdated 早退,此处可达即有基底
        var px = bmp.PixelSize.Width;
        var rtb = new RenderTargetBitmap(bmp.PixelSize, new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawImage(bmp, new Rect(0, 0, px, bmp.PixelSize.Height));
            DrawBadge(ctx, px, running);
            if (AppConfig.Profile is { })
            {
                var d = Math.Max(4, px / 4);
                ctx.FillRectangle(new SolidColorBrush(Color.FromRgb(0xE8, 0x11, 0x23)),
                    new Rect(px - d, bmp.PixelSize.Height - d, d, d));
            }
        }
        return new WindowIcon(rtb);
    }

    /* Top-right round badge: count as-is up to 99, then 99+; white text keeps it legible
     * on both light and dark trays, font size shrinks for multi-digit labels. */
    static void DrawBadge(DrawingContext ctx, double px, int running)
    {
        var d = Math.Max(6, px * 0.5);
        var rect = new Rect(px - d, 0, d, d);
        var brush = new SolidColorBrush(Color.Parse(running > 0 ? "#3fb950" : "#8b95a3"));
        ctx.FillRectangle(brush, rect, (float)(d / 2));
        var label = running > 99 ? "99+" : running.ToString(CultureInfo.InvariantCulture);
        var ft = new FormattedText(label, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Typeface.Default, (float)(d * (label.Length == 1 ? 0.62 : 0.48)), Brushes.White);
        // Avalonia 12: measurement lives on Width/Height (Bounds is gone); FormattedText.Draw
        // turned internal - the public path is ctx.DrawText; FillRectangle cornerRadius is float
        ctx.DrawText(ft, new Point(rect.X + (d - ft.Width) / 2, rect.Y + (d - ft.Height) / 2));
    }

    /* The menu in full, rebuilt in place. Open panel leads on every platform: on macOS the
     * status item opens this menu and nothing else, so that item is the only way into the
     * panel and must not sit under the entry list; on Windows the left click still opens
     * the panel directly and the item stays as its right-click route. Internal so the
     * suite can build one on a bare NativeMenu (no tray, no application). */
    internal void RebuildMenu(NativeMenu menu)
    {
        var (settings, items, _) = _store.Get();
        // BOARD_TRACE=1 时打一行菜单重建(排查"托盘菜单不弹"用,默认无声)
        if (Environment.GetEnvironmentVariable("BOARD_TRACE") == "1")
            Console.Error.WriteLine($"[trace] menu rebuild {DateTime.Now:HH:mm:ss.fff} items={items.Count(i => i.Enabled)} nativeItems={menu.Items.Count}");
        menu.Items.Clear();
        var snap = _status.Snapshot;

        var (openCaption, reloadCaption, exitCaption) = GlobalCaptions();
        var open = new NativeMenuItem(openCaption);
        open.Click += (_, _) => OnUI(ShowPanel);
        menu.Items.Add(open);
        menu.Items.Add(new NativeMenuItemSeparator());

        // 已置顶区:菜单顶部直挂条目,一次点击直达;分组子菜单照旧——
        // 条目两处出现,开始菜单 Pinned 区同款。pin 只在面板改,菜单 Opening 重建天然同步。
        var byId = items.Where(i => i.Enabled).ToDictionary(i => i.Id);
        // Pin existence is judged against the FULL manifest id set (disabled entries
        // keep their pins, they just stay off the menu); the enabled set is display
        // membership only - feeding it as existence would prune disabled pins off disk.
        var pinnedIds = _pins.OrderedPinned(items.Select(i => i.Id).ToList())
            .Where(byId.ContainsKey).ToList();
        if (pinnedIds.Count > 0)
        {
            foreach (var id in pinnedIds)
                menu.Items.Add(MakeItemMenu(byId[id], settings, snap));
            menu.Items.Add(new NativeMenuItemSeparator());
        }

        foreach (var g in items.Where(i => i.Enabled).GroupBy(i => i.Group))
        {
            var sub = new NativeMenu();
            foreach (var it in g)
                sub.Items.Add(MakeItemMenu(it, settings, snap));
            menu.Items.Add(new NativeMenuItem { Header = g.Key, Menu = sub });
        }

        // A separator before the two trailing globals only when entries sit in between:
        // an empty manifest must not show two separators in a row.
        if (menu.Items.Count > 2) menu.Items.Add(new NativeMenuItemSeparator());

        var reload = new NativeMenuItem(reloadCaption);
        reload.Click += (_, _) => OnUI(() => { _store.Refresh(true); _ = _status.ProbeNowAsync(); });
        menu.Items.Add(reload);

        var exit = new NativeMenuItem(exitCaption);
        exit.Click += (_, _) => OnUI(App.RequestExit);
        menu.Items.Add(exit);
    }

    /* The three global captions (the leading open-panel item and the two trailing ones).
     * The menu lives outside any visual root, so DynamicResource cannot reach it:
     * RefreshLanguage rebuilds through here, and a literal in the menu code would ignore
     * the language switch. */
    internal static (string Open, string Reload, string Exit) GlobalCaptions() =>
        (Strings.T("Tray.OpenPanel"), Strings.T("Tray.ReloadConfig"), Strings.T("Tray.Exit"));

    /* 条目菜单项(已置顶区与分组子菜单共用):状态点前缀 + 点击启动 */
    NativeMenuItem MakeItemMenu(FlatItem it, Settings settings, IReadOnlyDictionary<string, ItemStatus> snap)
    {
        var dot = snap.GetValueOrDefault(it.Id)?.Running switch
        {
            true => "●",
            false => "○",
            _ => "◌",
        };
        var mi = new NativeMenuItem { Header = $"{dot} {it.Name}" };
        var captured = it;
        mi.Click += (_, _) => OnUI(() => Launch(captured, settings));
        return mi;
    }

    /* UI 层的统一 marshal;引擎层不碰这些 */
    static void OnUI(Action a) => Dispatcher.UIThread.Post(a);

    void Launch(FlatItem it, Settings settings)
    {
        // 内嵌(生效模式 = 用户覆写 ?? 清单声明):未跑 = 启动(槽随 ConnectionReady 开);
        // 在跑 = 「聚焦」= 亮面板(终端在板面里)
        if (App.Modes.IsEmbed(it))
        {
            if (App.Embed.IsRunning(it.Id)) ShowPanel();
            else App.Embed.Start(it, settings); // without the embed capability the station raises EmbedUnsupported instead of opening a slot
            return;
        }
        try { _plat.Launch(it, settings); }
        catch (Exception e) { Console.Error.WriteLine($"[launcher-board] launch failed {it.Id}: {e.Message}"); }
    }

    IPlatformAdapter _plat => Platform.Current;

    public void ShowPanel()
    {
        if (_panel is null)
        {
            _panel = new MainWindow();
            _panel.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        // Restore before Show: a minimized window survives Show() as minimized
        if (_panel.WindowState == WindowState.Minimized)
            _panel.WindowState = WindowState.Normal;
        _panel.Show();
        _panel.Activate();
        // Activate is denied by the foreground lock after a tray click (Explorer owns
        // the last-input right) - force past it, see UI/Win32Focus.cs
        Win32Focus.ForceForeground(_panel);
    }

    public void Dispose()
    {
        _icon?.Dispose();
        _icon = null;
        _baseIcon?.Dispose();
        _baseIcon = null;
        _panel?.Close();
    }
}
