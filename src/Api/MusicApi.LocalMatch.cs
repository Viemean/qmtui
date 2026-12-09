using System.IO.Compression;
using System.Text;
using System.Text.Json;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Api;

public sealed record LocalMatchQuery(
    int KeyId,
    string Title,
    string Artist = "",
    string Album = "",
    int DurationSeconds = 0,
    string FileName = "",
    string FilePath = ""
);

public sealed partial class MusicApi
{
    private const string LocalMatchUrl = "https://c6.y.qq.com/lyric/fcgi-bin/fcg_local_match_new";
    private const int LocalMatchCid = 205361338;
    private const int LocalMatchHeaderSize = 5;
    private const int LocalMatchMaxDecompressedBytes = 10 * 1024 * 1024;

    /// <summary>
    /// 批量通过歌名、歌手、专辑、时长与文件名免解码匹配在线曲库元数据（CID=205361338）。
    /// </summary>
    /// <param name="queries">待匹配的本地曲目元数据集合。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>以 KeyId 为键的匹配结果字典。</returns>
    public static async Task<Dictionary<int, Song>> MatchLocalSongsAsync(IReadOnlyList<LocalMatchQuery> queries, CancellationToken ct = default)
    {
        if (queries.Count == 0) return [];

        try
        {
            var xmlBody = BuildLocalMatchRequestXml(queries);
            using var req = new HttpRequestMessage(HttpMethod.Post, LocalMatchUrl);
            req.Content = new StringContent(xmlBody, Encoding.UTF8, "application/xml");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Linux; Android 14) QQMusic/13020508");

            using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                AppLogger.Warn("MusicApi.LocalMatch", $"MatchLocalSongsAsync HTTP {(int)resp.StatusCode}");
                return [];
            }

            var rawBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var jsonText = DecodeLocalMatchResponseBytes(rawBytes);
            if (string.IsNullOrWhiteSpace(jsonText)) return [];
            return ParseLocalMatchResponse(jsonText);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MusicApi.LocalMatch", $"MatchLocalSongsAsync failed: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// 单曲本地元数据精准匹配快捷方法。
    /// </summary>
    /// <param name="query">单曲本地元数据请求。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>命中时返回官方 <see cref="Song"/> 实体；否则返回 <see langword="null"/>。</returns>
    public static async Task<Song?> MatchLocalSongAsync(LocalMatchQuery query, CancellationToken ct = default)
    {
        var results = await MatchLocalSongsAsync([query], ct).ConfigureAwait(false);
        return results.TryGetValue(query.KeyId, out var song) ? song : null;
    }

    internal static string BuildLocalMatchRequestXml(IReadOnlyList<LocalMatchQuery> queries)
    {
        static string EncodeB64(string value) =>
            string.IsNullOrEmpty(value) ? "" : Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        var sb = new StringBuilder(256 + queries.Count * 256);
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.Append("<root>");
        sb.Append("<cid>").Append(LocalMatchCid).Append("</cid>");
        sb.Append("<ct>11</ct><cv>13020508</cv><v>13020508</v>");
        foreach (var q in queries)
        {
            sb.Append("<item>");
            sb.Append("<duration>").Append(Math.Max(0, q.DurationSeconds)).Append("</duration>");
            sb.Append("<keyid>").Append(q.KeyId).Append("</keyid>");
            sb.Append("<song>").Append(EncodeB64(q.Title)).Append("</song>");
            sb.Append("<singer>").Append(EncodeB64(q.Artist)).Append("</singer>");
            sb.Append("<album>").Append(EncodeB64(q.Album)).Append("</album>");
            sb.Append("<filename>").Append(EncodeB64(q.FileName)).Append("</filename>");
            sb.Append("<filepath>").Append(EncodeB64(q.FilePath)).Append("</filepath>");
            sb.Append("</item>");
        }
        sb.Append("</root>");
        return sb.ToString();
    }

    internal static string DecodeLocalMatchResponseBytes(byte[] raw)
    {
        if (raw.Length == 0) return "";
        // 响应通常为 5 字节固定头 + zlib 压缩 JSON；若首字节为 '{' 则直接按纯文本解码
        if (raw[0] == (byte)'{')
        {
            return Encoding.UTF8.GetString(raw);
        }

        int offset;
        if (raw.Length > LocalMatchHeaderSize && raw[LocalMatchHeaderSize] == 0x78)
        {
            offset = LocalMatchHeaderSize;
        }
        else if (raw[0] == 0x78)
        {
            offset = 0;
        }
        else
        {
            return Encoding.UTF8.GetString(raw);
        }

        try
        {
            using var input = new MemoryStream(raw, offset, raw.Length - offset, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buf = new byte[8192];
            int total = 0;
            int read;
            while ((read = zlib.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > LocalMatchMaxDecompressedBytes)
                {
                    AppLogger.Warn("MusicApi.LocalMatch", $"Decompressed payload exceeds limit ({LocalMatchMaxDecompressedBytes} bytes)");
                    return "";
                }
                output.Write(buf, 0, read);
            }
            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MusicApi.LocalMatch", $"Zlib decode failed: {ex.Message}");
            return "";
        }
    }

    internal static Dictionary<int, Song> ParseLocalMatchResponse(string jsonText)
    {
        Dictionary<int, Song> resultMap = [];
        if (string.IsNullOrWhiteSpace(jsonText)) return resultMap;

        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return resultMap;

        int code = root.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out var c) ? c : -1;
        if (code != 0) return resultMap;

        if (!root.TryGetProperty("data", out var dataArr) || dataArr.ValueKind != JsonValueKind.Array)
        {
            return resultMap;
        }

        foreach (var elem in dataArr.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object) continue;
            int itemResult = elem.TryGetProperty("result", out var rProp) && rProp.TryGetInt32(out var r) ? r : -1;
            if (itemResult != 0) continue;

            if (!elem.TryGetProperty("keyid", out var keyProp) || !keyProp.TryGetInt32(out var keyId)) continue;
            if (!elem.TryGetProperty("songinfo", out var info) || info.ValueKind != JsonValueKind.Object) continue;

            var songMid = info.TryGetProperty("mid", out var midProp) ? midProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(songMid)) continue;

            long songId = info.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out var sid) ? sid : 0L;
            var name = info.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(name))
            {
                name = info.TryGetProperty("title", out var titleProp) ? titleProp.GetString() ?? "" : "";
            }
            int duration = info.TryGetProperty("interval", out var ivProp) && ivProp.TryGetInt32(out var iv) ? iv : 0;

            List<ArtistInfo> singers = [];
            if (info.TryGetProperty("singer", out var singerArr) && singerArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var sElem in singerArr.EnumerateArray())
                {
                    if (sElem.ValueKind != JsonValueKind.Object) continue;
                    var sName = sElem.TryGetProperty("name", out var snProp) ? snProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(sName)) continue;
                    var sMid = sElem.TryGetProperty("mid", out var smProp) ? smProp.GetString() ?? "" : "";
                    long sId = sElem.TryGetProperty("id", out var siProp) && siProp.TryGetInt64(out var sv) ? sv : 0L;
                    singers.Add(new ArtistInfo(sName, sMid, sId));
                }
            }
            var singerText = singers.Count > 0 ? string.Join(" / ", singers.Select(s => s.Name)) : "";

            string albumName = "";
            string albumMid = "";
            if (info.TryGetProperty("album", out var albumObj) && albumObj.ValueKind == JsonValueKind.Object)
            {
                albumName = albumObj.TryGetProperty("name", out var anProp) ? anProp.GetString() ?? "" : "";
                albumMid = albumObj.TryGetProperty("mid", out var amProp) ? amProp.GetString() ?? "" : "";
            }

            string mediaMid = "";
            if (info.TryGetProperty("file", out var fileObj) && fileObj.ValueKind == JsonValueKind.Object)
            {
                mediaMid = fileObj.TryGetProperty("media_mid", out var mmProp) ? mmProp.GetString() ?? "" : "";
            }

            var song = new Song(
                Mid: songMid,
                Title: name,
                Artist: singerText,
                Album: albumName,
                Duration: duration,
                MediaMid: mediaMid,
                Id: songId,
                AlbumMid: albumMid)
            {
                Singers = singers,
                CoverUrl = string.IsNullOrWhiteSpace(albumMid)
                    ? null
                    : $"https://y.gtimg.cn/music/photo_new/T002R500x500M000{albumMid}.jpg"
            };

            resultMap[keyId] = song;
        }

        return resultMap;
    }
}
