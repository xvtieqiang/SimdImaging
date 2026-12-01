namespace SimdImaging.Abstractions;

/// <summary>
/// A typed window onto one plane of a <see cref="PixelSurface"/>. It carries no ownership: it is valid exactly
/// as long as the lease it was built from, and every access re-checks that lease, so a plane that outlives its
/// surface throws instead of reading memory someone else now owns.
/// </summary>
public readonly struct PixelPlane
{
    private readonly PixelLease _lease;

    /// <summary>Binds a plane to a lease.</summary>
    /// <param name="lease">The memory every row is addressed through.</param>
    /// <param name="descriptor">Where the plane sits and how it is laid out.</param>
    /// <exception cref="ArgumentNullException"><paramref name="lease"/> is null.</exception>
    /// <exception cref="ArgumentException">The plane reaches past the end of the lease.</exception>
    public PixelPlane(PixelLease lease, PlaneDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (descriptor.RequiredLength > lease.Length)
            throw new ArgumentException(
                $"Plane {descriptor.Role} needs {descriptor.RequiredLength} B but the lease covers {lease.Length} B.",
                nameof(descriptor));
        _lease = lease;
        Descriptor = descriptor;
    }

    /// <summary>Where the plane sits and how it is laid out.</summary>
    public PlaneDescriptor Descriptor { get; }

    /// <summary>What the plane carries.</summary>
    public PlaneRole Role => Descriptor.Role;

    /// <summary>Logical width in pixel groups.</summary>
    public int Width => Descriptor.Width;

    /// <summary>Logical height in rows.</summary>
    public int Height => Descriptor.Height;

    /// <summary>Bytes the plane needs from the start of the lease.</summary>
    public long RequiredLength => Descriptor.RequiredLength;

    /// <summary>False once the surface has been disposed.</summary>
    public bool IsValid => _lease is not null && _lease.IsValid;

    /// <summary>The whole plane, when its rows are contiguous.</summary>
    /// <exception cref="InvalidOperationException">The plane is strided; read it row by row instead.</exception>
    /// <exception cref="ObjectDisposedException">The surface has been disposed.</exception>
    public ReadOnlySpan<byte> Span
    {
        get
        {
            if (_lease is null)
                throw new InvalidOperationException("This plane was not bound to a lease.");
            if (Descriptor.RowStride != Descriptor.RowBytes)
                throw new InvalidOperationException(
                    "The plane is strided; a contiguous span would read padding as pixels. Use Row(y).");
            var start = checked((int)Descriptor.Offset);
            return _lease.Memory.Span.Slice(start, checked((int)(Descriptor.RowBytes * Descriptor.Height)));
        }
    }

    /// <summary>One row, excluding stride padding.</summary>
    /// <param name="y">Row index, zero-based.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="y"/> is outside the plane.</exception>
    /// <exception cref="ObjectDisposedException">The surface has been disposed.</exception>
    public ReadOnlySpan<byte> Row(int y)
    {
        var (start, length) = Locate(y);
        return _lease.Memory.Span.Slice(start, length);
    }

    /// <summary>One row, writable, excluding stride padding.</summary>
    /// <param name="y">Row index, zero-based.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="y"/> is outside the plane.</exception>
    /// <exception cref="ObjectDisposedException">The surface has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The lease is read-only.</exception>
    public Span<byte> WritableRow(int y)
    {
        var (start, length) = Locate(y);
        return _lease.WritableMemory.Span.Slice(start, length);
    }

    private (int Start, int Length) Locate(int y)
    {
        if (_lease is null)
            throw new InvalidOperationException("This plane was not bound to a lease.");
        if ((uint)y >= (uint)Descriptor.Height)
            throw new ArgumentOutOfRangeException(nameof(y), y, $"Row {y} is outside 0..{Descriptor.Height - 1}.");
        var start = checked((int)(Descriptor.Offset + (long)y * Descriptor.RowStride));
        return (start, checked((int)Descriptor.RowBytes));
    }

    /// <inheritdoc/>
    public override string ToString() => Descriptor.ToString();
}
