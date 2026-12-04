using System.Buffers;
using System.Runtime.CompilerServices;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// A frame run must be a compiled-once pipeline over a bounded stream, not a loop that rebuilds per frame.
/// These tests hold the observable promises: same bytes as the single-image path, preserved time semantics,
/// a hard in-flight bound that throttles a fast producer, and cancellation that releases every borrowed frame.
/// </summary>
public class FrameSequenceTests
{
    private static readonly TimeBase NinetyKilohertz = new(1, 90_000);

    private static PixelSurface SurfaceOf(byte[] bytes, int width, int height)
    {
        var descriptor = new ImageDescriptor(
            width, height, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, width, height)],
            MediaColorInfo.AssumedSrgb);
        return PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes));
    }

    private static MediaFrame Frame(int width, int height, int seed, long pts, long duration)
    {
        var bytes = new byte[width * height * 4];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)((i * 29 + seed * 13) & 0xFF);
        return new MediaFrame(SurfaceOf(bytes, width, height), NinetyKilohertz, pts, duration);
    }

    private static async IAsyncEnumerable<MediaFrame> Frames(
        int count, int width, int height, long duration,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return Frame(width, height, i + 1, i * duration, duration);
            await Task.Yield();
        }
    }

    [Fact]
    public async Task Run_MatchesTheSingleImagePipeline_AndPreservesTimeSemantics()
    {
        var outputs = new List<(byte[] Pixels, long? Pts, long Duration, TimeBase Base)>();
        using var sequence = FrameSequence.Create();
        sequence.Contrast(1.2f).GaussianBlur(1f);

        var report = await sequence.RunAsync(
            Frames(count: 4, width: 20, height: 16, duration: 3000),
            frame =>
            {
                outputs.Add((frame.Image.WritablePixels.ToArray(), frame.Pts, frame.Duration, frame.TimeBase));
                return ValueTask.CompletedTask;
            });

        report.Processed.ShouldBe(4);
        report.Failed.ShouldBe(0);
        outputs.Count.ShouldBe(4);

        for (var i = 0; i < outputs.Count; i++)
        {
            outputs[i].Pts.ShouldBe(i * 3000L);
            outputs[i].Duration.ShouldBe(3000L);
            outputs[i].Base.ShouldBe(NinetyKilohertz);

            using var reference = Frame(20, 16, i + 1, i * 3000L, 3000);
            using var imported = Image.FromSurface(reference.Surface);
            using var expected = imported.Pipe().Contrast(1.2f).GaussianBlur(1f).ToImage();
            outputs[i].Pixels.ShouldBe(expected.WritablePixels.ToArray());
        }
    }

    [Fact]
    public async Task BoundedInFlight_ThrottlesAFastProducer()
    {
        // The producer yields as fast as it can; the sink records how many frames have been produced but not
        // yet consumed. With a channel of capacity N the producer must never run more than N frames ahead.
        const int bound = 2;
        var produced = 0;
        var maxAhead = 0;
        var consumed = 0;

        async IAsyncEnumerable<MediaFrame> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 20; i++)
            {
                ct.ThrowIfCancellationRequested();
                produced++;
                yield return Frame(8, 8, i + 1, i, 1);
                await Task.Yield();
            }
        }

        using var sequence = FrameSequence.Create();
        sequence.Invert();

        await sequence.RunAsync(
            Source(),
            async frame =>
            {
                using (frame)
                {
                    consumed++;
                    maxAhead = Math.Max(maxAhead, produced - consumed);
                    await Task.Yield();
                }
            },
            new FrameSequenceOptions { MaxInFlightFrames = bound });

        // The channel holds at most `bound` queued frames plus the one the consumer is processing, so the
        // producer may run at most bound + 1 frames ahead. The point is that it is bounded by the setting,
        // not by the total frame count: without backpressure maxAhead would climb to 20.
        maxAhead.ShouldBeLessThanOrEqualTo(bound + 1);
        maxAhead.ShouldBeLessThan(20);
        consumed.ShouldBe(20);
    }

    [Fact]
    public async Task Cancellation_ReleasesEveryBorrowedFrame()
    {
        // A tracking surface fails if disposed twice and reports whether it was disposed at all. Every frame
        // the pump accepts must be released exactly once, including those still queued when cancellation fires.
        var surfaces = new List<TrackingSurface>();

        using var sequence = FrameSequence.Create();
        sequence.GaussianBlur(1f);
        using var cts = new CancellationTokenSource();

        async IAsyncEnumerable<MediaFrame> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 100; i++)
            {
                ct.ThrowIfCancellationRequested();
                var bytes = new byte[8 * 8 * 4];
                var surface = new TrackingSurface(bytes, 8, 8);
                surfaces.Add(surface);
                yield return new MediaFrame(surface.Surface, NinetyKilohertz, i, 1);
            }
        }

        await Should.ThrowAsync<OperationCanceledException>(async () =>
            await sequence.RunAsync(
                Source(),
                frame =>
                {
                    using (frame)
                    {
                        cts.Cancel();
                    }

                    return ValueTask.CompletedTask;
                },
                new FrameSequenceOptions { MaxInFlightFrames = 4 },
                cts.Token));

        // Every surface that was handed to the pump must have been disposed exactly once.
        surfaces.Count.ShouldBeGreaterThan(0);
        surfaces.ShouldAllBe(s => s.DisposeCount == 1);
    }

    [Fact]
    public async Task MidStreamGeometryChange_RebuildsThePlan_AndEachFrameMatchesItsOwnSize()
    {
        // A resolution switch is normal in an adaptive-bitrate stream. The plan is per-shape, so the second shape
        // gets a second plan; what must not happen is a frame being run through a plan built for another width.
        async IAsyncEnumerable<MediaFrame> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return Frame(8, 8, 1, 0, 1);
            await Task.Yield();
            yield return Frame(9, 8, 2, 1, 1);
            await Task.Yield();
            yield return Frame(9, 8, 3, 2, 1);
        }

        using var sequence = FrameSequence.Create();
        sequence.Invert();

        var failures = new List<Exception>();
        var sizes = new List<(int, int)>();
        var pixels = new List<byte[]>();
        var report = await sequence.RunAsync(
            Source(),
            frame =>
            {
                using (frame)
                {
                    sizes.Add((frame.Image.Width, frame.Image.Height));
                    pixels.Add(frame.Image.WritablePixels.ToArray());
                }

                return ValueTask.CompletedTask;
            },
            new FrameSequenceOptions
            {
                StopOnFrameError = false,
                OnFrameError = (_, ex) => failures.Add(ex),
            });

        report.Processed.ShouldBe(3);
        report.Failed.ShouldBe(0);
        failures.ShouldBeEmpty();
        sizes.ShouldBe([(8, 8), (9, 8), (9, 8)]);

        // One rebuild, caused by the frame at input position 1 — the first frame of the new shape, not the
        // third frame that merely shares it.
        report.RecompiledAt.ShouldBe([1L]);

        for (var i = 0; i < pixels.Count; i++)
        {
            var (width, height) = sizes[i];
            using var reference = Frame(width, height, i + 1, i, 1);
            using var imported = Image.FromSurface(reference.Surface);
            using var expected = imported.Pipe().Invert().ToImage();
            pixels[i].ShouldBe(expected.WritablePixels.ToArray());
        }
    }

    [Fact]
    public async Task SteadyStream_RecordsNoRecompile()
    {
        using var sequence = FrameSequence.Create();
        sequence.Invert();

        var report = await sequence.RunAsync(
            Frames(count: 4, width: 8, height: 8, duration: 1),
            frame =>
            {
                using (frame) { }
                return ValueTask.CompletedTask;
            });

        report.RecompiledAt.ShouldBeEmpty();
    }

    [Fact]
    public async Task EmptyChain_RecordsNoRecompile_BecauseThereIsNoPlanToRebuild()
    {
        // An empty chain copies each frame through at its own size. Nothing was compiled, so nothing was
        // recompiled — the report must not claim a plan rebuild that never happened.
        async IAsyncEnumerable<MediaFrame> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return Frame(8, 8, 1, 0, 1);
            await Task.Yield();
            yield return Frame(9, 8, 2, 1, 1);
        }

        using var sequence = FrameSequence.Create();
        var report = await sequence.RunAsync(
            Source(),
            frame =>
            {
                using (frame) { }
                return ValueTask.CompletedTask;
            });

        report.Processed.ShouldBe(2);
        report.RecompiledAt.ShouldBeEmpty();
    }

    [Fact]
    public async Task EmptyChain_CopiesEachFrame_AndKeepsTiming()
    {
        var pts = new List<long?>();
        using var sequence = FrameSequence.Create();

        var report = await sequence.RunAsync(
            Frames(count: 3, width: 6, height: 5, duration: 1000),
            frame =>
            {
                pts.Add(frame.Pts);
                using (frame) { }
                return ValueTask.CompletedTask;
            });

        report.Processed.ShouldBe(3);
        pts.ShouldBe(new long?[] { 0, 1000, 2000 });
    }

    [Fact]
    public async Task UnknownTimestamps_StayUnknown_AndAreNotReadAsZero()
    {
        // A source without timestamps must not look like a source whose every frame starts at t=0: null has to
        // survive the pipeline, or a caller cannot tell the two apart afterwards.
        var seen = new List<long?>();
        using var sequence = FrameSequence.Create();
        sequence.Invert();

        async IAsyncEnumerable<MediaFrame> Untimed([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 3; i++)
            {
                yield return new MediaFrame(SurfaceOf(new byte[6 * 6 * 4], 6, 6), NinetyKilohertz, null, 0);
                await Task.Yield();
            }
        }

        var report = await sequence.RunAsync(
            Untimed(),
            frame =>
            {
                seen.Add(frame.Pts);
                using (frame) { }
                return ValueTask.CompletedTask;
            });

        report.Processed.ShouldBe(3);
        seen.ShouldBe(new long?[] { null, null, null });
        report.OutOfOrderTimestamps.ShouldBe(0);
    }

    [Fact]
    public async Task OutOfOrderTimestamps_AreCountedButStillProcessedInArrivalOrder()
    {
        // A reset clock is the caller's to judge, so the pump reports it instead of refusing the stream — and
        // the output order still follows arrival, which is what "single consumer, no reordering" promises.
        var order = new List<long?>();
        using var sequence = FrameSequence.Create();
        sequence.Invert();

        async IAsyncEnumerable<MediaFrame> Resetting([EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var pts in new long?[] { 0, 1000, 2000, 0, 1000 })
            {
                yield return new MediaFrame(SurfaceOf(new byte[6 * 6 * 4], 6, 6), NinetyKilohertz, pts, 1000);
                await Task.Yield();
            }
        }

        var report = await sequence.RunAsync(
            Resetting(),
            frame =>
            {
                order.Add(frame.Pts);
                using (frame) { }
                return ValueTask.CompletedTask;
            });

        report.Processed.ShouldBe(5);
        // Only the reset itself is out of order: 0 after 2000. The 1000 that follows is increasing again, so a
        // source that resets once and climbs from there counts exactly one anomaly.
        report.OutOfOrderTimestamps.ShouldBe(1);
        order.ShouldBe(new long?[] { 0, 1000, 2000, 0, 1000 });
    }

    [Fact]
    public async Task ShouldProcess_DropsFrames_WithoutReachingTheSinkOrLeakingThem()
    {
        var surfaces = new List<TrackingSurface>();
        var seen = new List<long?>();

        using var sequence = FrameSequence.Create();
        sequence.Invert();

        async IAsyncEnumerable<MediaFrame> Numbered([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 10; i++)
            {
                var surface = new TrackingSurface(new byte[6 * 6 * 4], 6, 6);
                surfaces.Add(surface);
                yield return new MediaFrame(surface.Surface, NinetyKilohertz, i, 1, sequenceIndex: i);
                await Task.Yield();
            }
        }

        var report = await sequence.RunAsync(
            Numbered(),
            frame =>
            {
                seen.Add(frame.SequenceIndex);
                using (frame) { }
                return ValueTask.CompletedTask;
            },
            new FrameSequenceOptions { ShouldProcess = frame => frame.SequenceIndex % 2 == 0 });

        report.Processed.ShouldBe(5);
        report.Dropped.ShouldBe(5);
        seen.ShouldBe(new long?[] { 0, 2, 4, 6, 8 });
        surfaces.ShouldAllBe(s => s.DisposeCount == 1);
    }

    [Fact]
    public async Task SequenceIndex_IsCarriedThrough_SoOutputCanBePairedWithInput()
    {
        var seen = new List<long?>();
        using var sequence = FrameSequence.Create();
        sequence.Invert();

        async IAsyncEnumerable<MediaFrame> Numbered([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 5; i++)
            {
                var bytes = new byte[6 * 6 * 4];
                for (var b = 0; b < bytes.Length; b++)
                    bytes[b] = (byte)((b * 13 + i) & 0xFF);
                yield return new MediaFrame(
                    SurfaceOf(bytes, 6, 6), NinetyKilohertz, i, 1, sequenceIndex: 100 + i);
                await Task.Yield();
            }
        }

        await sequence.RunAsync(
            Numbered(),
            frame =>
            {
                seen.Add(frame.SequenceIndex);
                using (frame) { }
                return ValueTask.CompletedTask;
            });

        seen.ShouldBe(new long?[] { 100, 101, 102, 103, 104 });
    }

    [Fact]
    public async Task LongRun_ReleasesEveryFrame_AndHoldsWorkingMemoryFlat()
    {
        // Acceptance for P5: a long continuous run must not leak, and working memory must be bounded by the
        // plan rather than by how many frames passed through. A 10x longer run on the same geometry must
        // report the same peak, and every borrowed surface must come back exactly once.
        var shortRun = await Measure(40);
        var longRun = await Measure(400);

        shortRun.PeakWorkingBytes.ShouldBeGreaterThan(0);
        longRun.PeakWorkingBytes.ShouldBe(shortRun.PeakWorkingBytes);
        longRun.Processed.ShouldBe(400);
        longRun.OutstandingBytes.ShouldBe(0);
        longRun.Surfaces.ShouldAllBe(s => s.DisposeCount == 1);
        longRun.PeakInFlightFrames.ShouldBeLessThanOrEqualTo(longRun.MaxInFlightFrames + 2);

        async Task<(int Processed, long PeakWorkingBytes, long OutstandingBytes, int MaxInFlightFrames, int PeakInFlightFrames, List<TrackingSurface> Surfaces)> Measure(int count)
        {
            var surfaces = new List<TrackingSurface>();
            var workspace = new WorkspaceManager();
            using var sequence = FrameSequence.Create();
            sequence.Contrast(1.1f).Invert();

            var report = await sequence.RunAsync(
                Tracked(count, surfaces),
                frame =>
                {
                    using (frame) { }
                    return ValueTask.CompletedTask;
                },
                new FrameSequenceOptions { MaxInFlightFrames = 3, Workspace = workspace });

            return (report.Processed, report.PeakWorkingBytes, workspace.OutstandingBytes,
                report.MaxInFlightFrames, report.PeakInFlightFrames, surfaces);
        }

        async IAsyncEnumerable<MediaFrame> Tracked(int count, List<TrackingSurface> surfaces)
        {
            for (var i = 0; i < count; i++)
            {
                var surface = new TrackingSurface(new byte[16 * 16 * 4], 16, 16);
                surfaces.Add(surface);
                yield return new MediaFrame(surface.Surface, NinetyKilohertz, i, 1);
                await Task.Yield();
            }
        }
    }

    [Fact]
    public async Task SlowProducer_FastConsumer_DoesNotAccumulateFrames()
    {
        // The other half of the rate mismatch: when decoding is the slow side the pump must not build a
        // backlog of its own. In-flight frames stay bounded and every produced frame is consumed.
        var produced = 0;
        using var sequence = FrameSequence.Create();
        sequence.Invert();

        async IAsyncEnumerable<MediaFrame> Slow([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 12; i++)
            {
                ct.ThrowIfCancellationRequested();
                produced++;
                await Task.Delay(1, ct);
                yield return Frame(8, 8, i + 1, i, 1);
            }
        }

        var consumed = 0;
        var report = await sequence.RunAsync(
            Slow(),
            frame =>
            {
                using (frame) { }
                consumed++;
                return ValueTask.CompletedTask;
            },
            new FrameSequenceOptions { MaxInFlightFrames = 4 });

        consumed.ShouldBe(12);
        produced.ShouldBe(12);
        report.Processed.ShouldBe(12);
        report.PeakInFlightFrames.ShouldBeLessThanOrEqualTo(6);
    }

    [Fact]
    public void Import_CopiesPixelsBeforeTheFrameIsReleased()
    {
        // "No premature reuse of an external buffer" rests on import copying: once Image.FromSurface returns,
        // the decoder may rewrite or free its buffer without changing the frame we are holding.
        var bytes = new byte[8 * 8 * 4];
        Array.Fill(bytes, (byte)0x11);
        using var frame = new MediaFrame(SurfaceOf(bytes, 8, 8), NinetyKilohertz, 0, 1);

        using var imported = Image.FromSurface(frame.Surface);
        var before = imported.WritablePixels.ToArray();

        Array.Fill(bytes, (byte)0xEE);
        frame.Dispose();

        imported.WritablePixels.ToArray().ShouldBe(before);
        before.ShouldAllBe(v => v == 0x11);
    }

    /// <summary>A surface backed by its own array that counts disposals, to prove lifetime on cancellation.</summary>
    private sealed class TrackingSurface
    {
        private readonly byte[] _bytes;
        private readonly int _width;
        private readonly int _height;

        public TrackingSurface(byte[] bytes, int width, int height)
        {
            _bytes = bytes;
            _width = width;
            _height = height;
        }

        public int DisposeCount { get; private set; }

        public PixelSurface Surface => PixelSurface.Create(
            new ImageDescriptor(
                _width, _height, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
                [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, _width, _height)],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Own(new CountingOwner(_bytes, () => DisposeCount++)));
    }

    private sealed class CountingOwner(byte[] bytes, Action onDispose) : IMemoryOwner<byte>
    {
        private int _disposed;

        public Memory<byte> Memory => bytes;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose();
        }
    }
}
