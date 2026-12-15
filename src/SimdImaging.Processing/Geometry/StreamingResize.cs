using System.Buffers;
using System.Runtime.CompilerServices;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Geometry;

/// <summary>
/// A resize presented as rows: destination rows are produced on demand from a forward source, so a resize can sit
/// between two plans (or between a region and a sink) without an intermediate image.
/// <para>The arithmetic is the separable path <see cref="Resample.Resize(PixelView, int, int, Resampler, IPixelPool?)"/> uses — the same <c>WeightTable</c>, the
/// same premultiplied float rows, the same vertical convolution — so the bytes are identical.</para>
/// <para>Source rows are pulled in chunks so the horizontal pass can run one row per worker (a 4× downscale spends
/// four times as much work horizontally as vertically), and destination rows are emitted in batches so the vertical
/// pass does too. The budget is one account over everything this stage owns at once — the ring of horizontally
/// resized rows, the staging chunk, the output batch, the single source row, and one float row per worker — and it is
/// enforced by sizing the chunk from what is left, not by checking the ring alone. The reconstruction-weight tables
/// are not part of it: they belong to <see cref="MemoryBudget"/>'s shared weight cache. Nor are the decoder's and
/// encoder's own buffers, which this stage never sees.</para>
/// </summary>
internal interface IRowBorrowSource
{
    bool TryBorrow(int maxRows, out PixelView block);
}

internal sealed class ResizeRowSource : IRowSource, IDisposable, IRowBorrowSource
{
    /// <summary>Number of output batches actually produced, including the final short batch.</summary>
    internal int Batches { get; private set; }
    internal int Pulls { get; private set; }

    private readonly IRowSource _source;
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;
    private readonly int _destWidth;
    private readonly int _destHeight;
    private readonly WorkingFormat _format;
    private readonly int _srcRowBytes;
    private readonly int _destStride;
    private readonly WeightTable _weightsX;
    private readonly WeightTable _weightsY;
    private readonly CancellationToken _cancellation;
    private readonly int _pullDegree;
    private readonly int _emitDegree;

    // Nearest keeps the whole-image path's point-sampling fast path; every other filter takes the separable one.
    private readonly bool _nearest;
    private readonly int _tapX;
    private readonly int _tapY;

    private readonly int _chunkRows;
    private readonly int _ringRows;
    private readonly float[]? _ring;
    private readonly byte[]? _staging;
    private readonly byte[] _sourceRow;
    private readonly WorkingBuffer _ready;

    private int _pulled;       // source rows consumed
    private int _nextDest;     // first destination row not yet produced
    private int _readyRow;     // next ready row to hand out
    private int _readyCount;   // ready rows in the batch
    private bool _disposed;

    public ResizeRowSource(IRowSource source, int width, int height, Resampler resampler,
        ExecuteOptions? options = null)
        : this(source, Bind(source, width, height, resampler), options ?? new ExecuteOptions()) { }

    private static ResizeLayout Bind(IRowSource source, int width, int height, Resampler sampler)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        return ResizeLayout.Bind(source.Width, source.Height, source.Format, width, height, sampler);
    }

    internal ResizeRowSource(IRowSource source, ResizeLayout sampling, ExecuteOptions options,
        ResizeWorkspace? bound = null, IPixelPool? pool = null)
    {
        var width = sampling.Width;
        var height = sampling.Height;
        _source = source;
        _sourceWidth = source.Width;
        _sourceHeight = source.Height;
        _destWidth = width;
        _destHeight = height;
        _format = source.Format;
        _srcRowBytes = checked(_sourceWidth * _format.BytesPerPixel());
        _destStride = checked(width * 4);
        _cancellation = options.CancellationToken;

        var workspace = bound ?? sampling.Stream(options);
        _pullDegree = Math.Max(1, workspace.PullDegree);
        _emitDegree = Math.Max(1, workspace.EmitDegree);
        _weightsX = WeightTable.Build(_sourceWidth, width, sampling.Sampler);
        _weightsY = WeightTable.Build(_sourceHeight, height, sampling.Sampler);
        _nearest = sampling.Nearest;
        _tapX = sampling.TapX;
        _tapY = sampling.TapY;
        _chunkRows = workspace.ChunkRows;
        _ringRows = workspace.RingRows;

        // Reserve before the allocations: a reservation refused after them would leave the buffers nobody can
        // release, because a throwing constructor has no Dispose.
        ResidentBytes = workspace.TotalBytes;
        _workspaceLease = options.Workspace?.Reserve(ResidentBytes, "resize ring");
        float[]? ring = null;
        byte[]? staging = null;
        WorkingBuffer? ready = null;
        try
        {
            // Keep partial construction local: a failed later rent must return every earlier allocation because a
            // throwing constructor cannot be disposed by its caller.
            var sourceRow = workspace.IsNearest ? new byte[_srcRowBytes] : Array.Empty<byte>();
            if (!workspace.IsNearest)
            {
                ring = FloatScratch.Rent(checked(_ringRows * _destStride));
                if (workspace.StagingBytes > 0)
                    staging = ArrayPool<byte>.Shared.Rent(checked((int)workspace.StagingBytes));
                else if (source is not PlanRowSource)
                    throw new InvalidOperationException("Borrowed resize input needs a packed plan block.");
            }

            ready = WorkingBuffer.Rent(width, workspace.ReadyRows, _format, pool);
            _sourceRow = sourceRow;
            _ring = ring;
            _staging = staging;
            _ready = ready ?? throw new InvalidOperationException("The resize output batch was not allocated.");
        }
        catch
        {
            ready?.Dispose();
            if (ring is not null)
                FloatScratch.Return(ring);
            if (staging is not null)
                ArrayPool<byte>.Shared.Return(staging);
            _workspaceLease?.Dispose();
            _workspaceLease = null;
            throw;
        }
    }

    public int Width => _destWidth;

    public int Height => _destHeight;

    /// <summary>Bytes this instance holds at once: ring, staging, output batch, source row and worker rows. The
    /// constructor sizes the chunk so this figure fits the budget; tests pin that invariant.</summary>
    internal long ResidentBytes { get; private set; }

    private IDisposable? _workspaceLease;

    public WorkingFormat Format => _format;

    public int ReadRows(Span<byte> destination, int stride, int maxRows)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var rowBytes = _destWidth * _format.BytesPerPixel();
        if (stride == 0)
            stride = rowBytes;

        var copied = 0;
        while (copied < maxRows)
        {
            if (_readyRow == _readyCount)
            {
                if (_nextDest >= _destHeight)
                    break;
                Produce();
                Batches++;
            }

            var take = Math.Min(maxRows - copied, _readyCount - _readyRow);
            if (stride == rowBytes && _ready.View.Stride == rowBytes)
                _ready.View.Span.Slice(_readyRow * rowBytes, take * rowBytes)
                    .CopyTo(destination.Slice(copied * stride, take * stride));
            else
            for (var y = 0; y < take; y++)
                _ready.View.Row(_readyRow + y).CopyTo(destination.Slice((copied + y) * stride, rowBytes));
            _readyRow += take;
            copied += take;
        }

        return copied;
    }

    /// <summary>Lends the current ready slice until the next pull overwrites the batch.</summary>
    public bool TryBorrow(int maxRows, out PixelView block)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (maxRows <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxRows));
        if (_readyRow == _readyCount)
        {
            if (_nextDest >= _destHeight)
            {
                block = default;
                return false;
            }
            Produce();
            Batches++;
        }
        var take = Math.Min(maxRows, _readyCount - _readyRow);
        block = _ready.View.Slice(new ImageRect(0, _readyRow, _destWidth, take));
        _readyRow += take;
        return true;
    }

    /// <summary>Fills the ready batch with the next destination rows that can be completed.</summary>
    private void Produce()
    {
        _cancellation.ThrowIfCancellationRequested();
        _readyRow = 0;
        _readyCount = 0;

        if (_nearest)
        {
            ProduceNearest();
            return;
        }

        // Drain the rows unlocked by this pull. Filling the rest with the next pull would
        // split its vertical dispatch and retain a partly consumed batch across two chunks.
        var target = LastSourceRow(_nextDest);
        while (_pulled <= target)
        {
            var want = Math.Min(_chunkRows, LastSourceRow(_destHeight - 1) - _pulled + 1);
            PullAndConvert(want);
            Pulls++;
        }
        var start = _nextDest;
        var end = start + Math.Min(_ready.Height, _destHeight - start);
        while (_nextDest < end && LastSourceRow(_nextDest) < _pulled) _nextDest++;
        Emit(start, _nextDest - start);
    }

    private void ProduceNearest()
    {
        var batchRows = _ready.Height;
        var startsX = _weightsX.Starts;
        var startsY = _weightsY.Starts;
        var bandView = _ready.View;


        while (_readyCount < batchRows && _nextDest < _destHeight)
        {
            var sy = Math.Clamp(startsY[_nextDest] + _tapY, 0, _sourceHeight - 1);
            while (_pulled <= sy)
            {
                _cancellation.ThrowIfCancellationRequested();
                var read = _source.ReadRows(_sourceRow, 0, 1);
                if (read != 1)
                    throw new InvalidDataException(
                        $"The row source ended after {_pulled} of {_sourceHeight} rows.");
                _pulled++;
            }

            var destinationRow = bandView.Row(_readyCount);
            for (var x = 0; x < _destWidth; x++)
            {
                var from = (startsX[x] + _tapX) * 4;
                var pixel = Unsafe.ReadUnaligned<uint>(ref Unsafe.AsRef(in _sourceRow[from]));
                Unsafe.WriteUnaligned(ref destinationRow[x * 4], pixel);
            }

            _readyCount++;
            _nextDest++;

            if (_readyCount == batchRows)
                return;
        }
    }

    /// <summary>Reads <paramref name="count"/> source rows and resizes them horizontally into the ring, one row per
    /// worker.</summary>
    private void PullAndConvert(int count)
    {
        var baseRow = _pulled;
        PixelView block;
        if (_staging is null)
        {
            if (!((PlanRowSource)_source).TryBorrow(count, out block))
                throw new InvalidDataException($"The row source ended after {_pulled} of {_sourceHeight} rows.");
            count = block.Height;
            _pulled += count;
        }
        else
        {
            var offset = 0;
            while (offset < count)
            {
                _cancellation.ThrowIfCancellationRequested();
                var remaining = count - offset;
                var read = _source.ReadRows(_staging.AsSpan(offset * _srcRowBytes, remaining * _srcRowBytes),
                    _srcRowBytes, remaining);
                if (read <= 0 || read > remaining)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    throw new InvalidDataException($"Invalid row count after {_pulled} of {_sourceHeight} rows.");
                }
                _pulled += read;
                offset += read;
            }
            block = new PixelView(_staging, 0, _sourceWidth, count, _srcRowBytes, _format);
        }

        var ring = _ring!;

        var ringRows = _ringRows;
        var destStride = _destStride;
        var sourceWidth = _sourceWidth;
        var format = _format;
        var weightsX = _weightsX;

        RowParallel.ForBands(count, (from, to) =>
        {
            var floatRow = FloatScratch.Rent(sourceWidth * 4);
            try
            {
                for (var k = from; k < to; k++)
                {
                    var sy = baseRow + k;
                    Pixels.ReadRowPremultiplied(block.Row(k), sourceWidth, format,
                        floatRow);
                    Resample.HorizontalRow(floatRow, sourceWidth,
                        ring.AsSpan((sy % ringRows) * destStride, destStride), _destWidth, weightsX, format != WorkingFormat.Rgba32F);
                }
            }
            finally
            {
                FloatScratch.Return(floatRow);
            }
        }, _pullDegree, _cancellation);
    }

    /// <summary>Produces destination rows <c>[start, start + count)</c> into the ready batch.</summary>
    private void Emit(int start, int count)
    {
        var bandView = _ready.View;
        var ring = _ring!;

        var fusePack = _format == WorkingFormat.Rgba8 && Pixels.CanWriteRgba8Fused;
        // ForBands, not For: a 4× downscale completes only ~16 destination rows per chunk, which is below For's
        // 64 K-pixel gate and would run the vertical pass on one core.
        RowParallel.ForBands(count, (from, to) =>
        {
            float[]? outputRow = null;
            int[]? tapRows = null;
            float[]? tapWeights = null;
            try
            {
                if (!fusePack) outputRow = FloatScratch.Rent(_destStride);
                if (_weightsY.Taps > Resample.VerticalStackTapLimit)
                {
                    tapRows = new int[_weightsY.Taps];
                    tapWeights = new float[_weightsY.Taps];
                }

                for (var k = from; k < to; k++)
                {
                    var dy = start + k;
                    if (fusePack) Resample.VerticalRowRgba8(ring, _ringRows, _sourceHeight, _destWidth, dy, _weightsY, bandView.Row(k), tapRows, tapWeights); else { Resample.VerticalRow(ring, _ringRows, _sourceHeight, _destWidth, dy, _weightsY, outputRow!,
                        tapRows, tapWeights);
                    Pixels.WriteRowUnpremultiplied(outputRow!, _destWidth, _format, bandView.Row(k)); }
                }
            }
            finally
            {
                if (outputRow is not null)
                    FloatScratch.Return(outputRow);
            }
        }, _emitDegree, _cancellation);

        _readyCount = count;
    }

    private int LastSourceRow(int dy) =>
        Math.Clamp(_weightsY.Starts[dy] + _weightsY.Taps - 1, 0, _sourceHeight - 1);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _ready.Dispose();
            if (_ring is not null)
                FloatScratch.Return(_ring);
            if (_staging is not null)
                ArrayPool<byte>.Shared.Return(_staging);
        }
        finally
        {
            _workspaceLease?.Dispose();
            _workspaceLease = null;
        }
    }
}

/// <summary>Drives a <see cref="ResizeRowSource"/> into a sink: the single-resize entry.</summary>
internal static class StreamingResize
{
    /// <summary>What this stage may hold at once — ring, staging chunk, output batch, source row and one float row
    /// per worker — unless <see cref="ExecuteOptions.MaxWorkingBytes"/> asks for less.</summary>
    internal const long DefaultBudgetBytes = ResizeWorkspace.DefaultBudgetBytes;

    /// <summary>Runs the resize, returns the destination rows written.</summary>
    public static int Execute(IRowSource source, IRowSink sink, int width, int height, Resampler resampler,
        ExecuteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sink);
        options ??= new ExecuteOptions();
        var sampling = ResizeLayout.Bind(source.Width, source.Height, source.Format, width, height, resampler);
        var workspace = sampling.Stream(options);
        var copyBytes = checked((long)width * Math.Min(Pipeline.TransferRows, height) * source.Format.BytesPerPixel());
        var bytes = checked(workspace.TotalBytes + copyBytes);
        WorkingSetBudget.Ensure(bytes, 0, 1, options, "The streaming resize and transfer pipeline");
        using var lease = options.Workspace?.Reserve(bytes, "streaming resize and transfer");
        options = options with { Workspace = null };
        using var rows = new ResizeRowSource(source, sampling, options, workspace);
        return Pipeline.Copy(rows, sink, options.CancellationToken, options);
    }
}
