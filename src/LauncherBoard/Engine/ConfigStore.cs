using LauncherBoard.Model;
using Tomlyn;
using Tomlyn.Parsing;
using Tomlyn.Syntax;
using ModelSettings = LauncherBoard.Model.Settings;

namespace LauncherBoard.Engine;

/* launchers.toml hot reload: remember mtime, re-read in Get() only when it changed; parse
 * failure keeps the last good snapshot. Continuation of the old panel's "edit, refresh page,
 * takes effect" semantics - here it becomes "edit, takes effect on next menu/panel open or
 * next poll tick". */
public sealed class ConfigStore
{
    // camelCase manifest keys -> PascalCase properties; case-insensitive matching replaces the
    // old YamlDotNet CamelCase convention (verified in the TOML round-trip fixtures).
    static readonly TomlSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

    string _path;
    readonly object _lock = new();
    DateTime _mtime;
    bool _loaded;
    readonly bool _healIds;
    ModelSettings _settings = new();
    List<FlatItem> _items = new();
    List<Failure> _errors = new();

    public string Path => _path;

    public ConfigStore(string path) : this(path, healIds: false) { }

    /* healIds = true on the live consumer seams (board app, CLI list/edit/delete): the
     * identity self-heal persists minted uuids on every load that finds
     * entries missing one. Fixtures and probes keep the default false - a read must
     * never silently rewrite the file it reads. */
    public ConfigStore(string path, bool healIds) => (_path, _healIds) = (path, healIds);

    /* GUI manifest path switch (settings page): hot-swap under lock, reset mtime
     * to force the next Get() to re-read; wiping the old snapshot is deliberate - the path
     * changed, the old manifest is no longer the truth. A bad path goes through the existing
     * "carry errors" semantics. */
    public void SetPath(string path)
    {
        lock (_lock)
        {
            _path = path;
            _loaded = false;
            _mtime = default;
            _settings = new ModelSettings();
            _items = new List<FlatItem>();
            _errors = new List<Failure>();
        }
    }

    public (ModelSettings Settings, IReadOnlyList<FlatItem> Items, IReadOnlyList<Failure> Errors) Get()
    {
        lock (_lock) { RefreshNoLock(); return (_settings, _items, _errors); }
    }

    public void Refresh(bool force = false)
    {
        lock (_lock) { if (force) { _loaded = false; _mtime = default; } RefreshNoLock(); }
    }

    void RefreshNoLock()
    {
        DateTime mt;
        try { mt = File.GetLastWriteTimeUtc(_path); } catch { return; }
        if (_loaded && mt == _mtime) return;
        try
        {
            Parse(File.ReadAllText(_path));
            if (_healIds) Heal();
            _mtime = mt;
            _loaded = true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // No manifest at the path: a fresh home, or the file moved away while the board
            // runs. Not a parse problem - the path is the whole story, so it gets its own
            // code and the path rides in Detail for the UI to point at. The last good
            // snapshot stays in place, same as for a broken file.
            _errors = new List<Failure> { new(FailureCode.ManifestNotFound, Detail: _path) };
            _loaded = true; // don't re-read the same missing file on every Get()
            _mtime = mt;
        }
        catch (Exception e)
        {
            // Bad TOML: keep the old snapshot, carry the failure out as a code - the
            // library diagnostic is foreign text and rides in Detail only. Stricter than the
            // YAML days: duplicate keys now reject the whole file.
            _errors = new List<Failure> { new(FailureCode.ParseFailed, Detail: e.Message) };
            _loaded = true; // don't re-read the same broken file on every Get()
            _mtime = mt;
        }
    }

    void Parse(string toml)
    {
        var (parsedItems, errs) = ParseText(toml);
        var cfg = TomlSerializer.Deserialize<BoardConfig>(toml, Read) ?? new BoardConfig();
        _settings = cfg.Settings ?? new ModelSettings();
        _items = parsedItems;
        _errors = errs;
    }

    /* Identity self-heal: mint-on-load + immediate write-back, once per
     * load that finds missing/duplicate ids or legacy alias after-refs. The heal lands
     * through the write seam (comment-preserving, atomic); whatever uuids ended up on
     * disk are re-parsed into the snapshot, so memory and disk never disagree - two
     * concurrent healers converge on the same file truth instead of fighting. */
    void Heal()
    {
        try
        {
            if (!ManifestWriter.HealIds(_path)) return;
            Parse(File.ReadAllText(_path));
            _mtime = File.GetLastWriteTimeUtc(_path);
        }
        catch (Exception e)
        {
            // Heal failure keeps the in-memory snapshot usable (ids minted in memory);
            // the next load retries. Never blocks the read path.
            Console.Error.WriteLine($"[launcher-board] identity heal failed: {e.Message}");
        }
    }

    /* Text-facing parse: the one validation law, shared by
     * the panel read path and the write seam's product self-check - ManifestWriter runs it
     * on the PRODUCT text so an edit can never land an entry the reader would drop.
     * Returns the validated flat items plus the structural failures of the others. */
    public static (List<FlatItem> Items, List<Failure> Errors) ParseText(string toml)
    {
        var cfg = TomlSerializer.Deserialize<BoardConfig>(toml, Read) ?? new BoardConfig();
        var errs = new List<Failure>();
        var items = new List<FlatItem>();
        var subTableForms = SubTableForms(toml);
        var hostingAudit = HostingAuditPass(toml);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var g in cfg.Groups ?? new List<Group>())
        {
            if (string.IsNullOrWhiteSpace(g.Name)) { errs.Add(new(FailureCode.GroupMissingName)); continue; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var it in g.Items ?? new List<Item>())
            {
                if (string.IsNullOrWhiteSpace(it.Name)) { errs.Add(new(FailureCode.ItemMissingName, g.Name)); continue; }
                if (!seen.Add(it.Name)) { errs.Add(new(FailureCode.DuplicateItem, g.Name, it.Name)); continue; }
                if (string.IsNullOrWhiteSpace(it.File) && string.IsNullOrWhiteSpace(it.Run))
                { errs.Add(new(FailureCode.ItemMissingTarget, g.Name, it.Name)); continue; }
                if (!string.IsNullOrWhiteSpace(it.File) && !string.IsNullOrWhiteSpace(it.Run))
                { errs.Add(new(FailureCode.ItemAmbiguousTarget, g.Name, it.Name)); continue; }
                if (it.Status is { } st && !st.IsValid)
                { errs.Add(new(FailureCode.ItemStatusInvalid, g.Name, it.Name)); continue; }

                subTableForms.TryGetValue((g.Name, it.Name), out var forms);
                // Hosting declaration: inline-table-only
                // with strict keys from day one - the audit runs at syntax level because the manifest
                // wide unknown-field rule is still a gap while new blocks ship strict.
                hostingAudit.TryGetValue((g.Name, it.Name), out var audit);
                if (audit is { SubTable: true })
                { errs.Add(new(FailureCode.HostingSubTableForm, g.Name, it.Name)); continue; }
                if (audit is { Unknown.Count: > 0 })
                { errs.Add(new(FailureCode.HostingUnknownField, g.Name, it.Name, string.Join(", ", audit.Unknown))); continue; }
                if (it.Hosting is { } h)
                {
                    if (h.Mode is { } m && m != "session")
                    { errs.Add(new(FailureCode.HostingModeInvalid, g.Name, it.Name, m)); continue; }
                    if (h.Delay is { } d && d < 0)
                    { errs.Add(new(FailureCode.HostingDelayInvalid, g.Name, it.Name)); continue; }
                    if (h.Restart is { } r && (r.Window is { } w && w < 1 || r.Max is { } x && x < 0))
                    { errs.Add(new(FailureCode.HostingRestartInvalid, g.Name, it.Name)); continue; }
                }

                // Identity mint: blank = mint a uuid, duplicate = re-mint the
                // later occurrence (copy-paste incident, Trello-card-copy semantics); a
                // non-empty authored value stays as-is (opaque, tolerance over policing).
                var id = it.Id is { } raw && raw.Trim().Length > 0 ? raw.Trim() : Guid.NewGuid().ToString("D");
                if (!seenIds.Add(id)) id = Guid.NewGuid().ToString("D");

                items.Add(new FlatItem
                {
                    Id = id,
                    Group = g.Name,
                    Name = it.Name,
                    Desc = it.Desc,
                    File = it.File,
                    Run = it.Run,
                    Args = it.Args,
                    Mode = it.Mode,
                    Title = it.Title,
                    Cwd = it.Cwd,
                    Env = it.Env,
                    Status = it.Status,
                    Enabled = it.Enabled ?? true,
                    Embed = it.Embed ?? false,
                    StatusSubTable = forms.status,
                    EnvSubTable = forms.env,
                    Hosting = it.Hosting,
                });
            }
        }

        ValidateHostingGraph(items, errs);
        return (items, errs);
    }

    /* Cross-entry hosting validation: after references must resolve to real entry ids
     * (dangling refused), and the after-graph among hosted entries must be acyclic.
     * References to existing non-hosted entries stay legal - what waiting on them means
     * is the runner's semantics, not the schema's. Graph offenders are
     * dropped from the item list, same end state as the per-item structural errors
     * (the entry never reaches the board); each detected cycle reports once and its
     * members all drop, then the scan repeats until the remaining graph is clean. */
    static void ValidateHostingGraph(List<FlatItem> items, List<Failure> errs)
    {
        var hosted = items.Where(i => i.Hosting is not null).ToList();
        if (hosted.Count == 0) return;
        var idSet = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var aliasMap = items.ToDictionary(i => i.Alias, i => i.Id, StringComparer.Ordinal);
        var drop = new HashSet<string>(StringComparer.Ordinal);

        // After refs travel as typed (uuid or legacy 组名/条目名 alias): resolve to the
        // uuid view here - the alias is legal shorthand, the uuid the canonical key.
        string? ResolveRef(string dep) =>
            idSet.Contains(dep) ? dep : aliasMap.TryGetValue(dep, out var uuid) ? uuid : null;

        foreach (var it in hosted)
            foreach (var dep in it.Hosting!.After ?? new List<string>())
                if (ResolveRef(dep) is null)
                {
                    errs.Add(new(FailureCode.HostingDanglingAfter, it.Group, it.Name, dep));
                    drop.Add(it.Id);
                }

        // Cycle detection (DFS with colors) over live hosted -> hosted edges only; the
        // reported path walks the cycle from its entry point back to itself, rendered in
        // alias form (the human-facing shorthand; Detail stays adapter-renderable text).
        var aliasById = items.ToDictionary(i => i.Id, i => i.Alias, StringComparer.Ordinal);
        var live = hosted.Where(i => !drop.Contains(i.Id)).ToList();
        var liveIds = live.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var graph = live.ToDictionary(
            i => i.Id,
            i => (i.Hosting!.After ?? new List<string>())
                .Select(ResolveRef)
                .Where(r => r is not null && liveIds.Contains(r!))
                .Select(r => r!)
                .ToList());
        var byId = live.ToDictionary(i => i.Id);
        var state = new Dictionary<string, int>(); // 1 = in current path, 2 = settled
        var path = new List<string>();

        var found = true;
        while (found)
        {
            found = false;
            state.Clear();
            path.Clear();
            foreach (var start in graph.Keys)
                if (Visit(start, out var cycle))
                {
                    errs.Add(new(FailureCode.HostingCycle, byId[cycle[0]].Group, byId[cycle[0]].Name,
                        string.Join(" -> ", cycle.Select(c => aliasById.GetValueOrDefault(c, c)))));
                    foreach (var c in cycle)
                    {
                        drop.Add(c);
                        graph.Remove(c); // out of the scan, or the next pass finds the same cycle forever
                    }
                    found = true;
                    break;
                }
        }

        items.RemoveAll(i => drop.Contains(i.Id));
        return;

        bool Visit(string id, out List<string> cycle)
        {
            cycle = new List<string>();
            switch (state.GetValueOrDefault(id))
            {
                case 1: // found a cycle: slice the current path from the first occurrence of id
                    var at = path.IndexOf(id);
                    cycle = path.GetRange(at, path.Count - at);
                    cycle.Add(id);
                    return true;
                case 2:
                    return false;
            }
            state[id] = 1;
            path.Add(id);
            foreach (var dep in graph[id])
                if (Visit(dep, out cycle)) return true;
            path.RemoveAt(path.Count - 1);
            state[id] = 2;
            cycle = new List<string>();
            return false;
        }
    }

    sealed record HostingAudit(bool SubTable, List<string> Unknown);

    /* Hosting declaration audit (one syntax pass over the document, SubTableForms skeleton):
     * flags the refused [groups.items.hosting] sub-table form and collects unknown keys at
     * both levels (hosting.*, restart.*). The model binding itself accepts whatever the
     * syntax passes over; type mismatches surface upstream as ParseFailed (whole-file
     * strictness, same as duplicate keys). */
    static Dictionary<(string Group, string Name), HostingAudit> HostingAuditPass(string toml)
    {
        var map = new Dictionary<(string Group, string Name), HostingAudit>();
        string? group = null;
        (string g, string n)? item = null;
        DocumentSyntax? doc = null;
        try { doc = SyntaxParser.Parse(toml); } catch { return map; } // broken text: model parse reports it
        foreach (var t in doc.Tables)
        {
            if (t is not TableSyntaxBase table) continue;
            var name = table.Name?.ToString().Trim();
            if (table is TableArraySyntax arr)
            {
                item = null;
                if (name == "groups") group = FirstKey(arr, "name") ?? "\0nameless";
                else if (name == "groups.items")
                {
                    item = (group ?? "\0nameless", FirstKey(arr, "name") ?? "\0nameless");
                    AuditInlineHosting(arr, item.Value, map);
                }
                else group = null;
                continue;
            }
            // [groups.items.hosting] - refused form, binds to the most recent item
            if (item is { } cur && name == "groups.items.hosting")
            {
                var audit = map.TryGetValue((cur.g, cur.n), out var a) ? a : new HostingAudit(false, new List<string>());
                map[(cur.g, cur.n)] = audit with { SubTable = true };
            }
        }
        return map;
    }

    static void AuditInlineHosting(TableSyntaxBase arr, (string g, string n) item,
        Dictionary<(string Group, string Name), HostingAudit> map)
    {
        foreach (var kv in arr.Items)
        {
            if (kv.Key?.ToString().Trim() != "hosting") continue;
            var audit = map.TryGetValue(item, out var a) ? a : new HostingAudit(false, new List<string>());
            if (kv.Value is InlineTableSyntax inline)
            {
                foreach (var hk in inline.Items)
                {
                    var pair = hk.KeyValue; // InlineTableItemSyntax wraps a KeyValueSyntax
                    var key = pair?.Key?.ToString().Trim();
                    switch (key)
                    {
                        case "mode" or "after" or "delay":
                            break;
                        case "restart" when pair?.Value is InlineTableSyntax rst:
                            foreach (var rk in rst.Items)
                            {
                                var rkey = rk.KeyValue?.Key?.ToString().Trim();
                                if (rkey is not ("window" or "max")) audit.Unknown.Add($"restart.{rkey ?? "?"}");
                            }
                            break;
                        default:
                            audit.Unknown.Add(key ?? "?");
                            break;
                    }
                }
            }
            else audit.Unknown.Add("hosting (not an inline table)");
            map[item] = audit;
        }
    }

    /* Which entries carry status / env as a [groups.items.*] sub-table behind the item
     * (hand-editable forms the reader accepts but the editor treats differently). One
     * syntax pass over the document, keyed by (group, item name) - the same binding
     * semantics as the writer's FindItemTable. */
    static Dictionary<(string Group, string Name), (bool status, bool env)> SubTableForms(string toml)
    {
        var map = new Dictionary<(string Group, string Name), (bool status, bool env)>();
        string? group = null;
        (string g, string n)? item = null;
        DocumentSyntax? doc = null;
        try { doc = SyntaxParser.Parse(toml); } catch { return map; } // broken text: model parse reports it
        foreach (var t in doc.Tables)
        {
            if (t is not TableSyntaxBase table) continue;
            var name = table.Name?.ToString().Trim();
            if (table is TableArraySyntax arr)
            {
                item = null;
                if (name == "groups") group = FirstKey(arr, "name") ?? "\0nameless";
                else if (name == "groups.items") item = (group ?? "\0nameless", FirstKey(arr, "name") ?? "\0nameless");
                else group = null;
                continue;
            }
            // [groups.items.status] / [groups.items.env] - binds to the most recent item
            if (item is { } cur)
            {
                if (name == "groups.items.status") map[(cur.g, cur.n)] = (true, map.GetValueOrDefault((cur.g, cur.n)).env);
                else if (name == "groups.items.env") map[(cur.g, cur.n)] = (map.GetValueOrDefault((cur.g, cur.n)).status, true);
            }
        }
        return map;
    }

    static string? FirstKey(TableSyntaxBase table, string key)
    {
        foreach (var kv in table.Items)
            if (kv.Key?.ToString().Trim() == key && kv.Value is StringValueSyntax s)
                return s.Value;
        return null;
    }
}
