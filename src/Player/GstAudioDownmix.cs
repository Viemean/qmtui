using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using QmTui.Models;
using QmTui.Utils;

namespace QmTui.Player;

/// <summary>
/// 负责探测默认音频输出设备声道数，并构建多声道防削波下混与限幅滤镜链。
/// </summary>
internal static partial class GstAudioDownmix
{
    private const string LibGst = "libgstreamer-1.0.so.0";
    private const string LibGLib = "libglib-2.0.so.0";

    // ITU-R BS.775-3 RMS 等能量归一化 5.1 -> 2.0 矩阵（FL/FR=1/√2≈0.7071, FC=SL/SR=0.5, LFE=0.0）
    // 满足 0.7071^2 + 0.5^2 + 0.5^2 = 1.0，配合 rglimiter 兜底同相瞬态峰值
    private const string Matrix51WithLimiter =
        "<<(float)0.7071, (float)0.0, (float)0.5, (float)0.0, (float)0.5, (float)0.0>, " +
        "<(float)0.0, (float)0.7071, (float)0.5, (float)0.0, (float)0.0, (float)0.5>>";

    // ITU-R BS.775-3 峰值和归一化 5.1 -> 2.0 矩阵（FL/FR=1/(1+√2)≈0.4142, FC=SL/SR=0.2929, LFE=0.0）
    // 缺少 rglimiter 插件时使用，满足 0.4142 + 0.2929 + 0.2929 = 1.0 保证线性零削波
    private const string Matrix51WithoutLimiter =
        "<<(float)0.4142, (float)0.0, (float)0.2929, (float)0.0, (float)0.2929, (float)0.0>, " +
        "<(float)0.0, (float)0.4142, (float)0.2929, (float)0.0, (float)0.0, (float)0.2929>>";

    private static readonly Lock s_lock = new();
    private static bool s_probedLimiter;
    private static bool s_hasRgLimiter;

    /// <summary>
    /// 检测当前 GStreamer 环境是否包含 rglimiter（gst-plugins-good / replaygain）元素。
    /// </summary>
    /// <returns>若检测到 rglimiter 元素工厂返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public static bool HasRgLimiter()
    {
        if (s_probedLimiter) return s_hasRgLimiter;
        lock (s_lock)
        {
            if (s_probedLimiter) return s_hasRgLimiter;

            try
            {
                var factory = gst_element_factory_find("rglimiter");
                if (factory != 0)
                {
                    gst_object_unref(factory);
                    s_hasRgLimiter = true;
                }
                else
                {
                    s_hasRgLimiter = false;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Warn("GstAudioDownmix", $"Failed to probe rglimiter plugin: {ex.Message}");
                s_hasRgLimiter = false;
            }

            s_probedLimiter = true;
            AppLogger.Info("GstAudioDownmix", $"GStreamer rglimiter available: {s_hasRgLimiter}");
            return s_hasRgLimiter;
        }
    }

    /// <summary>
    /// 通过 GstDeviceMonitor 探测默认音频输出设备支持的最大声道数；探测失败时兜底返回 2。
    /// </summary>
    /// <returns>默认音频输出设备支持的最大声道数（探测失败时返回 2）。</returns>
    public static int ProbeDefaultOutputChannels()
    {
        nint monitor = 0;
        bool started = false;
        try
        {
            monitor = gst_device_monitor_new();
            if (monitor == 0) return 2;

            gst_device_monitor_add_filter(monitor, "Audio/Sink", 0);
            started = gst_device_monitor_start(monitor);
            if (!started) return 2;

            var list = gst_device_monitor_get_devices(monitor);
            if (list == 0) return 2;

            int? defaultChannels = null;
            int? firstValidChannels = null;

            try
            {
                var node = list;
                while (node != 0)
                {
                    var item = Marshal.PtrToStructure<GList>(node);
                    var device = item.Data;
                    if (device != 0)
                    {
                        try
                        {
                            var isDefault = IsDefaultDevice(device);
                            var channels = ReadDeviceMaxChannels(device);
                            if (channels > 0)
                            {
                                firstValidChannels ??= channels;
                                if (isDefault)
                                {
                                    defaultChannels = channels;
                                }
                            }
                        }
                        finally
                        {
                            gst_object_unref(device);
                        }
                    }

                    node = item.Next;
                }
            }
            finally
            {
                g_list_free(list);
            }

            var resolved = defaultChannels ?? firstValidChannels ?? 2;
            AppLogger.Debug("GstAudioDownmix", $"Probed default audio sink max channels: {resolved}");
            return resolved;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("GstAudioDownmix", $"Failed to probe default output channels, falling back to stereo: {ex.Message}");
            return 2;
        }
        finally
        {
            if (monitor != 0)
            {
                if (started)
                {
                    gst_device_monitor_stop(monitor);
                }
                gst_object_unref(monitor);
            }
        }
    }

    /// <summary>
    /// 根据音源声道数、输出设备声道数和插件可用性构建 playbin 的 audio-filter 描述字符串；直通场景返回 null。
    /// </summary>
    internal static string? BuildFilterDescription(int sourceChannels, int outputChannels, bool hasRgLimiter)
    {
        if (sourceChannels <= 2 || outputChannels >= 6)
        {
            return null;
        }

        if (outputChannels <= 2)
        {
            if (sourceChannels == 6)
            {
                return hasRgLimiter
                    ? $"audioconvert mix-matrix=\"{Matrix51WithLimiter}\" ! audio/x-raw,format=F32LE,channels=2 ! rglimiter"
                    : $"audioconvert mix-matrix=\"{Matrix51WithoutLimiter}\" ! audio/x-raw,channels=2";
            }

            return hasRgLimiter
                ? "audioconvert ! audio/x-raw,format=F32LE,channels=2 ! rglimiter"
                : "audioconvert ! audio/x-raw,channels=2";
        }

        // 3..5 声道设备（如独立 2.1 / 4.0）：保留下游真实声道协商，仅附加软限幅防止削波
        return hasRgLimiter
            ? "audioconvert ! audio/x-raw,format=F32LE ! rglimiter"
            : null;
    }

    /// <summary>
    /// 解析本地 FLAC 头部以补全真实声道数；非本地 FLAC 或已有明确多声道提示时直接返回提示值。
    /// </summary>
    internal static int ResolveEffectiveSourceChannels(string url, int hintChannels)
    {
        if (hintChannels > 2) return hintChannels;
        if (string.IsNullOrEmpty(url) || url.Contains("://", StringComparison.Ordinal)) return hintChannels;
        if (!url.EndsWith(".flac", StringComparison.OrdinalIgnoreCase) || !File.Exists(url)) return hintChannels;

        try
        {
            using var fs = File.OpenRead(url);
            Span<byte> header = stackalloc byte[42];
            int read = fs.Read(header);
            if (read == 42 && AudioQualityHelper.TryParseFlacStreamInfo(header, out _, out _, out var channels) && channels > 2)
            {
                return channels;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug("GstAudioDownmix", $"Failed to inspect local FLAC channel count: {ex.Message}");
        }

        return hintChannels;
    }

    /// <summary>
    /// 从 GStreamer Caps 文本中提取支持的最大音频声道数（兼容固定值、范围 [min, max] 与列表 { a, b }）。
    /// </summary>
    internal static int ParseMaxChannelsFromCaps(string? capsText)
    {
        if (string.IsNullOrWhiteSpace(capsText)) return 0;

        int maxChannels = 0;
        foreach (Match match in ChannelsFieldRegex().Matches(capsText))
        {
            var raw = match.Groups[1].Value;
            foreach (Match numMatch in PositiveIntRegex().Matches(raw))
            {
                if (int.TryParse(numMatch.Value, out var ch) && ch > maxChannels && ch <= 64)
                {
                    maxChannels = ch;
                }
            }
        }

        return maxChannels;
    }

    private static bool IsDefaultDevice(nint device)
    {
        var props = gst_device_get_properties(device);
        if (props == 0) return false;

        try
        {
            return gst_structure_get_boolean(props, "is-default", out var isDef) && isDef != 0;
        }
        finally
        {
            gst_structure_free(props);
        }
    }

    private static int ReadDeviceMaxChannels(nint device)
    {
        var caps = gst_device_get_caps(device);
        if (caps == 0) return 0;

        try
        {
            var strPtr = gst_caps_to_string(caps);
            if (strPtr == 0) return 0;

            try
            {
                var capsText = Marshal.PtrToStringUTF8(strPtr);
                return ParseMaxChannelsFromCaps(capsText);
            }
            finally
            {
                g_free(strPtr);
            }
        }
        finally
        {
            gst_caps_unref(caps);
        }
    }

    [GeneratedRegex(@"channels\s*=\s*(?:\(int\)\s*)?(\[[^\]]+\]|\{[^}]+\}|\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ChannelsFieldRegex();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex PositiveIntRegex();

    [StructLayout(LayoutKind.Sequential)]
    private struct GList
    {
        public nint Data;
        public nint Next;
        public nint Prev;
    }

    [LibraryImport(LibGst, StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint gst_element_factory_find(string name);

    [LibraryImport(LibGst)]
    private static partial nint gst_device_monitor_new();

    [LibraryImport(LibGst, StringMarshalling = StringMarshalling.Utf8)]
    private static partial uint gst_device_monitor_add_filter(nint monitor, string classes, nint caps);

    [LibraryImport(LibGst)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gst_device_monitor_start(nint monitor);

    [LibraryImport(LibGst)]
    private static partial void gst_device_monitor_stop(nint monitor);

    [LibraryImport(LibGst)]
    private static partial nint gst_device_monitor_get_devices(nint monitor);

    [LibraryImport(LibGst)]
    private static partial nint gst_device_get_caps(nint device);

    [LibraryImport(LibGst)]
    private static partial nint gst_device_get_properties(nint device);

    [LibraryImport(LibGst, StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gst_structure_get_boolean(nint structure, string fieldname, out int value);

    [LibraryImport(LibGst)]
    private static partial void gst_structure_free(nint structure);

    [LibraryImport(LibGst)]
    private static partial nint gst_caps_to_string(nint caps);

    [LibraryImport(LibGst)]
    private static partial void gst_caps_unref(nint caps);

    [LibraryImport(LibGst)]
    private static partial void gst_object_unref(nint obj);

    [LibraryImport(LibGLib)]
    private static partial void g_list_free(nint list);

    [LibraryImport(LibGLib)]
    private static partial void g_free(nint mem);
}
