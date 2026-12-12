using System.Text.Json;

namespace LauncherBoard.Engine;

/* 条目置顶持久化:~/.launcher-board/pins.json,与清单/设置同 home(每主机一目录)。
 * pin 是用户偏好,不进 launchers.toml——声明式清单与用户偏好两世界不混(Win11 开始菜单/任务栏同款:pin 态存声明之外)。
 * 有序列表落盘,展示顺序 = 列表顺序;新 pin 头插("置顶"字面义,重 pin 即重排,免拖拽)。
 * 条目被删/改名后成孤儿 id:展示处过滤,OrderedPinned 顺手剪掉并落盘(懒自愈);
 * 缺失/损坏 = 回空表,不炸启动,下次 Save 自然修复(与 SettingsService 同语义)。 */
public sealed class PinStore
{
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    readonly object _lock = new();
    List<string> _ids = new();

    public string Path { get; }

    public PinStore(string path) => Path = path;

    public static PinStore Default() =>
        new(System.IO.Path.Combine(ConfigLocator.HomeDir, "pins.json"));

    public void Load()
    {
        lock (_lock)
        {
            try { _ids = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(Path)) ?? new(); }
            catch { _ids = new(); } // 首次没有/坏了:空表,下次 Save 自然修复
        }
    }

    /* Identity migration: legacy 组名/条目名 keys ride the manifest's
     * alias -> uuid map to their stable uuid; the regular orphan prune keeps handling
     * anything the map does not know. Board startup runs this once after the manifest
     * heal has confirmed every entry's uuid is persisted (ManifestWriter.IdsComplete) -
     * a rekey against in-memory-only mints would persist transient keys. */
    public void Rekey(IReadOnlyDictionary<string, string> aliasToId)
    {
        lock (_lock)
        {
            var moved = false;
            for (var i = 0; i < _ids.Count; i++)
                if (aliasToId.TryGetValue(_ids[i], out var uuid) && uuid != _ids[i])
                {
                    _ids[i] = uuid;
                    moved = true;
                }
            if (!moved) return;
            // A legacy alias and its uuid could both be listed (re-pinned post-upgrade
            // before the rekey ran): dedupe, first occurrence wins (order law preserved).
            var deduped = _ids.Distinct().ToList();
            if (deduped.Count != _ids.Count) _ids = deduped;
            SaveNoLock();
        }
    }

    /* Returns pinned ids that still exist, in pins.json list order; orphan ids are
     * pruned and saved lazily on this read path (no write when nothing is orphan).
     * Existence input = the FULL manifest id set, disabled entries included -
     * enabled/running/group/search subsets are caller-side view projections and
     * must never feed this, or off-view pins get silently deleted from disk. */
    public IReadOnlyList<string> OrderedPinned(IReadOnlyCollection<string> manifestIds)
    {
        lock (_lock)
        {
            var alive = _ids.Where(manifestIds.Contains).ToList();
            if (alive.Count != _ids.Count) { _ids = alive; SaveNoLock(); }
            return alive;
        }
    }

    public bool IsPinned(string id)
    {
        lock (_lock) return _ids.Contains(id);
    }

    public void Toggle(string id)
    {
        lock (_lock)
        {
            if (!_ids.Remove(id)) _ids.Insert(0, id);
            SaveNoLock();
        }
    }

    void SaveNoLock()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.WriteAllText(Path, JsonSerializer.Serialize(_ids, JsonOpts));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[launcher-board] pin save failed: {e.Message}"); // 写盘失败保留内存值,下次动作重试
        }
    }
}
