using System.Collections;
using System.Globalization;
using System.Resources;
using Avalonia.Controls;

namespace LauncherBoard.UI;

/* UI string table glue (language is an adapter property).
 * The neutral Strings.resx is English; Strings.zh-CN.resx rides as the satellite.
 * Two read paths, one table:
 *  - XAML fixed strings go through Application.Resources populated by PopulateResources
 *    and read via {DynamicResource} - hot-swappable, keys are the resx keys verbatim
 *    (route comparison: an INPC-notification hot-swap service was rejected).
 *  - Code-side formatted / code-keyed lookups go through T() / Get() with
 *    CultureInfo.CurrentUICulture (set by App.ApplyLanguage; Failure/Status map codes
 *    to key names). Language switches re-render these through the existing hooks
 *    (Rebuild / RefreshSettingsPanel / Tray.RefreshLanguage / ItemRow.Update). */
public static class Strings
{
    static readonly ResourceManager Rm = new("LauncherBoard.UI.Strings", typeof(Strings).Assembly);

    /* Raw lookup; null when the key is unknown (callers decide the fallback, e.g.
     * FailureText falls back to the developer-English Describe()). */
    public static string? Get(string key) => Rm.GetString(key, CultureInfo.CurrentUICulture);

    /* Formatted lookup; an unknown key surfaces itself loudly so gaps show up in review. */
    public static string T(string key, params object?[] args) =>
        Get(key) is { } s ? string.Format(CultureInfo.CurrentUICulture, s, args) : key;

    /* Dump the whole table into the given dictionary. DynamicResource readers pick the
     * values up live, so re-calling this after a culture switch hot-swaps the XAML face.
     * Both resx tables are written complete (no partial satellite), so the set for
     * CurrentUICulture (falling back to the neutral table) covers every key. */
    public static void PopulateResources(IResourceDictionary into)
    {
        var set = Rm.GetResourceSet(CultureInfo.CurrentUICulture, createIfNotExists: true, tryParents: true)
                  ?? Rm.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: true);
        if (set is null) return;
        foreach (DictionaryEntry e in set)
            if (e.Key is string k && e.Value is string v)
                into[k] = v;
    }

    // ---- code-facing convenience (XAML reads the same keys via DynamicResource) ----

    public static string GroupTitleAll => T("Main.GroupTitleAll");
    public static string PinnedHeader => T("Main.PinnedHeader");
    public static string Launch => T("Main.Launch");
    public static string EmbedLaunch => T("Main.EmbedLaunch");
    public static string Pin => T("Main.Pin");
    public static string CopyCmdline => T("Main.CopyCmdline");
    public static string RevealInFolder => T("Main.RevealInFolder");
    public static string Edit => T("Main.Edit");
    public static string Delete => T("Main.Delete");
    public static string RegisterTitle => T("Dialog.RegisterTitle");
    public static string NewLineTitle => T("Dialog.NewLineTitle");
    public static string EditTitle => T("Dialog.EditTitle");
    public static string Save => T("Dialog.Save");
    public static string DeleteTitle => T("Dialog.DeleteTitle");
    public static string Register => T("Dialog.Register");
    public static string Cancel => T("Dialog.Cancel");
    public static string Ok => T("Dialog.Ok");
    public static string TermOpenLink => T("Term.OpenLink");
    public static string TermCopyLink => T("Term.CopyLink");
    public static string TermCopy => T("Term.Copy");
    public static string TermPaste => T("Term.Paste");
    public static string TermSelectAll => T("Term.SelectAll");

    // ---- hosting face (overview page + hosted card chips) ----

    public static string HostingPageTitle => T("Hosting.Title");
    public static string HostingBadgeSession => T("Hosting.BadgeSession");
    public static string HostingHostBoard => T("Hosting.HostBoard");
    public static string HostingNotStarted => T("Hosting.NotStarted");

    // ---- nav filter block (Running view + universal search view titles) ----

    public static string RunningPageTitle => T("Running.Title");
    public static string SearchResultsTitle => T("Main.SearchResults");
}
