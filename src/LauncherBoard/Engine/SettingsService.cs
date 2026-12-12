using System.Text.Json;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* 应用设置持久化:~/.launcher-board/settings.json,与清单同 home(每主机一目录)。
 * 缺失/损坏 = 回默认值,不炸启动;写盘失败保留内存值,打日志(设置丢一次可接受,清单不能)。 */
public sealed class SettingsService
{
    /* camelCase 落盘(与 launchers.toml 命名惯例一致);读侧大小写不敏感 */
    static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    readonly object _lock = new();

    public string Path { get; }
    public AppSettings Settings { get; private set; } = new();

    public SettingsService(string path) => Path = path;

    public static SettingsService Default() =>
        new(System.IO.Path.Combine(ConfigLocator.HomeDir, "settings.json"));

    public void Load()
    {
        lock (_lock)
        {
            try { Settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path), JsonOpts) ?? new(); }
            catch { Settings = new(); } // 首次没有/坏了:默认值,下次 Save 自然修复
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                File.WriteAllText(Path, JsonSerializer.Serialize(Settings, JsonOpts));
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[launcher-board] settings save failed: {e.Message}");
            }
        }
    }
}
