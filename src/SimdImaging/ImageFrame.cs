using SimdImaging.Abstractions;

namespace SimdImaging;

/// <summary>One frame of an <see cref="Image"/>: its pixels and, for animations, how long it is shown.
/// <para>
/// A frame holds either a working buffer or, when the image was loaded with
/// <see cref="ImageRepresentation.Native"/>, the surface the decoder produced. Reading
/// <see cref="Pixels"/> converts a native surface once and keeps the result; the native lease is released at
/// that point, so the image never holds both.
/// </para>
/// </summary>
public sealed class ImageFrame : IDisposable
{
    private readonly object _gate = new();
    private readonly WorkingFormat _target;
    private readonly ConversionPolicy _policy;
    private readonly IPixelPool? _pool;
    private WorkingBuffer? _pixels;
    private PixelSurface? _surface;
    private Action<ConversionReport>? _converted;
    private int _disposed;

    internal ImageFrame(WorkingBuffer pixels, TimeSpan? duration)
    {
        _pixels = pixels;
        _target = pixels.Format;
        Duration = duration;
    }

    /// <summary>A frame that starts native. <paramref name="target"/> is what the first read converts into.</summary>
    internal ImageFrame(PixelSurface surface, WorkingFormat target, ConversionPolicy policy, IPixelPool? pool,
        TimeSpan? duration)
    {
        _surface = surface;
        _target = target;
        _policy = policy;
        _pool = pool;
        Duration = duration;
    }

    /// <summary>The frame's pixels, in the image's working format. Disposing the frame releases them.
    /// <para>A native frame converts on the first read and reports what that cost through the owning image's
    /// <see cref="Image.Conversion"/>; afterwards the frame is a working frame.</para>
    /// </summary>
    public WorkingBuffer Pixels
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var pixels = Volatile.Read(ref _pixels);
            if (pixels is not null)
                return pixels;

            lock (_gate)
            {
                if (_pixels is null)
                {
                    var surface = _surface ?? throw new ObjectDisposedException(nameof(ImageFrame));
                    try
                    {
                        _pixels = ImageImporter.ToBuffer(surface, _target, _pool, _policy, out var report);
                        _converted?.Invoke(report);
                    }
                    finally
                    {
                        // The lease is released either way: a failed conversion has no pixels to keep, and a
                        // successful one has its own buffer.
                        surface.Dispose();
                        _surface = null;
                    }
                }

                return _pixels;
            }
        }
    }

    /// <summary>The decoder's layout, or null once the frame has been converted (or was never native).</summary>
    public PixelSurface? Surface => _surface;

    /// <summary>
    /// This frame's representation: <see cref="ImageRepresentation.Native"/> while it holds the decoder's
    /// surface, <see cref="ImageRepresentation.Working"/> once that surface has been read or when the frame was
    /// created in memory. The native lease is released at the first read, so a frame is never both.
    /// <para>
    /// Representation is a per-frame fact, which is why it lives here and not on <see cref="Image"/>: the image's
    /// property reports frame 0 because a compiled plan is planned for one frame's descriptor.
    /// </para>
    /// </summary>
    public ImageRepresentation Representation =>
        _surface is not null ? ImageRepresentation.Native : ImageRepresentation.Working;

    /// <summary>How an animation shows this frame; null for a still image.</summary>
    public TimeSpan? Duration { get; }

    /// <summary>Where the conversion report goes. The owning image sets it; a detached frame has none.</summary>
    internal Action<ConversionReport>? Converted
    {
        get => _converted;
        set => _converted = value;
    }

    /// <summary>Releases the pixel buffer, or the native lease if the frame was never converted.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _pixels?.Dispose();
        _surface?.Dispose();
        _pixels = null;
        _surface = null;
    }

    /// <summary>An independent copy in the same representation: a native frame copies its surface, a working
    /// frame copies its buffer. Copying must not convert the source, which is why this does not go through
    /// <see cref="Pixels"/>.</summary>
    internal ImageFrame CloneNative(IPixelPool? pool) =>
        _surface is { } surface
            ? new ImageFrame(ImageImporter.CopySurface(surface, pool), _target, _policy, pool, Duration)
            : new ImageFrame(Pixels.Clone(pool), Duration);

    /// <summary>Binds this frame to a different surface, keeping the format its first read converts into and the
    /// policy that conversion obeys — a crop of a native frame is still a native frame of the same source.</summary>
    internal ImageFrame Rebind(PixelSurface surface, IPixelPool? pool) =>
        new(surface, _target, _policy, pool, Duration);
}
