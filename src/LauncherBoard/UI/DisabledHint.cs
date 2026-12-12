using Avalonia;
using Avalonia.Controls;

namespace LauncherBoard.UI;

/* An explanatory tooltip on a control the platform leaves disabled. Avalonia's
 * ToolTipService walks past a disabled control unless it carries
 * ToolTip.ShowOnDisabled, so a plain ToolTip.SetTip on such a control is never
 * shown - a greyed item then sits there with its reason unreadable. One place
 * sets both attached values; the suite pins the pair on a bare control and
 * keeps every tooltip attached from code in UI/ routed through here. */
public static class DisabledHint
{
    /// <summary>Sets the hint, or clears it when <paramref name="text"/> is null.</summary>
    public static void Set(Control control, string? text)
    {
        ToolTip.SetTip(control, text);
        ToolTip.SetShowOnDisabled(control, text is not null);
    }
}
