using System.CommandLine;
using System.Globalization;
using LauncherBoard.Engine;
using LauncherBoard.Model;

namespace LauncherBoard;

/* Agent-native CLI adapter: the same core
 * use-cases the UI one-step dialog drives, exposed headless so an AI agent or a script is
 * a first-class client. Parsing/help/completion come from System.CommandLine 2.x (pinned)
 * - this class only declares the surface and translates to Engine calls;
 * registration semantics live in Engine, never here.
 * The whole surface (help, usage errors, gate messages, success lines) is English: it is
 * a machine-facing port, and no mainstream CLI speaks Chinese.
 * Exit codes: 0 ok / 1 refusal or failure (reason on stderr) / 2 usage error - including
 * parse-level errors, which the library would otherwise report as 1; we intercept them
 * before Invoke to keep the contract. */
public static class Cli
{
    public static int Run(string[] args)
    {
        // The library localizes help section headers and parse errors to the OS UI culture
        // (a Chinese Windows shows 用法/选项); pin the invariant culture for the call so the
        // whole surface stays English regardless of the host.
        var uiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            var parse = BuildRoot().Parse(args);
            if (parse.Errors.Count > 0)
            {
                foreach (var e in parse.Errors) Console.Error.WriteLine($"[cli] {e.Message}");
                return 2;
            }
            return parse.Invoke();
        }
        finally { CultureInfo.CurrentUICulture = uiCulture; }
    }

    static RootCommand BuildRoot()
    {
        var root = new RootCommand("launcher-board headless surface: agents and scripts are first-class clients");
        root.Subcommands.Add(BuildRegister());
        root.Subcommands.Add(BuildNew());
        root.Subcommands.Add(BuildList());
        root.Subcommands.Add(BuildEdit());
        root.Subcommands.Add(BuildDelete());
        root.Subcommands.Add(BuildHosting());
        // --version is NOT added here: RootCommand already carries the library-builtin
        // VersionOption (short-circuits invocation, prints the assembly
        // InformationalVersion); adding a second one lists --version twice in help.
        return root;
    }

    /* launcher-board hosting start|stop|restart <group/name> [--profile p]
     * Hosting verb family: forwards to the RUNNING
     * board over the hosting bridge pipe - the board's HostRunner is the sole owner of the
     * kill-on-close jobs (runtime state lives only there), a CLI process cannot hold them.
     * Board not running = refusal (exit 1), not a usage error. */
    static Command BuildHosting()
    {
        var profile = new Option<string>("--profile") { Description = "profile name; picks which board's bridge pipe to call (letters/digits/-/_ only)" };

        var start = new Command("start", "start a hosting-declared entry on the running board");
        var stop = new Command("stop", "stop a running hosting entry (job sweep, tree included)");
        var restart = new Command("restart", "restart a hosting entry (stop + start; resets a GAVE UP limiter)");
        foreach (var (verb, sub) in new[] { ("start", start), ("stop", stop), ("restart", restart) })
        {
            var id = new Argument<string>("id") { Description = "hosting-declared entry: uuid or group/name (as printed by list)" };
            sub.Arguments.Add(id);
            sub.Options.Add(profile);
            sub.SetAction(pr => HostingForward(verb, pr.GetValue(id)!, pr.GetValue(profile)));
        }

        var cmd = new Command("hosting", "start/stop/restart hosting-declared entries on the running board (forwarded; the board owns the runtime)")
        {
            start, stop, restart,
        };
        return cmd;
    }

    static int HostingForward(string verb, string id, string? profile)
    {
        if (!ProfileValid(profile)) return Usage("--profile allows letters/digits/-/_ only");
        if (!EntryAddressing.AddressShaped(id.Trim()))
            return Usage("id must be an entry uuid or <group>/<name> (as printed by list)");
        id = id.Trim();

        var call = HostingBridge.Call(HostingBridge.PipeNameFor(profile), $"{verb} {id}");
        if (call is null)
            return Fail("hosting", $"board is not running (no hosting bridge on '{HostingBridge.PipeNameFor(profile)}') - hosting start/stop needs the board process, it owns the kill-on-close jobs");
        var (ok, reply) = call.Value;
        return ok
            ? Log0($"[hosting] {verb} {id}: {reply}")
            : Fail("hosting", ReplyText(reply));

        static int Log0(string line) { Console.WriteLine(line); return 0; }
        static string ReplyText(string reply) => reply.StartsWith("err ", StringComparison.Ordinal) ? reply[4..] : reply;
    }

    /* launcher-board new "<command line>" --group <g> [--name n] [--desc d]
     * One-line registration (write-side completeness:
     * same batch as the dialog mode). The typed line is a Win32 command line (CommandLine-
     * ToArgvW rules, oracle-diffed); it tokenizes into run + args and lands manifest-only -
     * no script library file. Shell semantics (cmd builtins, redirects) are not part of the
     * contract: prefix `cmd /c ...` explicitly when needed. */
    static Command BuildNew()
    {
        var line = new Argument<string>("line") { Description = "command line to register, Win32 quoting (argv rules); lands as run + args" };
        var group = new Option<string>("--group") { Description = "group (existing name, or a new group the seam creates)", Required = true };
        var name = new Option<string>("--name") { Description = "entry name; defaults to the command's program name" };
        var desc = new Option<string>("--desc") { Description = "one-line description (the agent-distilled use case)" };
        var config = new Option<string>("--config") { Description = "manifest path; default = settings.json configPath > home" };
        var home = new Option<string>("--home") { Description = "pin the whole per-host home (scripts library + settings.json; probe/portable seam)" };
        var profile = new Option<string>("--profile") { Description = "profile name, home follows it (letters/digits/-/_ only)" };

        var cmd = new Command("new", "register a typed command line as a manifest entry (run + args, no script file)")
        {
            group, name, desc, config, home, profile,
        };
        cmd.Arguments.Add(line);
        cmd.SetAction(pr => New(
            pr.GetValue(line)!, pr.GetValue(group)!, pr.GetValue(name),
            pr.GetValue(desc), pr.GetValue(config), pr.GetValue(home), pr.GetValue(profile)));
        return cmd;
    }

    static int New(string line, string group, string? name, string? desc,
        string? config, string? home, string? profile)
    {
        if (!ProfileValid(profile)) return Usage("--profile allows letters/digits/-/_ only");

        var tokens = Win32Argv.Split(line.Trim());
        if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]))
            return Fail("new", new Failure(FailureCode.CommandLineEmpty).Describe());

        var effectiveName = string.IsNullOrWhiteSpace(name)
            ? LineRegistrar.DefaultEntryName(tokens)
            : name.Trim();
        var (_, manifest) = ResolveTarget(config, home, profile);

        var result = LineRegistrar.Register(manifest, new LineRegistration(line, group.Trim(), effectiveName, desc));
        if (!result.Ok) return Fail("new", result.Failure!.Describe()); // code -> English at the CLI edge
        Console.WriteLine($"[new] added {group.Trim()}/{effectiveName} -> {manifest}");
        return 0;
    }

    /* launcher-board register <file> --group <g> [--name n] [--desc d] [--in-place]
     * Managed hosting is the default (mirrors the dialog's first field); lnk forces
     * in-place (CanHostManaged gate, same law as the UI). */
    static Command BuildRegister()
    {
        var file = new Argument<string>("file") { Description = "script or program file to register" };
        var group = new Option<string>("--group") { Description = "group (existing name, or a new group the seam creates)", Required = true };
        var name = new Option<string>("--name") { Description = "entry name; defaults to the file name without extension" };
        var desc = new Option<string>("--desc") { Description = "one-line description (the agent-distilled use case)" };
        var inPlace = new Option<bool>("--in-place") { Description = "reference in place (file = original path); default is managed copy into home/scripts" };
        var config = new Option<string>("--config") { Description = "manifest path; default = settings.json configPath > home" };
        var home = new Option<string>("--home") { Description = "pin the whole per-host home (scripts library + settings.json; probe/portable seam)" };
        var profile = new Option<string>("--profile") { Description = "profile name, home follows it (letters/digits/-/_ only)" };

        var cmd = new Command("register", "register a script into the manifest (through the ManifestWriter seam, atomic landing)")
        {
            group, name, desc, inPlace, config, home, profile,
        };
        cmd.Arguments.Add(file);
        cmd.SetAction(pr => Register(
            pr.GetValue(file)!, pr.GetValue(group)!, pr.GetValue(name),
            pr.GetValue(desc), pr.GetValue(inPlace), pr.GetValue(config),
            pr.GetValue(home), pr.GetValue(profile)));
        return cmd;
    }

    /* launcher-board list: tab-separated data lines on stdout, errors on stderr. */
    static Command BuildList()
    {
        var config = new Option<string>("--config") { Description = "manifest path; default = settings.json configPath > home" };
        var home = new Option<string>("--home") { Description = "pin the whole per-host home (scripts library + settings.json; probe/portable seam)" };
        var profile = new Option<string>("--profile") { Description = "profile name, home follows it (letters/digits/-/_ only)" };

        var cmd = new Command("list", "list manifest entries (uuid<TAB>group/name<TAB>on|off<TAB>file-or-run)")
        {
            config, home, profile,
        };
        cmd.SetAction(pr => List(pr.GetValue(config), pr.GetValue(home), pr.GetValue(profile)));
        return cmd;
    }

    static int Register(string file, string group, string? name, string? desc, bool inPlace,
        string? config, string? home, string? profile)
    {
        if (!ProfileValid(profile)) return Usage("--profile allows letters/digits/-/_ only");

        file = Path.GetFullPath(file);
        if (!File.Exists(file)) return Fail("register", $"file not found: {file}");
        if (!StartLine.IsRegistrable(file))
            return Fail("register", $"{Path.GetFileName(file)}: not a registrable script/program (documents are not supported)");
        var managed = !inPlace;
        if (managed && !StartLine.CanHostManaged(file))
            return Fail("register", $"{Path.GetFileName(file)}: shortcuts are in-place reference only in this cut (add --in-place)");

        var (homeDir, manifest) = ResolveTarget(config, home, profile);

        var effectiveName = string.IsNullOrWhiteSpace(name)
            ? Path.GetFileNameWithoutExtension(file)
            : name.Trim();
        var result = new ScriptRegistrar(homeDir).Register(manifest,
            new Registration(file, managed, group.Trim(), effectiveName, desc));
        if (!result.Ok) return Fail("register", result.Failure!.Describe()); // code -> English at the CLI edge
        Console.WriteLine($"[register] added {group.Trim()}/{effectiveName} -> {manifest}");
        return 0;
    }

    static int List(string? config, string? home, string? profile)
    {
        if (!ProfileValid(profile)) return Usage("--profile allows letters/digits/-/_ only");
        var (_, manifest) = ResolveTarget(config, home, profile);

        // The healed read: list is where scripts harvest stable uuids, so
        // the ids it prints must be the persisted ones, not per-load mints
        var (_, items, errors) = new ConfigStore(manifest, healIds: true).Get();
        foreach (var e in errors) Console.Error.WriteLine($"[list] {e.Describe()}");
        Console.WriteLine($"[list] manifest: {manifest}");
        foreach (var it in items)
            Console.WriteLine($"{it.Id}\t{it.Alias}\t{(it.Enabled ? "on" : "off")}\t{it.File ?? it.Run}");
        return 0;
    }

    /* launcher-board edit <group/name> [--name n] [--desc d] [--group g]
     *                      [--run v] [--args a b ..] [--clear-args]
     *                      [--cwd p] [--title t] [--mode m]
     *                      [--env K=V ..] [--env-rm K ..] [--clear-env]
     *                      [--port n] [--process x] [--status-name n --status-cmdline c]
     *                      [--clear-status]
     *                      [--hosting-mode m] [--hosting-after id ..] [--clear-hosting-after]
     *                      [--hosting-delay s] [--hosting-restart-window s] [--hosting-restart-max n]
     *                      [--clear-hosting] [--config ..] [--home ..] [--profile ..]
     * Edit use case (write-side completeness):
     * absent options keep the current values; --desc/--cwd/--title/--mode "" clear the
     * key. --args replaces the whole list (--clear-args removes the key). --env merges
     * K=V pairs into the current map, --env-rm removes keys, --clear-env empties it
     * (merge is the adapter's translation; the seam receives the final map). The status
     * setters are exclusive and swap DIRECTLY across the family (port / process /
     * name+cmdline / clear). The hosting flags merge onto the current declaration the
     * same way and the seam receives the whole final block (inline whole-value swap);
     * --clear-hosting removes it. */
    static Command BuildEdit()
    {
        var id = new Argument<string>("id") { Description = "entry to edit: uuid or group/name (as printed by list)" };
        var name = new Option<string>("--name") { Description = "new entry name (renames in place)" };
        var desc = new Option<string>("--desc") { Description = "new description; an empty string clears it" };
        var group = new Option<string>("--group") { Description = "move the entry into this group (created when missing)" };
        var run = new Option<string>("--run") { Description = "new run value (run-shaped entries only; file-backed entries refuse)" };
        var args = new Option<string>("--args") { Description = "new args list as one quoted command line (Win32 argv rules, same lexer as `new`), replacing the whole array" };
        var clearArgs = new Option<bool>("--clear-args") { Description = "remove the args key" };
        var cwd = new Option<string>("--cwd") { Description = "working directory; an empty string clears it" };
        var title = new Option<string>("--title") { Description = "window title; an empty string clears it" };
        var mode = new Option<string>("--mode") { Description = "launch mode (console); an empty string clears it" };
        var env = new Option<string[]>("--env") { Description = "set environment variables K=V, merged into the current map" };
        env.AllowMultipleArgumentsPerToken = true;
        var envRm = new Option<string[]>("--env-rm") { Description = "remove environment variables by key" };
        envRm.AllowMultipleArgumentsPerToken = true;
        var clearEnv = new Option<bool>("--clear-env") { Description = "remove the env key" };
        var port = new Option<int?>("--port") { Description = "status probe = port listening" };
        var process = new Option<string>("--process") { Description = "status probe = process name exists" };
        var statusName = new Option<string>("--status-name") { Description = "status probe = process name (with --status-cmdline)" };
        var statusCmdline = new Option<string>("--status-cmdline") { Description = "status probe = command-line marker (with --status-name)" };
        var clearStatus = new Option<bool>("--clear-status") { Description = "remove the status probe" };
        var hostingMode = new Option<string>("--hosting-mode") { Description = "hosting mode; only 'session' exists in this phase, an empty string clears the key" };
        var hostingAfter = new Option<string[]>("--hosting-after") { Description = "entry refs (uuid or group/name) this entry waits for, whole list replace; aliases resolve to uuids at write" };
        hostingAfter.AllowMultipleArgumentsPerToken = true;
        var clearHostingAfter = new Option<bool>("--clear-hosting-after") { Description = "remove the after key" };
        var hostingDelay = new Option<string>("--hosting-delay") { Description = "seconds to wait before this entry's own start (>= 0); an empty string clears the key" };
        var hostingWindow = new Option<string>("--hosting-restart-window") { Description = "crash-restart limiter window in seconds (>= 1); an empty string clears the key" };
        var hostingMax = new Option<string>("--hosting-restart-max") { Description = "max restarts within the window (0 = restart off); an empty string clears the key" };
        var clearHosting = new Option<bool>("--clear-hosting") { Description = "remove the whole hosting declaration (the entry stops being hosted)" };
        var config = new Option<string>("--config") { Description = "manifest path; default = settings.json configPath > home" };
        var home = new Option<string>("--home") { Description = "pin the whole per-host home (scripts library + settings.json; probe/portable seam)" };
        var profile = new Option<string>("--profile") { Description = "profile name, home follows it (letters/digits/-/_ only)" };

        var cmd = new Command("edit", "edit a manifest entry (identity, launch fields, env, status probe, hosting declaration) through the write seam")
        {
            name, desc, group, run, args, clearArgs, cwd, title, mode,
            env, envRm, clearEnv, port, process, statusName, statusCmdline, clearStatus,
            hostingMode, hostingAfter, clearHostingAfter, hostingDelay, hostingWindow, hostingMax, clearHosting,
            config, home, profile,
        };
        cmd.Arguments.Add(id);
        cmd.SetAction(pr => Edit(
            pr.GetValue(id)!, pr.GetValue(name), pr.GetValue(desc), pr.GetValue(group),
            pr.GetValue(run), pr.GetValue(args), pr.GetValue(clearArgs),
            pr.GetValue(cwd), pr.GetValue(title), pr.GetValue(mode),
            pr.GetValue(env), pr.GetValue(envRm), pr.GetValue(clearEnv),
            pr.GetValue(port), pr.GetValue(process), pr.GetValue(statusName), pr.GetValue(statusCmdline),
            pr.GetValue(clearStatus),
            pr.GetValue(hostingMode), pr.GetValue(hostingAfter), pr.GetValue(clearHostingAfter),
            pr.GetValue(hostingDelay), pr.GetValue(hostingWindow), pr.GetValue(hostingMax),
            pr.GetValue(clearHosting),
            pr.GetValue(config), pr.GetValue(home), pr.GetValue(profile)));
        return cmd;
    }

    static int Edit(string id, string? name, string? desc, string? group,
        string? run, string? args, bool clearArgs,
        string? cwd, string? title, string? mode,
        string[]? env, string[]? envRm, bool clearEnv,
        int? port, string? process, string? statusName, string? statusCmdline, bool clearStatus,
        string? hostingMode, string[]? hostingAfter, bool clearHostingAfter,
        string? hostingDelay, string? hostingWindow, string? hostingMax, bool clearHosting,
        string? config, string? home, string? profile)
    {
        if (!ProfileValid(profile)) return Usage("--profile allows letters/digits/-/_ only");
        if (port is not null && clearStatus) return Usage("--port and --clear-status are mutually exclusive");
        if (process is not null && clearStatus) return Usage("--process and --clear-status are mutually exclusive");
        if ((statusName is not null || statusCmdline is not null) && clearStatus)
            return Usage("--status-name/--status-cmdline and --clear-status are mutually exclusive");
        var statusSetters = new[] { port is not null, process is not null, statusName is not null || statusCmdline is not null }.Count(b => b);
        if (statusSetters > 1) return Usage("--port, --process and --status-name/--status-cmdline are mutually exclusive");
        if ((statusName is not null) != (statusCmdline is not null))
            return Usage("--status-name and --status-cmdline travel together");
        if (clearArgs && args is { Length: > 0 }) return Usage("--clear-args and --args are mutually exclusive");
        if (clearEnv && (env is { Length: > 0 } || envRm is { Length: > 0 }))
            return Usage("--clear-env and --env/--env-rm are mutually exclusive");
        if (run is { Length: 0 }) return Usage("--run must not be empty (omit it to keep, --desc-style clearing does not apply to run)");
        var hostingTouched = clearHosting || clearHostingAfter || hostingMode is not null || hostingAfter is { Length: > 0 }
            || hostingDelay is not null || hostingWindow is not null || hostingMax is not null;
        if (clearHosting && (clearHostingAfter || hostingMode is not null || hostingAfter is { Length: > 0 }
            || hostingDelay is not null || hostingWindow is not null || hostingMax is not null))
            return Usage("--clear-hosting and the --hosting-* flags are mutually exclusive");
        if (clearHostingAfter && hostingAfter is { Length: > 0 })
            return Usage("--clear-hosting-after and --hosting-after are mutually exclusive");

        var (_, manifest) = ResolveTarget(config, home, profile);
        if (!EntryAddressing.AddressShaped(id.Trim()))
            return Usage("id must be an entry uuid or <group>/<name> (as printed by list)");
        // Resolution rides a healed read: whatever form the caller typed,
        // the seam still addresses the node by its on-disk (group, name).
        var items = new ConfigStore(manifest, healIds: true).Get().Items;
        var target = EntryAddressing.Resolve(items, id.Trim());
        if (target is null) return Fail("edit", $"entry '{id.Trim()}' not found");
        var knownIds = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var aliasToId = items.ToDictionary(i => i.Alias, i => i.Id, StringComparer.Ordinal);

        // --args is one Win32 command line, split under the same lexer as `new`
        // (Win32Argv, oracle-diffed) - dash-prefixed values and quoted spaces just work.
        IReadOnlyList<string>? finalArgs = clearArgs ? Array.Empty<string>()
            : !string.IsNullOrWhiteSpace(args) ? Win32Argv.Split(args.Trim())
            : null;

        // env merge and hosting merge are the adapter's translation: apply the deltas on
        // the resolved entry, send the final values to the seam (which replaces
        // whole-value, form-preserving). One shared snapshot for both.
        IReadOnlyDictionary<string, string>? finalEnv = null;
        if (clearEnv) finalEnv = new Dictionary<string, string>();
        else if (env is { Length: > 0 } || envRm is { Length: > 0 })
        {
            var map = new Dictionary<string, string>(target.Env ?? new Dictionary<string, string>());
            foreach (var kv in env ?? Array.Empty<string>())
            {
                var eq = kv.IndexOf('=');
                if (eq <= 0) return Usage($"--env expects K=V, got '{kv}'");
                map[kv[..eq].Trim()] = kv[(eq + 1)..];
            }
            foreach (var k in envRm ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(k)) return Usage("--env-rm expects a non-empty key");
                map.Remove(k.Trim());
            }
            finalEnv = map;
        }

        // hosting merge: absent flags keep the current members; "" scalar flags clear the
        // key; --clear-hosting-after removes the list; restart dies when both members end
        // null. After refs resolve alias -> uuid here (aliases are accepted
        // everywhere, the manifest converges to uuids). A net-empty result on an entry
        // that never declared hosting is a no-op (nothing to keep, nothing meaningful to
        // write - `hosting = { }` must stay an explicit declaration, not an accident of
        // flag algebra).
        HostingSpec? finalHosting = null;
        if (hostingTouched && !clearHosting)
        {
            var cur = target.Hosting ?? new HostingSpec();
            var afterList = clearHostingAfter ? null
                : hostingAfter is { Length: > 0 } ? hostingAfter.Select(a => a.Trim()).ToList()
                : cur.After;
            List<string>? afterUuids = null;
            if (afterList is { Count: > 0 })
            {
                var resolved = new List<string>();
                foreach (var a in afterList)
                {
                    if (a.Length == 0) return Usage("--hosting-after expects non-empty entry ids");
                    var uuid = aliasToId.TryGetValue(a, out var mapped) ? mapped : a;
                    if (!EntryAddressing.AddressShaped(uuid))
                        return Usage("--hosting-after expects entry ids (uuid or group/name), got '" + a + "'");
                    if (uuid == target.Id)
                        return Fail("edit", $"hosting after must not reference itself: {a}");
                    if (!knownIds.Contains(uuid)) return Fail("edit", $"hosting after references unknown entry '{a}'");
                    resolved.Add(uuid);
                }
                afterUuids = resolved;
            }
            if (hostingDelay is { Length: > 0 }
                && !double.TryParse(hostingDelay.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return Usage("--hosting-delay expects a number of seconds");
            if (hostingWindow is { Length: > 0 }
                && !int.TryParse(hostingWindow.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return Usage("--hosting-restart-window expects a whole number of seconds");
            if (hostingMax is { Length: > 0 }
                && !int.TryParse(hostingMax.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return Usage("--hosting-restart-max expects a whole number");
            double? delay = hostingDelay is null ? cur.Delay
                : hostingDelay.Length == 0 ? null
                : double.Parse(hostingDelay.Trim(), CultureInfo.InvariantCulture);
            int? window = hostingWindow is null ? cur.Restart?.Window
                : hostingWindow.Length == 0 ? null
                : int.Parse(hostingWindow.Trim(), CultureInfo.InvariantCulture);
            int? max = hostingMax is null ? cur.Restart?.Max
                : hostingMax.Length == 0 ? null
                : int.Parse(hostingMax.Trim(), CultureInfo.InvariantCulture);
            RestartPolicy? restart = window is null && max is null ? null : new RestartPolicy { Window = window, Max = max };
            var netEmpty = (hostingMode is null ? cur.Mode : hostingMode.Length == 0 ? null : hostingMode) is null
                && afterUuids is not { Count: > 0 } && delay is null && restart is null;
            if (!(target.Hosting is null && netEmpty))
                finalHosting = new HostingSpec
                {
                    Mode = hostingMode is null ? cur.Mode : hostingMode.Length == 0 ? null : hostingMode.Trim(),
                    After = afterUuids is { Count: > 0 } ? afterUuids : null,
                    Delay = delay,
                    Restart = restart,
                };
        }

        var result = ItemEditor.Edit(manifest, target.Group, target.Name, new ItemPatch(
            NewName: name, NewDesc: desc, NewGroup: group,
            NewRun: run,
            NewArgs: finalArgs,
            NewCwd: cwd, NewTitle: title, NewMode: mode,
            NewEnv: finalEnv,
            Port: port, ClearStatus: clearStatus,
            StatusProcess: process, StatusProbeName: statusName, StatusCmdline: statusCmdline,
            NewHosting: finalHosting, ClearHosting: clearHosting));
        if (!result.Ok) return Fail("edit", result.Failure!.Describe());
        Console.WriteLine($"[edit] updated {group ?? target.Group}/{name ?? target.Name} -> {manifest}");
        return 0;
    }

    /* launcher-board delete <group/name> [--purge-script] [--config ..] [--home ..] [--profile ..]
     * Delete use case: the manifest line goes first (refusal leaves
     * everything untouched); --purge-script additionally deletes the managed script copy.
     * In-place entries are never purged (refusal, not the user's original file). */
    static Command BuildDelete()
    {
        var id = new Argument<string>("id") { Description = "entry to delete: uuid or group/name (as printed by list)" };
        var purge = new Option<bool>("--purge-script") { Description = "also delete the managed script copy from the library (refused for in-place entries)" };
        var config = new Option<string>("--config") { Description = "manifest path; default = settings.json configPath > home" };
        var home = new Option<string>("--home") { Description = "pin the whole per-host home (scripts library + settings.json; probe/portable seam)" };
        var profile = new Option<string>("--profile") { Description = "profile name, home follows it (letters/digits/-/_ only)" };

        var cmd = new Command("delete", "delete a manifest entry through the write seam (optionally purge the managed script copy)")
        {
            purge, config, home, profile,
        };
        cmd.Arguments.Add(id);
        cmd.SetAction(pr => Delete(
            pr.GetValue(id)!, pr.GetValue(purge),
            pr.GetValue(config), pr.GetValue(home), pr.GetValue(profile)));
        return cmd;
    }

    static int Delete(string id, bool purge, string? config, string? home, string? profile)
    {
        if (!ProfileValid(profile)) return Usage("--profile allows letters/digits/-/_ only");
        var (homeDir, manifest) = ResolveTarget(config, home, profile);
        if (!EntryAddressing.AddressShaped(id.Trim()))
            return Usage("id must be an entry uuid or <group>/<name> (as printed by list)");
        var (_, items, _) = new ConfigStore(manifest, healIds: true).Get();
        var item = EntryAddressing.Resolve(items, id.Trim());
        if (item is null) return Fail("delete", $"entry '{id.Trim()}' not found");

        var scriptsDir = new ScriptRegistrar(homeDir).ScriptsDir;
        var result = ItemEditor.Delete(manifest, item, scriptsDir, purge);
        if (!result.Ok) return Fail("delete", result.Failure!.Describe());
        Console.WriteLine($"[delete] removed {item.Alias} -> {manifest}");
        if (purge && ItemEditor.IsManagedCopy(item, scriptsDir))
            Console.WriteLine($"[delete] script deleted: {item.File}");
        return 0;
    }

    // ---- shared translation glue ----

    /* Config resolution mirrors app startup: --config > settings.json configPath > home
     * (--home also relocates settings.json: it pins the whole per-host home, not just
     * the scripts dir - probes and portable installs ride the same seam) */
    static (string Home, string Manifest) ResolveTarget(string? config, string? home, string? profile)
    {
        home ??= ConfigLocator.HomeDirFor(profile);
        var settings = new SettingsService(Path.Combine(home, "settings.json"));
        settings.Load();
        // The headless process never parses global startup args, so the profile must
        // travel as a parameter - otherwise the manifest would resolve from the default
        // home while settings/scripts already follow the profile home.
        return (home, ConfigLocator.Resolve(config ?? settings.Settings.ConfigPath, profile));
    }

    static bool ProfileValid(string? profile) =>
        profile is null || profile.All(c => char.IsLetterOrDigit(c) || c == '-' || c == '_');

    // Entry addressing (ParseId retired): uuid or 组名/条目名 alias, resolved by the
    // engine's EntryAddressing on a healed read - one law for every face.

    static int Usage(string message)
    {
        Console.Error.WriteLine($"[cli] {message}");
        return 2;
    }

    static int Fail(string tag, string message)
    {
        Console.Error.WriteLine($"[{tag}] {message}");
        return 1;
    }
}
