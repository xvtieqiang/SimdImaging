using System.Buffers;

namespace SimdImaging.Abstractions;

/// <summary>
/// Where pixel storage comes from. Every buffer a stage allocates goes through one of these, so a pipeline
/// can run at zero steady-state allocation and a test can assert it.
/// <para>
/// Rent returns an owner: disposing the owner returns the memory. There is deliberately no separate
/// <c>Return</c> — one owner, one release, so a buffer cannot be returned twice.
/// </para>
/// <para>
/// <b><see cref="Rent"/> must be thread-safe.</b> A fused segment rents its band windows from inside the band
/// workers, so one <c>Execute</c> on a 16-core machine makes up to sixteen concurrent calls; a pool that keeps a
/// plain list of free blocks corrupts it on the first fused chain. <see cref="ArrayPixelPool"/> locks its
/// retained large-buffer buckets for exactly this reason.
/// </para>
/// <para>
/// Contents are undefined and the engine never assumes otherwise: a kernel that leaves part of its destination
/// rectangle unwritten exposes the previous tenant's pixels (see <see cref="WorkingBuffer.Rent"/>).
/// </para>
/// </summary>
public interface IPixelPool
{
    /// <summary>Rents at least <paramref name="length"/> bytes. Contents are undefined.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    IMemoryOwner<byte> Rent(int length);

    /// <summary>A human-readable name, for diagnostics.</summary>
    string Name => GetType().Name;
}

/// <summary>
/// The default pool. Small buffers come from <see cref="ArrayPool{T}.Shared"/>, which buckets to powers of
/// two; buffers above <see cref="ExactThreshold"/> come from a 1 MiB-granularity pool instead.
/// <para>
/// <b>Why the split.</b> <see cref="ArrayPool{T}.Shared"/> rounds every request up to the next power of two
/// <i>and</i> retains what it rounds, without ever shrinking. For pixel work that is the worst possible
/// shape: a 4K Rgba8 frame is 33 MiB, which lands in the 64 MiB bucket — one live frame costs two. Measured
/// on a six-step 4K chain, the shared pool held 462 MiB of managed heap where the plan itself needs two
/// frames (66 MiB). Above 4 MiB the rounding waste exceeds the allocation saving, so those requests are
/// served from buckets sized to whole mebibytes and capped at <see cref="MaxPerSize"/> retained arrays per
/// size, with a shared byte limit across all sizes (see <see cref="SetRetainedBytesLimit"/>).
/// </para>
/// <para>Below the threshold the per-request waste is at most a few hundred KiB and the shared pool's
/// cross-process reuse is worth more than exact sizing.</para>
/// </summary>
public sealed class ArrayPixelPool : IPixelPool
{
    /// <summary>The process-wide instance.</summary>
    public static ArrayPixelPool Shared { get; } = new();

    /// <summary>Requests above this many bytes bypass the power-of-two pool.</summary>
    public const int ExactThreshold = 4 * 1024 * 1024;

    /// <summary>Retained arrays per exact size; two covers a ping-pong pair.</summary>
    public const int MaxPerSize = 2;

    private const int GranuleShift = 20; // 1 MiB

    private readonly ArrayPool<byte> _pool;
    /// <summary>Total idle large-buffer budget. Two rounded 8K Rgba8 frames fit within it.</summary>
    public const long DefaultRetainedBytes = 256L << 20;

    private readonly object _gate = new();
    private readonly Dictionary<int, Bucket> _exact = new();
    private readonly LinkedList<int> _lru = new();
    private long _retainedBytes;
    private long _retainedBytesLimit = DefaultRetainedBytes;

    private sealed class Bucket(LinkedListNode<int> node)
    {
        internal readonly LinkedListNode<int> Node = node;
        internal readonly Stack<byte[]> Buffers = new();
    }

    /// <summary>Idle large-buffer bytes retained across all size buckets. Small buffers belong to ArrayPool.</summary>
    public long RetainedBytes { get { lock (_gate) return _retainedBytes; } }

    /// <summary>Maximum idle large-buffer bytes, independent of the sizes callers request.</summary>
    public long RetainedBytesLimit { get { lock (_gate) return _retainedBytesLimit; } }

    /// <summary>Changes the large-buffer retention budget and evicts oldest buckets until it fits. Live buffers
    /// remain valid; a buffer larger than the limit is served normally and dropped on return.</summary>
    public void SetRetainedBytesLimit(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            _retainedBytesLimit = bytes;
            EvictToFit(0);
        }
    }

    /// <summary>Creates a pool over <paramref name="pool"/>, or <see cref="ArrayPool{T}.Shared"/> when null.</summary>
    public ArrayPixelPool(ArrayPool<byte>? pool = null) => _pool = pool ?? ArrayPool<byte>.Shared;

    /// <inheritdoc />
    public IMemoryOwner<byte> Rent(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(length), "The buffer exceeds the maximum array length.");

        if (length <= ExactThreshold)
            return new Owner(_pool, _pool.Rent(length));

        var capacity = (int)Math.Min(Array.MaxLength,
            ((long)length + (1 << GranuleShift) - 1) >> GranuleShift << GranuleShift);
        byte[]? reused = null;
        lock (_gate)
        {
            if (_exact.TryGetValue(capacity, out var bucket))
            {
                reused = bucket.Buffers.Pop();
                _retainedBytes -= reused.Length;
                _lru.Remove(bucket.Node);
                if (bucket.Buffers.Count == 0)
                    _exact.Remove(capacity);
                else
                    _lru.AddFirst(bucket.Node);
            }
        }
        return new ExactOwner(this, reused ?? GC.AllocateUninitializedArray<byte>(capacity));
    }

    /// <summary>Drops every retained large buffer; the next rent allocates again.</summary>
    public void Trim()
    {
        lock (_gate)
        {
            _exact.Clear();
            _lru.Clear();
            _retainedBytes = 0;
        }
    }

    private void ReturnExact(byte[] array)
    {
        lock (_gate)
        {
            if (array.Length > _retainedBytesLimit)
                return;
            if (_exact.TryGetValue(array.Length, out var existing) && existing.Buffers.Count >= MaxPerSize)
                return;
            EvictToFit(array.Length);
            if (!_exact.TryGetValue(array.Length, out var bucket))
            {
                bucket = new Bucket(_lru.AddFirst(array.Length));
                _exact.Add(array.Length, bucket);
            }
            else
            {
                _lru.Remove(bucket.Node);
                _lru.AddFirst(bucket.Node);
            }
            bucket.Buffers.Push(array);
            _retainedBytes += array.Length;
        }
    }

    private void EvictToFit(long incoming)
    {
        while (_retainedBytes > _retainedBytesLimit - incoming && _lru.Last is { } node)
        {
            var bucket = _exact[node.Value];
            _retainedBytes -= bucket.Buffers.Pop().Length;
            if (bucket.Buffers.Count == 0)
            {
                _exact.Remove(node.Value);
                _lru.Remove(node);
            }
        }
    }

    private sealed class Owner : IMemoryOwner<byte>
    {
        private readonly ArrayPool<byte> _pool;
        private byte[]? _array;

        public Owner(ArrayPool<byte> pool, byte[] array)
        {
            _pool = pool;
            _array = array;
        }

        public Memory<byte> Memory => Volatile.Read(ref _array) is { } array
            ? array
            : throw new ObjectDisposedException(nameof(ArrayPixelPool));

        public void Dispose()
        {
            var array = Interlocked.Exchange(ref _array, null);
            if (array is not null)
                _pool.Return(array);
        }
    }

    private sealed class ExactOwner : IMemoryOwner<byte>
    {
        private readonly ArrayPixelPool _pool;
        private byte[]? _array;

        public ExactOwner(ArrayPixelPool pool, byte[] array)
        {
            _pool = pool;
            _array = array;
        }

        public Memory<byte> Memory => Volatile.Read(ref _array) is { } array
            ? array
            : throw new ObjectDisposedException(nameof(ArrayPixelPool));

        public void Dispose()
        {
            var array = Interlocked.Exchange(ref _array, null);
            if (array is not null)
                _pool.ReturnExact(array);
        }
    }
}
