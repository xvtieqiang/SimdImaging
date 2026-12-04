using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimdImaging.Abstractions;

/// <summary>
/// An owned pixel buffer: width, height, row stride, working format and the memory behind them. Buffers come
/// from a pool (or wrap memory the caller owns) and are always released through <see cref="Dispose"/>.
/// <para>
/// It also implements <see cref="IMemoryOwner{T}"/> so a tightly packed buffer can be handed straight to
/// an encoder without a copy. <see cref="IMemoryOwner{T}.Memory"/> throws
/// when the buffer is not tight: making a non-tight buffer pretend to be contiguous is exactly the kind of
/// silent lie this library refuses.
/// </para>
/// </summary>
public sealed class WorkingBuffer : IDisposable, IMemoryOwner<byte>
{
    private readonly Memory<byte> _memory;
    private readonly int _offset;
    private readonly int _length;      // tightly packed byte count
    private IMemoryOwner<byte>? _owner;
    private int _disposed;

    private WorkingBuffer(IMemoryOwner<byte>? owner, Memory<byte> memory, int offset,
        int width, int height, int stride, WorkingFormat format)
    {
        _owner = owner;
        _memory = memory;
        _offset = offset;
        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
        _length = checked(stride * height);
    }

    /// <summary>Pixels per row.</summary>
    public int Width { get; }

    /// <summary>Rows.</summary>
    public int Height { get; }

    /// <summary>Bytes from one row to the next.</summary>
    public int Stride { get; }

    /// <summary>The pixel layout.</summary>
    public WorkingFormat Format { get; }

    /// <summary>Bytes of one row's pixels, excluding padding.</summary>
    public int RowBytes => Width * Format.BytesPerPixel();

    /// <summary>True when rows are back to back (<see cref="Stride"/> equals <see cref="RowBytes"/>), so the
    /// whole buffer is contiguous and can be exposed as one <see cref="Memory{T}"/>.</summary>
    public bool IsTight => Stride == RowBytes;

    /// <summary>A view over the whole buffer.</summary>
    /// <exception cref="ObjectDisposedException">The buffer has been disposed.</exception>
    public PixelView View
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return new PixelView(_memory, _offset, Width, Height, Stride, Format);
        }
    }

    /// <summary>
    /// The whole buffer as a <see cref="ReadOnlyPixelView"/>. A view taken here cannot write even though the
    /// buffer can — that is the point: handing pixels to something that only measures them should not hand out
    /// write access, and a borrowed read-only lease has no writable view to offer at all.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The buffer has been disposed.</exception>
    public ReadOnlyPixelView ReadOnlyView
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return new ReadOnlyPixelView(_memory, _offset, Width, Height, Stride, Format);
        }
    }

    /// <summary>
    /// Rents a tightly packed buffer from <paramref name="pool"/> (or <see cref="ArrayPixelPool.Shared"/>).
    /// Contents are undefined; <c>Image.Create</c> clears them.
    /// </summary>
    /// <remarks>
    /// Undefined is not "free": nothing in the engine assumes a rented buffer is zeroed, and a kernel that leaves
    /// part of its destination rectangle unwritten writes whatever the previous tenant left there into the result.
    /// That is a wrong image — possibly one carrying another image's pixels — not an exception. The property test
    /// <c>PoolContents_DoNotChangeTheResult</c> runs a plan against a pool that fills every rent with 0xA5 and
    /// compares it against a zero-filled one, so an operator that skips a channel or a padding row fails there.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive, or the size overflows.</exception>
    public static WorkingBuffer Rent(int width, int height, WorkingFormat format,
        IPixelPool? pool = null, bool clear = false)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");

        var stride = checked(width * format.BytesPerPixel());
        var length = checked(stride * height);
        var owner = (pool ?? ArrayPixelPool.Shared).Rent(length);
        if (clear)
            owner.Memory.Span.Slice(0, length).Clear();
        return new WorkingBuffer(owner, owner.Memory, 0, width, height, stride, format);
    }

    /// <summary>
    /// Takes over <paramref name="owner"/>: the buffer reads and writes the first
    /// <c>stride × height</c> bytes and disposes the owner when it is disposed.
    /// </summary>
    /// <exception cref="ArgumentException">The memory is too small for the requested layout.</exception>
    public static WorkingBuffer Wrap(IMemoryOwner<byte> owner, int width, int height, int stride, WorkingFormat format)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var rowBytes = checked(width * format.BytesPerPixel());
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride), stride, $"Stride must be at least {rowBytes} bytes.");
        if ((long)stride * height > owner.Memory.Length)
            throw new ArgumentException($"Memory of {owner.Memory.Length} bytes is too small for {width}x{height} at stride {stride}.", nameof(owner));
        return new WorkingBuffer(owner, owner.Memory, 0, width, height, stride, format);
    }

    /// <summary>
    /// Copies this buffer into <paramref name="destination"/> in <paramref name="format"/>, row by row.
    /// The mapping is the fixed one every row copy in the library follows: a 16-bit source keeps its high byte
    /// in an 8-bit destination and an 8-bit source is stretched by ×257 into 16 bits; colour reaches grey as
    /// BT.601 luma; a layout without alpha drops it, never composites. Bytes between destination rows are
    /// left untouched.
    /// </summary>
    /// <param name="destination">The destination; rows are <paramref name="stride"/> bytes apart (0: tightly packed).</param>
    /// <param name="stride">Destination row stride in bytes; 0 means <c>width × destination bytes per pixel</c>.</param>
    /// <param name="format">The destination layout.</param>
    /// <returns>False when the destination does not fit.</returns>
    /// <exception cref="NotSupportedException">This buffer is <see cref="WorkingFormat.Rgba32F"/>, or the
    /// destination has no integer row conversion.</exception>
    public bool TryCopyTo(Span<byte> destination, int stride, PixelFormatDescriptor format)
    {
        EnsureCopyable(format);
        var view = View;   // throws when disposed
        var rowBytes = checked(Width * format.BytesPerPixel);
        if (stride == 0)
            stride = rowBytes;
        if (stride < rowBytes || destination.Length < (long)stride * (Height - 1) + rowBytes)
            return false;

        var sourceBytes = Format switch
        {
            WorkingFormat.Rgba8 => 1,
            WorkingFormat.Rgba16 => 2,
            WorkingFormat.Rgba32F => throw new NotSupportedException(
                $"Cannot copy {Format} to an integer layout; there is no tone policy."),
            _ => throw new ArgumentOutOfRangeException(nameof(Format), Format, "Not a defined working format."),
        };

        // Same order, same depth, nothing to narrow: the row loop below would write exactly the bytes the buffer
        // already holds, so a per-row move is not an approximation of it — it is it, at memory speed.
        if (format.Order == ComponentOrder.Rgba
            && format.ContainerBits == sourceBytes * 8
            && format.ValidBits == sourceBytes * 8
            && (sourceBytes == 1 || format.Endianness == SampleEndianness.LittleEndian))
        {
            for (var y = 0; y < Height; y++)
                view.Row(y).CopyTo(destination.Slice(y * stride, rowBytes));
            return true;
        }

        var row = new Row(format, sourceBytes);
        for (var y = 0; y < Height; y++)
            row.Write(view.Row(y), destination.Slice(y * stride, rowBytes), Width);
        return true;
    }

    private static void EnsureCopyable(PixelFormatDescriptor format)
    {
        format.Validate();
        if (!PackedFormats.CanWrite(format))
            throw new NotSupportedException($"No integer row conversion for {format}.");
    }

    /// <summary>
    /// Everything the row writer needs, hoisted out of the pixel loop: the source sample width, the destination
    /// component width, the depth rule and the destination order. The order used to be a <c>switch</c> inside the
    /// loop and the depth rule four calls deep; both are properties of the format, not of the pixel.
    /// </summary>
    private readonly struct Row
    {
        private readonly int _sourceBytes;
        private readonly int _componentBytes;
        private readonly bool _littleEndian;
        private readonly ComponentOrder _order;

        // Depth rule, decided once per buffer rather than per sample.
        private readonly bool _shrink;
        private readonly bool _widen;
        private readonly int _drop;
        private readonly bool _mostSignificant;
        private readonly uint _maxIn;
        private readonly uint _maxOut;

        internal Row(PixelFormatDescriptor format, int sourceBytes)
        {
            _sourceBytes = sourceBytes;
            _componentBytes = format.BytesPerComponent;
            _littleEndian = format.Endianness == SampleEndianness.LittleEndian;
            _order = format.Order;

            _shrink = sourceBytes > _componentBytes;
            _widen = sourceBytes < _componentBytes;
            _drop = format.ContainerBits - format.ValidBits;
            _mostSignificant = format.Alignment == BitAlignment.MostSignificant;
            _maxIn = (1u << format.ContainerBits) - 1u;
            _maxOut = (1u << format.ValidBits) - 1u;
        }

        internal void Write(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            // The order is a property of the destination, so branching on it per pixel bought nothing.
            // Eight bits in, eight bits out is the interop case and has no depth rule to apply at all, so it gets
            // loops with nothing left in them but the loads and the stores.
            // Rgba at the same depth is the identity case `TryCopyTo` handled before it got here.
            if (_sourceBytes == 1 && _componentBytes == 1 && _drop == 0)
            {
                switch (_order)
                {
                    case ComponentOrder.Bgra:
                        if (_littleEndian)
                        {
                            WriteBgra8(source, destination, width);
                            return;
                        }
                        break;
                    case ComponentOrder.Rgb:
                        WriteRgb8(source, destination, width);
                        return;
                    case ComponentOrder.Bgr:
                        WriteBgr8(source, destination, width);
                        return;
                    case ComponentOrder.Gray:
                        WriteGray8(source, destination, width);
                        return;
                }
            }

            // Sixteen bits in, eight out, nothing to narrow: the depth change is "keep the high byte", and the
            // four-component orders are the ones a 16-bit working image is exported through.
            if (_sourceBytes == 2 && _componentBytes == 1 && _drop == 0 && _order == ComponentOrder.Rgba)
            {
                WriteRgba16To8(source, destination, width);
                return;
            }

            // Eight bits in, sixteen out: the widening is x257, so both bytes of each sample are the input byte.
            if (_sourceBytes == 1 && _componentBytes == 2 && _drop == 0 && _order == ComponentOrder.Rgba)
            {
                WriteRgba8To16(source, destination, width);
                return;
            }

            switch (_order)
            {
                case ComponentOrder.Gray:
                    WriteGray(source, destination, width);
                    break;
                case ComponentOrder.GrayAlpha:
                    WriteGrayAlpha(source, destination, width);
                    break;
                case ComponentOrder.Rgb:
                    WriteRgb(source, destination, width);
                    break;
                case ComponentOrder.Bgr:
                    WriteBgr(source, destination, width);
                    break;
                case ComponentOrder.Rgba:
                    WriteRgba(source, destination, width);
                    break;
                case ComponentOrder.Bgra:
                    WriteBgra(source, destination, width);
                    break;
                default:
                    throw new NotSupportedException($"No integer row conversion for {_order}.");
            }
        }

        /// <summary>BGRA in, RGBA out, both eight bits: four bytes swapped as one 32-bit word. Little-endian only —
        /// the masks name byte positions, and on a big-endian machine the first byte is the most significant.</summary>
        private static void WriteBgra8(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var src = MemoryMarshal.Cast<byte, uint>(source);
            var dst = MemoryMarshal.Cast<byte, uint>(destination);
            for (var x = 0; x < width; x++)
            {
                var pixel = src[x];   // B, G, R, A from the low byte up
                dst[x] = (pixel & 0xFF00FF00u) | ((pixel & 0x00FF0000u) >> 16) | ((pixel & 0x000000FFu) << 16);
            }
        }

        /// <summary>Eight-bit working samples widened to sixteen: <c>v × 257</c> is <c>v &lt;&lt; 8 | v</c>, so both
        /// bytes of the sample are the input byte.</summary>
        private static void WriteRgba8To16(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 8)
            {
                destination[d] = destination[d + 1] = source[s];
                destination[d + 2] = destination[d + 3] = source[s + 1];
                destination[d + 4] = destination[d + 5] = source[s + 2];
                destination[d + 6] = destination[d + 7] = source[s + 3];
            }
        }

        /// <summary>Sixteen-bit working samples narrowed to eight: the high byte, which is the rule every 16→8
        /// row copy in the library follows.</summary>
        private static void WriteRgba16To8(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var src = MemoryMarshal.Cast<byte, ushort>(source);
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 4)
            {
                destination[d] = (byte)(src[s] >> 8);
                destination[d + 1] = (byte)(src[s + 1] >> 8);
                destination[d + 2] = (byte)(src[s + 2] >> 8);
                destination[d + 3] = (byte)(src[s + 3] >> 8);
            }
        }

        private static void WriteRgb8(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 3)
            {
                destination[d] = source[s];
                destination[d + 1] = source[s + 1];
                destination[d + 2] = source[s + 2];
            }
        }

        private static void WriteBgr8(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 3)
            {
                destination[d] = source[s + 2];
                destination[d + 1] = source[s + 1];
                destination[d + 2] = source[s];
            }
        }

        private static void WriteGray8(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0; x < width; x++, s += 4)
                destination[x] = (byte)((77 * source[s] + 150 * source[s + 1] + 29 * source[s + 2] + 128) >> 8);
        }

        private void WriteGray(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var bytes = _componentBytes;
            for (int x = 0, o = 0; x < width; x++, o += bytes)
            {
                Read(source, x, out var r, out var g, out var b, out var a);
                Scale(ref r, ref g, ref b, ref a);
                // Luma is taken on the full-range value: the weights are defined there, not on the narrowed bits.
                WriteSample(destination, o, Narrow((77 * r + 150 * g + 29 * b + 128) >> 8));
            }
        }

        /// <summary>Grey plus alpha: the luma rule of <see cref="WriteGray"/> and the alpha sample carried
        /// through the same depth change. A grey working image exports and imports back byte for byte.</summary>
        private void WriteGrayAlpha(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var bytes = _componentBytes;
            for (int x = 0, o = 0; x < width; x++, o += 2 * bytes)
            {
                Read(source, x, out var r, out var g, out var b, out var a);
                Scale(ref r, ref g, ref b, ref a);
                WriteSample(destination, o, Narrow((77 * r + 150 * g + 29 * b + 128) >> 8));
                WriteSample(destination, o + bytes, Narrow(a));
            }
        }

        private void WriteRgb(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var bytes = _componentBytes;
            for (int x = 0, o = 0; x < width; x++, o += 3 * bytes)
            {
                Read(source, x, out var r, out var g, out var b, out var a);
                Scale(ref r, ref g, ref b, ref a);
                WriteSample(destination, o, Narrow(r));
                WriteSample(destination, o + bytes, Narrow(g));
                WriteSample(destination, o + 2 * bytes, Narrow(b));
            }
        }

        private void WriteBgr(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var bytes = _componentBytes;
            for (int x = 0, o = 0; x < width; x++, o += 3 * bytes)
            {
                Read(source, x, out var r, out var g, out var b, out var a);
                Scale(ref r, ref g, ref b, ref a);
                WriteSample(destination, o, Narrow(b));
                WriteSample(destination, o + bytes, Narrow(g));
                WriteSample(destination, o + 2 * bytes, Narrow(r));
            }
        }

        private void WriteRgba(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var bytes = _componentBytes;
            for (int x = 0, o = 0; x < width; x++, o += 4 * bytes)
            {
                Read(source, x, out var r, out var g, out var b, out var a);
                Scale(ref r, ref g, ref b, ref a);
                WriteSample(destination, o, Narrow(r));
                WriteSample(destination, o + bytes, Narrow(g));
                WriteSample(destination, o + 2 * bytes, Narrow(b));
                WriteSample(destination, o + 3 * bytes, Narrow(a));
            }
        }

        private void WriteBgra(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var bytes = _componentBytes;
            for (int x = 0, o = 0; x < width; x++, o += 4 * bytes)
            {
                Read(source, x, out var r, out var g, out var b, out var a);
                Scale(ref r, ref g, ref b, ref a);
                WriteSample(destination, o, Narrow(b));
                WriteSample(destination, o + bytes, Narrow(g));
                WriteSample(destination, o + 2 * bytes, Narrow(r));
                WriteSample(destination, o + 3 * bytes, Narrow(a));
            }
        }

        /// <summary>One pixel of the working buffer: four straight samples, tight, little-endian by construction.</summary>
        private void Read(ReadOnlySpan<byte> source, int x, out uint r, out uint g, out uint b, out uint a)
        {
            var offset = x * 4 * _sourceBytes;
            if (_sourceBytes == 1)
            {
                r = source[offset];
                g = source[offset + 1];
                b = source[offset + 2];
                a = source[offset + 3];
                return;
            }

            r = (uint)(source[offset] | (source[offset + 1] << 8));
            g = (uint)(source[offset + 2] | (source[offset + 3] << 8));
            b = (uint)(source[offset + 4] | (source[offset + 5] << 8));
            a = (uint)(source[offset + 6] | (source[offset + 7] << 8));
        }

        /// <summary>Depth change before layout, the order the conversion contract fixes.</summary>
        private void Scale(ref uint r, ref uint g, ref uint b, ref uint a)
        {
            if (_shrink)
            {
                r >>= 8;
                g >>= 8;
                b >>= 8;
                a >>= 8;
            }
            else if (_widen)
            {
                r *= 257;
                g *= 257;
                b *= 257;
                a *= 257;
            }
        }

        /// <summary>
        /// Maps a full-container sample into the bits the destination actually carries. The inverse of the import
        /// rule: <see cref="BitAlignment.MostSignificant"/> keeps the value in the top bits (10-bit video in the high
        /// half of a 16-bit word), <see cref="BitAlignment.LeastSignificant"/> rescales into 0..2^valid-1.
        /// </summary>
        private uint Narrow(uint value)
        {
            if (_drop == 0)
                return value;
            if (_mostSignificant)
                return value & ~((1u << _drop) - 1u);

            return (value * _maxOut + _maxIn / 2) / _maxIn;
        }

        private void WriteSample(Span<byte> destination, int offset, uint value)
        {
            if (_componentBytes == 1)
            {
                destination[offset] = (byte)value;
                return;
            }
            if (_littleEndian)
            {
                destination[offset] = (byte)value;
                destination[offset + 1] = (byte)(value >> 8);
            }
            else
            {
                destination[offset] = (byte)(value >> 8);
                destination[offset + 1] = (byte)value;
            }
        }
    }

    /// <summary>Copies the buffer into a new, tightly packed buffer the caller owns.</summary>
    public WorkingBuffer Clone(IPixelPool? pool = null)
    {
        var copy = Rent(Width, Height, Format, pool);
        for (var y = 0; y < Height; y++)
            View.Row(y).CopyTo(copy.View.Row(y));
        return copy;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The buffer is not tightly packed.</exception>
    Memory<byte> IMemoryOwner<byte>.Memory
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!IsTight)
                throw new InvalidOperationException(
                    $"A {Width}x{Height} buffer with stride {Stride} is not tightly packed ({RowBytes} bytes per row); its rows cannot be exposed as one contiguous block.");
            return _memory.Slice(_offset, _length);
        }
    }

    /// <summary>True once <see cref="Dispose"/> has returned the memory to its pool. Reading a view taken before
    /// that is undefined rather than guarded: the pixels may already belong to someone else.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Returns the memory to its pool (or disposes the wrapped owner). Safe to call more than once;
    /// afterwards <see cref="View"/> throws.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        GC.SuppressFinalize(this);
        Interlocked.Exchange(ref _owner, null)?.Dispose();
    }

    /// <summary>
    /// Backstop for a caller who never disposes: the lease still goes back to the pool when the garbage collector
    /// reaches the buffer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without this, a dropped image is collected like any other object, but the pool never learns the buffer is
    /// free — measured at 8K as 27.8 MB allocated per round with <c>using</c> against 116.5 MB without, and a peak
    /// that goes from 336 MB to 1373 MB. The memory is not leaked either way; what is lost is reuse.
    /// </para>
    /// <para>
    /// With it, forgetting costs latency instead of allocation: the buffer returns when the collector runs rather
    /// than when the variable leaves scope. A caller who does dispose pays nothing extra — <see cref="Dispose"/>
    /// suppresses this finalizer, so the object leaves the finalization queue on the spot.
    /// </para>
    /// <para>
    /// Debug builds say something first. A silent fourfold allocation rate is the kind of thing that is noticed
    /// in production and never in review.
    /// </para>
    /// </remarks>
    ~WorkingBuffer()
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            Debug.WriteLine(
                $"WorkingBuffer {Width}x{Height} ({Format}) reached the finalizer: it was never disposed. "
                + "The buffer is going back to the pool, but only now — `using` returns it immediately.");
        }

        Interlocked.Exchange(ref _owner, null)?.Dispose();
    }
}
