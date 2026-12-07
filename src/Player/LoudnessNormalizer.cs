using QmTui.Models;

namespace QmTui.Player;

/// <summary>
/// 根据曲目响度元数据计算线性增益系数。
/// </summary>
public static class LoudnessNormalizer
{
    private const int StereoChannelCount = 2;
    private const float TargetLufsOffsetDb = 4.0f;
    private const float PeakCeilingDb = -1.0f;
    private const float MinGainDb = -30.0f;
    private const float MaxGainDb = 12.0f;
    private const float GainEpsilon = 0.001f;

    /// <summary>
    /// 计算线性响度增益系数。
    /// </summary>
    /// <param name="loudness">曲目响度元数据。</param>
    /// <param name="enabled">是否启用响度均衡。</param>
    /// <param name="sourceChannels">音源声道数。</param>
    /// <returns>线性增益倍数。</returns>
    public static float ComputeLinearGain(LoudnessInfo? loudness, bool enabled, int sourceChannels = StereoChannelCount)
    {
        if (!enabled || loudness is null || sourceChannels > StereoChannelCount)
        {
            return 1.0f;
        }

        float targetGainDb = loudness.GainDb + TargetLufsOffsetDb;
        float maxSafeGainDb = loudness.Peak > 0f
            ? PeakCeilingDb + (float)(-20.0 * Math.Log10(loudness.Peak))
            : PeakCeilingDb;

        float effectiveGainDb = Math.Clamp(Math.Min(targetGainDb, maxSafeGainDb), MinGainDb, MaxGainDb);
        float linear = (float)Math.Pow(10.0, effectiveGainDb / 20.0);
        return Math.Abs(linear - 1.0f) < GainEpsilon ? 1.0f : linear;
    }
}
