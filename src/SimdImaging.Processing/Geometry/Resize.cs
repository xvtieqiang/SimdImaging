using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Geometry;

/// <summary>
/// Per-destination-pixel filter taps for one axis: a start index into the source, a fixed number of taps and
/// normalized weights. Fixed tap count (zero padded at the ends) keeps the inner loop branch-free and leaves
/// room for a vectorized version later.
/// </summary>
/// <summary>What the reconstruction-weight cache holds, as <c>MemoryBudget.Snapshot()</c> reports it.</summary>
/// <param name="Entries">Cached size combinations.</param>
/// <param name="Bytes">Their total managed size.</param>
/// <param name="Hits">Builds served from the cache.</param>
/// <param name="Misses">Builds that had to compute a table.</param>
/// <param name="Evictions">Tables dropped by the budget or by a trim.</param>
/// <param name="BudgetBytes">The byte budget in force.</param>
/// <param name="MaxEntries">The entry cap in force.</param>
public readonly record struct WeightCacheStatistics(
    int Entries,
    long Bytes,
    long Hits,
    long Misses,
    long Evictions,
    long BudgetBytes,
    int MaxEntries)
{
    /// <summary>Hits over all requests, 0 when nothing has been requested.</summary>
    public double HitRate => Hits + Misses == 0 ? 0 : (double)Hits / (Hits + Misses);
}

internal sealed class WeightTable
{
    private WeightTable(int sourceLength, int taps, int[] starts, float[] weights)
    {
        Taps = taps;
        Starts = starts;
        Weights = weights;
        // Starts are monotone. Only complete, unclamped footprints qualify. Prove the shared phase
        // from coefficient bits, including signed zero, independently of sampler and scale ratio.
        var first = 0;
        var end = starts.Length;
        while (first < end && starts[first] < 0) first++;
        while (end > first && starts[end - 1] > sourceLength - taps) end--;
        FirstInterior = first;
        EndInterior = end;
        var bits = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(weights.AsSpan());
        SinglePhase = end - first >= 4 && bits.Slice(first * taps, (end - first - 1) * taps)
            .SequenceEqual(bits.Slice((first + 1) * taps, (end - first - 1) * taps));
        // Two neighbouring output pixels use overlapping runs of four source pairs. Verify both
        // the spacing and the phase once, including on non-integral shapes with short interiors.
        PairedPhase = SinglePhase && taps == 8;
        for (var i = first + 1; PairedPhase && i < end; i++)
            PairedPhase = starts[i] - starts[i - 1] == 2;
        Bytes = (long)starts.Length * sizeof(int) + (long)weights.Length * sizeof(float);
        if (!SinglePhase && Vector256.IsHardwareAccelerated && VectorOutputs >= 4)
        {
            // Flat tap-major vector layout: each eight-output group stores, for every tap, four
            // pair-broadcast vectors [w(2p) x4, w(2p+1) x4] followed by the four pairs. One weight
            // base pointer then advances by a constant stride inside the tap loop.
            var count = VectorOutputs;
            var groups = count / 8;
            var remainder = count % 8;
            var floats = checked(groups * taps * 32 + (remainder == 4 ? taps * 16 : 0));
            var packedBytes = checked((long)floats * sizeof(float));
            if (packedBytes <= MaxPackedBytes)
            {
                var packed = new float[floats];
                var offset = 0;
                for (var g = 0; g < groups; g++)
                {
                    var x0 = FirstInterior + g * 8;
                    for (var k = 0; k < taps; k++)
                    for (var pair = 0; pair < 4; pair++)
                    {
                        var a = weights[(x0 + pair * 2) * taps + k];
                        var b = weights[(x0 + pair * 2 + 1) * taps + k];
                        packed[offset] = a;
                        packed[offset + 1] = a;
                        packed[offset + 2] = a;
                        packed[offset + 3] = a;
                        packed[offset + 4] = b;
                        packed[offset + 5] = b;
                        packed[offset + 6] = b;
                        packed[offset + 7] = b;
                        offset += 8;
                    }
                }

                if (remainder == 4)
                {
                    var x0 = FirstInterior + groups * 8;
                    for (var k = 0; k < taps; k++)
                    for (var pair = 0; pair < 2; pair++)
                    {
                        var a = weights[(x0 + pair * 2) * taps + k];
                        var b = weights[(x0 + pair * 2 + 1) * taps + k];
                        packed[offset] = a;
                        packed[offset + 1] = a;
                        packed[offset + 2] = a;
                        packed[offset + 3] = a;
                        packed[offset + 4] = b;
                        packed[offset + 5] = b;
                        packed[offset + 6] = b;
                        packed[offset + 7] = b;
                        offset += 8;
                    }
                }

                PackedWeights = packed;
                Bytes = checked(Bytes + packedBytes);
            }
        }
    }

    internal int FirstInterior { get; }
    internal int EndInterior { get; }
    internal int VectorOutputs => Vector128.IsHardwareAccelerated ? (EndInterior - FirstInterior) & ~3 : 0;
    internal bool SinglePhase { get; }
    internal bool PairedPhase { get; }
    public int Taps { get; }
    public int[] Starts { get; }
    public float[] Weights { get; }
    internal float[]? PackedWeights { get; }
    private const long MaxPackedBytes = 2L << 20;

    /// <summary>Managed bytes this table holds; what the cache budget is measured in.</summary>
    public long Bytes { get; }

    // Weights depend only on (sourceLength, destinationLength, resampler), never on pixels. Rebuilding
    // them per frame costs both the kernel evaluations and a fresh ~65 KiB allocation on every resize.
    //
    // Bounded by bytes and by entry count, and evicted least-recently-used rather than all at once: the
    // previous policy cleared the whole cache on overflow, so a process resizing at 25 different sizes
    // rebuilt every table on every call instead of dropping one. A 4K resize holds ~130 KiB per axis, so
    // the default budget keeps roughly sixty distinct sizes.
    private static readonly Dictionary<(int Source, int Destination, Resampler Filter), LinkedListNode<Entry>>
        Cache = new();
    private static readonly LinkedList<Entry> Lru = new();
    private static readonly object CacheGate = new();

    internal const long DefaultBudgetBytes = 8L << 20;
    internal const int DefaultMaxEntries = 64;

    private static long BudgetBytes = DefaultBudgetBytes;
    private static int MaxEntries = DefaultMaxEntries;
    private static long _cachedBytes;
    private static long _hits;
    private static long _misses;
    private static long _evictions;

    private readonly record struct Entry((int Source, int Destination, Resampler Filter) Key, WeightTable Table);

    /// <summary>The cache as <c>MemoryBudget.Snapshot()</c> reports it.</summary>
    public static WeightCacheStatistics Statistics
    {
        get
        {
            lock (CacheGate)
                return new WeightCacheStatistics(Cache.Count, _cachedBytes, _hits, _misses, _evictions, BudgetBytes, MaxEntries);
        }
    }

    public static WeightTable Build(int sourceLength, int destinationLength, Resampler resampler)
    {
        var key = (sourceLength, destinationLength, resampler);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var node))
            {
                Lru.Remove(node);
                Lru.AddFirst(node);
                _hits++;
                return node.Value.Table;
            }

            _misses++;
        }

        // Built outside the lock: the arithmetic is the expensive part and it does not touch shared state.
        var built = BuildCore(sourceLength, destinationLength, resampler);
        lock (CacheGate)
        {
            if (Cache.TryGetValue(key, out var raced))
            {
                // Another thread built the same table while this one was working; keep theirs so every
                // caller for a given size shares one instance.
                Lru.Remove(raced);
                Lru.AddFirst(raced);
                return raced.Value.Table;
            }

            // Limits bound idle retention, never the table a caller may use for this operation.
            if (built.Bytes > BudgetBytes)
                return built;

            var entry = new Entry(key, built);
            var node = Lru.AddFirst(entry);
            Cache[key] = node;
            _cachedBytes += built.Bytes;

            while (Cache.Count > MaxEntries || _cachedBytes > BudgetBytes)
                EvictLast();
        }

        return built;
    }

    private static void EvictLast()
    {
        var node = Lru.Last;
        if (node is null)
            return;

        Lru.RemoveLast();
        Cache.Remove(node.Value.Key);
        _cachedBytes -= node.Value.Table.Bytes;
        _evictions++;
    }

    /// <summary>Drops every cached table.</summary>
    internal static void TrimCache()
    {
        lock (CacheGate)
        {
            _evictions += Cache.Count;
            Cache.Clear();
            Lru.Clear();
            _cachedBytes = 0;
        }
    }

    /// <summary>Restores the default budget and clears counters (tests only).</summary>
    internal static void ResetForTests()
    {
        lock (CacheGate)
        {
            TrimCache();
            BudgetBytes = DefaultBudgetBytes;
            MaxEntries = DefaultMaxEntries;
            _hits = 0;
            _misses = 0;
            _evictions = 0;
        }
    }

    internal static void SetLimits(long? bytes, int? entries)
    {
        lock (CacheGate)
        {
            if (bytes is { } budget) BudgetBytes = budget;
            if (entries is { } count) MaxEntries = count;
            while (Cache.Count > MaxEntries || _cachedBytes > BudgetBytes)
                EvictLast();
        }
    }

    /// <summary>The common unit tap shared by native, working and streaming point sampling.</summary>
    internal bool TryUnitTap(out int offset)
    {
        offset = -1;
        for (var x = 0; x < Starts.Length; x++)
        {
            var unit = -1;
            for (var k = 0; k < Taps; k++)
            {
                var weight = Weights[x * Taps + k];
                if (weight == 1f && unit < 0)
                    unit = k;
                else if (weight != 0f)
                    return false;
            }
            if (unit < 0 || (offset >= 0 && offset != unit))
                return false;
            offset = unit;
        }
        return offset >= 0;
    }

    private static WeightTable BuildCore(int sourceLength, int destinationLength, Resampler resampler)
    {
        // M8: the weight mathematics lives in TapPlanBuilder so Warp, Affine and Resize all use
        // one reconstruction filter. The arithmetic is verbatim, including the double-precision
        // normalisation, so switching this over cannot change a single output byte.
        var (scale, filterScale, radius, taps, kernel) =
            TapPlanBuilder.Parameters(sourceLength, destinationLength, resampler);

        var starts = new int[destinationLength];
        var weights = new float[checked(destinationLength * taps)];
        var buffer = new double[taps];

        for (var i = 0; i < destinationLength; i++)
        {
            var center = (i + 0.5) / scale;
            var start = TapPlanBuilder.FillAt(buffer, center, sourceLength, filterScale, radius, kernel);

            starts[i] = start;
            var offset = i * taps;
            for (var k = 0; k < taps; k++)
                weights[offset + k] = (float)buffer[k];
        }

        return new WeightTable(sourceLength, taps, starts, weights);
    }
}

/// <summary>
/// Separable resampling: horizontal into a float scratch, vertical into the destination. Working in
/// premultiplied floats is what keeps transparent pixels from bleeding their colour into neighbours.
/// <para>
/// Both passes are vectorized — one pixel (four channels) per iteration horizontally, eight floats per
/// iteration vertically. Every output element still accumulates its taps in the same order as the scalar
/// path, so the vector width changes speed, not bytes.
/// </para>
/// </summary>
public static class Resample
{
    internal const int VerticalStackTapLimit = 256;
    /// <summary>
    /// Row-band float scratch budget. A same-process sweep (16/8/4/2/1 MiB, three repeats each) showed
    /// 16 MiB pays a 2.2× cold-start penalty on the first call (43.1 ms vs 19.5 ms afterwards), while
    /// 4 MiB stays within 1.15× and is ~9% faster in steady state — the smaller band fits in L3.
    /// Every budget produced byte-identical output. Changing this must never change the output bytes.
    /// </summary>
    internal static long ScratchBudgetBytes { get; set; } = 4L << 20;

    public static WorkingBuffer Resize(PixelView source, int width, int height, Resampler resampler, IPixelPool? pool) =>
        Resize(source, width, height, resampler, pool, options: null);

    /// <summary>Resize with the execution degree and cancellation policy supplied by the owning plan.</summary>
    public static WorkingBuffer Resize(PixelView source, int width, int height, Resampler resampler, IPixelPool? pool,
        ExecuteOptions? options)
    {
        options ??= new ExecuteOptions();
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");

        var layout = ResizeLayout.Bind(source.Width, source.Height, source.Format, width, height, resampler)
            .Frame(options.MaxDegreeOfParallelism);
        WorkingSetBudget.Ensure(layout.PeakBytes, 0, 1, options, "Resize");
        using var lease = options.Workspace?.Reserve(layout.PeakBytes, "resize");
        return ExecuteBound(source, layout, pool, options.CancellationToken);
    }

    internal static WorkingBuffer ExecuteBound(PixelView source, FrameResizeLayout layout, IPixelPool? pool,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var sampling = layout.Sampling;
        var width = sampling.Width;
        var height = sampling.Height;
        var degree = layout.Degree;
        var weightsX = WeightTable.Build(source.Width, width, sampling.Sampler);
        var weightsY = WeightTable.Build(source.Height, height, sampling.Sampler);

        // Nearest is point sampling. Sending it through the separable path expands the entire source to float,
        // runs two convolution passes and contracts again — measured 2.170 ms at 1080p -> 960x540 against
        // ImageSharp's 0.283 ms, for what is a byte copy.
        //
        // The table does NOT always carry exactly one tap: it keeps a three-tap window with the middle weight
        // at one and the neighbours at zero, so the precondition is "exactly one non-zero weight, and it is
        // one", not "Taps == 1". Checking Taps alone would have enabled the fast path for 1920->960 only and
        // left every other ratio on the slow path, which the 17-case table would never have shown.
        // Rgba8 only: that is where the float round trip is provably the identity on bytes.
        if (sampling.Nearest)
        {
            var tapX = sampling.TapX;
            var tapY = sampling.TapY;
            var nearest = WorkingBuffer.Rent(width, height, source.Format, pool);
            try
                {
                var nearestView = nearest.View;
                var startsX = weightsX.Starts;
                var startsY = weightsY.Starts;

                // ForBands, not For: `For` refuses to parallelise below 64 K pixels, and a 640x360 source
                // resized to 320x180 is 57.6 K — so the fast path silently ran on one core and reported
                // LastWorkerCount = 1. Bands have no such gate; the split is explicit and rows are disjoint.
                var bandRows = layout.BandRows;
                var bands = layout.BandCount;

                RowParallel.ForBands(bands, (firstBand, lastBand) =>
                {
                    for (var band = firstBand; band < lastBand; band++)
                    {
                        var firstRow = band * bandRows;
                        var lastRow = Math.Min(firstRow + bandRows, height);
                        for (var y = firstRow; y < lastRow; y++)
                        {
                            var sourceRow = source.Row(startsY[y] + tapY);
                            var destinationRow = nearestView.Row(y);
                            for (var x = 0; x < width; x++)
                            {
                                var from = (startsX[x] + tapX) * 4;
                                var to = x * 4;
                                // Rgba8 pixel = 4 bytes. One unaligned 32-bit copy replaces four byte
                                // load/stores; it is a pure bit copy, so the byte sequence is identical on
                                // every endianness and every SIMD tier (no integer reinterpretation).
                                // Measured 1.90-1.99x on the inner loop vs the four-byte version
                                // (`nearest-ablate`), byte-identical across all three shapes.
                                Unsafe.WriteUnaligned(ref destinationRow[to],
                                    Unsafe.ReadUnaligned<uint>(ref sourceRow[from]));
                            }
                        }
                    }
                }, degree, cancellation);

                return nearest;
            }
            catch
            {
                nearest.Dispose();
                throw;
            }
        }

        var stride = width * 4;
        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        try
        {
            var view = destination.View;

            var bandHeight = layout.BandRows;
            var fusePack = source.Format == WorkingFormat.Rgba8 && Pixels.CanWriteRgba8Fused;
            var bandCount = layout.BandCount;

            // Each worker owns its own row/scratch buffers (FloatScratch is thread-local), so bands can
            // run concurrently without aliasing. Output rows are disjoint; source rows are read-only.
            RowParallel.ForBands(bandCount, (start, end) =>
            {
                float[]? row = null;
                float[]? outputRow = null;
                float[]? scratch = null;
                int[]? tapRows = null;
                float[]? tapWeights = null;
                var ringRows = layout.RingRows;
                var filledThrough = -1;
                try
                {
                    // Keep all worker-local rentals inside the cleanup scope. For wide downscales, allocate the
                    // exact tap arrays once per worker and reuse them for every output row in that worker's bands.
                    row = FloatScratch.Rent(source.Width * 4);
                    if (!fusePack) outputRow = FloatScratch.Rent(stride);
                    scratch = FloatScratch.Rent(stride * ringRows);
                    if (weightsY.Taps > VerticalStackTapLimit)
                    {
                        tapRows = new int[weightsY.Taps];
                        tapWeights = new float[weightsY.Taps];
                    }

                    for (var b = start; b < end; b++)
                    {
                        var bandStart = b * bandHeight;
                        var bandEnd = Math.Min(bandStart + bandHeight, height);

                        for (var dy = bandStart; dy < bandEnd; dy++)
                        {
                            // Tap windows advance monotonically, so each source row is resized once per worker.
                            var first = Math.Clamp(weightsY.Starts[dy], 0, source.Height - 1);
                            var last = Math.Clamp(weightsY.Starts[dy] + weightsY.Taps - 1, 0, source.Height - 1);
                            for (var sy = Math.Max(filledThrough + 1, first); sy <= last; sy++)
                            {
                                Pixels.ReadRowPremultiplied(source.Row(sy), source.Width, source.Format, row!);
                                HorizontalRow(row!, source.Width, scratch!.AsSpan(sy % ringRows * stride, stride), width, weightsX, source.Format != WorkingFormat.Rgba32F);
                                filledThrough = sy;
                            }

                            if (fusePack) VerticalRowRgba8(scratch!, ringRows, source.Height, width, dy, weightsY, view.Row(dy), tapRows, tapWeights); else { VerticalRow(scratch!, ringRows, source.Height, width, dy, weightsY, outputRow!,
                                tapRows, tapWeights);
                            Pixels.WriteRowUnpremultiplied(outputRow!, width, source.Format, view.Row(dy)); }
                        }
                    }
                }
                finally
                {
                    if (row is not null) FloatScratch.Return(row);
                    if (outputRow is not null) FloatScratch.Return(outputRow);
                    if (scratch is not null) FloatScratch.Return(scratch);
                }
            }, degree, cancellation);

            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }


    /// <summary>One source row → one scratch row of premultiplied floats.</summary>
    internal static void HorizontalRow(float[] source, int sourceWidth, Span<float> destination,
        int destinationWidth, WeightTable weights, bool knownFinite = false)
    {
        var taps = weights.Taps;
        var starts = weights.Starts;
        var all = weights.Weights;
        var dx = 0;
        // The previous four-output interior evaluated zero * Infinity on narrow supports.
        // Preserve that IEEE behavior. Only newly vectorized float rows need a finite check,
        // since their original single-output path skipped zero coefficients. Integer rows are finite.
        if (weights.VectorOutputs > 0 && (knownFinite || (Vector256.IsHardwareAccelerated && taps <= 8) ||
            Finite(source.AsSpan(0, sourceWidth * 4))))
        {
            var first = weights.FirstInterior;
            for (; dx < first; dx++) ScalarPixel(source, sourceWidth, destination, dx, taps, starts, all);
            dx = weights.PairedPhase
                ? HorizontalPairs(source, starts[first], destination, first, weights.EndInterior, all)
                : weights.PackedWeights is not null
                    ? HorizontalPairWeights(source, destination, weights)
                    : HorizontalPhases(source, destination, weights);
        }
        for (; dx < destinationWidth; dx++) ScalarPixel(source, sourceWidth, destination, dx, taps, starts, all);
    }

    private static bool Finite(ReadOnlySpan<float> row)
    {
        foreach (var value in row)
            if (!float.IsFinite(value)) return false;
        return true;
    }

    // General multi-phase kernel: four independent 256-bit accumulators cover eight outputs.
    // Each 256-bit vector holds two RGBA pixels and multiplies them by the pair-broadcast weights,
    // so two outputs advance per accumulator while every pixel keeps its left-to-right tap order.
    private static int HorizontalPairWeights(float[] source, Span<float> destination, WeightTable weights)
    {
        var taps = weights.Taps;
        var starts = weights.Starts;
        var packed = weights.PackedWeights!;
        var first = weights.FirstInterior;
        var end = first + weights.VectorOutputs;
        var x = first;
        var weightBase = 0;
        for (; x + 8 <= end; x += 8, weightBase += taps * 32)
        {
            ref var s0 = ref source[starts[x] * 4];
            ref var s1 = ref source[starts[x + 1] * 4];
            ref var s2 = ref source[starts[x + 2] * 4];
            ref var s3 = ref source[starts[x + 3] * 4];
            ref var s4 = ref source[starts[x + 4] * 4];
            ref var s5 = ref source[starts[x + 5] * 4];
            ref var s6 = ref source[starts[x + 6] * 4];
            ref var s7 = ref source[starts[x + 7] * 4];
            ref var w = ref packed[weightBase];
            var a = Vector256<float>.Zero;
            var b = Vector256<float>.Zero;
            var c = Vector256<float>.Zero;
            var d = Vector256<float>.Zero;
            for (nuint k = 0; k < (uint)taps; k++)
            {
                ref var wk = ref Unsafe.Add(ref w, k * 32);
                a += Vector256.Create(Vector128.LoadUnsafe(ref s0, k * 4),
                    Vector128.LoadUnsafe(ref s1, k * 4)) * Vector256.LoadUnsafe(ref wk);
                b += Vector256.Create(Vector128.LoadUnsafe(ref s2, k * 4),
                    Vector128.LoadUnsafe(ref s3, k * 4)) * Vector256.LoadUnsafe(ref wk, 8);
                c += Vector256.Create(Vector128.LoadUnsafe(ref s4, k * 4),
                    Vector128.LoadUnsafe(ref s5, k * 4)) * Vector256.LoadUnsafe(ref wk, 16);
                d += Vector256.Create(Vector128.LoadUnsafe(ref s6, k * 4),
                    Vector128.LoadUnsafe(ref s7, k * 4)) * Vector256.LoadUnsafe(ref wk, 24);
            }
            a.StoreUnsafe(ref destination[x * 4]);
            b.StoreUnsafe(ref destination[x * 4 + 8]);
            c.StoreUnsafe(ref destination[x * 4 + 16]);
            d.StoreUnsafe(ref destination[x * 4 + 24]);
        }

        if (x < end)
        {
            ref var s0 = ref source[starts[x] * 4];
            ref var s1 = ref source[starts[x + 1] * 4];
            ref var s2 = ref source[starts[x + 2] * 4];
            ref var s3 = ref source[starts[x + 3] * 4];
            ref var w = ref packed[weightBase];
            var a = Vector256<float>.Zero;
            var b = Vector256<float>.Zero;
            for (nuint k = 0; k < (uint)taps; k++)
            {
                ref var wk = ref Unsafe.Add(ref w, k * 16);
                a += Vector256.Create(Vector128.LoadUnsafe(ref s0, k * 4),
                    Vector128.LoadUnsafe(ref s1, k * 4)) * Vector256.LoadUnsafe(ref wk);
                b += Vector256.Create(Vector128.LoadUnsafe(ref s2, k * 4),
                    Vector128.LoadUnsafe(ref s3, k * 4)) * Vector256.LoadUnsafe(ref wk, 8);
            }
            a.StoreUnsafe(ref destination[x * 4]);
            b.StoreUnsafe(ref destination[x * 4 + 8]);
            x += 4;
        }
        return x;
    }

    // Four independent RGBA dot products. The table proves every source footprint is complete.
    // Broadcast coefficients from the original phase, in order, without FMA or an auxiliary
    // transposed table. The phase stride collapses to zero for identical coefficient vectors.
    private static int HorizontalPhases(float[] source, Span<float> destination, WeightTable weights)
    {
        var taps = weights.Taps;
        var starts = weights.Starts;
        var all = weights.Weights;
        var first = weights.FirstInterior;
        var end = first + weights.VectorOutputs;
        var phaseStride = weights.SinglePhase ? 0 : taps;
        var phase = first * taps;
        for (var x = first; x < end; x += 4, phase += 4 * phaseStride)
        {
            ref var s0 = ref source[starts[x] * 4];
            ref var s1 = ref source[starts[x + 1] * 4];
            ref var s2 = ref source[starts[x + 2] * 4];
            ref var s3 = ref source[starts[x + 3] * 4];
            ref var w0 = ref all[phase];
            ref var w1 = ref all[phase + phaseStride];
            ref var w2 = ref all[phase + phaseStride * 2];
            ref var w3 = ref all[phase + phaseStride * 3];
            var a = Vector128<float>.Zero;
            var b = Vector128<float>.Zero;
            var c = Vector128<float>.Zero;
            var d = Vector128<float>.Zero;
            for (nuint k = 0; k < (uint)taps; k++)
            {
                a += Vector128.LoadUnsafe(ref s0, k * 4) * Vector128.Create(Unsafe.Add(ref w0, k));
                b += Vector128.LoadUnsafe(ref s1, k * 4) * Vector128.Create(Unsafe.Add(ref w1, k));
                c += Vector128.LoadUnsafe(ref s2, k * 4) * Vector128.Create(Unsafe.Add(ref w2, k));
                d += Vector128.LoadUnsafe(ref s3, k * 4) * Vector128.Create(Unsafe.Add(ref w3, k));
            }
            a.StoreUnsafe(ref destination[x * 4]);
            b.StoreUnsafe(ref destination[x * 4 + 4]);
            c.StoreUnsafe(ref destination[x * 4 + 8]);
            d.StoreUnsafe(ref destination[x * 4 + 12]);
        }
        return end;
    }

    // Constant stride and phase eliminate indexed loads and weight broadcasts inside the loop.
    // Each accumulator follows the original left-to-right order. Splitting
    // even and odd sums, or contracting either multiply-add, would change the rounding sequence.
    private static int HorizontalPairs(float[] source, int start, Span<float> destination, int first,
        int end, float[] weights)
    {
        var phase = first * 8;
        var w0 = Vector128.Create(weights[phase]);
        var w1 = Vector128.Create(weights[phase + 1]);
        var w2 = Vector128.Create(weights[phase + 2]);
        var w3 = Vector128.Create(weights[phase + 3]);
        var w4 = Vector128.Create(weights[phase + 4]);
        var w5 = Vector128.Create(weights[phase + 5]);
        var w6 = Vector128.Create(weights[phase + 6]);
        var w7 = Vector128.Create(weights[phase + 7]);
        var count = (end - first) & ~3;
        ref var src = ref source.AsSpan(start * 4, checked(count * 8 + 24))[0];
        ref var dst = ref destination.Slice(first * 4, count * 4)[0];
        var eight = count & ~7;
        nuint i = 0;
        for (; i < (nuint)eight; i += 8)
        {
            var a0 = Vector128<float>.Zero;
            var a1 = a0; var a2 = a0; var a3 = a0;
            var a4 = a0; var a5 = a0; var a6 = a0; var a7 = a0;
            var j = i * 8;
            var q0 = Vector128.Create(weights[phase + 0]);
            a0 += Vector128.LoadUnsafe(ref src, j) * q0;
            a1 += Vector128.LoadUnsafe(ref src, j + 8) * q0;
            a2 += Vector128.LoadUnsafe(ref src, j + 16) * q0;
            a3 += Vector128.LoadUnsafe(ref src, j + 24) * q0;
            a4 += Vector128.LoadUnsafe(ref src, j + 32) * q0;
            a5 += Vector128.LoadUnsafe(ref src, j + 40) * q0;
            a6 += Vector128.LoadUnsafe(ref src, j + 48) * q0;
            a7 += Vector128.LoadUnsafe(ref src, j + 56) * q0;
            var q1 = Vector128.Create(weights[phase + 1]);
            a0 += Vector128.LoadUnsafe(ref src, j + 4) * q1;
            a1 += Vector128.LoadUnsafe(ref src, j + 12) * q1;
            a2 += Vector128.LoadUnsafe(ref src, j + 20) * q1;
            a3 += Vector128.LoadUnsafe(ref src, j + 28) * q1;
            a4 += Vector128.LoadUnsafe(ref src, j + 36) * q1;
            a5 += Vector128.LoadUnsafe(ref src, j + 44) * q1;
            a6 += Vector128.LoadUnsafe(ref src, j + 52) * q1;
            a7 += Vector128.LoadUnsafe(ref src, j + 60) * q1;
            var q2 = Vector128.Create(weights[phase + 2]);
            a0 += Vector128.LoadUnsafe(ref src, j + 8) * q2;
            a1 += Vector128.LoadUnsafe(ref src, j + 16) * q2;
            a2 += Vector128.LoadUnsafe(ref src, j + 24) * q2;
            a3 += Vector128.LoadUnsafe(ref src, j + 32) * q2;
            a4 += Vector128.LoadUnsafe(ref src, j + 40) * q2;
            a5 += Vector128.LoadUnsafe(ref src, j + 48) * q2;
            a6 += Vector128.LoadUnsafe(ref src, j + 56) * q2;
            a7 += Vector128.LoadUnsafe(ref src, j + 64) * q2;
            var q3 = Vector128.Create(weights[phase + 3]);
            a0 += Vector128.LoadUnsafe(ref src, j + 12) * q3;
            a1 += Vector128.LoadUnsafe(ref src, j + 20) * q3;
            a2 += Vector128.LoadUnsafe(ref src, j + 28) * q3;
            a3 += Vector128.LoadUnsafe(ref src, j + 36) * q3;
            a4 += Vector128.LoadUnsafe(ref src, j + 44) * q3;
            a5 += Vector128.LoadUnsafe(ref src, j + 52) * q3;
            a6 += Vector128.LoadUnsafe(ref src, j + 60) * q3;
            a7 += Vector128.LoadUnsafe(ref src, j + 68) * q3;
            var q4 = Vector128.Create(weights[phase + 4]);
            a0 += Vector128.LoadUnsafe(ref src, j + 16) * q4;
            a1 += Vector128.LoadUnsafe(ref src, j + 24) * q4;
            a2 += Vector128.LoadUnsafe(ref src, j + 32) * q4;
            a3 += Vector128.LoadUnsafe(ref src, j + 40) * q4;
            a4 += Vector128.LoadUnsafe(ref src, j + 48) * q4;
            a5 += Vector128.LoadUnsafe(ref src, j + 56) * q4;
            a6 += Vector128.LoadUnsafe(ref src, j + 64) * q4;
            a7 += Vector128.LoadUnsafe(ref src, j + 72) * q4;
            var q5 = Vector128.Create(weights[phase + 5]);
            a0 += Vector128.LoadUnsafe(ref src, j + 20) * q5;
            a1 += Vector128.LoadUnsafe(ref src, j + 28) * q5;
            a2 += Vector128.LoadUnsafe(ref src, j + 36) * q5;
            a3 += Vector128.LoadUnsafe(ref src, j + 44) * q5;
            a4 += Vector128.LoadUnsafe(ref src, j + 52) * q5;
            a5 += Vector128.LoadUnsafe(ref src, j + 60) * q5;
            a6 += Vector128.LoadUnsafe(ref src, j + 68) * q5;
            a7 += Vector128.LoadUnsafe(ref src, j + 76) * q5;
            var q6 = Vector128.Create(weights[phase + 6]);
            a0 += Vector128.LoadUnsafe(ref src, j + 24) * q6;
            a1 += Vector128.LoadUnsafe(ref src, j + 32) * q6;
            a2 += Vector128.LoadUnsafe(ref src, j + 40) * q6;
            a3 += Vector128.LoadUnsafe(ref src, j + 48) * q6;
            a4 += Vector128.LoadUnsafe(ref src, j + 56) * q6;
            a5 += Vector128.LoadUnsafe(ref src, j + 64) * q6;
            a6 += Vector128.LoadUnsafe(ref src, j + 72) * q6;
            a7 += Vector128.LoadUnsafe(ref src, j + 80) * q6;
            var q7 = Vector128.Create(weights[phase + 7]);
            a0 += Vector128.LoadUnsafe(ref src, j + 28) * q7;
            a1 += Vector128.LoadUnsafe(ref src, j + 36) * q7;
            a2 += Vector128.LoadUnsafe(ref src, j + 44) * q7;
            a3 += Vector128.LoadUnsafe(ref src, j + 52) * q7;
            a4 += Vector128.LoadUnsafe(ref src, j + 60) * q7;
            a5 += Vector128.LoadUnsafe(ref src, j + 68) * q7;
            a6 += Vector128.LoadUnsafe(ref src, j + 76) * q7;
            a7 += Vector128.LoadUnsafe(ref src, j + 84) * q7;
            var at = i * 4;
            a0.StoreUnsafe(ref dst, at);
            a1.StoreUnsafe(ref dst, at + 4);
            a2.StoreUnsafe(ref dst, at + 8);
            a3.StoreUnsafe(ref dst, at + 12);
            a4.StoreUnsafe(ref dst, at + 16);
            a5.StoreUnsafe(ref dst, at + 20);
            a6.StoreUnsafe(ref dst, at + 24);
            a7.StoreUnsafe(ref dst, at + 28);
        }

        for (; i < (uint)count; i += 4)
        {
            // Range was proved by the table's complete footprints and constant source stride.
            var a = Vector128<float>.Zero;
            var b = Vector128<float>.Zero;
            var c = Vector128<float>.Zero;
            var d = Vector128<float>.Zero;
            var j = i * 8;
            a += Vector128.LoadUnsafe(ref src, j + 0) * w0;
            b += Vector128.LoadUnsafe(ref src, j + 8) * w0;
            c += Vector128.LoadUnsafe(ref src, j + 16) * w0;
            d += Vector128.LoadUnsafe(ref src, j + 24) * w0;
            a += Vector128.LoadUnsafe(ref src, j + 4) * w1;
            b += Vector128.LoadUnsafe(ref src, j + 12) * w1;
            c += Vector128.LoadUnsafe(ref src, j + 20) * w1;
            d += Vector128.LoadUnsafe(ref src, j + 28) * w1;
            a += Vector128.LoadUnsafe(ref src, j + 8) * w2;
            b += Vector128.LoadUnsafe(ref src, j + 16) * w2;
            c += Vector128.LoadUnsafe(ref src, j + 24) * w2;
            d += Vector128.LoadUnsafe(ref src, j + 32) * w2;
            a += Vector128.LoadUnsafe(ref src, j + 12) * w3;
            b += Vector128.LoadUnsafe(ref src, j + 20) * w3;
            c += Vector128.LoadUnsafe(ref src, j + 28) * w3;
            d += Vector128.LoadUnsafe(ref src, j + 36) * w3;
            a += Vector128.LoadUnsafe(ref src, j + 16) * w4;
            b += Vector128.LoadUnsafe(ref src, j + 24) * w4;
            c += Vector128.LoadUnsafe(ref src, j + 32) * w4;
            d += Vector128.LoadUnsafe(ref src, j + 40) * w4;
            a += Vector128.LoadUnsafe(ref src, j + 20) * w5;
            b += Vector128.LoadUnsafe(ref src, j + 28) * w5;
            c += Vector128.LoadUnsafe(ref src, j + 36) * w5;
            d += Vector128.LoadUnsafe(ref src, j + 44) * w5;
            a += Vector128.LoadUnsafe(ref src, j + 24) * w6;
            b += Vector128.LoadUnsafe(ref src, j + 32) * w6;
            c += Vector128.LoadUnsafe(ref src, j + 40) * w6;
            d += Vector128.LoadUnsafe(ref src, j + 48) * w6;
            a += Vector128.LoadUnsafe(ref src, j + 28) * w7;
            b += Vector128.LoadUnsafe(ref src, j + 36) * w7;
            c += Vector128.LoadUnsafe(ref src, j + 44) * w7;
            d += Vector128.LoadUnsafe(ref src, j + 52) * w7;
            a.StoreUnsafe(ref dst, i * 4);
            b.StoreUnsafe(ref dst, i * 4 + 4);
            c.StoreUnsafe(ref dst, i * 4 + 8);
            d.StoreUnsafe(ref dst, i * 4 + 12);
        }
        return first + count;
    }

    /// <summary>One output pixel, clamped taps, taps summed in ascending order.</summary>
    private static void ScalarPixel(float[] source, int sourceWidth, Span<float> destination, int dx,
        int taps, int[] starts, float[] all)
    {
        var start = starts[dx];
        var tapBase = dx * taps;
        var accumulator = Vector128<float>.Zero;

        // The clamp ternary used to sit inside the tap loop, so EVERY tap paid a branch.
        // Split the paths instead. Tap order is unchanged, so the bytes are unchanged.
        if (start >= 0 && start + taps <= sourceWidth)
        {
            for (var k = 0; k < taps; k++)
            {
                var weight = all[tapBase + k];
                if (weight == 0f)
                    continue;
                accumulator += Vector128.LoadUnsafe(ref source[(start + k) * 4]) * Vector128.Create(weight);
            }
        }
        else
        {
            for (var k = 0; k < taps; k++)
            {
                var weight = all[tapBase + k];
                if (weight == 0f)
                    continue;
                var sx = Math.Clamp(start + k, 0, sourceWidth - 1);
                accumulator += Vector128.LoadUnsafe(ref source[sx * 4]) * Vector128.Create(weight);
            }
        }

        accumulator.StoreUnsafe(ref destination[dx * 4]);
    }


    /// <summary>One destination row fused with the Rgba8 unpremultiply and byte pack.</summary>
    internal static void VerticalRowRgba8(float[] scratch, int ringRows, int sourceHeight, int width, int dy,
        WeightTable weights, Span<byte> destination, int[]? tapRows, float[]? tapWeights)
    {
        var stride = width * 4;
        var start = weights.Starts[dy];
        var tapBase = dy * weights.Taps;
        var interior = start >= 0 && start + weights.Taps <= sourceHeight;
        if (weights.Taps <= VerticalStackTapLimit)
        {
            Span<int> rows = stackalloc int[VerticalStackTapLimit];
            Span<float> stackWeights = stackalloc float[VerticalStackTapLimit];
            ConvolveRgba8(scratch, ringRows, sourceHeight, stride, interior, start, weights, tapBase,
                rows, stackWeights, destination);
            return;
        }

        if (tapRows is null || tapWeights is null ||
            tapRows.Length < weights.Taps || tapWeights.Length < weights.Taps)
            throw new ArgumentException(
                "Large vertical tap plans require per-worker row and weight scratch arrays.");

        ConvolveRgba8(scratch, ringRows, sourceHeight, stride, interior, start, weights, tapBase,
            tapRows.AsSpan(0, weights.Taps), tapWeights.AsSpan(0, weights.Taps), destination);
    }

    private static void ConvolveRgba8(float[] scratch, int ringRows, int sourceHeight, int stride, bool interior,
        int start, WeightTable weights, int tapBase, Span<int> rows, Span<float> tapWeights, Span<byte> destination)
    {
        var tapCount = 0;
        for (var k = 0; k < weights.Taps; k++)
        {
            var weight = weights.Weights[tapBase + k];
            if (weight == 0f)
                continue;
            var sy = interior ? start + k : Math.Clamp(start + k, 0, sourceHeight - 1);
            rows[tapCount] = sy % ringRows * stride;
            tapWeights[tapCount] = weight;
            tapCount++;
        }

        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            if (tapCount == 8)
                i = VerticalEightRgba8(scratch, stride, rows, tapWeights, destination);
            for (; i + 31 < stride; i += 32)
            {
                var a0 = Vector256<float>.Zero;
                var a1 = Vector256<float>.Zero;
                var a2 = Vector256<float>.Zero;
                var a3 = Vector256<float>.Zero;
                for (var t = 0; t < tapCount; t++)
                {
                    var weight = Vector256.Create(tapWeights[t]);
                    a0 += Vector256.LoadUnsafe(ref scratch[rows[t] + i]) * weight;
                    a1 += Vector256.LoadUnsafe(ref scratch[rows[t] + i + 8]) * weight;
                    a2 += Vector256.LoadUnsafe(ref scratch[rows[t] + i + 16]) * weight;
                    a3 += Vector256.LoadUnsafe(ref scratch[rows[t] + i + 24]) * weight;
                }

                Pixels.StoreRgba8FourPixels(a0, a1, destination, i);
                Pixels.StoreRgba8FourPixels(a2, a3, destination, i + 16);
            }

            for (; i + 15 < stride; i += 16)
            {
                var a = Vector256<float>.Zero;
                var b = Vector256<float>.Zero;
                for (var t = 0; t < tapCount; t++)
                {
                    var weight = Vector256.Create(tapWeights[t]);
                    a += Vector256.LoadUnsafe(ref scratch[rows[t] + i]) * weight;
                    b += Vector256.LoadUnsafe(ref scratch[rows[t] + i + 8]) * weight;
                }

                Pixels.StoreRgba8FourPixels(a, b, destination, i);
            }
        }

        if (i < stride)
        {
            Span<float> tail = stackalloc float[16];
            var count = stride - i;
            for (var j = 0; j < count; j++)
            {
                var sum = 0f;
                for (var t = 0; t < tapCount; t++)
                    sum += scratch[rows[t] + i + j] * tapWeights[t];
                tail[j] = sum;
            }

            Pixels.WriteRowUnpremultiplied(tail[..count], count / 4, WorkingFormat.Rgba8, destination.Slice(i, count));
        }
    }

    private static int VerticalEightRgba8(float[] scratch, int stride, ReadOnlySpan<int> rows,
        ReadOnlySpan<float> weights, Span<byte> destination)
    {
        ref var s0 = ref scratch.AsSpan(rows[0], stride)[0];
        ref var s1 = ref scratch.AsSpan(rows[1], stride)[0];
        ref var s2 = ref scratch.AsSpan(rows[2], stride)[0];
        ref var s3 = ref scratch.AsSpan(rows[3], stride)[0];
        ref var s4 = ref scratch.AsSpan(rows[4], stride)[0];
        ref var s5 = ref scratch.AsSpan(rows[5], stride)[0];
        ref var s6 = ref scratch.AsSpan(rows[6], stride)[0];
        ref var s7 = ref scratch.AsSpan(rows[7], stride)[0];
        var w0 = Vector256.Create(weights[0]);
        var w1 = Vector256.Create(weights[1]);
        var w2 = Vector256.Create(weights[2]);
        var w3 = Vector256.Create(weights[3]);
        var w4 = Vector256.Create(weights[4]);
        var w5 = Vector256.Create(weights[5]);
        var w6 = Vector256.Create(weights[6]);
        var w7 = Vector256.Create(weights[7]);
        var count = stride & ~15;
        nuint i = 0;
        for (; i + 32 <= (nuint)count; i += 32)
        {
            var a = Vector256<float>.Zero;
            var b = a; var c = a; var d = a;
            a += Vector256.LoadUnsafe(ref s0, i) * w0;
            b += Vector256.LoadUnsafe(ref s0, i + 8) * w0;
            c += Vector256.LoadUnsafe(ref s0, i + 16) * w0;
            d += Vector256.LoadUnsafe(ref s0, i + 24) * w0;
            a += Vector256.LoadUnsafe(ref s1, i) * w1;
            b += Vector256.LoadUnsafe(ref s1, i + 8) * w1;
            c += Vector256.LoadUnsafe(ref s1, i + 16) * w1;
            d += Vector256.LoadUnsafe(ref s1, i + 24) * w1;
            a += Vector256.LoadUnsafe(ref s2, i) * w2;
            b += Vector256.LoadUnsafe(ref s2, i + 8) * w2;
            c += Vector256.LoadUnsafe(ref s2, i + 16) * w2;
            d += Vector256.LoadUnsafe(ref s2, i + 24) * w2;
            a += Vector256.LoadUnsafe(ref s3, i) * w3;
            b += Vector256.LoadUnsafe(ref s3, i + 8) * w3;
            c += Vector256.LoadUnsafe(ref s3, i + 16) * w3;
            d += Vector256.LoadUnsafe(ref s3, i + 24) * w3;
            a += Vector256.LoadUnsafe(ref s4, i) * w4;
            b += Vector256.LoadUnsafe(ref s4, i + 8) * w4;
            c += Vector256.LoadUnsafe(ref s4, i + 16) * w4;
            d += Vector256.LoadUnsafe(ref s4, i + 24) * w4;
            a += Vector256.LoadUnsafe(ref s5, i) * w5;
            b += Vector256.LoadUnsafe(ref s5, i + 8) * w5;
            c += Vector256.LoadUnsafe(ref s5, i + 16) * w5;
            d += Vector256.LoadUnsafe(ref s5, i + 24) * w5;
            a += Vector256.LoadUnsafe(ref s6, i) * w6;
            b += Vector256.LoadUnsafe(ref s6, i + 8) * w6;
            c += Vector256.LoadUnsafe(ref s6, i + 16) * w6;
            d += Vector256.LoadUnsafe(ref s6, i + 24) * w6;
            a += Vector256.LoadUnsafe(ref s7, i) * w7;
            b += Vector256.LoadUnsafe(ref s7, i + 8) * w7;
            c += Vector256.LoadUnsafe(ref s7, i + 16) * w7;
            d += Vector256.LoadUnsafe(ref s7, i + 24) * w7;
            Pixels.StoreRgba8FourPixels(a, b, destination, (int)i);
            Pixels.StoreRgba8FourPixels(c, d, destination, (int)i + 16);
        }
        for (; i + 16 <= (nuint)count; i += 16)
        {
            var a = Vector256<float>.Zero;
            var b = Vector256<float>.Zero;
            a += Vector256.LoadUnsafe(ref s0, i) * w0;
            b += Vector256.LoadUnsafe(ref s0, i + 8) * w0;
            a += Vector256.LoadUnsafe(ref s1, i) * w1;
            b += Vector256.LoadUnsafe(ref s1, i + 8) * w1;
            a += Vector256.LoadUnsafe(ref s2, i) * w2;
            b += Vector256.LoadUnsafe(ref s2, i + 8) * w2;
            a += Vector256.LoadUnsafe(ref s3, i) * w3;
            b += Vector256.LoadUnsafe(ref s3, i + 8) * w3;
            a += Vector256.LoadUnsafe(ref s4, i) * w4;
            b += Vector256.LoadUnsafe(ref s4, i + 8) * w4;
            a += Vector256.LoadUnsafe(ref s5, i) * w5;
            b += Vector256.LoadUnsafe(ref s5, i + 8) * w5;
            a += Vector256.LoadUnsafe(ref s6, i) * w6;
            b += Vector256.LoadUnsafe(ref s6, i + 8) * w6;
            a += Vector256.LoadUnsafe(ref s7, i) * w7;
            b += Vector256.LoadUnsafe(ref s7, i + 8) * w7;
            Pixels.StoreRgba8FourPixels(a, b, destination, (int)i);
        }
        return count;
    }

    /// <summary>One destination row: accumulate every tap in a register, write the row once.</summary>
    internal static void VerticalRow(float[] scratch, int ringRows, int sourceHeight, int width, int dy,
        WeightTable weights, float[] destination, int[]? tapRows, float[]? tapWeights)
    {
        var stride = width * 4;
        var start = weights.Starts[dy];
        var tapBase = dy * weights.Taps;
        var interior = start >= 0 && start + weights.Taps <= sourceHeight;

        // Tap count grows with the downsample ratio: 16384 -> 1 needs ~98 K taps, which as two stackalloc
        // arrays is ~786 KB and overflows a 1 MB worker stack. Small ratios keep the stack (cheapest thing
        // there is); larger ratios reuse exact-sized per-worker arrays across all rows in that worker.
        if (weights.Taps <= VerticalStackTapLimit)
        {
            Span<int> rows = stackalloc int[VerticalStackTapLimit];
            Span<float> stackWeights = stackalloc float[VerticalStackTapLimit];
            Convolve(scratch, ringRows, sourceHeight, stride, interior, start, weights, tapBase,
                rows, stackWeights, destination);
            return;
        }

        if (tapRows is null || tapWeights is null ||
            tapRows.Length < weights.Taps || tapWeights.Length < weights.Taps)
            throw new ArgumentException(
                "Large vertical tap plans require per-worker row and weight scratch arrays.");

        Convolve(scratch, ringRows, sourceHeight, stride, interior, start, weights, tapBase,
            tapRows.AsSpan(0, weights.Taps), tapWeights.AsSpan(0, weights.Taps), destination);
    }

    /// <summary>
    /// Resolves the tap rows once and accumulates the whole destination row in registers, writing it a single
    /// time. Each lane starts at zero and adds taps in ascending order, so the float result — and therefore
    /// every output byte — matches the scalar path.
    /// </summary>
    private static void Convolve(float[] scratch, int ringRows, int sourceHeight, int stride, bool interior,
        int start, WeightTable weights, int tapBase, Span<int> rows, Span<float> tapWeights, float[] destination)
    {
        var tapCount = 0;
        for (var k = 0; k < weights.Taps; k++)
        {
            var weight = weights.Weights[tapBase + k];
            if (weight == 0f)
                continue;
            var sy = interior ? start + k : Math.Clamp(start + k, 0, sourceHeight - 1);
            rows[tapCount] = sy % ringRows * stride;
            tapWeights[tapCount] = weight;
            tapCount++;
        }

        var i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            if (tapCount == 8)
                i = VerticalEight(scratch, stride, rows, tapWeights, destination);
            // Broadcast on demand. A stack vector per tap would grow with the downscale ratio.
            // Four independent output vectors hide the dependency chain between taps while keeping each
            // pixel's tap order unchanged. The old one-vector loop paid the full add latency once per 8 floats.
            for (; i + 31 < stride; i += 32)
            {
                var a0 = Vector256<float>.Zero;
                var a1 = Vector256<float>.Zero;
                var a2 = Vector256<float>.Zero;
                var a3 = Vector256<float>.Zero;
                for (var t = 0; t < tapCount; t++)
                {
                    var weight = Vector256.Create(tapWeights[t]);
                    a0 += Vector256.LoadUnsafe(ref scratch[rows[t] + i]) * weight;
                    a1 += Vector256.LoadUnsafe(ref scratch[rows[t] + i + 8]) * weight;
                    a2 += Vector256.LoadUnsafe(ref scratch[rows[t] + i + 16]) * weight;
                    a3 += Vector256.LoadUnsafe(ref scratch[rows[t] + i + 24]) * weight;
                }

                a0.StoreUnsafe(ref destination[i]);
                a1.StoreUnsafe(ref destination[i + 8]);
                a2.StoreUnsafe(ref destination[i + 16]);
                a3.StoreUnsafe(ref destination[i + 24]);
            }

            for (; i + 7 < stride; i += 8)
            {
                var sum = Vector256<float>.Zero;
                for (var t = 0; t < tapCount; t++)
                    sum += Vector256.LoadUnsafe(ref scratch[rows[t] + i]) * Vector256.Create(tapWeights[t]);
                sum.StoreUnsafe(ref destination[i]);
            }
        }

        for (; i < stride; i++)
        {
            var sum = 0f;
            for (var t = 0; t < tapCount; t++)
                sum += scratch[rows[t] + i] * tapWeights[t];
            destination[i] = sum;
        }
    }

    // The vertical phase can vary between rows. Hoist eight offsets and weights out of the
    // sample loop only after resolving the ring wrap, clamped edges and zero coefficients.
    private static int VerticalEight(float[] scratch, int stride, ReadOnlySpan<int> rows,
        ReadOnlySpan<float> weights, float[] destination)
    {
        ref var s0 = ref scratch.AsSpan(rows[0], stride)[0];
        ref var s1 = ref scratch.AsSpan(rows[1], stride)[0];
        ref var s2 = ref scratch.AsSpan(rows[2], stride)[0];
        ref var s3 = ref scratch.AsSpan(rows[3], stride)[0];
        ref var s4 = ref scratch.AsSpan(rows[4], stride)[0];
        ref var s5 = ref scratch.AsSpan(rows[5], stride)[0];
        ref var s6 = ref scratch.AsSpan(rows[6], stride)[0];
        ref var s7 = ref scratch.AsSpan(rows[7], stride)[0];
        var w0 = Vector256.Create(weights[0]);
        var w1 = Vector256.Create(weights[1]);
        var w2 = Vector256.Create(weights[2]);
        var w3 = Vector256.Create(weights[3]);
        var w4 = Vector256.Create(weights[4]);
        var w5 = Vector256.Create(weights[5]);
        var w6 = Vector256.Create(weights[6]);
        var w7 = Vector256.Create(weights[7]);
        ref var dst = ref destination.AsSpan(0, stride)[0];
        var count = stride & ~15;
        nuint i = 0;
        for (; i + 32 <= (nuint)count; i += 32)
        {
            var a = Vector256<float>.Zero;
            var b = a; var c = a; var d = a;
            a += Vector256.LoadUnsafe(ref s0, i) * w0;
            b += Vector256.LoadUnsafe(ref s0, i + 8) * w0;
            c += Vector256.LoadUnsafe(ref s0, i + 16) * w0;
            d += Vector256.LoadUnsafe(ref s0, i + 24) * w0;
            a += Vector256.LoadUnsafe(ref s1, i) * w1;
            b += Vector256.LoadUnsafe(ref s1, i + 8) * w1;
            c += Vector256.LoadUnsafe(ref s1, i + 16) * w1;
            d += Vector256.LoadUnsafe(ref s1, i + 24) * w1;
            a += Vector256.LoadUnsafe(ref s2, i) * w2;
            b += Vector256.LoadUnsafe(ref s2, i + 8) * w2;
            c += Vector256.LoadUnsafe(ref s2, i + 16) * w2;
            d += Vector256.LoadUnsafe(ref s2, i + 24) * w2;
            a += Vector256.LoadUnsafe(ref s3, i) * w3;
            b += Vector256.LoadUnsafe(ref s3, i + 8) * w3;
            c += Vector256.LoadUnsafe(ref s3, i + 16) * w3;
            d += Vector256.LoadUnsafe(ref s3, i + 24) * w3;
            a += Vector256.LoadUnsafe(ref s4, i) * w4;
            b += Vector256.LoadUnsafe(ref s4, i + 8) * w4;
            c += Vector256.LoadUnsafe(ref s4, i + 16) * w4;
            d += Vector256.LoadUnsafe(ref s4, i + 24) * w4;
            a += Vector256.LoadUnsafe(ref s5, i) * w5;
            b += Vector256.LoadUnsafe(ref s5, i + 8) * w5;
            c += Vector256.LoadUnsafe(ref s5, i + 16) * w5;
            d += Vector256.LoadUnsafe(ref s5, i + 24) * w5;
            a += Vector256.LoadUnsafe(ref s6, i) * w6;
            b += Vector256.LoadUnsafe(ref s6, i + 8) * w6;
            c += Vector256.LoadUnsafe(ref s6, i + 16) * w6;
            d += Vector256.LoadUnsafe(ref s6, i + 24) * w6;
            a += Vector256.LoadUnsafe(ref s7, i) * w7;
            b += Vector256.LoadUnsafe(ref s7, i + 8) * w7;
            c += Vector256.LoadUnsafe(ref s7, i + 16) * w7;
            d += Vector256.LoadUnsafe(ref s7, i + 24) * w7;
            a.StoreUnsafe(ref dst, i);
            b.StoreUnsafe(ref dst, i + 8);
            c.StoreUnsafe(ref dst, i + 16);
            d.StoreUnsafe(ref dst, i + 24);
        }
        for (; i + 16 <= (nuint)count; i += 16)
        {
            var a = Vector256<float>.Zero;
            var b = Vector256<float>.Zero;
            a += Vector256.LoadUnsafe(ref s0, i) * w0;
            b += Vector256.LoadUnsafe(ref s0, i + 8) * w0;
            a += Vector256.LoadUnsafe(ref s1, i) * w1;
            b += Vector256.LoadUnsafe(ref s1, i + 8) * w1;
            a += Vector256.LoadUnsafe(ref s2, i) * w2;
            b += Vector256.LoadUnsafe(ref s2, i + 8) * w2;
            a += Vector256.LoadUnsafe(ref s3, i) * w3;
            b += Vector256.LoadUnsafe(ref s3, i + 8) * w3;
            a += Vector256.LoadUnsafe(ref s4, i) * w4;
            b += Vector256.LoadUnsafe(ref s4, i + 8) * w4;
            a += Vector256.LoadUnsafe(ref s5, i) * w5;
            b += Vector256.LoadUnsafe(ref s5, i + 8) * w5;
            a += Vector256.LoadUnsafe(ref s6, i) * w6;
            b += Vector256.LoadUnsafe(ref s6, i + 8) * w6;
            a += Vector256.LoadUnsafe(ref s7, i) * w7;
            b += Vector256.LoadUnsafe(ref s7, i + 8) * w7;
            a.StoreUnsafe(ref dst, i);
            b.StoreUnsafe(ref dst, i + 8);
        }
        return count;
    }

    /// <summary>
    /// Resize with an explicit sampling contract. <c>options == default</c> delegates to the frozen
    /// <see cref="Resize(PixelView, int, int, Resampler, IPixelPool?)"/> path (byte-identical); any option set switches to the unified per-pixel
    /// core: scale-aware tap plans (downscaling widens the kernel exactly like <see cref="WeightTable"/>
    /// does), per-sample domain transform, alpha mode, edge policy — Background treats the source as
    /// surrounded by a constant field of <paramref name="background"/>, and tap weights are deliberately
    /// <b>not</b> renormalised so in-range pixels keep the <see cref="EdgeMode.Clamp"/> weight sum —
    /// and out-of-gamut handling.
    /// <para>The per-pixel path is deliberately simple (no band scratch, no vector tier): its job is
    /// semantics, not throughput; see docs/known-gaps.md.</para>
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="width">Destination width.</param>
    /// <param name="height">Destination height.</param>
    /// <param name="resampler">Any of the five reconstruction kernels.</param>
    /// <param name="options">Sampling domain, curve, alpha, edge and out-of-gamut contract.</param>
    /// <param name="background">Colour for taps outside the source under <see cref="EdgeMode.Background"/>.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive.</exception>
    /// <exception cref="InvalidDataException"><see cref="OutOfGamutPolicy.Throw"/> detected an out-of-range sample.</exception>
    public static WorkingBuffer ResizeWithOptions(PixelView source, int width, int height,
        Resampler resampler, SampleOptions options, RgbaColor background = default, IPixelPool? pool = null)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");

        if (options == default)
            return Resize(source, width, height, resampler, pool);

        var (scaleX, filterScaleX, radiusX, tapsX, kernelX) = TapPlanBuilder.Parameters(source.Width, width, resampler);
        var (scaleY, filterScaleY, radiusY, tapsY, kernelY) = TapPlanBuilder.Parameters(source.Height, height, resampler);

        var bufferX = new double[tapsX];
        var weightsX = new float[tapsX];
        var bufferY = new double[tapsY];
        var weightsY = new float[tapsY];

        var destination = WorkingBuffer.Rent(width, height, source.Format, pool);
        var view = destination.View;
        var row = new float[width * 4];
        Span<float> sample = stackalloc float[4];
        Span<float> backgroundColour = stackalloc float[4];
        backgroundColour[0] = background.R / 255f;
        backgroundColour[1] = background.G / 255f;
        backgroundColour[2] = background.B / 255f;
        backgroundColour[3] = background.A / 255f;

        try
        {
            for (var y = 0; y < height; y++)
            {
                // The resize phase convention: a destination pixel centre (i + 0.5) maps back to
                // (i + 0.5) / scale — the same centres WeightTable.BuildCore is built on.
                var centreY = (y + 0.5) / scaleY;
                var startY = TapPlanBuilder.FillAt(bufferY, centreY, source.Height, filterScaleY, radiusY, kernelY);
                for (var k = 0; k < weightsY.Length; k++)
                    weightsY[k] = (float)bufferY[k];
                var planY = new TapPlan(startY, weightsY);

                for (var x = 0; x < width; x++)
                {
                    var centreX = (x + 0.5) / scaleX;
                    var startX = TapPlanBuilder.FillAt(bufferX, centreX, source.Width, filterScaleX, radiusX, kernelX);
                    for (var k = 0; k < weightsX.Length; k++)
                        weightsX[k] = (float)bufferX[k];
                    var planX = new TapPlan(startX, weightsX);

                    SamplingCore.SampleWithOptions(source, planX, planY, options, backgroundColour, sample);
                    sample.CopyTo(new Span<float>(row, x * 4, 4));
                }

                Pixels.WriteRowRaw(row, width, source.Format, view.Row(y));
            }

            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }
}
