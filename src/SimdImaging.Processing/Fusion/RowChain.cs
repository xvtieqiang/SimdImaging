using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Processing.Fusion;

/// <summary>A forward local chain. Each stage retains its input tail and optional horizontal float ring;
/// up to two shared windows carry bulk rows. The same state machine serves frames, row sources and regions.</summary>
internal sealed class RowChain : IDisposable
{
    // A stage that accepts explicit column offsets needs neither a packed source copy nor a final
    // scatter. Count the live packed edges, including the two endpoints, before renting an arena.
    internal readonly record struct Storage(bool BorrowFirst, bool DirectLast, int Windows)
    {
        internal static Storage Bind(IReadOnlyList<PlanStep> steps, int first, int count,
            WorkingFormat format, bool borrowGeneric = false)
        {
            bool AcceptsDirect(PlanStep step) =>
                (step.HaloY > 0 && step.Definition.Kernels.SeparableKernel is not null) ||
                (format == WorkingFormat.Rgba8 && step.Definition.Kernels.ByteTable is not null);
            var borrowDirect = AcceptsDirect(steps[first]);
            var borrow = borrowDirect || borrowGeneric;
            var direct = AcceptsDirect(steps[first + count - 1]) ||
                steps[first + count - 1].Definition.Kernels.IntoColumns is not null;
            // A generic borrow can fall back to the window on the final row of an interior owner
            // (a zero-copy view needs one trailing row of stride padding to validate), so keep its
            // window slot while still skipping the copy on every block that fits.
            return new(borrow, direct, Math.Min(2, count + 1 - (borrowDirect ? 1 : 0) - (direct ? 1 : 0)));
        }
    }

    internal static bool AllInPlace(IReadOnlyList<PlanStep> steps, int first, int count)
    {
        for (var i = first; i < first + count; i++)
            if (!steps[i].Definition.Kernels.InPlace) return false;
        return true;
    }

    private readonly Storage _storage;
    private readonly bool _inPlace;
    private readonly IWindow _input;
    private readonly IReadOnlyList<PlanStep> _steps;
    private readonly int _first;
    private readonly State[] _state;
    private readonly PixelView _a, _b;
    private readonly int _blockRows;
    private readonly CancellationToken _cancellation;
    private int _next, _inputNext;
    private readonly int[] _bottom, _left, _width;
    private readonly FloatScratch.ExecutionLease _scratch;
    private bool _disposed;

    internal RowChain(IWindow input, IReadOnlyList<PlanStep> steps, int first, int count, int blockRows,
        PixelView workspace, int top, CancellationToken cancellation, int coreLeft, int coreWidth, bool byRows, Storage storage,
        bool inPlace)
    {
        _storage = storage;
        _inPlace = inPlace;
        _input = input; _steps = steps; _first = first; _blockRows = blockRows; _next = top; _cancellation = cancellation;
        if (byRows)
        {
            _a = workspace;
            _state = [];
            _bottom = _left = _width = [];
            _independentCount = count;
            _scratch = FloatScratch.RentExecution();
            return;
        }
        var windowRows = WindowRows(steps, first, count, input.Height, blockRows);
        if (storage.Windows > 0) _a = workspace.Slice(new ImageRect(0, 0, input.Width, windowRows));
        _b = storage.Windows == 2 ? workspace.Slice(new ImageRect(0, windowRows, input.Width, windowRows)) : _a;
        _state = new State[count];
        _bottom = new int[count];
        _left = new int[count + 1];
        _width = new int[count + 1];
        _left[count] = coreLeft;
        _width[count] = coreWidth;
        var supportX = 0;
        for (var i = count - 1; i >= 0; i--)
        {
            supportX = checked(supportX + steps[first + i].HaloX);
            _left[i] = Math.Max(0, coreLeft - supportX);
            _width[i] = (int)Math.Min(input.Width, (long)coreLeft + coreWidth + supportX) - _left[i];
        }
        var offset = storage.Windows * windowRows;
        for (var i = 0; i < count; i++)
        {
            var rows = TailRows(steps[first + i], input.Height, i == 0 && storage.BorrowFirst);
            _state[i] = new State(rows > 0 ? workspace.Slice(new ImageRect(0, offset, input.Width, rows)) : default);
            offset += rows;
        }
        // Every stage starts at the first row required by its downstream support. The first
        // block fills that entire dependency range in one pass, rather than recursively splitting
        // a prefix into each upstream stage's private tail.
        var next = top;
        for (var i = count - 1; i >= 0; i--)
        {
            _state[i].Next = next;
            next = Math.Max(0, next - steps[first + i].HaloY);
        }
        _inputNext = next;
        _scratch = FloatScratch.RentExecution();
    }

    private readonly int _independentCount;

    // With no inter-row or inter-column dependency a frame owner can borrow complete rows
    // from both ends. The parity of the remaining stages always places the last write in the result.
    internal void CopyIndependentRows(PixelView destination, int first, int limit)
    {
        using var nested = RowParallel.EnterWorker();
        using var scratch = _scratch.Enter();
        var frame = ((ViewInput)_input).Image;
        for (var y = first; y < limit; y += _blockRows)
        {
            var rows = Math.Min(limit - y, _blockRows);
            var band = new ImageRect(0, y, frame.Width, rows);
            var input = frame.Slice(band);
            var result = destination.Slice(band);
            if (_inPlace)
            {
                // Certified point stages read and write the destination directly: no intermediate
                // window and no source copy, and every byte is still produced once per stage.
                for (var i = 0; i < _independentCount; i++)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    InvokeLocal(_steps[_first + i], i == 0 ? input : result, result, rows, 0);
                }
                continue;
            }
            var window = _a.Slice(new ImageRect(0, 0, frame.Width, rows));
            for (var i = 0; i < _independentCount; i++)
            {
                _cancellation.ThrowIfCancellationRequested();
                var target = ((_independentCount - i) & 1) == 0 ? window : result;
                InvokeLocal(_steps[_first + i], input, target, rows, 0);
                input = target;
            }
        }
    }

    private static void InvokeLocal(PlanStep step, PixelView source, PixelView target, int rows, int offset)
    {
        if (step.Definition.Into is { } into)
        {
            into(source, target, 0, rows, offset);
            return;
        }
        if (step.Definition.RowInto is { } rowInto)
        {
            rowInto(source, target, 0, rows, offset);
            return;
        }
        var rect = new ImageRect(0, offset, source.Width, rows);
        step.Invoke(source, target, rect, new ImageRect(0, 0, source.Width, source.Height));
        if (offset != 0) CopyRows(target, offset, target, 0, rows);
    }

    internal void ProduceBlock(int rows, PixelView destination, int destinationX, int destinationY)
    {
        using var nested = RowParallel.EnterWorker();
        using var scratch = _scratch.Enter();
        _cancellation.ThrowIfCancellationRequested();
        var bottom = _next + rows;
        for (var i = _state.Length - 1; i >= 0; i--)
        {
            _bottom[i] = bottom;
            bottom = (int)Math.Min(_input.Height, (long)bottom + _steps[_first + i].HaloY);
        }

        var input = _a;
        var output = _b;
        var inputTop = _inputNext;
        var inputRows = bottom - inputTop;
        if (!_storage.BorrowFirst && inputRows > 0) _input.Copy(inputTop, input, 0, inputRows);
        _inputNext = bottom;

        for (var i = 0; i < _state.Length; i++)
        {
            _cancellation.ThrowIfCancellationRequested();
            var step = _steps[_first + i];
            var state = _state[i];
            var y = state.Next;
            var count = _bottom[i] - y;
            if (count == 0)
            {
                inputTop = y;
                inputRows = 0;
                (input, output) = (output, input);
                continue;
            }
            var top = Math.Max(0, y - step.HaloY);
            var keep = inputTop - top;
            var wanted = keep + inputRows;
            var borrow = i == 0 && _storage.BorrowFirst;
            if (!borrow && keep > 0 && state.Tail.Height > 0)
            {
                CopyRows(input, 0, input, keep, inputRows);
                CopyRows(state.Tail, top - state.Top, input, 0, keep);
            }
            var direct = i == _state.Length - 1 && _storage.DirectLast;
            var source = borrow ? _input.Image : input;
            var sourceX = _left[i] + (borrow ? _input.X : 0);
            var sourceY = borrow ? inputTop - _input.Top : 0;
            var target = direct ? destination : output;
            var targetX = direct ? destinationX : _left[i + 1];
            var targetY = direct ? destinationY : 0;
            var columns = _width[i + 1];
            var kernels = step.Definition.Kernels;
            if (step.HaloY > 0 && kernels.SeparableKernel is { } kernel)
            {
                state.Separable ??= new FilterOps.SeparableRowState(columns, _input.Height, step.HaloY);
                FilterOps.SeparableInto(source, kernel.Value, target, targetY, count, y - top,
                    state.Separable, top, keep, sourceX, sourceY, _width[i], wanted,
                    _left[i + 1] - _left[i], columns, targetX);
            }
            else if (source.Format == WorkingFormat.Rgba8 && kernels.ByteTable is { } table)
            {
                PlanSteps.ApplyTable(source, target, sourceX, targetX, columns, sourceY, targetY, count, table.Value);
            }
            else if (kernels.IntoColumns is { } intoColumns)
            {
                var rect = new ImageRect(_left[i], 0, _width[i], wanted);
                PixelView packed;
                if (borrow)
                {
                    var borrowX = _left[i] + _input.X;
                    var borrowY = top - _input.Top;
                    var image = _input.Image;
                    var stride = image.Stride;
                    var borrowBpp = image.Format.BytesPerPixel();
                    var fits = borrowX >= 0 && borrowY >= 0 && _width[i] <= image.Width - borrowX &&
                        borrowY + wanted <= image.Height &&
                        (long)borrowY * stride + (long)borrowX * borrowBpp + (long)stride * wanted <=
                        (long)stride * image.Height;
                    if (fits)
                    {
                        packed = image.Slice(new ImageRect(borrowX, borrowY, _width[i], wanted));
                    }
                    else
                    {
                        _input.Copy(top, input, 0, wanted);
                        state.Top = top;
                        packed = input.Slice(rect);
                    }
                }
                else
                {
                    packed = input.Slice(rect);
                    var tail = Math.Min(state.Tail.Height, wanted);
                    if (tail > 0) CopyRows(packed, wanted - tail,
                        state.Tail.Slice(new ImageRect(_left[i], 0, _width[i], state.Tail.Height)), 0, tail);
                    state.Top = top + wanted - tail;
                }
                intoColumns(packed, target, targetY, count, y - top, _left[i + 1] - _left[i], columns, targetX);
            }
            else
            {
                var rect = new ImageRect(_left[i], 0, _width[i], wanted);
                PixelView packed;
                if (borrow)
                {
                    var borrowX = _left[i] + _input.X;
                    var borrowY = top - _input.Top;
                    var image = _input.Image;
                    var stride = image.Stride;
                    var borrowBpp = image.Format.BytesPerPixel();
                    var fits = borrowX >= 0 && borrowY >= 0 && _width[i] <= image.Width - borrowX &&
                        borrowY + wanted <= image.Height &&
                        (long)borrowY * stride + (long)borrowX * borrowBpp + (long)stride * wanted <=
                        (long)stride * image.Height;
                    if (fits)
                    {
                        packed = image.Slice(new ImageRect(borrowX, borrowY, _width[i], wanted));
                    }
                    else
                    {
                        _input.Copy(top, input, 0, wanted);
                        state.Top = top;
                        packed = input.Slice(rect);
                    }
                }
                else
                {
                    packed = input.Slice(rect);
                    var tail = Math.Min(state.Tail.Height, wanted);
                    if (tail > 0) CopyRows(packed, wanted - tail,
                        state.Tail.Slice(new ImageRect(_left[i], 0, _width[i], state.Tail.Height)), 0, tail);
                    state.Top = top + wanted - tail;
                }
                InvokeLocal(step, packed, output.Slice(rect), count, y - top);
            }
            state.Next = _bottom[i];
            inputTop = y;
            inputRows = count;
            (input, output) = (output, input);
        }
        _next += rows;
        if (_storage.DirectLast) return;
        // A bottom-right rectangle may not have padding for a full final stride. Copy just its pixels.
        var pixelBytes = destination.Format.BytesPerPixel();
        var bytes = _width[^1] * pixelBytes;
        for (var row = 0; row < rows; row++)
            input.Row(row).Slice(_left[^1] * pixelBytes, bytes)
                .CopyTo(destination.Row(destinationY + row).Slice(destinationX * pixelBytes, bytes));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        using (_scratch.Enter())
            foreach (var state in _state) state.Separable?.Dispose();
        _scratch.Dispose();
    }

    internal static int WindowRows(IReadOnlyList<PlanStep> steps, int first, int count, int height, int block)
    {
        var halo = 0;
        for (var i = first; i < first + count; i++) halo = checked(halo + steps[i].HaloY);
        return (int)Math.Min(height, (long)block + 2L * halo);
    }

    // A separable stage has already consumed the retained rows into its horizontal ring.
    // Only ordinary neighbourhood kernels need their packed input again on the next call.
    private static int TailRows(PlanStep step, int height, bool borrowedFirst) =>
        borrowedFirst || step.Definition.Kernels.SeparableKernel is not null
            ? 0 : (int)Math.Min(height, 2L * step.HaloY);

    internal static int WorkspaceRows(IReadOnlyList<PlanStep> steps, int first, int count, int height, int block, Storage storage)
    {
        if (storage.Windows == 0) return 0;
        var rows = checked(storage.Windows * WindowRows(steps, first, count, height, block));
        var padding = 0;
        for (var i = first; i < first + count; i++)
        {
            rows = checked(rows + TailRows(steps[i], height, i == first && storage.BorrowFirst));
            if (steps[i].HaloX > 0) padding = 1;
        }
        // Cropped column views retain the full final stride. The last owner needs a padding
        // row even when its pool returns exactly the requested slab length.
        return checked(rows + padding);
    }

    internal static WorkingSetBudget.Scratch BindScratch(IReadOnlyList<PlanStep> steps, int first, int count,
        int width, int height, int block, WorkingFormat format, int owners, int core)
    {
        long temporary = 0, retained = 0, perWorker = 0, shared = 0;
        var unknown = 0;
        var rows = WindowRows(steps, first, count, height, block);
        long support = 0, tables = 0;
        for (var i = first + count - 1; i >= first; i--)
        {
            var step = steps[i];
            var outputWidth = (int)Math.Min(width, core + 2 * support);
            support += step.HaloX;
            var inputWidth = (int)Math.Min(width, core + 2 * support);
            if (format == WorkingFormat.Rgba8 && step.Definition.Kernels.ByteTable is not null)
            {
                // The prepared table is shared by every owner, even on tiny regions where the
                // stand-alone point adapter would have selected its non-table implementation.
                tables = checked(tables + step.Definition.Kernels.TablePreparationBytes);
                continue;
            }
            var scratch = WorkingSetBudget.BindScratch(step, inputWidth, height, rows, format, owners, whole: false);
            unknown += scratch.Undeclared;
            shared = Math.Max(shared, scratch.Shared);
            var bytes = scratch.PeakBytes;
            var local = scratch.PerWorker;
            if (step.Definition.Kernels.SeparableKernel is not null && step.HaloY > 0)
            {
                // Each stage holds its own ring, but only one unpacked row per owner is live.
                retained = checked(retained + FilterOps.SeparableRingBytes(outputWidth, height, step.HaloY) * owners);
                local = FilterOps.SeparableTemporaryBytes(inputWidth, step.HaloY);
                bytes = checked(local * owners);
            }
            perWorker = Math.Max(perWorker, local);
            temporary = Math.Max(temporary, bytes);
        }
        return new(checked(temporary + retained + tables), checked(perWorker + retained / owners), checked(shared + tables), unknown);
    }

    internal static void CopyRows(PixelView source, int from, PixelView destination, int to, int rows)
    {
        if (rows == 0) return;
        var bytes = source.RowBytes;
        if (source.Stride == bytes && destination.Stride == bytes)
            source.Span.Slice(from * bytes, rows * bytes).CopyTo(destination.Span.Slice(to * bytes));
        else if (source.Span.Overlaps(destination.Span, out var offset) &&
            (long)offset + (long)to * destination.Stride > (long)from * source.Stride)
            for (var y = rows - 1; y >= 0; y--) source.Row(from + y).CopyTo(destination.Row(to + y));
        else for (var y = 0; y < rows; y++) source.Row(from + y).CopyTo(destination.Row(to + y));
    }

    private sealed class State(PixelView tail)
    {
        internal readonly PixelView Tail = tail;
        internal int Top, Next;
        internal FilterOps.SeparableRowState? Separable;
    }

    internal interface IRowInput
    {
        int Width { get; }
        int Height { get; }
        void Copy(int y, PixelView destination, int destinationY, int rows);
    }

    internal interface IWindow : IRowInput
    {
        PixelView Image { get; }
        int X { get; }
        int Top { get; }
    }

    internal sealed class ViewInput(PixelView image, int x = 0, int width = 0) : IWindow
    {
        public PixelView Image => image;
        public int X => x;
        public int Top => 0;
        public int Width => width == 0 ? image.Width : width;
        public int Height => image.Height;
        public void Copy(int y, PixelView destination, int destinationY, int rows)
        {
            var bytes = Width * image.Format.BytesPerPixel();
            var start = x * image.Format.BytesPerPixel();
            for (var row = 0; row < rows; row++) image.Row(y + row).Slice(start, bytes).CopyTo(destination.Row(destinationY + row));
        }
    }

    internal sealed class WindowInput(int width, int height, int x) : IWindow
    {
        internal PixelView Window;
        public PixelView Image => Window;
        public int X => x;
        public int Top { get; internal set; }
        public int Width => width;
        public int Height => height;
        public void Copy(int y, PixelView destination, int destinationY, int rows)
        {
            if (y < Top || (long)y + rows > Top + Image.Height)
                throw new InvalidOperationException("A row chain escaped its supplied source window.");
            var pixelBytes = Image.Format.BytesPerPixel();
            for (var row = 0; row < rows; row++)
                Image.Row(y - Top + row).Slice(x * pixelBytes, width * pixelBytes).CopyTo(destination.Row(destinationY + row));
        }
    }

    internal sealed class ForwardInput(IRowSource source, CancellationToken cancellation) : IRowInput
    {
        internal IRowSource Source => source;
        private int _row;
        public int Width => source.Width;
        public int Height => source.Height;
        public void Copy(int y, PixelView destination, int destinationY, int rows)
        {
            if (y != _row) throw new InvalidOperationException("A forward row chain requested rows out of order.");
            while (rows > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var target = destination.Slice(new ImageRect(0, destinationY, Width, rows));
                var read = source.ReadRows(target.Span, target.Stride, rows);
                if (read <= 0 || read > rows)
                {
                    cancellation.ThrowIfCancellationRequested();
                    throw new InvalidDataException($"The row source ended or returned an invalid count at row {_row} of {Height}.");
                }
                _row += read; destinationY += read; rows -= read;
            }
        }
    }

    internal sealed class RegionInput(IRegionSource source, int x, int width) : IRowInput
    {
        public int Width => width;
        public int Height => source.Height;
        public void Copy(int y, PixelView destination, int destinationY, int rows) =>
            source.ReadRegion(new ImageRect(x, y, width, rows),
                destination.Slice(new ImageRect(0, destinationY, width, rows)));
    }
}
