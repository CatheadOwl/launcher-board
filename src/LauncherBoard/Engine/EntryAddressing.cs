namespace LauncherBoard.Engine;

using LauncherBoard.Model;

/* Entry addressing: the uuid is the identity root, 组名/条目名 the
 * everyday alias. Resolution is ENGINE law (no business semantics in
 * adapters): the CLI's ParseId shape check and the hosting bridge both funnel through
 * here, so an address means the same thing on every face. */
public static class EntryAddressing
{
    /// <summary>
    /// Resolve an entry by uuid (canonical) or 组名/条目名 alias (everyday shorthand);
    /// null = unknown form or unknown entry.
    /// </summary>
    public static FlatItem? Resolve(IReadOnlyList<FlatItem> items, string idOrAlias)
    {
        var hit = items.FirstOrDefault(i => string.Equals(i.Id, idOrAlias, StringComparison.Ordinal));
        if (hit is not null) return hit;
        var slash = idOrAlias.IndexOf('/');
        if (slash <= 0 || slash == idOrAlias.Length - 1) return null;
        var group = idOrAlias[..slash];
        var name = idOrAlias[(slash + 1)..];
        return items.FirstOrDefault(i => i.Group == group && i.Name == name);
    }

    /// <summary>Whether a string has the SHAPE of an address (uuid or group/name) -
    /// format gate only; existence is the resolver's answer.</summary>
    public static bool AddressShaped(string s) =>
        Guid.TryParseExact(s, "D", out _) || (s.IndexOf('/') > 0 && s.IndexOf('/') < s.Length - 1);
}
