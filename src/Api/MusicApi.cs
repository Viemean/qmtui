using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Api;

public sealed partial class MusicApi
{
    private static readonly HttpClient s_httpClient = new(HttpHelper.CreateDefaultHandler(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(8)))
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private static readonly byte[] s_ag1RequestKey = [189, 48, 95, 16, 208, 255, 116, 182, 239, 84, 218, 184, 53, 181, 225, 207];
    private static readonly byte[] s_ag1ResponseKey = [122, 63, 140, 29, 94, 155, 47, 10, 108, 77, 126, 139, 31, 58, 92, 157, 14, 43, 111, 74, 129];
    private static readonly int[] s_part1Indexes = [23, 14, 6, 36, 16, 40, 7, 19];
    private static readonly int[] s_part2Indexes = [16, 1, 32, 12, 19, 27, 8, 5];
    private static readonly byte[] s_scrambleValues = [89, 39, 179, 150, 218, 82, 58, 252, 177, 52, 186, 123, 120, 64, 242, 133, 143, 161, 121, 179];
    private static readonly HashSet<int> s_expiredAuthCodes = [1000, 2000, 104400, 104401];

    [GeneratedRegex("</?em>", RegexOptions.IgnoreCase)]
    private static partial Regex SearchHighlightRegex();

    internal static string StripSearchHighlight(string raw) =>
        raw.Contains('<') ? SearchHighlightRegex().Replace(raw, "") : raw;

    /// <summary>
    /// 检测网关响应根节点或指定业务子节点是否返回鉴权失效错误码。
    /// </summary>
    internal static bool HasAuthExpiredCode(string? json, params string[] subKeys)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (root.TryGetProperty("code", out var rc) && rc.ValueKind == JsonValueKind.Number && rc.TryGetInt32(out var rootCode) && s_expiredAuthCodes.Contains(rootCode))
            {
                return true;
            }

            foreach (var key in subKeys)
            {
                if (root.TryGetProperty(key, out var sub) &&
                    sub.ValueKind == JsonValueKind.Object &&
                    sub.TryGetProperty("code", out var sc) &&
                    sc.ValueKind == JsonValueKind.Number &&
                    sc.TryGetInt32(out var subCode) &&
                    s_expiredAuthCodes.Contains(subCode))
                {
                    return true;
                }
            }
        }
        catch
        {
        }
        return false;
    }

    static MusicApi()
    {
        s_httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
        s_httpClient.DefaultRequestHeaders.Referrer = new Uri("https://y.qq.com/");
    }

    /// <summary>
    /// 计算现代网关 zzc 签名。
    /// </summary>
    /// <param name="text">待计算签名的原始文本载荷。</param>
    /// <returns>计算得出的 zzc 签名字符串。</returns>
    public static string ComputeZzcSign(string text)
    {
        var hashBytes = SHA1.HashData(Encoding.UTF8.GetBytes(text));
        var hex = Convert.ToHexString(hashBytes);

        var p1 = new char[s_part1Indexes.Length];
        for (int i = 0; i < s_part1Indexes.Length; i++)
        {
            int idx = s_part1Indexes[i];
            p1[i] = idx < hex.Length ? hex[idx] : '0';
        }

        var p2 = new char[s_part2Indexes.Length];
        for (int i = 0; i < s_part2Indexes.Length; i++)
        {
            int idx = s_part2Indexes[i];
            p2[i] = idx < hex.Length ? hex[idx] : '0';
        }

        var part3 = new byte[s_scrambleValues.Length];
        for (int i = 0; i < s_scrambleValues.Length; i++)
        {
            byte b = (i * 2 + 1 < hex.Length) ? Convert.ToByte(hex.Substring(i * 2, 2), 16) : (byte)0;
            part3[i] = (byte)(s_scrambleValues[i] ^ b);
        }

        var b64Part = Convert.ToBase64String(part3).Replace("/", "").Replace("+", "").Replace("=", "");
        return $"zzc{new string(p1)}{b64Part}{new string(p2)}".ToLowerInvariant();
    }

    /// <summary>
    /// 对明文 JSON 使用 AG-1（AES-128-GCM）进行载荷加密。
    /// </summary>
    /// <param name="jsonPayload">待加密的明文 JSON 载荷字符串。</param>
    /// <returns>Base64 编码的加密结果数据包（Nonce + Ciphertext + Tag）。</returns>
    public static string EncryptAg1Request(string jsonPayload)
    {
        var plainBytes = Encoding.UTF8.GetBytes(jsonPayload);
        var nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);

        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];

        using (var aesGcm = new AesGcm(s_ag1RequestKey, 16))
        {
            aesGcm.Encrypt(nonce, plainBytes, ciphertext, tag);
        }

        var finalData = new byte[12 + ciphertext.Length + 16];
        Buffer.BlockCopy(nonce, 0, finalData, 0, 12);
        Buffer.BlockCopy(ciphertext, 0, finalData, 12, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, finalData, 12 + ciphertext.Length, 16);

        return Convert.ToBase64String(finalData);
    }

    /// <summary>
    /// 解密 AG-1 响应密文流。
    /// </summary>
    /// <param name="responseBytes">网关返回的原始密文字节数组。</param>
    /// <returns>解密后的 UTF-8 明文字符串。</returns>
    public static string DecryptAg1Response(byte[] responseBytes)
    {
        var decrypted = new byte[responseBytes.Length];
        for (int i = 0; i < responseBytes.Length; i++)
        {
            decrypted[i] = (byte)(responseBytes[i] ^ s_ag1ResponseKey[i % s_ag1ResponseKey.Length]);
        }
        return Encoding.UTF8.GetString(decrypted);
    }

    /// <summary>
    /// 向 u6 安全网关发送 AG-1 加密请求并自动解密返回 JSON。
    /// </summary>
    /// <param name="jsonPayload">请求的明文 JSON 载荷。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>网关解密后的 JSON 响应文本。</returns>
    public static async Task<string> PostAg1Async(string jsonPayload, CancellationToken ct = default)
    {
        var sign = ComputeZzcSign(jsonPayload);
        var encryptedBody = EncryptAg1Request(jsonPayload);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = $"https://u6.y.qq.com/cgi-bin/musics.fcg?_={ts}&encoding=ag-1&sign={sign}";

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Content = new StringContent(encryptedBody, Encoding.UTF8, "application/x-www-form-urlencoded");
        req.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
        req.Headers.Referrer = new Uri("https://y.qq.com/");

        var cookieHeader = UserSession.Current.GetCookieHeader();
        if (!string.IsNullOrEmpty(cookieHeader))
        {
            req.Headers.Add("Cookie", cookieHeader);
        }

        using var resp = await s_httpClient.SendAsync(req, ct).ConfigureAwait(false);
        var responseBytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return DecryptAg1Response(responseBytes);
    }

    /// <summary>
    /// 从 JSON 元素解析标准 Song 对象（自适应 track 嵌套结构与标准结构）。
    /// </summary>
    /// <param name="item">待解析的 JSON 元素节点。</param>
    /// <returns>若解析成功返回 <see cref="Song"/> 实例；若缺少必要标识字段则返回 <see langword="null"/>。</returns>
    public static Song? ParseSongFromElement(JsonElement item)
    {
        var track = item.TryGetProperty("track", out var tr) ? tr : item;

        var mid = track.TryGetProperty("mid", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(mid) && track.TryGetProperty("songmid", out var sm) && sm.ValueKind == JsonValueKind.String)
        {
            mid = sm.GetString() ?? "";
        }

        var title = track.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(title) && track.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
        {
            title = n.GetString() ?? "";
        }
        if (string.IsNullOrEmpty(title) && track.TryGetProperty("songname", out var songNameProp) && songNameProp.ValueKind == JsonValueKind.String)
        {
            title = songNameProp.GetString() ?? "";
        }

        long songId = 0;
        if (track.TryGetProperty("id", out var idProp))
        {
            if (idProp.ValueKind == JsonValueKind.Number) songId = idProp.GetInt64();
            else if (idProp.ValueKind == JsonValueKind.String && long.TryParse(idProp.GetString(), out var parsedId)) songId = parsedId;
        }
        else if (track.TryGetProperty("songid", out var sidProp))
        {
            if (sidProp.ValueKind == JsonValueKind.Number) songId = sidProp.GetInt64();
            else if (sidProp.ValueKind == JsonValueKind.String && long.TryParse(sidProp.GetString(), out var parsedId)) songId = parsedId;
        }

        string albumName = "";
        string albumMid = "";
        if (track.TryGetProperty("album", out var albumElem))
        {
            if (albumElem.ValueKind == JsonValueKind.Object)
            {
                if (albumElem.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String) albumName = an.GetString() ?? "";
                if (albumElem.TryGetProperty("mid", out var am) && am.ValueKind == JsonValueKind.String) albumMid = am.GetString() ?? "";
                else if (albumElem.TryGetProperty("pmid", out var apm) && apm.ValueKind == JsonValueKind.String) albumMid = apm.GetString() ?? "";
            }
            else if (albumElem.ValueKind == JsonValueKind.String)
            {
                albumName = albumElem.GetString() ?? "";
            }
        }
        if (string.IsNullOrEmpty(albumName) && track.TryGetProperty("albumname", out var anProp) && anProp.ValueKind == JsonValueKind.String)
        {
            albumName = anProp.GetString() ?? "";
        }
        if (string.IsNullOrEmpty(albumMid) && track.TryGetProperty("albummid", out var amidProp) && amidProp.ValueKind == JsonValueKind.String)
        {
            albumMid = amidProp.GetString() ?? "";
        }

        int duration = 0;
        if (track.TryGetProperty("interval", out var dProp) && dProp.ValueKind == JsonValueKind.Number)
        {
            duration = dProp.GetInt32();
        }

        bool hasSingers = track.TryGetProperty("singer", out var singerArray) && singerArray.ValueKind == JsonValueKind.Array;
        int singerCount = hasSingers ? singerArray.GetArrayLength() : 0;
        var artists = new List<string>(singerCount);
        var singerList = new List<ArtistInfo>(singerCount);
        if (hasSingers)
        {
            foreach (var singer in singerArray.EnumerateArray())
            {
                var sName = "";
                if (singer.TryGetProperty("name", out var sNameProp) && sNameProp.ValueKind == JsonValueKind.String) sName = sNameProp.GetString() ?? "";
                else if (singer.TryGetProperty("singer_name", out var snp) && snp.ValueKind == JsonValueKind.String) sName = snp.GetString() ?? "";
                else if (singer.TryGetProperty("singerName", out var snp2) && snp2.ValueKind == JsonValueKind.String) sName = snp2.GetString() ?? "";

                var sMid = "";
                if (singer.TryGetProperty("mid", out var sMidProp) && sMidProp.ValueKind == JsonValueKind.String) sMid = sMidProp.GetString() ?? "";
                else if (singer.TryGetProperty("singer_mid", out var smp) && smp.ValueKind == JsonValueKind.String) sMid = smp.GetString() ?? "";
                else if (singer.TryGetProperty("singerMID", out var smp2) && smp2.ValueKind == JsonValueKind.String) sMid = smp2.GetString() ?? "";
                else if (singer.TryGetProperty("pmid", out var pmp) && pmp.ValueKind == JsonValueKind.String) sMid = pmp.GetString() ?? "";

                long sId = 0;
                if (singer.TryGetProperty("id", out var sIdProp) ||
                    singer.TryGetProperty("singer_id", out sIdProp) ||
                    singer.TryGetProperty("singerID", out sIdProp))
                {
                    if (sIdProp.ValueKind == JsonValueKind.Number) sId = sIdProp.GetInt64();
                    else if (sIdProp.ValueKind == JsonValueKind.String && long.TryParse(sIdProp.GetString(), out var pId)) sId = pId;
                }

                if (!string.IsNullOrWhiteSpace(sName))
                {
                    artists.Add(sName);
                    singerList.Add(new ArtistInfo(sName, sMid, sId));
                }
            }
        }
        var artistStr = artists.Count > 0 ? string.Join("/", artists) : "未知歌手";

        string mediaMid = mid;
        if (track.TryGetProperty("file", out var fileElem) && fileElem.TryGetProperty("media_mid", out var mmProp))
        {
            mediaMid = mmProp.GetString() ?? mid;
        }
        else if (track.TryGetProperty("strMediaMid", out var smmProp))
        {
            mediaMid = smmProp.GetString() ?? mid;
        }
        if (string.IsNullOrEmpty(mediaMid)) mediaMid = mid;

        if (!string.IsNullOrEmpty(mid) && !string.IsNullOrEmpty(title))
        {
            return new Song(mid, title, artistStr, albumName, duration, mediaMid, songId, albumMid)
            {
                Singers = singerList,
                Loudness = ParseLoudnessInfo(track)
            };
        }

        return null;
    }

    internal static LoudnessInfo? ParseLoudnessInfo(JsonElement track)
    {
        if (!track.TryGetProperty("volume", out var volObj) || volObj.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        float gain = ReadJsonSingle(volObj, "gain");
        float peak = ReadJsonSingle(volObj, "peak");
        float lra = ReadJsonSingle(volObj, "lra");

        if (gain != 0f || peak > 0f || lra > 0f)
        {
            return new LoudnessInfo(gain, peak > 0f ? peak : 1f, lra);
        }

        return null;
    }

    private static float ReadJsonSingle(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop)) return 0f;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetSingle(out var val)) return val;
        if (prop.ValueKind == JsonValueKind.String && float.TryParse(prop.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return 0f;
    }
}
