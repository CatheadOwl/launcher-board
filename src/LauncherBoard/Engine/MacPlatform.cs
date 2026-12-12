using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* macOS platform adapter: launch, probes, autostart and the shell verbs with their
 * per-OS semantics. Launch = the MacStartLine wrapper opened in Terminal; probes ride ps
 * (MacProbes) and the portable port probe; autostart is the LaunchAgent plist
 * (MacAutostart). Platform.Create hands out this class only on macOS and the class
 * annotation tells the platform-compat analyzer the same. */
[SupportedOSPlatform("macos")]
public sealed class MacPlatform : IPlatformAdapter
{
    public void Launch(FlatItem item, Settings settings)
    {
        // One wrapper per entry, replaced atomically: a window still reading the previous
        // script keeps its inode, so a rapid second launch cannot garble the first.
        var dir = Path.Combine(ConfigLocator.HomeDir, "launch");
        Directory.CreateDirectory(dir);
        var wrapper = Path.Combine(dir, item.Id + ".command");
        var staging = wrapper + ".tmp";
        File.WriteAllText(staging, MacStartLine.Script(item, settings), new UTF8Encoding(false));
        File.SetUnixFileMode(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.Move(staging, wrapper, overwrite: true);
        Run("open", "-a", "Terminal", wrapper);
    }

    public Task<bool> ProbePort(int port) => Probes.CheckPort(port);
    public Task<bool?> ProbeProcess(string name) => MacProbes.CheckProcess(name);
    public Task<bool?> ProbeCmdline(string name, string marker) => MacProbes.CheckCmdline(name, marker);

    public bool AutoStart => File.Exists(MacAutostart.PlistPath);

    public string? AutoStartTarget
    {
        get
        {
            var path = MacAutostart.PlistPath;
            return File.Exists(path) ? MacAutostart.ExeOf(File.ReadAllText(path)) : null;
        }
    }

    public void SetAutoStart(bool enabled, string[] arguments)
    {
        var path = MacAutostart.PlistPath;
        if (enabled)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, MacAutostart.Plist(Environment.ProcessPath ?? "", arguments));
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>Finder reveal (the explorer /select twin).</summary>
    public void Reveal(string path) => Run("open", "-R", path);

    /// <summary>Default text editor (the Notepad twin): `open -t` picks the user's.</summary>
    public void OpenText(string path) => Run("open", "-t", path);

    /// <summary>Runs a platform tool to completion; a nonzero exit throws carrying the
    /// tool's own stderr, so the adapter's log names the reason. The wait is bounded: the
    /// call runs on the UI thread, and a wedged Apple Event reply must not freeze the board.</summary>
    static void Run(params string[] args)
    {
        var psi = new ProcessStartInfo(args[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var a in args.Skip(1)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"cannot start {args[0]}");
        var err = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10_000))
        {
            try { p.Kill(); } catch { }
            throw new TimeoutException($"{args[0]} did not exit within 10s");
        }
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"{args[0]} exited with code {p.ExitCode}: {err.Result.Trim()}");
    }
}
