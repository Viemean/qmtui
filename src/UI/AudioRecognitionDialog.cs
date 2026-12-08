using System.Diagnostics;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using QmTui.Models;
using QmTui.Services;
using QmTui.Services.AudioRecognition;
using QmTui.Utils;
using Attribute = Terminal.Gui.Drawing.Attribute;

namespace QmTui.UI;

/// <summary>
/// 听歌识曲流式交互弹窗
/// 支持系统内录与麦克风切换、多阶段流式识别
/// </summary>
public sealed class AudioRecognitionDialog : Dialog
{
    private const int MinAcrInlier = 10;
    private const long MinMicRequestGapMs = 300;

    private readonly Action<Song>? _onSongSelected;
    private CancellationTokenSource _cts = new();

    private readonly MiniCoverView _coverView;
    private readonly Label _statusLabel;
    private readonly Label _detailLabel1;
    private readonly Label _detailLabel2;
    private readonly Label _detailLabel3;
    private readonly Label _sourceLabel;
    private readonly Button _actionBtn;
    private readonly Button _sourceBtn;
    private readonly Button _preRollBtn;
    private readonly Button _cancelBtn;

    // 记忆用户选择的录音源，避免每次打开弹窗时重置
    private static AudioRecordSource s_currentSource = OperatingSystem.IsMacOS() ? AudioRecordSource.Microphone : AudioRecordSource.SystemInternal;
    private AudioRecordSource _currentSource = s_currentSource;
    private long _lastToggleTick;
    private long _lastPreRollToggleTick;
    private Song? _recognizedSong;
    private bool _isRecognized;
    private bool _isWorking;
    private bool _isDismissed;
    private AudioRecordingSession? _recordingSession;

    private static Scheme TransparentDialogScheme => MikuTheme.TransparentDialog;

    private string GetCurrentSourceButtonText()
    {
        return _currentSource == AudioRecordSource.SystemInternal ? "内录 (T)" : "麦克风 (T)";
    }

    private static string GetPreRollButtonText()
    {
        if (OperatingSystem.IsMacOS())
        {
            return "预录:不支持 (K)";
        }
        return AudioPreRollManager.IsEnabled ? "预录:开 (K)" : "预录:关 (K)";
    }

    public AudioRecognitionDialog(Action<Song>? onSongSelected, bool inLyricArea = false)
    {
        _onSongSelected = onSongSelected;
        _currentSource = OperatingSystem.IsMacOS() ? AudioRecordSource.Microphone : s_currentSource;

        AudioPreRollManager.WakeUp();

        Title = "听歌识曲";
        int dlgW = 62;
        int dlgH = 12;
        Width = dlgW;
        Height = dlgH;
        Y = Pos.Center();

        if (inLyricArea)
        {
            X = Pos.Percent(50) + Pos.Percent(25) - (dlgW / 2);
        }
        else
        {
            X = Pos.Center();
        }

        SetScheme(TransparentDialogScheme);

        _coverView = new MiniCoverView(TerminalImageHelper.ImageIdAcrCover)
        {
            X = 2,
            Y = 0,
            Width = 14,
            Height = 8,
            Visible = false
        };

        _statusLabel = new Label
        {
            Text = _currentSource == AudioRecordSource.SystemInternal
                ? "[系统内录] 音频识别中..."
                : "[麦克风] 音频识别中...",
            X = 3,
            Y = 1,
            Width = Dim.Fill(2)
        };
        _statusLabel.SetScheme(TransparentDialogScheme);

        _detailLabel1 = new Label
        {
            Text = "",
            X = 3,
            Y = 5,
            Width = Dim.Fill(2)
        };
        _detailLabel1.SetScheme(TransparentDialogScheme);

        _detailLabel2 = new Label
        {
            Text = "",
            X = 3,
            Y = 6,
            Width = Dim.Fill(2),
            Visible = false
        };
        _detailLabel2.SetScheme(TransparentDialogScheme);

        _detailLabel3 = new Label
        {
            Text = "",
            X = 3,
            Y = 7,
            Width = Dim.Fill(2),
            Visible = false
        };
        _detailLabel3.SetScheme(TransparentDialogScheme);

        _sourceLabel = new Label
        {
            Text = "",
            X = 3,
            Y = 8,
            Width = Dim.Fill(2),
            Visible = false
        };
        _sourceLabel.SetScheme(TransparentDialogScheme);

        _actionBtn = new Button
        {
            Text = "重试 (R)",
            X = 2,
            Y = Pos.AnchorEnd(1),
            NoDecorations = true,
            ShadowStyle = ShadowStyles.None
        };
        _actionBtn.SetScheme(TransparentDialogScheme);
        _actionBtn.Accepting += (s, e) => { e.Handled = true; HandleActionTriggered(); };

        _sourceBtn = new Button
        {
            Text = GetCurrentSourceButtonText(),
            X = Pos.Right(_actionBtn) + 2,
            Y = Pos.AnchorEnd(1),
            NoDecorations = true,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false
        };
        _sourceBtn.SetScheme(TransparentDialogScheme);
        _sourceBtn.KeyBindings.Clear(); // 移除按钮内置热键，统一由窗体 KeyDown 分发
        _sourceBtn.Accepting += (s, e) => { e.Handled = true; ToggleAudioSource(); };

        _preRollBtn = new Button
        {
            Text = GetPreRollButtonText(),
            X = Pos.Right(_sourceBtn) + 2,
            Y = Pos.AnchorEnd(1),
            NoDecorations = true,
            ShadowStyle = ShadowStyles.None,
            CanFocus = false
        };
        _preRollBtn.SetScheme(TransparentDialogScheme);
        _preRollBtn.KeyBindings.Clear();
        _preRollBtn.Accepting += (s, e) => { e.Handled = true; TogglePreRoll(); };

        _cancelBtn = new Button
        {
            Text = "取消 (Esc)",
            X = Pos.Right(_preRollBtn) + 2,
            Y = Pos.AnchorEnd(1),
            NoDecorations = true,
            ShadowStyle = ShadowStyles.None
        };
        _cancelBtn.SetScheme(TransparentDialogScheme);
        _cancelBtn.Accepting += (s, e) => { e.Handled = true; HandleCancel(); };

        Add(_coverView, _statusLabel, _detailLabel1, _detailLabel2, _detailLabel3, _sourceLabel, _actionBtn, _sourceBtn, _preRollBtn, _cancelBtn);

        KeyDown += (s, k) =>
        {
            if (_isDismissed)
            {
                k.Handled = true;
                return;
            }

            if (k == Key.Esc || k == Key.Q || k == Key.Q.WithShift)
            {
                k.Handled = true;
                HandleCancel();
                return;
            }

            if (k == Key.R || k == Key.R.WithShift)
            {
                k.Handled = true;
                if (_isRecognized)
                {
                    HandleActionTriggered();
                }
                else
                {
                    StartRecognitionProcess();
                }
                return;
            }

            if (k == Key.T || k == Key.T.WithShift)
            {
                k.Handled = true;
                if (!_isRecognized)
                {
                    ToggleAudioSource();
                }
                return;
            }

            if (k == Key.K || k == Key.K.WithShift)
            {
                k.Handled = true;
                if (!_isRecognized)
                {
                    TogglePreRoll();
                }
                return;
            }
        };

        _cancelBtn.KeyBindings.Remove(Key.Space);

        MikuTheme.ApplyTo(this, TransparentDialogScheme);
        _coverView.SetScheme(MikuTheme.FrameBorderDim);

        ViewportChanged += (s, e) =>
        {
            if (_isRecognized && _coverView.Visible)
            {
                _coverView.TriggerRenderDelayed();
            }
        };

        Application.AddTimeout(TimeSpan.FromMilliseconds(150), () =>
        {
            if (!_isDismissed)
            {
                StartRecognitionProcess();
            }
            return false;
        });
    }

    private void ToggleAudioSource()
    {
        if (_isDismissed) return;
        var now = Environment.TickCount64;
        if (now - _lastToggleTick < 500)
        {
            return;
        }
        _lastToggleTick = now;

        if (OperatingSystem.IsMacOS())
        {
            _statusLabel.Text = "[系统内录] macOS 暂不支持系统内录，仅支持麦克风识曲";
            _currentSource = AudioRecordSource.Microphone;
            s_currentSource = AudioRecordSource.Microphone;
            _sourceBtn.Text = GetCurrentSourceButtonText();
            SetNeedsDraw();
            return;
        }

        var oldSource = _currentSource;
        _currentSource = _currentSource == AudioRecordSource.SystemInternal
            ? AudioRecordSource.Microphone
            : AudioRecordSource.SystemInternal;
        s_currentSource = _currentSource;
        _sourceBtn.Text = GetCurrentSourceButtonText();
        AppLogger.Force("AudioRecognitionDialog", $"User toggled audio source: {oldSource} -> {_currentSource}");

        StartRecognitionProcess();
    }

    private void TogglePreRoll()
    {
        if (_isDismissed) return;
        var now = Environment.TickCount64;
        if (now - _lastPreRollToggleTick < 500)
        {
            return;
        }
        _lastPreRollToggleTick = now;

        if (OperatingSystem.IsMacOS())
        {
            _statusLabel.Text = "[预录功能] macOS 暂不支持后台内录预录功能";
            SetNeedsDraw();
            return;
        }

        bool newState = !AudioPreRollManager.IsEnabled;
        AudioPreRollManager.IsEnabled = newState;
        UserConfig.Current.EnableAudioRecognitionPreRoll = newState;
        UserConfig.Current.Save();

        _preRollBtn.Text = GetPreRollButtonText();
        AppLogger.Force("AudioRecognitionDialog", $"User toggled pre-roll state: {newState}");

        if (_currentSource == AudioRecordSource.SystemInternal && !_isRecognized)
        {
            StartRecognitionProcess();
        }
        else
        {
            SetNeedsDraw();
        }
    }

    private void HandleCancel()
    {
        if (_isDismissed) return;
        _isDismissed = true;
        _coverView.ClearCover();
        StopAllProcesses();
        Application.RequestStop(this);
    }

    private void HandleActionTriggered()
    {
        if (_isDismissed) return;

        if (_isRecognized)
        {
            _isDismissed = true;
            _coverView.ClearCover();
            var songToPlay = _recognizedSong;
            StopAllProcesses();
            if (songToPlay != null)
            {
                _onSongSelected?.Invoke(songToPlay);
            }
            Application.RequestStop(this);
            return;
        }

        StartRecognitionProcess();
    }

    private void StartRecognitionProcess()
    {
        StopAllProcesses();

        _cts = new CancellationTokenSource();
        _isWorking = true;
        _isRecognized = false;
        _recognizedSong = null;

        _coverView.ClearCover();
        _coverView.Visible = false;

        _statusLabel.X = 3;
        _statusLabel.Text = _currentSource == AudioRecordSource.SystemInternal
            ? "[系统内录] 音频识别中..."
            : "[麦克风] 音频识别中...";
        _statusLabel.Y = 1;
        _statusLabel.Visible = true;

        _detailLabel1.X = 3;
        _detailLabel1.Text = "[░░░░░░░░░░░░░░░░] 0.0s / 15s";
        _detailLabel1.Y = 3;
        _detailLabel1.Visible = true;

        _detailLabel2.X = 3;
        _detailLabel2.Text = "";
        _detailLabel2.Visible = false;
        _detailLabel3.X = 3;
        _detailLabel3.Visible = false;
        _sourceLabel.X = 3;
        _sourceLabel.Visible = false;

        _actionBtn.Text = "重试 (R)";
        _actionBtn.X = 2;
        _actionBtn.Visible = true;

        _sourceBtn.Text = GetCurrentSourceButtonText();
        _sourceBtn.X = Pos.Right(_actionBtn) + 2;
        _sourceBtn.Visible = true;

        _preRollBtn.Text = GetPreRollButtonText();
        _preRollBtn.X = Pos.Right(_sourceBtn) + 2;
        _preRollBtn.Visible = true;

        _cancelBtn.Text = "取消 (Esc)";
        _cancelBtn.X = Pos.Right(_preRollBtn) + 2;
        _cancelBtn.Visible = true;
        _cancelBtn.SetFocus();
        SetNeedsDraw();

        AppLogger.Force("AudioRecognitionDialog", $"Starting recognition process. FixedSource: {_currentSource}");

        // 检测系统内录输出可用性
        if (_currentSource == AudioRecordSource.SystemInternal && !AudioDeviceHelper.HasInternalRecordDevice())
        {
            ShowDeviceUnavailable("未检测到可用的系统内录通道 (无声卡输出)", "请连接耳机/扬声器，或按 T 切换为麦克风外录");
            return;
        }

        byte[]? preRollBytes = null;
        if (_currentSource == AudioRecordSource.SystemInternal)
        {
            preRollBytes = AudioPreRollManager.TakePreRollBytes(16000 * 2 * 3);
        }

        var session = AudioRecordingService.StartRecordingSession(_currentSource, preRollBytes);
        _recordingSession = session;
        if (!session.IsRunning)
        {
            string errMsg = OperatingSystem.IsMacOS()
                ? "无法启动 macOS 麦克风录音 (请检查系统设置中的麦克风权限)"
                : OperatingSystem.IsWindows()
                    ? "无法启动 Windows 录音辅助工具"
                    : "无法启动录音服务 (PulseAudio/PipeWire 连接失败)";
            ShowFailed(errMsg);
            return;
        }

        var token = _cts.Token;
        Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();

            bool isMic = _currentSource == AudioRecordSource.Microphone;
            const double totalSeconds = 15.0;
            const int intervalMs = 100;
            long sessionUniqueId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            int inflightRequests = 0;
            long lastMicSearchFinishTick = 0;

            void TryAcceptResult(RecognitionResult result)
            {
                if (!result.Success || result.MatchedSong == null) return;
                if (result.Inlier < MinAcrInlier)
                {
                    AppLogger.Force("AudioRecognitionDialog", $"Filtered low-confidence match: '{result.Title}' - '{result.Artist}' (Inlier={result.Inlier} < {MinAcrInlier})");
                    return;
                }

                if (!_isRecognized && !_isDismissed)
                {
                    _isRecognized = true;
                    double elapsedSec = sw.Elapsed.TotalSeconds;
                    Application.Invoke(() =>
                    {
                        if (_isDismissed) return;
                        ShowSuccess(result, elapsedSec);
                    });
                }
            }

            // 内录若拥有预录切片，可在首个时刻（0ms）直接发起试探
            bool hasPreRoll = preRollBytes != null && preRollBytes.Length >= (int)(16000 * 2 * 2.6);
            if (hasPreRoll)
            {
                var preSamples = session.GetSnapshotSamples();
                if (preSamples != null && preSamples.Length >= (int)(16000 * 2.6))
                {
                    Interlocked.Increment(ref inflightRequests);
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var result = await AudioRecognitionService.RecognizeAndMatchPcmAsync(preSamples, token);
                            TryAcceptResult(result);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref inflightRequests);
                        }
                    }, token);
                }
            }

            // 麦克风走服务端 PCM 管道（精简检查点 + 串行节流）；内录保持原有本地指纹检查点节奏
            double[] micProbeMilestones = [3.0, 5.5, 8.5, 12.0];
            int nextMicProbeIndex = 0;

            double[] internalCheckpoints = hasPreRoll
                ? [1.0, 2.2, 3.5, 5.0, 7.5, 10.0, 15.0]
                : [2.0, 3.0, 4.0, 5.5, 7.5, 10.0, 15.0];
            bool[] checkedInternalSlices = new bool[internalCheckpoints.Length];

            try
            {
                while (sw.Elapsed.TotalSeconds < totalSeconds && !token.IsCancellationRequested && !_isRecognized)
                {
                    await Task.Delay(intervalMs, token);
                    var elapsed = sw.Elapsed.TotalSeconds;

                    // 刷新进度条
                    Application.Invoke(() =>
                    {
                        if (_isDismissed) return;
                        if (!_isRecognized && _isWorking)
                        {
                            int barLen = 16;
                            int filled = (int)((elapsed / totalSeconds) * barLen);
                            var bar = new string('■', Math.Clamp(filled, 0, barLen)) +
                                      new string('░', Math.Max(0, barLen - filled));
                            _detailLabel1.Text = $"[{bar}] {elapsed:F1}s / {totalSeconds:F0}s";
                            SetNeedsDraw();
                        }
                    });

                    if (isMic)
                    {
                        bool canLaunchProbe =
                            Volatile.Read(ref inflightRequests) == 0 &&
                            nextMicProbeIndex < micProbeMilestones.Length &&
                            elapsed >= micProbeMilestones[nextMicProbeIndex] &&
                            (Environment.TickCount64 - Interlocked.Read(ref lastMicSearchFinishTick) >= MinMicRequestGapMs);

                        if (canLaunchProbe)
                        {
                            double milestone = micProbeMilestones[nextMicProbeIndex];
                            nextMicProbeIndex++;

                            if (!session.HasMeaningfulSignal())
                            {
                                AppLogger.Force("AudioRecognitionDialog", $"Skipping mic probe at {milestone:F1}s: no meaningful signal detected.");
                                continue;
                            }

                            var rawSamples = session.GetRawSnapshotSamples();
                            if (rawSamples.Length >= (int)(16000 * 1.5))
                            {
                                Interlocked.Increment(ref inflightRequests);
                                _ = Task.Run(async () =>
                                {
                                    try
                                    {
                                        var result = await AudioRecognitionService.RecognizeAndMatchRawPcmAsync(rawSamples, sessionUniqueId, token);
                                        TryAcceptResult(result);
                                    }
                                    finally
                                    {
                                        Interlocked.Exchange(ref lastMicSearchFinishTick, Environment.TickCount64);
                                        Interlocked.Decrement(ref inflightRequests);
                                    }
                                }, token);
                            }
                        }
                    }
                    else
                    {
                        // 内录模式：检查所有到达的切片点并并发触发
                        for (int i = 0; i < internalCheckpoints.Length; i++)
                        {
                            if (elapsed >= internalCheckpoints[i] && !checkedInternalSlices[i])
                            {
                                checkedInternalSlices[i] = true;

                                // 静音检测：最近 0.5s 无有效信号则跳过本切片，减少无效请求
                                bool hasSignal = session.HasMeaningfulSignal();
                                if (!hasSignal)
                                {
                                    AppLogger.Force("AudioRecognitionDialog", $"Skipping slice at {internalCheckpoints[i]:F1}s: no meaningful signal detected.");
                                    continue;
                                }

                                var samples = session.GetSnapshotSamples();
                                if (samples != null && samples.Length >= (int)(16000 * 1.5))
                                {
                                    Interlocked.Increment(ref inflightRequests);
                                    _ = Task.Run(async () =>
                                    {
                                        try
                                        {
                                            var result = await AudioRecognitionService.RecognizeAndMatchPcmAsync(samples, token);
                                            TryAcceptResult(result);
                                        }
                                        finally
                                        {
                                            Interlocked.Decrement(ref inflightRequests);
                                        }
                                    }, token);
                                }
                            }
                        }
                    }
                }

                // 录音结束后等待在途请求返回
                if (!_isRecognized && !token.IsCancellationRequested && !_isDismissed)
                {
                    int waitTimeout = 35;
                    while (inflightRequests > 0 && waitTimeout-- > 0 && !_isRecognized && !token.IsCancellationRequested && !_isDismissed)
                    {
                        await Task.Delay(100, token);
                    }

                    if (!_isRecognized && !token.IsCancellationRequested && !_isDismissed)
                    {
                        Application.Invoke(() =>
                        {
                            if (_isDismissed) return;
                            ShowFailed("未能匹配到对应歌曲");
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!_isRecognized && !_isDismissed && !token.IsCancellationRequested)
                {
                    Application.Invoke(() =>
                    {
                        if (_isDismissed) return;
                        ShowFailed(ex.Message);
                    });
                }
            }
            finally
            {
                if (!_isRecognized && ReferenceEquals(Interlocked.CompareExchange(ref _recordingSession, null, session), session))
                {
                    session.Dispose();
                }
            }
        });
    }

    private void ShowSuccess(RecognitionResult result, double elapsedSeconds = 0)
    {
        if (_isDismissed) return;
        StopAllProcesses();
        _isWorking = false;
        _isRecognized = true;
        _recognizedSong = result.MatchedSong;

        AppLogger.Force("AudioRecognitionDialog", $"Recognition success: Title='{result.Title}', Artist='{result.Artist}', Source={_currentSource}, Inlier={result.Inlier}, Elapsed={elapsedSeconds:F2}s");

        bool showCover = TerminalImageHelper.IsImageSupported;
        int contentLeft = showCover ? 18 : 3;

        _statusLabel.X = contentLeft;
        _statusLabel.Y = 0;
        _statusLabel.Text = "识别成功！已匹配：";

        _detailLabel1.X = contentLeft;
        _detailLabel1.Text = $"曲名: {result.Title}";
        _detailLabel1.Y = 2;
        _detailLabel1.Visible = true;

        _detailLabel2.X = contentLeft;
        _detailLabel2.Text = $"歌手: {result.Artist}";
        _detailLabel2.Y = 3;
        _detailLabel2.Visible = true;

        _detailLabel3.X = contentLeft;
        _detailLabel3.Text = string.IsNullOrWhiteSpace(result.Album) ? "" : $"专辑: {result.Album}";
        _detailLabel3.Y = 4;
        _detailLabel3.Visible = !string.IsNullOrWhiteSpace(result.Album);

        string timeInfo = elapsedSeconds > 0 ? $"耗时: {elapsedSeconds:F1}s" : "";
        _sourceLabel.X = contentLeft;
        _sourceLabel.Text = timeInfo;
        _sourceLabel.Y = string.IsNullOrWhiteSpace(result.Album) ? 4 : 5;
        _sourceLabel.Visible = !string.IsNullOrWhiteSpace(timeInfo);

        if (showCover)
        {
            _coverView.Visible = true;
            _coverView.SetSong(result.MatchedSong);
            if (result.MatchedSong != null)
            {
                var song = result.MatchedSong;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var coverPath = await TerminalImageHelper.EnsureSongCoverAsync(song).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(coverPath) && File.Exists(coverPath))
                        {
                            Application.Invoke(() =>
                            {
                                if (_isDismissed || !_isRecognized || !_coverView.Visible) return;
                                _coverView.UpdateCover(coverPath);
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("AudioRecognitionDialog", $"Failed to load acr cover: {ex.Message}");
                    }
                });
            }
        }
        else
        {
            _coverView.Visible = false;
            _coverView.ClearCover();
        }

        _sourceBtn.Visible = false;
        _preRollBtn.Visible = false;

        if (_recognizedSong != null)
        {
            _actionBtn.Text = "立即播放 (Enter)";
            _actionBtn.X = Pos.Center() - 14;
            _actionBtn.Visible = true;
            _cancelBtn.Text = "关闭 (Esc)";
            _cancelBtn.X = Pos.Center() + 4;
            _cancelBtn.Visible = true;
            _actionBtn.SetFocus();
        }
        else
        {
            _actionBtn.Visible = false;
            _cancelBtn.Text = "确定 (Enter/Esc)";
            _cancelBtn.X = Pos.Center() - 8;
            _cancelBtn.Visible = true;
            _cancelBtn.SetFocus();
        }

        SetNeedsDraw();
    }

    private void ShowFailed(string message)
    {
        if (_isDismissed) return;
        StopAllProcesses();
        _isWorking = false;
        _isRecognized = false;
        _recognizedSong = null;

        _coverView.ClearCover();
        _coverView.Visible = false;

        AppLogger.Force("AudioRecognitionDialog", $"Recognition failed for Source={_currentSource}. Reason: {message}");

        _statusLabel.X = 3;
        _statusLabel.Text = _currentSource == AudioRecordSource.SystemInternal
            ? "[系统内录] 识曲失败 (未匹配到歌曲)"
            : "[麦克风] 识曲失败 (未匹配到歌曲)";
        _statusLabel.Y = 1;

        _detailLabel1.X = 3;
        _detailLabel1.Text = _currentSource == AudioRecordSource.SystemInternal
            ? "建议调大系统音量，或按 T 切换为麦克风外录"
            : "建议靠近声源，或按 T 切换为系统内录";
        _detailLabel1.Y = 3;
        _detailLabel1.Visible = true;
        _detailLabel2.X = 3;
        _detailLabel2.Visible = false;
        _detailLabel3.X = 3;
        _detailLabel3.Visible = false;
        _sourceLabel.X = 3;
        _sourceLabel.Visible = false;

        _actionBtn.Text = "重试 (R)";
        _actionBtn.X = 2;
        _actionBtn.Visible = true;

        _sourceBtn.Text = GetCurrentSourceButtonText();
        _sourceBtn.X = Pos.Right(_actionBtn) + 2;
        _sourceBtn.Visible = true;

        _preRollBtn.Text = GetPreRollButtonText();
        _preRollBtn.X = Pos.Right(_sourceBtn) + 2;
        _preRollBtn.Visible = true;

        _cancelBtn.Text = "关闭 (Esc)";
        _cancelBtn.X = Pos.Right(_preRollBtn) + 2;
        _cancelBtn.Visible = true;

        _actionBtn.SetFocus();
        SetNeedsDraw();
    }

    private void ShowDeviceUnavailable(string title, string hint)
    {
        StopAllProcesses();
        _isWorking = false;
        _isRecognized = false;
        _recognizedSong = null;

        _coverView.ClearCover();
        _coverView.Visible = false;

        AppLogger.Force("AudioRecognitionDialog", $"Device unavailable for Source={_currentSource}: {title} | {hint}");

        _statusLabel.X = 3;
        _statusLabel.Text = $"[设备不可用] {title}";
        _statusLabel.Y = 1;

        _detailLabel1.X = 3;
        _detailLabel1.Text = hint;
        _detailLabel1.Y = 3;
        _detailLabel1.Visible = true;
        _detailLabel2.X = 3;
        _detailLabel2.Visible = false;
        _detailLabel3.X = 3;
        _detailLabel3.Visible = false;
        _sourceLabel.X = 3;
        _sourceLabel.Visible = false;

        _actionBtn.Text = "重试 (R)";
        _actionBtn.X = 2;
        _actionBtn.Visible = true;

        _sourceBtn.Text = GetCurrentSourceButtonText();
        _sourceBtn.X = Pos.Right(_actionBtn) + 2;
        _sourceBtn.Visible = true;

        _preRollBtn.Text = GetPreRollButtonText();
        _preRollBtn.X = Pos.Right(_sourceBtn) + 2;
        _preRollBtn.Visible = true;

        _cancelBtn.Text = "关闭 (Esc)";
        _cancelBtn.X = Pos.Right(_preRollBtn) + 2;
        _cancelBtn.Visible = true;

        _sourceBtn.SetFocus();
        SetNeedsDraw();
    }

    private void StopAllProcesses()
    {
        try { _cts.Cancel(); } catch { }
        _recordingSession?.Dispose();
        _recordingSession = null;
        _coverView?.ClearCover();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _coverView?.ClearCover();
            StopAllProcesses();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }
}
