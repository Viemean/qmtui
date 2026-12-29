using System.Collections.ObjectModel;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using QmTui.Api;
using QmTui.Models;
using QmTui.Services;
using QmTui.Utils;

namespace QmTui.UI;

public sealed class LoginDialog : Dialog
{
    private readonly Action _onLoginSuccess;
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _qrSessionCts;
    private LoginHttpServer? _httpServer;
    private object? _uiTimerToken;
    private object? _countdownTimerToken;
    private int _countdownSeconds;
    private string _captchaSecurityUrl = "";
    private volatile bool _isChildModalActive;
    private volatile bool _refreshRequested;

    private static Scheme TransparentDialogScheme => MikuTheme.TransparentDialog;

    private readonly View _webContainer;
    private readonly Label _webLanUrlLabel;
    private readonly Label _webLocalUrlLabel;
    private readonly Label _webStatusLabel;
    private readonly Button _openBrowserBtn;

    private readonly View _qrContainer;
    private readonly Label _qrTipLabel;
    private readonly ListView _qrView;

    private readonly View _phoneContainer;
    private readonly TextField _phoneInput;
    private readonly TextField _codeInput;
    private readonly Button _sendCodeBtn;
    private readonly Button _phoneLoginBtn;
    private readonly Button _openCaptchaBtn;
    private readonly Label _phoneStatusLabel;

    private readonly Label _credStatusLabel;

    public LoginDialog(Action onLoginSuccess)
    {
        _onLoginSuccess = onLoginSuccess;

        Title = "账号登录";
        Width = 74;
        Height = 34;
        X = Pos.Center();
        Y = Pos.Center();
        SetScheme(TransparentDialogScheme);

        var webTabBtn = new Button
        {
            Text = "网页登录 (W)",
            X = 2,
            Y = 0
        };

        var qrTabBtn = new Button
        {
            Text = "终端扫码 (T)",
            X = Pos.Right(webTabBtn) + 2,
            Y = 0
        };

        var phoneTabBtn = new Button
        {
            Text = "手机号 (P)",
            X = Pos.Right(qrTabBtn) + 2,
            Y = 0
        };

        var logoutBtn = new Button
        {
            Text = "退出账号",
            X = 2,
            Y = 2
        };

        var credBtn = new Button
        {
            Text = "独立凭据 (4)",
            X = Pos.Right(logoutBtn) + 2,
            Y = 2,
            ShadowStyle = ShadowStyles.None
        };
        credBtn.SetScheme(TransparentDialogScheme);

        _credStatusLabel = new Label
        {
            Text = "",
            X = Pos.Right(credBtn) + 2,
            Y = 2
        };
        _credStatusLabel.SetScheme(TransparentDialogScheme);

        var closeBtn = new Button
        {
            Text = "关闭 (Esc)",
            X = Pos.AnchorEnd(14),
            Y = 0
        };

        Add(webTabBtn, qrTabBtn, phoneTabBtn, closeBtn, logoutBtn, credBtn, _credStatusLabel);

        _webContainer = new View
        {
            X = 0,
            Y = 4,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = true,
            Visible = true
        };

        _webContainer.Add(new Label
        {
            Text = "网页登录（支持 QQ / 微信 / QQ 音乐扫码及手机号验证码）",
            X = 2,
            Y = 1
        });

        _webContainer.Add(new Label
        {
            Text = "在浏览器中打开以下任一地址完成登录：",
            X = 2,
            Y = 3
        });

        _webLanUrlLabel = new Label
        {
            Text = "局域网地址: 正在获取...",
            X = 2,
            Y = 5
        };
        _webContainer.Add(_webLanUrlLabel);

        _webLocalUrlLabel = new Label
        {
            Text = "本机地址: 正在获取...",
            X = 2,
            Y = 7
        };
        _webContainer.Add(_webLocalUrlLabel);

        _webStatusLabel = new Label
        {
            Text = "状态: 正在初始化二维码...",
            X = 2,
            Y = 10
        };
        _webContainer.Add(_webStatusLabel);

        _openBrowserBtn = new Button
        {
            Text = "打开本机浏览器 (B)",
            X = 2,
            Y = 13
        };
        _openBrowserBtn.Accepting += (s, e) =>
        {
            if (_httpServer != null && _httpServer.IsRunning)
            {
                TryOpenBrowser(_httpServer.LocalUrl);
            }
        };
        _webContainer.Add(_openBrowserBtn);

        _webContainer.Add(new Label
        {
            Text = "提示: 网页端支持扫码与手机号登录，成功后终端会自动同步。\n也可切换至 [终端扫码 (T)] 或 [手机号 (P)] 直接在终端完成登录。",
            X = 2,
            Y = 16,
            Width = Dim.Fill(2)
        });

        Add(_webContainer);

        _qrContainer = new View
        {
            X = 0,
            Y = 4,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            Visible = false
        };

        _qrView = new ListView
        {
            X = Pos.Center(),
            Y = 0,
            Width = 45,
            Height = 23,
            CanFocus = false
        };
        _qrView.SetScheme(MikuTheme.QrCode);
        _qrContainer.Add(_qrView);

        _qrTipLabel = new Label
        {
            Text = "支持 QQ / 微信 / QQ 音乐扫码，按 R 刷新",
            X = Pos.Center(),
            Y = Pos.Bottom(_qrView) + 1,
            Width = Dim.Fill(2),
            TextAlignment = Alignment.Center
        };
        _qrTipLabel.SetScheme(TransparentDialogScheme);
        _qrContainer.Add(_qrTipLabel);

        Add(_qrContainer);

        _phoneContainer = new View
        {
            X = 0,
            Y = 4,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            CanFocus = true,
            Visible = false
        };

        _phoneContainer.Add(new Label
        {
            Text = "手机号短信验证码登录",
            X = 2,
            Y = 1
        });

        _phoneContainer.Add(new Label
        {
            Text = "手机号 (+86):",
            X = 2,
            Y = 4
        });

        var phoneFrame = new FrameView
        {
            X = 16,
            Y = 3,
            Width = 24,
            Height = 3,
            CanFocus = true,
            BorderStyle = LineStyle.Single
        };
        phoneFrame.SetScheme(TransparentDialogScheme);

        _phoneInput = new TextField
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Text = ""
        };
        _phoneInput.SetScheme(MikuTheme.Dialog);
        _phoneInput.EnableMiddleClickPaste();
        phoneFrame.Add(_phoneInput);
        _phoneContainer.Add(phoneFrame);

        _sendCodeBtn = new Button
        {
            Text = "获取验证码",
            X = Pos.Right(phoneFrame) + 2,
            Y = 4
        };
        _phoneContainer.Add(_sendCodeBtn);

        _phoneContainer.Add(new Label
        {
            Text = "验证码:",
            X = 2,
            Y = 8
        });

        var codeFrame = new FrameView
        {
            X = 16,
            Y = 7,
            Width = 24,
            Height = 3,
            CanFocus = true,
            BorderStyle = LineStyle.Single
        };
        codeFrame.SetScheme(TransparentDialogScheme);

        _codeInput = new TextField
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Text = ""
        };
        _codeInput.SetScheme(MikuTheme.Dialog);
        _codeInput.EnableMiddleClickPaste();
        _codeInput.Accepting += (s, e) =>
        {
            e.Handled = true;
            TriggerPhoneLogin();
        };
        codeFrame.Add(_codeInput);
        _phoneContainer.Add(codeFrame);

        _phoneLoginBtn = new Button
        {
            Text = "立即登录",
            X = Pos.Right(codeFrame) + 2,
            Y = 8
        };
        _phoneContainer.Add(_phoneLoginBtn);

        _phoneStatusLabel = new Label
        {
            Text = "状态: 请输入 11 位手机号并获取验证码",
            X = 2,
            Y = 12,
            Width = Dim.Fill(2)
        };
        _phoneContainer.Add(_phoneStatusLabel);

        _openCaptchaBtn = new Button
        {
            Text = "打开安全验证页面",
            X = 2,
            Y = 14,
            Visible = false
        };
        _openCaptchaBtn.Accepting += (s, e) =>
        {
            if (!string.IsNullOrWhiteSpace(_captchaSecurityUrl))
            {
                TryOpenBrowser(_captchaSecurityUrl);
            }
        };
        _phoneContainer.Add(_openCaptchaBtn);

        Add(_phoneContainer);

        void SwitchToWebTab()
        {
            _webContainer.Visible = true;
            _qrContainer.Visible = false;
            _phoneContainer.Visible = false;
            webTabBtn.SetFocus();
            SetNeedsDraw();
        }

        void SwitchToQrTab()
        {
            _webContainer.Visible = false;
            _qrContainer.Visible = true;
            _phoneContainer.Visible = false;
            qrTabBtn.SetFocus();
            SetNeedsDraw();
        }

        void SwitchToPhoneTab()
        {
            _webContainer.Visible = false;
            _qrContainer.Visible = false;
            _phoneContainer.Visible = true;
            _phoneInput.SetFocus();
            SetNeedsDraw();
        }

        webTabBtn.Accepting += (s, e) => SwitchToWebTab();
        qrTabBtn.Accepting += (s, e) => SwitchToQrTab();
        phoneTabBtn.Accepting += (s, e) => SwitchToPhoneTab();

        _sendCodeBtn.Accepting += (s, e) => TriggerSendPhoneCode();
        _phoneLoginBtn.Accepting += (s, e) => TriggerPhoneLogin();

        logoutBtn.Accepting += (s, e) =>
        {
            LoginService.Logout();
            _webStatusLabel.Text = "状态: 已退出登录";
            _phoneStatusLabel.Text = "状态: 已退出登录";
            _httpServer?.UpdateStatus("已退出登录");
            _onLoginSuccess?.Invoke();
        };

        closeBtn.Accepting += (s, e) => CloseSelf();

        KeyDown += (s, k) =>
        {
            if (k == Key.Esc)
            {
                k.Handled = true;
                CloseSelf();
                return;
            }

            if (_phoneInput.HasFocus || _codeInput.HasFocus)
            {
                return;
            }

            if (k.AsRune.Value == 'q' || k.AsRune.Value == 'Q')
            {
                k.Handled = true;
                CloseSelf();
                return;
            }

            char c = char.ToUpperInvariant((char)k.AsRune.Value);
            if (c == 'W')
            {
                k.Handled = true;
                SwitchToWebTab();
                return;
            }
            if (c == 'T')
            {
                k.Handled = true;
                SwitchToQrTab();
                return;
            }
            if (c == 'P')
            {
                k.Handled = true;
                SwitchToPhoneTab();
                return;
            }
            if (c == '4')
            {
                k.Handled = true;
                OpenPlaybackCredentialsDialog();
                return;
            }
            if (c == 'R')
            {
                k.Handled = true;
                RequestRefresh();
                return;
            }
            if (c == 'B' && _httpServer != null && _httpServer.IsRunning)
            {
                k.Handled = true;
                TryOpenBrowser(_httpServer.LocalUrl);
                return;
            }
        };

        credBtn.Accepting += (s, e) => OpenPlaybackCredentialsDialog();
        UpdatePlaybackCredentialsStatus();

        StartQrLoginFlow();
    }

    private void TriggerSendPhoneCode()
    {
        if (_countdownSeconds > 0) return;

        var phone = _phoneInput.Text?.Trim() ?? "";
        _captchaSecurityUrl = "";
        _openCaptchaBtn.Visible = false;
        _sendCodeBtn.Enabled = false;
        _phoneStatusLabel.Text = "状态: 正在发送验证码...";
        SetNeedsDraw();

        _ = Task.Run(async () =>
        {
            var result = await LoginService.SendPhoneAuthCodeAsync(phone, ct: _cts.Token).ConfigureAwait(false);
            PostToMainThread(() =>
            {
                if (_cts.IsCancellationRequested) return;
                if (result.Status == PhoneAuthCodeStatus.Sent)
                {
                    _phoneStatusLabel.Text = "状态: 验证码已发送，请查收短信";
                    StartSendCountdown(60);
                    _codeInput.SetFocus();
                }
                else if (result.Status == PhoneAuthCodeStatus.NeedCaptcha)
                {
                    _captchaSecurityUrl = result.SecurityUrl;
                    _openCaptchaBtn.Visible = !string.IsNullOrWhiteSpace(_captchaSecurityUrl);
                    _phoneStatusLabel.Text = "状态: 需要先完成安全验证，完成后请重新获取验证码";
                    _sendCodeBtn.Enabled = true;
                }
                else
                {
                    _phoneStatusLabel.Text = $"状态: {result.Message}";
                    _sendCodeBtn.Enabled = true;
                }
                SetNeedsDraw();
            });
        }, _cts.Token);
    }

    private void StartSendCountdown(int seconds)
    {
        StopSendCountdown();
        _countdownSeconds = seconds;
        _sendCodeBtn.Enabled = false;
        _sendCodeBtn.Text = $"{_countdownSeconds}s";
        _countdownTimerToken = Application.AddTimeout(TimeSpan.FromSeconds(1), () =>
        {
            if (_cts.IsCancellationRequested) return false;
            _countdownSeconds--;
            if (_countdownSeconds <= 0)
            {
                _countdownSeconds = 0;
                _sendCodeBtn.Enabled = true;
                _sendCodeBtn.Text = "获取验证码";
                _countdownTimerToken = null;
                SetNeedsDraw();
                return false;
            }
            _sendCodeBtn.Text = $"{_countdownSeconds}s";
            SetNeedsDraw();
            return true;
        });
    }

    private void StopSendCountdown()
    {
        if (_countdownTimerToken != null)
        {
            try { Application.RemoveTimeout(_countdownTimerToken); } catch { }
            _countdownTimerToken = null;
        }
        _countdownSeconds = 0;
    }

    private void TriggerPhoneLogin()
    {
        var phone = _phoneInput.Text?.Trim() ?? "";
        var code = _codeInput.Text?.Trim() ?? "";
        _phoneLoginBtn.Enabled = false;
        _phoneStatusLabel.Text = "状态: 正在登录...";
        SetNeedsDraw();

        _ = Task.Run(async () =>
        {
            var result = await LoginService.LoginWithPhoneAuthCodeAsync(phone, code, _cts.Token).ConfigureAwait(false);
            PostToMainThread(() =>
            {
                if (_cts.IsCancellationRequested) return;
                if (result.Success)
                {
                    _httpServer?.UpdateStatus($"登录成功 [{UserSession.Current.Nick}]", isSuccess: true, nick: UserSession.Current.Nick);
                    _onLoginSuccess?.Invoke();
                    CloseSelf();
                }
                else
                {
                    _phoneStatusLabel.Text = $"状态: {result.Message}";
                    _phoneLoginBtn.Enabled = true;
                    SetNeedsDraw();
                }
            });
        }, _cts.Token);
    }

    private void OpenPlaybackCredentialsDialog()
    {
        _isChildModalActive = true;
        try
        {
            var dlg = new PlaybackCredentialsDialog(() =>
            {
                UpdatePlaybackCredentialsStatus();
            });
            Application.Run(dlg);
        }
        finally
        {
            _isChildModalActive = false;
            SetNeedsDraw();
        }
        UpdatePlaybackCredentialsStatus();
    }

    private void UpdatePlaybackCredentialsStatus()
    {
        var creds = PlaybackCredentialsManager.CurrentCredentials;
        if (creds != null)
        {
            string name = string.IsNullOrEmpty(creds.Nick) ? creds.Uin : $"{creds.Nick} ({creds.Uin})";
            _credStatusLabel.Text = PlaybackCredentialsManager.IsCredentialInvalid(creds)
                ? $"[已失效] {name}"
                : $"已绑定: {name}";
        }
        else
        {
            _credStatusLabel.Text = "";
        }
    }

    private void RequestRefresh()
    {
        _refreshRequested = true;
        try { _qrSessionCts?.Cancel(); } catch { }
    }

    private static void PostToMainThread(Action action)
    {
        _ = Task.Run(() =>
        {
            try { Application.Invoke(action); } catch { }
        });
    }

    private void StartQrLoginFlow()
    {
        _httpServer ??= new LoginHttpServer();
        _httpServer.RefreshRequested += () =>
        {
            RequestRefresh();
            return Task.CompletedTask;
        };
        _httpServer.PhoneLoginSucceeded += () =>
        {
            PostToMainThread(() =>
            {
                if (_cts.IsCancellationRequested) return;
                _onLoginSuccess?.Invoke();
                CloseSelf();
            });
        };
        _httpServer.Start(null);

        _webLanUrlLabel.Text = $"局域网地址: {_httpServer.LanUrl}";
        _webLocalUrlLabel.Text = $"本机地址: {_httpServer.LocalUrl}";

        _uiTimerToken = Application.AddTimeout(TimeSpan.FromMilliseconds(250), () =>
        {
            if (_cts.IsCancellationRequested) return false;
            if (!_isChildModalActive)
            {
                SetNeedsDraw();
            }
            return true;
        });

        Task.Run(async () =>
        {
            try
            {
                var typeName = LoginService.GetLoginTypeName(LoginService.QrLoginType.OfficialApp);
                while (!_cts.Token.IsCancellationRequested)
                {
                    _refreshRequested = false;
                    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                    _qrSessionCts = sessionCts;
                    var sessionToken = sessionCts.Token;

                    _httpServer?.UpdateLoginType(typeName);
                    _httpServer?.UpdateStatus("正在获取二维码...");

                    PostToMainThread(() =>
                    {
                        _webStatusLabel.Text = "状态: 正在拉取二维码...";
                    });

                    var qr = await LoginService.FetchQrCodeAsync(LoginService.QrLoginType.OfficialApp, sessionToken).ConfigureAwait(false);
                    if (qr == null)
                    {
                        if (_refreshRequested && !_cts.Token.IsCancellationRequested) continue;
                        _httpServer?.UpdateStatus("二维码生成失败，请点击刷新重试");
                        PostToMainThread(() =>
                        {
                            _webStatusLabel.Text = "状态: 二维码生成失败，按 R 重试";
                        });

                        for (int i = 0; i < 15 && !_refreshRequested && !_cts.Token.IsCancellationRequested; i++)
                        {
                            try { await Task.Delay(200, sessionToken).ConfigureAwait(false); } catch { break; }
                        }
                        continue;
                    }

                    _httpServer?.UpdateQrCode(qr.ImageBytes, qr.MimeType);
                    _httpServer?.UpdateStatus("等待扫码...");

                    PostToMainThread(() =>
                    {
                        if (_httpServer != null)
                        {
                            _webLanUrlLabel.Text = $"局域网地址: {_httpServer.LanUrl}";
                            _webLocalUrlLabel.Text = $"本机地址: {_httpServer.LocalUrl}";
                        }
                        _webStatusLabel.Text = "状态: 等待扫码（支持 QQ / 微信 / QQ 音乐）";
                        if (qr.AsciiLines.Count > 0)
                        {
                            _qrView.Width = qr.AsciiLines[0].Length;
                            _qrView.Height = qr.AsciiLines.Count;
                        }
                        _qrView.SetSource(new ObservableCollection<string>(qr.AsciiLines));
                        _qrTipLabel.Text = $"支持 QQ / 微信 / QQ 音乐扫码，或打开: {_httpServer?.LanUrl} (按 R 刷新)";
                    });

                    var status = await LoginService.WaitForOfficialAppQrLoginAsync(qr, next =>
                    {
                        _httpServer?.UpdateStatus(next.Message);
                        PostToMainThread(() =>
                        {
                            _webStatusLabel.Text = $"状态: {next.Message}";
                        });
                    }, sessionToken).ConfigureAwait(false);

                    if (_refreshRequested && !_cts.Token.IsCancellationRequested) continue;

                    if (status.Event == LoginService.QrLoginEvent.Done)
                    {
                        _httpServer?.UpdateStatus($"登录成功 [{UserSession.Current.Nick}]", isSuccess: true, nick: UserSession.Current.Nick);
                        PostToMainThread(() =>
                        {
                            _onLoginSuccess?.Invoke();
                            CloseSelf();
                        });
                        return;
                    }
                    if (status.Event == LoginService.QrLoginEvent.Expired) continue;
                    while (!_cts.Token.IsCancellationRequested && !_refreshRequested)
                    {
                        try { await Task.Delay(500, sessionToken).ConfigureAwait(false); } catch { break; }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Error("LoginDialog", "Background login task error", ex);
            }
        }, _cts.Token);
    }

    private static void TryOpenBrowser(string url)
    {
        BrowserLauncher.OpenUrl(url);
    }

    public void CloseSelf()
    {
        StopSendCountdown();

        try
        {
            _httpServer?.Dispose();
            _httpServer = null;
        }
        catch
        {
        }

        try
        {
            _cts.Cancel();
        }
        catch
        {
        }

        if (_uiTimerToken != null)
        {
            try { Application.RemoveTimeout(_uiTimerToken); } catch { }
            _uiTimerToken = null;
        }

        Application.RequestStop(this);
    }

    protected override bool OnAccepting(CommandEventArgs? args)
    {
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopSendCountdown();

            if (_uiTimerToken != null)
            {
                try { Application.RemoveTimeout(_uiTimerToken); } catch { }
                _uiTimerToken = null;
            }

            try
            {
                _httpServer?.Dispose();
                _httpServer = null;
            }
            catch { }

            try
            {
                _cts.Cancel();
                _cts.Dispose();
            }
            catch { }
        }
        base.Dispose(disposing);
    }
}
