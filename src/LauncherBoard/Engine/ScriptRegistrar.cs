namespace LauncherBoard.Engine;

/* The committed payload of the one-step registration dialog:
 * what the user confirmed, already resolved to final values. */
public sealed record Registration(string SourcePath, bool Managed, string Group, string Name, string? Desc);

/* Language-free outcome: adapters render Failure in their own language -
 * UI/FailureText for the dialog, Failure.Describe() for CLI / logs / probes. */
public sealed record RegistrationResult(bool Ok, Failure? Failure)
{
    public static RegistrationResult Done() => new(true, null);
    public static RegistrationResult Fail(Failure failure) => new(false, failure);
}

/* Registration commit: the atomic flow behind the confirm button -
 * copy into the managed script library, then append the manifest entry through
 * ManifestWriter; if the append refuses (conflict re-checked on disk truth, broken
 * manifest, ...), the copy is rolled back, so cancel and failure both leave zero trace.
 * The home dir is injected: the app passes ConfigLocator.HomeDirFor(AppConfig.Profile),
 * --verify passes a temp dir, so probes never touch the real home. The manifest path is
 * supplied per call (App.Store.Path) because the settings page can hot-swap it at runtime. */
public sealed class ScriptRegistrar
{
    readonly string _homeDir;

    public ScriptRegistrar(string homeDir) => _homeDir = homeDir;

    public string ScriptsDir => Path.Combine(_homeDir, "scripts");

    public string TargetPathFor(string sourcePath) => Path.Combine(ScriptsDir, Path.GetFileName(sourcePath));

    public RegistrationResult Register(string manifestPath, Registration r)
    {
        var file = r.Managed ? TargetPathFor(r.SourcePath) : r.SourcePath;
        string? copied = null;

        if (r.Managed && !SamePath(r.SourcePath, file))
        {
            // A same-name library file is an explicit refusal (its own code), never a clobber
            // and never an IOException text leaking out as the reason.
            if (File.Exists(file))
                return RegistrationResult.Fail(new Failure(FailureCode.LibraryFileExists, Name: Path.GetFileName(file)));
            try
            {
                Directory.CreateDirectory(ScriptsDir);
                File.Copy(r.SourcePath, file, overwrite: false);
                copied = file;
            }
            catch (Exception e)
            {
                // Foreign OS text rides in Detail only
                return RegistrationResult.Fail(new Failure(FailureCode.LibraryCopyFailed, Detail: e.Message));
            }
        }

        try
        {
            ManifestWriter.AppendItem(manifestPath, r.Group, r.Name, r.Desc, file);
        }
        catch (ManifestWriteException e)
        {
            Rollback(copied);
            return RegistrationResult.Fail(e.Failure);
        }
        catch (Exception e)
        {
            Rollback(copied);
            return RegistrationResult.Fail(new Failure(FailureCode.ManifestWriteFailed, Detail: e.Message));
        }
        return RegistrationResult.Done();
    }

    static void Rollback(string? copied)
    {
        if (copied is null) return;
        try { File.Delete(copied); } catch { /* rollback best effort - zero trace is the goal */ }
    }

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
