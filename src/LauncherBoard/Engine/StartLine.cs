using System.Diagnostics;
using System.Runtime.Versioning;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* 启动映射,从 server.mjs 逐条移植,语义一处不改。
 * 类名 StartLine:避让 Avalonia 的 TopLevel.Launcher 服务属性(ILauncher,打开文件/URI 用),那不是本类的活。
 *   每个条目经 cmd /c start 在「新的控制台窗口」里跑,窗口关 = 停,与双击完全一致。
 *   start 的第一个带引号参数固定是窗口标题——标题必须总带引号,否则裸词会被当成程序;
 *   仅对含空白/引号的参数补引号(对应旧实现的 windowsVerbatimArguments:拼好整行后原样交给 cmd,不走 ArgumentList 再转义)。 */
public static class StartLine
{
    static string Win(string p) => p.Replace('/', '\\');

    public static (string Prog, IReadOnlyList<string> Args) BuildStartArgs(FlatItem it, Settings settings)
    {
        if (!string.IsNullOrWhiteSpace(it.File))
            return Route(Win(it.File), settings);
        return (it.Run!, it.Args ?? Array.Empty<string>());
    }

    /* 扩展名路由正本,外开(start 壳)与内嵌(裸 CreateProcess)两嘴共用一张表:
     * 解释器类 file 是最后一个参数;bat/cmd/exe/lnk file 本身即 prog。
     * lnk 只有 start 的 ShellExecute 语义能吃——内嵌侧先解析成真身再回本表(DescribeEmbed)。 */
    static (string, IReadOnlyList<string>) Route(string f, Settings settings)
    {
        if (f.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
            return (string.IsNullOrWhiteSpace(settings.Python) ? "py" : settings.Python, new[] { f });
        if (f.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
            return ("powershell", new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", f });
        if (f.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
            return ("node", new[] { f });
        return (f, Array.Empty<string>()); // bat/cmd/lnk/exe 直接交给 start
    }

    /* 纯函数,供 --verify 断言拼装规则 */
    public static string Build(FlatItem it, Settings settings)
    {
        var (prog, args) = BuildStartArgs(it, settings);
        var title = (it.Title ?? it.Name).Replace("\"", "");
        var parts = new List<string> { "start", $"\"{title}\"", Qa(prog) };
        parts.AddRange(args.Select(Qa));
        return string.Join(" ", parts);
    }

    static string Qa(string s) =>
        s.Any(char.IsWhiteSpace) || s.Contains('"') ? "\"" + s + "\"" : s;

    /* First segment quoted unconditionally (same law as external Build and the lnk mouth):
     * the child receives the raw lpCommandLine - MSYS binaries self-heal argv[0] from their
     * module path, but non-MSYS CRT children split the first token at the space (cmd breaks);
     * quoting the first segment is safe for every child class
     * (pinned by --verify). */
    /* Platform dispatch (core fact, callers stay platform-blind): macOS has its own table
     * and quoting law (MacStartLine); everything else is the Windows line below. */
    public static string Describe(FlatItem it, Settings settings) =>
        OperatingSystem.IsMacOS() ? MacStartLine.Describe(it, settings) : DescribeWindows(it, settings);

    static string DescribeWindows(FlatItem it, Settings settings)
    {
        var (prog, args) = BuildStartArgs(it, settings);
        return Qa(prog) + (args.Count == 0 ? "" : " " + string.Join(" ", args.Select(Qa)));
    }

    /* ===== 内嵌侧命令行 =====
     * 内嵌没有 start 壳:ConPtyConnection 直呼 CreateProcessW,只吃 PE/bat——
     * 快捷方式/文档吃不开(外开走 ShellExecute 才吃),两张嘴不能共用一张拼装。
     * .lnk 先解析成真身(OS 自带 WScript.Shell COM,零新依赖,见 ShellLink),target 回 Route 表;
     * 文档类明确报错(经 EmbedRunner 故障路径上面板),不静默黑窗。
     * cwd = 条目显式 cwd ?? lnk 自带 WorkingDirectory ?? lnk 所在目录,取第一个真实存在的。 */
    public static (string Line, string? Cwd) DescribeEmbed(FlatItem it, Settings settings)
    {
        if (string.IsNullOrWhiteSpace(it.File))
            return (Describe(it, settings), EffectiveCwd(it)); // run: 逃生门,命令行用户自负
        var file = Win(it.File);
        if (!file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsEmbedLaunchable(file))
                throw new NotSupportedException($"'{Path.GetFileName(file)}' is a document, embedding unsupported (launch it externally)");
            return (Describe(it, settings), EffectiveCwd(it)); // 解释器路由/exe/bat 已是 CreateProcess 面
        }
        if (OperatingSystem.IsWindows())
            return LinkLine(file, it.Cwd, settings, 0);
        throw new NotSupportedException("embedding shortcuts is Windows-only"); // 非 Windows 本无 ConPTY 内嵌,Verify 可达故守卫
    }

    /* CreateProcess 面能直接吃的扩展名(bat/cmd 走隐式 cmd 路由,即 BatBadBut 同款语义) */
    static bool IsEmbedLaunchable(string f) =>
        Path.GetExtension(f).ToLowerInvariant() is ".exe" or ".bat" or ".cmd" or ".com"
            or ".py" or ".ps1" or ".mjs" or ".cjs" or ".js";

    /* Drag-registration gate: what a dropped file may become - the
     * Route table's extensions plus .lnk (external launch eats shortcuts via ShellExecute).
     * Lives beside Route so the extension routing SSOT stays in one class; documents
     * (.rdp, .txt, ...) are refused at the drop, never reach the dialog.
     * macOS answers from its own table (platform dispatch, same law as Describe). */
    public static bool IsRegistrable(string file) =>
        OperatingSystem.IsMacOS() ? MacStartLine.IsRegistrable(file)
        : Path.GetExtension(file).ToLowerInvariant() is ".py" or ".ps1" or ".mjs" or ".cjs" or ".js"
            or ".exe" or ".bat" or ".cmd" or ".lnk";

    /* Managed hosting (copy into <home>/scripts) excludes .lnk in this first cut: copying
     * a shortcut vs. its target is an open question deferred to the item-editor phase
     * - shortcuts register by in-place reference only. */
    public static bool CanHostManaged(string file) =>
        IsRegistrable(file) && !file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")] // 缝后注解:ShellLink(= WScript.Shell COM)仅 Windows,守卫在上方调用缝
    static (string Line, string? Cwd) LinkLine(string lnk, string? explicitCwd, Settings settings, int depth)
    {
        if (depth >= 5) throw new NotSupportedException("shortcut chain deeper than 5 levels: " + lnk);
        var (target, rawArgs, workdir) = ShellLink.Read(lnk);
        if (string.IsNullOrWhiteSpace(target))
            throw new NotSupportedException($"shortcut has no resolvable target: {lnk}");
        if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            return LinkLine(target, explicitCwd, settings, depth + 1); // 嵌套快捷方式递归到真身
        if (!IsEmbedLaunchable(target))
            throw new NotSupportedException($"shortcut target '{Path.GetFileName(target)}' is a document/folder, embedding unsupported: {lnk}");
        var cwd = new[] { explicitCwd is { } c ? Win(c) : null, workdir, Path.GetDirectoryName(lnk) }
            .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d));
        var (prog, args) = Route(target, settings);
        // First segment (prog) carries its own quotes in both branches: targets often live in
        // spaced paths (Program Files); the child receives the raw lpCommandLine and only MSYS
        // children self-heal argv[0] - non-MSYS CRT children split the first token at the space
        // (pinned by --verify).
        var line = Qa(prog) + (args.Count == 0 ? "" : " " + string.Join(" ", args.Select(Qa)));
        return (string.IsNullOrWhiteSpace(rawArgs) ? line : line + " " + rawArgs.Trim(),
                string.IsNullOrWhiteSpace(cwd) ? null : cwd);
    }

    /* cwd 缺省 = 脚本所在目录(与双击一致);显式 cwd 覆盖。抽出为纯函数供 verify 断言。 */
    public static string? EffectiveCwd(FlatItem it)
    {
        var file = it.File is null ? null : Win(it.File);
        var cwd = it.Cwd ?? (file is null ? null : Path.GetDirectoryName(file));
        return string.IsNullOrEmpty(cwd) ? null : cwd;
    }

    public static void Launch(FlatItem it, Settings settings)
    {
        var line = Build(it, settings);
        var cwd = EffectiveCwd(it);

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c " + line, // 整行原样给 cmd,不做参数再转义
            UseShellExecute = false,
            CreateNoWindow = true, // cmd 自身不可见;start 负责开可见的新控制台窗
        };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        if (it.Env is not null)
            foreach (var kv in it.Env)
                psi.Environment[kv.Key] = kv.Value;
        using var p = Process.Start(psi);
    }
}
