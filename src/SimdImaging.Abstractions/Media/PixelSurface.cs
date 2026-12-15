namespace SimdImaging.Abstractions;

/// <summary>
/// A described block of pixel memory: one descriptor, one lease, and the planes that address it.
/// <para>
/// This is the contract's unit of external data. It is deliberately not <c>Image</c>: an image is the working
/// core's object, always RGBA and always owned, while a surface is whatever the source actually produced —
/// planar, subsampled, borrowed, 10 bits in a 16-bit word — plus the lifetime rule that keeps it valid.
/// </para>
/// <para>
/// Disposing the surface disposes the lease; every plane taken from it becomes invalid at the same moment.
/// </para>
/// </summary>
public sealed class PixelSurface : IDisposable, IAsyncDisposable
{
    private readonly PixelPlane[] _planes;
    private readonly PixelLease _lease;
    private int _disposed;

    private PixelSurface(ImageDescriptor descriptor, PixelLease lease, MediaMetadata metadata)
    {
        _lease = lease;
        Descriptor = descriptor;
        Metadata = metadata;
        _planes = new PixelPlane[descriptor.Planes.Count];
        for (var i = 0; i < _planes.Length; i++)
            _planes[i] = new PixelPlane(lease, descriptor.Planes[i]);
    }

    /// <summary>What the surface is.</summary>
    public ImageDescriptor Descriptor { get; }

    /// <summary>The planes, in layout order.</summary>
    public IReadOnlyList<PixelPlane> Planes => Array.AsReadOnly(_planes);

    /// <summary>Opaque metadata travelling with the pixels.</summary>
    public MediaMetadata Metadata { get; }

    /// <summary>Bytes the lease covers.</summary>
    public long Length => _lease.Length;

    /// <summary>
    /// The whole leased block, raw, including any stride padding between rows. The descriptor says where each
    /// plane starts and how wide its rows are; a converter that understands strides addresses the planes
    /// inside this window directly, without copying them into a tight buffer first.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The surface has been disposed.</exception>
    public ReadOnlySpan<byte> Bytes => _lease.Memory.Span;

    /// <summary>
    /// The whole leased block as writable memory. This is the counterpart <see cref="Bytes"/> needs for an
    /// export boundary: a surface whose lease was granted read-only has no writable view and is refused here,
    /// not after a converter has already written part of a frame.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The surface has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The lease is read-only.</exception>
    public Span<byte> WritableBytes => _lease.WritableMemory.Span;

    /// <summary>False once disposed.</summary>
    public bool IsValid => Volatile.Read(ref _disposed) == 0 && _lease.IsValid;

    /// <summary>Binds a descriptor to memory, after checking every plane fits inside it.</summary>
    /// <param name="descriptor">What the data is.</param>
    /// <param name="lease">Where it lives, and for how long.</param>
    /// <param name="metadata">Opaque blocks carried alongside.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">A plane reaches past the end of the lease.</exception>
    public static PixelSurface Create(ImageDescriptor descriptor, PixelLease lease, MediaMetadata metadata = default)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(lease);

        // A surface is a CPU view. Memory this process cannot address has no representation here, so it is
        // refused at the boundary instead of being copied by something that cannot read it.
        if (lease.Kind != PixelMemoryKind.Cpu)
            throw new NotSupportedException(
                $"A {lease.Kind} lease has no CPU addressable view; transfer it into CPU memory first.");

        foreach (var plane in descriptor.Planes)
        {
            if (plane.RequiredLength > lease.Length)
                throw new ArgumentException(
                    $"Plane {plane.Role} needs {plane.RequiredLength} B but the lease covers {lease.Length} B. " +
                    "A descriptor that does not fit its memory is rejected here, not at read time.",
                    nameof(descriptor));
        }

        return new PixelSurface(descriptor, lease, metadata);
    }

    /// <summary>Disposes the lease, invalidating every plane taken from this surface. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _lease.Dispose();
    }

    /// <summary>The asynchronous counterpart of <see cref="Dispose"/>, for <c>await using</c>. It disposes the
    /// same lease synchronously; the point is that an async caller expresses the same single-owner lifetime.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Descriptor} ({_lease.Ownership})";
}
