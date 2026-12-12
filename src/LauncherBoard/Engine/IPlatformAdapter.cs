using System.Diagnostics;
using System.Runtime.Versioning;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* 引擎的平台切面:启动与探测都是 per-OS 语义。Windows 先行;mac/linux 只补适配器,不动 UI 与托盘。
 * Reveal / OpenText are the shell verbs the panel's row menu and footer call; they live
 * here for the same reason - which file manager and editor exist is a per-OS fact. */
public interface IPlatformAdapter
{
    void Launch(FlatItem item, Settings settings);
    Task<bool> ProbePort(int port);
    Task<bool?> ProbeProcess(string name);
    Task<bool?> ProbeCmdline(string name, string marker);

    /* 开机自启:HKCU Run 键,系统态是唯一事实源——
     * Task Manager/系统设置可关掉条目(写 StartupApproved\Run),本切面只读写基本键值,
     * 设置页每次打开回读现状。 */
    bool AutoStart { get; }

    /// <summary>The exe the login item launches; null when nothing is registered or the
    /// registration cannot be read. Startup follow reads it to tell a moved app from a
    /// second copy.</summary>
    string? AutoStartTarget { get; }

    /// <summary>Registers the running exe with <paramref name="arguments"/> appended, or
    /// removes the item. The switch and the follow both come through Engine/Autostart.</summary>
    void SetAutoStart(bool enabled, string[] arguments);

    /// <summary>Select a file in the platform's file manager (Explorer / Finder).</summary>
    void Reveal(string path);

    /// <summary>Open a text file in the platform's default editor (Notepad / the user's).</summary>
    void OpenText(string path);
}

public static class Platform
{
    public static readonly IPlatformAdapter Current = Create();

    /* Platform dispatch (core fact; callers stay platform-blind): each branch is an
     * OperatingSystem guard so the platform-compat analyzer sees each class constructed
     * only where it is supported. */
    static IPlatformAdapter Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsPlatform();
        if (OperatingSystem.IsMacOS()) return new MacPlatform();
        return new UnsupportedPlatform();
    }
}

[SupportedOSPlatform("windows")] // Registry 仅 Windows;Platform.Create 已按 OS 分流,本类只在 Windows 构造
public sealed class WindowsPlatform : IPlatformAdapter
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValueName = "launcher-board";

    public void Launch(FlatItem item, Settings settings) => StartLine.Launch(item, settings);
    public Task<bool> ProbePort(int port) => Probes.CheckPort(port);
    public Task<bool?> ProbeProcess(string name) => Probes.CheckProcess(name);
    public Task<bool?> ProbeCmdline(string name, string marker) => Probes.CheckCmdline(name, marker);

    public bool AutoStart => RunValue() is { } v && !string.IsNullOrWhiteSpace(v);

    public string? AutoStartTarget => ExeOf(RunValue());

    /* Value = the quoted exe path followed by the registration's arguments (the profile
     * switch). Written on enable and on a startup follow (Engine/Autostart) - a start
     * never rewrites it unconditionally. */
    public void SetAutoStart(bool enabled, string[] arguments)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(RunValueName, Command(Environment.ProcessPath ?? "", arguments));
        else key.DeleteValue(RunValueName, throwOnMissingValue: false);
    }

    static string? RunValue()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunValueName) as string;
    }

    /// <summary>The Run value: the quoted exe path, then the arguments separated by spaces.</summary>
    public static string Command(string exePath, string[] arguments) =>
        "\"" + exePath + "\"" + (arguments.Length == 0 ? "" : " " + string.Join(' ', arguments));

    /// <summary>The exe a Run value names: the quoted span, or the whole value when it
    /// has no quotes. Null for an empty value.</summary>
    public static string? ExeOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var s = command.TrimStart();
        if (s[0] != '"') return s.Trim();
        var end = s.IndexOf('"', 1);
        return end > 1 ? s[1..end] : null;
    }

    /* Explorer /select wants the backslash form; Notepad takes the path as one argv item. */
    public void Reveal(string path) =>
        Process.Start(new ProcessStartInfo("explorer.exe")
        {
            UseShellExecute = false,
            Arguments = $"/select,\"{path.Replace('/', '\\')}\"",
        });

    public void OpenText(string path) =>
        Process.Start(new ProcessStartInfo("notepad.exe")
        {
            UseShellExecute = false,
            ArgumentList = { path },
        });
}

public sealed class UnsupportedPlatform : IPlatformAdapter
{
    const string Msg = "launch/probe/autostart adapter not implemented on this platform";
    public void Launch(FlatItem item, Settings settings) => throw new PlatformNotSupportedException(Msg);
    public Task<bool> ProbePort(int port) => Task.FromException<bool>(new PlatformNotSupportedException(Msg));
    public Task<bool?> ProbeProcess(string name) => Task.FromException<bool?>(new PlatformNotSupportedException(Msg));
    public Task<bool?> ProbeCmdline(string name, string marker) => Task.FromException<bool?>(new PlatformNotSupportedException(Msg));
    public bool AutoStart => false;
    public string? AutoStartTarget => throw new PlatformNotSupportedException(Msg);
    public void SetAutoStart(bool enabled, string[] arguments) => throw new PlatformNotSupportedException(Msg);
    public void Reveal(string path) => throw new PlatformNotSupportedException(Msg);
    public void OpenText(string path) => throw new PlatformNotSupportedException(Msg);
}
