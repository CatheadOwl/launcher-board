using System.Diagnostics;
using System.Globalization;

namespace LauncherBoard.Engine;

/* Process probes for macOS (the ps twins of the tasklist / CIM probes in Probes): a
 * `ps` snapshot answers both. On macOS `comm` is the executable's full path, so a name
 * match compares the base name - case-insensitive like the Windows image-name filter. The
 * cmdline probe joins two snapshots on pid (name list + full command list) and tests the
 * marker against the whole command line, case-insensitively, the PowerShell -like
 * precedent. Null = the probe machinery itself failed (unknown, never "not running"), the
 * Probes convention. Parsers are pure and probed; only the ps calls need a Mac. */
public static class MacProbes
{
    public static async Task<bool?> CheckProcess(string name)
    {
        try { return MatchProcessName(await RunPs("-axww", "-o", "comm=").ConfigureAwait(false), name); }
        catch { return null; }
    }

    public static async Task<bool?> CheckCmdline(string name, string marker)
    {
        try
        {
            var names = await RunPs("-axww", "-o", "pid=,comm=").ConfigureAwait(false);
            var commands = await RunPs("-axww", "-o", "pid=,command=").ConfigureAwait(false);
            return MatchCmdline(names, commands, name, marker);
        }
        catch { return null; }
    }

    /// <summary>True when any process's executable base name equals name (OrdinalIgnoreCase).
    /// Input = `ps -axo comm=` output, one executable path per line.</summary>
    public static bool MatchProcessName(string psComm, string name)
    {
        foreach (var line in psComm.Split('\n'))
        {
            var comm = line.Trim();
            if (comm.Length == 0) continue;
            if (string.Equals(Path.GetFileName(comm), name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>True when a process whose executable base name equals name carries the
    /// marker in its command line (OrdinalIgnoreCase). Inputs = `ps -o pid=,comm=` and
    /// `ps -o pid=,command=` output; the two lists join on pid.</summary>
    public static bool MatchCmdline(string psPidComm, string psPidCommand, string name, string marker)
    {
        var pids = new HashSet<int>();
        foreach (var line in psPidComm.Split('\n'))
        {
            if (!TrySplitPid(line, out var pid, out var comm)) continue;
            if (string.Equals(Path.GetFileName(comm.Trim()), name, StringComparison.OrdinalIgnoreCase))
                pids.Add(pid);
        }
        if (pids.Count == 0) return false;
        foreach (var line in psPidCommand.Split('\n'))
        {
            if (!TrySplitPid(line, out var pid, out var command)) continue;
            if (pids.Contains(pid) && command.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>`ps -o pid=,...` line = pid, whitespace, the rest of the line as the value
    /// (the value may itself contain spaces: a path or a command line). Every call carries
    /// `-ww`: ps caps the output width by the terminal, and a path cut mid-way would compare
    /// as a different base name (a running entry read as "not running").</summary>
    static bool TrySplitPid(string line, out int pid, out string rest)
    {
        pid = 0;
        rest = "";
        var span = line.AsSpan().TrimStart();
        var end = 0;
        while (end < span.Length && char.IsAsciiDigit(span[end])) end++;
        if (end == 0) return false;
        pid = int.Parse(span[..end], CultureInfo.InvariantCulture);
        rest = span[end..].TrimStart().ToString();
        return true;
    }

    static Task<string> RunPs(params string[] args)
    {
        var psi = new ProcessStartInfo("ps")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Probes.RunAsync(psi, 8000);
    }
}
