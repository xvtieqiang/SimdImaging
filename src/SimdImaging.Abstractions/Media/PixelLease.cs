using System.Buffers;

namespace SimdImaging.Abstractions;

/// <summary>Who is responsible for releasing the memory behind a lease.</summary>
public enum PixelOwnership : byte
{
    /// <summary>The caller keeps ownership. Disposing the lease only invalidates it.</summary>
    Borrowed = 0,

    /// <summary>The lease owns the memory and releases it on dispose.</summary>
    Owned = 1,
}

/// <summary>What a holder may do with the memory.</summary>
public enum PixelAccess : byte
{
    /// <summary>Read only.</summary>
    Read = 0,

    /// <summary>Read and write.</summary>
    Write = 1,
}

/// <summary>
/// Where the memory lives, from the processor's point of view.
/// <para>
/// Only <see cref="Cpu"/> exists today: every surface this library accepts is addressable by ordinary loads and
/// stores. The enum is the seam for the case the contract must still refuse rather than approximate — a
/// hardware-decoded frame whose bytes are not CPU-addressable has no representation here, so
/// <see cref="PixelSurface.Create"/> rejects any other kind instead of copying something it cannot read.
/// </para>
/// </summary>
public enum PixelMemoryKind : byte
{
    /// <summary>Ordinary addressable memory: managed arrays, pinned buffers, native CPU allocations.</summary>
    Cpu = 0,
}

/// <summary>
/// The lifetime of one block of pixel memory, shared by every plane that addresses it.
/// <para>
/// A lease is the only thing that decides when memory goes away. Borrowed leases never release the caller's
/// memory; owned leases release their <see cref="IMemoryOwner{T}"/> exactly once. Once disposed, every read or
/// write through the lease throws instead of touching memory that may have been reused, which is the failure
/// mode a bare <c>Span</c> cannot prevent.
/// </para>
/// <para>
/// There is deliberately no reference counting: one surface holds one lease, and planes are views that live
/// only as long as that surface. Sharing is expressed by sharing the surface, not by counting plane holders.
/// </para>
/// </summary>
public sealed class PixelLease : IDisposable, IAsyncDisposable
{
    private readonly ReadOnlyMemory<byte> _memory;
    private readonly Memory<byte>? _writable;
    private readonly IMemoryOwner<byte>? _owner;
    private readonly object? _keepAlive;
    private int _disposed;

    private PixelLease(
        ReadOnlyMemory<byte> memory, Memory<byte>? writable, IMemoryOwner<byte>? owner,
        object? keepAlive, PixelOwnership ownership, PixelAccess access, PixelMemoryKind kind)
    {
        _memory = memory;
        _writable = writable;
        _owner = owner;
        _keepAlive = keepAlive;
        Ownership = ownership;
        Access = access;
        Kind = kind;
    }

    /// <summary>Borrows read-only memory. Disposing the lease does not release it.</summary>
    /// <param name="memory">The block every plane will address.</param>
    /// <param name="keepAlive">An object whose lifetime must cover the lease: a pinned array, a native handle's
    /// owner, or a pool that must not be trimmed while the lease is alive.</param>
    public static PixelLease Borrow(ReadOnlyMemory<byte> memory, object? keepAlive = null,
        PixelMemoryKind kind = PixelMemoryKind.Cpu) =>
        new(memory, null, null, keepAlive, PixelOwnership.Borrowed, PixelAccess.Read, kind);

    /// <summary>Borrows writable memory. Disposing the lease does not release it.</summary>
    /// <param name="memory">The block every plane will address.</param>
    /// <param name="keepAlive">An object whose lifetime must cover the lease.</param>
    public static PixelLease Borrow(Memory<byte> memory, object? keepAlive = null,
        PixelMemoryKind kind = PixelMemoryKind.Cpu) =>
        new(memory, memory, null, keepAlive, PixelOwnership.Borrowed, PixelAccess.Write, kind);

    /// <summary>Takes ownership of an <see cref="IMemoryOwner{T}"/>; disposing the lease disposes the owner.</summary>
    /// <param name="owner">The owner to release.</param>
    /// <param name="access">Whether planes may write. Read-only access still disposes the owner.</param>
    /// <exception cref="ArgumentNullException"><paramref name="owner"/> is null.</exception>
    public static PixelLease Own(IMemoryOwner<byte> owner, PixelAccess access = PixelAccess.Write,
        PixelMemoryKind kind = PixelMemoryKind.Cpu)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var memory = owner.Memory;
        return new PixelLease(memory, access == PixelAccess.Write ? memory : null, owner, null,
            PixelOwnership.Owned, access, kind);
    }

    /// <summary>Who releases the memory.</summary>
    public PixelOwnership Ownership { get; }

    /// <summary>What holders may do with it.</summary>
    public PixelAccess Access { get; }

    /// <summary>Where the memory lives. Only <see cref="PixelMemoryKind.Cpu"/> can be wrapped in a surface.</summary>
    public PixelMemoryKind Kind { get; }

    /// <summary>Bytes this lease covers. Valid after disposal, for diagnostics.</summary>
    public long Length => _memory.Length;

    /// <summary>False once disposed. Every access through a disposed lease throws.</summary>
    public bool IsValid => Volatile.Read(ref _disposed) == 0;

    /// <summary>The bytes, as read-only memory.</summary>
    /// <exception cref="ObjectDisposedException">The lease has been disposed.</exception>
    public ReadOnlyMemory<byte> Memory
    {
        get
        {
            GC.KeepAlive(_keepAlive);
            ThrowIfDisposed();
            return _memory;
        }
    }

    /// <summary>The bytes, writable.</summary>
    /// <exception cref="ObjectDisposedException">The lease has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The lease was created read-only.</exception>
    public Memory<byte> WritableMemory
    {
        get
        {
            GC.KeepAlive(_keepAlive);
            ThrowIfDisposed();
            return _writable ?? throw new InvalidOperationException(
                "This lease is read-only; a writable view was not granted when it was created.");
        }
    }

    private void ThrowIfDisposed()
    {
        if (!IsValid)
            throw new ObjectDisposedException(nameof(PixelLease),
                "The lease is disposed; the memory behind it may already belong to someone else.");
    }

    /// <summary>Invalidates the lease and, when owned, releases the memory. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _owner?.Dispose();
    }

    /// <summary>The asynchronous counterpart of <see cref="Dispose"/>, for <c>await using</c>. Releasing a
    /// lease is synchronous, so it completes immediately; the point is that an async caller can express the
    /// same single-owner lifetime without mixing a blocking dispose into its flow.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Ownership}/{Access} {Length} B{(IsValid ? string.Empty : " (disposed)")}";
}
