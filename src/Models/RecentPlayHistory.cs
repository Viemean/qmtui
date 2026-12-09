using System.Text;
using System.Text.Json;
using QmTui.Utils;

namespace QmTui.Models;

/// <summary>
/// 本地“最近播放”历史记录管理器，采用 JsonDocument 解析与手动序列化
/// </summary>
public static class RecentPlayHistory
{
    private static readonly string s_configDir = AppPathHelper.ConfigDir;

    private static readonly string s_historyPath = Path.Combine(s_configDir, "recent_play.json");
    private static readonly string s_syncMetaPath = Path.Combine(s_configDir, "recent_play_sync.json");
    private static readonly object s_lock = new();
    private static readonly List<Song> s_songs = [];
    private static readonly Dictionary<string, long> s_cloudUpdateTimes = new(StringComparer.Ordinal);
    private static bool s_loaded;
    private static bool s_syncMetaLoaded;
    private const int MaxHistoryCount = 200;

    /// <summary>
    /// 获取指定账号持久化保存的云端最近播放增量时间戳锚点。
    /// </summary>
    /// <param name="uin">用户账号标识。</param>
    /// <returns>持久化时间戳；若无记录返回 0。</returns>
    public static long GetCloudUpdateTime(string? uin)
    {
        if (string.IsNullOrWhiteSpace(uin)) return 0L;
        EnsureSyncMetaLoaded();
        lock (s_lock)
        {
            return s_cloudUpdateTimes.TryGetValue(uin, out var ts) ? ts : 0L;
        }
    }

    /// <summary>
    /// 保存指定账号的云端最近播放增量时间戳锚点。
    /// </summary>
    /// <param name="uin">用户账号标识。</param>
    /// <param name="updateTime">云端返回的时间戳，传入 0 以下值将清除该账号锚点。</param>
    public static void SetCloudUpdateTime(string? uin, long updateTime)
    {
        if (string.IsNullOrWhiteSpace(uin)) return;
        EnsureSyncMetaLoaded();
        lock (s_lock)
        {
            if (updateTime > 0L)
            {
                s_cloudUpdateTimes[uin] = updateTime;
            }
            else
            {
                s_cloudUpdateTimes.Remove(uin);
            }
        }
        SaveSyncMeta();
    }

    /// <summary>
    /// 获取当前最近播放歌曲列表副本
    /// </summary>
    /// <returns>包含最近播放曲目快照的列表。</returns>
    public static List<Song> GetSongs()
    {
        EnsureLoaded();
        lock (s_lock)
        {
            return [.. s_songs];
        }
    }

    /// <summary>
    /// 添加曲目至最近播放（置顶且去重，最多保留 200 首）
    /// </summary>
    /// <param name="song">待加入最近播放历史的曲目对象。</param>
    public static void Add(Song song)
    {
        if (song == null || (string.IsNullOrEmpty(song.Mid) && song.Id <= 0)) return;

        EnsureLoaded();
        lock (s_lock)
        {
            s_songs.RemoveAll(s =>
                (!string.IsNullOrEmpty(song.Mid) && s.Mid == song.Mid) ||
                (song.Id > 0 && s.Id == song.Id));

            s_songs.Insert(0, song);

            if (s_songs.Count > MaxHistoryCount)
            {
                s_songs.RemoveRange(MaxHistoryCount, s_songs.Count - MaxHistoryCount);
            }
        }

        Save();
    }

    /// <summary>
    /// 从最近播放中移除指定曲目
    /// </summary>
    /// <param name="song">待移除的曲目对象。</param>
    /// <returns>若成功找到并移除曲目则为 true；若不存在或入参为空则为 false。</returns>
    public static bool Remove(Song song)
    {
        if (song == null) return false;

        EnsureLoaded();
        bool removed;
        lock (s_lock)
        {
            removed = s_songs.RemoveAll(s =>
                (!string.IsNullOrEmpty(song.Mid) && s.Mid == song.Mid) ||
                (song.Id > 0 && s.Id == song.Id)) > 0;
        }

        if (removed)
        {
            Save();
        }
        return removed;
    }

    /// <summary>
    /// 清空最近播放记录
    /// </summary>
    public static void Clear()
    {
        lock (s_lock)
        {
            s_songs.Clear();
            s_cloudUpdateTimes.Clear();
        }
        Save();
        SaveSyncMeta();
    }

    /// <summary>
    /// 以云端拉取结果全量覆盖本地历史，云端为主数据源
    /// </summary>
    /// <param name="cloudSongs">从云端同步拉取的最近播放曲目序列。</param>
    public static void OverwriteFromCloud(IEnumerable<Song> cloudSongs)
    {
        EnsureLoaded();
        lock (s_lock)
        {
            s_songs.Clear();
            foreach (var song in cloudSongs)
            {
                if (song != null && (!string.IsNullOrEmpty(song.Mid) || song.Id > 0))
                {
                    s_songs.Add(song);
                }
            }
            if (s_songs.Count > MaxHistoryCount)
            {
                s_songs.RemoveRange(MaxHistoryCount, s_songs.Count - MaxHistoryCount);
            }
        }
        Save();
    }

    private static void EnsureLoaded()
    {
        if (s_loaded) return;

        lock (s_lock)
        {
            if (s_loaded) return;
            s_loaded = true;

            if (!File.Exists(s_historyPath)) return;

            try
            {
                var json = File.ReadAllText(s_historyPath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    s_songs.Clear();
                    foreach (var item in root.EnumerateArray())
                    {
                        var mid = item.TryGetProperty("mid", out var m) ? m.GetString() ?? "" : "";
                        var title = item.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                        var artist = item.TryGetProperty("artist", out var a) ? a.GetString() ?? "" : "";
                        var album = item.TryGetProperty("album", out var al) ? al.GetString() ?? "" : "";
                        var duration = item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : 0;
                        var mediaMid = item.TryGetProperty("media_mid", out var mm) ? mm.GetString() ?? mid : mid;
                        long id = 0;
                        if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number)
                        {
                            id = idProp.GetInt64();
                        }

                        if (!string.IsNullOrEmpty(mid) || id > 0)
                        {
                            s_songs.Add(new Song(mid, title, artist, album, duration, mediaMid, id));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("RecentPlayHistory", "Failed to load recent play history", ex);
            }
        }
    }

    private static void Save()
    {
        try
        {
            if (!Directory.Exists(s_configDir))
            {
                Directory.CreateDirectory(s_configDir);
            }

            var sb = new StringBuilder();
            sb.Append("[\n");

            List<Song> snapshot;
            lock (s_lock)
            {
                snapshot = [.. s_songs];
            }

            for (int i = 0; i < snapshot.Count; i++)
            {
                var s = snapshot[i];
                sb.Append("  {");
                sb.Append($"\"mid\":\"{JsonHelper.EscapeString(s.Mid)}\",");
                sb.Append($"\"title\":\"{JsonHelper.EscapeString(s.Title)}\",");
                sb.Append($"\"artist\":\"{JsonHelper.EscapeString(s.Artist)}\",");
                sb.Append($"\"album\":\"{JsonHelper.EscapeString(s.Album)}\",");
                sb.Append($"\"duration\":{s.Duration},");
                sb.Append($"\"media_mid\":\"{JsonHelper.EscapeString(s.MediaMid)}\",");
                sb.Append($"\"id\":{s.Id}");
                sb.Append(i < snapshot.Count - 1 ? "},\n" : "}\n");
            }
            sb.Append(']');

            File.WriteAllText(s_historyPath, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            AppLogger.Error("RecentPlayHistory", "Failed to save recent play history", ex);
        }
    }

    private static void EnsureSyncMetaLoaded()
    {
        if (s_syncMetaLoaded) return;

        lock (s_lock)
        {
            if (s_syncMetaLoaded) return;
            s_syncMetaLoaded = true;

            if (!File.Exists(s_syncMetaPath)) return;

            try
            {
                var json = File.ReadAllText(s_syncMetaPath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out var ts) && ts > 0)
                        {
                            s_cloudUpdateTimes[prop.Name] = ts;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("RecentPlayHistory", $"Failed to load recent play sync metadata: {ex.Message}");
            }
        }
    }

    private static void SaveSyncMeta()
    {
        try
        {
            if (!Directory.Exists(s_configDir))
            {
                Directory.CreateDirectory(s_configDir);
            }

            Dictionary<string, long> snapshot;
            lock (s_lock)
            {
                snapshot = new Dictionary<string, long>(s_cloudUpdateTimes, StringComparer.Ordinal);
            }

            var sb = new StringBuilder();
            sb.Append("{\n");
            int idx = 0;
            foreach (var (uin, ts) in snapshot)
            {
                sb.Append($"  \"{JsonHelper.EscapeString(uin)}\": {ts}");
                sb.Append(++idx < snapshot.Count ? ",\n" : "\n");
            }
            sb.Append('}');

            File.WriteAllText(s_syncMetaPath, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("RecentPlayHistory", $"Failed to save recent play sync metadata: {ex.Message}");
        }
    }
}
