namespace LauncherBoard.Model;

/* Deserialization target for launchers.toml (Tomlyn; camelCase keys bind through the
 * case-insensitive option in ConfigStore). */

public sealed class BoardConfig
{
    public Settings Settings { get; set; } = new();
    public List<Group>? Groups { get; set; }
}

public sealed class Settings
{
    public string? Python { get; set; }
}

public sealed class Group
{
    public string Name { get; set; } = "";
    public List<Item>? Items { get; set; }
}

public sealed class Item
{
    public string Name { get; set; } = "";
    /* Entry identity: a machine-minted uuid, opaque to the user. Users never
     * author it; the reader mints one on load for entries that lack it (self-heal) and
     * re-mints duplicates (copy-paste incidents) - the field on disk is just the
     * persisted form of that law. */
    public string? Id { get; set; }
    public string? Desc { get; set; }
    public string? File { get; set; }
    public string? Run { get; set; }
    public List<string>? Args { get; set; }
    public string? Mode { get; set; }
    public string? Title { get; set; }
    public string? Cwd { get; set; }
    public Dictionary<string, string>? Env { get; set; }
    public StatusSpec? Status { get; set; }
    public bool? Enabled { get; set; }
    public bool? Embed { get; set; }
    public HostingSpec? Hosting { get; set; }
}

/* Startup-hosting declaration: the entry's
 * declared hosting identity. Inline-table-only and strict from day one - key sets and
 * validation live in ConfigStore (HostingAuditPass + ParseText). No health field yet:
 * its semantics (handle event vs probe source selection) belong to the runner, which
 * owns the key's opening. */
public sealed class HostingSpec
{
    public string? Mode { get; set; }         // "session" (phase-1 value; absent = session)
    /* Entry references as typed: a uuid (canonical) or the legacy 组名/条目名 alias.
     * The reader resolves them as a VIEW (graph validation / hosting order), the writers
     * resolve aliases to uuids before landing, and the identity heal rewrites legacy
     * aliases on disk - stored form converges to uuids without a hard cutover. */
    public List<string>? After { get; set; }
    public double? Delay { get; set; }        // seconds before this entry's own start
    public RestartPolicy? Restart { get; set; }
}

/* Crash-restart limiter window: max restarts within a rolling window of seconds;
 * max = 0 is an explicit off. Absent = the runner default (60s / 3). */
public sealed class RestartPolicy
{
    public int? Window { get; set; }
    public int? Max { get; set; }
}

public sealed class StatusSpec
{
    public int? Port { get; set; }
    public string? Process { get; set; }
    public string? Name { get; set; }
    public string? Cmdline { get; set; }

    /* Computed predicate, never manifest data: the yaml->toml migration once serialized
     * it (`isValid = true` leaking into every port entry), which made those entries
     * readable-but-unwritable until the admission rule was refined (see StatusShape). TomlIgnore keeps the
     * serializer's hands off it; unknown keys on read are ignored either way. */
    [Tomlyn.Serialization.TomlIgnore]
    public bool IsValid =>
        StatusShape.Classify(PresentKeys()) is StatusFamily.Port or StatusFamily.Process or StatusFamily.NameCmdline
        && Port is null or > 0
        && (Process is null || !string.IsNullOrWhiteSpace(Process))
        && (Name is null || !string.IsNullOrWhiteSpace(Name))
        && (Cmdline is null || !string.IsNullOrWhiteSpace(Cmdline));

    /* Member presence as discriminant keys; value sanity (port > 0, non-blank strings)
     * is guarded separately in IsValid so combination semantics stay StatusShape's. */
    IEnumerable<string> PresentKeys()
    {
        if (Port is not null) yield return "port";
        if (Process is not null) yield return "process";
        if (Name is not null) yield return "name";
        if (Cmdline is not null) yield return "cmdline";
    }
}

/* 校验通过后的拍平条目。Id = 条目身份正本(机器铸的 uuid,清单缺/重时读侧铸/重铸,
 * 终身不变——改名/移组不触碰它,一切挂靠记账(pins/modes/after/运行态)都骑它);
 * Alias = 组名/条目名,显示与日常寻址别名。 */
public sealed class FlatItem
{
    public required string Id { get; init; }
    public required string Group { get; init; }
    public required string Name { get; init; }
    public string Alias => Group + "/" + Name;
    public string? Desc { get; init; }
    public string? File { get; init; }
    public string? Run { get; init; }
    public IReadOnlyList<string>? Args { get; init; }
    public string? Mode { get; init; }
    public string? Title { get; init; }
    public string? Cwd { get; init; }
    public IReadOnlyDictionary<string, string>? Env { get; init; }
    public StatusSpec? Status { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Embed { get; init; }
    public HostingSpec? Hosting { get; init; }

    /* Handwriting-form flags (read side only): the TOML model
     * cannot see whether status / env were written inline or as a [groups.items.*] sub-table,
     * but the write seam refuses to rewrite the status sub-table form
     * and the editor needs to show it locked instead of refusing after confirm. */
    public bool StatusSubTable { get; init; }
    public bool EnvSubTable { get; init; }
}
