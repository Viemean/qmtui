using QmTui.Models;
using QmTui.Player;
using Xunit;

namespace QmTui.Tests;

public class AudioQualityFallbackTests
{
    [Fact]
    public void Master_ShouldFallbackSequentially()
    {
        var fallbacks = AudioQualityHelper.GetFallbackTiers(AudioQualityTier.Master);
        Assert.Equal(
            [AudioQualityTier.Atmos, AudioQualityTier.Premium, AudioQualityTier.HiRes, AudioQualityTier.SQ, AudioQualityTier.HQ, AudioQualityTier.Standard],
            fallbacks);
    }

    [Fact]
    public void SpatialAndPremium_ShouldFallbackStepByStep()
    {
        Assert.Equal(
            [AudioQualityTier.Premium, AudioQualityTier.HiRes, AudioQualityTier.SQ, AudioQualityTier.HQ, AudioQualityTier.Standard],
            AudioQualityHelper.GetFallbackTiers(AudioQualityTier.Atmos));

        Assert.Equal(
            [AudioQualityTier.HiRes, AudioQualityTier.SQ, AudioQualityTier.HQ, AudioQualityTier.Standard],
            AudioQualityHelper.GetFallbackTiers(AudioQualityTier.Premium));
    }

    [Fact]
    public void HiRes_ShouldFallbackToSQ_HQ_Standard()
    {
        var fallbacks = AudioQualityHelper.GetFallbackTiers(AudioQualityTier.HiRes);
        Assert.Equal([AudioQualityTier.SQ, AudioQualityTier.HQ, AudioQualityTier.Standard], fallbacks);
    }

    [Fact]
    public void SQ_ShouldFallbackToHQ_Standard()
    {
        var fallbacks = AudioQualityHelper.GetFallbackTiers(AudioQualityTier.SQ);
        Assert.Equal([AudioQualityTier.HQ, AudioQualityTier.Standard], fallbacks);
    }

    [Fact]
    public void QualityOption_DisplayText_UnavailableShouldShowNotice()
    {
        var option = new QualityOption(AudioQualityTier.Master, "Master", "臻品母带", "24bit/192kHz", "", false);
        var text = option.DisplayText(false);
        Assert.Contains("(无音源)", text);
    }

    [Fact]
    public void QualityOption_DisplayText_AvailableShouldShowNormal()
    {
        var option = new QualityOption(AudioQualityTier.SQ, "SQ", "SQ 无损", "16bit/44.1kHz", "850kbps", true, null, 61839633);
        var text = option.DisplayText(true);
        Assert.DoesNotContain("无音源", text);
        Assert.Contains("59.0MB", text);
        Assert.Contains("{850kbps}", text);
        Assert.Contains("✓", text);
    }

    [Theory]
    [InlineData(0L, "")]
    [InlineData(500L, "500B")]
    [InlineData(2048L, "2.0KB")]
    [InlineData(10485760L, "10.0MB")]
    [InlineData(61839633L, "59.0MB")]
    [InlineData(100164810L, "95.5MB")]
    [InlineData(1073741824L, "1.0GB")]
    public void QualityOption_FormatFileSize_FormatsCorrectly(long bytes, string expected)
    {
        var formatted = QualityOption.FormatFileSize(bytes);
        Assert.Equal(expected, formatted);
    }

    [Fact]
    public void DetermineLocalOrWebDavTier_FlacExtension_ShouldReturnSQ()
    {
        var tier = AudioQualityHelper.DetermineLocalOrWebDavTier("标准 128k", "/music/song.flac");
        Assert.Equal(AudioQualityTier.SQ, tier);
    }

    [Fact]
    public void DetermineLocalOrWebDavTier_HiResFlac_ShouldReturnHiRes()
    {
        var tier = AudioQualityHelper.DetermineLocalOrWebDavTier("Hi-Res 24bit", "/music/song.flac");
        Assert.Equal(AudioQualityTier.HiRes, tier);
    }

    [Fact]
    public void DetermineLocalOrWebDavTier_Mp3320_ShouldReturnHQ()
    {
        var tier = AudioQualityHelper.DetermineLocalOrWebDavTier("HQ 320k", "/music/song.mp3");
        Assert.Equal(AudioQualityTier.HQ, tier);
    }

    [Fact]
    public void ParseProbedQualities_HiResWithSampleRate_ResolvesAsAvailableAndFormatsSpec()
    {
        var requests = new (string Key, AudioQualityTier Tier, string Prefix, string Extension)[]
        {
            ("req_hires", AudioQualityTier.HiRes, "RS01", ".flac"),
            ("req_sq", AudioQualityTier.SQ, "F000", ".flac")
        };

        var json = """
        {
            "songinfo": {
                "data": {
                    "track_info": {
                        "interval": 240,
                        "file": {
                            "size_flac": 30000000,
                            "hires_sample": 96000,
                            "hires_bitdepth": 24
                        }
                    }
                }
            },
            "req_hires": {
                "data": {
                    "sip": ["https://isure.stream.qqmusic.qq.com/"],
                    "midurlinfo": [
                        { "purl": "RS010039MnYb0qxYhV.flac?vkey=test", "result": 0 }
                    ]
                }
            },
            "req_sq": {
                "data": {
                    "sip": ["https://isure.stream.qqmusic.qq.com/"],
                    "midurlinfo": [
                        { "purl": "F0000039MnYb0qxYhV.flac?vkey=test", "result": 0 }
                    ]
                }
            }
        }
        """;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var options = QmTui.Api.MusicApi.ParseProbedQualities(doc.RootElement, requests);

        var hiResOpt = options.FirstOrDefault(o => o.Tier == AudioQualityTier.HiRes);
        Assert.NotNull(hiResOpt);
        Assert.True(hiResOpt.Available);
        Assert.Equal("24bit / 96kHz", hiResOpt.Spec);
        Assert.Equal("https://isure.stream.qqmusic.qq.com/RS010039MnYb0qxYhV.flac?vkey=test", hiResOpt.PlayUrl);
    }

    [Fact]
    public void ParseProbedQualities_HiResWithSizeHires_ResolvesAsAvailable()
    {
        var requests = new (string Key, AudioQualityTier Tier, string Prefix, string Extension)[]
        {
            ("req_hires", AudioQualityTier.HiRes, "RS01", ".flac")
        };

        var json = """
        {
            "songinfo": {
                "data": {
                    "track_info": {
                        "interval": 200,
                        "file": {
                            "size_hires": 48000000
                        }
                    }
                }
            },
            "req_hires": {
                "data": {
                    "sip": ["https://isure.stream.qqmusic.qq.com/"],
                    "midurlinfo": [
                        { "purl": "RS010039MnYb0qxYhV.flac?vkey=test", "result": 0 }
                    ]
                }
            }
        }
        """;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var options = QmTui.Api.MusicApi.ParseProbedQualities(doc.RootElement, requests);

        var hiResOpt = options.FirstOrDefault(o => o.Tier == AudioQualityTier.HiRes);
        Assert.NotNull(hiResOpt);
        Assert.True(hiResOpt.Available);
        Assert.Equal("https://isure.stream.qqmusic.qq.com/RS010039MnYb0qxYhV.flac?vkey=test", hiResOpt.PlayUrl);
    }

    [Fact]
    public void ParseProbedQualities_SizeNew11Only_DoesNotActivateHiRes()
    {
        var requests = new (string Key, AudioQualityTier Tier, string Prefix, string Extension)[]
        {
            ("req_hires", AudioQualityTier.HiRes, "RS01", ".flac")
        };

        var json = """
        {
            "songinfo": {
                "data": {
                    "track_info": {
                        "interval": 200,
                        "file": {
                            "size_new": [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 48000000]
                        }
                    }
                }
            },
            "req_hires": {
                "data": {
                    "sip": ["https://isure.stream.qqmusic.qq.com/"],
                    "midurlinfo": [
                        { "purl": "RS010039MnYb0qxYhV.flac?vkey=test", "result": 0 }
                    ]
                }
            }
        }
        """;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var options = QmTui.Api.MusicApi.ParseProbedQualities(doc.RootElement, requests);

        var hiResOpt = options.FirstOrDefault(o => o.Tier == AudioQualityTier.HiRes);
        Assert.NotNull(hiResOpt);
        Assert.False(hiResOpt.Available);
    }

    [Fact]
    public void ParseProbedQualities_FalseHiRes_RejectsHiResAndKeepsSQAvailable()
    {
        var requests = new (string Key, AudioQualityTier Tier, string Prefix, string Extension)[]
        {
            ("req_hires", AudioQualityTier.HiRes, "RS01", ".flac"),
            ("req_sq", AudioQualityTier.SQ, "F000", ".flac")
        };

        // 场景：只有普通的 SQ (size_flac)，没有 size_hires / 采样率 / size_new[11]，即便网关盲签了 RS01 purl，也应当判定 HiRes 不可用
        var json = """
        {
            "songinfo": {
                "data": {
                    "track_info": {
                        "interval": 200,
                        "file": {
                            "size_flac": 28000000,
                            "size_hires": 0,
                            "hires_sample": 0,
                            "hires_bitdepth": 0,
                            "size_new": [170000000, 27000000, 71000000, 9700000, 0, 20000000, 32000000, 2200000, 27000000, 6700000, 0, 0, 0, 0, 0, 0]
                        }
                    }
                }
            },
            "req_hires": {
                "data": {
                    "sip": ["https://isure.stream.qqmusic.qq.com/"],
                    "midurlinfo": [
                        { "purl": "RS01001ToGjY158HHH.flac?vkey=test", "result": 0 }
                    ]
                }
            },
            "req_sq": {
                "data": {
                    "sip": ["https://isure.stream.qqmusic.qq.com/"],
                    "midurlinfo": [
                        { "purl": "F000001ToGjY158HHH.flac?vkey=test", "result": 0 }
                    ]
                }
            }
        }
        """;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var options = QmTui.Api.MusicApi.ParseProbedQualities(doc.RootElement, requests);

        var hiResOpt = options.FirstOrDefault(o => o.Tier == AudioQualityTier.HiRes);
        var sqOpt = options.FirstOrDefault(o => o.Tier == AudioQualityTier.SQ);

        Assert.NotNull(hiResOpt);
        Assert.False(hiResOpt.Available); // 必须被识别为不可用

        Assert.NotNull(sqOpt);
        Assert.True(sqOpt.Available); // SQ 正常可用
        Assert.Equal("https://isure.stream.qqmusic.qq.com/F000001ToGjY158HHH.flac?vkey=test", sqOpt.PlayUrl);
    }

    [Fact]
    public async Task ProbeSongQualitiesAsync_MousouKanshouDaishouRenmei_ResolvesCorrectHiResSize()
    {
        UserSession.Load();
        var options = await QmTui.Api.MusicApi.ProbeSongQualitiesAsync("000qiToY03CMRk", "001BZWuO0EAbYH", TestContext.Current.CancellationToken);
        var hiRes = options.FirstOrDefault(o => o.Tier == AudioQualityTier.HiRes);
        var sq = options.FirstOrDefault(o => o.Tier == AudioQualityTier.SQ);

        Assert.NotNull(sq);
        Assert.True(sq.FileSizeBytes > 50_000_000); // SQ 约 61.8MB

        if (hiRes != null && hiRes.Available)
        {
            Assert.True(hiRes.FileSizeBytes > sq.FileSizeBytes);
            Assert.Equal("95.5MB", QualityOption.FormatFileSize(hiRes.FileSizeBytes));
            Assert.Contains("2968kbps", hiRes.BitrateInfo);
        }
    }

    [Fact]
    public void TryParseFlacStreamInfo_Valid48k24bitHeader_ParsesSuccessfully()
    {
        // 构造标准的 42 字节 FLAC 头部，包含 24bit / 48kHz 立体声 STREAMINFO
        var header = new byte[42];
        header[0] = (byte)'f';
        header[1] = (byte)'L';
        header[2] = (byte)'a';
        header[3] = (byte)'C';
        header[4] = 0x00; // BlockType = 0 (STREAMINFO)
        header[5] = 0x00;
        header[6] = 0x00;
        header[7] = 0x22; // Length = 34

        // 48000 Hz = 0x0BB80 (20 bits)
        // byte 18: 0x0B (高 8 位)
        // byte 19: 0xB8 (中 8 位)
        // byte 20: bits 7..4 = 0x0 (低 4 位)
        //          bits 3..1 = channels - 1 = 1 (立体声 2ch -> 0b001 -> 0x02)
        //          bit 0     = (bits_per_sample - 1) 的高 1 位 = (23 >> 4) = 1 (0b0001)
        //          因此 byte 20 = (0x0 << 4) | (1 << 1) | 1 = 0x03
        // byte 21: bits 7..4 = (bits_per_sample - 1) 的低 4 位 = (23 & 0x0F) = 7 (0b0111) -> 0x70
        header[18] = 0x0B;
        header[19] = 0xB8;
        header[20] = 0x03;
        header[21] = 0x70;

        var success = AudioQualityHelper.TryParseFlacStreamInfo(header, out var sampleRate, out var bitsPerSample, out var channels);
        Assert.True(success);
        Assert.Equal(48000, sampleRate);
        Assert.Equal(24, bitsPerSample);
        Assert.Equal(2, channels);

        var spec = AudioQualityHelper.FormatAudioSpec(sampleRate, bitsPerSample, channels, AudioQualityTier.SQ);
        Assert.Equal("24bit / 48kHz", spec);
    }

    [Fact]
    public void FormatAudioSpec_6ChannelAtmos_FormatsAsSurround()
    {
        var spec = AudioQualityHelper.FormatAudioSpec(44100, 16, 6, AudioQualityTier.Atmos);
        Assert.Equal("5.1 环绕声", spec);
    }

    [Fact]
    public void TryParseOggVorbisInfo_ValidVorbisHeader_ReturnsCorrectMetadata()
    {
        var buf = new byte[40];
        // vorbisTag: [1, 'v', 'o', 'r', 'b', 'i', 's']
        buf[4] = 1;
        buf[5] = (byte)'v'; buf[6] = (byte)'o'; buf[7] = (byte)'r'; buf[8] = (byte)'b'; buf[9] = (byte)'i'; buf[10] = (byte)'s';
        // channels at vIdx + 11 = 4 + 11 = 15 -> 2 channels
        buf[15] = 2;
        // sampleRate at vIdx + 12 = 16 (44100 = 0x0000AC44)
        buf[16] = 0x44; buf[17] = 0xAC; buf[18] = 0x00; buf[19] = 0x00;

        var ok = AudioQualityHelper.TryParseOggVorbisInfo(buf, out var sr, out var bps, out var ch);
        Assert.True(ok);
        Assert.Equal(44100, sr);
        Assert.Equal(16, bps);
        Assert.Equal(2, ch);
    }

    [Fact]
    public void IsPureLocalOrWebDav_DistinguishesLocalImportFromDownloadedOnlineSongs()
    {
        var onlineSong = new Song(Mid: "003mQIjO4e38e6", Title: "Online Track", Artist: "Singer", Album: "Album", Duration: 240);
        Assert.False(onlineSong.IsPureLocalOrWebDav);

        var downloadedSong = new Song(Mid: "003mQIjO4e38e6", Title: "Downloaded Track", Artist: "Singer", Album: "Album", Duration: 240)
        {
            LocalFilePath = "/downloads/song.flac"
        };
        Assert.False(downloadedSong.IsPureLocalOrWebDav);

        var localImportedSong = new Song(Mid: "local_abc1234567890", Title: "Local Track", Artist: "Singer", Album: "Album", Duration: 200)
        {
            LocalFilePath = "/music/local.mp3"
        };
        Assert.True(localImportedSong.IsPureLocalOrWebDav);

        var webDavSong = new Song(Mid: "webdav_srv123_abc123", Title: "Cloud Track", Artist: "Singer", Album: "Album", Duration: 180)
        {
            WebDavHref = "/dav/music/track.flac"
        };
        Assert.True(webDavSong.IsPureLocalOrWebDav);
    }

    [Theory]
    [InlineData("audio/x-raw, layout=interleaved, format=S16LE, rate=48000, channels=2", 2)]
    [InlineData("audio/x-raw, format=F32LE, rate=[ 8000, 192000 ], channels=(int)[ 1, 6 ]", 6)]
    [InlineData("audio/x-raw, channels=(int){ 2, 3, 8 }", 8)]
    [InlineData("audio/x-raw, rate=44100", 0)]
    public void GstAudioDownmix_ParseMaxChannelsFromCaps_HandlesAllFormats(string caps, int expected)
    {
        Assert.Equal(expected, GstAudioDownmix.ParseMaxChannelsFromCaps(caps));
    }

    [Fact]
    public void GstAudioDownmix_BuildFilterDescription_RoutesCorrectlyByChannelsAndLimiter()
    {
        // 普通立体声或真 5.1/7.1 输出设备应直通
        Assert.Null(GstAudioDownmix.BuildFilterDescription(sourceChannels: 2, outputChannels: 2, hasRgLimiter: true));
        Assert.Null(GstAudioDownmix.BuildFilterDescription(sourceChannels: 6, outputChannels: 6, hasRgLimiter: true));
        Assert.Null(GstAudioDownmix.BuildFilterDescription(sourceChannels: 6, outputChannels: 8, hasRgLimiter: true));

        // 5.1 -> 2.0 且存在 rglimiter：启用 ITU-R BS.775 RMS 等能量归一化矩阵 + rglimiter
        var stereoWithLimiter = GstAudioDownmix.BuildFilterDescription(sourceChannels: 6, outputChannels: 2, hasRgLimiter: true);
        Assert.NotNull(stereoWithLimiter);
        Assert.Contains("mix-matrix=", stereoWithLimiter);
        Assert.Contains("0.7071", stereoWithLimiter);
        Assert.Contains("channels=2", stereoWithLimiter);
        Assert.Contains("rglimiter", stereoWithLimiter);

        // 5.1 -> 2.0 但缺少 rglimiter：降级为 ITU-R BS.775 峰值和归一化矩阵
        var stereoWithoutLimiter = GstAudioDownmix.BuildFilterDescription(sourceChannels: 6, outputChannels: 2, hasRgLimiter: false);
        Assert.NotNull(stereoWithoutLimiter);
        Assert.Contains("0.4142", stereoWithoutLimiter);
        Assert.DoesNotContain("rglimiter", stereoWithoutLimiter);

        // 5.1 -> 独立 2.1 (3ch)：保留下游声道协商，仅在浮点域限幅
        var ch21WithLimiter = GstAudioDownmix.BuildFilterDescription(sourceChannels: 6, outputChannels: 3, hasRgLimiter: true);
        Assert.NotNull(ch21WithLimiter);
        Assert.DoesNotContain("channels=2", ch21WithLimiter);
        Assert.Contains("rglimiter", ch21WithLimiter);

        Assert.Null(GstAudioDownmix.BuildFilterDescription(sourceChannels: 6, outputChannels: 3, hasRgLimiter: false));
    }

    [Fact]
    public void LoudnessNormalizer_ComputeLinearGain_AlignsToMinus14LufsWithPeakCeilingAndSpatialBypass()
    {
        var sample = new LoudnessInfo(GainDb: -10.0f, Peak: 1.0f, Lra: 5.0f);

        // 关闭或无元数据时直通
        Assert.Equal(1.0f, LoudnessNormalizer.ComputeLinearGain(sample, enabled: false));
        Assert.Equal(1.0f, LoudnessNormalizer.ComputeLinearGain(null, enabled: true));

        // 5.1 多声道曲目自动绕过
        Assert.Equal(1.0f, LoudnessNormalizer.ComputeLinearGain(sample, enabled: true, sourceChannels: 6));

        // 响曲：-10 dB + 4 dB = -6 dB -> 约 0.5012
        var quieted = LoudnessNormalizer.ComputeLinearGain(sample, enabled: true);
        Assert.InRange(quieted, 0.500f, 0.503f);

        // 轻曲受 -1 dBTP 峰值限幅保护：目标 +2+4=+6 dB，但 peak=0.8 时安全上限为 -1 + 1.938 = +0.938 dB (~1.114)
        var quietTrack = new LoudnessInfo(GainDb: 2.0f, Peak: 0.8f, Lra: 8.0f);
        var limitedBoost = LoudnessNormalizer.ComputeLinearGain(quietTrack, enabled: true);
        Assert.InRange(limitedBoost, 1.110f, 1.118f);
    }

    [Fact]
    public void MusicApi_ParseLoudnessInfo_ParsesValidVolumeObjectAndIgnoresEmpty()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
        {
            "volume": { "gain": -6.5, "peak": 0.95, "lra": 4.2 }
        }
        """);
        var info = QmTui.Api.MusicApi.ParseLoudnessInfo(doc.RootElement);
        Assert.NotNull(info);
        Assert.Equal(-6.5f, info.GainDb, precision: 3);
        Assert.Equal(0.95f, info.Peak, precision: 3);
        Assert.Equal(4.2f, info.Lra, precision: 3);

        using var emptyDoc = System.Text.Json.JsonDocument.Parse("""{ "volume": { "gain": 0, "peak": 0, "lra": 0 } }""");
        Assert.Null(QmTui.Api.MusicApi.ParseLoudnessInfo(emptyDoc.RootElement));
    }

    [Fact]
    public void MusicApi_ParseBatchVkeyResponse_ExtractsMultiCdnFallbacksAndExpiration()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("""
        {
          "req_vkey": {
            "code": 0,
            "data": {
              "expiration": 80400,
              "sip": ["http://cdn1.example.com/", "http://cdn2.example.com/"],
              "thirdip": ["", "http://cdn3.example.com/", "http://cdn1.example.com/"],
              "midurlinfo": [
                { "result": 0, "purl": "F000test.flac?vkey=abc" },
                { "result": 0, "purl": "M500test.mp3?vkey=def" },
                { "result": 104003, "purl": "AI00test.flac?vkey=ghi" }
              ]
            }
          }
        }
        """);

        long nowMs = 1_000_000L;
        var entries = QmTui.Api.MusicApi.ParseBatchVkeyResponse(doc.RootElement, "req_vkey", ["F000", "RS01", "AI00"], nowMs);
        Assert.Single(entries);
        Assert.True(entries.TryGetValue(0, out var sq));
        Assert.Equal("http://cdn1.example.com/F000test.flac?vkey=abc", sq.PrimaryUrl);
        Assert.Equal(["http://cdn2.example.com/F000test.flac?vkey=abc", "http://cdn3.example.com/F000test.flac?vkey=abc"], sq.FallbackUrls);
        Assert.Equal(nowMs + (80400L - 60L) * 1000L, sq.ExpiresAtMs);
    }
}

