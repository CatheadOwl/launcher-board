using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* Language-free outcome of the item-editor use cases - same shape and
 * discipline as RegistrationResult (ScriptRegistrar): adapters render the Failure in their
 * own language, the core never does. */
public sealed record ItemResult(bool Ok, Failure? Failure)
{
    public static ItemResult Done() => new(true, null);
    public static ItemResult Fail(Failure failure) => new(false, failure);
}

/* Item edit / delete use cases (write-side completeness: the
 * CLI subcommands and the UI row menu ship in the same batch). Both drive the one
 * ManifestWriter write seam; nothing here assembles manifest text.
 *
 * Edit is manifest-only (name / desc / group / port status - the v1 field cut; file stays
 * untouched, so no library interaction). Delete removes the manifest line first and only
 * then purges a managed script copy: a refused/failed write leaves the file untouched,
 * and a failed file delete (locked, gone) leaves the authoritative state consistent -
 * the entry is gone, the orphan file is reported through ScriptDeleteFailed. */
public static class ItemEditor
{
    /* A managed copy lives inside the per-host scripts library (the registrar only ever
     * copies flat into it); in-place entries reference the user's original file and are
     * never auto-deleted. */
    public static bool IsManagedCopy(FlatItem item, string scriptsDir) =>
        item.File is { } f
        && string.Equals(Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(f))!),
               Path.GetFullPath(scriptsDir), StringComparison.OrdinalIgnoreCase);

    public static ItemResult Edit(string manifestPath, string group, string name, ItemPatch patch)
    {
        try
        {
            ManifestWriter.UpdateItem(manifestPath, group, name, patch);
            return ItemResult.Done();
        }
        catch (ManifestWriteException e) { return ItemResult.Fail(e.Failure); }
        catch (Exception e)
        {
            return ItemResult.Fail(new Failure(FailureCode.ManifestWriteFailed, Detail: e.Message));
        }
    }

    public static ItemResult Delete(string manifestPath, FlatItem item, string scriptsDir, bool purgeScript)
    {
        var managed = IsManagedCopy(item, scriptsDir);
        if (purgeScript && !managed)
            return ItemResult.Fail(new Failure(FailureCode.PurgeNotManaged, item.Group, item.Name));

        try { ManifestWriter.RemoveItem(manifestPath, item.Group, item.Name); }
        catch (ManifestWriteException e) { return ItemResult.Fail(e.Failure); }
        catch (Exception e)
        {
            return ItemResult.Fail(new Failure(FailureCode.ManifestWriteFailed, Detail: e.Message));
        }

        if (purgeScript && managed && item.File is { } file)
        {
            try { File.Delete(file); }
            catch (Exception e)
            {
                // The manifest line is already gone (authoritative state); surface the orphan.
                return ItemResult.Fail(new Failure(FailureCode.ScriptDeleteFailed,
                    item.Group, item.Name, Detail: e.Message));
            }
        }
        return ItemResult.Done();
    }
}
