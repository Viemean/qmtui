using System.Diagnostics;
using QmTui.Api;
using QmTui.Models;
using QmTui.Services.AudioRecognition;
using QmTui.Utils;

namespace QmTui.Services;

/// <summary>
/// 听歌识曲结果
/// </summary>
/// <returns>听歌识曲匹配结果模型。</returns>
public record RecognitionResult(
    bool Success,
    string Title,
    string Artist,
    string Album,
    Song? MatchedSong = null,
    string ErrorMessage = "",
    string Source = "Native",
    double OffsetSeconds = 0.0,
    int Inlier = 0
);

/// <summary>
/// 音频识别与曲库联动服务
/// </summary>
public static class AudioRecognitionService
{
    /// <summary>
    /// 识别本地音频文件，并联动检索曲库
    /// </summary>
    /// <param name="audioFilePath">本地待识别音频文件绝对路径。</param>
    /// <param name="cancellationToken">用于取消异步操作的取消令牌。</param>
    /// <returns>听歌识曲匹配结果（包含匹配曲目信息与置信度）。</returns>
    public static async Task<RecognitionResult> RecognizeAndMatchAsync(string audioFilePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(audioFilePath))
        {
            return new RecognitionResult(false, "", "", "", null, "音频样本文件不存在");
        }

        try
        {
            // 纯原生声学算法引擎直接识别 PCM 样本
            if (audioFilePath.EndsWith(".pcm", StringComparison.OrdinalIgnoreCase))
            {
                byte[] rawBytes = await File.ReadAllBytesAsync(audioFilePath, cancellationToken);
                short[] pcm8k = new short[rawBytes.Length / 2];
                Buffer.BlockCopy(rawBytes, 0, pcm8k, 0, rawBytes.Length);

                if (pcm8k.Length >= 8000 * 2)
                {
                    var feature = AcousticFingerprintExtractor.Extract(pcm8k);
                    if (feature != null)
                    {
                        var res = await AcousticRecognizeClient.SearchAsync(feature, cancellationToken);
                        if (res.Success && res.Song != null)
                        {
                            AppLogger.Force("AudioRecognitionService", $"[原生命中] 文件匹配: {res.Song.Title} - {res.Song.Artist} (Inlier: {res.Inlier})");
                            return new RecognitionResult(true, res.Song.Title, res.Song.Artist, res.Song.Album, res.Song, "", "原生", res.OffsetSeconds, res.Inlier);
                        }
                    }
                }

                return new RecognitionResult(false, "", "", "", null, "原生引擎未匹配到歌曲");
            }

            // 非 .pcm 音频文件通过 GStreamer 解码 16kHz 切片后识别
            var pcmSamples = await AudioSliceDecoder.ExtractSlicePcmAsync(audioFilePath, durationSeconds: 30, cancellationToken: cancellationToken)
                ?? await AudioSliceDecoder.ExtractSlicePcmAsync(audioFilePath, durationSeconds: 0, cancellationToken: cancellationToken);
            if (pcmSamples != null && pcmSamples.Length >= (int)(16000 * 1.5))
            {
                return await RecognizeAndMatchPcmAsync(pcmSamples, cancellationToken);
            }

            return new RecognitionResult(false, "", "", "", null, "音频解码失败或样本过短");
        }
        catch (OperationCanceledException)
        {
            return new RecognitionResult(false, "", "", "", null, "识别已取消");
        }
        catch (Exception ex)
        {
            return new RecognitionResult(false, "", "", "", null, $"识别服务异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 识别 16000Hz PCM 采样切片并联动曲库
    /// </summary>
    /// <param name="pcmSamples">16000Hz 采样率单声道 16-bit PCM 采样数组。</param>
    /// <param name="cancellationToken">用于取消异步操作的取消令牌。</param>
    /// <returns>基于原始 PCM 采样识别的曲库匹配结果。</returns>
    public static async Task<RecognitionResult> RecognizeAndMatchPcmAsync(
        short[] pcmSamples,
        CancellationToken cancellationToken = default)
    {
        if (pcmSamples == null || pcmSamples.Length < (int)(16000 * 1.5))
        {
            return new RecognitionResult(false, "", "", "", null, "音频样本过短，请等待累积更多音频");
        }

        try
        {
            // 纯原生声学算法引擎直接识别
            var officialRes = await AcousticRecognitionService.RecognizePcmSamplesAsync(pcmSamples, cancellationToken);
            if (officialRes != null && officialRes.Success && officialRes.MatchedSong != null)
            {
                AppLogger.Force("AudioRecognitionService", $"[原生命中] 匹配成功: {officialRes.MatchedSong.Title} - {officialRes.MatchedSong.Artist} (Mid: {officialRes.MatchedSong.Mid}, Inlier: {officialRes.Inlier})");
                return officialRes with { Source = "原生" };
            }

            return new RecognitionResult(false, "", "", "", null, "原生声学引擎正在分析或未匹配");
        }
        catch (OperationCanceledException)
        {
            return new RecognitionResult(false, "", "", "", null, "识别已取消");
        }
        catch (Exception ex)
        {
            return new RecognitionResult(false, "", "", "", null, $"识别服务异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 通过服务端 PCM 识别管道识别 16000Hz 原始 PCM 采样切片（适用于麦克风外录）
    /// </summary>
    /// <param name="pcmSamples">未经前端滤波的 16000Hz 单声道 16-bit PCM 采样数组。</param>
    /// <param name="sessionId">同次录音复用的会话标识。</param>
    /// <param name="cancellationToken">用于取消异步操作的取消令牌。</param>
    /// <returns>服务端识别匹配结果。</returns>
    public static async Task<RecognitionResult> RecognizeAndMatchRawPcmAsync(
        short[] pcmSamples,
        long? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (pcmSamples == null || pcmSamples.Length < (int)(16000 * 1.5))
        {
            return new RecognitionResult(false, "", "", "", null, "音频样本过短，请等待累积更多音频");
        }

        try
        {
            var officialRes = await AcousticRecognitionService.RecognizeRawPcmViaServerAsync(pcmSamples, sessionId, cancellationToken);
            if (officialRes != null && officialRes.Success && officialRes.MatchedSong != null)
            {
                AppLogger.Force("AudioRecognitionService", $"[PCM命中] 匹配成功: {officialRes.MatchedSong.Title} - {officialRes.MatchedSong.Artist} (Mid: {officialRes.MatchedSong.Mid}, Inlier: {officialRes.Inlier})");
                return officialRes with { Source = "原生" };
            }

            return new RecognitionResult(false, "", "", "", null, "服务端声学引擎正在分析或未匹配");
        }
        catch (OperationCanceledException)
        {
            return new RecognitionResult(false, "", "", "", null, "识别已取消");
        }
        catch (Exception ex)
        {
            return new RecognitionResult(false, "", "", "", null, $"识别服务异常: {ex.Message}");
        }
    }



    private static string ExtractCvName(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return "";
        var match = System.Text.RegularExpressions.Regex.Match(
            artist,
            @"[\(\[（]CV\s*[:：]\s*(?<name>[^\)\]）]+)[\)\]）]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["name"].Value.Trim() : "";
    }

    private static string CleanArtistName(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return "";
        var cleaned = System.Text.RegularExpressions.Regex.Replace(artist, @"[\(\[（].*?[\)\]）]", "").Trim();
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s*(feat\.|ft\.).*", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        return cleaned;
    }

    private static string CleanAlbumName(string album)
    {
        if (string.IsNullOrWhiteSpace(album)) return "";
        var cleaned = System.Text.RegularExpressions.Regex.Replace(album, @"[\(\[（].*?[\)\]）]", "").Trim();
        cleaned = cleaned.Replace("『", "").Replace("』", "").Replace("「", "").Replace("」", "").Trim();
        return cleaned;
    }

    public static Song? FindBestMatchedSong(string targetTitle, string targetArtist, string targetAlbum, List<Song> candidates)
    {
        string cvName = ExtractCvName(targetArtist);
        string cleanArtist = CleanArtistName(targetArtist);
        string cleanAlbum = CleanAlbumName(targetAlbum);

        Song? bestSong = null;
        int maxScore = 0;

        foreach (var song in candidates)
        {
            int score = 0;

            // 歌名匹配
            bool titleExact = string.Equals(song.Title, targetTitle, StringComparison.OrdinalIgnoreCase);
            bool titleContains = song.Title.Contains(targetTitle, StringComparison.OrdinalIgnoreCase) ||
                                 targetTitle.Contains(song.Title, StringComparison.OrdinalIgnoreCase);

            if (titleExact) score += 40;
            else if (titleContains) score += 25;

            // 歌手匹配 (包括 CV 声优名、净化歌手名、原歌手名)
            if (!string.IsNullOrWhiteSpace(cvName) && song.Artist.Contains(cvName, StringComparison.OrdinalIgnoreCase))
            {
                score += 50; // 声优匹配
            }
            else if (!string.IsNullOrWhiteSpace(cleanArtist) && song.Artist.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase))
            {
                score += 40;
            }
            else if (!string.IsNullOrWhiteSpace(targetArtist) && song.Artist.Contains(targetArtist, StringComparison.OrdinalIgnoreCase))
            {
                score += 40;
            }

            if (!string.IsNullOrWhiteSpace(targetAlbum) && !string.IsNullOrWhiteSpace(song.Album))
            {
                if (song.Album.Contains(targetAlbum, StringComparison.OrdinalIgnoreCase) ||
                    targetAlbum.Contains(song.Album, StringComparison.OrdinalIgnoreCase))
                {
                    score += 50;
                }
                else if (!string.IsNullOrWhiteSpace(cleanAlbum) && song.Album.Contains(cleanAlbum, StringComparison.OrdinalIgnoreCase))
                {
                    score += 40;
                }
            }

            if (score > maxScore)
            {
                maxScore = score;
                bestSong = song;
            }
        }

        // 歌手或专辑需要有匹配度 (score >= 65)，才允许匹配；避免同名翻唱误匹配
        if (maxScore >= 65)
        {
            return bestSong;
        }

        if (string.IsNullOrWhiteSpace(targetArtist) && maxScore >= 40)
        {
            return bestSong;
        }

        return null;
    }
}
