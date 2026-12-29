using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Api;

public enum PhoneAuthCodeStatus
{
    Sent,
    NeedCaptcha,
    FrequencyLimit,
    Error
}

public sealed record PhoneAuthCodeResult(
    PhoneAuthCodeStatus Status,
    int Code = 0,
    string Message = "",
    string SecurityUrl = ""
);

public sealed record PhoneLoginResult(
    bool Success,
    int Code = 0,
    string Message = ""
);

public sealed partial class LoginService
{
    private const string PhoneLoginUserAgent = "QQMusic 14090008(android 14)";

    /// <summary>
    /// 向指定手机号发送登录短信验证码。
    /// </summary>
    /// <param name="phone">11 位中国大陆手机号。</param>
    /// <param name="countryCode">国家区号，默认 86。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>发送结果，包含发送状态、错误码或风控验证地址。</returns>
    public static async Task<PhoneAuthCodeResult> SendPhoneAuthCodeAsync(
        string phone,
        int countryCode = 86,
        CancellationToken ct = default)
    {
        var trimmedPhone = phone?.Trim() ?? "";
        if (!PhoneNumberRegex().IsMatch(trimmedPhone))
        {
            return new PhoneAuthCodeResult(PhoneAuthCodeStatus.Error, -1, "请输入有效的 11 位手机号");
        }

        var payload = $$"""
        {
          "comm": {
            "ct": 11,
            "cv": 14090008,
            "v": 14090008,
            "chid": "10003505",
            "tmeAppID": "qqmusic",
            "tmeLoginMethod": 3
          },
          "req_0": {
            "module": "music.login.LoginServer",
            "method": "SendPhoneAuthCode",
            "param": {
              "tmeAppid": "qqmusic",
              "areaCode": "{{countryCode}}",
              "phoneNo": "{{JsonEncodedText.Encode(trimmedPhone)}}"
            }
          }
        }
        """;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("User-Agent", PhoneLoginUserAgent);

            using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new PhoneAuthCodeResult(PhoneAuthCodeStatus.Error, (int)resp.StatusCode, $"网络请求失败 ({(int)resp.StatusCode})");
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("req_0", out var req0) || req0.ValueKind != JsonValueKind.Object)
            {
                return new PhoneAuthCodeResult(PhoneAuthCodeStatus.Error, -1, "响应格式异常");
            }

            int code = req0.TryGetProperty("code", out var c) && c.TryGetInt32(out var parsed) ? parsed : -1;
            var hasData = req0.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object;

            return code switch
            {
                0 => new PhoneAuthCodeResult(PhoneAuthCodeStatus.Sent, 0, "验证码已发送"),
                20276 => new PhoneAuthCodeResult(
                    PhoneAuthCodeStatus.NeedCaptcha,
                    20276,
                    "需要完成安全验证后再重新发送",
                    hasData ? GetJsonString(data, "securityURL") : ""),
                100001 => new PhoneAuthCodeResult(PhoneAuthCodeStatus.FrequencyLimit, 100001, "操作过于频繁，请稍后再试"),
                _ => new PhoneAuthCodeResult(
                    PhoneAuthCodeStatus.Error,
                    code,
                    ResolvePhoneErrorTip(hasData ? data : default, $"发送验证码失败 ({code})"))
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PhoneAuthCodeResult(PhoneAuthCodeStatus.Error, -999, "操作已取消");
        }
        catch (Exception ex)
        {
            AppLogger.Error("LoginService", "SendPhoneAuthCodeAsync failed", ex);
            return new PhoneAuthCodeResult(PhoneAuthCodeStatus.Error, -1, ex.Message);
        }
    }

    /// <summary>
    /// 使用手机号与短信验证码登录并刷新用户档案与 VIP 状态。
    /// </summary>
    /// <param name="phone">11 位中国大陆手机号。</param>
    /// <param name="authCode">短信验证码。</param>
    /// <param name="ct">异步操作取消令牌。</param>
    /// <returns>登录结果。</returns>
    public static async Task<PhoneLoginResult> LoginWithPhoneAuthCodeAsync(
        string phone,
        string authCode,
        CancellationToken ct = default)
    {
        var trimmedPhone = phone?.Trim() ?? "";
        var trimmedCode = authCode?.Trim() ?? "";
        if (!PhoneNumberRegex().IsMatch(trimmedPhone))
        {
            return new PhoneLoginResult(false, -1, "请输入有效的 11 位手机号");
        }
        if (string.IsNullOrEmpty(trimmedCode))
        {
            return new PhoneLoginResult(false, -1, "请输入验证码");
        }

        var payload = $$"""
        {
          "comm": {
            "ct": 11,
            "cv": 14090008,
            "v": 14090008,
            "chid": "10003505",
            "tmeAppID": "qqmusic",
            "tmeLoginMethod": 3,
            "tmeLoginType": 0
          },
          "req_0": {
            "module": "music.login.LoginServer",
            "method": "Login",
            "param": {
              "code": "{{JsonEncodedText.Encode(trimmedCode)}}",
              "loginMode": 1,
              "phoneNo": "{{JsonEncodedText.Encode(trimmedPhone)}}"
            }
          }
        }
        """;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://u.y.qq.com/cgi-bin/musicu.fcg");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("User-Agent", PhoneLoginUserAgent);

            using var resp = await s_http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new PhoneLoginResult(false, (int)resp.StatusCode, $"网络请求失败 ({(int)resp.StatusCode})");
            }

            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("req_0", out var req0) || req0.ValueKind != JsonValueKind.Object)
            {
                return new PhoneLoginResult(false, -1, "登录响应格式异常");
            }

            int code = req0.TryGetProperty("code", out var c) && c.TryGetInt32(out var parsed) ? parsed : -1;
            if (code != 0 || !req0.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                var errData = req0.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : default;
                var msg = MapPhoneLoginErrorMessage(code, errData);
                AppLogger.Warn("LoginService", $"LoginWithPhoneAuthCodeAsync rejected: code={code}, msg={msg}");
                return new PhoneLoginResult(false, code, msg);
            }

            var saved = await SavePhoneCredentialAsync(data, ct).ConfigureAwait(false);
            return saved
                ? new PhoneLoginResult(true, 0, "登录成功")
                : new PhoneLoginResult(false, -1, "未返回有效登录凭证");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new PhoneLoginResult(false, -999, "操作已取消");
        }
        catch (Exception ex)
        {
            AppLogger.Error("LoginService", "LoginWithPhoneAuthCodeAsync failed", ex);
            return new PhoneLoginResult(false, -1, ex.Message);
        }
    }

    private static async Task<bool> SavePhoneCredentialAsync(JsonElement data, CancellationToken ct)
    {
        var musicId = GetJsonString(data, "str_musicid");
        if (string.IsNullOrEmpty(musicId)) musicId = GetJsonString(data, "musicid");
        var musicKey = GetJsonString(data, "musickey");
        if (string.IsNullOrEmpty(musicId) || string.IsNullOrEmpty(musicKey)) return false;

        var rawLoginType = GetJsonString(data, "loginType");
        if (string.IsNullOrEmpty(rawLoginType)) rawLoginType = GetJsonString(data, "tmeLoginType");
        if (string.IsNullOrEmpty(rawLoginType)) rawLoginType = "2";
        var isWeChat = rawLoginType == "1" || musicKey.StartsWith("W_X_", StringComparison.Ordinal);

        var cookies = new Dictionary<string, string>
        {
            ["tmeLoginType"] = rawLoginType,
            ["qqmusic_uin"] = musicId,
            ["qqmusic_key"] = musicKey,
            ["qm_keyst"] = musicKey,
            ["musickey"] = musicKey,
            ["uin"] = musicId,
            ["musicid"] = musicId
        };

        AddCredentialCookie(data, cookies, "refresh_token", "refresh_token");
        AddCredentialCookie(data, cookies, "refresh_key", "refresh_key");

        var openid = GetJsonString(data, "openid");
        if (!string.IsNullOrEmpty(openid))
        {
            cookies["openid"] = openid;
            cookies[isWeChat ? "psrf_wxopenid" : "psrf_qqopenid"] = openid;
        }

        var accessToken = GetJsonString(data, "access_token");
        if (!string.IsNullOrEmpty(accessToken))
        {
            cookies["access_token"] = accessToken;
            cookies[isWeChat ? "psrf_wx_access_token" : "psrf_qqaccess_token"] = accessToken;
        }

        var encryptUin = GetJsonString(data, "encryptUin");
        if (!string.IsNullOrEmpty(encryptUin))
        {
            cookies["euin"] = encryptUin;
        }

        var nick = GetJsonString(data, "nick");
        var avatar = GetJsonString(data, "headimgurl");
        if (string.IsNullOrEmpty(avatar)) avatar = GetJsonString(data, "logo");
        if (string.IsNullOrEmpty(avatar)) avatar = GetJsonString(data, "pic");

        if ((string.IsNullOrEmpty(nick) || string.IsNullOrEmpty(avatar)) &&
            data.TryGetProperty("otherAccounts", out var accounts) &&
            accounts.ValueKind == JsonValueKind.Array)
        {
            JsonElement currentAcc = default;
            foreach (var elem in accounts.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object) continue;
                if (currentAcc.ValueKind != JsonValueKind.Object) currentAcc = elem;
                if (elem.TryGetProperty("isCurrLoginAccount", out var curr) && curr.TryGetInt32(out var v) && v == 1)
                {
                    currentAcc = elem;
                    break;
                }
            }
            if (currentAcc.ValueKind == JsonValueKind.Object)
            {
                if (string.IsNullOrEmpty(nick)) nick = GetJsonString(currentAcc, "nick");
                if (string.IsNullOrEmpty(avatar)) avatar = GetJsonString(currentAcc, "logo");
            }
        }

        var previousUin = UserSession.Current.Uin;
        if (!string.Equals(previousUin, musicId, StringComparison.Ordinal))
        {
            ResetAutoRefreshCooldown();
        }
        int parsedLoginType = int.TryParse(rawLoginType, out var ltNum) ? ltNum : (isWeChat ? 1 : 2);
        ApplyLoginMetadataCookies(cookies, data, parsedLoginType);

        UserSession.Current.Uin = musicId;
        UserSession.Current.Nick = string.IsNullOrWhiteSpace(nick) ? $"用户_{musicId}" : nick;
        UserSession.Current.MusicKey = musicKey;
        if (!string.IsNullOrEmpty(avatar)) UserSession.Current.AvatarUrl = avatar;
        UserSession.Current.Cookies = cookies;
        UserSession.Current.Save();

        await MusicApi.RefreshCurrentUserProfileAsync(ct).ConfigureAwait(false);
        AppLogger.Info("LoginService", "Phone login credentials stored successfully");
        return true;
    }

    internal static string MapPhoneLoginErrorMessage(int code, JsonElement data) => code switch
    {
        1000 or 104400 or 104401 => "验证码已过期，请重新获取",
        20261 => "登录参数错误",
        20271 => "验证码错误",
        20272 => "账号绑定异常",
        20274 => "账号绑定缺失",
        20277 or 20278 or 20450 => "账号受限或已被封禁",
        20279 => "登录设备数量超限",
        104604 => "操作过于频繁，请稍后再试",
        _ => ResolvePhoneErrorTip(data, $"登录失败 ({code})")
    };

    private static string ResolvePhoneErrorTip(JsonElement data, string fallback)
    {
        if (data.ValueKind != JsonValueKind.Object) return fallback;
        var tip = GetJsonString(data, "errtip");
        if (string.IsNullOrWhiteSpace(tip)) tip = GetJsonString(data, "errTip");
        if (string.IsNullOrWhiteSpace(tip)) tip = GetJsonString(data, "errMsg");
        return string.IsNullOrWhiteSpace(tip) ? fallback : tip;
    }

    [GeneratedRegex(@"^1[3-9]\d{9}$")]
    private static partial Regex PhoneNumberRegex();
}
