namespace LauncherBoard.Model;

/* The one home for "which probe family does a status payload mean". Two faces
 * feed it keys: the reader derives them from model members (value guards stay at the
 * caller - StatusSpec.IsValid), the write seam extracts them from raw inline-table
 * syntax - so combination semantics can never drift apart again. Admission law: the
 * discriminant intersection must be EXACTLY one complete family ({ port } / { process } /
 * { name, cmdline }); anything else (spanning families, an incomplete pair, empty) is
 * ambiguous or absent. Inert extra keys ride along and never change the verdict. */
public enum StatusFamily { None, Port, Process, NameCmdline, Ambiguous }

public static class StatusShape
{
    public static readonly HashSet<string> DiscriminantKeys = new(StringComparer.Ordinal)
        { "port", "process", "name", "cmdline" };

    static readonly HashSet<string> PortKeys = new(StringComparer.Ordinal) { "port" };
    static readonly HashSet<string> ProcessKeys = new(StringComparer.Ordinal) { "process" };
    static readonly HashSet<string> PairKeys = new(StringComparer.Ordinal) { "name", "cmdline" };

    public static StatusFamily Classify(IEnumerable<string> keys)
    {
        var present = new HashSet<string>(keys.Where(DiscriminantKeys.Contains), StringComparer.Ordinal);
        if (present.Count == 0) return StatusFamily.None;
        if (present.SetEquals(PortKeys)) return StatusFamily.Port;
        if (present.SetEquals(ProcessKeys)) return StatusFamily.Process;
        if (present.SetEquals(PairKeys)) return StatusFamily.NameCmdline;
        return StatusFamily.Ambiguous;
    }
}
