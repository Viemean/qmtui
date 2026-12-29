using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QmTui.Models;
using QmTui.Services;
using QmTui.Utils;

namespace QmTui.Api;

public sealed partial class MusicApi
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<AudioQualityTier>> s_probedAvailableTiers = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoudnessInfo> s_probedLoudness = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (List<QualityOption> Options, DateTimeOffset CachedAt)> s_probedQualityOptions = new();
    private static readonly TimeSpan s_probedQualityCacheTtl = TimeSpan.FromMinutes(15);
    private const int MaxProbedQualityCacheEntries = 256;

    private const long VkeyExpirationSafetyMarginSec = 60;
    private const int VsIndexGalaxyV3MediaMid = 29;

    internal sealed record VkeyUrlEntry(
        string PrimaryUrl,
        IReadOnlyList<string> FallbackUrls,
        string Purl,
        long ExpiresAtMs);

    internal static string BuildBatchVkeyRequestJson(string songMid, IReadOnlyList<string> filenames, string uin)
    {
        var encodedMid = JsonEncodedText.Encode(songMid).ToString();
        var encodedUin = JsonEncodedText.Encode(uin).ToString();
        var sb = new StringBuilder(256 + filenames.Count * 48);
        sb.Append("{\"module\":\"music.vkey.GetEVkey\",\"method\":\"UrlGetVkey\",\"param\":{\"guid\":\"10000\",\"songmid\":[");
        for (int i = 0; i < filenames.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(encodedMid).Append('"');
        }
        sb.Append("],\"songtype\":[");
        for (int i = 0; i < filenames.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('0');
        }
        sb.Append("],\"uin\":\"").Append(encodedUin).Append("\",\"loginflag\":1,\"platform\":\"20\",\"filename\":[");
        for (int i = 0; i < filenames.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(JsonEncodedText.Encode(filenames[i])).Append('"');
        }
        sb.Append("],\"ctx\":1}}");
        return sb.ToString();
    }

    internal static Dictionary<int, VkeyUrlEntry> ParseBatchVkeyResponse(
        JsonElement root,
        string reqKey,
        IReadOnlyList<string> expectedPrefixes,
        long? nowMs = null)
    {
        Dictionary<int, VkeyUrlEntry> result = [];
        if (!root.TryGetProperty(reqKey, out var reqObj) ||
            !reqObj.TryGetProperty("data", out var reqData) ||
            reqData.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        List<string> sips = [];
        var sipSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void CollectSips(JsonElement data, string propName, List<string> target, HashSet<string> seen)
        {
            if (!data.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var elem in arr.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String) continue;
                var raw = elem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(raw) && seen.Add(raw))
                {
                    target.Add(raw);
                }
            }
        }

        CollectSips(reqData, "sip", sips, sipSet);
        CollectSips(reqData, "thirdip", sips, sipSet);
        if (sips.Count == 0) return result;

        long currentMs = nowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long expirationSec = ReadJsonInt64(reqData, "expiration");
        long expiresAtMs = expirationSec > VkeyExpirationSafetyMarginSec
            ? currentMs + (expirationSec - VkeyExpirationSafetyMarginSec) * 1000L
            : 0L;

        if (!reqData.TryGetProperty("midurlinfo", out var midUrlInfos) || midUrlInfos.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        var infoList = new List<JsonElement>(midUrlInfos.GetArrayLength());
        foreach (var item in midUrlInfos.EnumerateArray())
        {
            infoList.Add(item);
        }

        for (int idx = 0; idx < expectedPrefixes.Count && idx < infoList.Count; idx++)
        {
            var info = infoList[idx];
            if (info.ValueKind != JsonValueKind.Object) continue;

            var purl = info.TryGetProperty("purl", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var code = info.TryGetProperty("result", out var r) && r.TryGetInt32(out var res) ? res : 0;
            var prefix = expectedPrefixes[idx];

            bool hasValid = !string.IsNullOrWhiteSpace(purl) &&
                            purl.Length > 5 &&
                            code == 0 &&
                            purl.Contains(prefix, StringComparison.OrdinalIgnoreCase);

            // 过滤无法稳定解码的 12 声道 Q003 Vorbis 流
            if (purl != null && (purl.Contains("Q003", StringComparison.OrdinalIgnoreCase) || purl.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)))
            {
                hasValid = false;
            }

            if (hasValid && purl != null)
            {
                var trimmedPurl = purl.TrimStart('/');
                var primary = $"{sips[0].TrimEnd('/')}/{trimmedPurl}";
                List<string> fallbacks = sips.Count > 1 ? new List<string>(sips.Count - 1) : [];
                for (int s = 1; s < sips.Count; s++)
                {
                    fallbacks.Add($"{sips[s].TrimEnd('/')}/{trimmedPurl}");
                }
                result[idx] = new VkeyUrlEntry(primary, fallbacks, purl, expiresAtMs);
            }
        }

        return result;
    }

    private static bool IsProbedEntryExpired(List<QualityOption> options, DateTimeOffset cachedAt)
    {
        if (DateTimeOffset.UtcNow - cachedAt >= s_probedQualityCacheTtl)
        {
            return true;
        }
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var opt in options)
        {
            if (opt.Available && opt.ExpiresAtMs > 0 && nowMs >= opt.ExpiresAtMs)
            {
                return true;
            }
        }
        return false;
    }

    private static string BuildProbeCacheKey(string songMid, string mediaMid)
    {
        var normalizedMediaMid = string.IsNullOrEmpty(mediaMid) || mediaMid.Contains("://") || mediaMid.Contains('/')
            ? songMid
            : mediaMid;
        var uin = PlaybackCredentialsManager.GetActiveUin();
        var customFlag = PlaybackCredentialsManager.HasCustomCredentials ? "1" : "0";
        var loginFlag = UserSession.Current.IsLoggedIn ? "1" : "0";
        return $"{songMid}|{normalizedMediaMid}|{uin}|{customFlag}|{loginFlag}";
    }

    /// <summary>
    /// 获取已缓存的指定曲目响度元数据。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <returns>已缓存的 <see cref="LoudnessInfo"/>，未命中返回 <see langword="null"/>。</returns>
    public static LoudnessInfo? GetCachedLoudness(string songMid)
    {
        if (string.IsNullOrEmpty(songMid)) return null;
        return s_probedLoudness.TryGetValue(songMid, out var info) ? info : null;
    }

    /// <summary>
    /// 尝试从内存缓存中获取指定曲目已探测的完整音质选项列表。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="mediaMid">媒体文件标识，为空时使用 <paramref name="songMid"/> 兜底。</param>
    /// <param name="options">命中未过期缓存时返回浅拷贝后的音质选项列表。</param>
    /// <returns>命中有效缓存返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
    public static bool TryGetCachedProbedQualities(string songMid, string mediaMid, out List<QualityOption> options)
    {
        options = [];
        if (string.IsNullOrEmpty(songMid)) return false;

        var key = BuildProbeCacheKey(songMid, mediaMid);
        if (!s_probedQualityOptions.TryGetValue(key, out var entry)) return false;

        if (IsProbedEntryExpired(entry.Options, entry.CachedAt))
        {
            s_probedQualityOptions.TryRemove(key, out _);
            return false;
        }

        options = [.. entry.Options];
        return true;
    }

    /// <summary>
    /// 获取指定曲目已探测缓存的可用音频质量档位列表。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <returns>若已完成嗅探且有可用档位，返回已过滤的档位列表；否则返回 <see langword="null"/>。</returns>
    public static List<AudioQualityTier>? GetCachedAvailableTiers(string songMid)
    {
        if (string.IsNullOrEmpty(songMid)) return null;
        return s_probedAvailableTiers.TryGetValue(songMid, out var tiers) ? tiers : null;
    }

    /// <summary>
    /// 探测指定曲目在各音质档位下的可用状态及播放参数。
    /// </summary>
    /// <summary>
    /// 探测歌曲在各音质档位的可用性与直链地址。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="mediaMid">媒体文件标识，为空时使用 <paramref name="songMid"/> 兜底。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>各音质候选选项列表；若请求失败返回空列表。</returns>
    public static Task<List<QualityOption>> ProbeSongQualitiesAsync(string songMid, string mediaMid = "", CancellationToken ct = default)
        => ProbeSongQualitiesAsync(songMid, mediaMid, refineMetadata: true, ct);

    /// <summary>
    /// 探测歌曲在各音质档位的可用性与直链地址。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="mediaMid">媒体文件标识，为空时使用 <paramref name="songMid"/> 兜底。</param>
    /// <param name="refineMetadata">是否通过 Range/本地缓存精化规格元数据（取播放链接时可为 false 以降低延迟）。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>各音质候选选项列表；若请求失败返回空列表。</returns>
    public static async Task<List<QualityOption>> ProbeSongQualitiesAsync(string songMid, string mediaMid, bool refineMetadata, CancellationToken ct = default)
    {
        if (TryGetCachedProbedQualities(songMid, mediaMid, out var cached))
        {
            return cached;
        }

        return await ProbeSongQualitiesInternalAsync(songMid, mediaMid, canRetryWithRenew: true, refineMetadata, ct).ConfigureAwait(false);
    }

    private static async Task<List<QualityOption>> ProbeSongQualitiesInternalAsync(string songMid, string mediaMid, bool canRetryWithRenew, bool refineMetadata, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(mediaMid) || mediaMid.Contains("://") || mediaMid.Contains('/')) mediaMid = songMid;

        if (!PlaybackCredentialsManager.HasCustomCredentials)
        {
            await LoginService.EnsureMusicKeyAsync(false, ct).ConfigureAwait(false);
        }

        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";
        var uin = PlaybackCredentialsManager.GetActiveUin();
        var authst = PlaybackCredentialsManager.GetActiveAuthst();

        var requests = AudioQualityHelper.ProbeRequests;
        var filenames = new string[requests.Length];
        for (int i = 0; i < requests.Length; i++)
        {
            filenames[i] = $"{requests[i].Prefix}{mediaMid}{requests[i].Extension}";
        }

        var requestJson = new StringBuilder(1024);
        requestJson.Append("{\"comm\":{\"uin\":\"").Append(JsonEncodedText.Encode(uin))
            .Append("\",\"format\":\"json\",\"ct\":28,\"cv\":1,\"authst\":\"")
            .Append(JsonEncodedText.Encode(authst)).Append("\"},")
            .Append("\"songinfo\":{\"module\":\"music.pf_song_detail_svr\",\"method\":\"get_song_detail_yqq\",\"param\":{\"song_mid\":\"")
            .Append(JsonEncodedText.Encode(songMid)).Append("\"}},\"req_vkey\":")
            .Append(BuildBatchVkeyRequestJson(songMid, filenames, uin))
            .Append('}');
        var jsonPayload = requestJson.ToString();

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
            req.Headers.Referrer = new Uri("https://y.qq.com/");

            var cookieHeader = PlaybackCredentialsManager.GetActiveCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var respStr = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(respStr);
            if (!string.IsNullOrEmpty(songMid) &&
                doc.RootElement.TryGetProperty("songinfo", out var songInfoElem) &&
                songInfoElem.TryGetProperty("data", out var songDataElem) &&
                songDataElem.TryGetProperty("track_info", out var trackInfoElem))
            {
                var probedLoudness = ParseLoudnessInfo(trackInfoElem);
                if (probedLoudness != null)
                {
                    if (s_probedLoudness.Count >= MaxProbedQualityCacheEntries * 4)
                    {
                        s_probedLoudness.Clear();
                    }
                    s_probedLoudness[songMid] = probedLoudness;
                }
            }

            VkeyUrlEntry? galaxyV3PremiumFallback = null;
            if (TryGetGalaxyV3PremiumMediaMid(doc.RootElement, out var v3MediaMid) && !string.IsNullOrEmpty(v3MediaMid))
            {
                galaxyV3PremiumFallback = await FetchSingleVkeyEntryAsync(songMid, v3MediaMid, "Q000", ".flac", uin, authst, cookieHeader, ct).ConfigureAwait(false);
            }

            var options = ParseProbedQualities(doc.RootElement, requests, galaxyV3PremiumFallback);

            if (canRetryWithRenew && UserSession.Current.IsLoggedIn && !PlaybackCredentialsManager.HasCustomCredentials)
            {
                var hasVipSource = options.Any(o => AudioQualityHelper.IsVipTier(o.Tier) && o.FileSizeBytes > 0);
                var hasVipUrl = options.Any(o => AudioQualityHelper.IsVipTier(o.Tier) && o.Available);
                if (hasVipSource && !hasVipUrl)
                {
                    AppLogger.Info("MusicApi", "ProbeSongQualities: VIP audio tracks exist but no valid VIP URL obtained, attempting token renewal...");
                    var renewed = await LoginService.EnsureMusicKeyAsync(forceRefresh: true, ct).ConfigureAwait(false);
                    if (renewed)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await RefreshCurrentUserProfileAsync().ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }, CancellationToken.None);
                        return await ProbeSongQualitiesInternalAsync(songMid, mediaMid, canRetryWithRenew: false, refineMetadata, ct).ConfigureAwait(false);
                    }
                }
            }

            if (refineMetadata)
            {
                await RefineQualityMetadataAsync(options, doc.RootElement, songMid, ct).ConfigureAwait(false);
            }

            var validTiers = options
                .Where(o => o.Available)
                .Select(o => o.Tier)
                .ToList();
            if (validTiers.Count > 0 && !string.IsNullOrEmpty(songMid))
            {
                s_probedAvailableTiers[songMid] = validTiers;
            }

            if (refineMetadata && validTiers.Count > 0 && !string.IsNullOrEmpty(songMid))
            {
                if (s_probedQualityOptions.Count >= MaxProbedQualityCacheEntries)
                {
                    s_probedQualityOptions.Clear();
                }
                s_probedQualityOptions[BuildProbeCacheKey(songMid, mediaMid)] = ([.. options], DateTimeOffset.UtcNow);
            }

            return options;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", "ProbeSongQualitiesAsync exception", ex);
            var options = new List<QualityOption>(AudioQualityHelper.SelectionOrder.Count);
            foreach (var tier in AudioQualityHelper.SelectionOrder)
            {
                options.Add(new QualityOption(tier, AudioQualityHelper.GetBadge(tier), AudioQualityHelper.GetQualityName(tier), AudioQualityHelper.GetDefaultSpec(tier), "", false));
            }
            return options;
        }
    }

    private static bool TryGetGalaxyV3PremiumMediaMid(JsonElement root, out string? v3MediaMid)
    {
        v3MediaMid = null;
        if (!root.TryGetProperty("songinfo", out var songInfoObj) ||
            !songInfoObj.TryGetProperty("data", out var songData) ||
            !songData.TryGetProperty("track_info", out var trackInfo))
        {
            return false;
        }

        long galaxyStereoLegacySize = 0;
        long galaxyV3StereoSize = 0;
        if (trackInfo.TryGetProperty("file", out var fileObj) &&
            fileObj.TryGetProperty("size_new", out var sizeNew) &&
            sizeNew.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var elem in sizeNew.EnumerateArray())
            {
                if (idx == 1 && elem.TryGetInt64(out var s1)) galaxyStereoLegacySize = s1;
                else if (idx == 8 && elem.TryGetInt64(out var s8)) galaxyV3StereoSize = s8;
                idx++;
                if (idx > 8) break;
            }
        }

        if (galaxyStereoLegacySize > 0 || galaxyV3StereoSize <= 0)
        {
            return false;
        }

        if (trackInfo.TryGetProperty("vs", out var vsArr) &&
            vsArr.ValueKind == JsonValueKind.Array &&
            vsArr.GetArrayLength() > VsIndexGalaxyV3MediaMid)
        {
            var candidate = vsArr[VsIndexGalaxyV3MediaMid].GetString()?.Trim();
            if (!string.IsNullOrEmpty(candidate))
            {
                v3MediaMid = candidate;
                return true;
            }
        }
        return false;
    }

    private static async Task<VkeyUrlEntry?> FetchSingleVkeyEntryAsync(
        string songMid,
        string mediaMid,
        string prefix,
        string extension,
        string uin,
        string authst,
        string? cookieHeader,
        CancellationToken ct)
    {
        try
        {
            var payload = $"{{\"comm\":{{\"uin\":\"{JsonEncodedText.Encode(uin)}\",\"format\":\"json\",\"ct\":28,\"cv\":1,\"authst\":\"{JsonEncodedText.Encode(authst)}\"}},\"req_single\":{BuildBatchVkeyRequestJson(songMid, [$"{prefix}{mediaMid}{extension}"], uin)}}}";
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
            req.Headers.Referrer = new Uri("https://y.qq.com/");
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var respStr = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(respStr);
            var parsed = ParseBatchVkeyResponse(doc.RootElement, "req_single", [prefix]);
            return parsed.TryGetValue(0, out var entry) ? entry : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MusicApi", $"FetchSingleVkeyEntryAsync failed for songMid={songMid}, prefix={prefix}: {ex.Message}");
            return null;
        }
    }

    internal static List<QualityOption> ParseProbedQualities(
        JsonElement root,
        (string Key, AudioQualityTier Tier, string Prefix, string Extension)[] requests,
        VkeyUrlEntry? galaxyV3PremiumFallback = null)
    {
        long interval = 0;
        long[] sizeNew = [];
        long hiresRaw = 0;
        long flacSize = 0;
        long size320 = 0;
        long size128 = 0;
        int hiresSample = 0;
        int hiresBitdepth = 0;
        bool hasFileObj = false;
        bool usesGalaxyV3StereoFallback = false;

        if (root.TryGetProperty("songinfo", out var songInfoObj) &&
            songInfoObj.TryGetProperty("data", out var songData) &&
            songData.TryGetProperty("track_info", out var trackInfo))
        {
            if (trackInfo.TryGetProperty("interval", out var intervalProp)) intervalProp.TryGetInt64(out interval);
            if (trackInfo.TryGetProperty("file", out var fileObj))
            {
                hasFileObj = true;
                if (fileObj.TryGetProperty("size_new", out var values) && values.ValueKind == JsonValueKind.Array)
                {
                    sizeNew = values.EnumerateArray()
                        .Select(value => value.TryGetInt64(out var size) ? size : 0)
                        .ToArray();
                }

                hiresRaw = ReadJsonInt64(fileObj, "size_hires");
                if (hiresRaw == 0) hiresRaw = ReadJsonInt64(fileObj, "size_96flac");
                if (hiresRaw == 0) hiresRaw = ReadJsonInt64(fileObj, "size_24bit");

                flacSize = ReadJsonInt64(fileObj, "size_flac");
                if (flacSize == 0) flacSize = GetArrayValue(sizeNew, 12);

                size320 = ReadJsonInt64(fileObj, "size_320mp3");
                if (size320 == 0) size320 = GetArrayValue(sizeNew, 3);

                size128 = ReadJsonInt64(fileObj, "size_128mp3");

                hiresSample = (int)ReadJsonInt64(fileObj, "hires_sample");
                hiresBitdepth = (int)ReadJsonInt64(fileObj, "hires_bitdepth");
            }
        }

        var isTrueHiRes = hiresRaw > 0 || hiresSample > 48000 || hiresBitdepth > 16;
        var hiResSize = isTrueHiRes ? (hiresRaw > 0 ? hiresRaw : flacSize) : 0L;

        var premiumSize = GetArrayValue(sizeNew, 1);
        if (premiumSize <= 0 && GetArrayValue(sizeNew, 8) > 0 && galaxyV3PremiumFallback != null)
        {
            premiumSize = GetArrayValue(sizeNew, 8);
            usesGalaxyV3StereoFallback = true;
        }

        var sizeByTier = new Dictionary<AudioQualityTier, long>
        {
            [AudioQualityTier.Master] = GetArrayValue(sizeNew, 0),
            [AudioQualityTier.Atmos] = GetArrayValue(sizeNew, 2),
            [AudioQualityTier.Premium] = premiumSize,
            [AudioQualityTier.HiRes] = hiResSize,
            [AudioQualityTier.SQ] = flacSize,
            [AudioQualityTier.HQ] = size320,
            [AudioQualityTier.Standard] = size128
        };

        var hasBatchVkey = root.TryGetProperty("req_vkey", out _);
        Dictionary<int, VkeyUrlEntry>? batchEntries = hasBatchVkey
            ? ParseBatchVkeyResponse(root, "req_vkey", requests.Select(r => r.Prefix).ToArray())
            : null;

        VkeyUrlEntry? ExtractLegacyEntry(string reqKey, string prefix)
        {
            if (root.TryGetProperty(reqKey, out var reqObj) &&
                reqObj.TryGetProperty("data", out var data))
            {
                string? sip = null;
                if (data.TryGetProperty("sip", out var sips) && sips.ValueKind == JsonValueKind.Array && sips.GetArrayLength() > 0)
                {
                    sip = sips[0].GetString();
                }

                if (data.TryGetProperty("midurlinfo", out var midUrlInfo) &&
                    midUrlInfo.ValueKind == JsonValueKind.Array &&
                    midUrlInfo.GetArrayLength() > 0)
                {
                    var info = midUrlInfo[0];
                    var purl = info.TryGetProperty("purl", out var p) ? p.GetString() : null;
                    var result = info.TryGetProperty("result", out var r) && r.TryGetInt32(out var res) ? res : 0;

                    var hasValid = !string.IsNullOrWhiteSpace(purl) &&
                                   purl.Length > 5 &&
                                   result == 0 &&
                                   !string.IsNullOrEmpty(sip) &&
                                   purl.Contains(prefix, StringComparison.OrdinalIgnoreCase);

                    // 过滤无法稳定解码的 12 声道 Q003 Vorbis 流
                    if (purl != null && (purl.Contains("Q003", StringComparison.OrdinalIgnoreCase) || purl.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)))
                    {
                        hasValid = false;
                    }

                    if (hasValid && purl != null)
                    {
                        return new VkeyUrlEntry(sip + purl, [], purl, 0);
                    }
                }
            }
            return null;
        }

        var options = new List<QualityOption>(requests.Length);
        for (int reqIdx = 0; reqIdx < requests.Length; reqIdx++)
        {
            var request = requests[reqIdx];
            VkeyUrlEntry? entry;
            if (request.Tier == AudioQualityTier.Premium && usesGalaxyV3StereoFallback)
            {
                entry = galaxyV3PremiumFallback;
            }
            else if (batchEntries != null)
            {
                batchEntries.TryGetValue(reqIdx, out entry);
            }
            else
            {
                entry = ExtractLegacyEntry(request.Key, request.Prefix);
            }

            var playUrl = entry?.PrimaryUrl;
            var hasValidUrl = !string.IsNullOrEmpty(playUrl);
            var size = sizeByTier.GetValueOrDefault(request.Tier, 0L);

            bool available;
            if (hasFileObj)
            {
                if (request.Tier == AudioQualityTier.HiRes)
                {
                    available = isTrueHiRes && size > 0 && hasValidUrl;
                }
                else
                {
                    available = size > 0 && hasValidUrl;
                }
            }
            else
            {
                available = hasValidUrl;
            }

            var spec = AudioQualityHelper.GetDefaultSpec(request.Tier);
            if (request.Tier == AudioQualityTier.HiRes && (hiresSample > 0 || hiresBitdepth > 0))
            {
                var depth = hiresBitdepth > 0 ? hiresBitdepth : 24;
                var rate = hiresSample > 0 ? hiresSample / 1000 : 96;
                spec = $"{depth}bit / {rate}kHz";
            }
            else if (request.Tier == AudioQualityTier.Master && (hiresSample > 0 || hiresBitdepth > 0))
            {
                var depth = hiresBitdepth > 0 ? hiresBitdepth : 24;
                var rate = hiresSample > 0 ? hiresSample / 1000 : 192;
                spec = $"{depth}bit / {rate}kHz";
            }

            var bitrate = size > 0 && interval > 0
                ? $"{(long)Math.Round((size * 8.0) / interval / 1000.0)}kbps"
                : "";

            options.Add(new QualityOption(
                request.Tier,
                AudioQualityHelper.GetBadge(request.Tier),
                AudioQualityHelper.GetQualityName(request.Tier),
                spec,
                bitrate,
                available,
                available ? playUrl : null,
                size,
                available && entry != null && entry.FallbackUrls.Count > 0 ? entry.FallbackUrls : null,
                available && entry != null ? entry.ExpiresAtMs : 0));
        }

        return options;
    }

    /// <summary>
    /// 补充完善音质候选项的元数据大小与时长信息。
    /// </summary>
    private static async Task RefineQualityMetadataAsync(List<QualityOption> options, JsonElement root, string songMid, CancellationToken ct)
    {
        long interval = 0;
        long flacSize = 0;
        if (root.TryGetProperty("songinfo", out var si) &&
            si.TryGetProperty("data", out var sd) &&
            sd.TryGetProperty("track_info", out var ti))
        {
            if (ti.TryGetProperty("interval", out var iv)) iv.TryGetInt64(out interval);
            if (ti.TryGetProperty("file", out var fi) && fi.TryGetProperty("size_flac", out var sf)) sf.TryGetInt64(out flacSize);
        }

        List<Task> tasks = [];
        for (int i = 0; i < options.Count; i++)
        {
            var index = i;
            var opt = options[index];
            if (!opt.Available) continue;

            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    var ext = AudioQualityHelper.GetExtension(opt.Tier);
                    string? newSpec = null;
                    long realSize = opt.FileSizeBytes;

                    // 优先检查本地磁盘缓存
                    if (!string.IsNullOrEmpty(songMid))
                    {
                        var localCached = AudioCacheService.GetCachedAudioPath(songMid, opt.Tier);
                        if (!string.IsNullOrEmpty(localCached) && File.Exists(localCached))
                        {
                            var fi = new FileInfo(localCached);
                            if (realSize <= 0 && fi.Length > 0)
                            {
                                realSize = fi.Length;
                            }

                            if (ext == ".flac" && fi.Length >= 42)
                            {
                                using var fs = File.OpenRead(localCached);
                                var buf = new byte[42];
                                int read = await fs.ReadAsync(buf.AsMemory(0, 42), ct).ConfigureAwait(false);
                                if (read == 42 && AudioQualityHelper.TryParseFlacStreamInfo(buf, out var sr, out var bps, out var ch))
                                {
                                    newSpec = AudioQualityHelper.FormatAudioSpec(sr, bps, ch, opt.Tier);
                                }
                            }
                            else if (ext == ".ogg" && fi.Length >= 32)
                            {
                                using var fs = File.OpenRead(localCached);
                                var readLen = (int)Math.Min(fi.Length, 256);
                                var buf = new byte[readLen];
                                int read = await fs.ReadAsync(buf.AsMemory(0, readLen), ct).ConfigureAwait(false);
                                if (read > 0 && AudioQualityHelper.TryParseOggVorbisInfo(buf.AsSpan(0, read), out var sr, out var bps, out var ch))
                                {
                                    newSpec = AudioQualityHelper.FormatAudioSpec(sr, bps, ch, opt.Tier);
                                }
                            }
                        }
                    }

                    // 若本地未命中规格且存在播放直链，通过 Range 头部嗅探（支持多 CDN 回退）
                    string? activePlayUrl = opt.PlayUrl;
                    if (newSpec == null && !string.IsNullOrEmpty(activePlayUrl))
                    {
                        var candidates = BuildCandidateUrls(activePlayUrl, opt.FallbackUrls);
                        foreach (var candidateUrl in candidates)
                        {
                            var probeResult = await TryProbeAudioRangeAsync(candidateUrl, ext, ct).ConfigureAwait(false);
                            if (probeResult != null)
                            {
                                activePlayUrl = candidateUrl;
                                if (probeResult.Value.SampleRate > 0 || probeResult.Value.Channels > 0)
                                {
                                    newSpec = AudioQualityHelper.FormatAudioSpec(
                                        probeResult.Value.SampleRate,
                                        probeResult.Value.BitsPerSample,
                                        probeResult.Value.Channels,
                                        opt.Tier);
                                }
                                if (realSize <= 0 && probeResult.Value.TotalLength > 0)
                                {
                                    realSize = probeResult.Value.TotalLength;
                                }
                                break;
                            }
                        }
                    }

                    // 兜底处理：若仍未获取到有效文件大小且有直链，使用 HEAD 请求探测 Content-Length（支持多 CDN 回退）
                    bool needsSizeCorrection = (opt.Tier == AudioQualityTier.HiRes && (realSize <= 0 || (flacSize > 0 && realSize <= flacSize)))
                                               || realSize <= 0;
                    if (needsSizeCorrection && !string.IsNullOrEmpty(activePlayUrl))
                    {
                        var candidates = BuildCandidateUrls(activePlayUrl, opt.FallbackUrls);
                        foreach (var candidateUrl in candidates)
                        {
                            var fetchedLength = await TryFetchContentLengthAsync(candidateUrl, ct).ConfigureAwait(false);
                            if (fetchedLength > 0)
                            {
                                activePlayUrl = candidateUrl;
                                realSize = fetchedLength;
                                break;
                            }
                        }
                    }

                    // 组装更新后的 QualityOption
                    var updated = opt;
                    if (!string.Equals(activePlayUrl, opt.PlayUrl, StringComparison.Ordinal))
                    {
                        updated = updated with { PlayUrl = activePlayUrl };
                    }
                    if (realSize > 0 && realSize != opt.FileSizeBytes)
                    {
                        var bitrate = opt.BitrateInfo;
                        if (interval > 0)
                        {
                            bitrate = $"{(long)Math.Round((realSize * 8.0) / interval / 1000.0)}kbps";
                        }
                        updated = updated with { FileSizeBytes = realSize, BitrateInfo = bitrate };
                    }
                    if (!string.IsNullOrEmpty(newSpec) && newSpec != opt.Spec)
                    {
                        updated = updated with { Spec = newSpec };
                    }

                    lock (options)
                    {
                        options[index] = updated;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("MusicApi", $"Failed to refine metadata for tier {opt.Tier}: {ex.Message}");
                }
            }, ct));
        }

        if (tasks.Count > 0)
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
    }

    private static async Task<(int SampleRate, int BitsPerSample, int Channels, long TotalLength)?> TryProbeAudioRangeAsync(string url, string extension, CancellationToken ct)
    {
        try
        {
            long rangeEnd = extension switch
            {
                ".flac" => 41,
                ".ogg" => 255,
                _ => 0
            };
            if (rangeEnd == 0) return null;

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, rangeEnd);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            using var resp = await s_httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            long totalLength = 0;
            if (resp.Content.Headers.ContentRange?.Length is { } len && len > 0)
            {
                totalLength = len;
            }

            int bufferSize = (int)(rangeEnd + 1);
            var buffer = new byte[bufferSize];
            using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            int totalRead = 0;
            while (totalRead < bufferSize)
            {
                int r = await stream.ReadAsync(buffer.AsMemory(totalRead, bufferSize - totalRead), cts.Token).ConfigureAwait(false);
                if (r <= 0) break;
                totalRead += r;
            }

            var span = buffer.AsSpan(0, totalRead);
            if (extension == ".flac")
            {
                if (totalRead >= 42 && AudioQualityHelper.TryParseFlacStreamInfo(span, out var sampleRate, out var bitsPerSample, out var channels))
                {
                    return (sampleRate, bitsPerSample, channels, totalLength);
                }
            }
            else if (extension == ".ogg")
            {
                if (totalRead >= 32 && AudioQualityHelper.TryParseOggVorbisInfo(span, out var sampleRate, out var bitsPerSample, out var channels))
                {
                    return (sampleRate, bitsPerSample, channels, totalLength);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MusicApi", $"TryProbeAudioRangeAsync error for {url}: {ex.Message}");
        }
        return null;
    }

    private static async Task<long> TryFetchContentLengthAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.TryAddWithoutValidation("Referer", "https://y.qq.com/");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            using var resp = await s_httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentLength is { } cl && cl > 0)
            {
                return cl;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MusicApi", $"Failed to fetch Content-Length for {url}: {ex.Message}");
        }
        return 0;
    }

    private static List<string> BuildCandidateUrls(string primaryUrl, IReadOnlyList<string>? fallbackUrls)
    {
        var list = new List<string>(1 + (fallbackUrls?.Count ?? 0)) { primaryUrl };
        if (fallbackUrls != null)
        {
            foreach (var fb in fallbackUrls)
            {
                if (!string.IsNullOrEmpty(fb) && !string.Equals(fb, primaryUrl, StringComparison.Ordinal))
                {
                    list.Add(fb);
                }
            }
        }
        return list;
    }

    /// <summary>
    /// 根据用户指定或偏好的音质获取直链与过期信息，支持梯度回退。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="mediaMid">媒体文件标识，为空时使用 <paramref name="songMid"/> 兜底。</param>
    /// <param name="preferred">首选期望的目标音质档位。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>解析结果，包含主直链、音质徽标、最终档位、备用 CDN 列表与过期毫秒时间戳。</returns>
    public static async Task<(string? Url, string Quality, AudioQualityTier Tier, IReadOnlyList<string> FallbackUrls, long ExpiresAtMs)> GetPlayUrlDetailForTierAsync(
        string songMid,
        string mediaMid = "",
        AudioQualityTier preferred = AudioQualityTier.SQ,
        CancellationToken ct = default)
    {
        var options = await ProbeSongQualitiesAsync(songMid, mediaMid, refineMetadata: false, ct).ConfigureAwait(false);

        var target = options.FirstOrDefault(o => o.Tier == preferred && o.Available);
        if (target != null && !string.IsNullOrEmpty(target.PlayUrl))
        {
            RememberPlayReportVkey(songMid, target.PlayUrl, target.ExpiresAtMs);
            return (target.PlayUrl, target.Badge, target.Tier, target.FallbackUrls ?? [], target.ExpiresAtMs);
        }

        foreach (var tier in AudioQualityHelper.GetFallbackTiers(preferred))
        {
            var opt = options.FirstOrDefault(o => o.Tier == tier && o.Available);
            if (opt != null && !string.IsNullOrEmpty(opt.PlayUrl))
            {
                RememberPlayReportVkey(songMid, opt.PlayUrl, opt.ExpiresAtMs);
                return (opt.PlayUrl, opt.Badge, opt.Tier, opt.FallbackUrls ?? [], opt.ExpiresAtMs);
            }
        }

        var anyAvailable = options.FirstOrDefault(o => o.Available && !string.IsNullOrEmpty(o.PlayUrl));
        if (anyAvailable != null)
        {
            RememberPlayReportVkey(songMid, anyAvailable.PlayUrl, anyAvailable.ExpiresAtMs);
            return (anyAvailable.PlayUrl, anyAvailable.Badge, anyAvailable.Tier, anyAvailable.FallbackUrls ?? [], anyAvailable.ExpiresAtMs);
        }

        return (null, "无音源", AudioQualityTier.Standard, [], 0);
    }

    /// <summary>
    /// 根据用户指定或偏好的音质获取直链，支持梯度回退。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="mediaMid">媒体文件标识，为空时使用 <paramref name="songMid"/> 兜底。</param>
    /// <param name="preferred">首选期望的目标音质档位。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>三元组：Url 为直链地址（无音源时为 <see langword="null"/>），Quality 为音质徽标名称，Tier 为最终匹配的音质档位。</returns>
    public static async Task<(string? Url, string Quality, AudioQualityTier Tier)> GetPlayUrlForTierAsync(string songMid, string mediaMid = "", AudioQualityTier preferred = AudioQualityTier.SQ, CancellationToken ct = default)
    {
        var (url, quality, tier, _, _) = await GetPlayUrlDetailForTierAsync(songMid, mediaMid, preferred, ct).ConfigureAwait(false);
        return (url, quality, tier);
    }
    private static long ReadJsonInt64(JsonElement source, string property) =>
        source.TryGetProperty(property, out var value) && value.TryGetInt64(out var number) ? number : 0;

    private static long GetArrayValue(long[] source, int index) =>
        index >= 0 && index < source.Length ? source[index] : 0;

    private static string GetQualityName(AudioQualityTier tier) => AudioQualityHelper.GetQualityName(tier);


    /// <summary>
    /// 获取歌曲直链播放 URL 与对应音质档位（自动读取用户偏好音质）。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="mediaMid">媒体文件标识，为空时使用 <paramref name="songMid"/> 兜底。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>二元组：Url 为直链地址（无音源时为 <see langword="null"/>），Quality 为音质名称。</returns>
    public static async Task<(string? Url, string Quality)> GetPlayUrlWithQualityAsync(string songMid, string mediaMid = "", CancellationToken ct = default)
    {
        var preferredTier = AudioQualityHelper.Parse(UserSession.Current.PreferredQuality);
        var (url, qName, _) = await GetPlayUrlForTierAsync(songMid, mediaMid, preferredTier, ct).ConfigureAwait(false);
        return (url, qName);
    }

    /// <summary>
    /// 获取歌曲直链播放 URL。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>音频播放直链；无音源可用时返回 <see langword="null"/>。</returns>
    public static async Task<string?> GetPlayUrlAsync(string songMid, CancellationToken ct = default)
    {
        var (url, _) = await GetPlayUrlWithQualityAsync(songMid, songMid, ct).ConfigureAwait(false);
        return url;
    }

    /// <summary>
    /// 根据歌曲 mid 查询解析对应的数值型 songId。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>若解析成功返回对应的数值型标识；若解析失败或未匹配返回 0。</returns>
    public static async Task<long> ResolveSongIdAsync(string songMid, CancellationToken ct = default)
    {
        try
        {
            var uin = string.IsNullOrEmpty(UserSession.Current.Uin) ? "0" : UserSession.Current.Uin;
            var authst = UserSession.Current.MusicKey ?? "";
            var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";
            var escapedUin = JsonEncodedText.Encode(uin).ToString();
            var escapedAuthst = JsonEncodedText.Encode(authst).ToString();
            var escapedMid = JsonEncodedText.Encode(songMid).ToString();
            var payload = $"{{\"comm\":{{\"uin\":\"{escapedUin}\",\"format\":\"json\",\"ct\":28,\"cv\":1,\"authst\":\"{escapedAuthst}\",\"tmeAppID\":\"qqmusic\"}}," +
                $"\"songinfo\":{{\"module\":\"music.pf_song_detail_svr\",\"method\":\"get_song_detail_yqq\",\"param\":{{\"song_mid\":\"{escapedMid}\"}}}}}}";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
            req.Headers.Referrer = new Uri("https://y.qq.com/");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader)) req.Headers.Add("Cookie", cookieHeader);

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("songinfo", out var songInfoObj) &&
                songInfoObj.TryGetProperty("data", out var songData) &&
                songData.TryGetProperty("track_info", out var trackInfo) &&
                trackInfo.TryGetProperty("id", out var idProp) &&
                idProp.ValueKind == JsonValueKind.Number)
            {
                var id = idProp.GetInt64();
                AppLogger.Info("MusicApi", $"ResolveSongIdAsync: mid={songMid} resolved to id={id}");
                return id;
            }
            AppLogger.Warn("MusicApi", $"ResolveSongIdAsync: track_info.id not found in response for mid={songMid}: {json}");
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"ResolveSongIdAsync error for {songMid}", ex);
        }
        return 0;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_visualMidCache = new();

    /// <summary>
    /// 获取单曲专属视觉封面标识（track_info.vs[1]）。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>封面视觉标识；若无专属封面或查询失败返回 <see langword="null"/>。</returns>
    public static async Task<string?> GetSongVisualMidAsync(string songMid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(songMid)) return null;
        if (s_visualMidCache.TryGetValue(songMid, out var cached)) return cached;

        try
        {
            var uin = string.IsNullOrEmpty(UserSession.Current.Uin) ? "0" : UserSession.Current.Uin;
            var authst = UserSession.Current.MusicKey ?? "";
            var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";
            var escapedUin = JsonEncodedText.Encode(uin).ToString();
            var escapedAuthst = JsonEncodedText.Encode(authst).ToString();
            var escapedMid = JsonEncodedText.Encode(songMid).ToString();
            var payload = $"{{\"comm\":{{\"uin\":\"{escapedUin}\",\"format\":\"json\",\"ct\":28,\"cv\":1,\"authst\":\"{escapedAuthst}\",\"tmeAppID\":\"qqmusic\"}}," +
                $"\"songinfo\":{{\"module\":\"music.pf_song_detail_svr\",\"method\":\"get_song_detail_yqq\",\"param\":{{\"song_mid\":\"{escapedMid}\"}}}}}}";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
            req.Headers.Referrer = new Uri("https://y.qq.com/");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader)) req.Headers.Add("Cookie", cookieHeader);

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("songinfo", out var songInfoObj) &&
                songInfoObj.TryGetProperty("data", out var songData) &&
                songData.TryGetProperty("track_info", out var trackInfo) &&
                trackInfo.TryGetProperty("vs", out var vsProp) &&
                vsProp.ValueKind == JsonValueKind.Array)
            {
                var vsList = new List<string>(vsProp.GetArrayLength());
                foreach (var v in vsProp.EnumerateArray())
                {
                    vsList.Add(v.GetString() ?? "");
                }

                // 规范定义：vs[1] 恒定为 Single 主视觉封面 MID
                string? visualMid = null;
                if (vsList.Count > 1 && !string.IsNullOrWhiteSpace(vsList[1]))
                {
                    visualMid = vsList[1];
                }
                else
                {
                    visualMid = vsList.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
                }

                if (!string.IsNullOrWhiteSpace(visualMid))
                {
                    s_visualMidCache[songMid] = visualMid;
                    return visualMid;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"GetSongVisualMidAsync error for {songMid}", ex);
        }
        return null;
    }

    /// <summary>
    /// 获取同步 LRC 歌词与翻译（解析 Base64 并进行双语时间轴对齐）。
    /// </summary>
    /// <param name="songMid">歌曲唯一字符串标识。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>对齐后的歌词行列表；若无歌词返回包含提示行的列表。</returns>
    public static async Task<List<LyricLine>> GetLyricsAsync(string songMid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(songMid))
        {
            return [new LyricLine(TimeSpan.Zero, "暂无歌词")];
        }

        List<LyricLine>? fallbackCached = null;

        // 优先读取统一母本缓存 (mid_<songMid>.json)
        var masterCached = LocalLyricAutoMatcher.ReadMasterCacheByMid(songMid);
        if (masterCached != null && masterCached.Lines.Count > 0)
        {
            var domainLines = masterCached.Lines.ConvertAll(l => l.ToDomain());
            if (LyricParser.HasWordLevelSync(domainLines))
            {
                return domainLines;
            }
            fallbackCached ??= domainLines;
        }

        // 兼容读取旧版 MetadataCacheService 缓存
        var cached = MetadataCacheService.GetLyrics(songMid);
        if (cached != null && cached.Count > 0)
        {
            if (LyricParser.HasWordLevelSync(cached))
            {
                return cached;
            }
            fallbackCached ??= cached;
        }

        try
        {
            // 调用 PlayLyricInfo 接口以获取原生原文与翻译歌词（启用 qrc 与 crypt 逐字歌词）
            var jsonPayload = $"{{\"comm\":{{\"ct\":24,\"cv\":0}},\"playLyricInfo\":{{\"module\":\"music.musichallSong.PlayLyricInfo\",\"method\":\"GetPlayLyricInfo\",\"param\":{{\"songMID\":\"{songMid}\",\"songID\":0,\"qrc\":1,\"trans\":1,\"roma\":1,\"isHQ\":1,\"crypt\":1}}}}}}";

            using var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
            using var resp = await s_httpClient.PostAsync("https://u.y.qq.com/cgi-bin/musicu.fcg", content, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("playLyricInfo", out var info) &&
                info.TryGetProperty("data", out var data))
            {
                var lyricField = data.TryGetProperty("lyric", out var l) ? l.GetString() : null;
                var transField = data.TryGetProperty("trans", out var t) ? t.GetString() : null;

                string rawLyric = "";
                string rawTrans = "";

                if (!string.IsNullOrWhiteSpace(lyricField))
                {
                    if (lyricField.Length > 100 && IsAllHex(lyricField))
                    {
                        rawLyric = QrcDecoder.DecodeQrc(lyricField);
                    }
                    if (string.IsNullOrWhiteSpace(rawLyric))
                    {
                        rawLyric = LyricParser.DecodeBase64(lyricField);
                    }
                }

                if (!string.IsNullOrWhiteSpace(transField))
                {
                    if (transField.Length > 100 && IsAllHex(transField))
                    {
                        rawTrans = QrcDecoder.DecodeQrc(transField);
                    }
                    if (string.IsNullOrWhiteSpace(rawTrans))
                    {
                        rawTrans = LyricParser.DecodeBase64(transField);
                    }
                }

                if (!string.IsNullOrWhiteSpace(rawLyric))
                {
                    var merged = LyricParser.MergeLyrics(rawLyric, rawTrans);
                    MetadataCacheService.SaveLyrics(songMid, merged);
                    LocalLyricAutoMatcher.SaveUnifiedCache(songMid, "", "", "", merged);
                    return merged;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", "GetLyricsAsync PlayLyricInfo error, falling back", ex);
        }

        // 兜底备用：传统 fcg_query_lyric_new.fcg 接口
        try
        {
            var url = $"https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid={songMid}&format=json&nobase64=1";
            var json = await s_httpClient.GetStringAsync(url, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("lyric", out var lyricElem))
            {
                var rawLrc = lyricElem.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(rawLrc))
                {
                    var merged = LyricParser.MergeLyrics(rawLrc, "");
                    MetadataCacheService.SaveLyrics(songMid, merged);
                    LocalLyricAutoMatcher.SaveUnifiedCache(songMid, "", "", "", merged);
                    return merged;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Warn("MusicApi.Playback", $"GetLyricsAsync failed for mid={songMid}: {ex.Message}");
        }

        return fallbackCached ?? [new LyricLine(TimeSpan.Zero, "暂无歌词")];
    }

    private static bool IsAllHex(ReadOnlySpan<char> span)
    {
        foreach (var c in span)
        {
            if (!char.IsAsciiHexDigit(c)) return false;
        }
        return true;
    }
}
