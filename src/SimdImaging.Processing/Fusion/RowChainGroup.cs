using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Processing.Fusion;

/// <summary>Independent column owners around the common row state machine. Random-access frames dispatch each
/// owner once. Forward and region inputs publish one immutable source block before the owners advance.</summary>
internal sealed class RowChainGroup : IDisposable, RowChain.IRowInput
{
    internal readonly record struct Layout(bool ByRows, int Owners, int CoreColumns, int ReadColumns, int WorkspaceRows,
        int HaloX, int HaloY, int BlockRows, long WindowBytes, WorkingSetBudget.Scratch Scratch, RowChain.Storage Storage)
    {
        internal long ScratchBytes => Scratch.PeakBytes;
        internal bool BorrowSource { get; init; }
        internal bool InPlace { get; init; }
        internal int Undeclared => Scratch.Undeclared;
    }
    private readonly Layout _layout;
    private readonly RowChain[] _chains;
    private readonly int[] _coreLeft;
    private readonly RowChain.WindowInput[]? _readers;
    private readonly RowChain.IRowInput? _source;
    private readonly FusedWorkspace? _workspace;
    private readonly WorkingBuffer? _sourceWindow;
    private readonly WorkingBuffer? _borrowWindow;
    private readonly IRowBorrowSource? _borrow;
    private PixelView _sourceCache;
    private readonly CancellationToken _cancellation;
    private readonly int _left, _height;
    private int _next, _publishedThrough;
    private bool _disposed;

    internal static Layout Plan(int width, int height, WorkingFormat format, IReadOnlyList<PlanStep> steps,
        int first, int count, int block, int degree, int sourceWidth = 0, bool pumped = false, int targetHeight = 0,
        ImageRect[]? bounds = null, long available = long.MaxValue,
        Action<Layout, ScheduleCost>? visit = null, bool borrowSource = false)
    {
        block = Math.Min(block, height);
        if (sourceWidth == 0) sourceWidth = width;
        if (targetHeight == 0) targetHeight = height;
        var hx = 0; var hy = 0;
        for (var i = first; i < first + count; i++) { hx = checked(hx + steps[i].HaloX); hy = checked(hy + steps[i].HaloY); }
        var resolved = RowParallel.ResolveDegree(degree);
        var pixelBytes = format.BytesPerPixel();
        if (!pumped && hx == 0 && hy == 0)
        {
            var blocks = 1 + (height - 1) / block;
            var inPlace = RowChain.AllInPlace(steps, first, count);
            var windowBytes = inPlace ? 0L : checked((long)width * block * pixelBytes);
            var maximum = Math.Min(resolved, blocks);
            if (!inPlace)
                maximum = Math.Min(maximum, (int)Math.Max(1, (32L << 20) / windowBytes));
            Layout chosen = default;
            var score = double.PositiveInfinity;
            for (var workers = maximum; workers >= 1; workers = workers > 16 ? workers / 2 : workers - 1)
            {
                var temporary = RowChain.BindScratch(steps, first, count, width, height, block, format, workers, width);
                var layout = new Layout(true, workers, width, width, inPlace ? 0 : block, 0, 0, block,
                    checked(windowBytes * workers), temporary, default)
                { InPlace = inPlace };
                if (workers > 1 && checked(layout.WindowBytes + temporary.PeakBytes) > available) continue;
                var price = ScheduleCost.Columns(steps, first, count, width, targetHeight, format, layout, pumped, bounds);
                visit?.Invoke(layout, price);
                if (price.Score < score) { score = price.Score; chosen = layout; }
            }
            return chosen;
        }
        var storage = RowChain.Storage.Bind(steps, first, count, format, borrowGeneric: !pumped);
        var rows = RowChain.WorkspaceRows(steps, first, count, height, block, storage);
        // Suffix support determines repeated outputs. The first kernel's own halo only costs reads
        // when it can consume the original window. Score the balanced partitions that fit
        // the working-set target, including the shared pump, rings and transient scratch.
        var repeat = hx - (storage.BorrowFirst ? steps[first].HaloX : 0);
        var minCore = Math.Max(128L, hx + repeat / 2L);
        var desired = (int)Math.Min(resolved, Math.Max(1, width / minCore));
        // Limit packed windows relative to the raster. Format-independent float rings have a separate
        // floor, so charging them against a small byte image would serialise otherwise useful partitions.
        var windowTarget = checked((long)width * height * pixelBytes * (hy > 0 ? 2 : 1));
        Layout best = default;
        var bestScore = double.PositiveInfinity;
        var fit = false;
        // Bound planning cost for large caller-supplied degrees. Enumerate the final 16 choices exactly.
        for (var owners = desired; owners >= 1; owners = owners > 16 ? owners / 2 : owners - 1)
        {
            var core = 1 + (width - 1) / owners;
            var read = (int)Math.Min(sourceWidth, core + 2L * hx);
            var windows = checked((long)read * rows * owners * pixelBytes);
            if (pumped && borrowSource)
            {
                if (hy > 0) windows = checked(windows + (long)sourceWidth * Math.Min(height, hy + 1L) * pixelBytes);
            }
            else if (pumped && !CanShareInput(owners, hy, sourceWidth, read, storage))
                windows = checked(windows + (long)sourceWidth * Math.Min(height, block + 2L * hy) * pixelBytes);
            var scratch = RowChain.BindScratch(steps, first, count, read, height, block, format, owners, core);
            var candidate = new Layout(false, owners, core, read, rows, hx, hy, block, windows, scratch, storage)
            {
                BorrowSource = borrowSource && pumped,
            };
            var peak = checked(windows + scratch.PeakBytes);
            var fits = windows <= windowTarget && peak <= Math.Min(available, 32L << 20);
            if (fit && !fits) continue;
            var cost = fits ? ScheduleCost.Columns(steps, first, count, width, targetHeight, format,
                candidate, pumped, bounds) : default;
            if (fits) visit?.Invoke(candidate, cost);
            var score = fits ? cost.Score : peak;
            if (fits && !fit || score < bestScore)
            {
                fit = fits;
                bestScore = score;
                best = candidate;
            }
        }
        if (!fit && visit is not null)
            visit(best, ScheduleCost.Columns(steps, first, count, width, targetHeight, format, best, pumped, bounds));
        return best;
    }

    private static bool CanShareInput(int owners, int haloY, int width, int capacity, RowChain.Storage storage) =>
        owners == 1 && haloY == 0 && width <= capacity && (storage.Windows > 0 || !storage.BorrowFirst);

    internal RowChainGroup(RowChain.IRowInput input, PixelView? frame, IReadOnlyList<PlanStep> steps,
        int first, int count, WorkingFormat format, Layout layout, int left, int top, int width,
        CancellationToken cancellation, IPixelPool? pool)
    {
        Width = width;
        _borrow = layout.BorrowSource ? (input as RowChain.ForwardInput)?.Source as IRowBorrowSource : null;
        if (layout.BorrowSource && _borrow is null)
            throw new InvalidOperationException("A borrowed source window requires a borrowable row source.");
        _layout = layout; _left = left; _next = top; _height = input.Height;
        _publishedThrough = Math.Max(0, top - layout.HaloY);
        _cancellation = cancellation;
        _chains = new RowChain[layout.Owners];
        _coreLeft = new int[layout.Owners];
        if (layout.WorkspaceRows > 0) _workspace = new FusedWorkspace(layout.ReadColumns, layout.WorkspaceRows, format, layout.Owners, pool);
        try
        {
            if (frame is null)
            {
                _source = input;
                if (_borrow is not null && layout.HaloY > 0)
                    _borrowWindow = WorkingBuffer.Rent(input.Width, Math.Min(input.Height, layout.HaloY + 1), format, pool);
                if (_borrow is null)
                {
                    var inputRows = (int)Math.Min(input.Height, (long)layout.BlockRows + 2L * layout.HaloY);
                    if (CanShareInput(layout.Owners, layout.HaloY, input.Width, layout.ReadColumns, layout.Storage))
                        _sourceCache = _workspace!.Window(0).Slice(new ImageRect(0, 0, input.Width, inputRows));
                    else
                    {
                        _sourceWindow = WorkingBuffer.Rent(input.Width, inputRows, format, pool);
                        _sourceCache = _sourceWindow.View;
                    }
                }
                _readers = new RowChain.WindowInput[layout.Owners];
            }
            for (var i = first; i < first + count; i++) steps[i].Definition.Kernels.Prepare?.Invoke(input.Width, input.Height, format);
            for (var owner = 0; owner < layout.Owners; owner++)
            {
                var x = left + (layout.ByRows ? 0 : (int)((long)owner * width / layout.Owners));
                var core = layout.ByRows ? width : left + (int)((long)(owner + 1) * width / layout.Owners) - x;
                var from = Math.Max(0, x - layout.HaloX);
                var to = (int)Math.Min(input.Width, (long)x + core + layout.HaloX);
                var cols = to - from;
                _coreLeft[owner] = x;
                var arena = _workspace is null ? default :
                    _workspace.Window(owner).Slice(new ImageRect(0, 0, cols, layout.WorkspaceRows));
                RowChain.IWindow reader;
                if (frame is { } image) reader = new RowChain.ViewInput(image, from, cols);
                else reader = _readers![owner] = new RowChain.WindowInput(cols, input.Height, from);
                _chains[owner] = new RowChain(reader, steps, first, count, layout.BlockRows,
                    arena, top, cancellation, x - from, core, layout.ByRows, layout.Storage, layout.InPlace);
            }
        }
        catch { foreach (var chain in _chains) chain?.Dispose(); _sourceWindow?.Dispose(); _borrowWindow?.Dispose(); _workspace?.Dispose(); throw; }
    }

    // A partition boundary writes directly into the next group's published input block. The
    // requested rows are consecutive, including the initial upstream halo and the final short pull.
    public int Width { get; }
    public int Height => _height;
    void RowChain.IRowInput.Copy(int y, PixelView destination, int destinationY, int rows)
    {
        if (y != _next) throw new InvalidOperationException("Non-consecutive row group pull.");
        CopyTo(destination, destinationY, rows);
    }

    internal int Blocks { get; private set; }
    internal int Workers => _layout.Owners;

    private void RunOwner(int owner, PixelView destination, int destinationY, int rows) =>
        _chains[owner].ProduceBlock(rows, destination, _coreLeft[owner] - _left, destinationY);

    internal void CopyFrame(PixelView destination, int rows)
    {
        if (_source is not null) throw new InvalidOperationException("A forward input must publish its rows before its owners run.");
        RowParallel.ForBands(_layout.Owners, (start, end) =>
        {
            for (var owner = start; owner < end; owner++)
            {
                if (_layout.ByRows)
                {
                    var blocks = 1 + (rows - 1) / _layout.BlockRows;
                    var first = (int)((long)owner * blocks / _layout.Owners) * _layout.BlockRows;
                    var limit = Math.Min(rows, (long)(owner + 1) * blocks / _layout.Owners * _layout.BlockRows);
                    _chains[owner].CopyIndependentRows(destination, first, (int)limit);
                    continue;
                }
                for (var y = 0; y < rows; y += _layout.BlockRows)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    RunOwner(owner, destination, y, Math.Min(_layout.BlockRows, rows - y));
                }
            }
        }, _layout.Owners, _cancellation);
        Blocks += (rows + _layout.BlockRows - 1) / _layout.BlockRows;
        RowParallel.LastWorkerCount = _layout.Owners;
    }

    internal void CopyTo(PixelView destination, int destinationY, int rows)
    {
        if (_borrow is not null)
        {
            BorrowCopyTo(destination, destinationY, rows);
            RowParallel.LastWorkerCount = _layout.Owners;
            return;
        }
        while (rows > 0)
        {
            _cancellation.ThrowIfCancellationRequested();
            var take = Math.Min(rows, _layout.BlockRows);
            if (_source is not null)
            {
                // Every owner retains its own tail or ring. Only publish previously unread rows.
                var bottom = (int)Math.Min(_height, (long)_next + take + _layout.HaloY);
                var fresh = bottom - _publishedThrough;
                if (fresh > 0)
                {
                    _source.Copy(_publishedThrough, _sourceCache, 0, fresh);
                    var window = _sourceCache.Slice(new ImageRect(0, 0, _source.Width, fresh));
                    foreach (var reader in _readers!) { reader.Top = _publishedThrough; reader.Window = window; }
                    _publishedThrough = bottom;
                }
            }
            var outputY = destinationY;
            RowParallel.ForBands(_layout.Owners, (start, end) =>
            {
                for (var owner = start; owner < end; owner++) RunOwner(owner, destination, outputY, take);
            }, _layout.Owners, _cancellation);
            _next += take; destinationY += take; rows -= take; Blocks++;
        }
        RowParallel.LastWorkerCount = _layout.Owners;
    }

    // Copies borrow ready slices from the producing resize without a staging buffer. A slice may be
    // smaller than the planned block, so the output row count of each pass adapts to the borrowed rows.
    private void BorrowCopyTo(PixelView destination, int destinationY, int rows)
    {
        var requested = rows;
        while (rows > 0)
        {
            _cancellation.ThrowIfCancellationRequested();
            var logical = Math.Min(rows, _layout.BlockRows);
            var bottomTarget = (int)Math.Min(_height, (long)_next + logical + _layout.HaloY);
            var fresh = bottomTarget - _publishedThrough;
            var take = logical;
            if (fresh > 0)
            {
                if (!_borrow!.TryBorrow(fresh, out var block) || block.Height <= 0)
                    throw new InvalidDataException("The row source ended while borrowing a block.");
                var have = block.Height;
                var bottom = _publishedThrough + have;
                PixelView window;
                if (bottom < _height && bottom - _layout.HaloY - _next <= 0)
                {
                    // Edge batches can unlock fewer rows than the vertical halo. Accumulate them in
                    // the small halo buffer until at least one output row is complete.
                    if (_borrowWindow is null)
                        throw new InvalidDataException("Borrowed rows are smaller than the vertical halo.");
                    CopyBorrow(block, _borrowWindow.View, 0);
                    var need = _next + _layout.HaloY + 1 - _publishedThrough;
                    while (have < need && _publishedThrough + have < _height)
                    {
                        var remaining = need - have;
                        if (!_borrow.TryBorrow(remaining, out var next) || next.Height <= 0)
                            throw new InvalidDataException("The row source ended while accumulating a halo.");
                        if (have + next.Height > _borrowWindow.Height)
                            throw new InvalidDataException("The halo accumulation window is too small.");
                        CopyBorrow(next, _borrowWindow.View, have);
                        have += next.Height;
                    }
                    bottom = _publishedThrough + have;
                    window = _borrowWindow.View.Slice(new ImageRect(0, 0, _source!.Width, have));
                }
                else
                {
                    window = block.Slice(new ImageRect(0, 0, _source!.Width, block.Height));
                }
                if (bottom < bottomTarget)
                {
                    take = bottom >= _height
                        ? Math.Min(logical, _height - _next)
                        : Math.Min(logical, bottom - _layout.HaloY - _next);
                    if (take <= 0)
                        throw new InvalidDataException("A borrowed row block is smaller than the vertical halo.");
                }
                foreach (var reader in _readers!) { reader.Top = _publishedThrough; reader.Window = window; }
                _sourceCache = window;
                _publishedThrough = bottom;
            }
            var outputY = destinationY;
            RowParallel.ForBands(_layout.Owners, (start, end) =>
            {
                for (var owner = start; owner < end; owner++) RunOwner(owner, destination, outputY, take);
            }, _layout.Owners, _cancellation);
            _next += take;
            destinationY += take;
            rows -= take;
        }
        Blocks += (requested + _layout.BlockRows - 1) / _layout.BlockRows;
    }

    private static void CopyBorrow(PixelView source, PixelView destination, int row)
    {
        for (var y = 0; y < source.Height; y++)
            source.Row(y).CopyTo(destination.Row(row + y));
    }

    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        foreach (var chain in _chains) chain?.Dispose();
        _sourceWindow?.Dispose(); _borrowWindow?.Dispose(); _workspace?.Dispose();
        if (_source is RowChainGroup upstream) upstream.Dispose();
    }
}
