namespace LauncherBoard.Engine;

/* The payload of the one-line registration mode: a typed
 * command line plus the dialog fields, already resolved to final values. */
public sealed record LineRegistration(string Line, string Group, string Name, string? Desc);

/* One-line registration commit:
 * a typed command line tokenizes under the Win32Argv rules (oracle-diffed) into run + args
 * and lands as a manifest-only entry. A typed line has no source file, so the managed
 * script library is not involved - the generated-wrapper-file shape was rejected
 * (a "generated file" species whose args live outside the editor's reach, while
 * run/args entries are already first-class citizens of the manifest). Registration
 * semantics live here, never in the UI or CLI adapters; the atomic guarantee
 * matches ScriptRegistrar: either the entry is on disk or nothing changed (the write
 * seam's own atomicity - there is no library copy to roll back). The line is trimmed
 * before splitting so the oracle's empty-argv[0]-on-leading-whitespace quirk never
 * surfaces as a surprise; a line that still yields no program ("""" alone, whitespace)
 * refuses with CommandLineEmpty instead of landing a broken entry. */
public static class LineRegistrar
{
    /* Entry-name default (CLI --name omission / dialog placeholder): the program's file
     * name without extension - `ssh` stays ssh, `C:\tools\rg.exe` becomes rg. Falls back
     * to the raw token when the file-name part is empty (a drive/root path). */
    public static string DefaultEntryName(IReadOnlyList<string> tokens)
    {
        var prog = tokens.Count > 0 ? tokens[0] : "";
        return Path.GetFileNameWithoutExtension(prog) is { Length: > 0 } name ? name : prog.Trim();
    }

    public static RegistrationResult Register(string manifestPath, LineRegistration r)
    {
        // The typed line is ONE Win32 command line: interior line breaks are not command-
        // line syntax (and would sneak into a token - \n is not a delimiter in the argv
        // lex). Trailing/leading breaks are paste cruft: Trim eats them first.
        var line = r.Line.Trim();
        if (line.IndexOfAny(['\r', '\n']) >= 0)
            return RegistrationResult.Fail(new Failure(FailureCode.CommandLineMultiline));
        var tokens = Win32Argv.Split(line);
        if (tokens.Count == 0 || string.IsNullOrWhiteSpace(tokens[0]))
            return RegistrationResult.Fail(new Failure(FailureCode.CommandLineEmpty));
        try
        {
            ManifestWriter.AppendItem(manifestPath, r.Group, r.Name, r.Desc,
                tokens[0], tokens.Skip(1).ToList());
        }
        catch (ManifestWriteException e)
        {
            return RegistrationResult.Fail(e.Failure);
        }
        catch (Exception e)
        {
            // Foreign OS text rides in Detail only
            return RegistrationResult.Fail(new Failure(FailureCode.ManifestWriteFailed, Detail: e.Message));
        }
        return RegistrationResult.Done();
    }
}
