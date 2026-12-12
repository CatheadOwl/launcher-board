using Avalonia;
using Avalonia.Media;

namespace LauncherBoard;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Headless CLI adapter: subcommands (plus root-level --help/-h/--version)
        // bypass the GUI lifetime entirely - agents/scripts drive the same core use-cases
        // without a window. Keep in lockstep with the subcommands Cli.BuildRoot declares;
        // every other dash-prefixed flag (--verify/--live/--config/--profile) stays GUI-side.
        if (args.Length > 0 && (args[0] is "register" or "new" or "list" or "edit" or "delete" or "hosting"
            || args[0] is "--help" or "-h" or "--version"))
        {
            Environment.Exit(Cli.Run(args));
            return;
        }
        AppConfig.ParseArgs(args);
        if (AppConfig.Verify)
        {
            // 自测模式:不进 UI,不实弹启动
            Environment.Exit(Verify.Run());
            return;
        }
        DevSeed.EnsureSeeded(); // dev 档首跑种子(--profile 家自带测试清单;发布版 home 永不触发)
        if (AppConfig.LiveId is { } liveId)
        {
            // 实弹模式:真启动一个条目并盯探测翻转
            Environment.Exit(LiveTest.Run(liveId));
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
                  .UsePlatformDetect()
                  // 简体中文界面采用微软推荐的 Microsoft YaHei UI;Segoe 系列作为缺字兜底。
                  // 字体观感待用户验收,图标字体仍由 App.axaml 单独指定。
                  .With(new FontManagerOptions { DefaultFamilyName = DefaultTextFamily() })
                  .LogToTrace();

    // The default family must name fonts that exist on the host OS: Avalonia throws
    // when no family in the chain resolves, and macOS ships none of the Microsoft
    // faces - every text-shaping call (tray badge first) crashed at startup. PingFang
    // SC is Apple's system CJK face, always present and covers Latin as well; the
    // Linux adapter picks its own face when that slice lands.
    static string DefaultTextFamily() => OperatingSystem.IsWindows()
        ? "Microsoft YaHei UI, Segoe UI Variable Text, Segoe UI"
        : "PingFang SC";
}

public static class AppConfig
{
    public static string? ConfigPath { get; private set; }
    public static string? LiveId { get; private set; }
    public static string? Profile { get; private set; }
    public static bool Verify { get; private set; }

    public static void ParseArgs(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--verify") Verify = true;
            else if (args[i] == "--live" && i + 1 < args.Length) LiveId = args[++i];
            else if (args[i] == "--config" && i + 1 < args.Length) ConfigPath = args[++i];
            else if (args[i] == "--profile" && i + 1 < args.Length)
            {
                var p = args[++i];
                // 档位名进互斥/事件名与 home 目录,只放得进路径安全字符;
                // 非法即拒(exit 2),宁退不给"半配置"状态——静默忽略档位会把 dev 引到发布版 home
                if (p.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
                {
                    Console.Error.WriteLine($"[launcher-board] --profile allows letters/digits/-/_ only, refused: {p}");
                    Environment.Exit(2);
                }
                Profile = p;
            }
        }
    }

    public static string MutexName => MutexNameFor(Profile);
    public static string ShowEventName => ShowEventNameFor(Profile);

    /* 身份派生纯函数(--verify 断言面):无档位 = 既有字面值一字不动
     * (现役发布版零变化);有档位 = 同名加 ".<profile>" 后缀——跨档不撞名,dev/release 天然并存 */
    public static string MutexNameFor(string? profile) => @"Local\launcher-board.tray" + Suffix(profile);
    public static string ShowEventNameFor(string? profile) => @"Local\launcher-board.show" + Suffix(profile);
    public static string Suffix(string? profile) => profile is { } p ? $".{p}" : "";
}
