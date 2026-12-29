using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Api;

public sealed partial class MusicApi
{
    /// <summary>
    /// 获取用户云端收藏的专辑列表
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>收藏专辑列表。</returns>
    public static async Task<List<Album>> GetFavoriteAlbumsAsync(CancellationToken ct = default)
    {
        if (!UserSession.Current.IsLoggedIn) return [];

        await LoginService.EnsureMusicKeyAsync(ct).ConfigureAwait(false);

        var uin = UserSession.Current.Uin;
        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";

        var payload = $"{{\"comm\":{{\"uin\":\"{uin}\",\"format\":\"json\",\"ct\":19,\"cv\":1,\"authst\":\"\"}}," +
            $"\"fav_albums\":{{\"module\":\"music.musicasset.AlbumFavRead\",\"method\":\"GetAlbumFavInfo\"," +
            $"\"param\":{{\"uin\":\"{uin}\"}}}}}}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("fav_albums", out var favObj) &&
                favObj.TryGetProperty("data", out var dataObj) &&
                dataObj.TryGetProperty("v_list", out var listArr) &&
                listArr.ValueKind == JsonValueKind.Array)
            {
                var albums = new List<Album>(listArr.GetArrayLength());
                foreach (var item in listArr.EnumerateArray())
                {
                    long id = item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number ? idProp.GetInt64() : 0;
                    string mid = item.TryGetProperty("mid", out var midProp) && midProp.ValueKind == JsonValueKind.String ? midProp.GetString() ?? "" : "";
                    string name = item.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String ? nProp.GetString() ?? "" : "";
                    int songCount = item.TryGetProperty("songnum", out var scProp) && scProp.ValueKind == JsonValueKind.Number ? scProp.GetInt32() : 0;
                    string logo = item.TryGetProperty("logo", out var lProp) && lProp.ValueKind == JsonValueKind.String ? lProp.GetString() ?? "" : "";
                    long pubtime = item.TryGetProperty("pubtime", out var ptProp) && ptProp.ValueKind == JsonValueKind.Number ? ptProp.GetInt64() : 0;

                    bool hasSingers = item.TryGetProperty("v_singer", out var singerArr) && singerArr.ValueKind == JsonValueKind.Array;
                    var artists = new List<string>(hasSingers ? singerArr.GetArrayLength() : 0);
                    if (hasSingers)
                    {
                        foreach (var singer in singerArr.EnumerateArray())
                        {
                            if (singer.TryGetProperty("name", out var sNameProp) && sNameProp.ValueKind == JsonValueKind.String)
                            {
                                var sn = sNameProp.GetString();
                                if (!string.IsNullOrEmpty(sn)) artists.Add(sn);
                            }
                        }
                    }
                    string artistStr = artists.Count > 0 ? string.Join(" / ", artists) : "群星";

                    if (!string.IsNullOrEmpty(mid) && !string.IsNullOrEmpty(name))
                    {
                        albums.Add(new Album(id, mid, name, artistStr, songCount, logo, pubtime));
                    }
                }
                return albums;
            }

            return [];
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", "GetFavoriteAlbumsAsync error", ex);
            return [];
        }
    }

    /// <summary>
    /// 获取指定专辑内的全部歌曲（曲目列表）
    /// </summary>
    /// <param name="albumMid">专辑 mid 标识。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>专辑曲目列表。</returns>
    public static async Task<List<Song>> GetAlbumSongsAsync(string albumMid, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(albumMid)) return [];

        await LoginService.EnsureMusicKeyAsync(ct).ConfigureAwait(false);

        var uin = UserSession.Current.Uin;
        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";

        var payload = $"{{\"comm\":{{\"uin\":\"{uin}\",\"format\":\"json\",\"ct\":19,\"cv\":1,\"authst\":\"\"}}," +
            $"\"album_songs\":{{\"module\":\"music.musichallAlbum.AlbumSongList\",\"method\":\"GetAlbumSongList\"," +
            $"\"param\":{{\"albumMid\":\"{albumMid}\",\"begin\":0,\"num\":-1,\"order\":2}}}}}}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("album_songs", out var albumObj) &&
                albumObj.TryGetProperty("data", out var dataObj) &&
                dataObj.TryGetProperty("songList", out var songList) &&
                songList.ValueKind == JsonValueKind.Array)
            {
                var songs = new List<Song>(songList.GetArrayLength());
                foreach (var item in songList.EnumerateArray())
                {
                    if (item.TryGetProperty("songInfo", out var songInfo))
                    {
                        var song = ParseSongFromElement(songInfo);
                        if (song != null) songs.Add(song);
                    }
                }
                return songs;
            }

            return [];
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"GetAlbumSongsAsync error for mid={albumMid}", ex);
            return [];
        }
    }

    /// <summary>
    /// 取消收藏指定专辑
    /// </summary>
    /// <param name="albumMid">专辑 mid 标识。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若成功取消收藏则为 true；否则为 false。</returns>
    public static async Task<bool> RemoveAlbumFromFavoriteAsync(string albumMid, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(albumMid) || !UserSession.Current.IsLoggedIn) return false;

        await LoginService.EnsureMusicKeyAsync(ct).ConfigureAwait(false);

        var uin = UserSession.Current.Uin;
        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";

        var payload = $"{{\"comm\":{{\"uin\":\"{uin}\",\"format\":\"json\",\"ct\":19,\"cv\":1,\"authst\":\"\"}}," +
            $"\"cancel_album\":{{\"module\":\"music.musicasset.AlbumFavWrite\",\"method\":\"CancelFavAlbum\"," +
            $"\"param\":{{\"uin\":\"{uin}\",\"v_albumMid\":[\"{albumMid}\"]}}}}}}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("cancel_album", out var cancelObj) &&
                cancelObj.TryGetProperty("code", out var cCode) && cCode.GetInt32() == 0)
            {
                if (cancelObj.TryGetProperty("data", out var dataObj))
                {
                    if (dataObj.TryGetProperty("result", out var resCode) && resCode.GetInt32() == 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"RemoveAlbumFromFavoriteAsync error for mid={albumMid}", ex);
            return false;
        }
    }

    /// <summary>
    /// 收藏指定专辑
    /// </summary>
    /// <param name="albumMid">专辑 mid 标识。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若成功收藏则为 true；否则为 false。</returns>
    public static async Task<bool> AddAlbumToFavoriteAsync(string albumMid, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(albumMid) || !UserSession.Current.IsLoggedIn) return false;

        await LoginService.EnsureMusicKeyAsync(ct).ConfigureAwait(false);

        var uin = UserSession.Current.Uin;
        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";

        var payload = $"{{\"comm\":{{\"uin\":\"{uin}\",\"format\":\"json\",\"ct\":19,\"cv\":1,\"authst\":\"\"}}," +
            $"\"fav_album\":{{\"module\":\"music.musicasset.AlbumFavWrite\",\"method\":\"FavAlbum\"," +
            $"\"param\":{{\"uin\":\"{uin}\",\"v_albumMid\":[\"{albumMid}\"]}}}}}}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("fav_album", out var favObj) &&
                favObj.TryGetProperty("code", out var cCode) && cCode.GetInt32() == 0)
            {
                if (favObj.TryGetProperty("data", out var dataObj))
                {
                    if (dataObj.TryGetProperty("result", out var resCode) && resCode.GetInt32() == 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"AddAlbumToFavoriteAsync error for mid={albumMid}", ex);
            return false;
        }
    }

    /// <summary>
    /// 当缺少歌手 mid/id 时，通过现代搜索网关精确检索补全歌手唯一标识
    /// </summary>
    public static async Task<(string Mid, long Id)> ResolveArtistAsync(string singerName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(singerName)) return ("", 0);

        try
        {
            var escapedQuery = JsonEncodedText.Encode(singerName).ToString();
            var payload = $$"""
            {
              "music.search.SearchCgiService": {
                "module": "music.search.SearchCgiService",
                "method": "DoSearchForQQMusicMobile",
                "param": {
                  "query": "{{escapedQuery}}",
                  "page_num": 1,
                  "num_per_page": 10,
                  "search_type": 1,
                  "highlight": 0
                }
              }
            }
            """;

            var json = await PostAg1Async(payload, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            JsonElement singerList = default;
            if (root.TryGetProperty("music.search.SearchCgiService", out var svc) &&
                svc.TryGetProperty("data", out var data) &&
                data.TryGetProperty("body", out var body))
            {
                if (body.TryGetProperty("singer", out var singerElem))
                {
                    if (singerElem.ValueKind == JsonValueKind.Array)
                    {
                        singerList = singerElem;
                    }
                    else if (singerElem.ValueKind == JsonValueKind.Object && singerElem.TryGetProperty("list", out var listElem))
                    {
                        singerList = listElem;
                    }
                }
            }

            if (singerList.ValueKind == JsonValueKind.Array)
            {
                string bestMid = "";
                long bestId = 0;
                int maxSongNum = -1;

                foreach (var item in singerList.EnumerateArray())
                {
                    string name = "";
                    if (item.TryGetProperty("singerName", out var snp)) name = snp.GetString() ?? "";
                    else if (item.TryGetProperty("singer_name", out var snp2)) name = snp2.GetString() ?? "";
                    else if (item.TryGetProperty("name", out var snp3)) name = snp3.GetString() ?? "";
                    name = StripSearchHighlight(name);

                    string mid = "";
                    if (item.TryGetProperty("singerMID", out var smp)) mid = smp.GetString() ?? "";
                    else if (item.TryGetProperty("singer_mid", out var smp2)) mid = smp2.GetString() ?? "";
                    else if (item.TryGetProperty("mid", out var smp3)) mid = smp3.GetString() ?? "";

                    long id = 0;
                    if (item.TryGetProperty("singerID", out var sip) ||
                        item.TryGetProperty("singer_id", out sip) ||
                        item.TryGetProperty("id", out sip))
                    {
                        if (sip.ValueKind == JsonValueKind.Number) id = sip.GetInt64();
                        else if (sip.ValueKind == JsonValueKind.String && long.TryParse(sip.GetString(), out var pid)) id = pid;
                    }

                    int songNum = 0;
                    if (item.TryGetProperty("songNum", out var snProp) && snProp.ValueKind == JsonValueKind.Number)
                    {
                        songNum = snProp.GetInt32();
                    }

                    if (string.IsNullOrEmpty(mid) && id <= 0) continue;

                    // 精确全名匹配：优先选取曲目数量更多的主歌手
                    if (name.Equals(singerName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (songNum > maxSongNum)
                        {
                            maxSongNum = songNum;
                            bestMid = mid;
                            bestId = id;
                        }
                    }
                    // 若尚未找到精确匹配项，记录首个包含匹配项作为备选
                    else if (string.IsNullOrEmpty(bestMid) && !string.IsNullOrEmpty(name) &&
                             (name.Contains(singerName, StringComparison.OrdinalIgnoreCase) ||
                              singerName.Contains(name, StringComparison.OrdinalIgnoreCase)))
                    {
                        bestMid = mid;
                        bestId = id;
                    }
                }

                if (!string.IsNullOrEmpty(bestMid) || bestId > 0)
                {
                    return (bestMid, bestId);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"ResolveArtistAsync failed for singer '{singerName}'", ex);
        }

        return ("", 0);
    }

    /// <summary>
    /// 获取歌手详情（歌手信息、生平简介、热门歌曲）
    /// </summary>
    /// <param name="singerMid">歌手 mid 标识。</param>
    /// <param name="singerId">歌手数字 ID。</param>
    /// <param name="singerName">歌手姓名（用于辅助解析）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>歌手详情模型；若拉取失败则为 null。</returns>
    public static async Task<ArtistDetail?> GetSingerDetailAsync(string singerMid, long singerId = 0, string singerName = "", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(singerMid) && singerId <= 0)
        {
            if (!string.IsNullOrWhiteSpace(singerName))
            {
                var (resolvedMid, resolvedId) = await ResolveArtistAsync(singerName, ct).ConfigureAwait(false);
                singerMid = resolvedMid;
                singerId = resolvedId;
            }
        }

        if (string.IsNullOrWhiteSpace(singerMid) && singerId <= 0) return null;

        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";

        string paramJson = singerId > 0 && !string.IsNullOrEmpty(singerMid)
            ? $"{{\"sort\":5,\"singermid\":\"{singerMid}\",\"singerid\":{singerId},\"sin\":0,\"num\":100}}"
            : (!string.IsNullOrEmpty(singerMid)
                ? $"{{\"sort\":5,\"singermid\":\"{singerMid}\",\"sin\":0,\"num\":100}}"
                : $"{{\"sort\":5,\"singerid\":{singerId},\"sin\":0,\"num\":100}}");

        var payload = $"{{\"comm\":{{\"ct\":24,\"cv\":0}},\"singer_detail\":{{\"module\":\"music.web_singer_info_svr\",\"method\":\"get_singer_detail_info\",\"param\":{paramJson}}}}}";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("singer_detail", out var sdObj) &&
                sdObj.TryGetProperty("data", out var dataObj))
            {
                string sName = "";
                string sMid = singerMid;
                long sId = singerId;
                if (dataObj.TryGetProperty("singer_info", out var sInfo))
                {
                    if (sInfo.TryGetProperty("name", out var nProp)) sName = nProp.GetString() ?? "";
                    if (string.IsNullOrEmpty(sMid) && sInfo.TryGetProperty("mid", out var mProp)) sMid = mProp.GetString() ?? "";
                    if (sId <= 0 && sInfo.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number) sId = idProp.GetInt64();
                }

                string brief = "";
                if (dataObj.TryGetProperty("singer_brief", out var bProp))
                {
                    brief = bProp.GetString() ?? "";
                }

                bool hasSl = dataObj.TryGetProperty("songlist", out var slArray) && slArray.ValueKind == JsonValueKind.Array;
                var songList = new List<Song>(hasSl ? slArray.GetArrayLength() : 30);
                if (hasSl)
                {
                    foreach (var item in slArray.EnumerateArray())
                    {
                        var song = ParseSongFromElement(item);
                        if (song != null) songList.Add(song);
                    }
                }

                if (string.IsNullOrWhiteSpace(brief) && !string.IsNullOrEmpty(sMid))
                {
                    try
                    {
                        var descUrl = $"https://c.y.qq.com/splcloud/fcgi-bin/fcg_get_singer_desc.fcg?singermid={sMid}&format=xml&utf8=1";
                        var descXml = await s_httpClient.GetStringAsync(descUrl, ct).ConfigureAwait(false);
                        var match = Regex.Match(descXml, @"<desc><!\[CDATA\[(.*?)\]\]></desc>", RegexOptions.Singleline);
                        if (match.Success)
                        {
                            brief = match.Groups[1].Value.Trim();
                        }
                    }
                    catch
                    {
                        // 忽略备选简介获取异常
                    }
                }

                return new ArtistDetail(sMid, sId, sName, brief, songList);
            }

            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"GetSingerDetailAsync error for mid={singerMid}", ex);
            return null;
        }
    }

    /// <summary>
    /// 分页获取歌手歌曲列表。order: 1 为热门，0 为最新。
    /// </summary>
    public static async Task<(List<Song> Songs, int Total)> GetSingerSongListAsync(
        string singerMid,
        int begin = 0,
        int pageSize = 30,
        int order = 1,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(singerMid)) return ([], 0);

        int safePageSize = Math.Max(1, pageSize);
        int pageNum = Math.Max(0, begin / safePageSize);
        int unifiedOrder = order == 1 ? 1 : 0;

        try
        {
            var uin = UserSession.Current.IsLoggedIn ? (UserSession.Current.Uin ?? "0") : "0";
            var authst = UserSession.Current.IsLoggedIn ? (UserSession.Current.MusicKey ?? "") : "";
            int loginType = authst.StartsWith("W_X", StringComparison.Ordinal) ? 1 : 2;
            var escapedMid = JsonEncodedText.Encode(singerMid).ToString();
            var payload = $$"""
            {
              "comm": {
                "ct": 11,
                "cv": 14090008,
                "v": 14090008,
                "tmeAppID": "qqmusic",
                "tmeLoginType": {{loginType}},
                "format": "json",
                "qq": "{{JsonEncodedText.Encode(uin)}}",
                "authst": "{{JsonEncodedText.Encode(authst)}}"
              },
              "req": {
                "module": "music.UnifiedHomepage.UnifiedHomepageSrv",
                "method": "GetHomepageTabDetail",
                "param": {
                  "SingerMid": "{{escapedMid}}",
                  "TabID": "song_sing",
                  "PageNum": {{pageNum}},
                  "PageSize": {{safePageSize}},
                  "Order": {{unifiedOrder}}
                }
              }
            }
            """;

            var json = await PostMusicuAsync(payload, ct).ConfigureAwait(false);
            return ParseUnifiedArtistSongsResponse(json);
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"GetSingerSongListAsync error for mid={singerMid}", ex);
            return ([], 0);
        }
    }

    internal static (List<Song> Songs, int Total) ParseUnifiedArtistSongsResponse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return ([], 0);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("req", out var reqObj) ||
            !reqObj.TryGetProperty("code", out var codeProp) ||
            !codeProp.TryGetInt32(out var code) || code != 0 ||
            !reqObj.TryGetProperty("data", out var dataObj) ||
            !dataObj.TryGetProperty("SongTab", out var songTab))
        {
            return ([], 0);
        }

        int total = songTab.TryGetProperty("FilteredTotal", out var ftProp) && ftProp.TryGetInt32(out var ft) ? ft : 0;
        List<Song> songs = [];
        HashSet<string> seenMids = [with(comparer: StringComparer.Ordinal)];
        if (songTab.TryGetProperty("List", out var listArr) && listArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in listArr.EnumerateArray())
            {
                var song = ParseSongFromElement(item);
                if (song != null && (string.IsNullOrEmpty(song.Mid) || seenMids.Add(song.Mid)))
                {
                    songs.Add(song);
                }
            }
        }
        return (songs, total);
    }

    /// <summary>
    /// 分页获取歌手专辑列表
    /// </summary>
    /// <param name="singerMid">歌手 mid 标识。</param>
    /// <param name="begin">分页起始偏移量。</param>
    /// <param name="pageSize">每页条数。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>歌手专辑列表。</returns>
    public static async Task<List<Album>> GetSingerAlbumListAsync(
        string singerMid,
        int begin = 0,
        int pageSize = 30,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(singerMid)) return [];

        var url = $"https://c.y.qq.com/v8/fcg-bin/fcg_v8_singer_album.fcg?singermid={singerMid}&order=time&begin={begin}&num={pageSize}&songstatus=1&format=json";

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("data", out var dataObj) &&
                dataObj.TryGetProperty("list", out var alArr) && alArr.ValueKind == JsonValueKind.Array)
            {
                var albums = new List<Album>(alArr.GetArrayLength());
                foreach (var item in alArr.EnumerateArray())
                {
                    string mid = item.TryGetProperty("albumMID", out var mp) ? mp.GetString() ?? "" : "";
                    string name = item.TryGetProperty("albumName", out var np) ? np.GetString() ?? "" : "";
                    string singer = item.TryGetProperty("singerName", out var sp) ? sp.GetString() ?? "" : "";
                    string pubTime = item.TryGetProperty("pubTime", out var ptp) ? ptp.GetString() ?? "" : "";
                    int songCount = 0;
                    if (item.TryGetProperty("latest_song", out var ls) && ls.TryGetProperty("song_count", out var sc) && sc.ValueKind == JsonValueKind.Number)
                    {
                        songCount = sc.GetInt32();
                    }

                    long id = 0;
                    if (item.TryGetProperty("albumID", out var idp))
                    {
                        if (idp.ValueKind == JsonValueKind.Number) id = idp.GetInt64();
                        else if (idp.ValueKind == JsonValueKind.String && long.TryParse(idp.GetString(), out var parsedId)) id = parsedId;
                    }

                    if (!string.IsNullOrEmpty(mid) && !string.IsNullOrEmpty(name))
                    {
                        albums.Add(new Album(id, mid, name, singer, songCount, PublishDate: pubTime));
                    }
                }
                return albums;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"GetSingerAlbumListAsync error for mid={singerMid}", ex);
        }

        return [];
    }

    /// <summary>
    /// 获取专辑详细信息（基本信息、详细背景介绍、曲目列表）
    /// </summary>
    /// <param name="albumMid">专辑 mid 标识。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>专辑详情模型；若拉取失败则为 null。</returns>
    public static async Task<AlbumDetail?> GetAlbumDetailInfoAsync(string albumMid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(albumMid)) return null;

        var songsTask = GetAlbumSongsAsync(albumMid, ct);

        var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";
        var payload = $"{{\"comm\":{{\"ct\":24,\"cv\":0}},\"album_detail\":{{\"module\":\"music.musichallAlbum.AlbumInfoServer\",\"method\":\"GetAlbumDetail\",\"param\":{{\"albumMid\":\"{albumMid}\"}}}}}}";

        string albumName = "";
        string artistName = "";
        string publishDate = "";
        string company = "";
        string desc = "";
        long albumId = 0;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("album_detail", out var adObj) &&
                adObj.TryGetProperty("data", out var dataObj) &&
                dataObj.TryGetProperty("basicInfo", out var basicInfo))
            {
                if (basicInfo.TryGetProperty("albumID", out var aIdProp) ||
                    basicInfo.TryGetProperty("id", out aIdProp) ||
                    basicInfo.TryGetProperty("album_id", out aIdProp))
                {
                    if (aIdProp.ValueKind == JsonValueKind.Number) albumId = aIdProp.GetInt64();
                    else if (aIdProp.ValueKind == JsonValueKind.String && long.TryParse(aIdProp.GetString(), out var parsedId)) albumId = parsedId;
                }
                if (basicInfo.TryGetProperty("albumName", out var anProp)) albumName = anProp.GetString() ?? "";
                else if (basicInfo.TryGetProperty("name", out var nProp)) albumName = nProp.GetString() ?? "";
                if (basicInfo.TryGetProperty("singerName", out var snProp)) artistName = snProp.GetString() ?? "";
                if (basicInfo.TryGetProperty("publishDate", out var pdProp)) publishDate = pdProp.GetString() ?? "";
                if (basicInfo.TryGetProperty("company", out var cProp)) company = cProp.GetString() ?? "";
                if (basicInfo.TryGetProperty("desc", out var dProp)) desc = dProp.GetString() ?? "";
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"GetAlbumDetailInfoAsync info error for mid={albumMid}", ex);
        }

        var songs = await songsTask.ConfigureAwait(false);

        if (string.IsNullOrEmpty(albumName) && songs.Count > 0)
        {
            albumName = songs[0].Album;
        }
        if (string.IsNullOrEmpty(artistName) && songs.Count > 0)
        {
            artistName = songs[0].Artist;
        }

        if (string.IsNullOrEmpty(albumName) && songs.Count == 0)
        {
            return null;
        }

        return new AlbumDetail(albumMid, albumName, artistName, publishDate, company, desc, songs, albumId);
    }

    public static async Task<List<Album>> SearchAlbumsAsync(string query, int page = 1, int pageSize = 30, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        try
        {
            var escapedQuery = JsonEncodedText.Encode(query).ToString();
            var payload = $$"""
            {
              "music.search.SearchCgiService": {
                "module": "music.search.SearchCgiService",
                "method": "DoSearchForQQMusicMobile",
                "param": {
                  "query": "{{escapedQuery}}",
                  "page_num": {{page}},
                  "num_per_page": {{pageSize}},
                  "search_type": 2,
                  "highlight": 0
                }
              }
            }
            """;

            var json = await PostAg1Async(payload, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("music.search.SearchCgiService", out var svc) &&
                svc.TryGetProperty("data", out var data) &&
                data.TryGetProperty("body", out var body) &&
                body.TryGetProperty("item_album", out var albumArray) &&
                albumArray.ValueKind == JsonValueKind.Array)
            {
                List<Album> list = [with(capacity: albumArray.GetArrayLength())];
                foreach (var item in albumArray.EnumerateArray())
                {
                    string mid = item.TryGetProperty("albummid", out var amp1) ? amp1.GetString() ?? ""
                        : (item.TryGetProperty("albumMID", out var amp2) ? amp2.GetString() ?? "" : "");
                    if (string.IsNullOrWhiteSpace(mid)) continue;

                    long id = 0;
                    if (item.TryGetProperty("id", out var aip) || item.TryGetProperty("albumID", out aip))
                    {
                        if (aip.ValueKind == JsonValueKind.Number) id = aip.GetInt64();
                        else if (aip.ValueKind == JsonValueKind.String && long.TryParse(aip.GetString(), out var parsedId)) id = parsedId;
                    }

                    string title = StripSearchHighlight(item.TryGetProperty("name", out var anp1) ? anp1.GetString() ?? ""
                        : (item.TryGetProperty("albumName", out var anp2) ? anp2.GetString() ?? "" : ""));

                    string artist = item.TryGetProperty("singer", out var snp1) ? snp1.GetString() ?? ""
                        : (item.TryGetProperty("singerName", out var snp2) ? snp2.GetString() ?? "" : "");
                    if (string.IsNullOrWhiteSpace(artist) && item.TryGetProperty("singer_list", out var slp) && slp.ValueKind == JsonValueKind.Array && slp.GetArrayLength() > 0)
                    {
                        var firstSinger = slp[0];
                        if (firstSinger.TryGetProperty("name", out var fn)) artist = fn.GetString() ?? "";
                    }
                    artist = StripSearchHighlight(artist);

                    string pic = item.TryGetProperty("pic", out var app1) ? app1.GetString() ?? ""
                        : (item.TryGetProperty("albumPic", out var app2) ? app2.GetString() ?? "" : "");
                    int songCount = item.TryGetProperty("song_num", out var scp1) && scp1.TryGetInt32(out var sn1) ? sn1
                        : (item.TryGetProperty("song_count", out var scp2) && scp2.TryGetInt32(out var sn2) ? sn2 : 0);

                    list.Add(new Album(
                        Id: id,
                        Mid: mid,
                        Title: string.IsNullOrWhiteSpace(title) ? "未命名专辑" : title,
                        Artist: string.IsNullOrWhiteSpace(artist) ? "未知歌手" : artist,
                        SongCount: songCount,
                        CoverUrl: pic
                    ));
                }
                return list;
            }

            return [];
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"SearchAlbumsAsync error for '{query}'", ex);
            return [];
        }
    }

    /// <summary>
    /// 查询歌手云端关注状态
    /// </summary>
    /// <param name="singerMid">歌手 mid 标识。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若已关注则为 true；否则为 false。</returns>
    public static async Task<bool> CheckSingerFollowStatusAsync(string singerMid, CancellationToken ct = default)
    {
        if (!UserSession.Current.IsLoggedIn || string.IsNullOrWhiteSpace(singerMid)) return false;

        var uin = string.IsNullOrWhiteSpace(UserSession.Current.Uin) ? "0" : UserSession.Current.Uin;
        var payload = $"{{\"comm\":{{\"ct\":20,\"cv\":1770,\"uin\":\"{uin}\",\"tmeAppID\":\"qqmusic\"}},\"concern_status\":{{\"module\":\"Concern.ConcernSystemServer\",\"method\":\"cgi_qry_concern_status\",\"param\":{{\"vec_userinfo\":[{{\"usertype\":1,\"userid\":\"{singerMid}\"}}],\"opertype\":5,\"encrypt_singerid\":1}}}}}}";

        try
        {
            var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("concern_status", out var concern) &&
                concern.TryGetProperty("data", out var data) &&
                data.TryGetProperty("map_singer_status", out var map) &&
                map.TryGetProperty(singerMid, out var statusElem) &&
                statusElem.TryGetInt32(out var status))
            {
                return status == 1;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"CheckSingerFollowStatusAsync error for mid={singerMid}", ex);
        }

        return false;
    }

    /// <summary>
    /// 上报关注或取消关注歌手
    /// </summary>
    /// <param name="singerMid">歌手 mid 标识。</param>
    /// <param name="isFollow">true 为关注，false 为取消关注。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若操作成功则为 true；否则为 false。</returns>
    public static async Task<bool> ToggleSingerFollowAsync(string singerMid, bool isFollow, CancellationToken ct = default)
    {
        if (!UserSession.Current.IsLoggedIn || string.IsNullOrWhiteSpace(singerMid)) return false;

        await LoginService.EnsureMusicKeyAsync(ct).ConfigureAwait(false);

        var uin = string.IsNullOrWhiteSpace(UserSession.Current.Uin) ? "0" : UserSession.Current.Uin;
        var operType = isFollow ? 0 : 1;
        var subKey = isFollow ? "focus_singer" : "cancel_singer";
        var payload = $"{{\"comm\":{{\"ct\":20,\"cv\":1770,\"uin\":\"{uin}\",\"tmeAppID\":\"qqmusic\"}},\"{subKey}\":{{\"module\":\"Concern.ConcernSystemServer\",\"method\":\"cgi_concern_user_v2\",\"param\":{{\"opertype\":{operType},\"source\":0,\"userinfo\":{{\"usertype\":1,\"userid\":\"{singerMid}\"}},\"encrypt_singerid\":1}}}}}}";

        try
        {
            var url = "https://u.y.qq.com/cgi-bin/musicu.fcg";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.Add("Cookie", cookieHeader);
            }

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(subKey, out var targetObj))
            {
                int outerCode = targetObj.TryGetProperty("code", out var oc) && oc.TryGetInt32(out var ocv) ? ocv : -1;
                int innerCode = targetObj.TryGetProperty("data", out var innerData) &&
                                innerData.TryGetProperty("code", out var ic) && ic.TryGetInt32(out var icv) ? icv : -1;
                return outerCode == 0 && innerCode == 0;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("MusicApi", $"ToggleSingerFollowAsync error for mid={singerMid}, isFollow={isFollow}", ex);
        }

        return false;
    }
}

