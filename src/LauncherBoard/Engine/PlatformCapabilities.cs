using System.Runtime.Versioning;

namespace LauncherBoard.Engine;

/* Platform capability facts - one source for every consumer (the runner factories,
 * UI entry points, the CLI bridge). A capability is true only where an implementation
 * exists; adapters read it to decide presentation (disable an entry point, say why)
 * and never branch on the OS themselves: the platform dimension of "adapters carry
 * no business decision". The Unsupported* stations behind the factories turn the
 * same fact into explicit refusals (status-note codes), so nothing on a platform
 * without an implementation degrades into a silent no-op.
 * Each fact is a SupportedOSPlatformGuard, so the platform-compat analyzer accepts it
 * wherever it already accepted the bare OperatingSystem.IsWindows() it replaces. */
public static class PlatformCapabilities
{
    /// <summary>Embedded terminal (the ConPTY holder) has an implementation on this platform.</summary>
    [SupportedOSPlatformGuard("windows")]
    public static bool Embed => OperatingSystem.IsWindows();

    /// <summary>Startup hosting (the kill-on-close job holder) has an implementation on this platform.</summary>
    [SupportedOSPlatformGuard("windows")]
    public static bool Hosting => OperatingSystem.IsWindows();
}
