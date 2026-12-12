using System.ComponentModel;
using LauncherBoard.Engine;
using LauncherBoard.Model;

namespace LauncherBoard.UI;

/* State of the one-step registration dialog: one object the dialog
 * panel binds to and the registrar consumes. Validation is live ("窗内即时报") - every
 * blocking problem (empty name, duplicate entry name in the target group, same-name
 * file already in the script library) surfaces in the dialog and disables the primary
 * button, so nothing is intercepted after landing in the manifest (no post-write
 * rejection semantics). Conflict checks here run on the store snapshot taken when the
 * dialog opened; ManifestWriter re-checks against disk truth at commit time.
 *
 * Edit mode: the same dialog component via ForEdit - the hosting and
 * file-preview sections hide (the file reference is whatever the manifest already says),
 * a port-status field appears, and confirm produces an ItemPatch for the same write seam
 * instead of a Registration. The caller's entryNameTaken func must exclude the entry
 * being edited (its own name is not a conflict). */
public sealed class RegisterDraft : INotifyPropertyChanged
{
    /* Sentinel option that stands for "create a new group"; localized, so it is a
     * property (the dialog's lifetime is shorter than a language switch - restart
     * to apply - so value comparisons below stay consistent within a session). */
    public static string NewGroupSentinel => Strings.T("Register.NewGroup");

    readonly Func<string, string, bool> _entryNameTaken; // (group, name) => store snapshot says taken
    readonly Func<string, bool> _fileExists;             // File.Exists in the app, stubbed in probes

    bool _isManaged;
    string _name;
    string _desc = "";
    string? _selectedGroup;
    string _newGroupName = "";
    string _portText = "";
    string _lineText = "";

    // Edit-mode full fields: the dialog always sends the
    // FINAL state of every visible field (idempotent confirm), hidden rows send null.
    bool _runBacked;
    string _runText = "";
    string _argsText = "";
    string _cwdText = "";
    string _titleText = "";
    string _modeText = "";
    string _envText = "";
    int _statusKindIndex;
    string _statusProcessText = "";
    string _statusProbeNameText = "";
    string _statusCmdlineText = "";

    // Edit-mode hosting declaration: the checkbox IS the declaration toggle (checked +
    // every field empty = `hosting = { }`, "declared, all defaults" - a meaningful
    // state). Mode is not a visible field in this phase (session is the only value) so
    // the current explicit mode rides the final spec untouched.
    bool _hostingDeclared;
    string? _hostingMode;
    string _hostingAfterText = "";
    string _hostingDelayText = "";
    string _hostingWindowText = "";
    string _hostingMaxText = "";
    string? _editId; // the entry being edited's uuid: the self-reference check rides it
    readonly IReadOnlyCollection<FlatItem>? _knownEntries; // store snapshot, for after-reference validation

    public RegisterDraft(string sourcePath, IReadOnlyList<string> existingGroups,
        Func<string, string, bool> entryNameTaken, Func<string, bool> fileExists, string scriptsDir,
        IReadOnlyCollection<FlatItem>? knownEntries = null, string? defaultGroup = null)
    {
        SourcePath = sourcePath;
        ExistingGroups = existingGroups;
        _entryNameTaken = entryNameTaken;
        _fileExists = fileExists;
        ScriptsDir = scriptsDir;
        _knownEntries = knownEntries;
        ManagedAllowed = StartLine.CanHostManaged(sourcePath);
        _isManaged = ManagedAllowed;
        _name = Path.GetFileNameWithoutExtension(sourcePath);
        // defaultGroup = the group view the dialog was opened from (the caller's view
        // state); honored only while it is still among the existing groups - otherwise
        // the first existing group, or the new-group sentinel when none exist.
        _selectedGroup = defaultGroup is { Length: > 0 } && existingGroups.Contains(defaultGroup, StringComparer.Ordinal)
            ? defaultGroup
            : existingGroups.Count > 0 ? existingGroups[0] : NewGroupSentinel;
    }

    /* Edit factory: prefilled from the entry as the store flattened it. Hosting is forced
     * off (no copy semantics in edit), run/args rows appear only on run-shaped entries
     * (a file entry's launch method belongs to the extension routing - RunNotEditable),
     * and the status section is locked when the probe rides in a [groups.items.status]
     * sub-table (the sub-table form stays refused, shown locked
     * instead of refusing after confirm). The lock stays sub-table-only by design:
     * inline forms with inert extra keys are editable (save heals to the
     * house shape) and semantically ambiguous ones never reach the dialog - the reader
     * drops such entries, the seam still refuses them as the TOCTOU backstop. */
    public static RegisterDraft ForEdit(FlatItem item, IReadOnlyList<string> existingGroups,
        Func<string, string, bool> entryNameTaken, IReadOnlyCollection<FlatItem>? knownEntries = null)
    {
        return new RegisterDraft(item.File ?? item.Run ?? "", existingGroups, entryNameTaken, _ => false, "", knownEntries)
        {
            _editId = item.Id,
            IsEditMode = true,
            _isManaged = false,
            _runBacked = item.File is not null,
            _name = item.Name,
            _desc = item.Desc ?? "",
            _selectedGroup = item.Group,
            _runText = item.Run ?? "",
            _argsText = item.Args is null ? "" : string.Join("\n", item.Args),
            _cwdText = item.Cwd ?? "",
            _titleText = item.Title ?? "",
            _modeText = item.Mode ?? "",
            _envText = item.Env is null ? "" : string.Join("\n", item.Env.Select(kv => kv.Key + "=" + kv.Value)),
            _statusKindIndex = item.Status switch
            {
                null => 0,
                { Port: not null } => 1,
                { Process: not null } => 2,
                _ => 3,
            },
            _portText = item.Status?.Port?.ToString() ?? "",
            _statusProcessText = item.Status?.Process ?? "",
            _statusProbeNameText = item.Status?.Name ?? "",
            _statusCmdlineText = item.Status?.Cmdline ?? "",
            _hostingDeclared = item.Hosting is not null,
            _hostingMode = item.Hosting?.Mode,
            // After refs travel as typed (uuid or legacy alias): the dialog shows the
            // alias shorthand where the ref resolves, the raw form otherwise
            _hostingAfterText = item.Hosting?.After is { } after
                ? string.Join("\n", after.Select(r => knownEntries?.FirstOrDefault(e => e.Id == r)?.Alias ?? r))
                : "",
            _hostingDelayText = item.Hosting?.Delay is { } hd ? hd.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
            _hostingWindowText = item.Hosting?.Restart?.Window?.ToString() ?? "",
            _hostingMaxText = item.Hosting?.Restart?.Max?.ToString() ?? "",
            StatusSubTable = item.StatusSubTable,
            StatusEditable = !item.StatusSubTable,
        };
    }

    /* New-line factory: the third mode of the same dialog -
     * a typed Win32 command line becomes a manifest-only run/args entry; no source file,
     * no hosting choice, no library copy. The name may stay empty:
     * the registrar defaults it to the program's file name, and the live preview shows
     * the effective value. */
    public static RegisterDraft ForNewLine(IReadOnlyList<string> existingGroups,
        Func<string, string, bool> entryNameTaken, string? defaultGroup = null)
    {
        return new RegisterDraft("", existingGroups, entryNameTaken, _ => false, "", defaultGroup: defaultGroup)
        {
            IsNewLineMode = true,
            _isManaged = false,
            _name = "",
        };
    }

    public bool IsEditMode { get; private set; }

    public bool IsNewLineMode { get; private set; }

    /* Both file-backed modes (drop registration + edit) show the file sections. */
    public bool IsFileMode => !IsEditMode && !IsNewLineMode;

    /* Edit mode only: the status section accepts a probe while the entry's status form is
     * editable; a [groups.items.status] sub-table shows the section locked (StatusSubTable). */
    public bool StatusEditable { get; private set; } = true;

    public bool StatusSubTable { get; private set; }

    /// Status probe forms, index into <see cref="StatusKindChoices"/> (fixed per session -
    /// restart to apply a language switch, same law as NewGroupSentinel).
    public static string[] StatusKindChoices => new[]
    {
        Strings.T("Register.StatusNone"),
        Strings.T("Register.StatusPort"),
        Strings.T("Register.StatusProcess"),
        Strings.T("Register.StatusNameCmdline"),
    };

    public int StatusKindIndex
    {
        get => _statusKindIndex;
        set { if (_statusKindIndex == value) return; _statusKindIndex = value; FireDerived(); }
    }

    public bool IsPortKind => _statusKindIndex == 1;
    public bool IsProcessKind => _statusKindIndex == 2;
    public bool IsNameCmdlineKind => _statusKindIndex == 3;

    // ---- inputs (fixed for the lifetime of the dialog) ----

    public string SourcePath { get; }
    public IReadOnlyList<string> ExistingGroups { get; }
    public string ScriptsDir { get; }

    /* lnk cannot be hosted in the first cut: radio disabled, in-place forced */
    public bool ManagedAllowed { get; }

    public string SourceFileName => Path.GetFileName(SourcePath);

    public IReadOnlyList<string> GroupChoices =>
        ExistingGroups.Append(NewGroupSentinel).ToList();

    // ---- editable state ----

    public bool IsManaged
    {
        get => _isManaged;
        set { if (_isManaged == value) return; _isManaged = value && ManagedAllowed; FireDerived(); }
    }

    public bool IsInPlace
    {
        get => !IsManaged;
        set => IsManaged = !value;
    }

    public string Name
    {
        get => _name;
        set { if (_name == value) return; _name = value; FireDerived(); }
    }

    public string Desc
    {
        get => _desc;
        set { if (_desc == value) return; _desc = value; }
    }

    public string? SelectedGroup
    {
        get => _selectedGroup;
        set { if (_selectedGroup == value) return; _selectedGroup = value; FireDerived(); }
    }

    public string NewGroupName
    {
        get => _newGroupName;
        set { if (_newGroupName == value) return; _newGroupName = value; FireDerived(); }
    }

    /* Edit mode: empty = no status probe; a non-empty non-number blocks the primary button. */
    public string PortText
    {
        get => _portText;
        set { if (_portText == value) return; _portText = value; FireDerived(); }
    }

    /* New-line mode: the typed command line (Win32 argv rules, see Win32Argv). */
    public string LineText
    {
        get => _lineText;
        set { if (_lineText == value) return; _lineText = value; FireDerived(); }
    }

    // ---- edit-mode full fields (final-state semantics; empty line list / map = key removed) ----

    /* Run-shaped entries only (a file-backed entry hides the rows entirely). */
    public bool RunBacked => _runBacked;

    public string RunText
    {
        get => _runText;
        set { if (_runText == value) return; _runText = value; FireDerived(); }
    }

    public string ArgsText
    {
        get => _argsText;
        set { if (_argsText == value) return; _argsText = value; FireDerived(); }
    }

    public string CwdText
    {
        get => _cwdText;
        set { if (_cwdText == value) return; _cwdText = value; FireDerived(); }
    }

    public string TitleText
    {
        get => _titleText;
        set { if (_titleText == value) return; _titleText = value; FireDerived(); }
    }

    public string ModeText
    {
        get => _modeText;
        set { if (_modeText == value) return; _modeText = value; FireDerived(); }
    }

    public string EnvText
    {
        get => _envText;
        set { if (_envText == value) return; _envText = value; FireDerived(); }
    }

    public string StatusProcessText
    {
        get => _statusProcessText;
        set { if (_statusProcessText == value) return; _statusProcessText = value; FireDerived(); }
    }

    public string StatusProbeNameText
    {
        get => _statusProbeNameText;
        set { if (_statusProbeNameText == value) return; _statusProbeNameText = value; FireDerived(); }
    }

    public string StatusCmdlineText
    {
        get => _statusCmdlineText;
        set { if (_statusCmdlineText == value) return; _statusCmdlineText = value; FireDerived(); }
    }

    // ---- edit-mode hosting declaration (final-state semantics; unchecked = block removed) ----

    /* The declaration toggle itself: checked with every field empty writes
     * `hosting = { }` (declared, all defaults). */
    public bool HostingDeclared
    {
        get => _hostingDeclared;
        set { if (_hostingDeclared == value) return; _hostingDeclared = value; FireDerived(); }
    }

    /* One entry ref (uuid or group/name) per line; blank lines dropped. */
    public string HostingAfterText
    {
        get => _hostingAfterText;
        set { if (_hostingAfterText == value) return; _hostingAfterText = value; FireDerived(); }
    }

    public string HostingDelayText
    {
        get => _hostingDelayText;
        set { if (_hostingDelayText == value) return; _hostingDelayText = value; FireDerived(); }
    }

    public string HostingWindowText
    {
        get => _hostingWindowText;
        set { if (_hostingWindowText == value) return; _hostingWindowText = value; FireDerived(); }
    }

    public string HostingMaxText
    {
        get => _hostingMaxText;
        set { if (_hostingMaxText == value) return; _hostingMaxText = value; FireDerived(); }
    }

    IReadOnlyList<string> AfterLines => HostingAfterText.Split('\n')
        .Select(l => l.Trim().TrimEnd('\r')).Where(l => l.Length > 0).ToList();

    double? ParsedDelay => HostingDelayText.Trim().Length == 0 ? null
        : double.TryParse(HostingDelayText.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    int? ParsedWindow => HostingWindowText.Trim().Length == 0 ? null
        : int.TryParse(HostingWindowText.Trim(), System.Globalization.NumberStyles.Integer,
               System.Globalization.CultureInfo.InvariantCulture, out var w) ? w : null;

    int? ParsedMax => HostingMaxText.Trim().Length == 0 ? null
        : int.TryParse(HostingMaxText.Trim(), System.Globalization.NumberStyles.Integer,
               System.Globalization.CultureInfo.InvariantCulture, out var x) ? x : null;

    /* A declared after-reference must be a well-formed ref the board still carries (uuid
     * or 组名/条目名 alias), and never the entry itself (a self-wait is a one-cycle at
     * read time). KnownEntries is the store snapshot; when absent (probes) the format and
     * self checks still run. */
    string? UnknownAfter
    {
        get
        {
            foreach (var a in AfterLines)
            {
                if (!a.Contains('/') && !Guid.TryParseExact(a, "D", out _)) return a;
                if (IsEditMode && (a == EffectiveGroup + "/" + Name.Trim() || a == _editId)) return a;
                if (_knownEntries is { } known && !known.Any(e => e.Id == a || e.Alias == a)) return a;
            }
            return null;
        }
    }

    public bool HostingAfterInvalid => IsEditMode && HostingDeclared && UnknownAfter is not null;

    public bool HostingDelayInvalid => IsEditMode && HostingDeclared
        && HostingDelayText.Trim().Length > 0 && (ParsedDelay is null || ParsedDelay < 0);

    public bool HostingRestartInvalid => IsEditMode && HostingDeclared
        && ((HostingWindowText.Trim().Length > 0 && (ParsedWindow is null || ParsedWindow < 1))
            || (HostingMaxText.Trim().Length > 0 && (ParsedMax is null || ParsedMax < 0)));

    // ---- derived ----

    public bool IsNewGroup => SelectedGroup == NewGroupSentinel;

    public string EffectiveGroup => (IsNewGroup ? NewGroupName : SelectedGroup ?? "").Trim();

    /* Edit mode: the manifest's file reference is displayed, never rewritten (v1 field cut). */
    public string TargetPath => IsEditMode
        ? SourcePath
        : IsManaged
            ? Path.Combine(ScriptsDir, SourceFileName)
            : SourcePath;

    public int? ParsedPort => PortText.Trim().Length == 0
        ? null
        : int.TryParse(PortText.Trim(), out var p) && p > 0 ? p : null;

    /* Edit mode: the port kind DEMANDS a number - "no probe" is the none kind now. */
    public bool PortInvalid => IsEditMode && IsPortKind && ParsedPort is null;

    /* args textarea: one element per line (trimmed; empty lines dropped). */
    public IReadOnlyList<string> ParsedArgs =>
        ArgsText.Split('\n').Select(l => l.Trim().TrimEnd('\r')).Where(l => l.Length > 0).ToList();

    /* env textarea: one K=V per line (first '=' splits; value kept verbatim); null = a
     * malformed line, a live error that blocks the primary button. */
    public IReadOnlyDictionary<string, string>? ParsedEnv
    {
        get
        {
            var map = new Dictionary<string, string>();
            foreach (var raw in EnvText.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (line.Trim().Length == 0) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) return null;
                var key = line[..eq].Trim();
                if (key.Length == 0) return null;
                map[key] = line[(eq + 1)..];
            }
            return map;
        }
    }

    public bool EnvInvalid => IsEditMode && ParsedEnv is null;

    public bool RunMissing => IsEditMode && !RunBacked && RunText.Trim().Length == 0;

    public bool ModeInvalid => IsEditMode && ModeText.Trim() is { Length: > 0 } m && m != "console";

    public bool ProbePairIncomplete => IsEditMode && IsNameCmdlineKind
        && (StatusProbeNameText.Trim().Length == 0 || StatusCmdlineText.Trim().Length == 0);

    public string FilePreview => $"file = '{TargetPath}'";

    // ---- new-line mode ----

    /* The typed line tokenized under the Win32Argv rules - the same split the registrar
     * will commit, so the preview never lies. */
    public IReadOnlyList<string> Tokens => Win32Argv.Split(LineText.Trim());

    bool LineHasProgram => Tokens.Count > 0 && !string.IsNullOrWhiteSpace(Tokens[0]);

    /* Trimmed form, matching the registrar's own view: leading/trailing breaks are paste
     * cruft it trims away, only INTERIOR breaks are a real single-line violation. */
    bool LineMultiline => LineText.Trim().IndexOfAny(['\r', '\n']) >= 0;

    /* Name may stay empty: the registrar defaults it to the program's file name; the
     * preview shows the effective value so nothing lands unseen. */
    public string EffectiveName =>
        Name.Trim().Length > 0 ? Name.Trim() : LineRegistrar.DefaultEntryName(LineHasProgram ? Tokens : []);

    /* The exact keys the entry will carry (house shapes), or "" while the line is empty. */
    public string LinePreview
    {
        get
        {
            if (!LineHasProgram) return "";
            var run = $"run = \"{Tokens[0]}\"";
            var rest = Tokens.Skip(1).ToList();
            return rest.Count == 0 ? run : run + "\n" + $"args = [{string.Join(", ", rest.Select(SampleArg))}]";
        }
    }

    /* Mirror of the manifest's array rendering (ManifestWriter.ArgsKv): literal strings,
     * escaped basic form when the element holds a single quote. */
    static string SampleArg(string a) => a.Contains('\'')
        ? "\"" + a.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
        : "'" + a + "'";

    /* Non-blocking hint: creating a group whose name already exists merges into it -
     * harmless (the writer appends there), but say so instead of surprising. */
    public string? GroupHint =>
        IsNewGroup && ExistingGroups.Contains(EffectiveGroup, StringComparer.Ordinal) && EffectiveGroup.Length > 0
            ? Strings.T("Register.GroupExistsHint", EffectiveGroup)
            : null;

    public IReadOnlyList<string> Errors
    {
        get
        {
            var errors = new List<string>();
            if (IsNewLineMode)
            {
                // The effective name may come from the line's program (name left empty),
                // so the live duplicate check runs on EffectiveName, not Name.
                if (LineMultiline) errors.Add(Strings.T("Register.ErrLineMultiline"));
                else if (!LineHasProgram) errors.Add(Strings.T("Register.ErrLineEmpty"));
                else if (EffectiveGroup.Length > 0 && _entryNameTaken(EffectiveGroup, EffectiveName))
                    errors.Add(Strings.T("Register.ErrEntryExists", EffectiveGroup, EffectiveName));
            }
            else
            {
                if (Name.Trim().Length == 0) errors.Add(Strings.T("Register.ErrNameEmpty"));
                if (Name.Trim().Length > 0 && EffectiveGroup.Length > 0
                    && _entryNameTaken(EffectiveGroup, Name.Trim()))
                    errors.Add(Strings.T("Register.ErrEntryExists", EffectiveGroup, Name.Trim()));
            }
            if (IsNewGroup && NewGroupName.Trim().Length == 0) errors.Add(Strings.T("Register.ErrNewGroupEmpty"));
            if (IsManaged && LibraryFileConflict)
                errors.Add(Strings.T("Register.ErrLibraryFileExists", SourceFileName));
            if (RunMissing)
                errors.Add(Strings.T("Register.ErrRunRequired"));
            if (PortInvalid)
                errors.Add(Strings.T("Register.ErrPortInvalid"));
            if (EnvInvalid)
                errors.Add(Strings.T("Register.ErrEnvLine"));
            if (ModeInvalid)
                errors.Add(Strings.T("Register.ErrModeValue"));
            if (ProbePairIncomplete)
                errors.Add(Strings.T("Register.ErrProbePair"));
            if (HostingAfterInvalid)
                errors.Add(Strings.T("Register.ErrHostingAfter", UnknownAfter ?? "?"));
            if (HostingDelayInvalid)
                errors.Add(Strings.T("Register.ErrHostingDelay"));
            if (HostingRestartInvalid)
                errors.Add(Strings.T("Register.ErrHostingRestart"));
            return errors;
        }
    }

    /* Same-name library file check excludes the source itself: dragging a file that
     * already lives in the library re-registers it, no self-copy conflict. */
    bool LibraryFileConflict =>
        _fileExists(TargetPath)
        && !string.Equals(Path.GetFullPath(SourcePath), Path.GetFullPath(TargetPath),
               StringComparison.OrdinalIgnoreCase);

    public string ErrorsText => string.Join(";", Errors);
    public bool HasErrors => Errors.Count > 0;
    public bool CanRegister => !HasErrors;

    public Registration ToRegistration() => new(
        SourcePath,
        IsManaged,
        EffectiveGroup,
        Name.Trim(),
        string.IsNullOrWhiteSpace(Desc) ? null : Desc.Trim());

    /* New-line-mode payload: the raw line travels - the
     * registrar owns the tokenization, the preview above is just its mirror. */
    public LineRegistration ToLineRegistration() => new(
        LineText,
        EffectiveGroup,
        EffectiveName,
        string.IsNullOrWhiteSpace(Desc) ? null : Desc.Trim());

    /* Edit-mode payload: the FINAL state of every visible
     * field travels (idempotent confirm rewrites the same values); rows hidden by the
     * entry's shape send null (run/args on a file-backed entry). The status kind maps to
     * exactly one setter family; a locked sub-table status sends nothing at all. The
     * hosting section sends the whole final declaration (checked) or its removal
     * (unchecked); the invisible mode member rides the final spec as prefilled. */
    public ItemPatch ToItemPatch() => new(
        NewName: Name.Trim(),
        NewDesc: Desc.Trim(),
        NewGroup: EffectiveGroup,
        NewRun: RunBacked ? null : RunText.Trim(),
        NewArgs: RunBacked ? null : ParsedArgs,
        NewCwd: CwdText.Trim(),
        NewTitle: TitleText.Trim(),
        NewMode: ModeText.Trim(),
        NewEnv: ParsedEnv ?? new Dictionary<string, string>(),
        Port: StatusEditable && IsPortKind ? ParsedPort : null,
        ClearStatus: StatusEditable && _statusKindIndex == 0,
        StatusProcess: StatusEditable && IsProcessKind ? StatusProcessText.Trim() : null,
        StatusProbeName: StatusEditable && IsNameCmdlineKind ? StatusProbeNameText.Trim() : null,
        StatusCmdline: StatusEditable && IsNameCmdlineKind ? StatusCmdlineText.Trim() : null,
        NewHosting: HostingDeclared ? new HostingSpec
        {
            Mode = _hostingMode,
            // Alias refs resolve to uuids here (aliases are accepted
            // everywhere, the manifest converges to uuids); unknown forms ride as typed -
            // validation has already blocked them, the seam's self-check is the backstop.
            After = AfterLines.Count > 0
                ? AfterLines.Select(l => _knownEntries?.FirstOrDefault(e => e.Alias == l)?.Id ?? l).ToList()
                : null,
            Delay = ParsedDelay,
            Restart = ParsedWindow is null && ParsedMax is null ? null
                : new RestartPolicy { Window = ParsedWindow, Max = ParsedMax },
        } : null,
        ClearHosting: !HostingDeclared);

    // ---- INPC ----

    public event PropertyChangedEventHandler? PropertyChanged;

    /* Everything the panel shows except the text properties themselves derives from the same
     * few fields - one raise covers them all; bindings that didn't change just no-op. */
    void FireDerived()
    {
        foreach (var p in new[] { nameof(IsManaged), nameof(IsInPlace), nameof(IsNewGroup),
                 nameof(EffectiveGroup), nameof(GroupHint), nameof(TargetPath), nameof(FilePreview),
                 nameof(EffectiveName), nameof(LinePreview),
                 nameof(IsPortKind), nameof(IsProcessKind), nameof(IsNameCmdlineKind),
                 nameof(RunBacked), nameof(StatusEditable),
                 nameof(PortInvalid), nameof(EnvInvalid), nameof(RunMissing),
                 nameof(ModeInvalid), nameof(ProbePairIncomplete),
                 nameof(HostingAfterInvalid), nameof(HostingDelayInvalid), nameof(HostingRestartInvalid),
                 nameof(ErrorsText), nameof(HasErrors), nameof(CanRegister) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }
}
