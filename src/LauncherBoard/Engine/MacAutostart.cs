using System.Xml.Linq;

namespace LauncherBoard.Engine;

/* Autostart on macOS: a LaunchAgent plist in ~/Library/LaunchAgents - the per-user
 * launchd agent, the platform's own login-item mechanism. Presence of the plist is the
 * state: written on enable with the running exe path (a moved or updated app follows on
 * the next refresh), deleted on disable. launchd loads it at the next login, the same
 * "takes effect at next sign-in" cadence as the Windows Run key. The label is the stable
 * job identity, independent of the app bundle name. */
public static class MacAutostart
{
    public const string Label = "io.github.catheadowl.launcher-board";

    /// <summary>Plist path: ~/Library/LaunchAgents/&lt;Label&gt;.plist.</summary>
    public static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist");

    /// <summary>The agent definition: runs the exe at load, no arguments. The exe path is
    /// XML-escaped by the XElement serializer (paths do carry spaces and ampersands).</summary>
    public static string Plist(string exePath) => $$"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key>
          <string>{{Label}}</string>
          <key>ProgramArguments</key>
          <array>
            {{new XElement("string", exePath)}}
          </array>
          <key>RunAtLoad</key>
          <true/>
        </dict>
        </plist>
        """;
}
