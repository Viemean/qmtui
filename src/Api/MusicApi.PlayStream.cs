using System.Globalization;
using System.IO.Compression;
using System.Text;
using QmTui.Models;
using QmTui.Services;
using QmTui.Utils;

namespace QmTui.Api;

public sealed partial class MusicApi
{
    private const string PlayStreamTimeKeySalt = "gk2$Lh-&l4#!4iow";

    private static readonly HttpClient s_playStreamClient = new(HttpHelper.CreateDefaultHandler(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10)))
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    /// <summary>
    /// 向 stat6 数据网关上报歌曲单次流式收听时长流水。
    /// </summary>
    /// <param name="songId">数字格式曲目唯一标识符。</param>
    /// <param name="durationSec">音频总时长（秒）。</param>
    /// <param name="playTimeSec">当前片段实际播放有效时长（秒）。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>若上报被服务器成功接收返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static Task<bool> ReportPlayStreamAsync(
        long songId,
        int durationSec,
        int playTimeSec,
        CancellationToken ct = default) =>
        ReportPlayStreamAsync(songId, durationSec, playTimeSec, singerId: 0L, ct: ct);

    /// <summary>
    /// 向 stat6 数据网关上报歌曲单次流式收听时长流水（含完整播放上下文元数据）。
    /// </summary>
    /// <param name="songId">数字格式曲目唯一标识符。</param>
    /// <param name="durationSec">音频总时长（秒）。</param>
    /// <param name="playTimeSec">当前片段实际播放有效时长（秒）。</param>
    /// <param name="singerId">主歌手数字 ID。</param>
    /// <param name="coSingerIds">合作歌手数字 ID 列表。</param>
    /// <param name="playMode">播放模式编码（1=列表循环，2=随机，3=单曲循环）。</param>
    /// <param name="repeatTimes">连续单曲重播次数。</param>
    /// <param name="playSpeed">播放倍速。</param>
    /// <param name="listenTogether">是否处于一起听房间内。</param>
    /// <param name="qualityTier">实际播放音质档位。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>若上报被服务器成功接收返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static async Task<bool> ReportPlayStreamAsync(
        long songId,
        int durationSec,
        int playTimeSec,
        long singerId,
        IReadOnlyList<long>? coSingerIds = null,
        int playMode = 1,
        int repeatTimes = 0,
        float playSpeed = 1.0f,
        bool listenTogether = false,
        AudioQualityTier? qualityTier = null,
        CancellationToken ct = default)
    {
        if (songId <= 0 || playTimeSec < 5 || !UserSession.Current.IsLoggedIn)
        {
            return false;
        }

        try
        {
            var uin = UserSession.Current.Uin;
            var authst = UserSession.Current.MusicKey ?? "";
            var device = DeviceReportService.GetDeviceInfo();
            long optime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var cookies = UserSession.Current.Cookies;
            cookies.TryGetValue("psrf_qqopenid", out var openId);
            cookies.TryGetValue("psrf_qqaccess_token", out var accessToken);

            var xml = BuildPlayStreamXml(
                songId: songId,
                durationSec: durationSec,
                playTimeSec: playTimeSec,
                device: device,
                uin: uin,
                authst: authst,
                openId: openId ?? "",
                accessToken: accessToken ?? "",
                optime: optime,
                singerId: singerId,
                coSingerIds: coSingerIds,
                playMode: playMode,
                repeatTimes: repeatTimes,
                playSpeed: playSpeed,
                listenTogether: listenTogether,
                qualityTier: qualityTier);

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
            bool success = resp.IsSuccessStatusCode;
            if (success)
            {
                AppLogger.Info("MusicApi.PlayStream", $"Reported {playTimeSec}s for songId={songId} (tier={qualityTier}, mode={playMode}, model={device.Model})");
            }
            else
            {
                AppLogger.Warn("MusicApi.PlayStream", $"Report failed with status {resp.StatusCode} for songId={songId}");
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
        int durationSec,
        int playTimeSec,
        DeviceReportInfo device,
        string uin,
        string authst,
        string openId,
        string accessToken,
        long optime,
        long singerId = 0L,
        IReadOnlyList<long>? coSingerIds = null,
        int playMode = 1,
        int repeatTimes = 0,
        float playSpeed = 1.0f,
        bool listenTogether = false,
        AudioQualityTier? qualityTier = null)
    {
        long playTimeMs = (long)playTimeSec * 1000;
        int loginType = authst.StartsWith("W_X", StringComparison.Ordinal) ? 1 : 2;
        long effectiveSingerId = Math.Max(0L, singerId);
        string coSingerStr = coSingerIds == null
            ? ""
            : string.Join(',', coSingerIds.Where(id => id > 0 && id != effectiveSingerId).Distinct());

        float clampedSpeed = Math.Max(0.25f, playSpeed);
        string formattedSpeed = clampedSpeed.ToString("0.0#", CultureInfo.InvariantCulture);
        int listenTogetherFlag = listenTogether ? 1 : 0;
        var (fileTypeCode, musicQualityCode) = MapQualityTierToReportCodes(qualityTier);
        string musicQualityAttr = musicQualityCode > 0 ? $" music_quality=\"{musicQualityCode}\"" : "";

        var timeKey = CryptoHelper.ComputeMd5Hex($"{optime}{playTimeSec}{uin}{PlayStreamTimeKeySalt}").ToUpperInvariant();
        var vkey = CryptoHelper.ComputeMd5Hex($"{device.OpenUdid}:{optime}");

        int hUid = 0;
        foreach (char ch in device.OpenUdid)
        {
            hUid = 31 * hUid + ch;
        }
        string uidDigits = Math.Abs((long)hUid).ToString(CultureInfo.InvariantCulture).PadLeft(10, '0')[..10];

        int hTrace = 0;
        string traceSeed = $"{device.OpenUdid}:{optime}";
        foreach (char ch in traceSeed)
        {
            hTrace = 31 * hTrace + ch;
        }
        string traceId = $"11_{Math.Abs((long)hTrace).ToString(CultureInfo.InvariantCulture).PadLeft(11, '0')[..11]}_{optime}";

        string sid = DateTimeOffset.FromUnixTimeSeconds(optime).ToLocalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + uidDigits;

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

        string eOpenUdid = EscapeXml(device.OpenUdid);
        string eOsVersion = EscapeXml(device.OsVersion);
        string eAndroidId = EscapeXml(device.AndroidId);
        string eModel = EscapeXml(device.Model);
        string eUin = EscapeXml(uin);
        string eAuthst = EscapeXml(authst);
        string eOpenId = EscapeXml(openId);
        string eAccessToken = EscapeXml(accessToken);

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
            "<v4ip>192.168.1.100</v4ip>",
            $"<qq>{eUin}</qq>",
            $"<authst>{eAuthst}</authst>",
            $"<psrf_qqopenid>{eOpenId}</psrf_qqopenid>",
            "<psrf_access_token_expiresAt>0</psrf_access_token_expiresAt>",
            $"<psrf_qqaccess_token>{eAccessToken}</psrf_qqaccess_token>",
            "<hotfix>100000000</hotfix>",
            $"<traceid>{traceId}</traceid>",
            "<cid>228</cid>",
            $"<item cmd=\"1\" optime=\"{optime}\" nettype=\"1030\" QQ=\"{eUin}\" uid=\"{uidDigits}\" os=\"{eOsVersion}\" model=\"{eModel}\" version=\"12.3.5.8\" songtype=\"1\" playtype=\"4\" from=\"1,132,151,\" dts=\"0\" openstore=\"0\" crytype=\"5\" paytype=\"3\" desktoplyric=\"0\" playdevice=\"0\" playlist_mode=\"0\" outdev=\"0\" url=\"26\" playmode=\"{playMode}\" repeat_times=\"{Math.Max(0, repeatTimes)}\" cdn=\"\" cdnip=\"\" hasFirstBuffer=\"1\" hijackflag=\"0\" filetype=\"{fileTypeCode}\"{musicQualityAttr} err=\"0\" size=\"0\" time=\"{playTimeSec}\" retry=\"0\" issoftdecode=\"1\" component_type=\"2\" bandwidth_policy=\"0\" secondCacheCount=\"0\" wait_time=\"0\" player_retry=\"0\" audiotime=\"{durationSec}\" timekey=\"{timeKey}\" vkey=\"{vkey}\" play_duration_mi=\"{playTimeMs}\" play_speed=\"{formattedSpeed}\" vip_level=\"65552\" audio_effect=\"0:0\" songid=\"{songId}\" singerid=\"{effectiveSingerId}\" co_singer=\"{coSingerStr}\" listen_together=\"{listenTogetherFlag}\" fversion=\"0\"/>",
            "</root>"
        );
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
