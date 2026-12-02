using System.Buffers;
using System.Diagnostics;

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
        for (var y = 0; y < Height; y++)
            ConvertRow(view.Row(y), sourceBytes, destination.Slice(y * stride, rowBytes), format, Width);
        return true;
    }

    private static void EnsureCopyable(PixelFormatDescriptor format)
    {
        format.Validate();
        var valid = (format.Sample, format.ContainerBits) switch
        {
            (SampleType.UInt8, 8) => format.Order is ComponentOrder.Gray or ComponentOrder.Bgr
                or ComponentOrder.Rgb or ComponentOrder.Rgba or ComponentOrder.Bgra,
            (SampleType.UInt16, 16) => format.Order is ComponentOrder.Gray or ComponentOrder.Rgb
                or ComponentOrder.Rgba,
            _ => false,
        };
        if (!valid)
            throw new NotSupportedException($"No integer row conversion for {format}.");
    }

    /// <summary>Converts one row of 4-channel straight samples. Depth changes before layout, the order the
    /// conversion contract fixes: luma is taken at the destination depth, never before stretching.</summary>
    private static void ConvertRow(ReadOnlySpan<byte> source, int sourceBytes,
        Span<byte> destination, PixelFormatDescriptor format, int width)
    {
        var componentBytes = format.BytesPerComponent;
        var components = format.Components;
        for (var x = 0; x < width; x++)
        {
            var pixel = x * 4 * sourceBytes;
            uint r = ReadSample(source, pixel, sourceBytes);
            uint g = ReadSample(source, pixel + sourceBytes, sourceBytes);
            uint b = ReadSample(source, pixel + 2 * sourceBytes, sourceBytes);
            uint a = ReadSample(source, pixel + 3 * sourceBytes, sourceBytes);

            if (sourceBytes != componentBytes)
            {
                if (sourceBytes > componentBytes)
                {
                    r >>= 8;
                    g >>= 8;
                    b >>= 8;
                    a >>= 8;
                }
                else
                {
                    r *= 257;
                    g *= 257;
                    b *= 257;
                    a *= 257;
                }
            }

            var offset = x * components * componentBytes;
            var endian = format.Endianness;

            // A narrow destination (10 or 12 valid bits in a 16-bit container) takes the full-container value
            // and maps it into the bits the container actually carries. Gray luma is computed before that
            // mapping, because the luma weights are defined on the full-range value.
            var rn = Narrow(r, format);
            var gn = Narrow(g, format);
            var bn = Narrow(b, format);
            var an = Narrow(a, format);

            switch (format.Order)
            {
                case ComponentOrder.Gray:
                    WriteSample(destination, offset, Narrow(Luma(r, g, b), format), componentBytes, endian);
                    break;
                case ComponentOrder.Rgb:
                    WriteSample(destination, offset, rn, componentBytes, endian);
                    WriteSample(destination, offset + componentBytes, gn, componentBytes, endian);
                    WriteSample(destination, offset + 2 * componentBytes, bn, componentBytes, endian);
                    break;
                case ComponentOrder.Bgr:
                    WriteSample(destination, offset, bn, componentBytes, endian);
                    WriteSample(destination, offset + componentBytes, gn, componentBytes, endian);
                    WriteSample(destination, offset + 2 * componentBytes, rn, componentBytes, endian);
                    break;
                case ComponentOrder.Rgba:
                    WriteSample(destination, offset, rn, componentBytes, endian);
                    WriteSample(destination, offset + componentBytes, gn, componentBytes, endian);
                    WriteSample(destination, offset + 2 * componentBytes, bn, componentBytes, endian);
                    WriteSample(destination, offset + 3 * componentBytes, an, componentBytes, endian);
                    break;
                case ComponentOrder.Bgra:
                    WriteSample(destination, offset, bn, componentBytes, endian);
                    WriteSample(destination, offset + componentBytes, gn, componentBytes, endian);
                    WriteSample(destination, offset + 2 * componentBytes, rn, componentBytes, endian);
                    WriteSample(destination, offset + 3 * componentBytes, an, componentBytes, endian);
                    break;
                default:
                    throw new NotSupportedException($"No integer row conversion for {format}.");
            }
        }
    }

    /// <summary>
    /// Maps a full-container sample into the bits the destination actually carries. The inverse of the import
    /// rule: <see cref="BitAlignment.MostSignificant"/> keeps the value in the top bits (10-bit video in the high
    /// half of a 16-bit word), <see cref="BitAlignment.LeastSignificant"/> rescales into 0..2^valid-1.
    /// </summary>
    private static uint Narrow(uint value, PixelFormatDescriptor format)
    {
        var drop = format.ContainerBits - format.ValidBits;
        if (drop == 0)
            return value;
        if (format.Alignment == BitAlignment.MostSignificant)
            return value & ~((1u << drop) - 1u);

        var maxIn = (1u << format.ContainerBits) - 1u;
        var maxOut = (1u << format.ValidBits) - 1u;
        return (value * maxOut + maxIn / 2) / maxIn;
    }

    // T.871 weights 0.299 / 0.587 / 0.114 scaled to 256: they sum to exactly 256, so a grey pixel keeps its value.
    private static uint Luma(uint r, uint g, uint b) => (77 * r + 150 * g + 29 * b + 128) >> 8;

    private static uint ReadSample(ReadOnlySpan<byte> source, int offset, int bytes) => bytes switch
    {
        1 => source[offset],
        2 => BitConverter.IsLittleEndian
            ? (uint)(source[offset] | (source[offset + 1] << 8))
            : (uint)((source[offset] << 8) | source[offset + 1]),
        _ => throw new NotSupportedException($"{bytes}-byte samples have no integer row conversion."),
    };

    private static void WriteSample(Span<byte> destination, int offset, uint value, int bytes,
        SampleEndianness endianness)
    {
        if (bytes == 1)
        {
            destination[offset] = (byte)value;
            return;
        }
        if (endianness == SampleEndianness.LittleEndian)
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
