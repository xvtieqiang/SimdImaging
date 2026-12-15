using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;
using SimdImaging.Processing.Fusion;

namespace SimdImaging.Processing.Geometry;

/// <summary>
/// Bound storage and worker limits for one streaming resize. The compiler and the pull stage consume
/// the same layout, including the ring, staging chunk and output batch.
/// </summary>
/// <param name="ChunkRows">Source rows pulled per horizontal pass; 0 for the nearest path.</param>
/// <param name="RingRows">Rows kept in the horizontally-resized ring; 0 for the nearest path.</param>
/// <param name="ReadyRows">Destination rows in the batch handed to the sink.</param>
/// <param name="Workers">Workers the horizontal and vertical passes may use.</param>
/// <param name="RingBytes">The ring's bytes.</param>
/// <param name="StagingBytes">The staging chunk's bytes.</param>
/// <param name="ReadyBytes">The output batch's bytes.</param>
/// <param name="WorkerRowBytes">One float row per worker.</param>
/// <param name="WorkerTapBytes">Vertical tap-index and weight scratch allocated once per worker.</param>
/// <param name="BudgetBytes">The budget this estimate was fitted to.</param>
internal readonly record struct ResizeWorkspace(
    int ChunkRows,
    int RingRows,
    int ReadyRows,
    int Workers,
    long RingBytes,
    long StagingBytes,
    long ReadyBytes,
    long WorkerRowBytes,
    long SourceRowBytes,
    long WorkerTapBytes,
    long BudgetBytes)
{
    /// <summary>Destination rows produced per batch.</summary>
    internal const int OutputBatchRows = 64;

    /// <summary>The largest chunk a horizontal pass takes; more only delays the first emitted row.</summary>
    internal const int MaxChunkRows = 256;

    /// <summary>Chunk rows below which the one-frame budget cap is not applied: at that size the cap has stopped
    /// saving memory and only adds pull round-trips, so the original budget stands.</summary>
    internal const int MinUsefulChunkRows = 8;

    /// <summary>What the ring and the staging chunk may share, before the fixed buffers are deducted.</summary>
    internal const long DefaultBudgetBytes = 24L << 20;

    internal int PullDegree { get; init; }
    internal int EmitDegree { get; init; }
    internal int Pulls { get; init; }
    internal int Emits { get; init; }
    internal SchedulePrice Price { get; init; }

    internal bool IsNearest => ChunkRows == 0 && RingRows == 0;

    /// <summary>Everything this stage holds at once.</summary>
    internal long TotalBytes => checked(RingBytes + StagingBytes + ReadyBytes + WorkerRowBytes + SourceRowBytes + WorkerTapBytes);

    // Only a space refusal is recoverable when comparing several producer layouts.
    internal sealed class BudgetRefusal(string message) : InvalidOperationException(message);

    /// <summary>Fits the stage to the budget, or throws with the parts named.</summary>
    /// <exception cref="InvalidOperationException">The minimum working set does not fit.</exception>
    internal static ResizeWorkspace Estimate(int sourceWidth, int sourceHeight, int destWidth, int destHeight,
        int tapsX, int tapsY, bool nearest, WorkingFormat format, ExecuteOptions options, int producerRows = 0, ResizeLayout? sampling = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceHeight);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(destWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(destHeight);
        options ??= new ExecuteOptions();

        // A preceding plan keeps its published block immutable until this horizontal pass returns.
        // Bind that edge before admission so a staging buffer that will never be rented cannot reject the plan.
        var borrowed = !nearest && producerRows > 0;
        var maxChunk = Math.Min(sourceHeight, borrowed ? Math.Min(MaxChunkRows, producerRows) : MaxChunkRows);
        var sourceRowBytes = checked(sourceWidth * format.BytesPerPixel());
        var destStride = checked(destWidth * 4);
        var budget = options.MaxWorkingBytes > 0
            ? Math.Min(options.MaxWorkingBytes, DefaultBudgetBytes)
            : DefaultBudgetBytes;

        // Everything besides the ring and the staging chunk: the batch handed to the sink, nearest source row and
        // one float row per worker. FloatScratch is thread-local, so the row is per worker; the horizontal and
        // vertical passes do not overlap, so one row covers both. Nearest samples on the calling thread.
        var readyRows = Math.Min(OutputBatchRows, destHeight);
        var readyBytes = checked((long)readyRows * destWidth * format.BytesPerPixel());
        // Each pass owns a different batch. Charge the wider concurrent team, and only the
        // vertical team for tap arrays. Width alone misses sub-64K batches with many taps.
        var degree = RowParallel.ResolveDegree(options.MaxDegreeOfParallelism);
        var horizontal = sampling?.Horizontal ?? new KernelWork(Indexed: (double)destWidth * tapsX);
        var vertical = sampling?.Vertical ?? new KernelWork(Contiguous: (double)destWidth * tapsY);
        var axis = nearest ? null : sampling?.VerticalAxis();
        var batch = Batches(axis, sourceHeight, destHeight, producerRows, maxChunk, readyRows);
        readyRows = batch.Ready;
        readyBytes = checked((long)readyRows * destWidth * format.BytesPerPixel());
        var emitDegree = ScheduleCost.SamplingWorkers(vertical, readyRows, degree, readyRows < OutputBatchRows ? 4 : 8);
        var grain = borrowed ? 4 : RowParallel.RowsPerWorker;
        var pullWorkers = ScheduleCost.SamplingWorkers(horizontal, maxChunk, degree, grain);
        var emitWorkers = Math.Min(emitDegree, readyRows);
        var workers = Math.Max(pullWorkers, emitWorkers);

        if (nearest)
        {
            if (readyBytes + sourceRowBytes > budget)
            {
                throw new BudgetRefusal(
                    $"Streaming this nearest resize needs a {(readyBytes + sourceRowBytes) / (1024 * 1024)} MiB "
                    + $"working set ({readyBytes / (1024 * 1024)} MiB output batch and one source row), above the "
                    + $"{budget / (1024 * 1024)} MiB this path allows. Lower the degree or raise "
                    + "ExecuteOptions.MaxWorkingBytes.");
            }

            return new ResizeWorkspace(0, 0, readyRows, 1, 0, 0, readyBytes, 0, sourceRowBytes, 0, budget);
        }

        var workerRowBytes = checked((long)workers * Math.Max(sourceWidth * 4, destStride) * sizeof(float));
        var tapBytesPerWorker = tapsY <= Resample.VerticalStackTapLimit
            ? (long)Resample.VerticalStackTapLimit * (sizeof(int) + sizeof(float))
            : (long)tapsY * (sizeof(int) + sizeof(float));
        // Tap arrays are used only by Emit; no pull-worker scratch is simultaneously live.
        var tapWorkers = emitWorkers;
        var workerTapBytes = checked((long)tapWorkers * tapBytesPerWorker);
        var fixedBytes = checked(readyBytes + workerRowBytes + workerTapBytes);
        var rowFloats = (long)destStride * sizeof(float);
        var ringBase = Math.Min(sourceHeight, tapsY + 2L) * rowFloats;
        // The locality target includes the packed input even when its owner is the preceding stage.
        // Only admission and the actual reservation exclude the borrowed bytes.
        var perChunk = rowFloats + (borrowed ? 0 : sourceRowBytes);

        // The horizontal pass pulls one chunk of source rows at a time, and the ring holds the horizontally
        // resized ones. The chunk cap is a constant (256), so on a short image the stage's floor is set by the
        // cap rather than by the picture: at 640x360 a 256-row chunk is 71% of the height, and the stage held four
        // frames' worth — more memory than the frame it exists to avoid, and slower than the whole-image path.
        // The budget is therefore capped by one source frame, the same comparison the physical plan makes for the
        // row pump.
        // <para>The cap is only worth applying when it still leaves a usable chunk. On a high-bit-depth image the
        // ring is float rows (16 bytes per pixel against an 8-byte source frame), so one frame buys a handful of
        // rows: Rgba16 160x100 → 80x50 would drop from 256 rows to 4, which saves nothing on a stage that small
        // and pays for extra pull round-trips. There the cap is skipped and `MaxWorkingBytes` remains the only
        // limit. Both figures are compared after the same 256-row clamp, because that is the chunk that runs.
        // </para>
        var oneFrame = checked((long)sourceWidth * sourceHeight * format.BytesPerPixel());
        var uncappedChunk = (int)Math.Clamp((budget - fixedBytes - ringBase) / perChunk, 1, maxChunk);
        var frameChunk = (int)Math.Clamp((oneFrame - fixedBytes - ringBase) / (rowFloats + sourceRowBytes), 0, maxChunk);
        var effectiveBudget = frameChunk >= Math.Min(MinUsefulChunkRows, uncappedChunk)
            ? Math.Min(budget, oneFrame)
            : budget;

        var shared = effectiveBudget - fixedBytes;
        if (shared < ringBase)
        {
            throw new BudgetRefusal(
                $"Streaming this resize needs a {(ringBase + fixedBytes) / (1024 * 1024)} MiB working set "
                + $"({ringBase / (1024 * 1024)} MiB ring of {destWidth}-pixel rows, "
                + $"{readyBytes / (1024 * 1024)} MiB output batch, "
                + $"{workers} worker rows and {workerTapBytes / (1024 * 1024)} MiB vertical tap scratch), "
                    + $"above the {effectiveBudget / (1024 * 1024)} MiB this path allows. "
                + "Reduce the downsample ratio, resize in two steps, lower the degree, or raise "
                + "ExecuteOptions.MaxWorkingBytes.");
        }

        var chunkRows = (int)Math.Clamp((shared - ringBase) / perChunk, 1, maxChunk);
        if (frameChunk >= MinUsefulChunkRows) chunkRows = Math.Min(chunkRows, frameChunk);
        var ringRows = Math.Min(sourceHeight, tapsY + chunkRows + 2);
        var ringBytes = (long)ringRows * rowFloats;
        var stagingBytes = borrowed ? 0 : (long)chunkRows * sourceRowBytes;

        if (ringBytes + stagingBytes > shared)
        {
            throw new BudgetRefusal(
                $"Streaming this resize needs a {(ringBytes + stagingBytes + fixedBytes) / (1024 * 1024)} MiB "
                + $"working set ({ringBytes / (1024 * 1024)} MiB ring, "
                + $"{stagingBytes / (1024 * 1024)} MiB staging, {readyBytes / (1024 * 1024)} MiB output batch, "
                + $"{workers} worker rows, {workerTapBytes / (1024 * 1024)} MiB vertical tap scratch), "
                + $"above the {effectiveBudget / (1024 * 1024)} MiB this path allows. "
                + "Reduce the downsample ratio, resize in two steps, lower the degree, or raise "
                + "ExecuteOptions.MaxWorkingBytes.");
        }

        if (chunkRows != maxChunk)
        {
            // A tight ring can only release reservation. Reprice the actual batch within the
            // original team limits so a smaller chunk cannot invalidate admission.
            batch = Batches(axis, sourceHeight, destHeight, producerRows, chunkRows, readyRows);
            readyRows = batch.Ready;
            readyBytes = checked((long)readyRows * destWidth * format.BytesPerPixel());
            pullWorkers = ScheduleCost.SamplingWorkers(horizontal, chunkRows, pullWorkers, grain);
            emitDegree = ScheduleCost.SamplingWorkers(vertical, readyRows, emitDegree, readyRows < OutputBatchRows ? 4 : 8);
            workers = Math.Max(pullWorkers, emitDegree);
            workerRowBytes = checked((long)workers * Math.Max(sourceWidth * 4, destStride) * sizeof(float));
            workerTapBytes = checked((long)emitDegree * tapBytesPerWorker);
        }
        var machine = ScheduleMachine.Current;
        var price = machine.Price(horizontal * batch.SourceRows, 0, 0, pullWorkers, batch.Pulls) +
            machine.Price(vertical * destHeight, 0, 0, emitDegree, batch.Emits);
        return new ResizeWorkspace(chunkRows, ringRows, readyRows, workers, ringBytes, stagingBytes, readyBytes,
            workerRowBytes, 0, workerTapBytes, effectiveBudget)
        {
            PullDegree = pullWorkers, EmitDegree = emitDegree, Pulls = batch.Pulls, Emits = batch.Emits, Price = price,
        };
    }

    // The last required tap locates the producer block and its possibly short final chunk.
    // Consecutive outputs unlocked by one pull are emitted together up to the batch capacity.
    private static (int SourceRows, int Pulls, int Emits, int Ready) Batches(WeightTable? axis,
        int sourceHeight, int height, int producerRows, int chunk, int capacity)
    {
        var block = producerRows > 0 ? producerRows : sourceHeight;
        var last = axis is null ? sourceHeight : Math.Clamp(axis.Starts[^1] + axis.Taps, 1, sourceHeight);
        var perBlock = 1 + (block - 1) / chunk;
        var pulls = (last - 1) / block * perBlock + (last - 1) % block / chunk + 1;
        if (axis is null) return (last, pulls, Math.Max(1 + (height - 1) / capacity, Math.Min(height, pulls)), capacity);
        var emits = 0;
        var largest = 0;
        for (var row = 0; row < height; )
        {
            var needed = Math.Clamp(axis.Starts[row] + axis.Taps - 1, 0, sourceHeight - 1);
            var offset = needed % block;
            var through = Math.Min((long)sourceHeight, needed - offset + Math.Min((long)block, (offset / chunk + 1L) * chunk));
            var first = row++;
            while (row < height && Math.Min(sourceHeight, axis.Starts[row] + axis.Taps) <= through) row++;
            largest = Math.Max(largest, row - first);
            emits += 1 + (row - first - 1) / capacity;
        }
        return (last, pulls, emits, Math.Min(largest, capacity));
    }
}
