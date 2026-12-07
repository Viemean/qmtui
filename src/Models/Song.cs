namespace QmTui.Models;

public record ArtistInfo(string Name, string Mid = "", long Id = 0);

/// <summary>
/// 曲目响度元数据。
/// </summary>
public record LoudnessInfo(float GainDb = 0f, float Peak = 1f, float Lra = 0f);

public record Song(
    string Mid,
    string Title,
    string Artist,
    string Album,
    int Duration,
    string MediaMid = "",
    long Id = 0,
    string AlbumMid = ""
)
{
    public long Id { get; set; } = Id;
    public int Duration { get; set; } = Duration;
    public string AlbumMid { get; set; } = AlbumMid;
    public string EffectiveMediaMid => string.IsNullOrEmpty(MediaMid) || MediaMid.Contains("://") || MediaMid.Contains('/') ? Mid : MediaMid;
    public string FormattedDuration => $"{Duration / 60:D2}:{Duration % 60:D2}";
    public string? PlayUrl { get; set; }
    public string Quality { get; set; } = "标准 128k";
    public string? LocalFilePath { get; set; }
    public string? WebDavServerId { get; set; }
    public string? WebDavHref { get; set; }
    public bool IsWebDav => !string.IsNullOrEmpty(WebDavHref);
    public bool IsLocal => !string.IsNullOrEmpty(LocalFilePath) && !IsWebDav;
    public bool IsPureLocalOrWebDav =>
        string.IsNullOrEmpty(Mid) ||
        Mid.StartsWith("local_", StringComparison.OrdinalIgnoreCase) ||
        Mid.StartsWith("pc_local_", StringComparison.OrdinalIgnoreCase) ||
        Mid.StartsWith("webdav_", StringComparison.OrdinalIgnoreCase);
    public string? CoverUrl { get; set; }
    public List<ArtistInfo> Singers { get; set; } = [];
    public LoudnessInfo? Loudness { get; set; }
}

public record WordSpan(string Word, long OffsetMs, long DurationMs);

public record LyricLine(TimeSpan Timestamp, string Text, string Trans = "", IReadOnlyList<WordSpan>? Words = null);
