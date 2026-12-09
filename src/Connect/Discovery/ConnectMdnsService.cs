using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using QmTui.Connect.Storage;
using QmTui.Utils;

namespace QmTui.Connect.Discovery;

public sealed class ConnectMdnsService : IDisposable
{
    private const string ServiceType = "_melodist-connect._tcp.local";
    private readonly ConnectStorage _storage;
    private readonly int _port;
    private CancellationTokenSource? _cts;
    private UdpClient? _udpClient;

    /// <summary>
    /// 初始化 mDNS 局域网广播发现服务。
    /// </summary>
    /// <param name="storage">互联设备持久化存储组件。</param>
    /// <param name="port">本机流媒体与控制服务端口号。</param>
    public ConnectMdnsService(ConnectStorage storage, int port = 8765)
    {
        _storage = storage;
        _port = port;
    }

    /// <summary>
    /// 遍历系统活动网卡，按局域网优先级算法选取最优的本机 IPv4 地址。
    /// </summary>
    /// <returns>选出的最佳局域网 IPv4 字符串；若无可用网卡则回退至 127.0.0.1。</returns>
    public static string GetBestLocalIpAddress()
    {
        try
        {
            var bestScore = -1;
            string bestIp = "127.0.0.1";

            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up) continue;
                if (iface.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                var name = iface.Name.ToLowerInvariant();
                var desc = iface.Description.ToLowerInvariant();
                if (name.Contains("docker") || name.Contains("virbr") || name.Contains("vbox") ||
                    name.Contains("tun") || name.Contains("tap") || name.Contains("tailscale") ||
                    name.Contains("wireguard") || name.Contains("wg") || name.Contains("zt") ||
                    name.Contains("clash") || name.Contains("mihomo") || name.Contains("vethernet") ||
                    desc.Contains("virtual") || desc.Contains("vpn") || desc.Contains("hyper-v") ||
                    desc.Contains("wsl"))
                {
                    continue;
                }

                bool isLikelyPhysical = name.StartsWith("wlan") || name.StartsWith("eth") || name.StartsWith("en") ||
                                       name.StartsWith("wl") || name.Contains("wi-fi") || name.Contains("ethernet") ||
                                       desc.Contains("wi-fi") || desc.Contains("wireless") || desc.Contains("ethernet");
                int ifaceScore = isLikelyPhysical ? 50 : 10;

                var ipProps = iface.GetIPProperties();
                foreach (var addr in ipProps.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ipStr = addr.Address.ToString();
                    if (ipStr.StartsWith("127.") || ipStr.StartsWith("169.254.") || ipStr.StartsWith("198.18.") || ipStr.StartsWith("198.19.")) continue;

                    int score = ifaceScore;
                    if (ipStr.StartsWith("192.168.")) score += 40;
                    else if (ipStr.StartsWith("172.")) score += 30;
                    else if (ipStr.StartsWith("10.")) score += 20;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIp = ipStr;
                    }
                }
            }

            return bestIp;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("ConnectMdnsService", $"获取本机局域网 IP 异常，降级使用 127.0.0.1: {ex.Message}");
            return "127.0.0.1";
        }
    }

    /// <summary>
    /// 启动 UDP 5353 组播监听与周期性 mDNS 心跳广播。
    /// </summary>
    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();

        var localIp = GetBestLocalIpAddress();
        var suffix = _storage.LocalDeviceId[^Math.Min(4, _storage.LocalDeviceId.Length)..];
        var instanceName = $"Melodist-TV-{suffix}";

        var token = _cts.Token;

        // 启动原生 UDP 组播 5353 监听与按需响应
        Task.Run(async () =>
        {
            try
            {
                var multicastAddress = IPAddress.Parse("224.0.0.251");
                _udpClient = new UdpClient();
                _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udpClient.MulticastLoopback = false;
                try
                {
                    _udpClient.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, false);
                }
                catch { }

                try
                {
                    _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, 5353));
                    _udpClient.JoinMulticastGroup(multicastAddress);
                }
                catch (Exception bindEx)
                {
                    AppLogger.Warn("ConnectMdns", $"UDP 5353 bind failed, mDNS responder disabled: {bindEx.Message}");
                    _udpClient?.Dispose();
                    _udpClient = null;
                    return;
                }

                AppLogger.Info("ConnectMdns", $"mDNS service discovery active for {instanceName} on {localIp}:{_port}");

                // 启动宣告（RFC 6762 规范：启动时发送 2 次，间隔 1 秒）
                _ = Task.Run(async () =>
                {
                    var multicastEp = new IPEndPoint(multicastAddress, 5353);
                    for (int i = 0; i < 2 && !token.IsCancellationRequested; i++)
                    {
                        try
                        {
                            var packet = BuildCompleteDnsSdPacket(instanceName, localIp, _port, _storage.LocalDeviceId, _storage.LocalDeviceName, _storage.LocalToken, _storage.CurrentPinCode);
                            if (_udpClient != null)
                            {
                                await _udpClient.SendAsync(packet, packet.Length, multicastEp).ConfigureAwait(false);
                            }
                        }
                        catch { }

                        if (i == 0)
                        {
                            await Task.Delay(1000, token).ConfigureAwait(false);
                        }
                    }

                    // 之后采用低频保活广播（每 60 秒一次），避免频繁唤醒 CPU 与网络套接字
                    while (!token.IsCancellationRequested)
                    {
                        await Task.Delay(60000, token).ConfigureAwait(false);
                        try
                        {
                            var packet = BuildCompleteDnsSdPacket(instanceName, localIp, _port, _storage.LocalDeviceId, _storage.LocalDeviceName, _storage.LocalToken, _storage.CurrentPinCode);
                            if (_udpClient != null)
                            {
                                await _udpClient.SendAsync(packet, packet.Length, multicastEp).ConfigureAwait(false);
                            }
                        }
                        catch { }
                    }
                }, token);

                // 监听传入查询
                while (!token.IsCancellationRequested && _udpClient != null)
                {
                    try
                    {
                        var result = await _udpClient.ReceiveAsync(token).ConfigureAwait(false);
                        _ = HandleMdnsQueryAsync(result.Buffer, result.RemoteEndPoint, instanceName, localIp, multicastAddress);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        AppLogger.Debug("ConnectMdns", $"Packet handle note: {ex.Message}");
                        await Task.Delay(500, token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("ConnectMdns", $"ConnectMdnsService task error: {ex.Message}");
            }
        }, token);
    }

    internal static bool ShouldHandleQuery(byte[] data, string instanceName)
    {
        if (data.Length < 12) return false;

        // RFC 6762 Section 6: 响应报文 (QR == 1) 严禁响应，防止回环风暴
        if ((data[2] & 0x80) != 0) return false;

        // 仅处理标准查询 (OpCode == 0)
        if ((data[2] & 0x78) != 0) return false;

        // 问题记录数必须大于 0
        ushort qdCount = (ushort)((data[4] << 8) | data[5]);
        if (qdCount == 0) return false;

        var queryText = Encoding.ASCII.GetString(data);
        return queryText.Contains("melodist-connect", StringComparison.OrdinalIgnoreCase) ||
               queryText.Contains(instanceName, StringComparison.OrdinalIgnoreCase);
    }

    private async Task HandleMdnsQueryAsync(byte[] data, IPEndPoint remoteEp, string instanceName, string localIp, IPAddress multicastAddress)
    {
        if (!ShouldHandleQuery(data, instanceName))
        {
            return;
        }

        try
        {
            var response = BuildCompleteDnsSdPacket(instanceName, localIp, _port, _storage.LocalDeviceId, _storage.LocalDeviceName, _storage.LocalToken, _storage.CurrentPinCode);
            var targetEp = remoteEp.Port == 5353
                ? new IPEndPoint(multicastAddress, 5353)
                : remoteEp;

            if (_udpClient != null)
            {
                await _udpClient.SendAsync(response, response.Length, targetEp).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("ConnectMdns", $"Failed to send mDNS answer: {ex.Message}");
        }
    }

    internal static byte[] BuildCompleteDnsSdPacket(
        string instanceName,
        string hostIp,
        int port,
        string deviceId,
        string deviceName,
        string token,
        string pinCode)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        string serviceInstanceFqdn = $"{instanceName}.{ServiceType}";
        string hostTargetFqdn = $"{instanceName.ToLowerInvariant()}.local";

        // Header: ID=0, Flags=0x8400 (Response, Authoritative), QD=0, AN=1 (PTR), NS=0, AR=3 (SRV, TXT, A)
        bw.Write((ushort)0);
        bw.Write((byte)0x84);
        bw.Write((byte)0x00);
        bw.Write((byte)0x00); bw.Write((byte)0x00); // QDCOUNT = 0
        bw.Write((byte)0x00); bw.Write((byte)0x01); // ANCOUNT = 1
        bw.Write((byte)0x00); bw.Write((byte)0x00); // NSCOUNT = 0
        bw.Write((byte)0x00); bw.Write((byte)0x03); // ARCOUNT = 3

        // Answer: PTR Record (_melodist-connect._tcp.local -> serviceInstanceFqdn)
        WriteDnsName(bw, ServiceType);
        bw.Write((byte)0x00); bw.Write((byte)0x0C); // TYPE: PTR (12)
        bw.Write((byte)0x00); bw.Write((byte)0x01); // CLASS: IN (1)
        bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x78); // TTL: 120s

        using (var rdataMs = new MemoryStream())
        using (var rdataBw = new BinaryWriter(rdataMs))
        {
            WriteDnsName(rdataBw, serviceInstanceFqdn);
            var rdata = rdataMs.ToArray();
            bw.Write((byte)(rdata.Length >> 8));
            bw.Write((byte)(rdata.Length & 0xFF));
            bw.Write(rdata);
        }

        // Additional: SRV Record (serviceInstanceFqdn -> Priority 0, Weight 0, Port, hostTargetFqdn)
        WriteDnsName(bw, serviceInstanceFqdn);
        bw.Write((byte)0x00); bw.Write((byte)0x21); // TYPE: SRV (33)
        bw.Write((byte)0x80); bw.Write((byte)0x01); // CLASS: IN (1) + Cache Flush
        bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x78); // TTL: 120s

        using (var rdataMs = new MemoryStream())
        using (var rdataBw = new BinaryWriter(rdataMs))
        {
            rdataBw.Write((ushort)0); // Priority
            rdataBw.Write((ushort)0); // Weight
            rdataBw.Write((byte)(port >> 8));
            rdataBw.Write((byte)(port & 0xFF));
            WriteDnsName(rdataBw, hostTargetFqdn);
            var rdata = rdataMs.ToArray();
            bw.Write((byte)(rdata.Length >> 8));
            bw.Write((byte)(rdata.Length & 0xFF));
            bw.Write(rdata);
        }

        // Additional: TXT Record (serviceInstanceFqdn -> id, name, type, host)
        WriteDnsName(bw, serviceInstanceFqdn);
        bw.Write((byte)0x00); bw.Write((byte)0x10); // TYPE: TXT (16)
        bw.Write((byte)0x80); bw.Write((byte)0x01); // CLASS: IN (1) + Cache Flush
        bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x78); // TTL: 120s

        using (var rdataMs = new MemoryStream())
        using (var rdataBw = new BinaryWriter(rdataMs))
        {
            string[] txtEntries =
            [
                $"id={deviceId}",
                $"name={deviceName}",
                "type=TV",
                $"host={hostIp}"
            ];

            foreach (var entry in txtEntries)
            {
                var entryBytes = Encoding.UTF8.GetBytes(entry);
                rdataBw.Write((byte)entryBytes.Length);
                rdataBw.Write(entryBytes);
            }

            var rdata = rdataMs.ToArray();
            bw.Write((byte)(rdata.Length >> 8));
            bw.Write((byte)(rdata.Length & 0xFF));
            bw.Write(rdata);
        }

        // Additional: A Record (hostTargetFqdn -> IPv4)
        WriteDnsName(bw, hostTargetFqdn);
        bw.Write((byte)0x00); bw.Write((byte)0x01); // TYPE: A (1)
        bw.Write((byte)0x80); bw.Write((byte)0x01); // CLASS: IN (1) + Cache Flush
        bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x00); bw.Write((byte)0x78); // TTL: 120s

        if (IPAddress.TryParse(hostIp, out var ipObj) && ipObj.AddressFamily == AddressFamily.InterNetwork)
        {
            var ipBytes = ipObj.GetAddressBytes();
            bw.Write((byte)0x00);
            bw.Write((byte)0x04);
            bw.Write(ipBytes);
        }
        else
        {
            bw.Write((byte)0x00);
            bw.Write((byte)0x04);
            bw.Write((byte)127); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)1);
        }

        return ms.ToArray();
    }

    private static void WriteDnsName(BinaryWriter bw, string name)
    {
        var parts = name.TrimEnd('.').Split('.');
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            bw.Write((byte)bytes.Length);
            bw.Write(bytes);
        }
        bw.Write((byte)0);
    }

    /// <summary>
    /// 停止 mDNS 广播并关闭组播套接字连接。
    /// </summary>
    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        try
        {
            _udpClient?.Close();
            _udpClient?.Dispose();
        }
        catch { }
        _udpClient = null;
    }

    /// <summary>
    /// 释放 mDNS 广播服务所占用的网络资源。
    /// </summary>
    public void Dispose()
    {
        Stop();
    }
}
