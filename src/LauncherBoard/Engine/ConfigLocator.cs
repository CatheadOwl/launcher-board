using LauncherBoard.Model;
using Tomlyn;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace LauncherBoard.Engine;

/* Per-host config lives in its own home, never in the repo:
 *   1. --config explicit path
 *   2. %USERPROFILE%\.launcher-board\launchers.toml   <- per-host home (--profile gets its own home)
 *   3. beside the exe (portable fallback)
 * No cwd walk-up on purpose - that is exactly how another machine's manifest would pollute
 * this one's panel. Repo assets (launchers.test.toml for --verify) go through ResolveInRepo.
 * One-shot migration: a station holding launchers.yaml without
 * launchers.toml gets converted in place, original kept as launchers.yaml.bak. */
public static class ConfigLocator
{
    public static string HomeDir => HomeDirFor(AppConfig.Profile);

    /* home follows the profile: .launcher-board vs .launcher-board-<profile> -
     * settings/pins/manifest all follow, dev experiments are disposable, release home untouched */
    public static string HomeDirFor(string? profile) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        profile is { } p ? $".launcher-board-{p}" : ".launcher-board");

    public static string Resolve(string? explicitPath, string? profile = null, string fileName = "launchers.toml")
    {
        if (!string.IsNullOrEmpty(explicitPath)) return explicitPath;
        // The headless CLI passes its --profile here: its process never parses global
        // startup args, so without the parameter the manifest would resolve from the
        // default home while settings/scripts already follow the profile home.
        var home = Path.Combine(HomeDirFor(profile ?? AppConfig.Profile), fileName);
        MigrateLegacyYaml(Path.GetDirectoryName(home)!);
        if (File.Exists(home)) return home;
        var beside = Path.Combine(AppContext.BaseDirectory, fileName);
        MigrateLegacyYaml(Path.GetDirectoryName(beside)!);
        if (File.Exists(beside)) return beside;
        return home; // neither exists: return home path so the InfoBar can tell the user where to create it
    }

    /* In-repo test manifest for --verify; walks up from exe/cwd to the repo root */
    public static string ResolveInRepo(string fileName)
    {
        if (!string.IsNullOrEmpty(AppConfig.ConfigPath)) return AppConfig.ConfigPath;
        return WalkUpFind(Environment.CurrentDirectory, fileName)
               ?? WalkUpFind(AppContext.BaseDirectory, fileName)
               ?? Path.Combine(Environment.CurrentDirectory, fileName);
    }

    /* One-shot launchers.yaml -> launchers.toml conversion at a lookup station. Model-level
     * only: comments and formatting are NOT carried over - no .NET YAML library preserves them,
     * which is the very reason the manifest format switched; the original survives as .bak.
     * Silent on failure: a broken yaml stays put and the missing-toml fallback path handles it.
     * Internal for the --verify migration probes. */
    internal static void MigrateLegacyYaml(string dir)
    {
        var yaml = Path.Combine(dir, "launchers.yaml");
        var toml = Path.Combine(dir, "launchers.toml");
        if (!File.Exists(yaml) || File.Exists(toml)) return;
        try
        {
            var cfg = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).Build()
                .Deserialize<BoardConfig>(File.ReadAllText(yaml)) ?? new BoardConfig();
            Directory.CreateDirectory(dir);
            File.WriteAllText(toml, TomlSerializer.Serialize(cfg, Write));
            File.Move(yaml, yaml + ".bak");
            Console.WriteLine($"[launcher-board] manifest migrated {yaml} -> {toml} (original kept as .bak)");
        }
        catch (Exception e) { Console.WriteLine($"[launcher-board] manifest migration skipped {yaml}: {e.Message}"); }
    }

    // Write side of the migration: camelCase keys, [[groups]] expanded form, null members
    // omitted (empty groups carry no items key - TOML 1.0 portability law, validated by
    // TOML round-trip testing), CRLF endings, small inline tables for status.
    static readonly TomlSerializerOptions Write = new()
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = TomlIgnoreCondition.WhenWritingNull,
        TableArrayStyle = TomlTableArrayStyle.Headers,
        InlineTablePolicy = TomlInlineTablePolicy.WhenSmall,
        NewLine = TomlNewLineKind.CrLf,
    };

    static string? WalkUpFind(string start, string fileName, int maxUp = 6)
    {
        var dir = start;
        for (var i = 0; i < maxUp && dir is not null; i++)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }
}
