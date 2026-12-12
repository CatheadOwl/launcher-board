using System.Text.Json;
using LauncherBoard.Model;

namespace LauncherBoard.Engine;

/* 每卡启动模式偏好:embed 不是清单写死的身份,任何卡片都能在外开/内嵌间自由切换。
 * 只记用户覆写:id → bool;缺失 = 用清单 embed 声明(缺省外开)——
 * 这样清单作者仍能给条目定缺省,用户随手就能改,两不冲突。
 * ~/.launcher-board/launch-modes.json,与 pins.json 同 home 同"损坏回默认"语义;
 * 用户偏好,不进 launchers.toml(照 pin「声明式清单与用户偏好两世界不混」先例)。 */
public sealed class ModeStore
{
    readonly object _lock = new();
    readonly Dictionary<string, bool> _map = new(StringComparer.Ordinal);
    readonly string _path;

    public static ModeStore Default() =>
        new(Path.Combine(ConfigLocator.HomeDir, "launch-modes.json"));

    public ModeStore(string path) => _path = path;

    public void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var data = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(_path));
            if (data is null) return;
            lock (_lock)
            {
                _map.Clear();
                foreach (var kv in data) _map[kv.Key] = kv.Value;
            }
        }
        catch { /* 损坏回默认(与 pins 同语义),下次 Save 自然修复 */ }
    }

    /* Identity migration: legacy 组名/条目名 keys ride the manifest's
     * alias -> uuid map to their stable uuid, and keys unknown to either form get the
     * one-time orphan sweep this store otherwise never runs (no lazy prune here, unlike
     * pins). Board startup runs this once, gated on ManifestWriter.IdsComplete. */
    public void Rekey(IReadOnlyDictionary<string, string> aliasToId, IReadOnlyCollection<string> liveIds)
    {
        bool changed;
        lock (_lock)
        {
            var fresh = new Dictionary<string, bool>(StringComparer.Ordinal);
            changed = false;
            foreach (var kv in _map)
            {
                var uuid = aliasToId.TryGetValue(kv.Key, out var mapped) ? mapped : kv.Key;
                if (uuid != kv.Key) changed = true;
                if (!liveIds.Contains(uuid)) { changed = true; continue; } // orphan sweep
                fresh[uuid] = kv.Value;
            }
            if (changed)
            {
                _map.Clear();
                foreach (var kv in fresh) _map[kv.Key] = kv.Value;
            }
        }
        if (changed) Save();
    }

    /// <summary>用户覆写:null = 未覆写(看清单声明);true = 内嵌;false = 外开。</summary>
    public bool? Override(string id)
    {
        lock (_lock) return _map.TryGetValue(id, out var v) ? v : null;
    }

    /// <summary>生效模式 = 用户覆写 ?? 清单声明。</summary>
    public bool IsEmbed(FlatItem it) => Override(it.Id) ?? it.Embed;

    public void SetEmbed(string id, bool embed)
    {
        lock (_lock) _map[id] = embed;
        Save();
    }

    void Save()
    {
        try
        {
            Dictionary<string, bool> snap;
            lock (_lock) snap = new Dictionary<string, bool>(_map);
            File.WriteAllText(_path, JsonSerializer.Serialize(snap, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[launcher-board] launch-mode save failed: {e.Message}");
        }
    }
}
