using SimdImaging.Abstractions;
using SimdImaging.Shared;

namespace SimdImaging.Tests;

/// <summary>
/// P5's real-data gate: frames that came out of actual H.264, HEVC and AV1 bitstreams, not synthetic buffers.
/// The fixture is produced by <c>tests/Fixtures/make-video.sh</c> — a CC0 photograph panned (real texture and
/// real inter-frame motion) and a moving gradient (real chroma) — and decoded to raw 4:2:0 by ffmpeg.
/// <para>
/// What this adds over <see cref="FrameSequenceTests"/>: those prove the scheduling contract on buffers whose
/// pixels nobody cares about. These prove the same promises survive a decoder's real output — 4:2:0 chroma,
/// limited range, BT.709, and frames that actually differ from one another. The comparison is still
/// frame-path against still-path, so a decoder update may change the bytes without breaking the claim.
/// </para>
/// <para>
/// Skipped unless <c>SIMDIMAGING_VIDEO_CORPUS</c> names the directory the script wrote, because the clips are
/// generated artifacts and the repo never commits test pixels.
/// </para>
/// </summary>
public class RealVideoFrameTests
{
    private const float Contrast = 1.2f;
    private const float Blur = 1f;

    private static string? CorpusDirectory => Environment.GetEnvironmentVariable("SIMDIMAGING_VIDEO_CORPUS");

    [Fact]
    public async Task FramePath_MatchesTheStillPath_OnDecodedVideoFrames()
    {
        var clips = VideoClipSet.Load(CorpusDirectory);
        if (clips.Count == 0)
        {
            Assert.Skip(VideoClipSet.MissingCorpusHint);
            return;
        }

        foreach (var clip in clips)
        {
            // A clip whose frames are all identical would prove nothing about a video pipeline.
            clip.Yuv.AsSpan(0, clip.FrameBytes)
                .SequenceEqual(clip.Yuv.AsSpan(clip.FrameBytes * (clip.FrameCount / 2), clip.FrameBytes))
                .ShouldBeFalse($"{clip.Id} has no motion; the fixture is a still image");

            var processed = 0;
            long lastPts = -1;
            using var sequence = FrameSequence.Create();
            sequence.Contrast(Contrast).GaussianBlur(Blur);

            var report = await sequence.RunAsync(
                clip.ReadFrames(clip.FrameCount),
                frame =>
                {
                    frame.SequenceIndex.ShouldBe(processed, $"{clip.Id} lost sequence order");
                    frame.Pts.ShouldBe((long)processed, $"{clip.Id} frame {processed} pts");
                    frame.Duration.ShouldBe(1L);
                    frame.TimeBase.ShouldBe(clip.TimeBase);
                    lastPts = frame.Pts!.Value;

                    using var surface = clip.Surface(processed);
                    using var imported = Image.FromSurface(surface, VideoClipSet.ImportOptions);
                    using var expected = imported.Pipe().Contrast(Contrast).GaussianBlur(Blur).ToImage();

                    frame.Image.Width.ShouldBe(expected.Width);
                    frame.Image.Height.ShouldBe(expected.Height);
                    frame.Image.WritablePixels.SequenceEqual(expected.WritablePixels)
                        .ShouldBeTrue($"{clip.Id} frame {processed}: the frame path differs from the still path");

                    processed++;
                    return ValueTask.CompletedTask;
                },
                new FrameSequenceOptions { Import = VideoClipSet.ImportOptions });

            report.Processed.ShouldBe(clip.FrameCount, $"{clip.Id} processed every frame");
            report.Failed.ShouldBe(0, $"{clip.Id} had no frame errors");
            report.Dropped.ShouldBe(0, $"{clip.Id} dropped nothing");
            report.OutOfOrderTimestamps.ShouldBe(0, $"{clip.Id} is monotonic");
            lastPts.ShouldBe(clip.FrameCount - 1L, $"{clip.Id} ended on the last pts");
            processed.ShouldBe(clip.FrameCount);
        }
    }

    [Fact]
    public async Task WorkingMemory_DoesNotGrowWithTheClipLength()
    {
        var clips = VideoClipSet.Load(CorpusDirectory);
        if (clips.Count == 0)
        {
            Assert.Skip(VideoClipSet.MissingCorpusHint);
            return;
        }

        foreach (var clip in clips)
        {
            var prefix = Math.Min(8, clip.FrameCount);
            var shortPeak = await PeakWorkingBytes(clip, prefix);
            var longPeak = await PeakWorkingBytes(clip, clip.FrameCount);

            longPeak.ShouldBe(shortPeak,
                $"{clip.Id}: {clip.FrameCount} frames held {longPeak} B but {prefix} frames held {shortPeak} B — " +
                "the pump is accumulating");
        }
    }

    private static async Task<long> PeakWorkingBytes(VideoClip clip, int count)
    {
        using var sequence = FrameSequence.Create();
        sequence.Contrast(Contrast).GaussianBlur(Blur);
        var report = await sequence.RunAsync(
            clip.ReadFrames(count),
            _ => ValueTask.CompletedTask,
            new FrameSequenceOptions { Import = VideoClipSet.ImportOptions });
        report.Processed.ShouldBe(count);
        return report.PeakWorkingBytes;
    }
}
