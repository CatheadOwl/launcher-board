using System.Runtime.Versioning;

namespace LauncherBoard.Engine;

/* .lnk 解析粘合:OS 自带 WScript.Shell COM(Type.GetTypeFromProgID,
 * 零新依赖零手写 interop),只读三件套 TargetPath/Arguments/WorkingDirectory——
 * CreateProcess 面要真身,快捷方式不是 PE(外开 start 的 ShellExecute 语义才吃它)。
 * 文件不存在/非 lnk 时 CreateShortcut 即抛,交给调用方转既有故障路径。 */
[SupportedOSPlatform("windows")]
public static class ShellLink
{
    public static (string Target, string Args, string WorkDir) Read(string lnkPath)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new NotSupportedException("WScript.Shell COM unavailable (Windows Script Host missing?)");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic sc = shell.CreateShortcut(lnkPath);
        return ((string)sc.TargetPath, (string)sc.Arguments, (string)sc.WorkingDirectory);
    }
}
