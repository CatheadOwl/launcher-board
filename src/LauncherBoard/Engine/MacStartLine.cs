using System.Text;
using System.Text.RegularExpressions;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* macOS launch-line assembly, pure (the twin of the Windows table in StartLine): one
 * extension routing table feeds the wrapper script handed to Terminal. Launch shape = a
 * small .command wrapper per entry, opened with `open -a Terminal`: the entry gets its
 * own Terminal window and closing the window ends the session - the macOS twin of the
 * Windows "each entry in its own console window; close = stop". Every user string enters
 * the script single-quoted, so nothing is ever re-parsed as shell syntax. Windows-only
 * file types are refused with an English message (launch failures surface through the
 * adapter's stderr log, the channel every platform's launch failure already takes). */
public static partial class MacStartLine
{
    static readonly string[] WindowsOnlyExtensions = [".bat", ".cmd", ".lnk", ".exe", ".com", ".ps1"];
    static readonly string[] RegistrableExtensions = [".py", ".js", ".mjs", ".cjs", ".sh", ".command"];

    /// <summary>POSIX shell quoting: single quotes keep everything literal; an embedded
    /// quote closes, is escaped and reopens. The empty string quotes as ''.</summary>
    public static string Quote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>prog / args of an entry: a file rides the routing table, run + args is the
    /// explicit-command escape hatch (StartLine.BuildStartArgs twin).</summary>
    public static (string Prog, IReadOnlyList<string> Args) BuildStartArgs(FlatItem it, Settings settings) =>
        string.IsNullOrWhiteSpace(it.File) ? (it.Run!, it.Args ?? Array.Empty<string>()) : Route(it.File, settings);

    /// <summary>Extension routing: interpreter classes get the file as their last argument;
    /// everything else (shell scripts, executables) is the program itself. Windows-only
    /// file types are refused rather than handed to a shell that cannot run them.</summary>
    public static (string Prog, IReadOnlyList<string> Args) Route(string file, Settings settings)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext == ".py") return (string.IsNullOrWhiteSpace(settings.Python) ? "python3" : settings.Python, [file]);
        if (ext is ".js" or ".mjs" or ".cjs") return ("node", [file]);
        if (WindowsOnlyExtensions.Contains(ext))
            throw new NotSupportedException($"'{ext}' launchers are Windows-only; on macOS register a .sh / .command / .py / .js script, or use run + args");
        return (file, []);
    }

    /// <summary>Command-line form for people and clipboards: the POSIX-quoted argv.</summary>
    public static string Describe(FlatItem it, Settings settings)
    {
        var (prog, args) = BuildStartArgs(it, settings);
        return string.Join(" ", new[] { prog }.Concat(args).Select(Quote));
    }

    /// <summary>cwd rule (StartLine.EffectiveCwd twin, no separator rewrite): an explicit
    /// cwd wins as written; default = the file's directory.</summary>
    public static string? EffectiveCwd(FlatItem it) =>
        !string.IsNullOrWhiteSpace(it.Cwd) ? it.Cwd
        : string.IsNullOrWhiteSpace(it.File) ? null
        : UnixDirName(it.File);

    /// <summary>Directory part of a POSIX path, computed on '/' alone: Path.GetDirectoryName
    /// reads a rooted POSIX path through the host OS's rules (a leading slash becomes a
    /// bare root on Windows), and this contract has to be identical on every OS that
    /// probes it. No directory = null (Terminal's own default cwd applies).</summary>
    static string? UnixDirName(string file)
    {
        var idx = file.LastIndexOf('/');
        return idx > 0 ? file[..idx] : idx == 0 ? "/" : null;
    }

    /// <summary>Registration gate (StartLine.IsRegistrable twin): script types the routing
    /// table can launch on macOS.</summary>
    public static bool IsRegistrable(string file) =>
        RegistrableExtensions.Contains(Path.GetExtension(file).ToLowerInvariant());

    /// <summary>The wrapper script Terminal runs: window title, cwd, env increments, then
    /// the routed command under exec (the entry replaces the wrapper shell, so closing the
    /// window ends exactly the entry). A file-routed program without the execute bit runs
    /// through /bin/sh - "permission denied" on a freshly written script is a worse answer
    /// than running it. The login-shell shebang gives the wrapper the user's login PATH.</summary>
    public static string Script(FlatItem it, Settings settings)
    {
        // LF line endings on purpose: the wrapper is a macOS shell script whatever OS
        // writes it, and a CR would land in the shebang line as part of the interpreter path
        var (prog, args) = BuildStartArgs(it, settings);
        var sb = new StringBuilder();
        sb.Append("#!/bin/zsh -l\n");
        var title = (it.Title ?? it.Name).Replace("'", "");
        sb.Append($"printf '\\033]0;%s\\007' {Quote(title)}\n"); // OSC 0: the window title anchor
        var cwd = EffectiveCwd(it);
        if (cwd is not null) sb.Append($"cd {Quote(cwd)} || exit 1\n");
        if (it.Env is { } env)
        {
            foreach (var (key, value) in env)
            {
                if (!EnvKey().IsMatch(key))
                    throw new NotSupportedException($"env key '{key}' is not a shell variable name");
                sb.Append($"export {key}={Quote(value ?? "")}\n");
            }
        }
        var tail = string.Concat(args.Select(a => " " + Quote(a)));
        // Route "the file itself" (shell script / executable) = prog is the file string
        if (!string.IsNullOrWhiteSpace(it.File) && string.Equals(prog, it.File, StringComparison.Ordinal))
        {
            // executable as itself, otherwise through /bin/sh
            sb.Append($"if [ -x {Quote(prog)} ]; then exec {Quote(prog)}{tail}; else exec /bin/sh {Quote(prog)}{tail}; fi\n");
        }
        else
        {
            sb.Append($"exec {Quote(prog)}{tail}\n");
        }
        return sb.ToString();
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvKey();
}
