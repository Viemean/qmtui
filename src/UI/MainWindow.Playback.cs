using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Rectangle = System.Drawing.Rectangle;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Views;
using QmTui.Api;
using QmTui.Connect.Models;
using QmTui.Models;
using QmTui.Player;
using QmTui.Services;
using QmTui.Utils;

namespace QmTui.UI;

public sealed partial class MainWindow
{
    private record PrefetchedPlayInfo(string Url, string Quality, AudioQualityTier ActualTier, DateTimeOffset ExpireAt);
    private static readonly Dictionary<string, PrefetchedPlayInfo> s_prefetchedPlayUrls = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_prefetchLock = new();

    private CancellationTokenSource? _playbackCts;
    private long _playbackSessionId;
    private long _lastLyricAutoMatchedSessionId = -1;

    // 物理真实累计收听满 30 秒门限流式持久化缓存状态机
    private bool _hasTriggeredCacheForCurrentSong;
    private long _currentCacheSessionId;
    private CancellationTokenSource? _cachingCts;
    private string? _lastResolvedPlayUrl;
    private double _accumulatedPlaySeconds;
    private double _reportedPlaySeconds;
    private long _lastPlayStreamReportTick;
    private bool _wasPlayingForStreamReport;
    private double _lastProgressSec;

    // 播放流水云端对齐与健康自愈状态机（3 分钟周期巡检，0 增加时自动轮换设备指纹）
    private int _lastAuditedCloudTodaySec;
    private int _localReportedSecondsSinceLastAudit;
    private CancellationTokenSource? _streamAuditCts;

    // 云端最近播放上报状态机（单曲 5s / 歌单或专辑上下文 15s 独立触发）
    private bool _hasReportedCurrentSong;
    private bool _hasReportedCurrentContext;
    private string? _currentContextKey;
    private string? _currentCoverFilePath;
    private long _lastConnectBroadcastTick;
    private List<AudioQualityTier> _currentAvailableTiers = [];

    private Task PlaySongAsync(Song song) => PlaySongAsync(song, 0, null);

    private async Task PlaySongAsync(
        Song song,
        double startPosition = 0,
        string? overridePlayUrl = null,
        bool allowRemoteStreamRequest = true)
    {
        if (ListenTogetherManager.Instance.IsInRoom && ListenTogetherManager.IsLocalOrWebDavSong(song))
        {
            _controlBar.UpdateStatus("[一起听] 处于一起听房间，暂不支持播放本地/私有云曲目");
            return;
        }

        var previousCts = Interlocked.Exchange(ref _playbackCts, new CancellationTokenSource());
        try
        {
            previousCts?.Cancel();
            previousCts?.Dispose();
        }
        catch { }

        TryReportPlayStreamChunk(_activeSong, isPauseEvent: false);

        var currentCts = _playbackCts;
        var currentSession = Interlocked.Increment(ref _playbackSessionId);
        var ct = currentCts.Token;

        // 重置 30 秒收听缓存状态与任务
        var cacheSession = Interlocked.Increment(ref _currentCacheSessionId);
        try
        {
            _cachingCts?.Cancel();
            _cachingCts?.Dispose();
        }
        catch { }
        _cachingCts = new CancellationTokenSource();
        _hasTriggeredCacheForCurrentSong = false;
        _hasReportedCurrentSong = false;
        var srcCtx = PlaybackQueueService.Instance.SourceContext;
        string? newContextKey = srcCtx switch
        {
            PlaybackSourceContext.Playlist p => $"playlist:{p.Id}",
            PlaybackSourceContext.Album a => $"album:{(a.Id > 0 ? a.Id.ToString() : a.Mid)}",
            _ => null
        };
        if (newContextKey != _currentContextKey)
        {
            _currentContextKey = newContextKey;
            _hasReportedCurrentContext = false;
        }
        _lastResolvedPlayUrl = null;
        _accumulatedPlaySeconds = 0.0;
        _reportedPlaySeconds = 0.0;
        _wasPlayingForStreamReport = true;
        _lastProgressSec = startPosition;
        _currentCoverFilePath = null;

        bool IsStale() => ct.IsCancellationRequested || Interlocked.Read(ref _playbackSessionId) != currentSession;

        string? effectivePlayUrl = overridePlayUrl;
        if (string.IsNullOrEmpty(effectivePlayUrl))
        {
            if (!string.IsNullOrEmpty(song.PlayUrl) &&
                (song.PlayUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 song.PlayUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                effectivePlayUrl = song.PlayUrl;
            }
            else if (!string.IsNullOrEmpty(song.MediaMid) &&
                     (song.MediaMid.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                      song.MediaMid.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                effectivePlayUrl = song.MediaMid;
            }
        }

        // 移动端本地曲目且 PC 本地不存在物理文件时向移动端请求 HTTP 串流代理
        bool isLocalSong = !song.IsWebDav && (song.IsLocal || song.Mid.StartsWith("local_", StringComparison.OrdinalIgnoreCase));
        bool directFileExists = !string.IsNullOrEmpty(song.LocalFilePath) && File.Exists(song.LocalFilePath);
        if (isLocalSong && !directFileExists && string.IsNullOrEmpty(effectivePlayUrl))
        {
            if (allowRemoteStreamRequest && _connectServer != null && _connectServer.IsRunning && _connectServer.ConnectedCount > 0)
            {
                AppLogger.Info("MainWindow.Playback", $"Local song file not found on PC ({song.LocalFilePath}), requesting mobile stream proxy for {song.Title}");
                var connectSong = ConnectSong.FromDomainSong(song, _actualQualityTier, _connectServer.ActualPort);
                _activeSong = song;
                PlaybackQueueService.Instance.SyncCurrentSong(song);
                _songListView.SetPlayingSong(song.Mid);
                _controlBar.SetCurrentSong(song);
                _controlBar.UpdateStatus($"[等待串流] 正在请求手机端中转: {song.Title} ...");
                _connectServer.BroadcastPlaySong(connectSong);
                return;
            }

            if (!allowRemoteStreamRequest)
            {
                AppLogger.Warn("MainWindow.Playback", $"Received remote playback command for local song but file not found on PC and no stream URL provided: {song.Title}");
                _controlBar.UpdateStatus($"[加载失败] 远端未提供串流地址: {song.Title}");
                return;
            }
        }

        _activeSong = song;
        if (!_radioService.IsCurrentSongInRadio(song))
        {
            _radioService.Clear();
        }
        PlaybackQueueService.Instance.SyncCurrentSong(song);
        _songListView.SetPlayingSong(song.Mid);

        // 电台模式下实时更新专属电台卡片
        if (_currentViewMode == ViewMode.GuessRecommend)
        {
            Application.Invoke(() =>
            {
                if (IsStale()) return;
                _songListView.SetRadioCard(song, AudioQualityHelper.GetBadge(_actualQualityTier), _radioService.PlayedCount);
            });
        }

        // 写入本地最近播放历史并联动视图
        RecentPlayHistory.Add(song);
        if (_currentViewMode == ViewMode.RecentPlay)
        {
            var recentSongs = RecentPlayHistory.GetSongs();
            Application.Invoke(() =>
            {
                if (IsStale()) return;
                _songListView.SetSongs(recentSongs, $"最近播放: 共 {recentSongs.Count} 首 (按 Del 移除历史)");
                _songListView.SetPlayingSong(song.Mid);
            });
        }

        // 联动底栏收藏状态与本地/WebDAV模式
        var isFav = !song.IsLocal && !song.IsWebDav && ((!string.IsNullOrEmpty(song.Mid) && _favoriteSongMids.Contains(song.Mid)) ||
                    (song.Id > 0 && _favoriteSongIds.Contains(song.Id)));
        Application.Invoke(() =>
        {
            if (IsStale()) return;
            _controlBar.SetCurrentSong(song);
            _controlBar.SetLocalMode(song.IsLocal || song.IsWebDav);
            _controlBar.SetFavoriteStatus(isFav);
            _aodView.UpdateSong(song);
        });

        _player.UpdateCurrentSong(song);
        if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
        {
            _standaloneWebServer.CurrentSong = song;
            _standaloneWebServer.IsCurrentSongFavorite = isFav;
            _standaloneWebServer.ActualQualityTier = _actualQualityTier;
            _standaloneWebServer.PreferredQualityTier = _preferredQualityTier;
            _standaloneWebServer.CurrentPlayUrl = null;
            _currentPlayUrl = null;
            _standaloneWebServer.IsPlaying = false;
            _standaloneWebServer.CurrentPositionSeconds = 0;
            _standaloneWebServer.TotalDurationSeconds = song.Duration;
            _standaloneWebServer.BroadcastState("song_change");
        }

        // 切歌时停止播放并清空歌词，避免索引越界
        await _player.StopAsync();
        if (IsStale()) return;

        // 立即在后台释放上一曲播放管道及解压滞留的内存
        MemoryManager.TrimBackground();

        _currentLyrics.Clear();
        InvalidateFormattedLyricsCache();
        _currentActiveLyricIndex = -1;
        _lastRemoteSyncedSongMid = null;

        Application.Invoke(() =>
        {
            if (IsStale()) return;
            _controlBar.UpdateStatus($"正在解析音源: {song.Title} - {song.Artist} ...");
            if (song.IsLocal || song.IsWebDav)
            {
                _actualQualityTier = AudioQualityHelper.DetermineLocalOrWebDavTier(song.Quality, song.LocalFilePath ?? song.WebDavHref);
                _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier));
            }
            else
            {
                // 若该歌曲已命中预取缓存，直接对齐已解析的实际音质；否则不提前刷上偏好音质，待直链定档后一次性精准展示真实档位
                var cacheKey = $"{song.Mid}_{(int)_preferredQualityTier}";
                AudioQualityTier? knownTier = null;
                lock (s_prefetchLock)
                {
                    if (s_prefetchedPlayUrls.TryGetValue(cacheKey, out var p) && p.ExpireAt > DateTimeOffset.UtcNow)
                    {
                        knownTier = p.ActualTier;
                    }
                }

                if (knownTier.HasValue)
                {
                    _actualQualityTier = knownTier.Value;
                    _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier));
                }
            }
            _lyricListView.SetSource(new ObservableCollection<string> { "正在加载歌词..." });
            try { _lyricListView.SelectedItem = 0; } catch { }
        });

        if (!song.IsPureLocalOrWebDav && !string.IsNullOrEmpty(song.Mid))
        {
            var cachedTiers = MusicApi.GetCachedAvailableTiers(song.Mid);
            if (cachedTiers != null && cachedTiers.Count > 0)
            {
                _currentAvailableTiers = cachedTiers;
            }
            else
            {
                _currentAvailableTiers = [_actualQualityTier];
                _ = Task.Run(async () =>
                {
                    if (IsStale()) return;
                    try
                    {
                        var probed = await MusicApi.ProbeSongQualitiesAsync(song.Mid, song.EffectiveMediaMid, ct).ConfigureAwait(false);
                        if (IsStale()) return;
                        var valid = probed.Where(o => o.Available)
                            .Select(o => o.Tier)
                            .ToList();
                        if (valid.Count > 0 && _activeSong?.Mid == song.Mid)
                        {
                            _currentAvailableTiers = valid;
                            BroadcastConnectPlayerState();
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("MainWindow.Playback", $"Background probe error: {ex.Message}");
                    }
                }, ct);
            }
        }
        else
        {
            _currentAvailableTiers = [_actualQualityTier];
        }

        string? playUrl;
        List<LyricLine> lyrics;

        if (!string.IsNullOrEmpty(effectivePlayUrl))
        {
            playUrl = effectivePlayUrl;
            _actualQualityTier = AudioQualityHelper.DetermineLocalOrWebDavTier(song.Quality, playUrl);
            Application.Invoke(() => _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier)));
            if (!string.IsNullOrEmpty(song.Mid) && !song.IsLocal && !song.IsWebDav)
            {
                lyrics = await MusicApi.GetLyricsAsync(song.Mid);
            }
            else if (song.IsLocal && !string.IsNullOrEmpty(song.LocalFilePath) && File.Exists(song.LocalFilePath))
            {
                lyrics = await QmTui.Services.LocalMusicService.GetLyricsAsync(song);
                if (!LyricParser.HasWordLevelSync(lyrics))
                {
                    var cached = LocalLyricAutoMatcher.TryGetCachedLyrics(song, playUrl);
                    if (cached != null && cached.Lines.Count > 0 && cached.Lines.Exists(l => l.Words != null && l.Words.Count > 0))
                    {
                        lyrics = cached.Lines.ConvertAll(l => l.ToDomain());
                    }
                }
            }
            else if (song.IsWebDav)
            {
                var servers = WebDavService.GetServers();
                var server = (!string.IsNullOrEmpty(song.WebDavServerId) ? servers.Find(s => s.Id == song.WebDavServerId) : null)
                             ?? WebDavService.GetActiveServer();
                lyrics = server != null && !string.IsNullOrEmpty(song.WebDavHref)
                    ? await WebDavService.EnsureLyricsAsync(server, song)
                    : [];

                if (!LyricParser.HasWordLevelSync(lyrics))
                {
                    var cached = LocalLyricAutoMatcher.TryGetCachedLyrics(song, playUrl);
                    if (cached != null && cached.Lines.Count > 0 && cached.Lines.Exists(l => l.Words != null && l.Words.Count > 0))
                    {
                        lyrics = cached.Lines.ConvertAll(l => l.ToDomain());
                    }
                }
            }
            else
            {
                var cached = LocalLyricAutoMatcher.TryGetCachedLyrics(song, playUrl);
                lyrics = (cached != null && cached.Lines.Count > 0)
                    ? cached.Lines.ConvertAll(l => l.ToDomain())
                    : [];
            }
            if (IsStale()) return;
        }
        else if (song.IsWebDav)
        {
            var server = WebDavService.GetActiveServer();
            if (server != null && !string.IsNullOrEmpty(song.WebDavHref))
            {
                var localCache = WebDavService.GetLocalCachePath(server, song.WebDavHref);
                // 若本地完整缓存已存在且有效，直接播放本地文件
                if (File.Exists(localCache) && new FileInfo(localCache).Length > 4096)
                {
                    playUrl = localCache;
                    song = WebDavService.EnrichSongMetadata(server, song, playUrl);
                    _hasTriggeredCacheForCurrentSong = true; // 已有本地完整缓存，无需延时缓存
                }
                else
                {
                    // 本地尚未缓存：直接使用流式直链 URL 起播，无需等待音频全部缓冲完毕
                    Application.Invoke(() =>
                    {
                        if (IsStale()) return;
                        _controlBar.UpdateStatus($"[WebDAV] 正在直连音频流: {song.Title} ...");
                    });
                    playUrl = WebDavService.BuildStreamingUriWithAuth(server, song.WebDavHref);
                    AppLogger.Info("MainWindow.Playback", $"Streaming WebDAV audio: {song.Title} via {playUrl}");
                }
            }
            else
            {
                playUrl = song.LocalFilePath;
                if (!string.IsNullOrEmpty(playUrl) && File.Exists(playUrl) && server != null)
                {
                    song = WebDavService.EnrichSongMetadata(server, song, playUrl);
                }
            }

            if (IsStale()) return;

            _actualQualityTier = AudioQualityHelper.DetermineLocalOrWebDavTier(song.Quality, playUrl);
            Application.Invoke(() => _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier)));

            // 通过级联策略加载 WebDAV 内嵌歌词（本地缓存 → 内存缓存 → 远端 .lrc → Range 头部提取）
            lyrics = server != null && !string.IsNullOrEmpty(song.WebDavHref)
                ? await WebDavService.EnsureLyricsAsync(server, song)
                : [];

            // 同步更新全局激活歌曲与控制栏/MPRIS/AOD 状态
            _activeSong = song;
            Application.Invoke(() =>
            {
                if (IsStale()) return;
                _controlBar.SetCurrentSong(song);
                _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier));
                _controlBar.UpdateStatus($"正在播放: {song.Title} - {song.Artist}");
                _aodView.UpdateSong(song);
            });
            _player.UpdateCurrentSong(song);
            _mprisService.UpdateSong(song);
        }
        else if (song.IsLocal)
        {
            playUrl = song.LocalFilePath;
            _actualQualityTier = AudioQualityHelper.DetermineLocalOrWebDavTier(song.Quality, playUrl);
            Application.Invoke(() => _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier)));
            lyrics = await QmTui.Services.LocalMusicService.GetLyricsAsync(song);
            if (IsStale()) return;
        }
        else
        {
            // 优先探测本地磁盘音频缓存，命中时直接读取本地文件
            var cachedAudio = AudioCacheService.GetCachedAudioPath(song.Mid, _preferredQualityTier);
            if (!string.IsNullOrEmpty(cachedAudio))
            {
                playUrl = cachedAudio;
                _actualQualityTier = _preferredQualityTier;
                song.Quality = AudioQualityHelper.GetBadge(_preferredQualityTier);
                AppLogger.Info("MainWindow", $"Audio cache hit for {song.Title} ({_actualQualityTier}): {cachedAudio}");
                lyrics = await MusicApi.GetLyricsAsync(song.Mid);
                if (IsStale()) return;
            }
            else
            {
                var cacheKey = $"{song.Mid}_{(int)_preferredQualityTier}";
                PrefetchedPlayInfo? prefetched = null;
                lock (s_prefetchLock)
                {
                    if (s_prefetchedPlayUrls.Remove(cacheKey, out var p) && p.ExpireAt > DateTimeOffset.UtcNow)
                    {
                        prefetched = p;
                    }
                }

                string? url;
                string? quality;
                AudioQualityTier actualTier;

                if (prefetched != null)
                {
                    url = prefetched.Url;
                    quality = prefetched.Quality;
                    actualTier = prefetched.ActualTier;
                    AppLogger.Info("MainWindow", $"Prefetch cache hit for {song.Title} ({actualTier})");
                }
                else
                {
                    (url, quality, actualTier) = await MusicApi.GetPlayUrlForTierAsync(song.Mid, song.EffectiveMediaMid, _preferredQualityTier);
                }

                // 若网络无法获取偏好音质链接，探测本地是否已缓存了该曲目的其他音质档位
                if (string.IsNullOrEmpty(url))
                {
                    foreach (var fbTier in AudioQualityHelper.GetFallbackTiers(_preferredQualityTier))
                    {
                        var localFb = AudioCacheService.GetCachedAudioPath(song.Mid, fbTier);
                        if (!string.IsNullOrEmpty(localFb) && File.Exists(localFb))
                        {
                            url = localFb;
                            actualTier = fbTier;
                            quality = AudioQualityHelper.GetBadge(fbTier);
                            AppLogger.Info("MainWindow", $"Audio cache fallback hit for {song.Title} ({actualTier}): {localFb}");
                            break;
                        }
                    }
                }

                if (IsStale()) return;

                playUrl = url;
                _actualQualityTier = actualTier;
                if (!string.IsNullOrEmpty(quality))
                {
                    song.Quality = quality;
                }
                lyrics = await MusicApi.GetLyricsAsync(song.Mid);
                if (IsStale()) return;

                _lastResolvedPlayUrl = playUrl;
                // 起播时不立即写盘，连续收听满 30 秒后触发后台缓存，切歌时不占用缓存写入带宽
            }
        }

        if (IsStale()) return;

        _currentLyrics.Clear();
        _currentLyrics.AddRange(lyrics);
        InvalidateFormattedLyricsCache();
        _player.UpdateCurrentLyrics(lyrics);
        if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
        {
            _standaloneWebServer.CurrentLyrics = lyrics;
            _standaloneWebServer.BroadcastState("lyrics_change");
        }
        if (lyrics.Count > 0)
        {
            BroadcastConnectLyrics();
        }

        var hasTrans = LyricParser.HasTranslation(_currentLyrics) && LyricParser.NeedsTranslation(_currentLyrics);
        _showTranslation = hasTrans;
        Application.Invoke(() =>
        {
            if (IsStale()) return;
            _hasTranslation = hasTrans;
            _lyricTransBtn.Visible = hasTrans;
            UpdateTranslationButtonHighlight();
            _controlBar.UpdateTranslationAvailability(hasTrans);
        });

        if (IsStale()) return;

        if (!string.IsNullOrEmpty(playUrl))
        {
            if (!_isTuiAudioDisabled)
            {
                try
                {
                    var sourceChannels = _actualQualityTier == AudioQualityTier.Atmos ? 6 : 2;
                    ApplyCurrentLoudnessGain(song, _actualQualityTier);
                    await _player.PlayAsync(playUrl, song.Duration, startPosition, sourceChannels);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("MainWindow", $"Local audio output failed: {ex.Message}");
                }
            }
            else
            {
                _isWebPlaying = true;
                _webVirtualPosition = startPosition;
                StartWebVirtualTicker(song.Duration);
            }

            if (IsStale()) return;

            _currentPlayUrl = playUrl;
            if (!_currentAvailableTiers.Contains(_actualQualityTier))
            {
                _currentAvailableTiers.Add(_actualQualityTier);
            }
            if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
            {
                _standaloneWebServer.CurrentPlayUrl = playUrl;
                _standaloneWebServer.ActualQualityTier = _actualQualityTier;
                _standaloneWebServer.PreferredQualityTier = _preferredQualityTier;
                _standaloneWebServer.TotalDurationSeconds = song.Duration;
                _standaloneWebServer.CurrentPositionSeconds = startPosition;
                _standaloneWebServer.IsPlaying = true;
                _standaloneWebServer.IsCurrentSongFavorite = isFav;
                _standaloneWebServer.BroadcastState("play");
            }
            BroadcastConnectPlayerState();

            if (ListenTogetherManager.Instance.IsInRoom && !ListenTogetherManager.Instance.IsSyncingFromRemote)
            {
                int songIdx = PlaybackQueueService.Instance.CurrentIndex;
                ListenTogetherManager.Instance.HandleLocalAction(cmd: 4, songId: song.Id, songTitle: song.Title, songIndex: songIdx, offsetMs: (long)(startPosition * 1000));
            }

            UserSession.Current.LastPlayedSong = song;
            UserSession.Current.LastPlaybackPositionSeconds = startPosition;
            UserSession.Current.Save();
            _mprisService.UpdateSong(song);
            _mprisService.UpdatePlaybackStatus(true);
            _mprisService.UpdateVolume(_player.Volume);
            _mprisService.UpdatePlaybackMode(_currentPlaybackMode);

            // 调度一次防抖内存修剪，稳定播放 2.5s 后静默释放 GStreamer 与上曲解码滞留的堆内存
            MemoryManager.ScheduleTrim();

            // 异步后台拉取/提取封面，就绪后立即向系统 MPRIS 发送 mpris:artUrl、通知歌词页并弹出桌面切歌通知
            _ = Task.Run(async () =>
            {
                if (IsStale()) return;
                string? cover = null;
                try
                {
                    cover = await TerminalImageHelper.EnsureSongCoverAsync(song, ct).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(cover) && !IsStale())
                    {
                        _currentCoverFilePath = cover;
                        _mprisService.UpdateCover(cover);
                        Application.Invoke(() =>
                        {
                            _nowPlayingView.UpdateCover(cover);
                            _miniCoverView.UpdateCover(cover);
                            BroadcastConnectPlayerState();
                        });
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    AppLogger.Debug("MainWindow.Playback", $"Cover load error: {ex.Message}");
                }

                if (!IsStale())
                {
                    DesktopNotificationService.Instance.NotifySongSwitch(song, _actualQualityTier, cover);
                }
            }, ct);

            // 若为本地歌曲或 WebDAV 歌曲，且满足匹配规则，单次播放过程中仅触发一次后台自动匹配
            bool isLocalOrWebDav = song.IsLocal || song.IsWebDav;
            if (isLocalOrWebDav && _lastLyricAutoMatchedSessionId != currentSession && !IsCurrentSongLyricMatched(song) && LocalLyricAutoMatcher.NeedsMatching(song, _currentLyrics))
            {
                _lastLyricAutoMatchedSessionId = currentSession;
                bool isNoLyrics = LyricParser.IsPlaceholderLyrics(_currentLyrics);
                _ = Task.Run(async () =>
                {
                    if (IsStale()) return;
                    await AutoMatchLyricAsync(song, playUrl, isNoLyrics);
                }, ct);
            }

            Application.Invoke(() =>
            {
                if (IsStale()) return;
                UpdatePlayerStatus();
                _nowPlayingView.SetSong(song, AudioQualityHelper.GetBadge(_actualQualityTier));
                _miniCoverView.SetSong(song, AudioQualityHelper.GetBadge(_actualQualityTier));
                if (!string.IsNullOrEmpty(_currentCoverFilePath))
                {
                    _nowPlayingView.UpdateCover(_currentCoverFilePath);
                    _miniCoverView.UpdateCover(_currentCoverFilePath);
                }
                _nowPlayingView.SetLyrics(_currentLyrics, _showTranslation);
                _nowPlayingView.SetLyricMatchedState(IsCurrentSongLyricMatched(song));
                UpdateLyricMatchButtonHighlight();
                if (_isCommentViewActive)
                {
                    _songCommentView.SetSong(song);
                    UpdateCommentTitle();
                }
            });
        }
        else
        {
            if (IsStale()) return;

            Application.Invoke(() =>
            {
                if (IsStale()) return;
                _controlBar.UpdateStatus($"[无法播放] {song.Title} - {song.Artist} (无可用音源或需 VIP，1.5秒后自动跳过)");
                _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier));
                _nowPlayingView.SetSong(song, AudioQualityHelper.GetBadge(_actualQualityTier));
            });

            if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
            {
                _standaloneWebServer.IsPlaying = false;
                _standaloneWebServer.BroadcastState("pause");
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(1500).ConfigureAwait(false);
                if (IsStale()) return;
                Application.Invoke(async () =>
                {
                    if (IsStale()) return;
                    if (_activeSong?.Mid == song.Mid)
                    {
                        if (IsRadioModeActive)
                        {
                            await PlayNextRadioTrackAsync();
                        }
                        else
                        {
                            await PlayNextInCurrentListAsync(isAutoPlayback: true);
                        }
                    }
                });
            });
        }

        Application.Invoke(() =>
        {
            if (IsStale()) return;
            RefreshLyricListView();
            BroadcastConnectLyrics();
        });

        // 启动后台预热下一首曲目的音源与封面
        _ = Task.Run(PrefetchNextSongAsync);
    }


    private void UpdatePlayerStatus()
    {
        if (_activeSong == null)
        {
            _controlBar.SetCurrentSong(null);
            _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier));
            _controlBar.UpdateVolume(_player.Volume, _player.Volume == 0);
            _controlBar.UpdatePlayingState(false);
            _mprisService.UpdatePlaybackStatus(false);
            return;
        }

        _controlBar.SetCurrentSong(_activeSong);
        _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_actualQualityTier));
        _controlBar.UpdateVolume(_player.Volume, _player.Volume == 0);
        bool isPlaying = _isTuiAudioDisabled ? _isWebPlaying : _player.IsPlaying;
        if (_wasPlayingForStreamReport && !isPlaying && _activeSong != null)
        {
            TryReportPlayStreamChunk(_activeSong, isPauseEvent: true);
        }
        _wasPlayingForStreamReport = isPlaying;
        _controlBar.UpdatePlayingState(isPlaying);
        _mprisService.UpdatePlaybackStatus(isPlaying);
        if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
        {
            _standaloneWebServer.IsPlaying = isPlaying;
        }
        BroadcastConnectPlayerState();
        BroadcastConnectQueueState();
    }

    private void AdjustVolume(int delta)
    {
        var newVol = Math.Clamp(_player.Volume + delta, 0, 100);
        _player.SetVolume(newVol);
        if (newVol > 0)
        {
            _preMuteVolume = newVol;
        }
        UserSession.Current.Volume = newVol;
        UserSession.Current.Save();
        _controlBar.UpdateVolume(newVol, newVol == 0);
        _mprisService.UpdateVolume(newVol);
    }

    private void ToggleMute()
    {
        if (_player.Volume > 0)
        {
            _preMuteVolume = _player.Volume;
            _player.SetVolume(0);
            UserSession.Current.Volume = 0;
            UserSession.Current.Save();
            _controlBar.UpdateVolume(0, true);
            _mprisService.UpdateVolume(0);
        }
        else
        {
            var restoreVol = _preMuteVolume > 0 ? _preMuteVolume : 80;
            _player.SetVolume(restoreVol);
            UserSession.Current.Volume = restoreVol;
            UserSession.Current.Save();
            _controlBar.UpdateVolume(restoreVol, false);
            _mprisService.UpdateVolume(restoreVol);
        }
    }

    private void UpdateProgress(double currentSec)
    {
        if (_activeSong == null) return;

        // 若曲目总时长原本未知（如未缓存的 WebDAV 流媒体），当底层 GStreamer 探测到真实流时长后动态回填
        if (_activeSong.Duration <= 0 && _player.TotalDurationSeconds > 0)
        {
            _activeSong.Duration = (int)Math.Round(_player.TotalDurationSeconds);
            if (_standaloneWebServer != null)
            {
                _standaloneWebServer.TotalDurationSeconds = _activeSong.Duration;
            }
            _mprisService.UpdateSong(_activeSong);
        }

        // 累计真实物理播放时长：仅在播放状态、进度向前自然推移（排除拖拽快进/跳跃）时累加
        if (_player.IsPlaying && currentSec > _lastProgressSec)
        {
            double delta = currentSec - _lastProgressSec;
            if (delta > 0 && delta <= 1.5)
            {
                _accumulatedPlaySeconds += delta;
            }
        }
        _lastProgressSec = currentSec;

        // 真实收听满 30 秒物理时长门限检测（或超短音频收听超 80%）
        if (!_hasTriggeredCacheForCurrentSong && !_activeSong.IsLocal)
        {
            bool reachThreshold = _accumulatedPlaySeconds >= 30.0 ||
                (_activeSong.Duration > 0 && _activeSong.Duration < 30.0 && _accumulatedPlaySeconds >= _activeSong.Duration * 0.8);
            if (reachThreshold)
            {
                _hasTriggeredCacheForCurrentSong = true;
                TriggerBackgroundCacheForSong(_activeSong, _currentCacheSessionId, _cachingCts?.Token ?? CancellationToken.None);
            }
        }

        // 云端最近播放上报：单曲 >= 5s，歌单/专辑上下文 >= 15s 独立解耦触发
        if (!_activeSong.IsLocal && !_activeSong.IsWebDav && UserSession.Current.IsLoggedIn)
        {
            if (!_hasReportedCurrentSong && _accumulatedPlaySeconds >= 5.0)
            {
                _hasReportedCurrentSong = true;
                var songToReport = _activeSong;
                Task.Run(() => MusicApi.ReportRecentSongAsync(songToReport, CancellationToken.None));
            }

            if (!_hasReportedCurrentContext && _accumulatedPlaySeconds >= 15.0)
            {
                var srcCtx = PlaybackQueueService.Instance.SourceContext;
                if (srcCtx is PlaybackSourceContext.Playlist pCtx)
                {
                    _hasReportedCurrentContext = true;
                    Task.Run(() => MusicApi.ReportRecentPlaylistAsync(pCtx.Id, pCtx.Title, CancellationToken.None));
                }
                else if (srcCtx is PlaybackSourceContext.Album aCtx)
                {
                    _hasReportedCurrentContext = true;
                    string aId = aCtx.Id > 0 ? aCtx.Id.ToString() : aCtx.Mid;
                    Task.Run(() => MusicApi.ReportRecentAlbumAsync(aId, aCtx.Mid, aCtx.Title, CancellationToken.None));
                }
            }
        }

        // AOD 后台息屏模式：仅在后台同步 D-Bus 位置与防抖持久化，不触发前台界面控件重绘
        if (_isAodMode)
        {
            _mprisService.UpdatePosition(currentSec, _activeSong.Duration);
            UserSession.Current.LastPlaybackPositionSeconds = currentSec;
            UserSession.Current.LastPlayedSong = _activeSong;
            if (Environment.TickCount64 - _lastProgressSaveTick > 15000)
            {
                _lastProgressSaveTick = Environment.TickCount64;
                UserSession.SaveDebounced();
            }

            if (_connectServer != null && _connectServer.IsRunning && _connectServer.ConnectedCount > 0)
            {
                if (Environment.TickCount64 - _lastConnectBroadcastTick > 500)
                {
                    _lastConnectBroadcastTick = Environment.TickCount64;
                    BroadcastConnectPlayerState();
                }
            }
            return;
        }

        var cur = TimeSpan.FromSeconds(currentSec);
        var total = TimeSpan.FromSeconds(Math.Max(0, _activeSong.Duration));
        var progressPercent = _activeSong.Duration > 0 ? Math.Clamp(currentSec / _activeSong.Duration, 0, 1) : 0;

        _controlBar.UpdateProgress(cur, total, progressPercent);
        _mprisService.UpdatePosition(currentSec, _activeSong.Duration);

        // 同步推送播放进度与状态给移动端 App
        if (_connectServer != null && _connectServer.IsRunning && _connectServer.ConnectedCount > 0)
        {
            if (Environment.TickCount64 - _lastConnectBroadcastTick > 400)
            {
                _lastConnectBroadcastTick = Environment.TickCount64;
                BroadcastConnectPlayerState();
            }
        }

        UserSession.Current.LastPlaybackPositionSeconds = currentSec;
        UserSession.Current.LastPlayedSong = _activeSong;
        if (Environment.TickCount64 - _lastProgressSaveTick > 15000)
        {
            _lastProgressSaveTick = Environment.TickCount64;
            UserSession.SaveDebounced();
        }
    }

    /// <summary>
    /// 收听满 30 秒后异步启动后台持久化落盘缓存
    /// </summary>
    private void TriggerBackgroundCacheForSong(Song song, long session, CancellationToken ct)
    {
        if (song.IsLocal) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (ct.IsCancellationRequested || session != Interlocked.Read(ref _currentCacheSessionId)) return;

                if (song.IsWebDav && !string.IsNullOrEmpty(song.WebDavHref))
                {
                    var server = WebDavService.GetActiveServer();
                    if (server != null)
                    {
                        var localCache = WebDavService.GetLocalCachePath(server, song.WebDavHref);
                        if (!File.Exists(localCache) || new FileInfo(localCache).Length <= 4096)
                        {
                            AppLogger.Info("MainWindow.Playback", $"[30s收听达成] 启动后台持久化缓存 WebDAV 曲目: {song.Title}");
                            var downloadedPath = await WebDavService.GetOrDownloadAudioAsync(server, song.WebDavHref, null, ct).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(downloadedPath) && File.Exists(downloadedPath))
                            {
                                WebDavService.EnrichSongMetadata(server, song, downloadedPath);
                            }
                        }
                    }
                }
                else if (!string.IsNullOrEmpty(song.Mid))
                {
                    var cachedPath = AudioCacheService.GetCachedAudioPath(song.Mid, _actualQualityTier);
                    if (string.IsNullOrEmpty(cachedPath) || !File.Exists(cachedPath))
                    {
                        if (!string.IsNullOrEmpty(_lastResolvedPlayUrl) && _lastResolvedPlayUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            AppLogger.Info("MainWindow.Playback", $"[30s收听达成] 启动后台持久化缓存在线曲目: {song.Title} ({_actualQualityTier})");
                            await AudioCacheService.CacheAudioAsync(song.Mid, _actualQualityTier, _lastResolvedPlayUrl, ct).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 切歌取消正常
            }
            catch (Exception ex)
            {
                AppLogger.Warn("MainWindow.Playback", $"Background caching task failed for {song.Title}: {ex.Message}");
            }
        }, ct);
    }


    private async Task CycleQualityTierAsync(bool allowHiRes = false)
    {
        if (_activeSong != null && (_activeSong.IsLocal || _activeSong.IsWebDav))
        {
            return;
        }

        // Web 端使用单按钮循环全部支持的在线音质。
        var currentIndex = AudioQualityHelper.GetSelectionIndex(_preferredQualityTier);
        if (currentIndex < 0) currentIndex = 0;
        var nextTier = AudioQualityHelper.SelectionOrder[(currentIndex + 1) % AudioQualityHelper.SelectionOrder.Count];
        await SwitchQualityTierAsync(nextTier);
    }

    private async Task SwitchQualityTierAsync(AudioQualityTier newTier)
    {
        _preferredQualityTier = newTier;
        UserSession.Current.PreferredQuality = AudioQualityHelper.GetBadge(newTier);
        UserSession.Current.Save();

        if (_activeSong != null && !_activeSong.IsPureLocalOrWebDav)
        {
            double currentPos = _isTuiAudioDisabled ? _webVirtualPosition : _player.CurrentPositionSeconds;
            var (url, quality, actualTier) = await MusicApi.GetPlayUrlForTierAsync(_activeSong.Mid, _activeSong.EffectiveMediaMid, newTier);
            if (!string.IsNullOrEmpty(url))
            {
                _actualQualityTier = actualTier;
                if (!_currentAvailableTiers.Contains(actualTier))
                {
                    _currentAvailableTiers.Add(actualTier);
                }
                _activeSong.Quality = quality;
                if (!_isTuiAudioDisabled)
                {
                    var sourceChannels = actualTier == AudioQualityTier.Atmos ? 6 : 2;
                    ApplyCurrentLoudnessGain(_activeSong, actualTier);
                    await _player.PlayAsync(url, _activeSong.Duration, currentPos, sourceChannels);
                }
                Application.Invoke(() =>
                {
                    _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(actualTier));
                    _nowPlayingView.SetSong(_activeSong, AudioQualityHelper.GetBadge(actualTier));
                    UpdatePlayerStatus();
                });
                _currentPlayUrl = url;
                if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
                {
                    _standaloneWebServer.CurrentPlayUrl = url;
                    _standaloneWebServer.ActualQualityTier = actualTier;
                    _standaloneWebServer.PreferredQualityTier = _preferredQualityTier;
                    _standaloneWebServer.CurrentPositionSeconds = currentPos;
                    _standaloneWebServer.BroadcastState("play");
                }
                BroadcastConnectPlayerState();
            }
        }
        else
        {
            Application.Invoke(() =>
            {
                _controlBar.UpdateQuality(AudioQualityHelper.GetBadge(_preferredQualityTier));
            });
            if (_standaloneWebServer != null && _standaloneWebServer.IsRunning)
            {
                _standaloneWebServer.PreferredQualityTier = _preferredQualityTier;
                _standaloneWebServer.ActualQualityTier = _preferredQualityTier;
                _standaloneWebServer.BroadcastState("quality_change");
            }
        }
    }

    private async Task PrefetchNextSongAsync()
    {
        try
        {
            // 延迟 2.5 秒，避免与当前歌曲的音源解码、歌词拉取争抢网络
            await Task.Delay(2500).ConfigureAwait(false);

            Song? nextSong = null;
            if (IsRadioModeActive)
            {
                nextSong = _radioService.PeekNextRadioTrack();
            }
            else
            {
                nextSong = PlaybackQueueService.Instance.PeekNextSong();
            }

            if (nextSong != null)
            {
                _ = TerminalImageHelper.EnsureSongCoverAsync(nextSong);
            }
            if (!IsRadioModeActive)
            {
                var prevSong = PlaybackQueueService.Instance.PeekPrevSong();
                if (prevSong != null)
                {
                    _ = TerminalImageHelper.EnsureSongCoverAsync(prevSong);
                }
            }

            if (nextSong != null && !nextSong.IsLocal && !string.IsNullOrEmpty(nextSong.Mid))
            {
                // 如果本地已有音频缓存，无需网络预热
                var cached = AudioCacheService.GetCachedAudioPath(nextSong.Mid, _preferredQualityTier);
                if (!string.IsNullOrEmpty(cached)) return;

                // 预解析下一首音源链接并缓存
                var cacheKey = $"{nextSong.Mid}_{(int)_preferredQualityTier}";
                lock (s_prefetchLock)
                {
                    if (s_prefetchedPlayUrls.TryGetValue(cacheKey, out var item) && item.ExpireAt > DateTimeOffset.UtcNow)
                    {
                        return;
                    }
                }

                var (url, quality, actualTier, _, expiresAtMs) = await MusicApi.GetPlayUrlDetailForTierAsync(nextSong.Mid, nextSong.EffectiveMediaMid, _preferredQualityTier).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(url))
                {
                    var defaultExpireAt = DateTimeOffset.UtcNow.AddMinutes(20);
                    var expireAt = expiresAtMs > 0
                        ? DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMs)
                        : defaultExpireAt;
                    if (expireAt > defaultExpireAt)
                    {
                        expireAt = defaultExpireAt;
                    }
                    lock (s_prefetchLock)
                    {
                        s_prefetchedPlayUrls[cacheKey] = new PrefetchedPlayInfo(url, quality, actualTier, expireAt);
                    }
                    AppLogger.Info("MainWindow", $"Prefetched next track audio URL successfully: {nextSong.Title} ({actualTier})");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("MainWindow", $"PrefetchNextSongAsync exception: {ex.Message}");
        }
    }

    private void TryReportPlayStreamChunk(Song? song, bool isPauseEvent)
    {
        if (song == null || song.IsLocal || song.IsWebDav || song.Id <= 0 || !UserSession.Current.IsLoggedIn)
        {
            return;
        }

        double unreportedSec = _accumulatedPlaySeconds - _reportedPlaySeconds;
        int deltaSec = (int)Math.Floor(unreportedSec);
        if (deltaSec < 5)
        {
            return;
        }

        long nowTick = Environment.TickCount64;
        if (isPauseEvent && nowTick - _lastPlayStreamReportTick < 10000)
        {
            return;
        }

        _reportedPlaySeconds += deltaSec;
        _lastPlayStreamReportTick = nowTick;
        Interlocked.Add(ref _localReportedSecondsSinceLastAudit, deltaSec);
        ListeningFootprintCacheService.RecordLocalReportDelta(deltaSec);

        long songId = song.Id;
        long durationMs = Math.Max(0L, (long)song.Duration * 1000L);
        long playTimeMs = Math.Max(0L, (long)deltaSec * 1000L);
        long singerId = song.Singers.FirstOrDefault(s => s.Id > 0)?.Id ?? 0L;
        List<string> coSingers =
        [
            .. song.Singers
                .Select(s => s.Name?.Trim() ?? "")
                .Where(name => !string.IsNullOrEmpty(name))
                .Distinct(StringComparer.Ordinal)
        ];
        if (coSingers.Count == 0 && !string.IsNullOrWhiteSpace(song.Artist))
        {
            coSingers.Add(song.Artist.Trim());
        }
        int playMode = PlaybackQueueService.Instance.Mode switch
        {
            PlaybackMode.Shuffle => 2,
            PlaybackMode.SingleLoop => 3,
            _ => 1
        };
        bool listenTogether = ListenTogetherManager.Instance.IsInRoom;
        AudioQualityTier qualityTier = _actualQualityTier;
        var scene = new PlayReportScene(ScreenOn: true, AppIn: true, AppTimeSec: deltaSec, PlayPageTimeSec: deltaSec);

        _ = Task.Run(() => MusicApi.ReportPlayStreamAsync(
            songId: songId,
            durationMs: durationMs,
            playTimeMs: playTimeMs,
            songMid: song.Mid,
            singerId: singerId,
            coSingers: coSingers,
            playMode: playMode,
            listenTogether: listenTogether,
            qualityTier: qualityTier,
            scene: scene,
            ct: CancellationToken.None));
    }

    private void StartStreamAuditLoop()
    {
        _streamAuditCts?.Cancel();
        _streamAuditCts?.Dispose();
        _streamAuditCts = new CancellationTokenSource();
        var ct = _streamAuditCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(10000, ct).ConfigureAwait(false);
                if (UserSession.Current.IsLoggedIn)
                {
                    var initStats = await MusicApi.GetListeningStatsAsync(ct).ConfigureAwait(false);
                    if (initStats != null)
                    {
                        _lastAuditedCloudTodaySec = initStats.TodayListenTimeSec;
                    }
                }
            }
            catch (OperationCanceledException) { return; }
            catch { }

            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(3));
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
                    await AuditPlayStreamHealthAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    AppLogger.Debug("MainWindow.Playback", $"StreamAudit loop exception: {ex.Message}");
                }
            }
        }, ct);
    }

    private async Task AuditPlayStreamHealthAsync(CancellationToken ct)
    {
        if (!UserSession.Current.IsLoggedIn)
        {
            return;
        }

        int reportedDelta = Interlocked.Exchange(ref _localReportedSecondsSinceLastAudit, 0);
        if (reportedDelta < 15)
        {
            Interlocked.Add(ref _localReportedSecondsSinceLastAudit, reportedDelta);
            return;
        }

        try
        {
            var stats = await MusicApi.GetListeningStatsAsync(ct).ConfigureAwait(false);
            if (stats == null)
            {
                Interlocked.Add(ref _localReportedSecondsSinceLastAudit, reportedDelta);
                return;
            }

            int cloudToday = stats.TodayListenTimeSec;
            if (_lastAuditedCloudTodaySec > 0)
            {
                int cloudIncrement = cloudToday - _lastAuditedCloudTodaySec;
                if (cloudIncrement <= 0)
                {
                    var rotated = DeviceReportService.RotateDeviceProfile();
                    AppLogger.Warn("MainWindow.Playback", $"Stream audit: cloud increased {cloudIncrement}s despite {reportedDelta}s reported locally. Rotated profile to {rotated.Model} ({rotated.AndroidId})");
                }
                else
                {
                    AppLogger.Debug("MainWindow.Playback", $"Stream audit passed: cloud increased +{cloudIncrement}s (local reported {reportedDelta}s).");
                }
            }

            _lastAuditedCloudTodaySec = cloudToday;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Debug("MainWindow.Playback", $"AuditPlayStreamHealthAsync failed: {ex.Message}");
            Interlocked.Add(ref _localReportedSecondsSinceLastAudit, reportedDelta);
        }
    }
}
