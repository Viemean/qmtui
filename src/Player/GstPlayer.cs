using System.Globalization;
using System.Runtime.InteropServices;
using QmTui.Utils;

namespace QmTui.Player;

public sealed partial class GstPlayer : IPlayer
{
    private const string LibGst = "libgstreamer-1.0.so.0";

    private const int GST_STATE_NULL = 1;
    private const int GST_STATE_READY = 2;
    private const int GST_STATE_PAUSED = 3;
    private const int GST_STATE_PLAYING = 4;
    private const int GST_FORMAT_TIME = 3;
    private const int GST_SEEK_FLAGS = 1 | 2; // GST_SEEK_FLAG_FLUSH | GST_SEEK_FLAG_ACCURATE

    private const int GST_MESSAGE_EOS = 1;
    private const int GST_MESSAGE_ERROR = 2;
    private const int GST_MESSAGE_WARNING = 4;
    private const int GST_MESSAGE_BUFFERING = 1 << 5; // 32

    private nint _pipeline;
    private readonly Lock _lock = new();
    private bool _disposed;
    private bool _playbackFinishedTriggered;
    private double _lastSeekTarget = -1;
    private long _lastSeekTimestamp;

    private string? _currentPlayUrl;
    private int _currentSourceChannels = 2;
    private float _loudnessLinearGain = 1.0f;
    private string? _activeAudioFilterDesc;
    private double _lastHealthyPosition;
    private int _watchdogStallCount;
    private int _retryCount;
    private bool _isRecovering;
    private CancellationTokenSource? _fadeCts;
    private readonly SemaphoreSlim _loopSignal = new(0, 1);
    private readonly CancellationTokenSource _disposeCts = new();

    private void WakePollingLoop()
    {
        if (_loopSignal.CurrentCount == 0)
        {
            try { _loopSignal.Release(); } catch { }
        }
    }

    public bool IsAvailable => _pipeline != 0;
    public bool IsPlaying { get; private set; }
    public double CurrentPositionSeconds { get; private set; }
    public double TotalDurationSeconds { get; private set; }
    public int Volume { get; private set; } = 80;

    public event Action<double>? PositionUpdated;
    public event Action? PlaybackFinished;

    /// <summary>
    /// 初始化 GStreamer 原生运行库与 playbin3 解码管道。
    /// </summary>
    public void Initialize()
    {
        try
        {
            GstNativeResolver.EnsureRegistered();

            // 若用户未显式指定 GST_AUDIO_SINK，且处于 Linux 环境下，预设抗抖动环境变量以防底层 autoaudiosink 派生未捕获
            if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GST_AUDIO_SINK")))
            {
                Environment.SetEnvironmentVariable("GST_AUDIO_SINK", "pulsesink buffer-time=200000 latency-time=50000 client-name=\"qmtui\"");
            }

            gst_init(0, 0);
            AppLogger.Info("GstPlayer", "GStreamer initialized successfully (in-process)");
            _ = GstAudioDownmix.HasRgLimiter();

            lock (_lock)
            {
                _pipeline = gst_element_factory_make("playbin", "qmtui_playbin");
                if (_pipeline != 0)
                {
                    // 仅启用 GST_PLAY_FLAG_AUDIO (2) | GST_PLAY_FLAG_SOFT_VOLUME (16) = 18
                    // 关闭 GST_PLAY_FLAG_VIDEO (1)，避免音频内嵌封面被当做视频流解码并分配视频帧缓冲区
                    gst_util_set_object_arg(_pipeline, "flags", "18");

                    // 将 video-sink 与 text-sink 绑定至 fakesink，避免隐式视频呈现管道创建
                    var videoFakesink = gst_element_factory_make("fakesink", "qmtui_video_fakesink");
                    if (videoFakesink != 0)
                    {
                        SetElementProperty(_pipeline, "video-sink", videoFakesink);
                    }

                    var textFakesink = gst_element_factory_make("fakesink", "qmtui_text_fakesink");
                    if (textFakesink != 0)
                    {
                        SetElementProperty(_pipeline, "text-sink", textFakesink);
                    }

                    // 限制流媒体内部缓冲队列上限为 2MB，防止 WebDAV 大音频无节制全部解压进 RAM
                    gst_util_set_object_arg(_pipeline, "buffer-size", "2097152");

                    ConfigureAudioSink(_pipeline);
                    SetVolume(Volume);
                    AppLogger.Info("GstPlayer", "GStreamer playbin pipeline created (audio-only, video disabled, buffer-size=2MB)");
                }
                else
                {
                    AppLogger.Error("GstPlayer", "Failed to create GStreamer playbin pipeline");
                }
            }

            if (_pipeline != 0)
            {
                Task.Run(PollingLoopAsync);
            }
        }
        catch (DllNotFoundException dllEx)
        {
            if (OperatingSystem.IsWindows())
            {
                AppLogger.Warn("GstPlayer", $"GStreamer 动态库 {LibGst} 加载失败或缺少依赖：{dllEx.Message}。若系统未安装 Visual C++ 2015-2022 运行库，请前往微软官方下载安装：https://aka.ms/vc14/vc_redist.x64.exe");
            }
            else
            {
                AppLogger.Warn("GstPlayer", $"当前系统未找到 GStreamer 动态库 {LibGst}：{dllEx.Message}");
            }
            _pipeline = 0;
        }
        catch (Exception ex)
        {
            AppLogger.Error("GstPlayer", "Exception during GStreamer initialization", ex);
            _pipeline = 0;
        }
    }

    /// <summary>
    /// 加载音频媒体流并驱动底层 GStreamer 管道进入播放状态。
    /// </summary>
    /// <param name="url">音频绝对文件路径或 HTTP/HTTPS 流地址。</param>
    /// <param name="duration">预估音频总时长（秒）。</param>
    /// <param name="startPosition">起播起始偏移量（秒）。</param>
    /// <param name="sourceChannels">音源声道数提示（默认 2，立体声；5.1 环绕声传入 6）。</param>
    public async Task PlayAsync(string url, double duration, double startPosition = 0, int sourceChannels = 2)
    {
        // 若当前正在发声，先执行 100ms 软淡出以消除爆音
        if (IsPlaying && !_isRecovering && Volume > 0)
        {
            await FadeOutAsync(100).ConfigureAwait(false);
        }

        var effectiveChannels = GstAudioDownmix.ResolveEffectiveSourceChannels(url, sourceChannels);
        string? desiredFilterDesc = null;
        if (effectiveChannels > 2)
        {
            var outputChannels = GstAudioDownmix.ProbeDefaultOutputChannels();
            desiredFilterDesc = GstAudioDownmix.BuildFilterDescription(
                effectiveChannels,
                outputChannels,
                GstAudioDownmix.HasRgLimiter());
        }

        lock (_lock)
        {
            if (_disposed || _pipeline == 0) return;

            _currentPlayUrl = url;
            _currentSourceChannels = effectiveChannels;
            TotalDurationSeconds = duration;
            CurrentPositionSeconds = startPosition;
            _lastHealthyPosition = startPosition;
            IsPlaying = true;
            WakePollingLoop();
            _playbackFinishedTriggered = false;
            if (!_isRecovering)
            {
                _retryCount = 0;
                _watchdogStallCount = 0;
            }

            // 停掉前一段播放
            gst_element_set_state(_pipeline, GST_STATE_NULL);

            // 按当前音源与输出设备声道动态切换多声道下混/限幅滤镜
            ApplyAudioFilterLocked(desiredFilterDesc);

            // 确保维持纯音频 flags 与缓冲限额
            gst_util_set_object_arg(_pipeline, "flags", "18");
            gst_util_set_object_arg(_pipeline, "buffer-size", "2097152");

            // 配置新音频流 URL 与初始音量（若为本地路径则转为 file:// 规范 URI）
            var playUri = url;
            if (!url.Contains("://") && File.Exists(url))
            {
                playUri = new Uri(Path.GetFullPath(url)).AbsoluteUri;
            }
            gst_util_set_object_arg(_pipeline, "uri", playUri);

            // 先以 0 音量启动播放，随后软淡入
            gst_util_set_object_arg(_pipeline, "volume", "0.00");
            gst_element_set_state(_pipeline, GST_STATE_PLAYING);
            AppLogger.Info("GstPlayer", $"Playback started for URL: {url}");

            if (startPosition > 0.5)
            {
                var seekNs = (long)(startPosition * 1_000_000_000.0);
                _ = Task.Run(async () =>
                {
                    bool seekSuccess = false;
                    for (int attempt = 0; attempt < 15; attempt++)
                    {
                        await Task.Delay(attempt == 0 ? 30 : 60).ConfigureAwait(false);
                        lock (_lock)
                        {
                            if (_disposed || _pipeline == 0 || _currentPlayUrl != url)
                            {
                                return;
                            }

                            gst_element_get_state(_pipeline, out int state, out _, 0);
                            if (state >= GST_STATE_PAUSED)
                            {
                                seekSuccess = gst_element_seek_simple(_pipeline, GST_FORMAT_TIME, GST_SEEK_FLAGS, seekNs);
                                if (seekSuccess)
                                {
                                    AppLogger.Info("GstPlayer", $"Direct start position seeked to: {startPosition:F1}s on attempt {attempt + 1}");
                                    break;
                                }
                            }
                        }
                    }

                    if (!seekSuccess)
                    {
                        AppLogger.Warn("GstPlayer", $"Direct start position seek to {startPosition:F1}s failed after attempts");
                    }
                });
            }
        }

        // 启动 120ms 软淡入
        StartFadeIn(Volume, 120);
    }

    /// <summary>
    /// 切换 GStreamer 管道状态（PAUSED 与 PLAYING 相互切换）。
    /// </summary>
    public Task TogglePauseAsync()
    {
        lock (_lock)
        {
            if (_disposed || _pipeline == 0) return Task.CompletedTask;

            if (IsPlaying)
            {
                gst_element_set_state(_pipeline, GST_STATE_PAUSED);
                IsPlaying = false;
                AppLogger.Info("GstPlayer", "Playback paused");
            }
            else
            {
                gst_element_set_state(_pipeline, GST_STATE_PLAYING);
                IsPlaying = true;
                WakePollingLoop();
                AppLogger.Info("GstPlayer", "Playback resumed");
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 软淡出并重置 GStreamer 管道状态至 NULL，清理缓冲与看门狗计数。
    /// </summary>
    public async Task StopAsync()
    {
        if (IsPlaying && Volume > 0)
        {
            await FadeOutAsync(100).ConfigureAwait(false);
        }

        lock (_lock)
        {
            if (_disposed || _pipeline == 0) return;

            gst_element_set_state(_pipeline, GST_STATE_NULL);
            IsPlaying = false;
            CurrentPositionSeconds = 0;
            _lastHealthyPosition = 0;
            _playbackFinishedTriggered = false;
            _watchdogStallCount = 0;
            _retryCount = 0;
            AppLogger.Info("GstPlayer", "Playback stopped");
        }
    }

    /// <summary>
    /// 跳转播放进度至指定秒数（具备 200ms 防抖与重复定位抑制）。
    /// </summary>
    /// <param name="seconds">跳转目标时间位置（秒）。</param>
    public Task SeekAsync(double seconds)
    {
        lock (_lock)
        {
            if (_disposed || _pipeline == 0) return Task.CompletedTask;

            var target = Math.Clamp(seconds, 0, TotalDurationSeconds > 0 ? TotalDurationSeconds : 3600);
            // 防抖与重复定位抑制：忽略 200ms 内针对同一时间位置（差值小于 0.2s）的连续重复 Seek，防止音频回声
            if (Math.Abs(target - _lastSeekTarget) < 0.2 && Environment.TickCount64 - _lastSeekTimestamp < 200)
            {
                return Task.CompletedTask;
            }
            _lastSeekTarget = target;
            _lastSeekTimestamp = Environment.TickCount64;

            CurrentPositionSeconds = target;
            _lastHealthyPosition = CurrentPositionSeconds;
            _watchdogStallCount = 0;
            if (TotalDurationSeconds > 0 && CurrentPositionSeconds < TotalDurationSeconds - 1.0)
            {
                _playbackFinishedTriggered = false;
            }
            var seekNs = (long)(CurrentPositionSeconds * 1_000_000_000.0);
            var ok = gst_element_seek_simple(_pipeline, GST_FORMAT_TIME, GST_SEEK_FLAGS, seekNs);
            AppLogger.Info("GstPlayer", $"Seek to {CurrentPositionSeconds:F1}s result: {ok}");
        }

        PositionUpdated?.Invoke(CurrentPositionSeconds);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 设置底层音频管线输出音量百分比。
    /// </summary>
    /// <param name="vol">音量值（0 到 100）。</param>
    public void SetVolume(int vol)
    {
        Volume = Math.Clamp(vol, 0, 100);
        lock (_lock)
        {
            ApplyEffectiveVolumeLocked();
        }
    }

    /// <summary>
    /// 更新响度均衡线性增益倍数。
    /// </summary>
    /// <param name="linearGain">线性增益倍数。</param>
    public void SetLoudnessGain(float linearGain)
    {
        var clamped = float.IsFinite(linearGain) && linearGain > 0f ? Math.Clamp(linearGain, 0.01f, 4.0f) : 1.0f;
        lock (_lock)
        {
            _loudnessLinearGain = clamped;
            ApplyEffectiveVolumeLocked();
        }
    }

    private double GetEffectiveVolumeLocked(int volumePercent)
    {
        var effectiveGain = _currentSourceChannels > 2 ? 1.0 : _loudnessLinearGain;
        return Math.Clamp((volumePercent / 100.0) * effectiveGain, 0.0, 10.0);
    }

    private void ApplyEffectiveVolumeLocked()
    {
        if (!_disposed && _pipeline != 0)
        {
            var volStr = GetEffectiveVolumeLocked(Volume).ToString("F3", CultureInfo.InvariantCulture);
            gst_util_set_object_arg(_pipeline, "volume", volStr);
        }
    }

    private async Task FadeOutAsync(int durationMs = 120)
    {
        try
        {
            _fadeCts?.Cancel();
            _fadeCts = new CancellationTokenSource();
            var ct = _fadeCts.Token;

            if (_pipeline == 0 || !IsPlaying || Volume <= 0) return;

            int steps = 6;
            int stepDelay = Math.Max(10, durationMs / steps);
            double currentVol;
            lock (_lock)
            {
                currentVol = GetEffectiveVolumeLocked(Volume);
            }

            for (int i = steps - 1; i >= 0; i--)
            {
                if (ct.IsCancellationRequested) break;
                lock (_lock)
                {
                    if (_disposed || _pipeline == 0) return;
                    double stepVol = currentVol * (i / (double)steps);
                    gst_util_set_object_arg(_pipeline, "volume", stepVol.ToString("F3", CultureInfo.InvariantCulture));
                }
                await Task.Delay(stepDelay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppLogger.Warn("GstPlayer", $"fade-out error: {ex.Message}"); }
    }

    private void StartFadeIn(int targetVolume, int durationMs = 120)
    {
        if (_pipeline == 0 || targetVolume <= 0) return;

        _fadeCts?.Cancel();
        _fadeCts = new CancellationTokenSource();
        var ct = _fadeCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                int steps = 6;
                int stepDelay = Math.Max(10, durationMs / steps);
                for (int i = 1; i <= steps; i++)
                {
                    await Task.Delay(stepDelay, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) break;
                    lock (_lock)
                    {
                        if (_disposed || _pipeline == 0 || !IsPlaying) return;
                        double stepVol = GetEffectiveVolumeLocked(targetVolume) * (i / (double)steps);
                        gst_util_set_object_arg(_pipeline, "volume", stepVol.ToString("F3", CultureInfo.InvariantCulture));
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppLogger.Warn("GstPlayer", $"fade-in error: {ex.Message}"); }
        });
    }

    private void TriggerWatchdogRecovery()
    {
        if (_isRecovering || _disposed || !IsPlaying) return;

        if (string.IsNullOrEmpty(_currentPlayUrl) || !_currentPlayUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_retryCount >= 3)
        {
            AppLogger.Error("GstPlayer", "Watchdog recovery exhausted (3 attempts failed), triggering PlaybackFinished to skip track");
            _retryCount = 0;
            _watchdogStallCount = 0;
            PlaybackFinished?.Invoke();
            return;
        }

        _isRecovering = true;
        _retryCount++;
        int backoffSec = 1 << (_retryCount - 1); // 1s, 2s, 4s
        AppLogger.Warn("GstPlayer", $"Watchdog initiated reconnect attempt {_retryCount}/3 from {_lastHealthyPosition:F1}s after {backoffSec}s backoff");

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(backoffSec * 1000).ConfigureAwait(false);
                if (!_disposed && IsPlaying && !string.IsNullOrEmpty(_currentPlayUrl))
                {
                    await PlayAsync(_currentPlayUrl, TotalDurationSeconds, _lastHealthyPosition, _currentSourceChannels).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("GstPlayer", "Watchdog reconnect encountered exception", ex);
            }
            finally
            {
                _isRecovering = false;
                _watchdogStallCount = 0;
            }
        });
    }

    private async Task PollingLoopAsync()
    {
        while (!_disposed && !_disposeCts.IsCancellationRequested)
        {
            int delayMs = IsPlaying ? 50 : 1000;
            try
            {
                await _loopSignal.WaitAsync(delayMs, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            if (_disposed) break;
            if (!IsPlaying || _pipeline == 0) continue;

            // 监测 GStreamer Bus 异常
            nint bus = 0;
            lock (_lock)
            {
                if (!_disposed && _pipeline != 0)
                {
                    bus = gst_element_get_bus(_pipeline);
                }
            }
            if (bus != 0)
            {
                try
                {
                    const int combinedMask = GST_MESSAGE_ERROR | GST_MESSAGE_EOS | GST_MESSAGE_BUFFERING;
                    nint msg;
                    while ((msg = gst_bus_pop_filtered(bus, combinedMask)) != 0)
                    {
                        try
                        {
                            int type = Marshal.ReadInt32(msg, 64);
                            switch (type)
                            {
                                case GST_MESSAGE_ERROR:
                                    string errorDetails = "Unknown error";
                                    try
                                    {
                                        gst_message_parse_error(msg, out nint gerr, out nint dbg);
                                        if (gerr != 0)
                                        {
                                            try
                                            {
                                                nint msgPtr = Marshal.ReadIntPtr(gerr, 8);
                                                if (msgPtr != 0)
                                                {
                                                    errorDetails = Marshal.PtrToStringUTF8(msgPtr) ?? "Unknown error";
                                                }
                                            }
                                            finally
                                            {
                                                g_error_free(gerr);
                                            }
                                        }
                                        if (dbg != 0)
                                        {
                                            try
                                            {
                                                var dbgStr = Marshal.PtrToStringUTF8(dbg);
                                                if (!string.IsNullOrEmpty(dbgStr))
                                                {
                                                    errorDetails += $" ({dbgStr})";
                                                }
                                            }
                                            finally
                                            {
                                                g_free(dbg);
                                            }
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        errorDetails = $"Failed to parse GError: {ex.Message}";
                                    }

                                    AppLogger.Warn("GstPlayer", $"Bus reported GST_MESSAGE_ERROR: {errorDetails}");
                                    TriggerWatchdogRecovery();
                                    break;

                                case GST_MESSAGE_BUFFERING:
                                    _watchdogStallCount = 0;
                                    break;

                                case GST_MESSAGE_EOS:
                                    bool shouldTrigger = false;
                                    lock (_lock)
                                    {
                                        if (!_playbackFinishedTriggered)
                                        {
                                            _playbackFinishedTriggered = true;
                                            shouldTrigger = true;
                                        }
                                    }

                                    if (shouldTrigger)
                                    {
                                        AppLogger.Info("GstPlayer", "Bus reported GST_MESSAGE_EOS, track finished");
                                        PlaybackFinished?.Invoke();
                                    }
                                    break;
                            }
                        }
                        finally
                        {
                            gst_mini_object_unref(msg);
                        }
                    }
                }
                finally
                {
                    gst_object_unref(bus);
                }
            }

            // 轮询播放进度与断点看门狗
            try
            {
                long posNs = 0;
                bool success;
                lock (_lock)
                {
                    if (_disposed || _pipeline == 0) continue;
                    success = gst_element_query_position(_pipeline, GST_FORMAT_TIME, out posNs);
                    if (TotalDurationSeconds <= 0 && gst_element_query_duration(_pipeline, GST_FORMAT_TIME, out long durNs) && durNs > 0)
                    {
                        TotalDurationSeconds = durNs / 1_000_000_000.0;
                    }
                }

                if (success && posNs >= 0)
                {
                    var sec = posNs / 1_000_000_000.0;
                    CurrentPositionSeconds = sec;

                    if (sec > _lastHealthyPosition + 0.05)
                    {
                        // 若成功推进超过 2 秒且曾经重试过，重置重试计数
                        if (sec - _lastHealthyPosition >= 2.0 && _retryCount > 0)
                        {
                            _retryCount = 0;
                        }

                        _lastHealthyPosition = sec;
                        _watchdogStallCount = 0;
                    }
                    else if (IsPlaying && TotalDurationSeconds > 0 && sec < TotalDurationSeconds - 2.0)
                    {
                        // 正在播放但进度停滞（容忍 10 秒缓冲与网络抖动）
                        _watchdogStallCount++;
                        if (_watchdogStallCount >= 200) // 200 * 50ms = 10 秒无进展
                        {
                            TriggerWatchdogRecovery();
                        }
                    }

                    PositionUpdated?.Invoke(sec);

                    if (TotalDurationSeconds > 0 && sec >= TotalDurationSeconds - 0.5)
                    {
                        bool shouldTrigger = false;
                        lock (_lock)
                        {
                            if (!_playbackFinishedTriggered)
                            {
                                _playbackFinishedTriggered = true;
                                shouldTrigger = true;
                            }
                        }

                        if (shouldTrigger)
                        {
                            PlaybackFinished?.Invoke();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("GstPlayer", $"Position query error: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            _disposeCts.Cancel();
            _disposeCts.Dispose();
            _loopSignal.Dispose();

            _fadeCts?.Cancel();
            _fadeCts?.Dispose();

            if (_pipeline != 0)
            {
                gst_element_set_state(_pipeline, GST_STATE_NULL);
                gst_object_unref(_pipeline);
                _pipeline = 0;
            }
        }
    }

    private static void ConfigureAudioSink(nint pipeline)
    {
        try
        {
            var customEnv = Environment.GetEnvironmentVariable("GST_AUDIO_SINK");
            if (!string.IsNullOrWhiteSpace(customEnv) && !customEnv.StartsWith("pulsesink", StringComparison.OrdinalIgnoreCase))
            {
                AppLogger.Info("GstPlayer", $"Using user-specified GST_AUDIO_SINK: {customEnv}");
                return;
            }

            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            // 优先配置 pulsesink 并注入抗抖动缓冲参数（200ms 缓冲与 50ms 周期，适应高负载环境）
            var sink = gst_element_factory_make("pulsesink", "qmtui_pulsesink");
            if (sink != 0)
            {
                gst_util_set_object_arg(sink, "client-name", "qmtui");
                gst_util_set_object_arg(sink, "buffer-time", "200000");
                gst_util_set_object_arg(sink, "latency-time", "50000");
                SetElementProperty(pipeline, "audio-sink", sink);
                AppLogger.Info("GstPlayer", "Custom pulsesink configured (buffer-time=200000, latency-time=50000, client-name=qmtui)");
                return;
            }

            // 备用 pipewiresink 探测
            sink = gst_element_factory_make("pipewiresink", "qmtui_pipewiresink");
            if (sink != 0)
            {
                gst_util_set_object_arg(sink, "client-name", "qmtui");
                SetElementProperty(pipeline, "audio-sink", sink);
                AppLogger.Info("GstPlayer", "Custom pipewiresink configured (client-name=qmtui)");
                return;
            }

            AppLogger.Warn("GstPlayer", "Neither pulsesink nor pipewiresink available, falling back to default autoaudiosink");
        }
        catch (Exception ex)
        {
            AppLogger.Warn("GstPlayer", $"Failed to configure custom audio-sink, fallback to default: {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GValue
    {
        public nuint Type;
        public nuint Data0;
        public nuint Data1;
    }

    private void ApplyAudioFilterLocked(string? filterDesc)
    {
        if (string.Equals(_activeAudioFilterDesc, filterDesc, StringComparison.Ordinal))
        {
            return;
        }

        if (string.IsNullOrEmpty(filterDesc))
        {
            SetElementProperty(_pipeline, "audio-filter", 0);
            _activeAudioFilterDesc = null;
            AppLogger.Debug("GstPlayer", "Audio filter cleared (passthrough)");
            return;
        }

        nint err = 0;
        var filterBin = gst_parse_bin_from_description(filterDesc, true, out err);
        if (err != 0)
        {
            g_error_free(err);
        }

        if (filterBin == 0)
        {
            AppLogger.Warn("GstPlayer", $"Failed to create audio-filter bin, falling back to passthrough: {filterDesc}");
            SetElementProperty(_pipeline, "audio-filter", 0);
            _activeAudioFilterDesc = null;
            return;
        }

        SetElementProperty(_pipeline, "audio-filter", filterBin);
        _activeAudioFilterDesc = filterDesc;
        AppLogger.Info("GstPlayer", $"Configured multichannel audio-filter: {filterDesc}");
    }

    private static void SetElementProperty(nint obj, string propertyName, nint element)
    {
        if (element != 0)
        {
            gst_object_ref_sink(element);
        }
        try
        {
            var value = new GValue();
            g_value_init(ref value, gst_element_get_type());
            try
            {
                g_value_set_object(ref value, element);
                g_object_set_property(obj, propertyName, in value);
            }
            finally
            {
                g_value_unset(ref value);
            }
        }
        finally
        {
            if (element != 0)
            {
                gst_object_unref(element);
            }
        }
    }

    private const string LibGObject = "libgobject-2.0.so.0";
    private const string LibGLib = "libglib-2.0.so.0";

    [LibraryImport(LibGst)]
    private static partial void gst_init(nint argc, nint argv);

    [LibraryImport(LibGst, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint gst_element_factory_make(string factoryname, string name);

    [LibraryImport(LibGst, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint gst_parse_bin_from_description(
        string binDescription,
        [MarshalAs(UnmanagedType.Bool)] bool ghostUnlinkedPads,
        out nint error);

    [LibraryImport(LibGst, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void gst_util_set_object_arg(nint obj, string name, string value);

    [LibraryImport(LibGst)]
    private static partial nuint gst_element_get_type();

    [LibraryImport(LibGst)]
    private static partial nint gst_object_ref_sink(nint obj);

    [LibraryImport(LibGObject)]
    private static partial nint g_value_init(ref GValue value, nuint type);

    [LibraryImport(LibGObject)]
    private static partial void g_value_set_object(ref GValue value, nint obj);

    [LibraryImport(LibGObject)]
    private static partial void g_value_unset(ref GValue value);

    [LibraryImport(LibGObject, StringMarshalling = StringMarshalling.Utf8)]
    private static partial void g_object_set_property(nint obj, string propertyName, in GValue value);

    [LibraryImport(LibGst)]
    private static partial int gst_element_set_state(nint element, int state);

    [LibraryImport(LibGst)]
    private static partial int gst_element_get_state(nint element, out int state, out int pending, ulong timeout);

    [LibraryImport(LibGst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gst_element_query_position(nint element, int format, out long cur);

    [LibraryImport(LibGst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gst_element_query_duration(nint element, int format, out long duration);

    [LibraryImport(LibGst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gst_element_seek_simple(nint element, int format, int flags, long seekPos);

    [LibraryImport(LibGst)]
    private static partial nint gst_element_get_bus(nint element);

    [LibraryImport(LibGst)]
    private static partial nint gst_bus_pop_filtered(nint bus, int message_type);

    [LibraryImport(LibGst)]
    private static partial void gst_object_unref(nint obj);

    [LibraryImport(LibGst)]
    private static partial void gst_mini_object_unref(nint obj);

    [LibraryImport(LibGst)]
    private static partial void gst_message_parse_error(nint message, out nint gerror, out nint debug);

    [LibraryImport(LibGLib)]
    private static partial void g_error_free(nint error);

    [LibraryImport(LibGLib)]
    private static partial void g_free(nint mem);
}
