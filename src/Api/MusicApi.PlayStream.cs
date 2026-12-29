using System.Globalization;
using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using QmTui.Models;
using QmTui.Services;
using QmTui.Utils;

namespace QmTui.Api;

/// <summary>
/// <c>string27</c> 播放场景统计快照。
/// </summary>
public sealed record PlayReportScene(
    bool ScreenOn = true,
    bool AppIn = true,
    long AppTimeSec = 0L,
    long PlayPageTimeSec = 0L
);

public sealed partial class MusicApi
{
    private const string PlayStreamTimeKeySalt = "gk2$Lh-&l4#!4iow";
    internal const int MaxPlayReportResponseBytes = 64 * 1024;
    private const int PlayReportZlibHeaderLen = 5;
    private const int MaxPlayReportVkeyCacheSize = 512;
    private const long DefaultPlayReportVkeyTtlMs = 15L * 60L * 1000L;
    private const int MaxVkeyLength = 4096;

    private sealed record CachedPlayReportVkey(string Vkey, long ExpiresAtMs);

    private static readonly Lock s_playReportVkeyLock = new();
    private static readonly Dictionary<string, LinkedListNode<(string SongMid, CachedPlayReportVkey Entry)>> s_playReportVkeyMap = new(StringComparer.Ordinal);
    private static readonly LinkedList<(string SongMid, CachedPlayReportVkey Entry)> s_playReportVkeyLru = new();
    private static CachedPlayReportVkey? s_lastPlayReportVkey;

    private static readonly HttpClient s_playStreamClient = new(HttpHelper.CreateDefaultHandler(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10)))
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    /// <summary>
    /// 缓存播放直链中携带的真实 <c>vkey</c>，供 <c>imusic_tj</c> 流水上报回填。
    /// </summary>
    internal static void RememberPlayReportVkey(
        string songMid,
        string? url,
        long expiresAtMs = 0L,
        long? nowMsOverride = null)
    {
        var trimmedMid = songMid?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmedMid)) return;

        var vkey = ExtractVkeyFromUrl(url);
        if (string.IsNullOrEmpty(vkey)) return;

        var nowMs = nowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var effectiveExpiresAtMs = expiresAtMs > nowMs ? expiresAtMs : nowMs + DefaultPlayReportVkeyTtlMs;
        var entry = new CachedPlayReportVkey(vkey, effectiveExpiresAtMs);

        lock (s_playReportVkeyLock)
        {
            if (s_playReportVkeyMap.TryGetValue(trimmedMid, out var existing))
            {
                s_playReportVkeyLru.Remove(existing);
            }

            var node = s_playReportVkeyLru.AddFirst((trimmedMid, entry));
            s_playReportVkeyMap[trimmedMid] = node;
            s_lastPlayReportVkey = entry;

            while (s_playReportVkeyLru.Count > MaxPlayReportVkeyCacheSize)
            {
                var last = s_playReportVkeyLru.Last;
                if (last == null) break;
                s_playReportVkeyLru.RemoveLast();
                s_playReportVkeyMap.Remove(last.Value.SongMid);
            }
        }
    }

    /// <summary>
    /// 读取指定曲目当前未过期的真实 <c>vkey</c>，未命中时回退至最近有效的全局 <c>vkey</c>。
    /// </summary>
    internal static string ResolvePlayReportVkey(string songMid, long? nowMsOverride = null)
    {
        var trimmedMid = songMid?.Trim() ?? "";
        var nowMs = nowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (s_playReportVkeyLock)
        {
            if (!string.IsNullOrEmpty(trimmedMid) && s_playReportVkeyMap.TryGetValue(trimmedMid, out var node))
            {
                if (node.Value.Entry.ExpiresAtMs > nowMs)
                {
                    s_playReportVkeyLru.Remove(node);
                    s_playReportVkeyLru.AddFirst(node);
                    return node.Value.Entry.Vkey;
                }

                s_playReportVkeyLru.Remove(node);
                s_playReportVkeyMap.Remove(trimmedMid);
            }

            if (s_lastPlayReportVkey is { } fallback && fallback.ExpiresAtMs > nowMs)
            {
                return fallback.Vkey;
            }

            s_lastPlayReportVkey = null;
            return "";
        }
    }

    internal static void ClearPlayReportVkeyCache()
    {
        lock (s_playReportVkeyLock)
        {
            s_playReportVkeyMap.Clear();
            s_playReportVkeyLru.Clear();
            s_lastPlayReportVkey = null;
        }
    }

    internal static string? ExtractVkeyFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        string? rawQuery = null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Query))
        {
            rawQuery = uri.Query.TrimStart('?');
        }
        else
        {
            var qIdx = url.IndexOf('?');
            if (qIdx >= 0 && qIdx + 1 < url.Length)
            {
                var afterQ = url[(qIdx + 1)..];
                var hashIdx = afterQ.IndexOf('#');
                rawQuery = hashIdx >= 0 ? afterQ[..hashIdx] : afterQ;
            }
        }

        if (string.IsNullOrEmpty(rawQuery)) return null;

        foreach (var pair in rawQuery.Split('&'))
        {
            var sep = pair.IndexOf('=');
            if (sep <= 0) continue;
            if (!pair.AsSpan(0, sep).Equals("vkey", StringComparison.Ordinal)) continue;

            var rawValue = pair[(sep + 1)..];
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(rawValue.Replace('+', ' '));
            }
            catch
            {
                decoded = rawValue;
            }

            if (!string.IsNullOrEmpty(decoded) && decoded.Length <= MaxVkeyLength)
            {
                return decoded;
            }
            return null;
        }

        return null;
    }

    /// <summary>
    /// 向 stat6 数据网关上报歌曲单次流式收听时长流水。
    /// </summary>
    /// <param name="songId">曲目数字 ID。</param>
    /// <param name="durationSec">音频总时长，单位为秒。</param>
    /// <param name="playTimeSec">有效播放时长，单位为秒。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>服务端返回 <c>code == 0</c> 时返回 <see langword="true"/>。</returns>
    public static Task<bool> ReportPlayStreamAsync(
        long songId,
        int durationSec,
        int playTimeSec,
        CancellationToken ct = default) =>
        ReportPlayStreamAsync(
            songId: songId,
            durationMs: Math.Max(0L, (long)durationSec * 1000L),
            playTimeMs: Math.Max(0L, (long)playTimeSec * 1000L),
            ct: ct);

    /// <summary>
    /// 向 stat6 数据网关上报歌曲单次流式收听时长流水与播放上下文。
    /// </summary>
    /// <param name="songId">曲目数字 ID。</param>
    /// <param name="durationMs">音频总时长，单位为毫秒。</param>
    /// <param name="playTimeMs">有效播放时长，单位为毫秒。</param>
    /// <param name="songMid">曲目 MID，用于匹配已缓存的 <c>vkey</c>。</param>
    /// <param name="singerId">主歌手数字 ID。</param>
    /// <param name="coSingers">歌手名称列表，以英文逗号拼接写入 <c>co_singer</c>。</param>
    /// <param name="playMode">播放模式编码：1 列表循环，2 随机，3 单曲循环。</param>
    /// <param name="repeatTimes">连续单曲重播次数。</param>
    /// <param name="playSpeed">播放倍速。</param>
    /// <param name="listenTogether">是否处于一起听房间内。</param>
    /// <param name="qualityTier">实际播放音质档位。</param>
    /// <param name="scene">播放场景统计快照，非空时 Base64 编码写入 <c>string27</c>。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>服务端返回 <c>code == 0</c> 时返回 <see langword="true"/>。</returns>
    public static async Task<bool> ReportPlayStreamAsync(
        long songId,
        long durationMs,
        long playTimeMs,
        string songMid = "",
        long singerId = 0L,
        IReadOnlyList<string>? coSingers = null,
        int playMode = 1,
        int repeatTimes = 0,
        float playSpeed = 1.0f,
        bool listenTogether = false,
        AudioQualityTier? qualityTier = null,
        PlayReportScene? scene = null,
        CancellationToken ct = default)
    {
        if (songId <= 0 || !UserSession.Current.IsLoggedIn)
        {
            return false;
        }

        long safeDurationMs = Math.Max(0L, durationMs);
        long rawPlayMs = Math.Max(0L, playTimeMs);
        long effectivePlayMs = safeDurationMs > 0L ? Math.Min(rawPlayMs, safeDurationMs) : rawPlayMs;
        if (effectivePlayMs < 5_000L)
        {
            return false;
        }

        long effectivePlaySec = (effectivePlayMs + 500L) / 1000L;
        long effectiveDurationMs = safeDurationMs > 0L ? Math.Max(safeDurationMs, effectivePlayMs) : effectivePlayMs;

        try
        {
            var uin = PlaybackCredentialsManager.GetActiveUin();
            var authst = PlaybackCredentialsManager.GetActiveAuthst() ?? "";
            if (string.IsNullOrWhiteSpace(uin) || uin == "0")
            {
                uin = UserSession.Current.Uin;
            }
            if (string.IsNullOrWhiteSpace(uin))
            {
                return false;
            }

            var device = DeviceReportService.GetDeviceInfo();
            long optime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var cookies = UserSession.Current.Cookies;
            if (!cookies.TryGetValue("psrf_qqopenid", out var openId))
            {
                cookies.TryGetValue("openid", out openId);
            }
            if (!cookies.TryGetValue("psrf_qqaccess_token", out var accessToken))
            {
                cookies.TryGetValue("access_token", out accessToken);
            }

            var vkey = ResolvePlayReportVkey(songMid);

            var xml = BuildPlayStreamXml(
                songId: songId,
                durationMs: effectiveDurationMs,
                playTimeSec: effectivePlaySec,
                device: device,
                uin: uin,
                authst: authst,
                playTimeMs: effectivePlayMs,
                openId: openId ?? "",
                accessToken: accessToken ?? "",
                optime: optime,
                vkey: vkey,
                singerId: singerId,
                coSingers: coSingers,
                playMode: playMode,
                repeatTimes: repeatTimes,
                playSpeed: playSpeed,
                listenTogether: listenTogether,
                qualityTier: qualityTier,
                scene: scene);

            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var gzip = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    var rawBytes = Encoding.UTF8.GetBytes(xml);
                    gzip.Write(rawBytes, 0, rawBytes.Length);
                }
                compressed = ms.ToArray();
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://stat6.y.qq.com/android/fcgi-bin/imusic_tj");
            req.Content = new ByteArrayContent(compressed);
            req.Content.Headers.TryAddWithoutValidation("Content-Type", "application/x-www-form-urlencoded");
            req.Content.Headers.TryAddWithoutValidation("Content-Encoding", "gzip");
            req.Headers.TryAddWithoutValidation("User-Agent", $"QQMusic 12030508(android {device.OsVersion})");
            req.Headers.TryAddWithoutValidation("Host", "stat6.y.qq.com");
            req.Headers.TryAddWithoutValidation("Connection", "Keep-Alive");

            using var resp = await s_playStreamClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                AppLogger.Warn("MusicApi.PlayStream", $"Report failed with status {resp.StatusCode} for songId={songId}");
                return false;
            }

            await using var bodyStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var bodyBytes = await ReadBoundedBytesAsync(bodyStream, MaxPlayReportResponseBytes, ct).ConfigureAwait(false);
            if (bodyBytes == null)
            {
                AppLogger.Warn("MusicApi.PlayStream", $"Report response exceeded limit for songId={songId}");
                return false;
            }

            bool success = DecodePlayReportResponse(bodyBytes, songId);
            if (success)
            {
                AppLogger.Info("MusicApi.PlayStream", $"Reported {effectivePlaySec}s ({effectivePlayMs}ms) for songId={songId} (tier={qualityTier}, mode={playMode}, model={device.Model})");
            }
            return success;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MusicApi.PlayStream", $"ReportPlayStream exception: {ex.Message}");
            return false;
        }
    }

    internal static (int FileType, int MusicQuality) MapQualityTierToReportCodes(AudioQualityTier? tier) => tier switch
    {
        AudioQualityTier.Master => (17, 5500),
        AudioQualityTier.Atmos => (16, 5000),
        AudioQualityTier.Premium => (15, 4500),
        AudioQualityTier.HiRes => (8, 2400),
        AudioQualityTier.SQ => (7, 700),
        AudioQualityTier.HQ => (5, 320),
        AudioQualityTier.Standard => (2, 128),
        _ => (4, 0)
    };

    internal static string BuildPlayStreamXml(
        long songId,
        long durationMs,
        long playTimeSec,
        DeviceReportInfo device,
        string uin,
        string authst,
        long? playTimeMs = null,
        string openId = "",
        string accessToken = "",
        long optime = 0L,
        string? v4ip = null,
        string vkey = "",
        long singerId = 0L,
        IReadOnlyList<string>? coSingers = null,
        int playMode = 1,
        int repeatTimes = 0,
        float playSpeed = 1.0f,
        bool listenTogether = false,
        AudioQualityTier? qualityTier = null,
        PlayReportScene? scene = null)
    {
        long effectivePlaySec = Math.Max(0L, playTimeSec);
        long effectivePlayMs = playTimeMs ?? effectivePlaySec * 1000L;
        long effectiveOptime = optime > 0L ? optime : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int loginType = authst.StartsWith("W_X", StringComparison.Ordinal) ? 1 : 2;
        long effectiveSingerId = Math.Max(0L, singerId);
        string coSingerStr = coSingers == null
            ? ""
            : string.Join(',', coSingers.Select(s => s?.Trim() ?? "").Where(s => !string.IsNullOrEmpty(s)));

        float clampedSpeed = Math.Max(0.25f, playSpeed);
        string formattedSpeed = clampedSpeed.ToString("0.0#", CultureInfo.InvariantCulture);
        int listenTogetherFlag = listenTogether ? 1 : 0;
        var (fileTypeCode, musicQualityCode) = MapQualityTierToReportCodes(qualityTier);
        string musicQualityAttr = musicQualityCode > 0 ? $" music_quality=\"{musicQualityCode}\"" : "";
        string string27Attr = scene != null ? $" string27=\"{EncodePlayReportScene(scene)}\"" : "";

        var timeKey = CryptoHelper.ComputeMd5Hex($"{effectiveOptime}{effectivePlaySec}{uin}{PlayStreamTimeKeySalt}").ToUpperInvariant();

        int hUid = 0;
        foreach (char ch in device.OpenUdid)
        {
            hUid = 31 * hUid + ch;
        }
        string uidDigits = Math.Abs((long)hUid).ToString(CultureInfo.InvariantCulture).PadLeft(10, '0')[..10];

        int hTrace = 0;
        string traceSeed = $"{device.OpenUdid}:{effectiveOptime}";
        foreach (char ch in traceSeed)
        {
            hTrace = 31 * hTrace + ch;
        }
        string traceId = $"11_{Math.Abs((long)hTrace).ToString(CultureInfo.InvariantCulture).PadLeft(11, '0')[..11]}_{effectiveOptime}";

        string sid = DateTimeOffset.FromUnixTimeSeconds(effectiveOptime).ToLocalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + uidDigits;

        static string ComputeKh(string s)
        {
            int kh = 0;
            foreach (char c in s)
            {
                kh = 31 * kh + c;
            }
            return Math.Abs((long)kh).ToString(CultureInfo.InvariantCulture);
        }

        var reversedUdid = string.Create(device.OpenUdid.Length, device.OpenUdid, (span, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                span[i] = src[src.Length - 1 - i];
            }
        });
        string tid = $"{ComputeKh(device.OpenUdid).PadLeft(10, '0')[..10]}{ComputeKh(reversedUdid).PadLeft(9, '0')[..9]}";

        var p1 = CryptoHelper.ComputeMd5Hex($"{device.OpenUdid}_p1");
        var p2 = CryptoHelper.ComputeMd5Hex($"{device.OpenUdid}_p2");
        var p3 = CryptoHelper.ComputeMd5Hex($"{device.OpenUdid}_p3")[..24];
        string taid = $"{p1}{p2}{p3}";

        string resolvedIp = string.IsNullOrWhiteSpace(v4ip) ? ResolveLocalIpv4Address() : v4ip;

        string eOpenUdid = EscapeXml(device.OpenUdid);
        string eOsVersion = EscapeXml(device.OsVersion);
        string eAndroidId = EscapeXml(device.AndroidId);
        string eModel = EscapeXml(device.Model);
        string eV4ip = EscapeXml(resolvedIp);
        string eUin = EscapeXml(uin);
        string eAuthst = EscapeXml(authst);
        string eOpenId = EscapeXml(openId);
        string eAccessToken = EscapeXml(accessToken);
        string eVkey = EscapeXml(vkey);
        string eCoSinger = EscapeXml(coSingerStr);

        return string.Concat(
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>",
            "<root>",
            $"<OpenUDID>{eOpenUdid}</OpenUDID>",
            $"<udid>{eOpenUdid}</udid>",
            "<ct>11</ct><cv>12030508</cv><v>12030508</v>",
            $"<chid>74648</chid><os_ver>{eOsVersion}</os_ver>",
            $"<aid>{eAndroidId}</aid><phonetype>{eModel}</phonetype>",
            $"<devicelevel>{device.SdkInt}</devicelevel><newdevicelevel>{device.SdkInt}</newdevicelevel>",
            "<deviceScore>800.0</deviceScore>",
            "<QIMEI36></QIMEI36>",
            $"<taid>{taid}</taid>",
            $"<tmeAppID>qqmusic</tmeAppID><tid>{tid}</tid>",
            "<modeSwitch>6</modeSwitch><teenMode>0</teenMode>",
            $"<uid>{uidDigits}</uid><sid>{sid}</sid>",
            $"<OpenUDID2>{eOpenUdid}</OpenUDID2>",
            "<ui_mode>1</ui_mode><nettype>1030</nettype>",
            $"<tmeLoginType>{loginType}</tmeLoginType><tmeLoginMethod>2</tmeLoginMethod>",
            $"<fPersonality>0</fPersonality><wid>{uidDigits}</wid>",
            $"<v4ip>{eV4ip}</v4ip>",
            $"<qq>{eUin}</qq>",
            $"<authst>{eAuthst}</authst>",
            $"<psrf_qqopenid>{eOpenId}</psrf_qqopenid>",
            "<psrf_access_token_expiresAt>0</psrf_access_token_expiresAt>",
            $"<psrf_qqaccess_token>{eAccessToken}</psrf_qqaccess_token>",
            "<hotfix>100000000</hotfix>",
            $"<traceid>{traceId}</traceid>",
            "<cid>228</cid>",
            $"<item cmd=\"1\" optime=\"{effectiveOptime}\" nettype=\"1030\" QQ=\"{eUin}\" uid=\"{uidDigits}\" os=\"{eOsVersion}\" model=\"{eModel}\" version=\"12.3.5.8\" songtype=\"1\" playtype=\"4\" from=\"1,132,151,\" dts=\"0\" openstore=\"0\" crytype=\"5\" paytype=\"3\" desktoplyric=\"0\" playdevice=\"0\" playlist_mode=\"0\" outdev=\"0\" url=\"26\" playmode=\"{playMode}\" repeat_times=\"{Math.Max(0, repeatTimes)}\" cdn=\"\" cdnip=\"\" hasFirstBuffer=\"1\" hijackflag=\"0\" filetype=\"{fileTypeCode}\"{musicQualityAttr} err=\"0\" size=\"0\" time=\"{effectivePlaySec}\" retry=\"0\" issoftdecode=\"1\" component_type=\"2\" bandwidth_policy=\"0\" secondCacheCount=\"0\" wait_time=\"0\" player_retry=\"0\" audiotime=\"{Math.Max(0L, durationMs)}\" timekey=\"{timeKey}\" vkey=\"{eVkey}\" play_duration_mi=\"{effectivePlayMs}\" play_speed=\"{formattedSpeed}\" vip_level=\"65552\" audio_effect=\"0:0\"{string27Attr} songid=\"{songId}\" singerid=\"{effectiveSingerId}\" co_singer=\"{eCoSinger}\" listen_together=\"{listenTogetherFlag}\" fversion=\"0\"/>",
            "</root>"
        );
    }

    internal static string EncodePlayReportScene(PlayReportScene scene)
    {
        var json = string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"screen_on\":{(scene.ScreenOn ? 1 : 0)},\"app_in\":{(scene.AppIn ? 1 : 0)},\"app_time\":{Math.Max(0L, scene.AppTimeSec)},\"playpage_time\":{Math.Max(0L, scene.PlayPageTimeSec)}}}");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    internal static bool DecodePlayReportResponse(byte[] body, long songId = 0L)
    {
        if (body.Length == 0)
        {
            AppLogger.Warn("MusicApi.PlayStream", $"Empty report response: songId={songId}");
            return false;
        }

        byte[] payloadBytes;
        if (body is [0, 0, 0, 0, 0, ..] && body.Length > PlayReportZlibHeaderLen)
        {
            try
            {
                using var ms = new MemoryStream(body, PlayReportZlibHeaderLen, body.Length - PlayReportZlibHeaderLen);
                using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
                var decompressed = ReadBoundedBytes(zlib, MaxPlayReportResponseBytes);
                if (decompressed is null)
                {
                    AppLogger.Warn("MusicApi.PlayStream", $"Decompressed report response exceeded limit: songId={songId}");
                    return false;
                }
                payloadBytes = decompressed;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MusicApi.PlayStream", $"Report zlib decode failed (songId={songId}): {ex.Message}");
                return false;
            }
        }
        else if (body is [(byte)'{', ..])
        {
            payloadBytes = body;
        }
        else
        {
            AppLogger.Warn("MusicApi.PlayStream", $"Unexpected report response format: songId={songId}, size={body.Length}");
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            int code = doc.RootElement.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out var c) ? c : -1;
            if (code == 0) return true;

            string msg = "";
            if (doc.RootElement.TryGetProperty("msg", out var msgProp) && msgProp.ValueKind == JsonValueKind.String)
            {
                msg = msgProp.GetString() ?? "";
            }
            else if (doc.RootElement.TryGetProperty("errmsg", out var errProp) && errProp.ValueKind == JsonValueKind.String)
            {
                msg = errProp.GetString() ?? "";
            }
            AppLogger.Warn("MusicApi.PlayStream", $"Report rejected: songId={songId}, code={code}, msg={msg}");
            return false;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("MusicApi.PlayStream", $"Report JSON parse failed (songId={songId}): {ex.Message}");
            return false;
        }
    }

    private static byte[]? ReadBoundedBytes(Stream stream, int maxBytes)
    {
        using var outMs = new MemoryStream();
        var buffer = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) return null;
            outMs.Write(buffer, 0, read);
        }
        return outMs.ToArray();
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var outMs = new MemoryStream();
        var buffer = new byte[4096];
        int total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > maxBytes) return null;
            outMs.Write(buffer, 0, read);
        }
        return outMs.ToArray();
    }

    internal static string ResolveLocalIpv4Address()
    {
        try
        {
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up || iface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                {
                    continue;
                }
                foreach (var addr in iface.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = addr.Address.ToString();
                    if (!string.IsNullOrEmpty(ip) && ip != "127.0.0.1")
                    {
                        return ip;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("MusicApi.PlayStream", $"Failed to resolve local IPv4 address: {ex.Message}");
        }
        return "192.168.1.100";
    }

    private static string EscapeXml(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var sb = new StringBuilder(value.Length);
        foreach (char ch in value)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }
}
