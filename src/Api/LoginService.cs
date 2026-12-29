using System.Text;
using System.Text.Json;
using System.Net;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Api;

public sealed partial class LoginService
{
    private static readonly HttpClientHandler s_handler = new()
    {
        UseCookies = false,
        AllowAutoRedirect = false
    };

    private static readonly HttpClient s_http = new(s_handler)
    {
        Timeout = TimeSpan.FromSeconds(40)
    };

    private static readonly string s_loginReferer = "https://xui.ptlogin2.qq.com/cgi-bin/xlogin?appid=716027609&daid=383&style=33&login_text=%E7%99%BB%E5%BD%95&hide_title_bar=1&hide_border=1&target=self&s_url=https%3A%2F%2Fgraph.qq.com%2Foauth2.0%2Flogin_jump&pt_3rd_aid=100497308";

    static LoginService()
    {
        s_http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36");
        s_http.DefaultRequestHeaders.Referrer = new Uri(s_loginReferer);
    }
    public enum QrLoginType
    {
        OfficialApp
    }

    public enum QrLoginEvent
    {
        Done,
        Waiting,
        Confirming,
        Expired,
        Refused,
        Error
    }

    public sealed record QrCodeResult(byte[] ImageBytes, string MimeType, List<string> AsciiLines, QrLoginType Type, string Identifier);

    public sealed record PollStatus(QrLoginEvent Event, int Code, string Message);

    /// <summary>
    /// 获取扫码登录方式显示名称。
    /// </summary>
    /// <param name="type">扫码登录方式枚举。</param>
    /// <returns>显示名称字符串。</returns>
    public static string GetLoginTypeName(QrLoginType type) => "QQ / 微信 / QQ 音乐";

    /// <summary>
    /// 拉取统一官方通道登录二维码。
    /// </summary>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>二维码结果；失败或取消时返回 <see langword="null"/>。</returns>
    public static Task<QrCodeResult?> FetchQrCodeAsync(CancellationToken ct = default) =>
        FetchQrCodeAsync(QrLoginType.OfficialApp, ct);

    /// <summary>
    /// 拉取指定渠道的登录二维码图像与会话标识。
    /// </summary>
    /// <param name="type">扫码登录方式枚举。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>二维码结果；失败或取消时返回 <see langword="null"/>。</returns>
    public static async Task<QrCodeResult?> FetchQrCodeAsync(QrLoginType type, CancellationToken ct = default)
    {
        try
        {
            var qr = await FetchOfficialAppQrCodeAsync(ct).ConfigureAwait(false);
            await TrySaveQrCodeAsync(qr.ImageBytes, qr.MimeType, ct).ConfigureAwait(false);
            return qr;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLogger.Error("LoginService", $"FetchQrCodeAsync ({type}) failed", ex);
            return null;
        }
    }

    private static async Task<QrCodeResult> FetchOfficialAppQrCodeAsync(CancellationToken ct)
    {
        const string payload = "{\"comm\":{\"ct\":11,\"cv\":14090008},\"req_0\":{\"module\":\"music.login.LoginServer\",\"method\":\"CreateQRCode\",\"param\":{\"tmeAppID\":\"qqmusic\",\"ct\":11,\"cv\":14090008}}}";
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 14)");
        using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var data = doc.RootElement.GetProperty("req_0").GetProperty("data");
        var dataUrl = data.GetProperty("qrcode").GetString() ?? "";
        var identifier = data.GetProperty("qrcodeID").GetString() ?? "";
        var comma = dataUrl.IndexOf(',');
        if (comma < 0 || string.IsNullOrEmpty(identifier)) throw new InvalidDataException("登录二维码响应不完整");

        var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
        return new QrCodeResult(bytes, "image/png", PngQrReader.DecodeToBlockText(bytes), QrLoginType.OfficialApp, identifier);
    }

    private static async Task TrySaveQrCodeAsync(byte[] bytes, string mimeType, CancellationToken ct)
    {
        try
        {
            var extension = mimeType == "image/jpeg" ? "jpg" : "png";
            var targetPath = Path.Combine(Path.GetTempPath(), $"qmtui_login_qr.{extension}");
            await File.WriteAllBytesAsync(targetPath, bytes, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLogger.Debug("LoginService", $"Unable to save temporary QR image: {ex.Message}");
        }
    }

    private static async Task<bool> ExchangeDirectCredentialAsync(string payload, QrLoginType type, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 14)");
        using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("req_0", out var login) ||
            !login.TryGetProperty("code", out var codeElement) ||
            codeElement.GetInt32() != 0 ||
            !login.TryGetProperty("data", out var data))
        {
            AppLogger.Error("LoginService", $"{type} credential exchange failed");
            return false;
        }

        return await SaveCredentialAsync(data, type, ct).ConfigureAwait(false);
    }

    private static async Task<bool> SaveCredentialAsync(JsonElement data, QrLoginType type, CancellationToken ct)
    {
        var musicId = GetJsonString(data, "str_musicid");
        if (string.IsNullOrEmpty(musicId)) musicId = GetJsonString(data, "musicid");
        var musicKey = GetJsonString(data, "musickey");
        if (string.IsNullOrEmpty(musicId) || string.IsNullOrEmpty(musicKey)) return false;

        var rawLoginType = GetJsonString(data, "tmeLoginType");
        var isWeChat = rawLoginType == "1" || musicKey.StartsWith("W_X_");
        var actualLoginType = (type == QrLoginType.OfficialApp || rawLoginType == "6")
            ? "6"
            : (isWeChat ? "1" : "2");

        var cookies = new Dictionary<string, string>
        {
            ["musicid"] = musicId,
            ["uin"] = musicId,
            ["qqmusic_uin"] = musicId,
            ["qqmusic_key"] = musicKey,
            ["qm_keyst"] = musicKey,
            ["musickey"] = musicKey,
            ["qqmusic_version"] = "17",
            ["qqmusic_miniversion"] = "70",
            ["tmeLoginType"] = actualLoginType
        };

        var openid = GetJsonString(data, isWeChat ? "psrf_wxopenid" : "psrf_qqopenid");
        if (string.IsNullOrEmpty(openid)) openid = GetJsonString(data, "openid");
        if (!string.IsNullOrEmpty(openid))
        {
            cookies["openid"] = openid;
            cookies[isWeChat ? "psrf_wxopenid" : "psrf_qqopenid"] = openid;
        }

        var accessToken = GetJsonString(data, isWeChat ? "psrf_wx_access_token" : "psrf_qqaccess_token");
        if (string.IsNullOrEmpty(accessToken)) accessToken = GetJsonString(data, "access_token");
        if (!string.IsNullOrEmpty(accessToken))
        {
            cookies["access_token"] = accessToken;
            cookies[isWeChat ? "psrf_wx_access_token" : "psrf_qqaccess_token"] = accessToken;
        }

        var refreshToken = GetJsonString(data, "refresh_token");
        if (string.IsNullOrEmpty(refreshToken)) refreshToken = GetJsonString(data, isWeChat ? "psrf_wxrefresh_token" : "psrf_qqrefresh_token");
        if (!string.IsNullOrEmpty(refreshToken))
        {
            cookies["refresh_token"] = refreshToken;
            cookies[isWeChat ? "psrf_wxrefresh_token" : "psrf_qqrefresh_token"] = refreshToken;
        }

        AddCredentialCookie(data, cookies, "refresh_key", "refresh_key");

        var unionid = GetJsonString(data, isWeChat ? "psrf_wxunionid" : "psrf_qqunionid");
        if (string.IsNullOrEmpty(unionid)) unionid = GetJsonString(data, "unionid");
        if (!string.IsNullOrEmpty(unionid))
        {
            cookies["unionid"] = unionid;
            cookies[isWeChat ? "psrf_wxunionid" : "psrf_qqunionid"] = unionid;
        }

        var previousUin = UserSession.Current.Uin;
        if (!string.Equals(previousUin, musicId, StringComparison.Ordinal))
        {
            ResetAutoRefreshCooldown();
        }
        int parsedLoginType = int.TryParse(actualLoginType, out var ltNum) ? ltNum : (isWeChat ? 1 : 2);
        ApplyLoginMetadataCookies(cookies, data, parsedLoginType);

        UserSession.Current.Uin = musicId;
        UserSession.Current.Nick = GetJsonString(data, "nick");
        if (string.IsNullOrWhiteSpace(UserSession.Current.Nick)) UserSession.Current.Nick = $"用户_{musicId}";
        UserSession.Current.MusicKey = musicKey;
        UserSession.Current.Cookies = cookies;
        UserSession.Current.Save();
        await MusicApi.RefreshCurrentUserProfileAsync(ct).ConfigureAwait(false);
        AppLogger.Info("LoginService", $"{GetLoginTypeName(type)} login credentials stored successfully");
        return true;
    }

    internal static void ApplyLoginMetadataCookies(
        Dictionary<string, string> cookies,
        JsonElement data,
        int loginType,
        long? nowSecondsOverride = null)
    {
        AddCredentialCookie(data, cookies, "refresh_key", "refresh_key");

        var unionid = GetJsonString(data, "unionid");
        if (string.IsNullOrEmpty(unionid)) unionid = GetJsonString(data, "psrf_wxunionid");
        if (string.IsNullOrEmpty(unionid)) unionid = GetJsonString(data, "psrf_qqunionid");
        if (!string.IsNullOrEmpty(unionid))
        {
            cookies["unionid"] = unionid;
            if (loginType == 1) cookies["psrf_wxunionid"] = unionid;
            if (loginType == 2) cookies["psrf_qqunionid"] = unionid;
        }

        var expiredAt = GetJsonString(data, "expired_at");
        if (long.TryParse(expiredAt, out var expVal) && expVal > 0L)
        {
            cookies["expired_at"] = expVal.ToString();
        }

        long nowSeconds = nowSecondsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var createTimeStr = GetJsonString(data, "musickeyCreateTime");
        long createTime = long.TryParse(createTimeStr, out var ctVal) && ctVal > 0L ? ctVal : nowSeconds;
        cookies["musickeyCreateTime"] = createTime.ToString();

        var keyExpiresIn = GetJsonString(data, "keyExpiresIn");
        if (long.TryParse(keyExpiresIn, out var keVal) && keVal > 0L)
        {
            cookies["keyExpiresIn"] = keVal.ToString();
        }

        var needRefreshIn = GetJsonString(data, "needRefreshKeyIn");
        if (long.TryParse(needRefreshIn, out var nrVal) && nrVal > 0L)
        {
            cookies["needRefreshKeyIn"] = nrVal.ToString();
        }
    }

    private static void AddCredentialCookie(JsonElement data, Dictionary<string, string> cookies, string property, string cookieName)
    {
        var value = GetJsonString(data, property);
        if (!string.IsNullOrEmpty(value)) cookies[cookieName] = value;
    }

    private static string GetJsonString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => ""
        };
    }

    /// <summary>
    /// 确保存在有效的 musickey，若缺失则自动通过 OAuth2/RefreshToken 续期
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若成功确保或刷新 musickey 有效则为 true；否则为 false。</returns>
    public static Task<bool> EnsureMusicKeyAsync(CancellationToken ct = default) =>
        EnsureMusicKeyAsync(false, ct);

    private static readonly SemaphoreSlim s_refreshMutex = new(1, 1);
    private const long AutoRefreshFailureCooldownMs = 5L * 60L * 1000L;
    private static long s_lastAutoRefreshFailureMs;

    internal static void ResetAutoRefreshCooldown() => Interlocked.Exchange(ref s_lastAutoRefreshFailureMs, 0L);

    /// <summary>
    /// 确保存在有效的 musickey，若缺失、到达续期窗口或强制刷新则自动执行续期。
    /// </summary>
    /// <param name="forceRefresh">是否强制刷新票据。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若成功确保或刷新 musickey 有效则为 true；否则为 false。</returns>
    public static async Task<bool> EnsureMusicKeyAsync(bool forceRefresh, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            var hasKey = UserSession.Current.Cookies.TryGetValue("qm_keyst", out var mk) && !string.IsNullOrEmpty(mk);
            if (hasKey && !UserSession.Current.NeedsMusicKeyRefresh())
            {
                return true;
            }
            if (hasKey && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Interlocked.Read(ref s_lastAutoRefreshFailureMs) < AutoRefreshFailureCooldownMs)
            {
                return true;
            }
        }

        await s_refreshMutex.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh)
            {
                var hasKeyAfterLock = UserSession.Current.Cookies.TryGetValue("qm_keyst", out var keyAfterLock) && !string.IsNullOrEmpty(keyAfterLock);
                if (hasKeyAfterLock && !UserSession.Current.NeedsMusicKeyRefresh())
                {
                    return true;
                }
                if (hasKeyAfterLock && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Interlocked.Read(ref s_lastAutoRefreshFailureMs) < AutoRefreshFailureCooldownMs)
                {
                    return true;
                }
            }

            var cookies = UserSession.Current.Cookies;
            var currentKey = UserSession.Current.MusicKey;
            if (string.IsNullOrEmpty(currentKey) && cookies.TryGetValue("qm_keyst", out var mk1)) currentKey = mk1;
            if (string.IsNullOrEmpty(currentKey) && cookies.TryGetValue("musickey", out var mk2)) currentKey = mk2;

            var currentUin = UserSession.Current.Uin;
            if (string.IsNullOrEmpty(currentUin) && cookies.TryGetValue("musicid", out var mid1)) currentUin = mid1;
            if (string.IsNullOrEmpty(currentUin) && cookies.TryGetValue("uin", out var mid2)) currentUin = mid2;

            var isWeChat = (cookies.TryGetValue("tmeLoginType", out var lt) && lt == "1") ||
                           (!string.IsNullOrEmpty(currentKey) && currentKey.StartsWith("W_X_"));

            var refreshKey = cookies.TryGetValue("refresh_key", out var rk) ? rk : "";
            var rawLoginType = cookies.TryGetValue("tmeLoginType", out var rlt) && int.TryParse(rlt, out var lti) && (lti == 1 || lti == 2 || lti == 6) ? lti : (isWeChat ? 1 : 2);

            var refreshToken = cookies.TryGetValue("refresh_token", out var rt) && !string.IsNullOrEmpty(rt) ? rt
                : (isWeChat
                    ? (cookies.TryGetValue("psrf_wxrefresh_token", out var wxrt) ? wxrt : "")
                    : (cookies.TryGetValue("psrf_qqrefresh_token", out var qqrt) ? qqrt : ""));

            var openid = isWeChat
                ? (cookies.TryGetValue("openid", out var wxop) && !string.IsNullOrEmpty(wxop) ? wxop : (cookies.TryGetValue("psrf_wxopenid", out var pop) ? pop : ""))
                : (cookies.TryGetValue("psrf_qqopenid", out var qqop) && !string.IsNullOrEmpty(qqop) ? qqop : (cookies.TryGetValue("openid", out var op) ? op : ""));

            var accessToken = isWeChat
                ? (cookies.TryGetValue("access_token", out var wxat) && !string.IsNullOrEmpty(wxat) ? wxat : (cookies.TryGetValue("psrf_wx_access_token", out var pat) ? pat : ""))
                : (cookies.TryGetValue("psrf_qqaccess_token", out var qqat) && !string.IsNullOrEmpty(qqat) ? qqat : (cookies.TryGetValue("access_token", out var at) ? at : ""));

            if (!string.IsNullOrEmpty(refreshToken) && !string.IsNullOrEmpty(currentUin))
            {
                AppLogger.Info("LoginService", "EnsureMusicKeyAsync: Attempting token refresh via music.login.LoginServer (Channel 1)...");
                if (await RefreshOfficialAppTokenAsync(currentUin, refreshToken, refreshKey, rawLoginType, openid, accessToken, ct).ConfigureAwait(false))
                {
                    ResetAutoRefreshCooldown();
                    return true;
                }
            }

            if (isWeChat && !string.IsNullOrEmpty(refreshToken) && !string.IsNullOrEmpty(currentUin))
            {
                AppLogger.Info("LoginService", "EnsureMusicKeyAsync: Attempting token refresh via WeChat LoginServer (Channel 2)...");
                if (await RefreshWeChatLoginTokenAsync(currentUin, currentKey ?? "", refreshToken, openid, ct).ConfigureAwait(false))
                {
                    ResetAutoRefreshCooldown();
                    return true;
                }
            }

            if (!isWeChat && !string.IsNullOrEmpty(openid) && !string.IsNullOrEmpty(accessToken))
            {
                var qqRefreshToken = cookies.TryGetValue("psrf_qqrefresh_token", out var qrt) && !string.IsNullOrEmpty(qrt) ? qrt
                    : (cookies.TryGetValue("refresh_token", out var grt) ? grt : "");
                AppLogger.Info("LoginService", "EnsureMusicKeyAsync: Attempting token refresh via QQConnectLogin.LoginServer (Channel 3)...");
                if (await RefreshQQLoginTokenAsync(openid, accessToken, qqRefreshToken, currentUin, currentKey ?? "", ct).ConfigureAwait(false))
                {
                    ResetAutoRefreshCooldown();
                    return true;
                }
            }

            Interlocked.Exchange(ref s_lastAutoRefreshFailureMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return false;
        }
        finally
        {
            s_refreshMutex.Release();
        }
    }

    /// <summary>
    /// 使用当前已有的 musickey 与 uin 申请 90 天的凭据续期
    /// </summary>
    /// <param name="uin">用户账号标识。</param>
    /// <param name="musickey">音乐会话凭据密钥。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>若凭据续期成功返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static async Task<bool> RefreshByExistingMusicKeyAsync(string uin, string musickey, CancellationToken ct = default)
    {
        try
        {
            var cleanUin = uin.TrimStart('o');
            var payload = $"{{\"comm\":{{\"ct\":11,\"cv\":14090008,\"v\":14090008,\"platform\":\"android\"}},\"login\":{{\"module\":\"QQConnectLogin.LoginServer\",\"method\":\"QQLogin\",\"param\":{{\"musicid\":\"{cleanUin}\",\"musickey\":\"{musickey}\",\"expired_in\":7776000}}}}}}";

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 14)");

            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }

            using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("login", out var loginObj) &&
                loginObj.TryGetProperty("code", out var codeProp) && codeProp.GetInt32() == 0 &&
                loginObj.TryGetProperty("data", out var loginData))
            {
                return await ApplyLoginDataAsync(loginData, UserSession.Current.Cookies, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("LoginService", $"RefreshByExistingMusicKey exception: {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// 通过 QQConnectLogin.LoginServer 使用 access_token 与 refresh_token 续期 musickey
    /// </summary>
    /// <param name="openid">QQ 互联 openid。</param>
    /// <param name="accessToken">QQ 互联 access_token。</param>
    /// <param name="refreshToken">QQ 互联 refresh_token。</param>
    /// <param name="musicId">用户标识。</param>
    /// <param name="musicKey">当前生效密钥。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>若续期成功则为 true；否则为 false。</returns>
    public static async Task<bool> RefreshQQLoginTokenAsync(
        string openid,
        string accessToken,
        string refreshToken = "",
        string musicId = "",
        string musicKey = "",
        CancellationToken ct = default)
    {
        try
        {
            var musicLoginUrl = "https://u.y.qq.com/cgi-bin/musicu.fcg";
            var cleanMusicId = (string.IsNullOrEmpty(musicId) ? UserSession.Current.Uin : musicId).TrimStart('o');
            var currentKey = string.IsNullOrEmpty(musicKey) ? UserSession.Current.MusicKey : musicKey;
            var currentRefreshToken = !string.IsNullOrEmpty(refreshToken) ? refreshToken
                : (UserSession.Current.Cookies.TryGetValue("refresh_token", out var rt) ? rt
                : (UserSession.Current.Cookies.TryGetValue("psrf_qqrefresh_token", out var qrt) ? qrt : ""));

            var sb = new StringBuilder(512);
            sb.Append("{\"comm\":{\"ct\":19,\"cv\":1,\"tmeLoginType\":\"1\"},\"login\":{\"module\":\"QQConnectLogin.LoginServer\",\"method\":\"QQLogin\",\"param\":{");
            sb.Append("\"openid\":\"").Append(JsonEncodedText.Encode(openid)).Append("\",");
            sb.Append("\"access_token\":\"").Append(JsonEncodedText.Encode(accessToken)).Append("\",");
            if (!string.IsNullOrEmpty(currentRefreshToken))
            {
                sb.Append("\"refresh_token\":\"").Append(JsonEncodedText.Encode(currentRefreshToken)).Append("\",");
            }
            if (!string.IsNullOrEmpty(cleanMusicId))
            {
                if (long.TryParse(cleanMusicId, out var numUin) && numUin > 0L)
                {
                    sb.Append("\"musicid\":").Append(numUin).Append(',');
                }
                else
                {
                    sb.Append("\"musicid\":\"").Append(JsonEncodedText.Encode(cleanMusicId)).Append("\",");
                }
            }
            if (!string.IsNullOrEmpty(currentKey))
            {
                sb.Append("\"musickey\":\"").Append(JsonEncodedText.Encode(currentKey)).Append("\",");
            }
            sb.Append("\"onlyNeedAccessToken\":0,");
            sb.Append("\"forceRefreshToken\":").Append(string.IsNullOrEmpty(currentRefreshToken) ? '1' : '0').Append(',');
            sb.Append("\"appid\":100497308}}}");
            var payload = sb.ToString();

            using var loginReq = new HttpRequestMessage(HttpMethod.Post, musicLoginUrl);
            loginReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            loginReq.Headers.TryAddWithoutValidation("Origin", "https://y.qq.com");
            var cookieHeader = UserSession.Current.GetCookieHeader();
            if (!string.IsNullOrEmpty(cookieHeader))
            {
                loginReq.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }
            loginReq.Headers.Referrer = new Uri("https://y.qq.com/");

            using var loginResp = await s_http.SendAsync(loginReq, ct).ConfigureAwait(false);
            var loginRespJson = await loginResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(loginRespJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("login", out var loginObj) &&
                loginObj.TryGetProperty("code", out var codeProp) && codeProp.GetInt32() == 0 &&
                loginObj.TryGetProperty("data", out var loginData))
            {
                return await ApplyLoginDataAsync(loginData, UserSession.Current.Cookies, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LoginService", $"RefreshQQLoginTokenAsync exception: {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// 使用微信登录下发的 refresh_token 与 openid 刷新 musickey 凭据。
    /// </summary>
    /// <returns>若刷新并更新凭据成功则为 true，否则为 false。</returns>
    public static async Task<bool> RefreshWeChatLoginTokenAsync(
        string musicId,
        string musicKey,
        string refreshToken,
        string openid = "",
        CancellationToken ct = default)
    {
        try
        {
            var cleanUin = musicId.TrimStart('o');
            long.TryParse(cleanUin, out var numericUin);

            var sb = new StringBuilder(512);
            sb.Append("{\"comm\":{\"ct\":11,\"cv\":14090008,\"v\":14090008,\"chid\":\"10003505\",\"tmeAppID\":\"qqmusic\",\"tmeLoginType\":1},");
            sb.Append("\"req_0\":{\"module\":\"music.login.LoginServer\",\"method\":\"Login\",\"param\":{");
            sb.Append("\"openid\":\"").Append(JsonEncodedText.Encode(openid)).Append("\",");
            sb.Append("\"refresh_token\":\"").Append(JsonEncodedText.Encode(refreshToken)).Append("\",");
            sb.Append("\"str_musicid\":\"").Append(JsonEncodedText.Encode(musicId)).Append("\",");
            if (numericUin > 0L)
            {
                sb.Append("\"musicid\":").Append(numericUin).Append(',');
            }
            sb.Append("\"musickey\":\"").Append(JsonEncodedText.Encode(musicKey)).Append("\",");
            sb.Append("\"unionid\":\"\",\"refresh_key\":\"\",\"loginMode\":2}}}");
            var payload = sb.ToString();

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 14)");

            using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("req_0", out var req0) ||
                !req0.TryGetProperty("code", out var codeElem) ||
                codeElem.GetInt32() != 0 ||
                !req0.TryGetProperty("data", out var data))
            {
                AppLogger.Warn("LoginService", "RefreshWeChatLoginToken failed");
                return false;
            }

            var newMusicKey = GetJsonString(data, "musickey");
            if (string.IsNullOrEmpty(newMusicKey)) return false;

            var cookies = UserSession.Current.Cookies;
            cookies["musickey"] = newMusicKey;
            cookies["qm_keyst"] = newMusicKey;
            cookies["qqmusic_key"] = newMusicKey;
            cookies["tmeLoginType"] = "1";

            var newRefreshToken = GetJsonString(data, "refresh_token");
            if (string.IsNullOrEmpty(newRefreshToken)) newRefreshToken = GetJsonString(data, "psrf_wxrefresh_token");
            if (string.IsNullOrEmpty(newRefreshToken)) newRefreshToken = refreshToken;
            if (!string.IsNullOrEmpty(newRefreshToken))
            {
                cookies["refresh_token"] = newRefreshToken;
                cookies["psrf_wxrefresh_token"] = newRefreshToken;
            }

            var retOpenid = GetJsonString(data, "openid");
            if (string.IsNullOrEmpty(retOpenid)) retOpenid = openid;
            if (!string.IsNullOrEmpty(retOpenid))
            {
                cookies["openid"] = retOpenid;
                cookies["psrf_wxopenid"] = retOpenid;
            }

            var retAccessToken = GetJsonString(data, "access_token");
            if (string.IsNullOrEmpty(retAccessToken)) retAccessToken = GetJsonString(data, "psrf_wx_access_token");
            if (!string.IsNullOrEmpty(retAccessToken))
            {
                cookies["access_token"] = retAccessToken;
                cookies["psrf_wx_access_token"] = retAccessToken;
            }

            ApplyLoginMetadataCookies(cookies, data, 1);
            UserSession.Current.MusicKey = newMusicKey;
            UserSession.Current.Save();
            await MusicApi.RefreshCurrentUserProfileAsync(ct).ConfigureAwait(false);
            AppLogger.Info("LoginService", "Refreshed WeChat credentials stored successfully");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LoginService", $"RefreshWeChatLoginToken exception: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 使用移动端官方 App 登录下发的 refresh_token 与 refresh_key 刷新 musickey 凭据。
    /// </summary>
    /// <param name="musicId">用户识别标识（musicid 或 uin）。</param>
    /// <param name="refreshToken">官方登录下发的长效刷新令牌。</param>
    /// <param name="refreshKey">官方登录下发的刷新密钥。</param>
    /// <param name="loginType">登录类型（1 为微信，2 为 QQ）。</param>
    /// <param name="openid">第三方 openid 标识。</param>
    /// <param name="accessToken">第三方 access_token 标识。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>若刷新成功并更新凭据返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static async Task<bool> RefreshOfficialAppTokenAsync(
        string musicId,
        string refreshToken,
        string refreshKey = "",
        int loginType = 2,
        string openid = "",
        string accessToken = "",
        CancellationToken ct = default)
    {
        try
        {
            var cleanId = musicId.TrimStart('o');
            if (!long.TryParse(cleanId, out var numericUin)) return false;

            var cookies = UserSession.Current.Cookies;
            var currentMusicKey = UserSession.Current.MusicKey;
            if (string.IsNullOrEmpty(currentMusicKey) && cookies.TryGetValue("qm_keyst", out var mk)) currentMusicKey = mk;
            if (string.IsNullOrEmpty(currentMusicKey) && cookies.TryGetValue("musickey", out var mk2)) currentMusicKey = mk2;

            var isWeChat = (cookies.TryGetValue("tmeLoginType", out var lt) && lt == "1") ||
                           (!string.IsNullOrEmpty(currentMusicKey) && currentMusicKey.StartsWith("W_X_")) ||
                           loginType == 1;
            var actualLoginType = (loginType == 1 || loginType == 2 || loginType == 6)
                ? loginType
                : (isWeChat ? 1 : 2);

            var targetOpenid = openid;
            if (string.IsNullOrEmpty(targetOpenid))
            {
                targetOpenid = isWeChat
                    ? (cookies.TryGetValue("openid", out var wxop) && !string.IsNullOrEmpty(wxop) ? wxop : (cookies.TryGetValue("psrf_wxopenid", out var pop) ? pop : ""))
                    : (cookies.TryGetValue("psrf_qqopenid", out var qqop) && !string.IsNullOrEmpty(qqop) ? qqop : (cookies.TryGetValue("openid", out var op) ? op : ""));
            }

            var targetAccessToken = accessToken;
            if (string.IsNullOrEmpty(targetAccessToken))
            {
                targetAccessToken = isWeChat
                    ? (cookies.TryGetValue("access_token", out var wxat) && !string.IsNullOrEmpty(wxat) ? wxat : (cookies.TryGetValue("psrf_wx_access_token", out var pat) ? pat : ""))
                    : (cookies.TryGetValue("psrf_qqaccess_token", out var qqat) && !string.IsNullOrEmpty(qqat) ? qqat : (cookies.TryGetValue("access_token", out var at) ? at : ""));
            }

            var sb = new StringBuilder(512);
            sb.Append("{\"comm\":{\"ct\":11,\"cv\":14090008,\"v\":14090008,\"chid\":\"10003505\",\"tmeAppID\":\"qqmusic\",\"tmeLoginType\":")
              .Append(actualLoginType).Append("},\"req_0\":{\"module\":\"music.login.LoginServer\",\"method\":\"Login\",\"param\":{")
              .Append("\"musicid\":").Append(numericUin)
              .Append(",\"str_musicid\":\"").Append(JsonEncodedText.Encode(musicId)).Append('"')
              .Append(",\"refresh_token\":\"").Append(JsonEncodedText.Encode(refreshToken)).Append('"');

            if (!string.IsNullOrEmpty(refreshKey))
            {
                sb.Append(",\"refresh_key\":\"").Append(JsonEncodedText.Encode(refreshKey)).Append('"');
            }
            if (!string.IsNullOrEmpty(currentMusicKey))
            {
                sb.Append(",\"musickey\":\"").Append(JsonEncodedText.Encode(currentMusicKey)).Append('"');
            }
            if (!string.IsNullOrEmpty(targetOpenid))
            {
                sb.Append(",\"openid\":\"").Append(JsonEncodedText.Encode(targetOpenid)).Append('"');
            }
            if (!string.IsNullOrEmpty(targetAccessToken))
            {
                sb.Append(",\"access_token\":\"").Append(JsonEncodedText.Encode(targetAccessToken)).Append('"');
            }
            sb.Append(",\"loginMode\":2}}}");
            var payload = sb.ToString();

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("User-Agent", "QQMusic 14090008(android 14)");

            using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return false;
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("req_0", out var req0) ||
                !req0.TryGetProperty("code", out var codeElem) ||
                codeElem.GetInt32() != 0 ||
                !req0.TryGetProperty("data", out var data))
            {
                AppLogger.Warn("LoginService", "RefreshOfficialAppToken failed");
                return false;
            }

            var newMusicKey = GetJsonString(data, "musickey");
            if (string.IsNullOrEmpty(newMusicKey)) return false;

            var cookieDict = UserSession.Current.Cookies;
            cookieDict["musickey"] = newMusicKey;
            cookieDict["qm_keyst"] = newMusicKey;
            cookieDict["qqmusic_key"] = newMusicKey;
            cookieDict["tmeLoginType"] = actualLoginType.ToString();

            var newRefreshToken = GetJsonString(data, "refresh_token");
            if (string.IsNullOrEmpty(newRefreshToken) && actualLoginType == 1) newRefreshToken = GetJsonString(data, "psrf_wxrefresh_token");
            if (string.IsNullOrEmpty(newRefreshToken) && (actualLoginType == 2 || actualLoginType == 6)) newRefreshToken = GetJsonString(data, "psrf_qqrefresh_token");
            if (string.IsNullOrEmpty(newRefreshToken)) newRefreshToken = refreshToken;

            if (!string.IsNullOrEmpty(newRefreshToken))
            {
                cookieDict["refresh_token"] = newRefreshToken;
                if (actualLoginType == 1) cookieDict["psrf_wxrefresh_token"] = newRefreshToken;
                if (actualLoginType == 2 || actualLoginType == 6) cookieDict["psrf_qqrefresh_token"] = newRefreshToken;
            }

            AddCredentialCookie(data, cookieDict, "refresh_key", "refresh_key");

            var retOpenid = GetJsonString(data, "openid");
            if (string.IsNullOrEmpty(retOpenid) && actualLoginType == 1) retOpenid = GetJsonString(data, "psrf_wxopenid");
            if (string.IsNullOrEmpty(retOpenid) && actualLoginType == 2) retOpenid = GetJsonString(data, "psrf_qqopenid");
            if (string.IsNullOrEmpty(retOpenid)) retOpenid = targetOpenid;
            if (!string.IsNullOrEmpty(retOpenid))
            {
                cookieDict["openid"] = retOpenid;
                if (actualLoginType == 1) cookieDict["psrf_wxopenid"] = retOpenid;
                if (actualLoginType == 2) cookieDict["psrf_qqopenid"] = retOpenid;
            }

            var retAccessToken = GetJsonString(data, "access_token");
            if (string.IsNullOrEmpty(retAccessToken) && actualLoginType == 1) retAccessToken = GetJsonString(data, "psrf_wx_access_token");
            if (string.IsNullOrEmpty(retAccessToken) && actualLoginType == 2) retAccessToken = GetJsonString(data, "psrf_qqaccess_token");
            if (string.IsNullOrEmpty(retAccessToken)) retAccessToken = targetAccessToken;
            if (!string.IsNullOrEmpty(retAccessToken))
            {
                cookieDict["access_token"] = retAccessToken;
                if (actualLoginType == 1) cookieDict["psrf_wx_access_token"] = retAccessToken;
                if (actualLoginType == 2) cookieDict["psrf_qqaccess_token"] = retAccessToken;
            }

            ApplyLoginMetadataCookies(cookieDict, data, actualLoginType);
            UserSession.Current.MusicKey = newMusicKey;
            UserSession.Current.Save();
            await MusicApi.RefreshCurrentUserProfileAsync(ct).ConfigureAwait(false);
            AppLogger.Info("LoginService", "Refreshed OfficialApp credentials stored successfully");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LoginService", $"RefreshOfficialAppToken exception: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> ApplyLoginDataAsync(JsonElement loginData, Dictionary<string, string> cookieDict, CancellationToken ct)
    {
        string musicid = "";
        if (loginData.TryGetProperty("str_musicid", out var smid))
        {
            musicid = smid.GetString() ?? "";
        }
        else if (loginData.TryGetProperty("musicid", out var mid))
        {
            musicid = mid.ValueKind == JsonValueKind.Number
                ? mid.GetInt64().ToString()
                : (mid.GetString() ?? "");
        }

        var musickey = GetJsonString(loginData, "musickey");
        var openid = GetJsonString(loginData, "openid");
        if (string.IsNullOrEmpty(openid)) openid = GetJsonString(loginData, "psrf_qqopenid");
        var accessToken = GetJsonString(loginData, "access_token");
        if (string.IsNullOrEmpty(accessToken)) accessToken = GetJsonString(loginData, "psrf_qqaccess_token");
        var refreshToken = GetJsonString(loginData, "refresh_token");
        if (string.IsNullOrEmpty(refreshToken)) refreshToken = GetJsonString(loginData, "psrf_qqrefresh_token");
        var unionid = GetJsonString(loginData, "unionid");
        if (string.IsNullOrEmpty(unionid)) unionid = GetJsonString(loginData, "psrf_qqunionid");

        if (string.IsNullOrEmpty(musickey))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(musicid))
        {
            cookieDict["musicid"] = musicid;
            cookieDict["uin"] = musicid;
            cookieDict["qqmusic_uin"] = musicid;
        }
        cookieDict["qqmusic_key"] = musickey;
        cookieDict["qm_keyst"] = musickey;
        cookieDict["musickey"] = musickey;
        cookieDict["qqmusic_version"] = "17";
        cookieDict["qqmusic_miniversion"] = "70";
        cookieDict["tmeLoginType"] = "2";
        if (!string.IsNullOrEmpty(openid))
        {
            cookieDict["openid"] = openid;
            cookieDict["psrf_qqopenid"] = openid;
        }
        if (!string.IsNullOrEmpty(accessToken))
        {
            cookieDict["access_token"] = accessToken;
            cookieDict["psrf_qqaccess_token"] = accessToken;
        }
        if (!string.IsNullOrEmpty(refreshToken))
        {
            cookieDict["refresh_token"] = refreshToken;
            cookieDict["psrf_qqrefresh_token"] = refreshToken;
        }
        if (!string.IsNullOrEmpty(unionid))
        {
            cookieDict["unionid"] = unionid;
            cookieDict["psrf_qqunionid"] = unionid;
        }

        ApplyLoginMetadataCookies(cookieDict, loginData, 2);
        UserSession.Current.Uin = string.IsNullOrEmpty(musicid) ? UserSession.Current.Uin : musicid;
        UserSession.Current.MusicKey = musickey;
        UserSession.Current.Cookies = cookieDict;
        UserSession.Current.Save();
        await MusicApi.RefreshCurrentUserProfileAsync(ct).ConfigureAwait(false);
        AppLogger.Info("LoginService", "Renewed QQ Music credentials stored successfully");
        return true;
    }

    /// <summary>
    /// 手动导入 Cookie 字符串并持久化保存。
    /// </summary>
    /// <param name="rawCookie">分号分隔的原始 HTTP Cookie 字符串。</param>
    /// <returns>解析并保存成功返回 <see langword="true"/>；若缺少关键登录标识返回 <see langword="false"/>。</returns>
    public static bool ImportCookieString(string rawCookie)
    {
        if (string.IsNullOrWhiteSpace(rawCookie)) return false;

        AppLogger.Info("LoginService", $"Importing raw cookie (length: {rawCookie.Length})");
        Dictionary<string, string> dict = [];
        var pairs = rawCookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var p in pairs)
        {
            var idx = p.IndexOf('=');
            if (idx > 0)
            {
                var k = p[..idx].Trim();
                var v = p[(idx + 1)..].Trim();
                dict[k] = v;
            }
        }

        string uin = "";
        if (dict.TryGetValue("uin", out var u)) uin = u.TrimStart('o');
        else if (dict.TryGetValue("qqmusic_uin", out var qu)) uin = qu.TrimStart('o');
        else if (dict.TryGetValue("musicid", out var mu)) uin = mu;

        string key = "";
        if (dict.TryGetValue("qqmusic_key", out var qk)) key = qk;
        else if (dict.TryGetValue("skey", out var sk)) key = sk;
        else if (dict.TryGetValue("qm_keyst", out var qmk)) key = qmk;

        if (string.IsNullOrEmpty(uin) && string.IsNullOrEmpty(key))
        {
            AppLogger.Error("LoginService", "ImportCookieString failed: neither uin nor key found in cookie string");
            return false;
        }

        UserSession.Current.Uin = uin;
        UserSession.Current.Nick = $"用户_{uin}";
        UserSession.Current.MusicKey = key;
        UserSession.Current.Cookies = dict;
        UserSession.Current.Save();

        AppLogger.Info("LoginService", $"Cookie imported successfully: Uin={uin}");
        return true;
    }

    /// <summary>
    /// 清除当前登录凭证并退出账号。
    /// </summary>
    public static void Logout()
    {
        AppLogger.Info("LoginService", "User requested logout");
        ResetAutoRefreshCooldown();
        UserSession.Current.Clear();
    }
}
