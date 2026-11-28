using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimdImaging.Comparison;

/// <summary>
/// Persists one random-chain run as JSON, and diffs two of them chain by chain.
/// </summary>
/// <remarks>
/// <para>
/// The Markdown report is written for a reader: it explains, it groups, and it summarises with a geometric mean.
/// That last part is what this type exists to avoid. A geometric mean over per-chain allocation ratios moves the
/// wrong way when a few outliers are fixed — the 3368 KiB chain becoming 206 KiB drops a 0.07x term out of the
/// product, so the mean rises even though every chain got smaller or stayed the same. Comparing absolute bytes per
/// chain has no such failure mode, and it is the question actually being asked: did any chain get worse?
/// </para>
/// <para>
/// Chains are paired by their <c>Label</c> (the operator sequence), not by index: an index only means the same
/// chain across runs when the pool, the seeds and the lengths are all unchanged, which is exactly what a code
/// change under test can invalidate. A label that exists on one side only is reported as such rather than
/// silently paired with the wrong row.
/// </para>
/// </remarks>
internal static class ChainRecords
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>One run: what was measured, on what machine, all 36 chains.</summary>
    internal sealed record Run(
        string Date,
        string Machine,
        string SourceSha,
        int Width,
        int Height,
        List<RandomChain.ChainRecord> Chains);

    /// <summary>Writes the run beside the Markdown report, named the same way so a tag keeps both together.</summary>
    internal static void Save(List<RandomChain.ChainRecord> chains, int width, int height)
    {
        if (chains.Count == 0)
            return;

        Directory.CreateDirectory(Paths.Results);
        var tag = Environment.GetEnvironmentVariable("SIMDIMAGING_COMPARE_TAG");
        var stem = Env.Date + (string.IsNullOrEmpty(tag) ? "" : "." + tag) + "." + width + "x" + height + ".chains";
        var run = new Run(Env.Date, Env.MachineLine, Env.SourceSha ?? "", width, height, chains);
        File.WriteAllText(Path.Combine(Paths.Results, stem + ".json"),
            JsonSerializer.Serialize(run, Options), new System.Text.UTF8Encoding(false));
    }

    /// <summary>
    /// Diffs a baseline run against a current one and writes the table. Returns the number of chains whose
    /// allocation grew or shrank beyond the noise band.
    /// </summary>
    /// <param name="baselinePath">JSON written by <see cref="Save"/> from the reference build.</param>
    /// <param name="currentPath">JSON from the build under test.</param>
    /// <param name="report">Where the table goes.</param>
    /// <param name="noiseKiB">Per-chain change below this is reported as noise, because pool warm-up varies by
    /// roughly this much between processes.</param>
    internal static (int Grown, int Shrunk, int Unpaired) Diff(
        string baselinePath, string currentPath, Report report, long noiseKiB = 32)
    {
        var baseline = Load(baselinePath);
        var current = Load(currentPath);

        if (baseline.Width != current.Width || baseline.Height != current.Height)
            throw new InvalidOperationException(
                $"Sizes differ: baseline is {baseline.Width}x{baseline.Height}, current is " +
                $"{current.Width}x{current.Height}. A diff is only meaningful at one size.");

        report.Heading(2, $"随机链逐条对照（{current.Width}×{current.Height}）");
        report.Line($"> 基线：`{Path.GetFileName(baselinePath)}`（{baseline.Date}，源码 `{baseline.SourceSha}`）");
        report.Line($"> 当前：`{Path.GetFileName(currentPath)}`（{current.Date}，源码 `{current.SourceSha}`）");
        report.Line($"> 配对按链本身（算子序列），不按序号 —— 序号只在算子池、种子和长度都没变时才对应同一条链。");
        report.Line($"> 判读用**绝对字节**，不用几何平均：几何平均在「几条极值被修好」时方向是反的"
                  + "（3368 KiB 降到 206 KiB 会把一个 0.07× 因子移出连乘，均值反而上升）。"
                  + $"单链变化小于 {noiseKiB} KiB 记为噪声。");
        report.Line();

        var byLabel = baseline.Chains
            .GroupBy(c => c.Label)
            .ToDictionary(g => g.Key, g => g.First());

        var paired = new List<(RandomChain.ChainRecord Base, RandomChain.ChainRecord Cur)>();
        var unpaired = new List<RandomChain.ChainRecord>();
        foreach (var cur in current.Chains)
        {
            if (byLabel.TryGetValue(cur.Label, out var b))
                paired.Add((b, cur));
            else
                unpaired.Add(cur);
        }

        var noiseBytes = noiseKiB * 1024;
        var grown = paired.Count(p => p.Cur.OursAllocBytes - p.Base.OursAllocBytes > noiseBytes);
        var shrunk = paired.Count(p => p.Base.OursAllocBytes - p.Cur.OursAllocBytes > noiseBytes);

        report.Table(
            ["链", "步数", "基线分配", "当前分配", "变化", "基线 ms", "当前 ms"],
            paired
                .OrderByDescending(p => p.Cur.OursAllocBytes - p.Base.OursAllocBytes)
                .Select(p =>
                {
                    var delta = p.Cur.OursAllocBytes - p.Base.OursAllocBytes;
                    var change = Math.Abs(delta) <= noiseBytes
                        ? (Math.Abs(delta) < 1024 ? "0" : $"{(delta > 0 ? "+" : "")}{delta / 1024}K（噪声）")
                        : $"{(delta > 0 ? "+" : "")}{delta * 100.0 / Math.Max(1, p.Base.OursAllocBytes):F0}%";
                    return new[]
                    {
                        p.Cur.Label,
                        p.Cur.Steps.ToString(CultureInfo.InvariantCulture),
                        K(p.Base.OursAllocBytes),
                        K(p.Cur.OursAllocBytes),
                        change,
                        F(p.Base.OursMs),
                        F(p.Cur.OursMs),
                    };
                }));

        var baseTotal = paired.Sum(p => p.Base.OursAllocBytes);
        var curTotal = paired.Sum(p => p.Cur.OursAllocBytes);
        report.Line($"> **合计分配**：{K(baseTotal)} → {K(curTotal)}"
                  + (baseTotal > 0 ? $"（{(curTotal - baseTotal) * 100.0 / baseTotal:+0;-0}%）" : "")
                  + $"。变大 {grown} 条，变小 {shrunk} 条，仅单侧存在 {unpaired.Count} 条。");
        report.Line();

        if (unpaired.Count > 0)
        {
            report.Line($"> 以下 {unpaired.Count} 条链只在当前运行里出现，无法配对（算子池或种子变了）：");
            report.Line();
            report.Table(["链", "步数", "当前分配"],
                unpaired.Select(c => new[] { c.Label, c.Steps.ToString(CultureInfo.InvariantCulture), K(c.OursAllocBytes) }));
        }

        return (grown, shrunk, unpaired.Count);
    }

    private static Run Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"No chain records at '{path}'. Write them with mode `randomchain` and a " +
                "SIMDIMAGING_COMPARE_TAG so the run keeps its own JSON.", path);

        return JsonSerializer.Deserialize<Run>(File.ReadAllText(path), Options)
            ?? throw new InvalidDataException($"'{path}' did not contain a run.");
    }

    /// <summary>Reads a run, for callers that already know the path.</summary>
    internal static Run LoadRun(string path) => Load(path);

    /// <summary>
    /// The most recently written records for one size, or null when none exist.
    /// </summary>
    /// <remarks>
    /// Ordering is by write time, not by the date in the name: several tagged runs on one day share a date, and the
    /// one just written is the one the report is about.
    /// </remarks>
    internal static string? LatestPath(int width, int height)
    {
        if (!Directory.Exists(Paths.Results))
            return null;

        return Directory.EnumerateFiles(Paths.Results, $"*.{width}x{height}.chains.json")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static string K(long bytes) => bytes >= 1024 * 1024
        ? (bytes / (1024.0 * 1024)).ToString("F1", CultureInfo.InvariantCulture) + "M"
        : (bytes / 1024.0).ToString("F0", CultureInfo.InvariantCulture) + "K";

    private static string F(double ms) => ms.ToString("F2", CultureInfo.InvariantCulture);
}
