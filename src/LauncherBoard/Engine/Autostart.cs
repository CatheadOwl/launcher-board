namespace LauncherBoard.Engine;

/* The login item's use cases: switch and follow. A registration launches the board that
 * switched it on, so it carries the profile switch when one is in play. Following is the
 * startup half: a registration is pointed at the running exe only when the exe it names
 * is gone. A moved app is picked up that way; a second copy (a download unpacked
 * elsewhere, another profile's instance) leaves the registration alone. Rewriting on
 * every start would hand the login item to whichever copy started last. */
public static class Autostart
{
    /// <summary>Switches the login item: on registers the running exe with the profile's
    /// arguments, off removes the item.</summary>
    public static void Set(IPlatformAdapter platform, bool enabled, string? profile) =>
        platform.SetAutoStart(enabled, ArgumentsFor(profile));

    /// <summary>Startup follow: re-registers an enabled item whose exe no longer exists.</summary>
    public static void Follow(IPlatformAdapter platform, string? profile)
    {
        if (!platform.AutoStart) return;
        if (!ShouldFollow(targetLive: platform.AutoStartTarget is { } target && File.Exists(target))) return;
        Set(platform, enabled: true, profile);
    }

    /// <summary>The arguments a registration carries after the exe: the profile switch,
    /// or none. Profile names are validated to letters, digits, '-' and '_' before they
    /// get here, so they never need quoting.</summary>
    public static string[] ArgumentsFor(string? profile) => profile is { } p ? ["--profile", p] : [];

    /// <summary>An enabled item follows only when the exe it names is gone.</summary>
    public static bool ShouldFollow(bool targetLive) => !targetLive;
}
