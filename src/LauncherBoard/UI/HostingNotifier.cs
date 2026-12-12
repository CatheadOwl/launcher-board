#if WINDOWS
using CommunityToolkit.WinUI.Notifications;
#endif
using LauncherBoard.Engine;

namespace LauncherBoard.UI;

/* Toast adapter for hosting notices: renders the two notice moments with localized text
 * and hands them to the CommunityToolkit toast base. The event wiring and the mute gate
 * live in App; swapping the toast base touches this file only - the sequencer
 * (Engine/HostingNotices) stays put. First Show auto-creates the AUMID Start Menu
 * shortcut (the toolkit's unpackaged identity mechanism, an accepted footprint). */

public static class HostingNotifier
{
    /// <summary>True where this build carries a toast base. The base is Windows-only: the
    /// plain TFM builds carry no toast library, so Send is a no-op there and the settings
    /// page shows the preference as unavailable instead of promising banners.</summary>
    public static readonly bool IsSupported =
#if WINDOWS
        true;
#else
        false;
#endif

    public static void Send(HostingNoticeKind kind, string id)
    {
        if (!IsSupported) return;
        var (title, body) = kind switch
        {
            HostingNoticeKind.Restarted => (Strings.T("Notify.RestartedTitle"), Strings.T("Notify.RestartedBody", id)),
            _ => (Strings.T("Notify.GaveUpTitle"), Strings.T("Notify.GaveUpBody", id)),
        };
#if WINDOWS
        new ToastContentBuilder().AddText(title).AddText(body).Show();
#endif
    }
}
