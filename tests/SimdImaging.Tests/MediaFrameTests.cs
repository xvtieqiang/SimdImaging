using System.Buffers;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// The frame time contract: a ratio time base, not a double, so a whole sequence can be addressed in integer
/// ticks without drift; and a frame whose surface is released exactly once.
/// </summary>
public class MediaFrameTests
{
    private static PixelSurface Surface(byte[] bytes, int width, int height) =>
        PixelSurface.Create(
            new ImageDescriptor(
                width, height, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
                [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, width, height)],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Borrow((Memory<byte>)bytes));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-1, 90000)]
    [InlineData(1, 0)]
    [InlineData(1, -30)]
    public void TimeBase_RejectsNonPositiveComponents(int numerator, int denominator) =>
        Should.Throw<ArgumentOutOfRangeException>(() => new TimeBase(numerator, denominator));

    [Theory]
    [InlineData(1, 90000)]
    [InlineData(1001, 30000)]
    [InlineData(1, 30)]
    public void TimeBase_RoundTripsWholeTicks(int numerator, int denominator)
    {
        var timeBase = new TimeBase(numerator, denominator);
        for (var ticks = 0L; ticks < 10_000; ticks += 997)
        {
            var seconds = timeBase.ToSeconds(ticks);
            timeBase.FromSeconds(seconds).ShouldBe(ticks, $"tick {ticks} did not survive a round trip");
        }
    }

    [Fact]
    public void TimeBase_NtscKeepsExactFrameTicks_WithoutAccumulatedDrift()
    {
        // 29.97 fps at a 1/30000 s clock: frame n starts at n * 1001 ticks. Because PTS and duration are
        // integers, a whole sequence is exact — converting each timestamp to seconds and back must return the
        // same tick, which a per-frame floating-point duration would not guarantee.
        var timeBase = new TimeBase(1, 30000);
        for (var frame = 0; frame < 300; frame++)
        {
            var ticks = frame * 1001L;
            timeBase.FromSeconds(timeBase.ToSeconds(ticks)).ShouldBe(ticks);
        }

        timeBase.ToSeconds(30 * 1001L).ShouldBe(1.001, 1e-12);
    }

    [Fact]
    public void Frame_RejectsNegativeDuration()
    {
        var bytes = new byte[4 * 4 * 4];
        using var surface = Surface(bytes, 4, 4);
        Should.Throw<ArgumentOutOfRangeException>(() => new MediaFrame(surface, TimeBase.Seconds, 0, -1));
    }

    [Fact]
    public void Frame_SequenceIndexIsOptional_AndRejectsNegative()
    {
        // A source that numbers its frames says so; a source that does not leaves it null. The distinction is
        // what lets a caller pair output with input without inventing an index of its own.
        var bytes = new byte[4 * 4 * 4];
        using var surface = Surface(bytes, 4, 4);
        using var unnumbered = new MediaFrame(surface, TimeBase.Seconds, 0, 1);
        unnumbered.SequenceIndex.ShouldBeNull();

        using var numbered = new MediaFrame(surface, TimeBase.Seconds, 0, 1, sequenceIndex: 7);
        numbered.SequenceIndex.ShouldBe(7L);

        Should.Throw<ArgumentOutOfRangeException>(() =>
            new MediaFrame(surface, TimeBase.Seconds, 0, 1, sequenceIndex: -1));
    }

    [Fact]
    public void Frame_DisposeIsIdempotent_AndReleasesTheSurfaceOnce()
    {
        var owner = new CountingOwner(new byte[4 * 4 * 4]);
        var surface = PixelSurface.Create(
            new ImageDescriptor(
                4, 4, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
                [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 4, 4)],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Own(owner));

        var frame = new MediaFrame(surface, TimeBase.Seconds, 0, 1);
        frame.Dispose();
        frame.Dispose();
        surface.Dispose();

        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task Frame_DisposeAsync_ReleasesTheSurface()
    {
        var owner = new CountingOwner(new byte[4 * 4 * 4]);
        var surface = PixelSurface.Create(
            new ImageDescriptor(
                4, 4, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
                [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 4, 4)],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Own(owner));

        var frame = new MediaFrame(surface, TimeBase.Seconds, 0, 1);
        await frame.DisposeAsync();
        surface.Dispose();

        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void Frame_ReportsSecondsFromItsOwnClock()
    {
        var bytes = new byte[2 * 2 * 4];
        using var surface = Surface(bytes, 2, 2);
        using var frame = new MediaFrame(surface, new TimeBase(1, 90_000), pts: 135_000, duration: 3_003);

        frame.PresentationSeconds!.Value.ShouldBe(1.5, 1e-12);
        frame.DurationSeconds.ShouldBe(3_003 / 90_000.0, 1e-12);
    }

    [Fact]
    public void Frame_WithoutATimestamp_ReportsNoPresentationSeconds()
    {
        var bytes = new byte[2 * 2 * 4];
        using var surface = Surface(bytes, 2, 2);
        using var frame = new MediaFrame(surface, new TimeBase(1, 90_000), pts: null, duration: 3_003);

        frame.PresentationSeconds.ShouldBeNull();
        frame.DurationSeconds.ShouldBe(3_003 / 90_000.0, 1e-12);
    }

    private sealed class CountingOwner(byte[] bytes) : IMemoryOwner<byte>
    {
        private int _disposed;

        public int DisposeCount { get; private set; }

        public Memory<byte> Memory => bytes;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                DisposeCount++;
        }
    }
}
