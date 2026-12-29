using System.IO.Compression;
using System.Text;
using QmTui.Api;
using QmTui.Models;
using QmTui.Services;
using Xunit;

namespace QmTui.Tests;

public class ApiSyncRegressionTests
{
    [Theory]
    [InlineData(AudioQualityTier.Master, true)]
    [InlineData(AudioQualityTier.Atmos, true)]
    [InlineData(AudioQualityTier.Premium, true)]
    [InlineData(AudioQualityTier.HiRes, true)]
    [InlineData(AudioQualityTier.SQ, true)]
    [InlineData(AudioQualityTier.HQ, false)]
    [InlineData(AudioQualityTier.Standard, false)]
    public void IsVipTier_ExplicitlyMatchesVipTiersRegardlessOfEnumValue(AudioQualityTier tier, bool expected)
    {
        Assert.Equal(expected, AudioQualityHelper.IsVipTier(tier));
    }

    [Fact]
    public void DecodePlayReportResponse_SupportsZlibPrefixedAndPlainJson()
    {
        var jsonBytes = Encoding.UTF8.GetBytes("{\"code\":0,\"msg\":\"ok\"}");
        Assert.True(MusicApi.DecodePlayReportResponse(jsonBytes, 100));

        var rejectedBytes = Encoding.UTF8.GetBytes("{\"code\":-1,\"msg\":\"fail\"}");
        Assert.False(MusicApi.DecodePlayReportResponse(rejectedBytes, 100));

        using var ms = new MemoryStream();
        ms.Write([0, 0, 0, 0, 0]);
        using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(jsonBytes);
        }
        Assert.True(MusicApi.DecodePlayReportResponse(ms.ToArray(), 100));
    }

    [Fact]
    public void PlayReportVkeyCache_ExtractsAndResolvesWithFallback()
    {
        MusicApi.ClearPlayReportVkeyCache();
        MusicApi.RememberPlayReportVkey(
            "001ABC",
            "https://dl.stream.qqmusic.qq.com/F000001ABC.flac?guid=10000&vkey=TEST_VKEY_123&uin=0",
            expiresAtMs: 2_000_000L,
            nowMsOverride: 1_000_000L);

        Assert.Equal("TEST_VKEY_123", MusicApi.ResolvePlayReportVkey("001ABC", nowMsOverride: 1_500_000L));
        Assert.Equal("TEST_VKEY_123", MusicApi.ResolvePlayReportVkey("OTHER_MID", nowMsOverride: 1_500_000L));
        Assert.Equal("", MusicApi.ResolvePlayReportVkey("001ABC", nowMsOverride: 2_500_000L));
    }

    [Fact]
    public void WebDav_BlocksXxeAndUnsafeRedirects()
    {
        const string xxeXml = """
            <?xml version="1.0"?>
            <!DOCTYPE foo [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <D:multistatus xmlns:D="DAV:"><D:response><D:href>&xxe;</D:href></D:response></D:multistatus>
            """;
        Assert.Throws<System.Xml.XmlException>(() => WebDavService.ParseWebDavXmlSecurely(xxeXml));

        var origin = new Uri("https://dav.example.com:443/music/");
        Assert.True(WebDavService.IsSafeWebDavRedirect(origin, new Uri("https://dav.example.com:443/music/sub/")));
        Assert.False(WebDavService.IsSafeWebDavRedirect(origin, new Uri("http://dav.example.com:443/music/sub/")));
        Assert.False(WebDavService.IsSafeWebDavRedirect(origin, new Uri("https://evil.example.org/music/")));
    }

    [Fact]
    public void ParseSongSearchResponse_ParsesMobileItemSong()
    {
        const string mobileResp = """
            {"music.search.SearchCgiService":{"code":0,"data":{"body":{"item_song":[{"mid":"001M","title":"晴天","singer":[{"name":"周杰伦"}]}]}}}}
            """;
        var mobileSongs = MusicApi.ParseSongSearchResponse(mobileResp);
        Assert.Single(mobileSongs);
        Assert.Equal("001M", mobileSongs[0].Mid);
    }

    [Fact]
    public void ParseUnifiedArtistSongsResponse_ParsesTabListAndDeduplicates()
    {
        const string resp = """
            {"req":{"code":0,"data":{"SongTab":{"FilteredTotal":120,"List":[{"mid":"001A","title":"夜曲","singer":[{"name":"周杰伦"}]},{"mid":"001A","title":"夜曲","singer":[{"name":"周杰伦"}]}]}}}}
            """;
        var (songs, total) = MusicApi.ParseUnifiedArtistSongsResponse(resp);
        Assert.Equal(120, total);
        Assert.Single(songs);
        Assert.Equal("001A", songs[0].Mid);
    }

    [Fact]
    public void BuildGetRecentHistoryPayload_IncludesOptionalRequestCnt()
    {
        var withCnt = MusicApi.BuildGetRecentHistoryPayload(2, 0, requestCnt: 500);
        Assert.Contains("\"requestCnt\": 500", withCnt);

        var withoutCnt = MusicApi.BuildGetRecentHistoryPayload(2, 0);
        Assert.DoesNotContain("requestCnt", withoutCnt);
    }

    [Fact]
    public void HasAuthExpiredCode_DetectsRootAndSubModuleCodes()
    {
        Assert.True(MusicApi.HasAuthExpiredCode("{\"code\":1000}", "req_recent"));
        Assert.True(MusicApi.HasAuthExpiredCode("{\"code\":0,\"req_recent\":{\"code\":104400}}", "req_recent"));
        Assert.False(MusicApi.HasAuthExpiredCode("{\"code\":0,\"req_recent\":{\"code\":0}}", "req_recent"));
    }

    [Fact]
    public async Task PhoneLogin_ValidatesInputLocallyAndMapsErrorCodes()
    {
        var ct = TestContext.Current.CancellationToken;
        var invalidSend = await LoginService.SendPhoneAuthCodeAsync("12345", ct: ct);
        Assert.Equal(PhoneAuthCodeStatus.Error, invalidSend.Status);

        var invalidLogin = await LoginService.LoginWithPhoneAuthCodeAsync("13800138000", "", ct);
        Assert.False(invalidLogin.Success);

        Assert.Equal("验证码错误", LoginService.MapPhoneLoginErrorMessage(20271, default));
        Assert.Equal("验证码已过期，请重新获取", LoginService.MapPhoneLoginErrorMessage(104400, default));
    }

    [Fact]
    public async Task LoginHttpServer_ServesPhoneFormAndHandlesPhoneEndpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        using var server = new LoginHttpServer();
        Assert.True(server.Start(null));

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var html = await http.GetStringAsync(server.LocalUrl, ct);
        Assert.Contains("phoneInput", html);
        Assert.Contains("/phone/send-code", html);
        Assert.Contains("/phone/login", html);

        using var sendResp = await http.PostAsync(
            $"{server.LocalUrl}phone/send-code",
            new StringContent("{\"phone\":\"123\"}", Encoding.UTF8, "application/json"),
            ct);
        var sendBody = await sendResp.Content.ReadAsStringAsync(ct);
        Assert.True(sendResp.IsSuccessStatusCode);
        Assert.Contains("\"status\":\"error\"", sendBody);

        using var loginResp = await http.PostAsync(
            $"{server.LocalUrl}phone/login",
            new StringContent("{\"phone\":\"13800138000\",\"code\":\"\"}", Encoding.UTF8, "application/json"),
            ct);
        var loginBody = await loginResp.Content.ReadAsStringAsync(ct);
        Assert.True(loginResp.IsSuccessStatusCode);
        Assert.Contains("\"success\":false", loginBody);
    }

    [Fact]
    public void NeedsMusicKeyRefresh_RespectsNeedRefreshInAndKeyExpiresLead()
    {
        var session = new UserSession
        {
            Uin = "10001",
            MusicKey = "Q_H_L_TEST",
            Cookies = new Dictionary<string, string>
            {
                ["qm_keyst"] = "Q_H_L_TEST",
                ["refresh_token"] = "rt_1",
                ["musickeyCreateTime"] = "1000000",
                ["needRefreshKeyIn"] = "3600",
                ["keyExpiresIn"] = "7200"
            }
        };

        Assert.False(session.NeedsMusicKeyRefresh(nowSecondsOverride: 1001000));
        Assert.True(session.NeedsMusicKeyRefresh(nowSecondsOverride: 1003600));
    }

    [Fact]
    public void WebDavHeaderParsers_RejectInvalidFlacBlockTypeAndNonSynchsafeId3()
    {
        byte[] badFlac = [0x66, 0x4C, 0x61, 0x43, 0x7F, 0x00, 0x00, 0x10];
        Assert.Equal(-1, WebDavService.GetFlacRequiredHeaderLength(badFlac));

        byte[] badId3 = [0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x80, 0x00, 0x00, 0x10];
        Assert.Equal(-1, WebDavService.GetId3v2RequiredHeaderLength(badId3));
    }
}
