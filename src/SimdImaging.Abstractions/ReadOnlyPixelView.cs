namespace SimdImaging.Abstractions;

/// <summary>
/// The read-only counterpart of <see cref="PixelView"/>: the same window over
/// <see cref="ReadOnlyMemory{T}"/> instead of <see cref="Memory{T}"/>.
/// <para>
/// A <see cref="PixelLease"/> granted <see cref="PixelAccess.Read"/> — a decoder's borrowed buffer, a caller's
/// pinned frame — can only hand out <see cref="ReadOnlyMemory{T}"/>, so without this type that memory could not
/// become a view at all and every read-only operator had to be given a copy. Operators that never write take
/// this type; a <see cref="PixelView"/> widens to it implicitly, and the bytes are shared rather than copied.
/// </para>
/// <para>
/// Rows are <see cref="Stride"/> bytes apart and a row is <c>Width × Format.BytesPerPixel()</c> bytes; bytes
/// between the end of a row and the next are padding and are never read.
/// </para>
/// </summary>
public readonly struct ReadOnlyPixelView
{
    private readonly ReadOnlyMemory<byte> _memory;
    private readonly int _offset;

    /// <summary>Creates a read-only view over <paramref name="memory"/>.</summary>
    /// <param name="memory">The backing storage, which this view cannot write.</param>
    /// <param name="offset">Byte offset of the first pixel.</param>
    /// <param name="width">Pixels per row (&gt; 0).</param>
    /// <param name="height">Rows (&gt; 0).</param>
    /// <param name="stride">Bytes from one row to the next, at least <c>width × bytesPerPixel</c>.</param>
    /// <param name="format">The pixel layout.</param>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive, or <paramref name="stride"/> is too small.</exception>
    /// <exception cref="ArgumentException">The view does not fit in <paramref name="memory"/>.</exception>
    public ReadOnlyPixelView(ReadOnlyMemory<byte> memory, int offset, int width, int height, int stride,
        WorkingFormat format)
    {
        PixelGeometry.Validate(memory.Length, offset, width, height, stride, format, nameof(memory));
        _memory = memory;
        _offset = offset;
        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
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

    /// <summary>The view's bytes: <c>Height × Stride</c>, including row padding.</summary>
    public ReadOnlySpan<byte> Span => _memory.Span.Slice(_offset, checked(Stride * Height));

    /// <summary>The view's bytes as a <see cref="ReadOnlyMemory{T}"/>.</summary>
    public ReadOnlyMemory<byte> Memory => _memory.Slice(_offset, checked(Stride * Height));

    /// <summary>One row's pixels, excluding padding.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="y"/> is outside the view.</exception>
    public ReadOnlySpan<byte> Row(int y)
    {
        if ((uint)y >= (uint)Height)
            throw new ArgumentOutOfRangeException(nameof(y), y, $"Row must be 0..{Height - 1}.");
        return _memory.Span.Slice(_offset + y * Stride, RowBytes);
    }

    /// <summary>A zero-copy sub-view. The stride is preserved, so the result is usually not tightly packed.</summary>
    /// <exception cref="ArgumentException"><paramref name="rect"/> does not lie inside this view.</exception>
    public ReadOnlyPixelView Slice(ImageRect rect)
    {
        if (!rect.FitsIn(Width, Height))
            throw new ArgumentException($"The region {rect} does not fit in {Width}x{Height}.", nameof(rect));
        return new ReadOnlyPixelView(_memory, _offset + rect.Y * Stride + rect.X * Format.BytesPerPixel(),
            rect.Width, rect.Height, Stride, Format);
    }
}
