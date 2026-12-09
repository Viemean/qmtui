using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using QmTui.Api;
using QmTui.Models;
using QmTui.Services.AudioRecognition;
using QmTui.Utils;

namespace QmTui.Services;

public sealed record CachedLyricLineItem(
    [property: JsonPropertyName("ms")] long TimestampMs,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("trans")] string Trans = "",
    [property: JsonPropertyName("words")] List<WordSpan>? Words = null
)
{
    public LyricLine ToDomain() => new(TimeSpan.FromMilliseconds(TimestampMs), Text, Trans, Words);
    public static CachedLyricLineItem FromDomain(LyricLine line) =>
        new((long)line.Timestamp.TotalMilliseconds, line.Text, line.Trans ?? "", line.Words as List<WordSpan> ?? line.Words?.ToList());
}

public sealed record CachedMatchedLyricData(
    [property: JsonPropertyName("songMid")] string SongMid,
    [property: JsonPropertyName("albumMid")] string AlbumMid,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("artist")] string Artist,
    [property: JsonPropertyName("lines")] List<CachedLyricLineItem> Lines
);

[JsonSerializable(typeof(CachedMatchedLyricData))]
[JsonSerializable(typeof(List<CachedLyricLineItem>))]
[JsonSerializable(typeof(CachedLyricLineItem))]
[JsonSerializable(typeof(WordSpan))]
[JsonSerializable(typeof(List<WordSpan>))]
internal sealed partial class MatchedLyricJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 本地、WebDAV 与在线音乐歌词自动匹配与缓存调度器
/// 采用 SongMid 权威母本库 + 物理路径快表 + 元数据软索引三级架构，
/// 支持在线、本地与 WebDAV 数据互通，并提供 GStreamer 声学指纹 (ACR) 识别通道。
/// </summary>
public static class LocalLyricAutoMatcher
{
    private const int MinAcrInlier = 15;
    private const int RetrySliceStartSeconds = 45;
    private const int RetryGapMs = 300;
    private static readonly string s_lyricsDir = Path.Combine(AppPathHelper.CacheDir, "lyrics");

    static LocalLyricAutoMatcher()
    {
        try
        {
            if (!Directory.Exists(s_lyricsDir))
            {
                Directory.CreateDirectory(s_lyricsDir);
            }
        }
        catch { }
    }

    /// <summary>
    /// 判断当前歌曲是否需要进行歌词匹配
    /// </summary>
    /// <param name="song">待判定的歌曲对象。</param>
    /// <param name="currentLyrics">当前已加载的歌词行列表。</param>
    /// <returns>若曲目为本地/WebDAV且本地尚无精确在线歌词缓存返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static bool NeedsMatching(Song song, List<LyricLine> currentLyrics)
    {
        if (LyricParser.IsPlaceholderLyrics(currentLyrics)) return true;

        if (!LyricParser.HasWordLevelSync(currentLyrics)) return true;

        if (currentLyrics.Exists(l => !string.IsNullOrWhiteSpace(l.Trans))) return false;

        return LyricParser.NeedsTranslation(currentLyrics);
    }

    /// <summary>
    /// 异步执行本地/WebDAV 歌曲匹配（优先多级离线缓存，未命中则走 ACR 声学切片识别）
    /// </summary>
    public static async Task<(Song MatchedSong, List<LyricLine> Lyrics)?> MatchLyricsAsync(
        Song song,
        string? playUrl,
        List<LyricLine> currentLyrics,
        bool forceMatch = false,
        CancellationToken cancellationToken = default)
    {
        if ((!forceMatch && !NeedsMatching(song, currentLyrics)) || cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        // 优先检索本地统一多级缓存 (SongMid 母本 -> 路径快表 -> 元数据软索引)
        var cached = TryGetCachedLyrics(song, playUrl);
        if (cached != null && cached.Lines.Count > 0)
        {
            var domainLyrics = cached.Lines.ConvertAll(l => l.ToDomain());
            if (LyricParser.HasWordLevelSync(domainLyrics))
            {
                var dummySong = song with
                {
                    Mid = cached.SongMid,
                    AlbumMid = cached.AlbumMid,
                    Title = string.IsNullOrWhiteSpace(cached.Title) ? song.Title : cached.Title,
                    Artist = string.IsNullOrWhiteSpace(cached.Artist) ? song.Artist : cached.Artist
                };
                AppLogger.Info("LocalLyricAutoMatcher", $"[缓存命中] 成功加载统一逐字歌词母本: {cached.Title} - {cached.Artist} (Mid: {cached.SongMid})");
                return (dummySong, domainLyrics);
            }

            if (!string.IsNullOrEmpty(cached.SongMid))
            {
                AppLogger.Info("LocalLyricAutoMatcher", $"[母本升级] 缓存仅含行级歌词，穿透拉取官方逐字歌词: {cached.SongMid}");
                var freshLyrics = await MusicApi.GetLyricsAsync(cached.SongMid, cancellationToken).ConfigureAwait(false);
                if (freshLyrics != null && freshLyrics.Count > 0 && !LyricParser.IsPlaceholderLyrics(freshLyrics))
                {
                    SaveUnifiedCache(cached.SongMid, cached.AlbumMid, cached.Title, cached.Artist, freshLyrics, song, playUrl);
                    var dummySong = song with
                    {
                        Mid = cached.SongMid,
                        AlbumMid = cached.AlbumMid,
                        Title = string.IsNullOrWhiteSpace(cached.Title) ? song.Title : cached.Title,
                        Artist = string.IsNullOrWhiteSpace(cached.Artist) ? song.Artist : cached.Artist
                    };
                    return (dummySong, freshLyrics);
                }
            }
        }

        // Channel 0：优先尝试免解码官方本地元数据精准匹配（CID=205361338）
        var metadataMatched = await TryMatchByLocalMetadataAsync(song, playUrl, currentLyrics, forceMatch, cancellationToken).ConfigureAwait(false);
        if (metadataMatched != null)
        {
            return metadataMatched;
        }

        // 定位有效的本地/已缓存音频文件或 WebDAV/本地流式 URL
        string? audioPathOrUrl = null;
        if (song.IsLocal && !string.IsNullOrEmpty(song.LocalFilePath) && File.Exists(song.LocalFilePath))
        {
            audioPathOrUrl = song.LocalFilePath;
        }
        else if (song.IsLocal && !string.IsNullOrEmpty(playUrl) && (playUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || playUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            audioPathOrUrl = playUrl;
        }
        else if (song.IsWebDav)
        {
            if (!string.IsNullOrEmpty(song.LocalFilePath) && File.Exists(song.LocalFilePath))
            {
                audioPathOrUrl = song.LocalFilePath;
            }
            else
            {
                var server = WebDavService.GetActiveServer();
                if (server != null && !string.IsNullOrEmpty(song.WebDavHref))
                {
                    var localCache = WebDavService.GetLocalCachePath(server, song.WebDavHref);
                    if (File.Exists(localCache) && new FileInfo(localCache).Length > 4096)
                    {
                        audioPathOrUrl = localCache;
                    }
                }

                if (string.IsNullOrEmpty(audioPathOrUrl))
                {
                    if (!string.IsNullOrEmpty(playUrl) && (playUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || playUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    {
                        audioPathOrUrl = playUrl;
                    }
                    else if (server != null && !string.IsNullOrEmpty(song.WebDavHref))
                    {
                        audioPathOrUrl = WebDavService.BuildStreamingUriWithAuth(server, song.WebDavHref);
                    }
                }
            }
        }

        if (string.IsNullOrEmpty(audioPathOrUrl))
        {
            return null;
        }

        try
        {
            // Channel 1：本地/WebDAV 音频切片声学指纹识别（主切片 15s~23s，置信度不足时 45s 中段兜底）
            string logTarget = audioPathOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? song.Title : Path.GetFileName(audioPathOrUrl);
            AppLogger.Info("LocalLyricAutoMatcher", $"开始执行 GStreamer 音频切片声学识别: {logTarget}");
            var acrResult = await RecognizeLocalSliceAsync(audioPathOrUrl, song.Duration, logTarget, cancellationToken).ConfigureAwait(false);
            if (acrResult?.MatchedSong == null || string.IsNullOrWhiteSpace(acrResult.MatchedSong.Mid))
            {
                AppLogger.Info("LocalLyricAutoMatcher", $"ACR 声学识别未命中高置信度官方曲目: {logTarget}");
                return null;
            }

            var matchedSong = acrResult.MatchedSong;
            AppLogger.Info("LocalLyricAutoMatcher", $"[ACR 识别成功] 命中官方曲目: {matchedSong.Title} - {matchedSong.Artist} (Mid: {matchedSong.Mid}, Inlier: {acrResult.Inlier})");

            return await ResolveAndAcceptOfficialLyricsAsync(song, matchedSong, playUrl, currentLyrics, forceMatch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LocalLyricAutoMatcher", $"ACR 匹配异常: {ex.Message}");
            return null;
        }
    }

    private static async Task<(Song MatchedSong, List<LyricLine> Lyrics)?> TryMatchByLocalMetadataAsync(
        Song song,
        string? playUrl,
        List<LyricLine> currentLyrics,
        bool forceMatch,
        CancellationToken cancellationToken)
    {
        string cleanTitle = MusicTitleHelper.CleanTrackNumberPrefix(song.Title).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle)) return null;

        try
        {
            string filePath = !string.IsNullOrEmpty(song.LocalFilePath)
                ? song.LocalFilePath
                : (song.WebDavHref ?? "");
            string fileName = string.IsNullOrEmpty(filePath)
                ? ""
                : Path.GetFileName(filePath);
            string artist = string.Equals(song.Artist, "未知歌手", StringComparison.Ordinal) ||
                            string.Equals(song.Artist, "Unknown", StringComparison.OrdinalIgnoreCase)
                ? ""
                : song.Artist;
            string album = string.Equals(song.Album, "未知专辑", StringComparison.Ordinal) ||
                           string.Equals(song.Album, "Unknown", StringComparison.OrdinalIgnoreCase)
                ? ""
                : song.Album;

            var query = new LocalMatchQuery(
                KeyId: 1,
                Title: cleanTitle,
                Artist: artist.Trim(),
                Album: album.Trim(),
                DurationSeconds: Math.Max(0, song.Duration),
                FileName: fileName,
                FilePath: filePath);

            var matchedSong = await MusicApi.MatchLocalSongAsync(query, cancellationToken).ConfigureAwait(false);
            if (matchedSong == null || string.IsNullOrWhiteSpace(matchedSong.Mid))
            {
                return null;
            }

            AppLogger.Info("LocalLyricAutoMatcher", $"[元数据前置匹配成功] 命中官方曲目: {matchedSong.Title} - {matchedSong.Artist} (Mid: {matchedSong.Mid})");
            return await ResolveAndAcceptOfficialLyricsAsync(song, matchedSong, playUrl, currentLyrics, forceMatch, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("LocalLyricAutoMatcher", $"Channel 0 local metadata match failed: {ex.Message}");
            return null;
        }
    }

    private static async Task<(Song MatchedSong, List<LyricLine> Lyrics)?> ResolveAndAcceptOfficialLyricsAsync(
        Song sourceSong,
        Song matchedSong,
        string? playUrl,
        List<LyricLine> currentLyrics,
        bool forceMatch,
        CancellationToken cancellationToken)
    {
        var midCached = ReadMasterCacheByMid(matchedSong.Mid);
        List<LyricLine>? officialLyrics = null;
        if (midCached != null && midCached.Lines.Count > 0)
        {
            var cachedDomain = midCached.Lines.ConvertAll(l => l.ToDomain());
            if (LyricParser.HasWordLevelSync(cachedDomain))
            {
                officialLyrics = cachedDomain;
                AppLogger.Info("LocalLyricAutoMatcher", $"[母本复用] 直接命中已缓存的官方逐字双语歌词: {matchedSong.Mid}");
            }
        }

        if (officialLyrics == null)
        {
            officialLyrics = await MusicApi.GetLyricsAsync(matchedSong.Mid, cancellationToken).ConfigureAwait(false);
        }

        if (officialLyrics == null || officialLyrics.Count == 0 || LyricParser.IsPlaceholderLyrics(officialLyrics))
        {
            AppLogger.Info("LocalLyricAutoMatcher", "官方歌词为空或属于纯音乐/占位歌词，放弃匹配结果");
            return null;
        }

        bool currentIsPlaceholder = LyricParser.IsPlaceholderLyrics(currentLyrics);
        bool currentHasWordSync = LyricParser.HasWordLevelSync(currentLyrics);
        bool newHasWordSync = LyricParser.HasWordLevelSync(officialLyrics);
        bool currentHasTrans = currentLyrics.Exists(l => !string.IsNullOrWhiteSpace(l.Trans));
        bool newHasTrans = officialLyrics.Exists(l => !string.IsNullOrWhiteSpace(l.Trans));

        if (!forceMatch && currentLyrics.Count > 0 && !currentIsPlaceholder)
        {
            bool bringsWordSync = newHasWordSync && !currentHasWordSync;
            bool bringsTranslation = newHasTrans && !currentHasTrans && LyricParser.NeedsTranslation(currentLyrics);
            if (!bringsWordSync && !bringsTranslation)
            {
                AppLogger.Info("LocalLyricAutoMatcher", "官方歌词未包含逐字或有效翻译，保留现有本地内嵌/LRC歌词");
                return null;
            }
        }

        // 将结果持久化至统一歌词母本库，并建立路径与元数据关联索引
        SaveUnifiedCache(matchedSong.Mid, matchedSong.AlbumMid, matchedSong.Title, matchedSong.Artist, officialLyrics, sourceSong, playUrl);

        return (matchedSong, officialLyrics);
    }

    private static async Task<RecognitionResult?> RecognizeLocalSliceAsync(
        string audioPathOrUrl,
        double durationSeconds,
        string logTarget,
        CancellationToken cancellationToken)
    {
        var primarySamples = await AudioSliceDecoder.ExtractSlicePcmAsync(audioPathOrUrl, durationSeconds, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (primarySamples == null || primarySamples.Length < 16000 * 2)
        {
            AppLogger.Warn("LocalLyricAutoMatcher", $"音频切片提取失败或样本不足: {logTarget}");
            return null;
        }

        var primaryResult = await AudioRecognitionService.RecognizeAndMatchPcmAsync(primarySamples, cancellationToken).ConfigureAwait(false);
        if (IsConfidentMatch(primaryResult))
        {
            return primaryResult;
        }

        // 长前奏或极弱渐入场景，尝试中段 (45s) 单次兜底切片
        var retrySamples = await AudioSliceDecoder.ExtractSlicePcmAsync(audioPathOrUrl, durationSeconds, RetrySliceStartSeconds, cancellationToken).ConfigureAwait(false);
        if (retrySamples == null || retrySamples.Length < 16000 * 2)
        {
            return null;
        }

        await Task.Delay(RetryGapMs, cancellationToken).ConfigureAwait(false);
        var retryResult = await AudioRecognitionService.RecognizeAndMatchPcmAsync(retrySamples, cancellationToken).ConfigureAwait(false);
        return IsConfidentMatch(retryResult) ? retryResult : null;
    }

    private static bool IsConfidentMatch(RecognitionResult result) =>
        result.Success &&
        result.MatchedSong != null &&
        !string.IsNullOrWhiteSpace(result.MatchedSong.Mid) &&
        result.Inlier >= MinAcrInlier;

    #region 统一多级缓存存取

    public static CachedMatchedLyricData? TryGetCachedLyrics(Song song, string? playUrl = null)
    {
        // 若具有合法官方 SongMid，直接查询母本
        if (!string.IsNullOrWhiteSpace(song.Mid) &&
            !song.Mid.StartsWith("local_", StringComparison.OrdinalIgnoreCase) &&
            !song.Mid.StartsWith("webdav_", StringComparison.OrdinalIgnoreCase))
        {
            var byMid = ReadMasterCacheByMid(song.Mid);
            if (byMid != null) return byMid;
        }

        // 物理路径快表查询
        string? pathTarget = !string.IsNullOrEmpty(song.LocalFilePath)
            ? song.LocalFilePath
            : (!string.IsNullOrEmpty(song.WebDavHref) ? song.WebDavHref : playUrl);

        if (!string.IsNullOrEmpty(pathTarget))
        {
            string pathKey = ComputePathKey(pathTarget);
            string pathIndexFile = Path.Combine(s_lyricsDir, $"path_{pathKey}.txt");
            if (File.Exists(pathIndexFile))
            {
                try
                {
                    string targetMid = File.ReadAllText(pathIndexFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(targetMid))
                    {
                        var byPathMid = ReadMasterCacheByMid(targetMid);
                        if (byPathMid != null) return byPathMid;
                    }
                }
                catch { }
            }
        }

        // 元数据软索引查询 (CleanTitle + CleanArtist + 时长档)
        if (!string.IsNullOrWhiteSpace(song.Title))
        {
            string metaKey = ComputeMetaKey(song.Title, song.Artist, song.Duration);
            string metaIndexFile = Path.Combine(s_lyricsDir, $"meta_{metaKey}.txt");
            if (File.Exists(metaIndexFile))
            {
                try
                {
                    string targetMid = File.ReadAllText(metaIndexFile, Encoding.UTF8).Trim();
                    if (!string.IsNullOrEmpty(targetMid))
                    {
                        var byMetaMid = ReadMasterCacheByMid(targetMid);
                        if (byMetaMid != null) return byMetaMid;
                    }
                }
                catch { }
            }
        }

        return null;
    }

    public static CachedMatchedLyricData? ReadMasterCacheByMid(string songMid)
    {
        if (string.IsNullOrWhiteSpace(songMid)) return null;

        try
        {
            string masterFile = Path.Combine(s_lyricsDir, $"mid_{songMid}.json");
            if (File.Exists(masterFile))
            {
                string json = File.ReadAllText(masterFile, Encoding.UTF8);
                return JsonSerializer.Deserialize(json, MatchedLyricJsonContext.Default.CachedMatchedLyricData);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("LocalLyricAutoMatcher", $"ReadMasterCacheByMid failed for mid={songMid}: {ex.Message}");
        }

        return null;
    }

    public static void InvalidateCacheForSong(Song song, string? playUrl = null)
    {
        string? pathTarget = !string.IsNullOrEmpty(song.LocalFilePath)
            ? song.LocalFilePath
            : (!string.IsNullOrEmpty(song.WebDavHref) ? song.WebDavHref : playUrl);

        if (!string.IsNullOrEmpty(pathTarget))
        {
            string pathKey = ComputePathKey(pathTarget);
            string pathIndexFile = Path.Combine(s_lyricsDir, $"path_{pathKey}.txt");
            try
            {
                if (File.Exists(pathIndexFile))
                {
                    File.Delete(pathIndexFile);
                }
            }
            catch { }
        }
    }

    public static void SaveUnifiedCache(
        string songMid,
        string albumMid,
        string title,
        string artist,
        List<LyricLine> lyrics,
        Song? song = null,
        string? playUrl = null)
    {
        if (string.IsNullOrWhiteSpace(songMid) || lyrics == null || lyrics.Count == 0) return;

        try
        {
            // 写入 SongMid 母本库
            string masterFile = Path.Combine(s_lyricsDir, $"mid_{songMid}.json");
            var items = lyrics.ConvertAll(CachedLyricLineItem.FromDomain);
            var data = new CachedMatchedLyricData(songMid, albumMid, title, artist, items);
            string json = JsonSerializer.Serialize(data, MatchedLyricJsonContext.Default.CachedMatchedLyricData);
            string tmp = masterFile + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, masterFile, overwrite: true);

            // 建立物理路径快表
            string? pathTarget = song != null && !string.IsNullOrEmpty(song.LocalFilePath)
                ? song.LocalFilePath
                : (song != null && !string.IsNullOrEmpty(song.WebDavHref) ? song.WebDavHref : playUrl);

            if (!string.IsNullOrEmpty(pathTarget))
            {
                string pathKey = ComputePathKey(pathTarget);
                string pathIndexFile = Path.Combine(s_lyricsDir, $"path_{pathKey}.txt");
                File.WriteAllText(pathIndexFile, songMid, Encoding.UTF8);
            }

            // 建立元数据软索引
            string effectiveTitle = !string.IsNullOrWhiteSpace(title) ? title : (song?.Title ?? "");
            string effectiveArtist = !string.IsNullOrWhiteSpace(artist) ? artist : (song?.Artist ?? "");
            double effectiveDuration = song != null && song.Duration > 0 ? song.Duration : 0;

            if (!string.IsNullOrWhiteSpace(effectiveTitle))
            {
                string metaKey = ComputeMetaKey(effectiveTitle, effectiveArtist, effectiveDuration);
                string metaIndexFile = Path.Combine(s_lyricsDir, $"meta_{metaKey}.txt");
                File.WriteAllText(metaIndexFile, songMid, Encoding.UTF8);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("LocalLyricAutoMatcher", $"SaveUnifiedCache failed for {songMid}: {ex.Message}");
        }
    }

    internal static string ComputePathKey(string pathOrHref) =>
        CryptoHelper.ComputeMd5Hex(pathOrHref.Trim());

    internal static string ComputeMetaKey(string title, string artist, double durationSeconds)
    {
        var cleanTitle = MusicTitleHelper.CleanTrackNumberPrefix(title).Trim().ToLowerInvariant();
        var cleanArtist = (string.IsNullOrWhiteSpace(artist) || artist == "未知歌手") ? "" : artist.Trim().ToLowerInvariant();
        int bucket = durationSeconds > 0 ? (int)Math.Round(durationSeconds / 5.0) * 5 : 0;
        string raw = $"{cleanTitle}|{cleanArtist}|{bucket}";
        return CryptoHelper.ComputeMd5Hex(raw);
    }

    #endregion
}
