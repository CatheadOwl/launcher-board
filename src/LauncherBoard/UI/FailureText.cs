using System.Globalization;
using LauncherBoard.Engine;

namespace LauncherBoard.UI;

/* UI-side rendering of core Failure codes (language is an adapter property).
 * Bilingual: the code maps to a Strings.resx key of the same
 * name; the satellite picked by CurrentUICulture carries the wording. Format args:
 * {0}=Group {1}=Name {2}=Detail. Unknown codes fall back to the developer-English
 * Describe(). Foreign Detail text stays secondary (it rides inside the sentence). */
public static class FailureText
{
    public static string Text(Failure f) =>
        Strings.Get("Failure." + f.Code) is { } s
            ? string.Format(CultureInfo.CurrentUICulture, s, f.Group ?? "", f.Name ?? "", f.Detail ?? "")
            : f.Describe();
}
