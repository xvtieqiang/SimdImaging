using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using System.Text;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Fusion;

/// <summary>Counts of four-channel visits, independent of machine prices. Keep the five dot
/// product shapes distinct until a team is selected, including repeated support and edge tails.</summary>
internal readonly record struct KernelWork(double Generic = 0, double Contiguous = 0, double Uniform = 0,
    double Indexed = 0, double Single = 0, double Paired = 0)
{
    internal double Visits => Generic + Contiguous + Uniform + Indexed + Single + Paired;
    internal double Time(TeamCost team) => team.Kernels is { } rates
        ? Generic * team.Tap + Contiguous * rates.Contiguous + Uniform * rates.Uniform +
          Indexed * rates.Indexed + Paired * rates.Paired + Single * rates.Single
        : Visits * team.Tap;

    public static KernelWork operator +(KernelWork a, KernelWork b) => new(a.Generic + b.Generic,
        a.Contiguous + b.Contiguous, a.Uniform + b.Uniform, a.Indexed + b.Indexed, a.Single + b.Single, a.Paired + b.Paired);
    public static KernelWork operator *(KernelWork a, double n) => new(a.Generic * n,
        a.Contiguous * n, a.Uniform * n, a.Indexed * n, a.Single * n, a.Paired * n);
}

/// <summary>Relative time per visit and per word, plus dispatch time in serial tap units.</summary>
internal readonly record struct TeamCost(int Workers, double Tap, double Word, double Launch,
    KernelRates? Kernels = null);

internal readonly record struct KernelRates(double Contiguous, double Uniform, double Indexed, double Paired, double Single,
    double Copy1, double Copy2, double Copy4, double Copy8, double Copy16)
{
    internal static KernelRates Interpolate(KernelRates a, KernelRates b, double t)
    {
        double Mix(double x, double y) => x + (y - x) * t;
        return new(Mix(a.Contiguous, b.Contiguous), Mix(a.Uniform, b.Uniform), Mix(a.Indexed, b.Indexed),
            Mix(a.Paired, b.Paired), Mix(a.Single, b.Single), Mix(a.Copy1, b.Copy1), Mix(a.Copy2, b.Copy2), Mix(a.Copy4, b.Copy4),
            Mix(a.Copy8, b.Copy8), Mix(a.Copy16, b.Copy16));
    }

    // A copy of N bytes accounts for 2*N logical accesses. Interpolate durations per word
    // between measured working sets, with constant extensions outside the probe range.
    internal double CopyTime(double bytes, double sustained)
    {
        ReadOnlySpan<double> samples = [Copy1, Copy2, Copy4, Copy8, Copy16, sustained];
        var size = bytes / (1 << 20);
        if (size <= 1) return Copy1;
        if (size >= 32) return sustained;
        var i = Math.ILogB(size);
        return samples[i] + (size / (1 << i) - 1) * (samples[i + 1] - samples[i]);
    }
}

/// <summary>Rates are fixed for the process lifetime. Only an explicit offline probe measures them.</summary>
internal sealed class ScheduleMachine(double wordCost, TeamCost[]? samples)
{
    internal const string Variable = "SIMDIMAGING_SCHEDULE_PROFILE";
    internal static readonly ScheduleMachine Current = Parse(Environment.GetEnvironmentVariable(Variable));
    public double WordCost { get; } = wordCost;
    public IReadOnlyList<TeamCost>? Teams { get; } = samples is null ? null : Array.AsReadOnly(samples);
    public bool Calibrated => samples is not null;

    internal static string Identity
    {
        get
        {
            var machine = $"{Environment.MachineName}|{RuntimeInformation.OSDescription}|{RuntimeInformation.ProcessArchitecture}|" +
                $"{Environment.ProcessorCount}|{Environment.Version}|{Vector<float>.Count}|{Avx2.IsSupported}|{Fma.IsSupported}|" +
                $"{Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")}|{Environment.GetEnvironmentVariable("DOTNET_TieredCompilation")}";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(machine)));
        }
    }

    internal string? Encode()
    {
        if (samples is null) return null;
        if (samples.Any(team => team.Kernels is null))
            throw new InvalidOperationException("Calibrated rates require kernel coefficients.");
        const string version = "v4";
        var encoded = new StringBuilder(FormattableString.Invariant($"{version}:{Identity}:{WordCost:R}"));
        foreach (var team in samples)
        {
            encoded.Append(FormattableString.Invariant($":{team.Workers}:{team.Tap:R}:{team.Word:R}:{team.Launch:R}"));
            if (team.Kernels is { } k)
            {
                encoded.Append(FormattableString.Invariant($":{k.Contiguous:R}:{k.Uniform:R}:{k.Indexed:R}:{k.Paired:R}:{k.Single:R}"));
                encoded.Append(FormattableString.Invariant($":{k.Copy1:R}:{k.Copy2:R}:{k.Copy4:R}:{k.Copy8:R}:{k.Copy16:R}"));

            }
        }
        return encoded.ToString();
    }

    internal static ScheduleMachine Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(1, null);
        var fields = text.Split(':');
        const int stride = 14;
        if (fields.Length < 3 + stride || (fields.Length - 3) % stride != 0 || fields[0] != "v4" || fields[1] != Identity)
            throw new InvalidOperationException($"{Variable} does not match this machine, runtime or SIMD tier. Recalibrate or clear it.");
        static double Read(string field)
        {
            if (!double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value) || value < 0 || value > long.MaxValue)
                throw new InvalidOperationException($"Invalid machine rates in {Variable}.");
            return value;
        }
        var word = Read(fields[2]);
        var teams = new TeamCost[(fields.Length - 3) / stride];
        var expected = 1;
        for (int i = 0, offset = 3; i < teams.Length; i++, offset += stride)
        {
            var t = new TeamCost(expected, Read(fields[offset + 1]), Read(fields[offset + 2]), Read(fields[offset + 3]));
            if (word == 0 || Read(fields[offset]) != expected || t.Tap < 1.0 / expected || t.Word < 1.0 / expected ||
                (i == 0 ? t != new TeamCost(1, 1, 1, 0) : t.Launch == 0) ||
                (expected == Environment.ProcessorCount) != (i == teams.Length - 1))
                throw new InvalidOperationException($"Incomplete or invalid team measurements in {Variable}.");

            {
                double Positive(int n)
                {
                    var value = Read(fields[offset + n]);
                    if (value == 0) throw new InvalidOperationException($"Missing kernel rate in {Variable}.");
                    return value;
                }
                t = t with { Kernels = new KernelRates(Positive(4), Positive(5), Positive(6), Positive(7),
                    Positive(8), Positive(9), Positive(10), Positive(11), Positive(12), Positive(13)) };
            }
            teams[i] = t;
            expected = Math.Min(Environment.ProcessorCount, 2 * expected);
        }
        return new(word, teams);
    }

    // A 4x measured speedup at 16 workers does not imply 4x at 4 workers. Interpolate
    // time coefficients between measured teams. Beyond the last team assume no further gain.
    internal TeamCost Team(int owners)
    {
        if (samples is null) return new(owners, 1.0 / owners, 1, RowParallel.MinWorkPixels * (1 - 1.0 / owners));
        var left = samples[0];
        foreach (var right in samples)
        {
            if (owners == right.Workers) return right;
            if (owners < right.Workers)
            {
                var t = (double)(owners - left.Workers) / (right.Workers - left.Workers);
                return new(owners, left.Tap + t * (right.Tap - left.Tap), left.Word + t * (right.Word - left.Word),
                    left.Launch + t * (right.Launch - left.Launch), left.Kernels is { } a && right.Kernels is { } b
                        ? KernelRates.Interpolate(a, b, t) : null);
            }
            left = right;
        }
        return left;
    }

    internal SchedulePrice Price(double work, double localBytes, double sharedBytes, int owners, int starts) =>
        Price(new KernelWork(work), localBytes, sharedBytes, owners, starts);

    internal SchedulePrice Price(KernelWork work, double localBytes, double sharedBytes, int owners, int starts)
    {
        var team = Team(owners);
        var bandwidth = team.Kernels?.CopyTime(sharedBytes / 2, team.Word)
            ?? (Calibrated ? team.Word : PortableCopy(sharedBytes / 2, owners));
        return new(work.Time(team) + starts * team.Launch, (localBytes * team.Tap + sharedBytes * bandwidth) / sizeof(float));
    }

    // Without a machine profile a parallel frame copy scales with the worker count while the
    // frame stays inside a typical last-level cache, then saturates toward half that scaling
    // once the copy spills to memory. The knee is deliberately wide: the planner only needs
    // the right ordering between an intermediate frame and repeated arithmetic, not a
    // microsecond prediction. Calibrated machines use their measured copy curve instead.
    private static double PortableCopy(double bytes, int owners)
    {
        const double cacheKnee = 1.0 * 1024 * 1024;
        const double memoryKnee = 12.0 * 1024 * 1024;
        var scale = bytes <= cacheKnee ? 0.25
            : bytes >= memoryKnee ? 2.0
            : 0.25 + ((bytes - cacheKnee) / (memoryKnee - cacheKnee)) * 1.75;
        return scale / Math.Max(1, owners);
    }

    // For a fixed batch the interpolated price is affine between samples, so only knots
    // and the last feasible team can minimize it. The portable curve is monotone in 1/P.
    internal int BestTeam(double work, int bound) => BestTeam(new KernelWork(work), bound);

    internal int BestTeam(KernelWork work, int bound)
    {
        if (bound <= 1) return 1;
        if (samples is null) return work.Visits <= RowParallel.MinWorkPixels ? 1 : bound;
        var best = 1;
        var price = work.Time(samples[0]);
        foreach (var team in samples)
        {
            if (team.Workers >= bound) break;
            var cost = work.Time(team) + team.Launch;
            if (cost < price) (best, price) = (team.Workers, cost);
        }
        return Price(work, 0, 0, bound, 1).Work < price ? bound : best;
    }
}
