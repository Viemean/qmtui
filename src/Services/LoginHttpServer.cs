using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using QmTui.Api;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Services;

/// <summary>
/// 本地账号登录 HTTP 服务。
/// </summary>
public sealed class LoginHttpServer : IDisposable
{
    private const int MaxRequestBodyBytes = 16 * 1024;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private byte[]? _qrBytes;
    private string _qrMimeType = "image/png";
    private int _qrVersion;
    private string _currentStatus = "正在初始化二维码...";
    private bool _isSuccess;
    private string _loginType = "QQ / 微信 / QQ 音乐";
    private string _userNick = "";
    private readonly Lock _lock = new();
    private bool _isDisposed;

    public event Func<Task>? RefreshRequested;
    public event Action? PhoneLoginSucceeded;

    public int Port { get; private set; }
    public string LocalUrl => Port > 0 ? $"http://127.0.0.1:{Port}/" : "";
    public string LanUrl => Port > 0 ? $"http://{WebPlaybackServer.GetLocalLanIp() ?? "127.0.0.1"}:{Port}/" : "";
    public string DisplayUrl => LanUrl;
    public string Url => DisplayUrl;
    public bool IsRunning => _listener != null && !_isDisposed && (_cts?.IsCancellationRequested == false);

    /// <summary>
    /// 启动本地 HTTP 服务
    /// </summary>
    /// <returns>服务启动并成功绑定监听端口返回 <see langword="true"/>；失败返回 <see langword="false"/>。</returns>
    /// <param name="initialQrBytes">初始二维码图像数据（可为空）</param>
    public bool Start(byte[]? initialQrBytes)
    {
        lock (_lock)
        {
            if (_isDisposed) return false;
            if (IsRunning)
            {
                if (initialQrBytes != null)
                {
                    UpdateQrCode(initialQrBytes);
                }
                return true;
            }

            _qrBytes = initialQrBytes;
            _cts = new CancellationTokenSource();

            // 优先尝试常用端口 9898，若被占用则回退至系统动态分配可用端口 (端口 0)
            int preferredPort = 9898;
            try
            {
                _listener = new TcpListener(IPAddress.Any, preferredPort);
                _listener.Start();
                Port = preferredPort;
                AppLogger.Info("LoginHttpServer", $"Started HTTP server on 0.0.0.0:{Port}");
            }
            catch (Exception ex)
            {
                AppLogger.Info("LoginHttpServer", $"Preferred port {preferredPort} unavailable ({ex.Message}), falling back to ephemeral port");
                try
                {
                    _listener = new TcpListener(IPAddress.Any, 0);
                    _listener.Start();
                    Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                    AppLogger.Info("LoginHttpServer", $"Started HTTP server on dynamic port {Port} (0.0.0.0)");
                }
                catch (Exception fallbackEx)
                {
                    AppLogger.Error("LoginHttpServer", "Failed to start HTTP listener on dynamic port", fallbackEx);
                    _listener = null;
                    return false;
                }
            }

            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            return true;
        }
    }

    /// <summary>
    /// 动态更新二维码图像字节流
    /// </summary>
    /// <param name="qrBytes">二维码图像原始二进制字节数组；为 null 时重置为空白状态。</param>
    /// <param name="mimeType">二维码图像的 MIME 类型，默认为 image/png。</param>
    public void UpdateQrCode(byte[]? qrBytes, string mimeType = "image/png")
    {
        lock (_lock)
        {
            _qrBytes = qrBytes;
            _qrMimeType = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType;
            _qrVersion++;
            if (qrBytes != null && _currentStatus == "正在初始化二维码...")
            {
                _currentStatus = "等待手机扫码...";
            }
        }
    }

    /// <summary>
    /// 更新当前登录方式标识。
    /// </summary>
    /// <param name="loginType">登录渠道标识名称。</param>
    public void UpdateLoginType(string loginType)
    {
        lock (_lock)
        {
            _loginType = string.IsNullOrWhiteSpace(loginType) ? "QQ" : loginType;
        }
    }

    /// <summary>
    /// 更新当前扫码流程状态（供网页端同步提示）。
    /// </summary>
    /// <param name="status">当前状态描述文本。</param>
    /// <param name="isSuccess">是否已成功完成登录。</param>
    /// <param name="nick">登录成功后的用户昵称。</param>
    public void UpdateStatus(string status, bool isSuccess = false, string nick = "")
    {
        lock (_lock)
        {
            _currentStatus = status;
            _isSuccess = isSuccess;
            if (!string.IsNullOrEmpty(nick))
            {
                _userNick = nick;
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    AppLogger.Error("LoginHttpServer", "AcceptTcpClient exception", ex);
                }
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        using (var stream = client.GetStream())
        {
            stream.ReadTimeout = 5000;
            stream.WriteTimeout = 5000;

            try
            {
                var (method, path, bodyText) = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(method)) return;

                if (method != "GET" && method != "HEAD" && method != "POST")
                {
                    await SendResponseAsync(stream, 405, "Method Not Allowed", "text/plain", "Method Not Allowed", ct).ConfigureAwait(false);
                    return;
                }

                if (path == "/refresh" && method == "POST")
                {
                    if (RefreshRequested != null)
                    {
                        _ = Task.Run(async () =>
                        {
                            try { await RefreshRequested.Invoke(); }
                            catch (Exception ex) { AppLogger.Error("LoginHttpServer", "RefreshRequested handler error", ex); }
                        }, CancellationToken.None);
                    }
                    await SendResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", "{\"ok\":true}", ct).ConfigureAwait(false);
                }
                else if (path == "/phone/send-code" && method == "POST")
                {
                    await HandlePhoneSendCodeAsync(stream, bodyText, ct).ConfigureAwait(false);
                }
                else if (path == "/phone/login" && method == "POST")
                {
                    await HandlePhoneLoginAsync(stream, bodyText, ct).ConfigureAwait(false);
                }
                else if (path == "/" || path == "/index.html")
                {
                    string html = LoadHtmlPage();
                    await SendResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", html, ct).ConfigureAwait(false);
                }
                else if (path == "/status")
                {
                    string statusJson;
                    lock (_lock)
                    {
                        bool isReady = _qrBytes != null && _qrBytes.Length > 0;
                        string safeStatus = _currentStatus.Replace("\\", "\\\\").Replace("\"", "\\\"");
                        string safeNick = _userNick.Replace("\\", "\\\\").Replace("\"", "\\\"");
                        string safeLoginType = _loginType.Replace("\\", "\\\\").Replace("\"", "\\\"");
                        statusJson = $"{{\"ready\":{(isReady ? "true" : "false")},\"success\":{(_isSuccess ? "true" : "false")},\"status\":\"{safeStatus}\",\"nick\":\"{safeNick}\",\"loginType\":\"{safeLoginType}\",\"version\":{_qrVersion}}}";
                    }
                    await SendResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", statusJson, ct).ConfigureAwait(false);
                }
                else if (path == "/qr.png")
                {
                    byte[]? imageBytes;
                    string mimeType;
                    lock (_lock)
                    {
                        imageBytes = _qrBytes;
                        mimeType = _qrMimeType;
                    }

                    if (imageBytes != null && imageBytes.Length > 0)
                    {
                        await SendBinaryResponseAsync(stream, 200, "OK", mimeType, imageBytes, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendResponseAsync(stream, 404, "Not Found", "text/plain", "QR code not ready", ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    await SendResponseAsync(stream, 404, "Not Found", "text/plain", "Not Found", ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Debug("LoginHttpServer", $"Client handling ended: {ex.Message}");
            }
        }
    }

    private static async Task<(string Method, string Path, string Body)> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        byte[] buffer = new byte[4096];
        int headerEnd = -1;
        int contentLength = 0;

        while (ms.Length < MaxRequestBodyBytes + 8192)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            ms.Write(buffer, 0, read);

            if (headerEnd < 0)
            {
                var data = ms.GetBuffer().AsSpan(0, (int)ms.Length);
                headerEnd = data.IndexOf("\r\n\r\n"u8);
                if (headerEnd >= 0)
                {
                    var headerText = Encoding.ASCII.GetString(data[..headerEnd]);
                    foreach (var line in headerText.Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(line["Content-Length:".Length..].Trim(), out var parsedLen))
                        {
                            contentLength = Math.Clamp(parsedLen, 0, MaxRequestBodyBytes);
                            break;
                        }
                    }
                }
            }

            if (headerEnd >= 0 && ms.Length >= headerEnd + 4 + contentLength)
            {
                break;
            }
        }

        if (headerEnd < 0) return ("", "", "");

        var raw = ms.GetBuffer();
        var headers = Encoding.ASCII.GetString(raw, 0, headerEnd);
        var firstLine = headers.Split("\r\n")[0];
        var parts = firstLine.Split(' ');
        if (parts.Length < 2) return ("", "", "");

        string method = parts[0].ToUpperInvariant();
        string path = parts[1].Split('?')[0];
        int bodyOffset = headerEnd + 4;
        int bodyLen = Math.Min(contentLength, Math.Max(0, (int)ms.Length - bodyOffset));
        string body = bodyLen > 0 ? Encoding.UTF8.GetString(raw, bodyOffset, bodyLen) : "";
        return (method, path, body);
    }

    private static async Task HandlePhoneSendCodeAsync(NetworkStream stream, string bodyText, CancellationToken ct)
    {
        string phone = "";
        try
        {
            if (!string.IsNullOrWhiteSpace(bodyText))
            {
                using var doc = JsonDocument.Parse(bodyText);
                if (doc.RootElement.TryGetProperty("phone", out var p) && p.ValueKind == JsonValueKind.String)
                {
                    phone = p.GetString() ?? "";
                }
            }
        }
        catch
        {
        }

        var result = await LoginService.SendPhoneAuthCodeAsync(phone, ct: ct).ConfigureAwait(false);
        var status = result.Status switch
        {
            PhoneAuthCodeStatus.Sent => "sent",
            PhoneAuthCodeStatus.NeedCaptcha => "need_captcha",
            PhoneAuthCodeStatus.FrequencyLimit => "frequency_limit",
            _ => "error"
        };
        var json = $"{{\"status\":\"{status}\",\"code\":{result.Code},\"message\":\"{JsonEncodedText.Encode(result.Message)}\",\"securityUrl\":\"{JsonEncodedText.Encode(result.SecurityUrl)}\"}}";
        await SendResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
    }

    private async Task HandlePhoneLoginAsync(NetworkStream stream, string bodyText, CancellationToken ct)
    {
        string phone = "";
        string code = "";
        try
        {
            if (!string.IsNullOrWhiteSpace(bodyText))
            {
                using var doc = JsonDocument.Parse(bodyText);
                if (doc.RootElement.TryGetProperty("phone", out var p) && p.ValueKind == JsonValueKind.String)
                {
                    phone = p.GetString() ?? "";
                }
                if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String)
                {
                    code = c.GetString() ?? "";
                }
            }
        }
        catch
        {
        }

        var result = await LoginService.LoginWithPhoneAuthCodeAsync(phone, code, ct).ConfigureAwait(false);
        string nick = "";
        if (result.Success)
        {
            nick = UserSession.Current.Nick;
            UpdateStatus($"登录成功 [{nick}]", isSuccess: true, nick: nick);
            PhoneLoginSucceeded?.Invoke();
        }
        var json = $"{{\"success\":{(result.Success ? "true" : "false")},\"code\":{result.Code},\"message\":\"{JsonEncodedText.Encode(result.Message)}\",\"nick\":\"{JsonEncodedText.Encode(nick)}\"}}";
        await SendResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
    }

    private static async Task SendResponseAsync(NetworkStream stream, int statusCode, string statusText, string contentType, string content, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(content);
        string headers = $"HTTP/1.1 {statusCode} {statusText}\r\n" +
                         $"Content-Type: {contentType}\r\n" +
                         $"Content-Length: {body.Length}\r\n" +
                         $"Connection: close\r\n" +
                         $"Access-Control-Allow-Origin: *\r\n" +
                         $"Cache-Control: no-cache, no-store, must-revalidate\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes.AsMemory(0, headerBytes.Length), ct).ConfigureAwait(false);
        await stream.WriteAsync(body.AsMemory(0, body.Length), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task SendBinaryResponseAsync(NetworkStream stream, int statusCode, string statusText, string contentType, byte[] body, CancellationToken ct)
    {
        string headers = $"HTTP/1.1 {statusCode} {statusText}\r\n" +
                         $"Content-Type: {contentType}\r\n" +
                         $"Content-Length: {body.Length}\r\n" +
                         $"Connection: close\r\n" +
                         $"Access-Control-Allow-Origin: *\r\n" +
                         $"Cache-Control: no-cache, no-store, must-revalidate\r\n\r\n";

        byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
        await stream.WriteAsync(headerBytes.AsMemory(0, headerBytes.Length), ct).ConfigureAwait(false);
        await stream.WriteAsync(body.AsMemory(0, body.Length), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string LoadHtmlPage()
    {
        return StaticResourceHelper.LoadStaticText("login.html");
    }

    /// <summary>
    /// 停止服务并释放网络资源
    /// </summary>
    public void Stop()
    {
        lock (_lock)
        {
            if (_listener == null) return;

            try
            {
                _cts?.Cancel();
            }
            catch { }

            try
            {
                _listener.Stop();
                AppLogger.Info("LoginHttpServer", $"Stopped HTTP server on port {Port}");
            }
            catch (Exception ex)
            {
                AppLogger.Error("LoginHttpServer", "Error stopping listener", ex);
            }
            finally
            {
                _listener = null;
                _cts?.Dispose();
                _cts = null;
                Port = 0;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Stop();
        }
    }
}
