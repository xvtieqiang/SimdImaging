using SimdImaging.Abstractions;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>A forward source over the common local-chain state machine. Every intermediate row is produced
/// once; the source owns neither its upstream input nor a whole decoded frame.</summary>
internal sealed class PlanRowSource : IRowSource, IDisposable
{
    private readonly IRowSource _source;
    private readonly ExecuteOptions _options;
    private readonly WorkingBuffer? _output;
    private readonly RowChainGroup? _chain;
    private readonly IDisposable? _lease;
    private int _row,_available,_cursor;
    private bool _disposed;

    internal PlanRowSource(ProcessingPlan plan,IRowSource source,ExecuteOptions? options=null,IPixelPool? pool=null)
        : this(Bind(plan, source, options), source, options ?? new ExecuteOptions(), pool) { }

    private static PhysicalRows Bind(ProcessingPlan plan, IRowSource source, ExecuteOptions? options)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(source);
        if (source.Width <= 0 || source.Height <= 0) throw new ArgumentException("A row source needs positive geometry.", nameof(source));
        var refusal = StreamingExecutor.Classify(plan.Steps, out var refusing);
        if (refusal != StreamRefusal.None) throw new NotSupportedException($"The plan cannot stream ({refusal} at '{refusing}').");
        return PhysicalRows.Bind(plan, source.Width, source.Height, source.Format, options ?? new ExecuteOptions());
    }

    internal PlanRowSource(PhysicalRows rows, IRowSource source, ExecuteOptions options, IPixelPool? pool)
    {
        _source = source;
        _options = options;
        if (rows.Steps.Count == 0) return;
        var layout = rows.Layout;
        var block = layout.BlockRows;
        var estimate = rows.Bytes;
        WorkingSetBudget.Ensure(estimate, rows.Undeclared, rows.Steps.Count, options, "Streaming");
        _lease=_options.Workspace?.Reserve(estimate,"row chain");
        try
        {
            _output=WorkingBuffer.Rent(Width,block,Format,pool);
            _chain = rows.Open(new RowChain.ForwardInput(source, _options.CancellationToken), Format,
                _options.CancellationToken, pool);
        }
        catch { _output?.Dispose();_lease?.Dispose();throw; }
    }

    public int Width=>_source.Width;
    public int Height=>_source.Height;
    public WorkingFormat Format=>_source.Format;
    internal int Bands=>_chain?.Blocks ?? 0;

    public int ReadRows(Span<byte> destination,int stride,int maxRows)
    {
        ObjectDisposedException.ThrowIf(_disposed,this);
        if(maxRows<0) throw new ArgumentOutOfRangeException(nameof(maxRows));
        if(stride==0) stride=Width*Format.BytesPerPixel();
        var bytes=Width*Format.BytesPerPixel();
        if(stride<bytes || (maxRows>0 && (long)(maxRows-1)*stride+bytes>destination.Length))
            throw new ArgumentException("The destination does not cover the requested rows.",nameof(destination));
        if(_chain is null) return _source.ReadRows(destination,stride,maxRows);
        var copied = 0;
        while (copied < maxRows && TryBorrow(maxRows - copied, out var block))
        {
            if (stride == bytes && block.Stride == bytes)
                block.Span.CopyTo(destination[(copied * stride)..]);
            else
                for (var y = 0; y < block.Height; y++)
                    block.Row(y).CopyTo(destination.Slice((copied + y) * stride, bytes));
            copied += block.Height;
        }
        return copied;
    }

    // The view is valid only until the next pull. Consumers finish the synchronous worker dispatch
    // or sink call before asking for another block. Short final batches never expose uninitialised rows.
    internal bool TryBorrow(int maxRows, out PixelView block)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _options.CancellationToken.ThrowIfCancellationRequested();
        if (_cursor == _available)
        {
            if (_row == Height) { block = default; return false; }
            _available = Math.Min(_output!.Height, Height - _row);
            _chain!.CopyTo(_output.View, 0, _available);
            _row += _available;
            _cursor = 0;
        }
        var take = Math.Min(maxRows, _available - _cursor);
        block = _output!.View.Slice(new ImageRect(0, _cursor, Width, take));
        _cursor += take;
        RowParallel.LastWorkerCount = _chain!.Workers;
        return true;
    }

    public void Dispose()
    {
        if(_disposed) return;_disposed=true;
        _chain?.Dispose();_output?.Dispose();_lease?.Dispose();
    }
}
