using SimdImaging.Abstractions;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>
/// The resident memory this library keeps between calls, and the knobs for it: per-thread float scratch,
/// shared reconstruction-weight tables, and shared large pixel buffers. Small pixel buffers belong to the
/// backing ArrayPool and are not included in these retention figures.
/// <para>
/// The scratch figures describe <b>the calling thread</b>, because the storage is thread-local — that is
/// the property that makes the pool lock-free and the output byte-identical regardless of worker count, and
/// it is not negotiable. A process-wide total would need a registry updated on the hot path. Trim and
/// SetLimits are likewise per-thread for the scratch; the weight cache and shared pixel pool are process-wide.
/// </para>
/// </summary>
public static class MemoryBudget
{
    /// <summary>What is held right now, plus the counters since the process started.</summary>
    public static MemoryBudgetSnapshot Snapshot() =>
        new(FloatScratch.Statistics, WeightTable.Statistics)
        {
            ExecutionScratchRetainedBytes=FloatScratch.ExecutionRetainedBytes,
            ExecutionScratchRetainedBytesLimit=FloatScratch.ExecutionRetainedBytesLimit,
            ExecutionScratchActiveLeases=FloatScratch.ExecutionActiveLeases,
            PixelPoolRetainedBytes = ArrayPixelPool.Shared.RetainedBytes,
            PixelPoolRetainedBytesLimit = ArrayPixelPool.Shared.RetainedBytesLimit,
        };

    /// <summary>
    /// Releases every idle buffer on the calling thread, every cached weight table, and the shared pixel
    /// pool's retained large blocks. Pixels in use are untouched: a buffer that is rented is not retained.
    /// </summary>
    public static void Trim()
    {
        FloatScratch.Trim();
        FloatScratch.TrimExecution();
        WeightTable.TrimCache();
        ArrayPixelPool.Shared.Trim();
    }

    /// <summary>
    /// Changes a retention budget. Null leaves that budget alone; lowering a budget evicts idle storage
    /// immediately. A request larger than a cache budget is served normally and is not retained.
    /// </summary>
    /// <param name="scratchRetainedBytes">Idle scratch one thread may keep, in bytes.</param>
    /// <param name="scratchBufferBytes">The largest single scratch buffer a thread keeps; bigger ones are
    /// handed out and then dropped.</param>
    /// <param name="weightCacheBytes">Bytes of reconstruction-weight tables to cache.</param>
    /// <param name="weightCacheEntries">How many distinct size pairs to cache.</param>
    /// <param name="pixelPoolRetainedBytes">Idle large-buffer bytes kept across all shared pixel-pool sizes.</param>
    /// <exception cref="ArgumentOutOfRangeException">A value is negative.</exception>
    /// <exception cref="ArgumentException">The single-buffer cap exceeds the retained budget.</exception>
    public static void SetLimits(long? scratchRetainedBytes = null, long? scratchBufferBytes = null,
        long? weightCacheBytes = null, int? weightCacheEntries = null, long? pixelPoolRetainedBytes = null)
    {
        var retained = scratchRetainedBytes ?? FloatScratch.RetainedBytesLimit;
        var buffer = scratchBufferBytes ?? Math.Min(FloatScratch.BufferBytesLimit, retained);
        ArgumentOutOfRangeException.ThrowIfNegative(retained, nameof(scratchRetainedBytes));
        ArgumentOutOfRangeException.ThrowIfNegative(buffer, nameof(scratchBufferBytes));
        if (buffer > retained)
            throw new ArgumentException(
                "A single scratch buffer cannot exceed the retained budget; it would never fit.", nameof(scratchBufferBytes));

        if (weightCacheBytes is { } weights)
            ArgumentOutOfRangeException.ThrowIfNegative(weights);

        if (weightCacheEntries is { } entries)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(entries);
        if (pixelPoolRetainedBytes is { } pixelBytes)
            ArgumentOutOfRangeException.ThrowIfNegative(pixelBytes);

        // Validate the whole request before changing any limit. Each cache applies its update under its own
        // ownership rule: scratch is local to this thread; shared weights use the cache lock.
        if (scratchRetainedBytes is not null || scratchBufferBytes is not null)
            FloatScratch.SetLimits(retained, buffer);
        WeightTable.SetLimits(weightCacheBytes, weightCacheEntries);
        if (pixelPoolRetainedBytes is { } pixelLimit)
            ArrayPixelPool.Shared.SetRetainedBytesLimit(pixelLimit);
    }

    /// <summary>Bounds idle execution-owned scratch across all workers. Active leases remain valid; a block
    /// above the idle budget is served normally and dropped when its execution lease is released.</summary>
    public static void SetExecutionScratchLimit(long retainedBytes)=>FloatScratch.SetExecutionLimit(retainedBytes);

    /// <summary>Restores the defaults and clears the counters (tests only).</summary>
    internal static void ResetForTests()
    {
        FloatScratch.ResetForTests();
        FloatScratch.TrimExecution();
        FloatScratch.SetExecutionLimit(64L<<20);
        WeightTable.ResetForTests();
        ArrayPixelPool.Shared.SetRetainedBytesLimit(ArrayPixelPool.DefaultRetainedBytes);
    }
}

/// <summary>One reading of <see cref="MemoryBudget.Snapshot"/>.</summary>
/// <param name="Scratch">The calling thread's float-scratch pool.</param>
/// <param name="WeightCache">The shared reconstruction-weight cache.</param>
public sealed record MemoryBudgetSnapshot(ScratchStatistics Scratch, WeightCacheStatistics WeightCache)
{
    /// <summary>Idle float scratch retained globally after execution leases have been released.</summary>
    public long ExecutionScratchRetainedBytes {get;init;}
    /// <summary>The global idle execution-scratch budget.</summary>
    public long ExecutionScratchRetainedBytesLimit {get;init;}
    /// <summary>Execution-owned scratch leases that have not yet been disposed.</summary>
    public int ExecutionScratchActiveLeases {get;init;}

    /// <summary>Idle large-buffer bytes in the shared pixel pool; small arrays belong to ArrayPool.</summary>
    public long PixelPoolRetainedBytes { get; init; }
    /// <summary>The shared pixel pool's idle large-buffer budget.</summary>
    public long PixelPoolRetainedBytesLimit { get; init; }
}

/// <summary>
/// Predicts what a plan will hold, before it runs. The structural terms are arithmetic the executor
/// controls; the per-worker term is whatever the steps declared through <c>PlanStep.Scratch</c>, which is
/// why <see cref="MemoryEstimate.HasEstimatedTerms"/> exists.
/// <para>
/// The physical binding supplies the folded steps, partitions and storage lifetimes used by the executor.
/// Arithmetic is checked so an invalid size cannot wrap around to a small budget.
/// </para>
/// </summary>
public static class MemoryEstimator
{
    /// <summary>Estimates a plan against a concrete source.</summary>
    /// <param name="source">The pixels the plan would run on.</param>
    /// <param name="plan">The plan.</param>
    /// <param name="options">The same options the executor will read: the fusion switch, the force flag, the
    /// degree and the band policy. Passing the executor's own object is the point — an estimate built from a
    /// different set of knobs describes a shape nothing runs.</param>
    /// <exception cref="ArgumentNullException"><paramref name="plan"/> or <paramref name="options"/> is null.</exception>
    public static MemoryEstimate Estimate(PixelView source, ProcessingPlan plan, ExecuteOptions options) =>
        Estimate(source, plan, options, observe: false);

    /// <summary>
    /// The same estimate for a run with a <see cref="PlanObserver"/>. An observer forces the step-by-step path
    /// (it must see every step's full output), so the fusion switch is overruled exactly as
    /// <c>ProcessingPlan</c> overrules it. Internal because a caller outside this assembly cannot supply one.
    /// </summary>
    internal static MemoryEstimate Estimate(PixelView source, ProcessingPlan plan, ExecuteOptions options,
        bool observe)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(options);

        return plan.Bind(source.Width, source.Height, source.Format, options, observe).Estimate;
    }

    private static MemoryEstimate WithResize(MemoryEstimate estimate, FrameResizeLayout resize, bool hasSteps)
    {
        var input = estimate.InputBytes;
        var output = checked((long)resize.Sampling.Width * resize.Sampling.Height * resize.Sampling.Format.BytesPerPixel());
        var peak = hasSteps ? Math.Max(estimate.PeakBytes, checked(input + resize.PeakBytes)) : resize.PeakBytes;
        // A trailing resize overwrites the plan's result with a frame of a different size and keeps that
        // intermediate alive as the resize input. Report the largest engine-owned buffer peak, not the sum
        // of windows from the step phase and the frame from the resize phase: those phases never overlap.
        var scratch = hasSteps
            ? checked(input + Math.Max(0L, estimate.PlanScratchBytes - output))
            : 0L;
        return estimate with
        {
            OutputBytes = output,
            PlanScratchBytes = scratch,
            PeakBytes = peak,
            Workers = Math.Max(estimate.Workers, resize.Workers),
            PerWorkerBytes = Math.Max(estimate.PerWorkerBytes, resize.WorkerBytes),
            PerWorkerPeakBytes = Math.Max(estimate.PerWorkerPeakBytes, resize.ScratchBytes),
            OperatorScratchPeakBytes = Math.Max(estimate.OperatorScratchPeakBytes, resize.ScratchBytes),
        };
    }

    /// <summary>Estimates a plan from geometry alone, without an image in hand.</summary>
    /// <remarks>
    /// <paramref name="bandRows"/> follows the same convention as <see cref="ProcessingPlan.BandRows"/>: 0 means
    /// "the executor sizes it", and the halo- and cache-aware band is computed from the steps; any positive value
    /// is the caller's geometry and is estimated literally.
    /// </remarks>
    /// <param name="width">Source width.</param>
    /// <param name="height">Source height.</param>
    /// <param name="format">Working format.</param>
    /// <param name="steps">The steps that would run.</param>
    /// <param name="options">The executor's options: fusion switch, force flag and degree.</param>
    /// <param name="bandRows">Rows per band; 0 lets the estimator size it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="steps"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive, or the degree is negative.</exception>
    /// <exception cref="OverflowException">The image is large enough that the estimate overflows 64 bits.</exception>
    public static MemoryEstimate Estimate(int width, int height, WorkingFormat format,
        IReadOnlyList<PlanStep> steps, ExecuteOptions options, int bandRows = 0)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(steps);
        return new PhysicalRun(steps, PhysicalRun.BindKey(0, width, height, format, bandRows, options, false)).Estimate;
    }

    internal static MemoryEstimate EstimateBound(PhysicalRun run)
    {
        var binding = run.Binding;
        var full = checked((long)binding.Width * binding.Height * binding.Format.BytesPerPixel());
        long peak = checked(2 * full), planScratch = 0, perWorker = 0, perWorkerPeak = 0, shared = 0, operatorPeak = 0;
        var workers = 1;
        var undeclared = 0;
        for (var i = 0; i < run.Segments.Length; i++)
        {
            var segment = run.Segments[i];
            // The borrowed original survives every segment. After the first, the current input is an
            // additional owned image that stays live until the next destination has been filled.
            var windows = checked(segment.Layout.WindowBytes + (i == 0 ? 0L : full));
            var scratch = segment.Scratch;
            planScratch = Math.Max(planScratch, windows);
            workers = Math.Max(workers, segment.Workers);
            undeclared += scratch.Undeclared;
            perWorker = Math.Max(perWorker, scratch.PerWorker);
            perWorkerPeak = Math.Max(perWorkerPeak, checked(scratch.PerWorker * segment.Workers));
            shared = Math.Max(shared, scratch.Shared);
            operatorPeak = Math.Max(operatorPeak, scratch.PeakBytes);
            peak = Math.Max(peak, checked(2 * full + windows + scratch.PeakBytes));
        }
        var estimate = new MemoryEstimate(full, full, planScratch, perWorker, workers, peak)
        {
            PerWorkerPeakBytes = perWorkerPeak,
            WholeImageScratchBytes = shared,
            OperatorScratchPeakBytes = operatorPeak,
            UndeclaredSteps = undeclared,
        };
        return run.TrailingResize is { } resize ? WithResize(estimate, resize, run.Steps.Count > 0) : estimate;
    }
}
