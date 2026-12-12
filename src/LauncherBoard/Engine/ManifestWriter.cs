using System.Globalization;
using System.Text;
using LauncherBoard.Model;
using Tomlyn;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace LauncherBoard.Engine;

/* Thrown when a manifest mutation must not happen (duplicate names, broken source file,
 * product failed re-validation). Carries a language-free Failure; Message is
 * the developer-facing English rendering, adapters render their own text from the code. */
public sealed class ManifestWriteException : Exception
{
    public Failure Failure { get; }
    public ManifestWriteException(Failure failure) : base(failure.Describe()) => Failure = failure;
}

/* The edit payload: null = keep the current value.
 * Scalars (NewDesc "" / NewCwd "" / NewTitle "" / NewMode "") clear the key; NewArgs is
 * the whole final array (empty list = remove the args key); NewEnv is the whole final map
 * (empty map = remove env). NewHosting is the whole final declaration (a spec with every
 * member null writes `hosting = { }` - "declared, all defaults" is a meaningful state),
 * ClearHosting removes the block; the two are exclusive like the env pair. Status
 * setters are exclusive - Port / ClearStatus / StatusProcess / the ProbeName+ProbeCmdline
 * pair, exactly one of them; the pair must be complete or neither. Caller contract - the
 * UI dialog and the CLI both pre-validate; a violation (empty non-null string, incomplete
 * pair, two setters) is a programming error and surfaces as ArgumentException, not a
 * Failure. */
public sealed record ItemPatch(string? NewName = null, string? NewDesc = null,
    string? NewGroup = null, int? Port = null, bool ClearStatus = false,
    string? NewRun = null, IReadOnlyList<string>? NewArgs = null,
    string? NewCwd = null, string? NewTitle = null, string? NewMode = null,
    IReadOnlyDictionary<string, string>? NewEnv = null,
    string? StatusProcess = null, string? StatusProbeName = null, string? StatusCmdline = null,
    HostingSpec? NewHosting = null, bool ClearHosting = false);

/* The one and only launchers.toml write seam:
 * every mutation of the manifest - drag registration today, the item editor tomorrow
 * - goes through this class; nothing else may assemble manifest text.
 *
 * Mechanism (validated by TOML round-trip testing): read the CURRENT on-disk bytes, parse
 * into Tomlyn's lossless syntax tree, edit nodes, render, re-parse-validate the product,
 * then land it atomically (temp file + File.Replace). Handwriting - comments, blank lines,
 * ordering, inline tables - survives byte-for-byte. Write-seam disciplines 1-6 in
 * the TOML round-trip fixtures are law here (trailing-newline backfill, explicit EOL
 * tokens, never emit items = [], ...).
 *
 * Read-before-write: every call parses the file fresh from disk, so an editor saving the
 * manifest concurrently can never be clobbered by a stale buffer, and name conflicts are
 * re-checked against the syntax tree (= disk truth) rather than the caller's snapshot.
 * After a successful write the file mtime changes, so ConfigStore hot reload picks the
 * new content up on its next Get() with zero extra refresh code. */
public static class ManifestWriter
{
    /* Append one item to a group; the group is created at the end of the file when missing.
     * Atomic from the caller's viewpoint: either the item is on disk or nothing changed.
     * Two target shapes: a script file
     * reference, or a typed command line as run + args (manifest-only, no library copy). */
    public static void AppendItem(string path, string group, string name, string? desc, string file) =>
        AppendItem(path, group, name, desc,
            (eol, leadingBlank, trailingBlank) => BuildItemNode(name, desc, file, eol, leadingBlank, trailingBlank));

    public static void AppendItem(string path, string group, string name, string? desc,
        string run, IReadOnlyList<string> args) =>
        AppendItem(path, group, name, desc,
            (eol, leadingBlank, trailingBlank) => BuildRunItemNode(name, desc, run, args, eol, leadingBlank, trailingBlank));

    static void AppendItem(string path, string group, string name, string? desc,
        Func<string, bool, bool, TableArraySyntax> buildItem)
    {
        group = group.Trim();
        name = name.Trim();
        if (group.Length == 0) throw new ManifestWriteException(new Failure(FailureCode.GroupNameEmpty));
        if (name.Length == 0) throw new ManifestWriteException(new Failure(FailureCode.EntryNameEmpty));

        var (text, bom, eol) = ReadSource(path);
        var doc = ParseOrThrow(text, path);

        if (ItemNamesByGroup(doc).TryGetValue(group, out var names) && names.Contains(name))
            throw new ManifestWriteException(new Failure(FailureCode.EntryExists, group, name));

        InsertItemIntoGroup(doc, group, eol, text.Length > 0,
            atEnd => buildItem(eol, atEnd, !atEnd));

        var product = doc.ToString();
        ValidateProduct(product, path, group, name);
        AtomicWrite(path, product, bom);
    }

    /* Edit one item in place: name / desc / group, the
     * full status discriminant family (port / process / name+cmdline - direct whole-value
     * swap), run / args / cwd / title / mode scalars, env in both
     * handwriting forms (inline whole-value replace, sub-table per-key surgery), and the
     * hosting declaration (inline whole-value swap, the block's only legal form). The
     * item's node is edited where it sits - comments on untouched lines survive byte-for-
     * byte (the round-trip acceptance line); a group move relocates the SAME node with its
     * trailing sub-tables, so the entry's own comments ride along. Line-level comments
     * sitting on the edited VALUE itself are rewritten (the line is regenerated); the ui
     * probes pin the boundary. Returns the final (group, name) identity. */
    public static (string Group, string Name) UpdateItem(string path, string group, string name, ItemPatch patch)
    {
        group = group.Trim();
        name = name.Trim();
        if (group.Length == 0) throw new ManifestWriteException(new Failure(FailureCode.GroupNameEmpty));
        if (name.Length == 0) throw new ManifestWriteException(new Failure(FailureCode.EntryNameEmpty));
        PatchPreflight(patch);

        var (text, bom, eol) = ReadSource(path);
        var doc = ParseOrThrow(text, path);
        var found = FindItemTable(doc, group, name)
            ?? throw new ManifestWriteException(new Failure(FailureCode.ItemNotFound, group, name));
        var table = found.Table;

        var newName = patch.NewName?.Trim();
        if (newName is { Length: 0 }) throw new ManifestWriteException(new Failure(FailureCode.EntryNameEmpty));
        var newGroup = patch.NewGroup?.Trim();
        if (newGroup is { Length: 0 }) throw new ManifestWriteException(new Failure(FailureCode.GroupNameEmpty));
        var finalGroup = newGroup ?? group;
        var finalName = newName ?? name;

        // Rename / move collision: the destination must not already hold the final name.
        // Excludes the identity being edited itself (editing without rename is a no-op here).
        if (finalGroup != group || finalName != name)
        {
            if (ItemNamesByGroup(doc).TryGetValue(finalGroup, out var taken) && taken.Contains(finalName))
                throw new ManifestWriteException(new Failure(FailureCode.EntryExists, finalGroup, finalName));
        }

        var fileBacked = IndexOfKey(table, "file") >= 0;
        if (patch.NewRun is not null && fileBacked)
            throw new ManifestWriteException(new Failure(FailureCode.RunNotEditable, group, name));
        if (patch.NewArgs is not null && fileBacked)
            throw new ManifestWriteException(new Failure(FailureCode.ArgsNotEditable, group, name));
        if (patch.NewMode is { } m && m.Length > 0 && m != "console")
            throw new ManifestWriteException(new Failure(FailureCode.ModeValueInvalid, group, name, Detail: m));

        ApplyName(table, newName);
        ApplyDesc(table, patch.NewDesc, eol);
        ApplyScalar(table, "run", patch.NewRun, eol, literal: false);
        ApplyArgs(table, patch.NewArgs, eol);
        ApplyScalar(table, "cwd", patch.NewCwd, eol, literal: true);
        ApplyEnv(doc, found.Index, table, patch.NewEnv, eol);
        ApplyScalar(table, "title", patch.NewTitle, eol, literal: false);
        ApplyScalar(table, "mode", patch.NewMode, eol, literal: false);
        ApplyStatus(doc, found.Index, table, patch, eol, group, name);
        ApplyHosting(doc, found.Index, table, patch, eol, group, name);

        if (newGroup is not null && newGroup != group)
            MoveItemWithSubTables(doc, found.Index, newGroup, finalName, eol, text.Length > 0);

        var product = doc.ToString();
        ValidateProduct(product, path, finalGroup, finalName);
        AtomicWrite(path, product, bom);
        return (finalGroup, finalName);
    }

    /* Caller-contract violations (see ItemPatch) are programming errors, not refusals. */
    static void PatchPreflight(ItemPatch patch)
    {
        var setters = (patch.Port is not null ? 1 : 0) + (patch.ClearStatus ? 1 : 0)
            + (patch.StatusProcess is not null ? 1 : 0)
            + (patch.StatusProbeName is not null || patch.StatusCmdline is not null ? 1 : 0);
        if (setters > 1)
            throw new ArgumentException("ItemPatch: Port, ClearStatus, StatusProcess and ProbeName+ProbeCmdline are mutually exclusive");
        if ((patch.StatusProbeName is not null) != (patch.StatusCmdline is not null))
            throw new ArgumentException("ItemPatch: StatusProbeName and StatusCmdline travel together");
        if (patch.NewRun is { Length: 0 } || patch.StatusProcess is { Length: 0 }
            || patch.StatusProbeName is { Length: 0 } || patch.StatusCmdline is { Length: 0 })
            throw new ArgumentException("ItemPatch: run / status strings must be non-empty when set");
        if (patch.NewEnv is { } env && env.Any(kv => kv.Key.Trim().Length == 0))
            throw new ArgumentException("ItemPatch: env keys must be non-empty");
        if (patch.NewHosting is not null && patch.ClearHosting)
            throw new ArgumentException("ItemPatch: NewHosting and ClearHosting are mutually exclusive");
    }

    /* Remove one item. The group itself stays: an empty [[groups]] is
     * legal house shape (the sample manifest ships one). Trailing sub-tables of the item
     * ([groups.items.status] / [groups.items.env]) go with it - they bind to the most
     * recent [[groups.items]] header, so leaving them behind would silently re-attach
     * them to the next entry. Removal walks BACK to front: each RemoveTableAt merges the
     * removed line's trailing into its predecessor, and the sub-table's header indent
     * lives on the item's last line - removing the item first would strand it. */
    public static void RemoveItem(string path, string group, string name)
    {
        group = group.Trim();
        name = name.Trim();
        if (group.Length == 0) throw new ManifestWriteException(new Failure(FailureCode.GroupNameEmpty));
        if (name.Length == 0) throw new ManifestWriteException(new Failure(FailureCode.EntryNameEmpty));

        var (text, bom, _) = ReadSource(path);
        var doc = ParseOrThrow(text, path);
        var found = FindItemTable(doc, group, name)
            ?? throw new ManifestWriteException(new Failure(FailureCode.ItemNotFound, group, name));
        var subs = SubTableIndexesAfter(doc, found.Index);
        for (var i = subs.Count - 1; i >= 0; i--) RemoveTableAt(doc, subs[i]);
        RemoveTableAt(doc, found.Index);

        var product = doc.ToString();
        var re = ParseOrThrow(product, path);
        if (ItemNamesByGroup(re).TryGetValue(group, out var names) && names.Contains(name))
            throw new ManifestWriteException(new Failure(FailureCode.ManifestSelfCheckFailed, group, name));
        AtomicWrite(path, product, bom);
    }

    // ---- locating an item's node (binding semantics = ItemNamesByGroup) ----

    static (TableArraySyntax Table, int Index)? FindItemTable(DocumentSyntax doc, string group, string name)
    {
        string? current = null;
        for (var i = 0; i < doc.Tables.ChildrenCount; i++)
        {
            if (doc.Tables.GetChild(i) is not TableArraySyntax arr) continue; // [settings] etc. don't change binding
            var n = arr.Name?.ToString().Trim();
            if (n == "groups") current = FirstKeyValue(arr, "name") ?? "\0nameless";
            else if (n == "groups.items" && current == group && FirstKeyValue(arr, "name") == name)
                return (arr, i);
        }
        return null;
    }

    /* Indexes of the item's trailing sub-tables ([groups.items.status] / [groups.items.env],
     * hand-editable shapes the reader accepts) - they bind to the most recent
     * [[groups.items]] header, so they travel and die with their item. */
    static List<int> SubTableIndexesAfter(DocumentSyntax doc, int itemIndex)
    {
        var list = new List<int>();
        for (var i = itemIndex + 1; i < doc.Tables.ChildrenCount; i++)
        {
            if (doc.Tables.GetChild(i) is not TableSyntaxBase t) break;
            var n = t.Name?.ToString().Trim();
            if (n is null || !n.StartsWith("groups.items.", StringComparison.Ordinal)) break;
            list.Add(i);
        }
        return list;
    }

    static int StatusSubTableIndex(DocumentSyntax doc, int itemIndex)
    {
        foreach (var i in SubTableIndexesAfter(doc, itemIndex))
            if (doc.Tables.GetChild(i) is TableSyntaxBase t && t.Name?.ToString().Trim() == "groups.items.status")
                return i;
        return -1;
    }

    static int EnvSubTableIndex(DocumentSyntax doc, int itemIndex)
    {
        foreach (var i in SubTableIndexesAfter(doc, itemIndex))
            if (doc.Tables.GetChild(i) is TableSyntaxBase t && t.Name?.ToString().Trim() == "groups.items.env")
                return i;
        return -1;
    }

    static int HostingSubTableIndex(DocumentSyntax doc, int itemIndex)
    {
        foreach (var i in SubTableIndexesAfter(doc, itemIndex))
            if (doc.Tables.GetChild(i) is TableSyntaxBase t && t.Name?.ToString().Trim() == "groups.items.hosting")
                return i;
        return -1;
    }

    // ---- field edits ----
    //
    /* Trivia conventions (verified against the parser, see the item-editor probes): a
     * WRITER-BUILT table self-indents every line via the key's leading trivia, while a
     * PARSED table flows each line's indent through the PREVIOUS token's trailing trivia
     * (a kv's EOL trailing carries the indent of the line that follows it; blank lines
     * ride in the same trailing run). Edits below must speak both: insertions adopt the
     * local convention, removals merge the removed line's trailing into its predecessor
     * so exactly one line disappears. */

    /* Optional scalar (cwd / title / mode / run): null keeps, "" removes the key, else the
     * value is rewritten in place or inserted at the canonical field slot (sample-manifest
     * order). cwd rides in a literal string (path law - backslashes never escape). The
     * fresh value token inherits the old one's trivia, so a line comment after the value
     * survives the rewrite (the E2 probe's law). */
    static void ApplyScalar(TableSyntaxBase table, string key, string? value, string eol, bool literal)
    {
        if (value is null) return;
        var idx = IndexOfKey(table, key);
        if (value.Length == 0)
        {
            if (idx >= 0) RemoveKvAt(table, idx); // clear
            return;
        }
        if (idx >= 0 && table.Items.GetChild(idx) is KeyValueSyntax kv) { SwapStringValue(kv, value, literal); return; }
        InsertKvInto(table, CanonicalInsertIndex(table, key) - 1, Kv(key, value, eol, "", literal), "  ", eol);
    }

    /* String-value rewrite that carries the old token's trivia (leading = spacing after
     * '=', trailing = the line comment if any) onto the fresh value, so exactly the value
     * text is regenerated. A non-string old value (hand-broken form) just swaps clean. */
    static void SwapStringValue(KeyValueSyntax kv, string value, bool literal)
    {
        var fresh = StringValue(value, literal);
        if (kv.Value is StringValueSyntax { Token: { } old } && fresh.Token is { } freshToken)
        {
            if (old.LeadingTrivia is { } lead && lead.Count > 0) freshToken.LeadingTrivia = lead;
            if (old.TrailingTrivia is { } trail && trail.Count > 0) freshToken.TrailingTrivia = trail;
        }
        kv.Value = fresh;
    }

    /* args array (new value shape): the whole final list -
     * rewrite swaps the array value in place (element edits keep every other byte), an
     * empty list removes the key, a fresh key lands right behind run (house shape). */
    static void ApplyArgs(TableSyntaxBase table, IReadOnlyList<string>? args, string eol)
    {
        if (args is null) return;
        var idx = IndexOfKey(table, "args");
        if (args.Count == 0)
        {
            if (idx >= 0) RemoveKvAt(table, idx);
            return;
        }
        if (idx >= 0 && table.Items.GetChild(idx) is KeyValueSyntax kv) { kv.Value = ArgsValue(args); return; }
        InsertKvInto(table, CanonicalInsertIndex(table, "args") - 1, ArgsKv(args, eol, indent: null), "  ", eol);
    }

    /* env map in both handwriting forms (edit in place, no
     * refusal, no normalization): the inline form is whole-value replaced; the sub-table
     * form gets per-key surgery (set / add / remove, renames travel as remove+append), so
     * sibling lines and their comments survive byte-for-byte. An empty final map removes
     * the key (or the whole sub-table); a fresh key lands at the canonical field slot. */
    static void ApplyEnv(DocumentSyntax doc, int itemIndex, TableSyntaxBase table,
        IReadOnlyDictionary<string, string>? env, string eol)
    {
        if (env is null) return;
        var idx = IndexOfKey(table, "env");
        if (idx >= 0)
        {
            if (env.Count == 0) { RemoveKvAt(table, idx); return; }
            var kv = (KeyValueSyntax)table.Items.GetChild(idx)!;
            kv.Value = EnvInlineValue(env);
            return;
        }
        var envIdx = EnvSubTableIndex(doc, itemIndex);
        if (envIdx >= 0)
        {
            if (env.Count == 0) { RemoveTableAt(doc, envIdx); return; }
            ApplyEnvSubTable((TableSyntaxBase)doc.Tables.GetChild(envIdx)!, env, eol);
            return;
        }
        if (env.Count == 0) return; // clearing an absent key: already the requested state
        InsertKvInto(table, CanonicalInsertIndex(table, "env") - 1, EnvKv(env, eol), "  ", eol);
    }

    static void ApplyEnvSubTable(TableSyntaxBase envTable, IReadOnlyDictionary<string, string> env, string eol)
    {
        // Removals walk back to front so the indexes stay put; a renamed key is just
        // "old removed, new appended" - sibling lines keep their bytes.
        for (var i = envTable.Items.ChildrenCount - 1; i >= 0; i--)
            if (envTable.Items.GetChild(i) is KeyValueSyntax kv
                && !env.ContainsKey(kv.Key?.ToString().Trim() ?? ""))
                RemoveKvAt(envTable, i);
        foreach (var pair in env)
        {
            var at = IndexOfKey(envTable, pair.Key);
            if (at >= 0)
            {
                var node = (KeyValueSyntax)envTable.Items.GetChild(at)!;
                if (node.Value is StringValueSyntax { Value: { } current } && current == pair.Value) continue; // untouched line keeps every byte
                SwapStringValue(node, pair.Value, literal: !pair.Value.Contains('\''));
            }
            else
                InsertKvInto(envTable, envTable.Items.ChildrenCount - 1, EnvPairKv(pair.Key, pair.Value, eol), "  ", eol);
        }
    }

    /* House field order (sample manifest): the canonical slot for a missing key is after
     * the last known predecessor present, before the first known successor present.
     * Unknown hand-written keys don't participate in the ordering. */
    static readonly string[] FieldOrder =
        { "name", "id", "desc", "file", "run", "args", "cwd", "env", "title", "mode", "status", "embed", "hosting", "enabled" };

    static int CanonicalInsertIndex(TableSyntaxBase table, string key)
    {
        var keyPos = Array.IndexOf(FieldOrder, key);
        var lastBefore = -1;
        var firstAfter = -1;
        for (var i = 0; i < table.Items.ChildrenCount; i++)
        {
            if (table.Items.GetChild(i) is not KeyValueSyntax kv) continue;
            var pos = Array.IndexOf(FieldOrder, kv.Key?.ToString().Trim());
            if (pos < 0) continue;
            if (pos < keyPos) lastBefore = i;
            else if (pos > keyPos && firstAfter < 0) firstAfter = i;
        }
        var slot = firstAfter >= 0 && firstAfter > lastBefore ? firstAfter : lastBefore + 1;
        return Math.Min(slot, table.Items.ChildrenCount);
    }

    /* Swap the kv at idx for a freshly built node: the old key's leading trivia (writer
     * convention indent) and the old EOL token - whose trailing carries the line comment
     * if any and the follower's indent - ride onto the new node, so exactly the value
     * region of the line is regenerated. */
    static void ReplaceKvAt(TableSyntaxBase table, int idx, KeyValueSyntax node)
    {
        if (table.Items.GetChild(idx) is not KeyValueSyntax old) return;
        if (old.Key?.LeadingTrivia is { } lead && lead.Count > 0) node.Key!.LeadingTrivia = lead;
        if (old.EndOfLineToken is { } eol)
        {
            old.EndOfLineToken = null; // detach the token FIRST - the setter refuses an attached node
            node.EndOfLineToken = eol;
        }
        table.Items.RemoveChildAt(idx);
        InsertNodeAt(table.Items, idx, node);
    }

    /* Relocate the item and its trailing sub-tables into `newGroup` as one unit (a
     * sub-table left behind would re-bind to the NEXT entry - silent corruption). The
     * blank lines between item and sub-tables ride on the item's own trailing trivia;
     * each relocated sub-table header only needs its column re-served. */
    static void MoveItemWithSubTables(DocumentSyntax doc, int itemIndex, string newGroup, string finalName,
        string eol, bool fileHasContent)
    {
        var subIdxs = SubTableIndexesAfter(doc, itemIndex);
        var subNodes = subIdxs.Select(i => (TableSyntaxBase)doc.Tables.GetChild(i)!).ToList();
        var item = (TableArraySyntax)doc.Tables.GetChild(itemIndex)!;
        for (var i = subIdxs.Count - 1; i >= 0; i--) RemoveTableAt(doc, subIdxs[i]);
        RemoveTableAt(doc, itemIndex);
        InsertItemIntoGroup(doc, newGroup, eol, fileHasContent, _ => item);
        var landed = FindItemTable(doc, newGroup, finalName);
        if (landed is null) return; // unreachable: ValidateProduct would refuse; defensive
        for (var k = 0; k < subNodes.Count; k++)
        {
            var sub = subNodes[k];
            if ((sub.OpenBracket?.LeadingTrivia?.Count ?? 0) == 0)
                sub.OpenBracket!.LeadingTrivia = Whitespace("  ");
            InsertTableAt(doc, landed.Value.Index + 1 + k, sub);
        }
        // Landed at end-of-file: the last relocated node's trailing (blank runs that once
        // separated it from a former neighbor) would trail past the final newline - strip
        // it so the file ends on the line's own newline, house EOF shape. Mid-document
        // landings keep it: it serves the follower's column there.
        var lastIdx = landed.Value.Index + subNodes.Count;
        if (lastIdx != doc.Tables.ChildrenCount - 1) return;
        var last = doc.Tables.GetChild(doc.Tables.ChildrenCount - 1) as TableSyntaxBase;
        if (last is not null && TableTailEol(last)?.TrailingTrivia is { } lt)
        {
            var text = string.Concat(lt.Select(x => x.Text));
            if (text.Any(c => c != '\r' && c != '\n')) return; // keeps real content (indent) - only blank runs go
            lt.Clear();
        }
    }

    // ---- field edits ----
    //
    /* Trivia conventions (verified against the parser, see the item-editor probes): a
     * WRITER-BUILT table self-indents every line via the key's leading trivia, while a
     * PARSED table flows each line's indent through the PREVIOUS token's trailing trivia
     * (a kv's EOL trailing carries the indent of the line that follows it; blank lines
     * ride in the same trailing run). Edits below must speak both: insertions adopt the
     * local convention, removals merge the removed line's trailing into its predecessor
     * so exactly one line disappears. */

    static void ApplyName(TableArraySyntax table, string? newName)
    {
        if (newName is null) return;
        var nameIdx = IndexOfKey(table, "name");
        if (nameIdx >= 0 && table.Items.GetChild(nameIdx) is KeyValueSyntax kv)
            kv.Value = new StringValueSyntax(newName);
    }

    static void ApplyDesc(TableArraySyntax table, string? newDesc, string eol)
    {
        if (newDesc is null) return; // keep
        var idx = IndexOfKey(table, "desc");
        if (newDesc.Length == 0)
        {
            if (idx >= 0) RemoveKvAt(table, idx); // clear
            return;
        }
        if (idx >= 0 && table.Items.GetChild(idx) is KeyValueSyntax kv) { kv.Value = new StringValueSyntax(newDesc); return; }
        // New desc on an item that had none: house shape puts desc right behind name.
        InsertKvInto(table, IndexOfKey(table, "name"), Kv("desc", newDesc, eol, ""), "  ", eol);
    }

    /* Status is fully editable across the discriminant family (the admission rule
     * was refined): any inline form whose discriminant keys form
     * EXACTLY one family swaps directly to any other in one whole-kv node replace - no
     * clear-and-reconfigure intermediate; inert extra keys riding along (migration-legacy
     * isValid) are editable too and vanish in the house-shape rewrite (save heals). The
     * status sub-table form (author-owned notation) and a semantically ambiguous inline
     * form (spanning families / an incomplete pair - the reader drops such entries) stay
     * refused, never silently clobbered. No status yet + a setter = one is appended
     * (status line goes last, house shape). */
    static void ApplyStatus(DocumentSyntax doc, int itemIndex, TableSyntaxBase table, ItemPatch patch,
        string eol, string group, string name)
    {
        var requested = patch.Port is not null || patch.ClearStatus
            || patch.StatusProcess is not null || patch.StatusProbeName is not null;
        if (!requested) return;
        var idx = IndexOfKey(table, "status");
        if (idx < 0)
        {
            if (StatusSubTableIndex(doc, itemIndex) >= 0)
                throw new ManifestWriteException(new Failure(FailureCode.StatusNotEditable, group, name));
            if (patch.ClearStatus) return; // already the requested state
            InsertKvInto(table, table.Items.ChildrenCount - 1, StatusKvShape(patch, eol), "  ", eol);
            return;
        }
        var inline = (table.Items.GetChild(idx) as KeyValueSyntax)?.Value as InlineTableSyntax;
        if (inline is null || !IsValidInlineStatus(inline))
            throw new ManifestWriteException(new Failure(FailureCode.StatusNotEditable, group, name));
        if (patch.ClearStatus) { RemoveKvAt(table, idx); return; }
        // Whole-kv replace: the fresh node carries the new discriminant in canonical house
        // shape; the old line's key indent and EOL trailing (comment / follower indent) ride
        // over, so exactly the value region of the line is regenerated.
        ReplaceKvAt(table, idx, StatusKvShape(patch, eol));
    }

    /* Hosting declaration edit: whole-value swap of the inline table (the only legal
     * form - the reader refuses the sub-table shape, and so does this seam when a
     * setter is requested against one, never silently clobbering author notation).
     * An existing inline table with unknown keys (reader-dropped handwriting) is
     * editable and heals in the rewrite, same save-heals law as the status extras.
     * Value domains mirror the reader's rules so a bad member is a clean refusal,
     * not a post-write drop caught by the product self-check; after-reference
     * resolution and cycles stay whole-file concerns, covered by that backstop. */
    static void ApplyHosting(DocumentSyntax doc, int itemIndex, TableSyntaxBase table, ItemPatch patch,
        string eol, string group, string name)
    {
        if (patch.NewHosting is null && !patch.ClearHosting) return;
        if (HostingSubTableIndex(doc, itemIndex) >= 0)
            throw new ManifestWriteException(new Failure(FailureCode.HostingSubTableForm, group, name));
        var idx = IndexOfKey(table, "hosting");
        if (patch.ClearHosting)
        {
            if (idx >= 0) RemoveKvAt(table, idx);
            return; // already the requested state
        }
        var spec = patch.NewHosting!;
        if (spec.Mode is { } m && m != "session")
            throw new ManifestWriteException(new Failure(FailureCode.HostingModeInvalid, group, name, Detail: m));
        if (spec.Delay is { } d && d < 0)
            throw new ManifestWriteException(new Failure(FailureCode.HostingDelayInvalid, group, name));
        if (spec.Restart is { } r && (r.Window is { } w && w < 1 || r.Max is { } x && x < 0))
            throw new ManifestWriteException(new Failure(FailureCode.HostingRestartInvalid, group, name));
        if (idx < 0)
        {
            InsertKvInto(table, CanonicalInsertIndex(table, "hosting") - 1, HostingKvShape(spec, eol), "  ", eol);
            return;
        }
        if ((table.Items.GetChild(idx) as KeyValueSyntax)?.Value is not InlineTableSyntax oldInline)
            throw new ManifestWriteException(new Failure(FailureCode.HostingSubTableForm, group, name));
        var fresh = HostingKvShape(spec, eol);
        // Same-line trailing (spacing + the line comment) rides on the inline table's
        // CLOSE BRACE token, not the kv EOL - carry it over so exactly the value region
        // of the line is regenerated (the scalar path swaps it on the value token).
        if (oldInline.CloseBrace?.TrailingTrivia is { Count: > 0 } braceTrailing
            && fresh.Value is InlineTableSyntax freshInline && freshInline.CloseBrace is { } freshBrace)
            freshBrace.TrailingTrivia = braceTrailing;
        ReplaceKvAt(table, idx, fresh);
    }

    /* `hosting = { mode = "session", after = ["g/a"], delay = 5, restart = { window = 60,
     * max = 3 } }`, built by parsing a one-liner - the parser manufactures every token and
     * space the handwriting has. Unlike the status/args shapes no sentinel swap is needed:
     * mode is domain-checked to "session" before this runs, and after-ids ride basic
     * strings via the deterministic escaper, so the snippet always parses. Members absent
     * from the spec are absent from the line; a fully-default spec writes `hosting = { }`
     * ("declared, all defaults" is a meaningful state). */
    static KeyValueSyntax HostingKvShape(HostingSpec spec, string eol)
    {
        var members = new List<string>();
        if (spec.Mode is { } mode) members.Add("mode = " + BasicStringToken(mode));
        if (spec.After is { } after && after.Count > 0)
            members.Add("after = [" + string.Join(", ", after.Select(BasicStringToken)) + "]");
        if (spec.Delay is { } delay) members.Add("delay = " + NumberToken(delay));
        if (spec.Restart is { } r)
        {
            var inner = new List<string>();
            if (r.Window is { } w) inner.Add("window = " + NumberToken(w));
            if (r.Max is { } x) inner.Add("max = " + NumberToken(x));
            if (inner.Count > 0) members.Add("restart = { " + string.Join(", ", inner) + " }");
        }
        var body = members.Count == 0 ? " " : " " + string.Join(", ", members) + " ";
        var parsed = SyntaxParser.Parse("hosting = {" + body + "}" + eol);
        var kv = (KeyValueSyntax)parsed.KeyValues.GetChild(0)!;
        parsed.KeyValues.RemoveChildAt(0); // detach from the snippet tree before re-parenting
        return kv;
    }

    /* TOML number token, invariant culture; integral values print without a decimal
     * point (the handwriting shape: `delay = 5`, `window = 60`). */
    static string NumberToken(double value) =>
        value == Math.Floor(value) && !double.IsInfinity(value)
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("R", CultureInfo.InvariantCulture);

    /* Admission is the semantic intersection rule - the same classifier the
     * reader's StatusSpec.IsValid consults. Raw syntax keys (extras visible) go through
     * StatusShape.Classify; exactly one complete family => editable. */
    static bool IsValidInlineStatus(InlineTableSyntax inline)
    {
        var keys = new List<string>();
        for (var i = 0; i < inline.Items.ChildrenCount; i++)
            if (inline.Items.GetChild(i) is InlineTableItemSyntax { KeyValue: { } kv })
                keys.Add(kv.Key?.ToString().Trim() ?? "");
        return StatusShape.Classify(keys)
            is StatusFamily.Port or StatusFamily.Process or StatusFamily.NameCmdline;
    }

    /* `status = { ... }` for any family member, built by parsing a one-liner: the parser
     * manufactures every token and space the sample-manifest handwriting has; indent/EOL
     * trivia are the insertion or replace helper's business. Status strings ride in basic
     * strings (the sample's handwriting); sentinel-swap keeps the value 1:1 like ArgsKv. */
    static KeyValueSyntax StatusKvShape(ItemPatch patch, string eol)
    {
        string Snippet(IReadOnlyList<string> values)
        {
            string Sentinel()
            {
                var s = "@launcher-status-@";
                while (values.Any(v => v.Contains(s, StringComparison.Ordinal))) s += "@";
                return s;
            }
            if (patch.Port is { } port)
                return $"status = {{ port = {port.ToString(CultureInfo.InvariantCulture)} }}";
            if (patch.StatusProcess is { } process)
                return $"status = {{ process = '{Sentinel()}' }}";
            return $"status = {{ name = '{Sentinel()}', cmdline = '{Sentinel()}' }}";
        }
        var values = patch.StatusProcess is { } p ? new[] { p }
            : patch.StatusProbeName is { } n ? new[] { n, patch.StatusCmdline! } : Array.Empty<string>();
        // Bare snippet (no EOL): the replace path lands at EOF too, where a baked newline
        // would add a trailing line; the insert path gets its EOL from InsertKvInto.
        var parsed = SyntaxParser.Parse(Snippet(values));
        var kv = (KeyValueSyntax)parsed.KeyValues.GetChild(0)!;
        parsed.KeyValues.RemoveChildAt(0); // detach from the snippet tree before re-parenting
        var inline = (InlineTableSyntax)kv.Value!;
        for (var i = 0; i < values.Length; i++)
            ((InlineTableItemSyntax)inline.Items.GetChild(i)!).KeyValue!.Value = StringValue(values[i], literal: false);
        // The space before the closing brace rides on the LAST value token's trailing
        // trivia (inline-table parsing puts it there) - the sentinel swap would drop it,
        // so re-serve the canonical spacing explicitly.
        if (values.Length > 0
            && inline.Items.GetChild(inline.Items.ChildrenCount - 1) is InlineTableItemSyntax { KeyValue: { Value: StringValueSyntax { Token: { } last } } })
            last.TrailingTrivia = Whitespace(" ");
        return kv;
    }

    /* Insert a kv right after index afterIdx. The inserted node adopts the local trivia
     * convention (parsed flow vs writer self-indent); in the parsed convention the slot's
     * indent now serves the new line, which passes the indent on through its own EOL
     * trailing so the follower keeps its column. */
    static void InsertKvInto(TableSyntaxBase table, int afterIdx, KeyValueSyntax node, string indent, string eol)
    {
        var count = table.Items.ChildrenCount;
        var next = afterIdx + 1 < count && afterIdx + 1 >= 0
            ? table.Items.GetChild(afterIdx + 1) as KeyValueSyntax
            : null;

        if (next is not null && (next.Key?.LeadingTrivia?.Count ?? 0) == 0)
        {
            // Parsed table, mid-list: inherit the slot's flowing indent, re-serve the follower.
            node.EndOfLineToken = NewLine(eol);
            node.EndOfLineToken!.TrailingTrivia = Whitespace(indent);
        }
        else if (next is not null)
        {
            // Writer-built table: every line self-indents.
            node.Key!.LeadingTrivia = Whitespace(indent);
            node.EndOfLineToken = NewLine(eol);
        }
        else if (count > 0 && table.Items.GetChild(count - 1) is KeyValueSyntax { EndOfLineToken: null } lastKv)
        {
            // Append at the end of a table whose last line has no newline (EOF): backfill
            // the break, self-indent the new line - nothing follows to hand an indent to.
            lastKv.EndOfLineToken = NewLine(eol);
            node.Key!.LeadingTrivia = Whitespace(indent);
            node.EndOfLineToken = NewLine(eol);
        }
        else if (count > 0)
        {
            // Append at the end of a parsed table: the last kv's EOL trailing carries the
            // blank lines / indent that preceded whatever followed the table - split it so
            // the new line lands right after the last kv and the follower keeps its column.
            var tailKv = (KeyValueSyntax)table.Items.GetChild(count - 1)!;
            var tail = TrailingText(tailKv);
            if (tail.Length > 0 && !EndsWithNewline(tail))
            {
                // Follower was indented: the indent serves the new line now, and the whole
                // original tail rides on the new line's EOL for the follower.
                tailKv.EndOfLineToken!.TrailingTrivia = Whitespace(indent);
                node.EndOfLineToken = NewLine(eol);
                node.EndOfLineToken!.TrailingTrivia = Whitespace(tail);
            }
            else
            {
                // Follower (or EOF) is unindented: keep the tail, append the indent for the
                // new line; the follower state is untouched.
                tailKv.EndOfLineToken!.TrailingTrivia = Whitespace(tail + indent);
                node.EndOfLineToken = NewLine(eol);
            }
        }
        else
        {
            // Empty table (name kv missing - the reader would have dropped it): self-indent.
            node.Key!.LeadingTrivia = Whitespace(indent);
            node.EndOfLineToken = NewLine(eol);
        }
        InsertNodeAt(table.Items, afterIdx + 1, node);
    }

    /* Remove the kv at idx, merging its EOL trailing (blank lines / the follower's indent)
     * into its predecessor so exactly one line disappears: no lost blank line, no follower
     * de-indent. Removing the FIRST kv hands the trailing to the table header's EOL (the
     * line that precedes the removed one there). */
    static void RemoveKvAt(TableSyntaxBase table, int idx)
    {
        var removed = table.Items.GetChild(idx) as KeyValueSyntax;
        var removedTail = removed is null ? "" : TrailingText(removed);
        table.Items.RemoveChildAt(idx);
        if (removedTail.Length == 0) return;
        if (idx == 0)
        {
            if (table.EndOfLineToken is not null)
                table.EndOfLineToken.TrailingTrivia = Whitespace(removedTail);
            return;
        }
        if (table.Items.GetChild(idx - 1) is not KeyValueSyntax prev) return;
        if (prev.EndOfLineToken is null) return; // EOF-adjacent oddity: nothing flows anyway
        var prevTail = TrailingText(prev);
        prev.EndOfLineToken.TrailingTrivia = Whitespace(prevTail.TrimEnd(' ', '\t') + removedTail);
    }

    static string TrailingText(KeyValueSyntax kv) =>
        kv.EndOfLineToken?.TrailingTrivia is { } tt ? string.Concat(tt.Select(x => x.Text)) : "";

    static bool EndsWithNewline(string s) => s.EndsWith('\r') || s.EndsWith('\n');

    static int IndexOfKey(TableSyntaxBase table, string key)
    {
        for (var i = 0; i < table.Items.ChildrenCount; i++)
            if (table.Items.GetChild(i) is KeyValueSyntax kv && kv.Key?.ToString().Trim() == key)
                return i;
        return -1;
    }

    // ---- identity heal ----

    /* Mint-on-load self-heal, driven by the live consumer seams' ConfigStore (healIds:
     * true): every [[groups.items]] table gets a persisted uuid (missing = mint,
     * duplicate = re-mint the later occurrence) and legacy 组名/条目名 after-refs rewrite
     * to their uuids. Comment-preserving node surgery, atomic landing; returns whether
     * the disk bytes changed. Reads the file fresh (read-before-write), so two
     * concurrent healers converge on the same file truth instead of fighting. */
    public static bool HealIds(string path)
    {
        var (text, bom, eol) = ReadSource(path);
        if (text.Length == 0) return false; // missing/empty manifest: nothing to heal
        var doc = ParseOrThrow(text, path);

        var changed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in doc.Tables)
        {
            if (t is not TableArraySyntax arr || arr.Name?.ToString().Trim() != "groups.items") continue;
            if (IndexOfKey(arr, "name") < 0) continue; // nameless table: reader drops it, no identity to carry
            var idIdx = IndexOfKey(arr, "id");
            var current = idIdx >= 0 && arr.Items.GetChild(idIdx) is KeyValueSyntax { Value: StringValueSyntax { Value: { Length: > 0 } } v }
                ? v.Value : null;
            if (current is not null && seen.Add(current)) continue; // first occurrence stays
            var mint = Guid.NewGuid().ToString("D");
            if (idIdx >= 0 && arr.Items.GetChild(idIdx) is KeyValueSyntax kv) SwapStringValue(kv, mint, literal: false);
            else InsertKvInto(arr, IndexOfKey(arr, "name"), Kv("id", mint, eol, ""), "  ", eol);
            seen.Add(mint);
            changed = true;
        }

        if (changed)
        {
            // Legacy after-refs ride to uuids in the same landing: alias -> uuid over the
            // healed tree, then the hosting inline tables' after arrays swap element-wise.
            var aliasMap = new Dictionary<string, string>(StringComparer.Ordinal);
            string? group = null;
            foreach (var t in doc.Tables)
            {
                if (t is not TableSyntaxBase table) continue;
                if (table is TableArraySyntax arr)
                {
                    var header = arr.Name?.ToString().Trim();
                    if (header == "groups") group = FirstKeyValue(arr, "name");
                    else if (header == "groups.items")
                    {
                        var n = FirstKeyValue(arr, "name");
                        var idv = FirstKeyValue(arr, "id");
                        if (group is { } g && n is { } && idv is { } i) aliasMap[g + "/" + n] = i;
                    }
                    else group = null;
                }
            }
            foreach (var t in doc.Tables)
            {
                if (t is not TableArraySyntax arr || arr.Name?.ToString().Trim() != "groups.items") continue;
                var hIdx = IndexOfKey(arr, "hosting");
                if (hIdx < 0 || (arr.Items.GetChild(hIdx) as KeyValueSyntax)?.Value is not InlineTableSyntax inline) continue;
                foreach (var item in inline.Items)
                {
                    if (item is not InlineTableItemSyntax { KeyValue: { Key: { } keyNode, Value: ArraySyntax refs } }
                        || keyNode.ToString().Trim() != "after") continue;
                    foreach (var el in refs.Items)
                    {
                        if (el is not ArrayItemSyntax { Value: StringValueSyntax { Token: { } oldTok, Value: { } dep } }
                            || !aliasMap.TryGetValue(dep, out var mapped) || mapped == dep) continue;
                        var fresh = StringValue(mapped, literal: false);
                        if (fresh.Token is { } freshTok)
                        {
                            if (oldTok.LeadingTrivia is { } lead && lead.Count > 0) freshTok.LeadingTrivia = lead;
                            if (oldTok.TrailingTrivia is { } trail && trail.Count > 0) freshTok.TrailingTrivia = trail;
                        }
                        el.Value = fresh;
                        changed = true;
                    }
                }
            }
        }

        var product = doc.ToString();
        if (!changed || product == text) return false;
        ParseOrThrow(product, path); // syntax safety net: refuse the heal over broken bytes
        AtomicWrite(path, product, bom);
        return true;
    }

    /* Whether every [[groups.items]] table already carries a distinct non-blank uuid -
     * the gate board startup uses before migrating the sidecar stores (a rekey against
     * in-memory-only mints would persist transient keys). */
    public static bool IdsComplete(string path)
    {
        try
        {
            var (text, _, _) = ReadSource(path);
            if (text.Length == 0) return false;
            var doc = ParseOrThrow(text, path);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in doc.Tables)
            {
                if (t is not TableArraySyntax arr || arr.Name?.ToString().Trim() != "groups.items") continue;
                if (FirstKeyValue(arr, "name") is null) continue; // nameless table: reader drops it
                var idv = FirstKeyValue(arr, "id");
                if (idv is null || !seen.Add(idv)) return false;
            }
            return true;
        }
        catch { return false; } // unparseable manifest: incomplete, never a license to rekey
    }

    // ---- reading the current on-disk truth ----

    /* Fresh read on every call (read-before-write). A missing file is the "first entry ever"
     * case: start from empty text and land a fresh manifest (house default: CRLF, no BOM). */
    static (string Text, bool Bom, string Eol) ReadSource(string path)
    {
        if (!File.Exists(path)) return ("", false, "\r\n");
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        // Manifests are UTF-8 by construction (migration writer, this seam, notepad default);
        // a non-UTF-8 file falls through to ConfigStore's parse-failure semantics, not here.
        var text = new UTF8Encoding(false).GetString(bom ? bytes[3..] : bytes);
        var eol = text.Contains("\r\n") ? "\r\n" : "\n";
        return (text, bom, eol);
    }

    static DocumentSyntax ParseOrThrow(string text, string path)
    {
        var doc = SyntaxParser.Parse(text);
        if (doc.HasErrors)
            throw new ManifestWriteException(new Failure(FailureCode.ManifestUnparseable,
                Detail: doc.Diagnostics.FirstOrDefault()?.Message ?? path));
        return doc;
    }

    /* Group-name -> item-name set, following TOML binding semantics: a [[groups.items]]
     * table belongs to the most recent [[groups]] header regardless of interleaved simple
     * tables. Nameless group headers get a sentinel so their items can never collide with
     * a real group (the reader drops such groups entirely). */
    static Dictionary<string, HashSet<string>> ItemNamesByGroup(DocumentSyntax doc)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        string? current = null;
        foreach (var t in doc.Tables)
        {
            if (t is not TableArraySyntax arr) continue; // [settings] etc. don't change binding
            var name = arr.Name?.ToString().Trim();
            if (name == "groups") current = FirstKeyValue(arr, "name") ?? "\0nameless";
            else if (name == "groups.items" && current is { } g && FirstKeyValue(arr, "name") is { } item)
            {
                if (!map.TryGetValue(g, out var set)) map[g] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(item);
            }
        }
        return map;
    }

    readonly record struct GroupRun(string Name, int HeaderIndex, int ItemCount);

    /* [[groups]] runs in file order. ItemCount counts the *consecutive* [[groups.items]]
     * run right after the header - that is enough to find a safe insertion slot (binding
     * only needs "after our header, before the next [[groups]] header"). */
    static List<GroupRun> GroupRuns(DocumentSyntax doc)
    {
        var runs = new List<GroupRun>();
        GroupRun? current = null;
        for (var i = 0; i < doc.Tables.ChildrenCount; i++)
        {
            if (doc.Tables.GetChild(i) is not TableArraySyntax arr) continue;
            switch (arr.Name?.ToString().Trim())
            {
                case "groups":
                    if (current is { } done) runs.Add(done);
                    current = new GroupRun(FirstKeyValue(arr, "name") ?? "\0nameless", i, 0);
                    break;
                case "groups.items" when current is { } cur && i == cur.HeaderIndex + cur.ItemCount + 1:
                    current = cur with { ItemCount = cur.ItemCount + 1 };
                    break;
            }
        }
        if (current is { } last) runs.Add(last);
        return runs;
    }

    static string? FirstKeyValue(TableSyntaxBase table, string key)
    {
        foreach (var kv in table.Items)
            if (kv.Key?.ToString().Trim() == key && kv.Value is StringValueSyntax s)
                return s.Value;
        return null;
    }

    // ---- node construction (disciplines 1/2/6) ----

    static TableArraySyntax BuildGroupNode(string group, string eol, bool leadingBlank)
    {
        var g = new TableArraySyntax("groups") { EndOfLineToken = NewLine(eol) };
        if (leadingBlank) g.OpenBracket!.LeadingTrivia = BlankLine(eol);
        g.Items.Add(Kv("name", group, eol, indent: ""));
        return g;
    }

    /* Generated shape mirrors launchers.sample.toml handwriting: blank line before the
     * header (only when we manufacture it - see AppendItem), two-space indent for the
     * nested item table and its key-values. Target keys differ per append shape: a file
     * reference, or run + args. */
    static TableArraySyntax BuildItemNode(string name, string? desc, string file, string eol,
        bool leadingBlank, bool trailingBlank) =>
        ItemTable(name, desc, eol, leadingBlank, trailingBlank, Kv("file", file, eol, "  ", literal: true));

    /* run/args shape: `run = "prog"` basic string, `args = ['a', 'b']` literal-string
     * array - the sample manifest's handwriting. An empty args list omits the key (a
     * run-only entry is legal; StartLine reads Args ?? []). */
    static TableArraySyntax BuildRunItemNode(string name, string? desc, string run,
        IReadOnlyList<string> args, string eol, bool leadingBlank, bool trailingBlank) =>
        ItemTable(name, desc, eol, leadingBlank, trailingBlank,
            Kv("run", run, eol, "  "), args.Count > 0 ? ArgsKv(args, eol) : null);

    static TableArraySyntax ItemTable(string name, string? desc, string eol,
        bool leadingBlank, bool trailingBlank, params KeyValueSyntax?[] target)
    {
        var t = new TableArraySyntax(new KeySyntax("groups", "items")) { EndOfLineToken = NewLine(eol) };
        t.OpenBracket!.LeadingTrivia = Whitespace(leadingBlank ? eol + "  " : "  ");
        t.Items.Add(Kv("name", name, eol, "  "));
        t.Items.Add(Kv("id", Guid.NewGuid().ToString("D"), eol, "  ")); // identity: minted at birth
        if (!string.IsNullOrWhiteSpace(desc)) t.Items.Add(Kv("desc", desc.Trim(), eol, "  "));
        foreach (var kv in target)
            if (kv is not null) t.Items.Add(kv);
        if (trailingBlank && t.Items.GetChild(t.Items.ChildrenCount - 1) is KeyValueSyntax last)
            last.EndOfLineToken!.TrailingTrivia = BlankLine(eol);
        return t;
    }

    /* `args = ['a', 'b']`, house array shape: literal-string elements (an element holding
     * a single quote falls back to the escaped basic form - same law as file paths in
     * StringValue). Built by parsing a snippet with printable sentinels and swapping in
     * the real element values (the sentinel extends until no element contains it, so the
     * swap is provably 1:1); the parser manufactures every token the handwriting has,
     * same route as StatusKvShape. */
    static KeyValueSyntax ArgsKv(IReadOnlyList<string> args, string eol, string? indent = "  ")
    {
        var parsed = SyntaxParser.Parse("args = " + ArgsSnippetBody(args) + eol);
        var kv = (KeyValueSyntax)parsed.KeyValues.GetChild(0)!;
        parsed.KeyValues.RemoveChildAt(0); // detach from the snippet tree before re-parenting
        SwapArgsValues((ArraySyntax)kv.Value!, args);
        if (indent is { } i) kv.Key!.LeadingTrivia = Whitespace(i);
        return kv;
    }

    /* The bare array value (in-place rewrite): detach the value from its snippet
     * container FIRST (a node with a live parent refuses re-parenting), then swap the
     * element values and hand it to the caller's assignment. */
    static ArraySyntax ArgsValue(IReadOnlyList<string> args)
    {
        var parsed = SyntaxParser.Parse("args = " + ArgsSnippetBody(args) + "\n");
        var kv = (KeyValueSyntax)parsed.KeyValues.GetChild(0)!;
        var value = (ArraySyntax)kv.Value!;
        kv.Value = null;
        parsed.KeyValues.RemoveChildAt(0);
        SwapArgsValues(value, args);
        return value;
    }

    static void SwapArgsValues(ArraySyntax array, IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
            ((ArrayItemSyntax)array.Items.GetChild(i)!).Value = StringValue(args[i], literal: true);
    }

    static string ArgsSnippetBody(IReadOnlyList<string> args)
    {
        string Sentinel(int index)
        {
            var s = $"@launcher-arg-{index}@";
            while (args.Any(a => a.Contains(s, StringComparison.Ordinal))) s += "@";
            return s;
        }
        return "[" + string.Join(", ", args.Select((_, i) => "'" + Sentinel(i) + "'")) + "]";
    }

    /* `env = { K = 'v', ... }` and bare env pairs, house map shapes: bare keys when the
     * name is bare-safe, quoted basic-string keys otherwise (deterministic escape); values
     * ride the args law (literal preferred, escaped basic on a single quote). Values are
     * sentinel-swapped after parse, provably 1:1; the parser manufactures every separator
     * the handwriting has. */
    static KeyValueSyntax EnvKv(IReadOnlyDictionary<string, string> env, string eol)
    {
        var parsed = SyntaxParser.Parse("env = " + EnvSnippetBody(env) + eol);
        var kv = (KeyValueSyntax)parsed.KeyValues.GetChild(0)!;
        parsed.KeyValues.RemoveChildAt(0);
        SwapEnvValues((InlineTableSyntax)kv.Value!, env);
        return kv;
    }

    /* The bare inline-table value (in-place whole-value replace), detached as in ArgsValue. */
    static InlineTableSyntax EnvInlineValue(IReadOnlyDictionary<string, string> env)
    {
        var parsed = SyntaxParser.Parse("env = " + EnvSnippetBody(env) + "\n");
        var kv = (KeyValueSyntax)parsed.KeyValues.GetChild(0)!;
        var value = (InlineTableSyntax)kv.Value!;
        kv.Value = null;
        parsed.KeyValues.RemoveChildAt(0);
        SwapEnvValues(value, env);
        return value;
    }

    /* One `key = value` line for sub-table surgery (fresh node; InsertKvInto serves the
     * indent/EOL trivia per the local convention). */
    static KeyValueSyntax EnvPairKv(string key, string value, string eol)
    {
        var parsed = SyntaxParser.Parse(KeyToken(key) + " = '@launcher-env-@'" + eol);
        var kv = (KeyValueSyntax)parsed.KeyValues.GetChild(0)!;
        parsed.KeyValues.RemoveChildAt(0);
        kv.Value = StringValue(value, literal: !value.Contains('\''));
        return kv;
    }

    static string EnvSnippetBody(IReadOnlyDictionary<string, string> env)
    {
        string Sentinel(int index)
        {
            var s = $"@launcher-env-{index}@";
            while (env.Values.Any(v => v.Contains(s, StringComparison.Ordinal))) s += "@";
            return s;
        }
        return "{ " + string.Join(", ", env.Keys.Select((k, i) => KeyToken(k) + " = '" + Sentinel(i) + "'")) + " }";
    }

    static void SwapEnvValues(InlineTableSyntax inline, IReadOnlyDictionary<string, string> env)
    {
        for (var i = 0; i < inline.Items.ChildrenCount; i++)
            if (inline.Items.GetChild(i) is InlineTableItemSyntax { KeyValue: { } kv })
            {
                kv.Value = StringValue(env.ElementAt(i).Value, literal: !env.ElementAt(i).Value.Contains('\''));
                // Re-serve the canonical space before `}` on the last pair (it rode on the
                // old value token's trailing trivia, which the fresh node drops).
                if (i == inline.Items.ChildrenCount - 1)
                    ((StringValueSyntax)kv.Value!).Token!.TrailingTrivia = Whitespace(" ");
            }
    }

    /* A bare key when the name is [A-Za-z0-9_-]+ (the handwriting look), a quoted
     * basic-string key otherwise - control chars get \u escapes so the snippet always
     * parses; a broken snippet fails loud as ManifestUnparseable, never as silent bytes. */
    static string KeyToken(string key) =>
        key.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-')
            ? key : BasicStringToken(key);

    static string BasicStringToken(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        return sb.Append('"').ToString();
    }

    static KeyValueSyntax Kv(string key, string value, string eol, string indent, bool literal = false)
    {
        var kv = new KeyValueSyntax(key, StringValue(value, literal)) { EndOfLineToken = NewLine(eol) };
        if (indent.Length > 0) kv.Key!.LeadingTrivia = Whitespace(indent);
        return kv;
    }

    /* House law: file paths ride in single-quoted literal strings
     * so backslashes never escape; names/descs use basic double quotes. A value containing
     * a single quote cannot be a literal string - fall back to the escaped basic form. */
    static StringValueSyntax StringValue(string s, bool literal)
    {
        if (literal && !s.Contains('\''))
            return new StringValueSyntax { Value = s, Token = new SyntaxToken(TokenKind.String, "'" + s + "'") };
        return new StringValueSyntax(s); // ctor escapes for the TOML basic-string form
    }

    /* Discipline 1: an appended table header glues onto the last line when the source has
     * no trailing newline - backfill the EOL token on the node preceding the insertion. */
    static void EnsureNewlineBefore(DocumentSyntax doc, int insertAt, string eol)
    {
        if (insertAt == 0 || insertAt > doc.Tables.ChildrenCount) return;
        if (doc.Tables.GetChild(insertAt - 1) is not TableSyntaxBase prev) return;
        var kvCount = prev.Items.ChildrenCount;
        if (kvCount > 0)
        {
            if (prev.Items.GetChild(kvCount - 1) is KeyValueSyntax { EndOfLineToken: null } lastKv)
                lastKv.EndOfLineToken = NewLine(eol);
        }
        else if (prev.EndOfLineToken is null) prev.EndOfLineToken = NewLine(eol);
    }

    /* Land a fully-built item table into `group`: an existing run takes it right after its
     * item run (the slot is always after the group header and before the next [[groups]]
     * header, so TOML's array-of-tables binding - "append to the most recent [[groups]]
     * element" - picks our group); a missing run gets the group created at EOF with the
     * item behind it. Shared by append (fresh node) and edit (the relocated existing node).
     * buildItem receives whether the landing slot is at end-of-file, so a fresh node can
     * manufacture its own leading blank there (mid-document inserts inherit the trailing
     * blank of the node before the slot). */
    static void InsertItemIntoGroup(DocumentSyntax doc, string group, string eol, bool fileHasContent,
        Func<bool, TableArraySyntax> buildItem)
    {
        var runs = GroupRuns(doc);
        var runIdx = runs.FindIndex(r => r.Name == group);
        if (runIdx < 0)
        {
            // Missing group: emit [[groups]] at the end of the document, item right behind it.
            // No leading blank line when the file is empty (nothing to separate from), nor
            // when the predecessor already ends with one (a removed table's leftover blank).
            EnsureNewlineBefore(doc, doc.Tables.ChildrenCount, eol);
            var prevEndsBlank = doc.Tables.ChildrenCount > 0
                && doc.Tables.GetChild(doc.Tables.ChildrenCount - 1) is TableSyntaxBase prevT
                && !EndsInIndent(prevT)
                && LastTrailingText(prevT).EndsWith('\n');
            doc.Tables.Add(BuildGroupNode(group, eol, leadingBlank: fileHasContent && !prevEndsBlank));
            var eofNode = buildItem(true);
            // A relocated parsed node carries no leading trivia (its old predecessor's
            // trailing served its header); behind a fresh header it needs blank + indent.
            if ((eofNode.OpenBracket?.LeadingTrivia?.Count ?? 0) == 0)
                eofNode.OpenBracket!.LeadingTrivia = Whitespace(eol + "  ");
            doc.Tables.Add(eofNode);
        }
        else
        {
            var run = runs[runIdx];
            var insertAt = run.HeaderIndex + 1 + run.ItemCount;
            EnsureNewlineBefore(doc, insertAt, eol);
            var node = buildItem(insertAt >= doc.Tables.ChildrenCount);
            // Mid-document insert: the predecessor's trailing usually serves the new
            // header's indent - only self-indent when it does not.
            if ((node.OpenBracket?.LeadingTrivia?.Count ?? 0) == 0
                && !(insertAt > 0 && doc.Tables.GetChild(insertAt - 1) is TableSyntaxBase prev && EndsInIndent(prev)))
                node.OpenBracket!.LeadingTrivia = Whitespace("  ");
            InsertTableAt(doc, insertAt, node);
        }
    }

    /* Does this table's last line flow an indent to whatever follows? (kv EOL trailing,
     * else the header's own.) */
    static bool EndsInIndent(TableSyntaxBase table)
    {
        var text = LastTrailingText(table);
        return text.Length > 0 && !EndsWithNewline(text);
    }

    /* SyntaxList exposes Add/RemoveChildAt only: insert by popping the tail onto a stack,
     * adding the node, then pushing the tail back. Table lists are tiny - clarity wins. */
    static void InsertNodeAt<T>(SyntaxList<T> list, int index, T node) where T : SyntaxNode
    {
        var tail = new Stack<T>();
        while (list.ChildrenCount > index)
        {
            var last = list.ChildrenCount - 1;
            if (list.GetChild(last) is T popped) tail.Push(popped);
            list.RemoveChildAt(last);
        }
        list.Add(node);
        while (tail.Count > 0) list.Add(tail.Pop());
    }

    static void InsertTableAt(DocumentSyntax doc, int index, TableSyntaxBase node) =>
        InsertNodeAt(doc.Tables, index, node);

    static void RemoveTableAt(DocumentSyntax doc, int index)
    {
        // The indent that served the removed table's header line rides on the previous
        // table's last EOL trailing - trim it so the follower (now adjacent) keeps its column.
        var removed = doc.Tables.GetChild(index) as TableSyntaxBase;
        if (index > 0 && doc.Tables.GetChild(index - 1) is TableSyntaxBase prev)
        {
            TrimTrailingIndent(prev);
            if (index + 1 >= doc.Tables.ChildrenCount)
            {
                // Removed table is the LAST: the predecessor's trailing is all separation
                // FOR the removed header (blank lines + indent) - the EOL token already
                // ends the predecessor's own line, so the trailing dangles at EOF. Drop it.
                var prevEol = TableTailEol(prev);
                prevEol?.TrailingTrivia?.Clear();
            }
        }
        // The removed table's own last line may flow the NEXT table's column (indent after
        // its final newline). That indent must MOVE to the predecessor, or the follower
        // de-indents when the table goes (the phase-1 latent bug the full-field probes pin).
        // The transfer is a cut, not a copy: a relocated node (group move) must not carry
        // the old neighbor's indent to its new home.
        if (removed is not null && index + 1 < doc.Tables.ChildrenCount)
        {
            var tail = LastTrailingText(removed);
            var nl = tail.LastIndexOf('\n');
            var followerIndent = nl >= 0 ? tail[(nl + 1)..] : "";
            if (followerIndent.Length > 0)
            {
                if (index > 0 && doc.Tables.GetChild(index - 1) is TableSyntaxBase prev2)
                {
                    var prevEol = TableTailEol(prev2);
                    if (prevEol is not null)
                        prevEol.TrailingTrivia = Whitespace(LastTrailingText(prev2) + followerIndent);
                }
                var removedEol = TableTailEol(removed);
                if (removedEol is not null && removedEol.TrailingTrivia is { } rt)
                {
                    var newText = LastTrailingText(removed)[..^followerIndent.Length];
                    rt.Clear();
                    if (newText.Length > 0) rt.Add(new SyntaxTrivia(TokenKind.Whitespaces, newText));
                }
            }
        }
        var tailList = new Stack<TableSyntaxBase>();
        while (doc.Tables.ChildrenCount > index + 1)
        {
            var last = doc.Tables.ChildrenCount - 1;
            if (doc.Tables.GetChild(last) is TableSyntaxBase popped) tailList.Push(popped);
            doc.Tables.RemoveChildAt(last);
        }
        doc.Tables.RemoveChildAt(index);
        while (tailList.Count > 0) doc.Tables.Add(tailList.Pop());
    }

    /* The EOL token carrying the table's last line's trailing trivia (kv EOL if any, else
     * the header's). */
    static SyntaxToken? TableTailEol(TableSyntaxBase table) =>
        table.Items.ChildrenCount > 0
        && table.Items.GetChild(table.Items.ChildrenCount - 1) is KeyValueSyntax { EndOfLineToken: { } ke }
            ? ke
            : table.EndOfLineToken;

    /* Strip the final indent run from a table's last EOL trailing (the whitespace that
     * served the NEXT line's column). Newlines and blank lines are kept. */
    static void TrimTrailingIndent(TableSyntaxBase table)
    {
        var eol = table.Items.ChildrenCount > 0
            && table.Items.GetChild(table.Items.ChildrenCount - 1) is KeyValueSyntax { EndOfLineToken: { } ke }
                ? ke
                : table.EndOfLineToken;
        if (eol?.TrailingTrivia is not { } tt) return;
        var text = string.Concat(tt.Select(x => x.Text));
        var trimmed = text.TrimEnd(' ', '\t');
        if (trimmed.Length != text.Length) eol.TrailingTrivia = Whitespace(trimmed);
    }

    /* The trailing text of the table's LAST line's EOL token (kv EOL if any, else the
     * header's) - the whitespace+blanks that flow to whatever follows the table. */
    static string LastTrailingText(TableSyntaxBase table) =>
        table.Items.ChildrenCount > 0
        && table.Items.GetChild(table.Items.ChildrenCount - 1) is KeyValueSyntax { EndOfLineToken: { } ke }
            ? string.Concat(ke.TrailingTrivia is { } tt ? tt.Select(x => x.Text) : [])
            : string.Concat(table.EndOfLineToken?.TrailingTrivia is { } ht ? ht.Select(x => x.Text) : []);

    static SyntaxToken NewLine(string eol) => new(TokenKind.NewLine, eol);

    static List<SyntaxTrivia> Whitespace(string text) => new() { new SyntaxTrivia(TokenKind.Whitespaces, text) };

    static List<SyntaxTrivia> BlankLine(string eol) => Whitespace(eol);

    // ---- validate, then land atomically ----

    /* Never write what does not re-parse, and never accept a silent mis-bind: the product
     * must parse clean, the item must sit in the requested group (the [[groups.items]]
     * binding trap caught at the last line of defense), and the edited entry must survive
     * the reader's own validation (full-fields: scalars and status shapes can express
     * invalid combinations - run/args exclusivity, status 三选一). Failures naming OTHER,
     * pre-broken entries don't block the edit; an error naming ours does. */
    static void ValidateProduct(string product, string path, string group, string name)
    {
        var re = ParseOrThrow(product, path);
        if (!ItemNamesByGroup(re).TryGetValue(group, out var names) || !names.Contains(name))
            throw new ManifestWriteException(new Failure(FailureCode.ManifestSelfCheckFailed, group, name));
        var (_, errors) = ConfigStore.ParseText(product);
        if (errors.Any(e => e.Group == group && e.Name == name))
            throw new ManifestWriteException(new Failure(FailureCode.ManifestSelfCheckFailed, group, name));
    }

    /* Temp file in the same directory + File.Replace = same-volume atomic swap; a fresh
     * manifest (no dest yet) lands with File.Move. BOM state of the source is preserved
     * so the three head bytes of a BOM'd manifest are not silently rewritten. */
    static void AtomicWrite(string path, string content, bool bom)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var tmp = Path.Combine(Path.GetDirectoryName(full)!,
            Path.GetFileName(full) + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            File.WriteAllText(tmp, content, new UTF8Encoding(bom));
            if (File.Exists(full)) File.Replace(tmp, full, null);
            else File.Move(tmp, full);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort litter cleanup */ }
        }
    }
}
