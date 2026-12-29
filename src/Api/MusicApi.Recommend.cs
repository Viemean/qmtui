using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Api;

public sealed partial class MusicApi
{
    /// <summary>
    /// 获取当前用户的“每日30首”个性化推荐歌曲列表。
    /// </summary>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>推荐歌曲列表；若未登录或接口无数据返回空列表。</returns>
    public static Task<List<Song>> GetDailyRecommendSongsAsync(CancellationToken ct = default) =>
        GetFeedRecommendDissSongsAsync(
            title => title.Contains("30首", StringComparison.OrdinalIgnoreCase) ||
                     title.Contains("每日30", StringComparison.OrdinalIgnoreCase) ||
                     title.Equals("每日30首", StringComparison.OrdinalIgnoreCase),
            fallbackDisstid: 0,
            songNum: 30,
            featureName: "每日30首",
            ct: ct);

    /// <summary>
    /// 获取当前用户的“百万收藏”精选推荐歌曲列表。
    /// </summary>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>推荐歌曲列表；若未登录或接口无数据返回空列表。</returns>
    public static Task<List<Song>> GetMillionRecommendSongsAsync(CancellationToken ct = default) =>
        GetFeedRecommendDissSongsAsync(
            title => title.Contains("百万", StringComparison.OrdinalIgnoreCase) ||
                     title.Equals("百万收藏", StringComparison.OrdinalIgnoreCase),
            fallbackDisstid: 211111L,
            songNum: 50,
            featureName: "百万收藏",
            ct: ct);

    private static async Task<List<Song>> GetFeedRecommendDissSongsAsync(
        Func<string, bool> cardTitleMatcher,
        long fallbackDisstid,
        int songNum,
        string featureName,
        CancellationToken ct = default)
    {
        if (!UserSession.Current.IsLoggedIn) return [];

        await LoginService.EnsureMusicKeyAsync(ct).ConfigureAwait(false);

        var uin = UserSession.Current.Uin;
        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";

        try
        {
            // 阶段一：通过推荐 Feed 获取专属歌单 ID (disstid)
            var feedPayload = $"{{\"comm\":{{\"uin\":\"{uin}\",\"format\":\"json\",\"ct\":19,\"cv\":1,\"authst\":\"\"}}," +
                $"\"feed\":{{\"module\":\"music.recommend.RecommendFeed\",\"method\":\"get_recommend_feed\"," +
                $"\"param\":{{\"direction\":0,\"page\":1,\"s_num\":0,\"v_cache\":[]}}}}}}";

            long targetDisstid = 0;
            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                req.Content = new StringContent(feedPayload, Encoding.UTF8, "application/json");
                var cookieHeader = UserSession.Current.GetCookieHeader();
                if (!string.IsNullOrEmpty(cookieHeader)) req.Headers.Add("Cookie", cookieHeader);

                using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("feed", out var feedObj) &&
                    feedObj.TryGetProperty("data", out var dataObj) &&
                    dataObj.ValueKind == JsonValueKind.Object &&
                    dataObj.TryGetProperty("v_shelf", out var shelves) &&
                    shelves.ValueKind == JsonValueKind.Array)
                {
                    foreach (var shelf in shelves.EnumerateArray())
                    {
                        if (shelf.TryGetProperty("v_niche", out var niches) && niches.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var niche in niches.EnumerateArray())
                            {
                                if (niche.TryGetProperty("v_card", out var cards) && cards.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var card in cards.EnumerateArray())
                                    {
                                        var title = card.TryGetProperty("title", out var tProp) ? tProp.GetString() ?? "" : "";
                                        if (cardTitleMatcher(title))
                                        {
                                            if (card.TryGetProperty("id", out var idProp))
                                            {
                                                if (idProp.ValueKind == JsonValueKind.Number)
                                                {
                                                    targetDisstid = idProp.GetInt64();
                                                }
                                                else if (idProp.ValueKind == JsonValueKind.String && long.TryParse(idProp.GetString(), out var parsedId))
                                                {
                                                    targetDisstid = parsedId;
                                                }
                                            }
                                            if (targetDisstid > 0) break;
                                        }
                                    }
                                }
                                if (targetDisstid > 0) break;
                            }
                        }
                        if (targetDisstid > 0) break;
                    }
                }
            }

            if (targetDisstid <= 0)
            {
                if (fallbackDisstid > 0)
                {
                    targetDisstid = fallbackDisstid;
                    AppLogger.Info("MusicApi", $"{featureName}: fallback to default disstid={fallbackDisstid}");
                }
                else
                {
                    AppLogger.Warn("MusicApi", $"{featureName}: failed to locate matching card in feed and no fallback provided.");
                    return [];
                }
            }

            AppLogger.Info("MusicApi", $"{featureName}: found disstid={targetDisstid}, requesting songlist...");

            // 阶段二：通过 uniform_get_Dissinfo 拉取该专属推荐歌单曲目
            var dissPayload = $"{{\"comm\":{{\"uin\":\"{uin}\",\"format\":\"json\",\"ct\":19,\"cv\":1,\"authst\":\"\"}}," +
                $"\"req_diss\":{{\"module\":\"music.srfDissInfo.aiDissInfo\",\"method\":\"uniform_get_Dissinfo\"," +
                $"\"param\":{{\"disstid\":{targetDisstid},\"userinfo\":1,\"tag\":1,\"song_begin\":0,\"song_num\":{songNum}}}}}}}";

            using (var req = new HttpRequestMessage(HttpMethod.Post, url))
            {
                req.Content = new StringContent(dissPayload, Encoding.UTF8, "application/json");
                var cookieHeader = UserSession.Current.GetCookieHeader();
                if (!string.IsNullOrEmpty(cookieHeader)) req.Headers.Add("Cookie", cookieHeader);

                using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("req_diss", out var dissObj) &&
                    dissObj.TryGetProperty("data", out var dissData) &&
                    dissData.ValueKind == JsonValueKind.Object &&
                    dissData.TryGetProperty("songlist", out var songArray) &&
                    songArray.ValueKind == JsonValueKind.Array)
                {
                    int initialCapacity = songArray.GetArrayLength();
                    var list = new List<Song>(initialCapacity);
                    foreach (var item in songArray.EnumerateArray())
                    {
                        var song = ParseSongFromElement(item);
                        if (song != null) list.Add(song);
                    }
                    AppLogger.Info("MusicApi", $"{featureName}: fetched {list.Count} songs");
                    return list;
                }

                return [];
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"{featureName} error", ex);
            return [];
        }
    }

    /// <summary>
    /// 获取用户“猜你喜欢”个性化电台歌曲列表。
    /// </summary>
    /// <param name="count">期望获取的单批歌曲数量，默认 25。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>电台推荐歌曲列表；若未登录或接口失败返回空列表。</returns>
    public static async Task<List<Song>> GetGuessRecommendSongsAsync(int count = 25, CancellationToken ct = default)
    {
        if (!UserSession.Current.IsLoggedIn) return [];

        await LoginService.EnsureMusicKeyAsync(ct).ConfigureAwait(false);

        var uin = UserSession.Current.Uin;
        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";

        var list = new List<Song>(count);
        var seenMids = new HashSet<string>(count, StringComparer.OrdinalIgnoreCase);
        HashSet<string> seenVersionKeys = [with(capacity: count, comparer: StringComparer.OrdinalIgnoreCase)];

        try
        {
            // 循环多批次拉取（每批次由服务端返回 5 首并排重），最多重试 8 次以凑齐推荐曲目
            int maxBatches = Math.Min(8, Math.Max(2, (count + 4) / 5 + 1));
            for (int batch = 0; batch < maxBatches && list.Count < count; batch++)
            {
                ct.ThrowIfCancellationRequested();

                var payload = $"{{\"comm\":{{\"uin\":\"{uin}\",\"format\":\"json\",\"ct\":19,\"cv\":1,\"authst\":\"\"}}," +
                    $"\"guess\":{{\"module\":\"music.radioProxy.MbTrackRadioSvr\",\"method\":\"get_radio_track\"," +
                    $"\"param\":{{\"id\":99,\"num\":5,\"from\":0,\"scene\":0,\"song_ids\":[]}}}}}}";

                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                var cookieHeader = UserSession.Current.GetCookieHeader();
                if (!string.IsNullOrEmpty(cookieHeader)) req.Headers.Add("Cookie", cookieHeader);

                using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
                var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                int batchAdded = 0;
                if (root.TryGetProperty("guess", out var guessObj) &&
                    guessObj.TryGetProperty("data", out var dataObj) &&
                    dataObj.ValueKind == JsonValueKind.Object &&
                    dataObj.TryGetProperty("tracks", out var trackArray) &&
                    trackArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in trackArray.EnumerateArray())
                    {
                        var song = ParseSongFromElement(item);
                        if (song == null || string.IsNullOrEmpty(song.Mid) || !seenMids.Add(song.Mid))
                        {
                            continue;
                        }

                        var versionKey = BuildRecommendVersionDedupKey(song);
                        if (!string.IsNullOrEmpty(versionKey) && !seenVersionKeys.Add(versionKey))
                        {
                            continue;
                        }

                        list.Add(song);
                        batchAdded++;
                    }
                }

                if (batchAdded == 0 && batch >= 2)
                {
                    break;
                }
            }

            AppLogger.Info("MusicApi", $"GetGuessRecommendSongsAsync: fetched {list.Count} songs for 猜你喜欢");
            return list;
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", "GetGuessRecommendSongsAsync error", ex);
            return list;
        }
    }

    internal static string BuildRecommendVersionDedupKey(Song song)
    {
        var normalizedTitle = NormalizeRecommendTitle(song.Title);
        var primarySinger = (song.Singers.FirstOrDefault()?.Name ?? song.Artist ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalizedTitle) || string.IsNullOrEmpty(primarySinger))
        {
            return "";
        }
        return $"{normalizedTitle}|{primarySinger}";
    }

    [GeneratedRegex(@"\s*[\(\[（【].*?[\)\]）】]\s*")]
    private static partial Regex BracketSuffixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    private static string NormalizeRecommendTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var stripped = BracketSuffixRegex().Replace(title, " ");
        return MultiWhitespaceRegex().Replace(stripped, " ").Trim().ToLowerInvariant();
    }
}
