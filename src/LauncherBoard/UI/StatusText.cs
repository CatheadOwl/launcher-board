using System.Globalization;
using LauncherBoard.Engine;

namespace LauncherBoard.UI;

/* UI-side rendering of core StatusNote codes (language is an adapter property).
 * Bilingual: the code maps to a Strings.resx key of the same
 * name; the satellite picked by CurrentUICulture carries the wording. Format args:
 * {0}=Arg {1}=Detail. Exited splits into two keys because the exit-code variant exists
 * only when Arg is set. Unknown codes fall back to the developer-English Describe().
 * Foreign Detail text (exception messages) stays secondary, FailureText precedent. */
public static class StatusText
{
    public static string Text(StatusNote n)
    {
        var key = n.Code switch
        {
            StatusNoteCode.Exited when n.Arg is null => "Status.Exited",
            StatusNoteCode.Exited => "Status.ExitedCode",
            _ => "Status." + n.Code,
        };
        return Strings.Get(key) is { } s
            ? string.Format(CultureInfo.CurrentUICulture, s, n.Arg ?? "", n.Detail ?? "")
            : n.Describe();
    }
}
