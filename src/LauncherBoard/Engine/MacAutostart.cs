using System.Xml.Linq;

namespace LauncherBoard.Engine;

/* Autostart on macOS: a LaunchAgent plist in ~/Library/LaunchAgents - the per-user
 * launchd agent, the platform's own login-item mechanism. Presence of the plist is the
 * state: written on enable with the running exe path and its registration arguments,
 * deleted on disable; at startup the item follows the app only when the exe it names is
 * gone (Engine/Autostart). launchd loads it at the next login, the same "takes effect at
 * next sign-in" cadence as the Windows Run key. The label is the stable job identity,
 * independent of the app bundle name. */
public static class MacAutostart
{
    public const string Label = "io.github.catheadowl.launcher-board";

    /// <summary>Plist path: ~/Library/LaunchAgents/&lt;Label&gt;.plist.</summary>
    public static string PlistPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", Label + ".plist");

    /// <summary>The agent definition: runs the exe at load, followed by
    /// <paramref name="arguments"/> (the profile switch). Each string is XML-escaped by
    /// the XElement serializer (paths do carry spaces and ampersands).</summary>
    public static string Plist(string exePath, string[] arguments) => $$"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key>
          <string>{{Label}}</string>
          <key>ProgramArguments</key>
          <array>
            {{string.Join("\n            ", new[] { exePath }.Concat(arguments).Select(a => new XElement("string", a).ToString()))}}
          </array>
          <key>RunAtLoad</key>
          <true/>
        </dict>
        </plist>
        """;

    /// <summary>The exe a plist's ProgramArguments names - its first string; null when
    /// the text is not a plist or holds no program.</summary>
    public static string? ExeOf(string plist)
    {
        try
        {
            return XDocument.Parse(plist).Root?.Element("dict")?.Element("array")
                ?.Elements("string").FirstOrDefault()?.Value;
        }
        catch (Exception e) when (e is System.Xml.XmlException or ArgumentException)
        {
            return null;
        }
    }
}
