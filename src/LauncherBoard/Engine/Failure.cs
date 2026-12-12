namespace LauncherBoard.Engine;

/* The core speaks codes, not sentences. A Failure is a stable code plus the
 * arguments a renderer needs. Language is an adapter property: the UI renders its own
 * text from the code (UI/FailureText), while CLI / logs / exception messages use the
 * developer-facing English Describe() below (mainstream consensus: exception messages
 * are for programmers). Detail carries foreign text the core does not own - OS or
 * library messages - and adapters must show it as a secondary field, never the headline. */
public enum FailureCode
{
    // ManifestWriter (write seam refusals)
    GroupNameEmpty,
    EntryNameEmpty,
    EntryExists,
    ManifestUnparseable,
    ManifestSelfCheckFailed,

    // ManifestWriter (item edit / remove)
    ItemNotFound,
    StatusNotEditable,
    RunNotEditable,
    ArgsNotEditable,
    ModeValueInvalid,
    PurgeNotManaged,
    ScriptDeleteFailed,

    // ScriptRegistrar (registration commit)
    LibraryFileExists,
    LibraryCopyFailed,
    ManifestWriteFailed,

    // LineRegistrar (one-line registration)
    CommandLineEmpty,
    CommandLineMultiline,

    // ConfigStore (load-time validation report)
    ManifestNotFound,
    ParseFailed,
    GroupMissingName,
    ItemMissingName,
    DuplicateItem,
    ItemMissingTarget,
    ItemAmbiguousTarget,
    ItemStatusInvalid,

    // ConfigStore (hosting declaration)
    HostingSubTableForm,
    HostingUnknownField,
    HostingModeInvalid,
    HostingDelayInvalid,
    HostingRestartInvalid,
    HostingDanglingAfter,
    HostingCycle,
}

public sealed record Failure(FailureCode Code, string? Group = null, string? Name = null, string? Detail = null)
{
    /* Developer-facing English. Foreign Detail text rides in parentheses, never as the lead. */
    public string Describe() => Code switch
    {
        FailureCode.GroupNameEmpty => "group name must not be empty",
        FailureCode.EntryNameEmpty => "entry name must not be empty",
        FailureCode.EntryExists => $"entry '{Group}/{Name}' already exists",
        FailureCode.ManifestUnparseable => $"manifest does not parse, write refused (detail: {Detail})",
        FailureCode.ManifestSelfCheckFailed => $"self-check failed: new entry did not bind to group '{Group}', write refused",

        FailureCode.ItemNotFound => $"entry '{Group}/{Name}' not found",
        FailureCode.StatusNotEditable => $"{Group}/{Name}: status probe is a status sub-table (or an invalid inline form), not editable in this cut",
        FailureCode.RunNotEditable => $"{Group}/{Name}: entry is file-backed, run/args edits do not apply",
        FailureCode.ArgsNotEditable => $"{Group}/{Name}: entry is file-backed, args do not apply (extension routing owns the arguments)",
        FailureCode.ModeValueInvalid => $"{Group}/{Name}: mode must be 'console' (or empty to clear), got '{Detail}'",
        FailureCode.PurgeNotManaged => $"{Group}/{Name}: not a managed copy, script purge refused",
        FailureCode.ScriptDeleteFailed => $"{Group}/{Name}: manifest updated but the script file delete failed (detail: {Detail})",

        FailureCode.LibraryFileExists => $"script library already has a file named '{Name}'",
        FailureCode.LibraryCopyFailed => $"copy into the script library failed (detail: {Detail})",
        FailureCode.ManifestWriteFailed => $"manifest write failed (detail: {Detail})",

        FailureCode.CommandLineEmpty => "the command line is empty, nothing to register",
        FailureCode.CommandLineMultiline => "the command line must be a single line (line breaks are not command-line syntax)",

        FailureCode.ManifestNotFound => $"manifest not found at '{Detail}', keeping the last good snapshot if there is one",
        FailureCode.ParseFailed => $"manifest parse failed, keeping the last good snapshot (detail: {Detail})",
        FailureCode.GroupMissingName => "a group has no name, whole group skipped",
        FailureCode.ItemMissingName => $"{Group}: an entry has no name, skipped",
        FailureCode.DuplicateItem => $"{Group}/{Name}: duplicate entry name in group, later one skipped",
        FailureCode.ItemMissingTarget => $"{Group}/{Name}: neither file nor run is set, skipped",
        FailureCode.ItemAmbiguousTarget => $"{Group}/{Name}: file and run are mutually exclusive, skipped",
        FailureCode.ItemStatusInvalid => $"{Group}/{Name}: invalid status (port / process / name+cmdline - pick one), skipped",

        FailureCode.HostingSubTableForm => $"{Group}/{Name}: hosting must be an inline table (the sub-table form is refused - the write seam's sub-table mover only knows status/env), skipped",
        FailureCode.HostingUnknownField => $"{Group}/{Name}: unknown hosting key(s) '{Detail}', skipped",
        FailureCode.HostingModeInvalid => $"{Group}/{Name}: hosting mode must be 'session' in this phase, got '{Detail}', skipped",
        FailureCode.HostingDelayInvalid => $"{Group}/{Name}: hosting delay must be >= 0 seconds, skipped",
        FailureCode.HostingRestartInvalid => $"{Group}/{Name}: hosting restart policy invalid (window >= 1 second, max >= 0; max 0 = off), skipped",
        FailureCode.HostingDanglingAfter => $"{Group}/{Name}: hosting after references unknown entry '{Detail}', skipped",
        FailureCode.HostingCycle => $"{Group}/{Name}: hosting after-cycle detected ({Detail}), skipped",
        _ => Code.ToString(),
    };
}
