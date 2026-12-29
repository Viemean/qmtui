using Xunit;
using QmTui.Api;
using QmTui.Services;

namespace QmTui.Tests;

public class PlayStreamReportTests
{
    [Fact]
    public void GetDeviceInfo_ReturnsValidCompliantProfile()
    {
        var info1 = DeviceReportService.GetDeviceInfo();
        Assert.NotNull(info1);
        Assert.False(string.IsNullOrWhiteSpace(info1.Model));
        Assert.Equal(16, info1.AndroidId.Length);
        Assert.InRange(info1.AndroidId[0], '1', 'z');
        Assert.NotEqual('0', info1.AndroidId[0]);
        Assert.Equal(40, info1.OpenUdid.Length);
        Assert.Equal("14", info1.OsVersion);
        Assert.Equal(34, info1.SdkInt);

        var info2 = DeviceReportService.GetDeviceInfo();
        Assert.Same(info1, info2);
    }

    [Fact]
    public void RotateDeviceProfile_GeneratesNewValidProfile()
    {
        var original = DeviceReportService.GetDeviceInfo();
        var rotated = DeviceReportService.RotateDeviceProfile();
        Assert.NotNull(rotated);
        Assert.Equal(16, rotated.AndroidId.Length);
        Assert.InRange(rotated.AndroidId[0], '1', 'z');
        Assert.NotEqual('0', rotated.AndroidId[0]);
        Assert.Equal(40, rotated.OpenUdid.Length);
        Assert.NotEqual("d9a53a1bfc03fa68", rotated.AndroidId);
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(-1, 30)]
    [InlineData(123456, 0)]
    [InlineData(123456, 4)]
    [InlineData(123456, -10)]
    public async Task ReportPlayStreamAsync_InvalidParameters_ReturnsFalseImmediately(long songId, int playTimeSec)
    {
        bool result = await MusicApi.ReportPlayStreamAsync(songId, 200, playTimeSec, TestContext.Current.CancellationToken);
        Assert.False(result);
    }

    [Fact]
    [Trait("Category", "PlatformApi")]
    public async Task GetListeningStatsAsync_WithLocalSession_ReturnsValidStats()
    {
        if (Environment.GetEnvironmentVariable("QMTUI_ONLINE_TEST") != "1") return;

        Models.UserSession.Load();
        if (!Models.UserSession.Current.IsLoggedIn) return;

        var stats = await MusicApi.GetListeningStatsAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(stats);
        Assert.True(stats.TodayListenTimeSec > 0);
    }

    [Fact]
    [Trait("Category", "PlatformApi")]
    public async Task ReportPlayStreamAsync_OnlineIntegration_SuccessfullyReportsAndCloudIncrements()
    {
        if (Environment.GetEnvironmentVariable("QMTUI_ONLINE_TEST") != "1") return;

        Models.UserSession.Load();
        if (!Models.UserSession.Current.IsLoggedIn) return;

        var beforeStats = await MusicApi.GetListeningStatsAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(beforeStats);

        bool reportResult = await MusicApi.ReportPlayStreamAsync(347032530, 299, 15, TestContext.Current.CancellationToken);
        Assert.True(reportResult);

        bool incremented = false;
        for (int i = 0; i < 4; i++)
        {
            await Task.Delay(3000, TestContext.Current.CancellationToken);
            var afterStats = await MusicApi.GetListeningStatsAsync(TestContext.Current.CancellationToken);
            if (afterStats != null && afterStats.TodayListenTimeSec >= beforeStats.TodayListenTimeSec + 15)
            {
                incremented = true;
                break;
            }
        }

        Assert.True(incremented);
    }

    [Fact]
    public void BuildPlayStreamXml_SerializesSingerModeQualityAndListenTogether()
    {
        var device = new DeviceReportInfo(
            Model: "TestDevice",
            OsVersion: "14",
            SdkInt: 34,
            AndroidId: "0123456789abcdef",
            OpenUdid: "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678");

        var xml = MusicApi.BuildPlayStreamXml(
            songId: 186016L,
            durationMs: 269_000L,
            playTimeSec: 90,
            device: device,
            uin: "12345678",
            authst: "Q_H_L_TEST",
            playTimeMs: 90_120L,
            openId: "",
            accessToken: "",
            optime: 1760246338L,
            vkey: "REAL_VKEY_ABC",
            singerId: 4558L,
            coSingers: ["周杰伦", "温岚"],
            playMode: 3,
            repeatTimes: 2,
            playSpeed: 1.25f,
            listenTogether: true,
            qualityTier: Models.AudioQualityTier.HiRes,
            scene: new PlayReportScene(ScreenOn: true, AppIn: true, AppTimeSec: 90, PlayPageTimeSec: 60));

        Assert.Contains("audiotime=\"269000\"", xml);
        Assert.Contains("play_duration_mi=\"90120\"", xml);
        Assert.Contains("vkey=\"REAL_VKEY_ABC\"", xml);
        Assert.Contains("singerid=\"4558\"", xml);
        Assert.Contains("co_singer=\"周杰伦,温岚\"", xml);
        Assert.Contains("playmode=\"3\"", xml);
        Assert.Contains("repeat_times=\"2\"", xml);
        Assert.Contains("play_speed=\"1.25\"", xml);
        Assert.Contains("listen_together=\"1\"", xml);
        Assert.Contains("filetype=\"8\"", xml);
        Assert.Contains("music_quality=\"2400\"", xml);
        Assert.Contains("string27=\"", xml);
    }

    [Fact]
    public void ParseRecentSongsResponse_DetectsNotModifiedCodeMinus300()
    {
        const string notModifiedJson = """
            {
              "req_recent": {
                "code": 0,
                "data": {
                  "code": -300,
                  "updateTime": 1760000000
                }
              }
            }
            """;

        var (songs, updateTime, notModified) = MusicApi.ParseRecentSongsResponse(notModifiedJson);
        Assert.True(notModified);
        Assert.Empty(songs);
        Assert.Equal(1760000000L, updateTime);
    }
}
