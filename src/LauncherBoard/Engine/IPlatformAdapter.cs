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
    void SetAutoStart(bool enabled);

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

    public bool AutoStart
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValueName) is string v && !string.IsNullOrWhiteSpace(v);
        }
    }

    /* 值 = 引号包住的 exe 绝对路径;开启时每次启动都重写(exe 搬家自动跟随) */
    public void SetAutoStart(bool enabled)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(RunValueName, throwOnMissingValue: false);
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
    public void SetAutoStart(bool enabled) => throw new PlatformNotSupportedException(Msg);
    public void Reveal(string path) => throw new PlatformNotSupportedException(Msg);
    public void OpenText(string path) => throw new PlatformNotSupportedException(Msg);
}
