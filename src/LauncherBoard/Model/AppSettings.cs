namespace LauncherBoard.Model;

/* ~/.launcher-board/settings.json 的反序列化目标:
 * 只放应用级偏好;自启不在此存——HKCU Run 键是唯一事实源(免与 Task Manager 的
 * StartupApproved 关闭态分叉)。System.Text.Json 未知字段忽略,字段只增不改语义。 */
public sealed class AppSettings
{
    public int ProbeIntervalSeconds { get; set; } = 5;
    public string Theme { get; set; } = "system"; // system | light | dark
    public string Language { get; set; } = "system"; // system | zh-CN | en-US (UI culture, restart to apply)
    public double UiScale { get; set; } = 1.0;    // 界面缩放,合法档位见 NormalizeScale(整窗 zoom,不冒充字体大小)
    public string? ConfigPath { get; set; }       // null = 默认定位;优先序 --config > settings > home
    // Global mute for the system-notify base - gates hosting notices
    // now and the gaps disconnect toast when it wires in; prefs stay in home json.
    public bool NotificationsEnabled { get; set; } = true;

    /* 界面缩放档位守卫(纯函数,--verify 断言面):不在 {1.0, 1.25, 1.5} 内一律回 1.0——
     * 手写 settings.json 的异常值不许把整窗放大到不可用 */
    public static double NormalizeScale(double v) => v is 1.25 or 1.5 ? v : 1.0;
}
