using System.Globalization;

namespace SimdImaging.Comparison;

/// <summary>
/// How many samples a random-chain case takes. Defaults are the cheapest settings that still produce a stable
/// median, and each can be raised from the environment for a run that has to be quoted.
/// </summary>
/// <remarks>
/// <para>
/// The cost model is what forced this to be adjustable: one case runs two chains (ours and the oracle) through
/// warm-up, five timing rounds of twenty milliseconds, and twenty allocation batches. At 36 cases that is roughly
/// three minutes per size, so a four-size group is ten minutes and the nineteen-size sweep was abandoned at
/// thirty-six. Most of that time buys precision the conclusions do not need — a median over three rounds of ten
/// milliseconds is still a median, and the allocation protocol's five samples exist to reject a warm-up outlier,
/// which two already do.
/// </para>
/// <para>
/// The allocation count matters more than the timing count for repeatability: allocation is measured per call in
/// whole kilobytes, so a single sample can be biased by a pool's first rent. Two batches of two keep that guard
/// at a quarter of the cost.
/// </para>
/// </remarks>
internal static class Sampling
{
    /// <summary>Timing rounds per runner.</summary>
    internal static int TimeRounds { get; } = Read("SIMDIMAGING_TIME_ROUNDS", 3, 1, 20);

    /// <summary>Milliseconds each timing round runs for.</summary>
    internal static int SampleMs { get; } = Read("SIMDIMAGING_SAMPLE_MS", 10, 2, 200);

    /// <summary>Calls per allocation sample; the total is divided by this.</summary>
    internal static int AllocBatch { get; } = Read("SIMDIMAGING_ALLOC_BATCH", 2, 1, 16);

    /// <summary>Allocation samples whose median is reported.</summary>
    internal static int AllocSamples { get; } = Read("SIMDIMAGING_ALLOC_SAMPLES", 3, 1, 11);

    /// <summary>Whether the reduced settings are in effect, for the report's provenance line.</summary>
    internal static bool IsFast => TimeRounds <= 3 && AllocSamples <= 3;

    internal static string Describe() =>
        $"时间 {TimeRounds} 轮 × {SampleMs} ms，分配 {AllocBatch} 次/批 × {AllocSamples} 批取中位";

    private static int Read(string name, int fallback, int min, int max)
    {
        var text = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrEmpty(text)
            || !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return fallback;

        return Math.Clamp(value, min, max);
    }
}
