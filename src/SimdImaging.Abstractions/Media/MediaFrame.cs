namespace SimdImaging.Abstractions;

/// <summary>
/// The time base of a frame sequence: PTS and duration are integer ticks of <c>Numerator / Denominator</c>
/// seconds. A video at 90 kHz has <c>1 / 90000</c>; a 30 fps clip may use <c>1001 / 30000</c> (NTSC) or
/// <c>1 / 30</c>. Keeping the ratio instead of a double is what lets timestamps survive a whole sequence
/// without accumulating rounding drift.
/// </summary>
public readonly record struct TimeBase : IEquatable<TimeBase>
{
    /// <summary>A 1/1 second time base, for callers with a frame rate but no finer clock.</summary>
    public static TimeBase Seconds => new(1, 1);

    /// <summary>Constructs a time base, rejecting a non-positive numerator or denominator.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Either component is not positive.</exception>
    public TimeBase(int numerator, int denominator)
    {
        if (numerator <= 0)
            throw new ArgumentOutOfRangeException(nameof(numerator), numerator, "A time-base numerator must be positive.");
        if (denominator <= 0)
            throw new ArgumentOutOfRangeException(nameof(denominator), denominator, "A time-base denominator must be positive.");
        Numerator = numerator;
        Denominator = denominator;
    }

    /// <summary>Ticks elapsed per second is <see cref="Denominator"/> / <see cref="Numerator"/>.</summary>
    public int Numerator { get; }

    /// <summary>Ticks elapsed per second is <see cref="Denominator"/> / <see cref="Numerator"/>.</summary>
    public int Denominator { get; }

    /// <summary>Converts an integer tick count to seconds.</summary>
    public double ToSeconds(long ticks) => ticks * (double)Numerator / Denominator;

    /// <summary>Converts a duration in seconds to ticks, rounding to nearest.</summary>
    public long FromSeconds(double seconds) =>
        (long)Math.Round(seconds * Denominator / Numerator, MidpointRounding.AwayFromZero);

    /// <summary>Ticks per second as a double.</summary>
    public double TicksPerSecond => (double)Denominator / Numerator;

    public override string ToString() => $"{Numerator}/{Denominator}";
}

/// <summary>
/// One decoded frame borrowed from a source. It owns a <see cref="PixelSurface"/> view over pixels whose
/// lifetime belongs to the decoder, and carries presentation time and duration in a <see cref="TimeBase"/>.
/// </summary>
/// <remarks>
/// <para>
/// Disposing a frame releases its surface lease; for a borrowed surface that means the frame no longer holds
/// the decoder's buffer, but it does not free memory the decoder still owns. The owner handed to
/// <see cref="PixelLease.Borrow(ReadOnlyMemory{byte}, object?, PixelMemoryKind)"/> is what ties the external object's lifetime
/// to the lease while the frame is alive.
/// </para>
/// <para>
/// A frame is single-owner. A pipeline that needs to hold output past the input frame's lifetime must copy the
/// pixels into an owned surface — reusing the borrowed bytes after release is a caller bug, not a silent
/// fallback.
/// </para>
/// <para>
/// <b>Time semantics.</b> <see cref="Pts"/> is presentation order, not arrival order: a sequence may arrive
/// out of order and the caller is responsible for ordering it. Null means the source carries no timestamp,
/// which is different from zero. Nothing here validates monotonicity — a pipeline that cares counts the
/// out-of-order timestamps it saw instead of refusing the stream, because a legitimate source may reset its
/// clock mid-stream and only the caller knows whether that is an error.
/// </para>
/// </remarks>
public sealed class MediaFrame : IDisposable, IAsyncDisposable
{
    private int _disposed;

    /// <summary>Wraps a surface as a frame with explicit presentation time.</summary>
    /// <param name="surface">The pixels; borrowed, and released when the frame is disposed.</param>
    /// <param name="timeBase">The clock <paramref name="pts"/> and <paramref name="duration"/> are expressed in.</param>
    /// <param name="pts">
    /// Presentation timestamp in <paramref name="timeBase"/> ticks, or null when the source does not carry one.
    /// Null is not the same as zero: a source that omits timestamps must not be read as "everything at t=0".
    /// </param>
    /// <param name="duration">How long the frame is shown, in <paramref name="timeBase"/> ticks; 0 means unknown.</param>
    /// <param name="sequenceIndex">
    /// The frame's position in the source sequence, or null when the source does not number its frames. It is
    /// carried through processing so a caller can pair output with input without relying on arrival order.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="surface"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The duration or sequence index is invalid.</exception>
    public MediaFrame(
        PixelSurface surface, TimeBase timeBase, long? pts, long duration, long? sequenceIndex = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (duration < 0)
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "A frame duration cannot be negative.");
        if (sequenceIndex < 0)
            throw new ArgumentOutOfRangeException(
                nameof(sequenceIndex), sequenceIndex, "A frame's sequence index cannot be negative.");

        Surface = surface;
        TimeBase = timeBase;
        Pts = pts;
        Duration = duration;
        SequenceIndex = sequenceIndex;
    }

    /// <summary>The pixels of this frame. Expires when the frame is disposed.</summary>
    public PixelSurface Surface { get; }

    /// <summary>Presentation timestamp in <see cref="TimeBase"/> ticks, or null when the source carries none.</summary>
    public long? Pts { get; }

    /// <summary>How long the frame is shown, in <see cref="TimeBase"/> ticks; 0 means unknown.</summary>
    public long Duration { get; }

    /// <summary>The clock <see cref="Pts"/> and <see cref="Duration"/> are expressed in.</summary>
    public TimeBase TimeBase { get; }

    /// <summary>
    /// The frame's position in the source sequence, or null when the source does not number its frames. It is
    /// passed through processing unchanged, so it identifies the frame even when the pump reorders nothing but
    /// the caller does.
    /// </summary>
    public long? SequenceIndex { get; }

    /// <summary>Presentation time in seconds, or null when the source carries no timestamp.</summary>
    public double? PresentationSeconds => Pts is { } ticks ? TimeBase.ToSeconds(ticks) : null;

    /// <summary>Frame duration in seconds.</summary>
    public double DurationSeconds => TimeBase.ToSeconds(Duration);

    /// <summary>Releases the surface lease. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Surface.Dispose();
    }

    /// <summary>The asynchronous counterpart of <see cref="Dispose"/>.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    internal void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(MediaFrame));
    }
}
