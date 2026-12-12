using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Devolutions.Terminal.Connection;
using Devolutions.Terminal;
using Devolutions.Terminal.Settings;
using LauncherBoard.Engine;
using LauncherBoard.Model;

namespace LauncherBoard.UI;

/* 连接→控件桥:ConnectionFactory 注入是官方缝(反射侦察定案)——
 * 连接的创建/订阅在 EmbedRunner,启动/渲染/键盘/resize 由控件驱动;
 * 命令行计划由 EmbedRunner 启动前解析好(DescribeEmbed:lnk 解析/文档类守卫走引擎侧故障路径),
 * 这里只消费;CloseOnExit=Never 让标签生命周期归面板:
 * 进程退出了标签也留着(定格输出),关标签才是停。 */
public static class EmbedTerminalHost
{
    /* Host-side paste release: without a PasteWarning subscriber the control
     * silently cancels large/multi-line pastes (verified upstream behavior),
     * so we ask for no warnings instead of subscribing to confirmation UI. */
    static readonly TerminalPasteOptions PasteOpts = new()
    {
        WarnAboutLargePaste = false,
        WarnAboutMultiLinePaste = "never",
    };

    public static Devolutions.Terminal.TermControl Create(IRestartableTerminalConnection conn, (string Line, string? Cwd) cmd)
    {
        var control = new Devolutions.Terminal.TermControl();
        control.ConnectionFactory = _ => conn;
        TerminalHyperlinkContext? pending = null;
        // Copy/paste keys are a host-layer job: KeyMapper always maps Ctrl+C to ^C
        // and never maps/swallows Ctrl+Shift+C/V, so a tunnel handler can take them.
        control.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            // BOARD_TRACE=1 prints one line per key reaching the terminal (debug "hotkey not firing": arrived / swallowed upstream)
            if (Environment.GetEnvironmentVariable("BOARD_TRACE") == "1")
                Console.Error.WriteLine($"[trace] term keydown key={e.Key} mods={e.KeyModifiers} sel={control.HasSelection}");
            if (e.KeyModifiers != (KeyModifiers.Control | KeyModifiers.Shift)) return;
            switch (e.Key)
            {
                case Key.C when control.HasSelection:
                    Run(control.CopyAsync());
                    e.Handled = true;
                    break;
                case Key.V:
                    Run(control.PasteAsync(PasteOpts));
                    e.Handled = true;
                    break;
            }
        }, RoutingStrategies.Tunnel);
        control.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(control).Properties.IsRightButtonPressed) pending = null;
        },
            RoutingStrategies.Tunnel, handledEventsToo: true);
        control.HyperlinkContextRequested += (_, e) => pending = e.Hyperlink;
        control.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Right) return;
            ShowMenu(control, pending);
            pending = null;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        var profile = new ProfileSettings
        {
            Commandline = cmd.Line,
            CloseOnExit = CloseOnExitMode.Never,
            RightClickContextMenu = true,
        };
        if (cmd.Cwd is { } cwd) profile.StartingDirectory = cwd; // 无 cwd = 控件默认目录,不塞空串赌语义
        _ = control.StartAsync(profile, 110, 28);
        return control;
    }

    static void ShowMenu(TermControl control, TerminalHyperlinkContext? link)
    {
        var menu = new MenuFlyout();
        if (link is { } h)
        {
            if (h.CanOpen)
            {
                var open = new MenuItem { Header = Strings.TermOpenLink };
                open.Click += (_, _) => Run(control.OpenHyperlinkAsync(h));
                menu.Items.Add(open);
            }
            var copyLink = new MenuItem { Header = Strings.TermCopyLink };
            copyLink.Click += (_, _) => Run(control.CopyHyperlinkAsync(h));
            menu.Items.Add(copyLink);
            menu.Items.Add(new Separator());
        }
        var copy = new MenuItem { Header = Strings.TermCopy, IsEnabled = control.HasSelection };
        var paste = new MenuItem { Header = Strings.TermPaste };
        var selectAll = new MenuItem { Header = Strings.TermSelectAll };
        copy.Click += (_, _) => Run(control.CopyAsync());
        paste.Click += (_, _) => Run(control.PasteAsync(PasteOpts));
        selectAll.Click += (_, _) => control.SelectAll();
        menu.Items.Add(copy);
        menu.Items.Add(paste);
        menu.Items.Add(selectAll);
        menu.ShowAt(control, true);
    }

    static async void Run(Task task)
    {
        try { await task; }
        catch (Exception ex) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
    }
}
