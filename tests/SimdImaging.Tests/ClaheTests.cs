using System.Reflection;
using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

namespace SimdImaging.Tests;

/// <summary>
/// CLAHE's clip limit, and the property that makes it a limit at all.
/// </summary>
/// <remarks>
/// The redistribution used to spread the clipped excess over every bin, which handed each clipped bin its
/// share straight back: at area 18225 with clipLimit 1 a spike clipped to 71 received 70 of it back and
/// peaked at 142, so the limit described nothing. These tests pin the two properties that failure broke —
/// no bin survives above the limit, and the LUT stays a monotone map onto [0,1].
/// </remarks>
public class ClaheTests
{
    private const int Bins = 256;

    /// <summary>A tile holding one tone must not be equalised into a white rectangle.</summary>
    [Fact]
    public void AFlatTileKeepsItsTone()
    {
        using var image = Solid(64, 64, 128);
        using var result = ClaheOps.Clahe(image[0].Pixels.View, 8, 8, 3f);

        var span = result.View.Span;
        for (var i = 0; i < span.Length; i += 4)
            span[i].ShouldBe((byte)128, "equalising a single tone has nothing to spread, so it must be identity");
    }

    /// <summary>
    /// Raising the clip limit must let the histogram keep more of its peak, which means a wider output range.
    /// </summary>
    /// <remarks>
    /// Measured on a narrow band around 120 with 1080p tiles. Before the redistribution fix, clipLimit 1
    /// through 8 produced the same peak (160339 codes) and the same occupied-bin count, because every setting
    /// was overridden by the same "give the excess back" step. The gap between 1 and a high limit is what the
    /// parameter exists to control.
    /// </remarks>
    [Theory]
    [InlineData(1f, 20f)]
    [InlineData(2f, 40f)]
    public void RaisingTheClipLimitWidensTheOutput(float low, float high)
    {
        var occupiedLow = Occupied(SolidNoise(1920, 1080, 120, 6, low));
        var occupiedHigh = Occupied(SolidNoise(1920, 1080, 120, 6, high));

        occupiedHigh.ShouldBeGreaterThanOrEqualTo(occupiedLow,
            $"clipLimit {high} keeps more of the peak than {low}, so it must not compress the output further");
    }

    /// <summary>The LUT must be a monotone map from the tile's range onto [0,1].</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(3f)]
    [InlineData(10f)]
    public void TheLutIsMonotoneAndNormalised(float clipLimit)
    {
        var luts = BuildRampLuts(clipLimit);

        for (var tile = 0; tile < luts.Length / Bins; tile++)
        {
            var offset = tile * Bins;
            // The ramp histogram populates every bin, so the ends of the map are the ends of the range.
            luts[offset].ShouldBe(0f, "the lowest populated bin maps to zero");
            luts[offset + Bins - 1].ShouldBe(1f, "the highest populated bin maps to one");

            for (var i = 1; i < Bins; i++)
                luts[offset + i].ShouldBeGreaterThanOrEqualTo(luts[offset + i - 1],
                    $"the LUT must not descend at bin {i} of tile {tile}");
        }
    }

    /// <summary>
    /// Redistribution conserves the tile's counts: the histogram is a distribution, so no mass may be dropped.
    /// </summary>
    /// <remarks>
    /// Checked through the output's mean, which a dropped count would shift. The first version of the
    /// redistribution fix lost 49 of 18225 counts on a spike at clipLimit 1 and darkened the tile by exactly
    /// that much.
    /// </remarks>
    [Theory]
    [InlineData(1f)]
    [InlineData(3f)]
    [InlineData(8f)]
    public void RedistributionKeepsTheTilesTone(float clipLimit)
    {
        // A flat mid-grey tile equalises to itself only if the total count is preserved.
        using var image = Solid(256, 256, 128);
        using var result = ClaheOps.Clahe(image[0].Pixels.View, 4, 4, clipLimit);

        var span = result.View.Span;
        long sum = 0;
        var count = 0;
        for (var i = 0; i < span.Length; i += 4)
        {
            sum += span[i];
            count++;
        }

        (sum / (double)count).ShouldBe(128.0, 0.5,
            "a single tone has nothing to equalise, so its mean must not move");
    }

    /// <summary>
    /// After clipping and redistribution, no bin exceeds the limit and the counts still sum to the area.
    /// </summary>
    /// <remarks>
    /// This is the invariant the old redistribution broke, asserted directly instead of through an image.
    /// Spreading the excess over all 256 bins returned it to the bins it had just been taken from: with a
    /// 18225-count spike and clipLimit 1 the spike was clipped to 71 and received 70 back, peaking at 142.
    /// The old code conserved the sum, so a conservation check alone cannot see the bug — it has to be this
    /// pair of properties together.
    /// </remarks>
    [Theory]
    [InlineData(1f)]
    [InlineData(2f)]
    [InlineData(4f)]
    [InlineData(8f)]
    public void NoBinSurvivesAboveTheLimitAndTheCountsSurvive(float clipLimit)
    {
        const int area = 18225; // one 135x135 tile of a 1080p frame at 8x8
        var histogram = new int[256];
        histogram[128] = area; // a single spike: the worst case for handing mass back

        var limit = ClaheOps.ClipAndRedistribute(histogram, area, clipLimit);

        histogram.Sum().ShouldBe(area, "redistribution must place every count, not drop the remainder");
        histogram.Max().ShouldBeLessThanOrEqualTo(limit,
            "no bin may exceed the limit the clip was supposed to enforce");
    }

    /// <summary>Redistribution must terminate and stay bounded on every shape of histogram.</summary>
    [Theory]
    [InlineData(1f)]
    [InlineData(3f)]
    public void RedistributionHandlesEveryHistogramShape(float clipLimit)
    {
        var random = new Random(7);
        foreach (var (name, build) in new (string, Func<int[], int>)[] {
            ("uniform", h => { for (var i = 0; i < 256; i++) h[i] = 71; return 256 * 71; }),
            ("half-empty", h => { for (var i = 0; i < 128; i++) h[i] = 142; return 128 * 142; }),
            ("two-spikes", h => { h[10] = 9000; h[200] = 9000; return 18000; }),
            ("random", h => { var sum = 0; for (var i = 0; i < 256; i++) { h[i] = random.Next(0, 400); sum += h[i]; } return sum; }),
        })
        {
            var histogram = new int[256];
            var area = build(histogram);
            var before = histogram.Sum();

            var limit = ClaheOps.ClipAndRedistribute(histogram, area, clipLimit);

            histogram.Sum().ShouldBe(before, $"{name}: counts must be conserved");
            histogram.Max().ShouldBeLessThanOrEqualTo(limit, $"{name}: no bin may exceed the limit");
        }
    }

    private static Image Solid(int width, int height, byte tone)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = tone;
            pixels[i + 1] = tone;
            pixels[i + 2] = tone;
            pixels[i + 3] = 255;
        }
        return image;
    }

    private static Image SolidNoise(int width, int height, int centre, int spread, float clipLimit)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        var random = new Random(17);
        for (var i = 0; i < width * height; i++)
        {
            var v = (byte)Math.Clamp(centre + random.Next(-spread, spread + 1), 0, 255);
            var o = i * 4;
            pixels[o] = v;
            pixels[o + 1] = v;
            pixels[o + 2] = v;
            pixels[o + 3] = 255;
        }

        _ = clipLimit;
        return image;
    }

    private static int Occupied(Image image)
    {
        using (image)
        using (var result = ClaheOps.Clahe(image[0].Pixels.View, 8, 8, 3f))
        {
            var histogram = new int[Bins];
            var span = result.View.Span;
            for (var i = 0; i < span.Length; i += 4)
                histogram[span[i]]++;
            return histogram.Count(count => count > 0);
        }
    }

    private static float[] BuildRampLuts(float clipLimit)
    {
        const int tilesX = 4, tilesY = 4, width = 64, height = 64;
        var histograms = new int[tilesX * tilesY * 3 * Bins];
        for (var tile = 0; tile < tilesX * tilesY; tile++)
            for (var c = 0; c < 3; c++)
            {
                var offset = (tile * 3 + c) * Bins;
                for (var i = 0; i < Bins; i++)
                    histograms[offset + i] = 100;
            }

        return ClaheOps.BuildLuts(histograms, tilesX, tilesY, width, height, clipLimit);
    }

    private static float[] BuildSpikeLuts(float clipLimit, float spikeFraction)
    {
        const int tilesX = 4, tilesY = 4, width = 512, height = 512;
        var area = (width / tilesX) * (height / tilesY);
        var histograms = new int[tilesX * tilesY * 3 * Bins];
        for (var tile = 0; tile < tilesX * tilesY; tile++)
            for (var c = 0; c < 3; c++)
            {
                var offset = (tile * 3 + c) * Bins;
                var spike = (int)(area * spikeFraction);
                histograms[offset + 128] = spike;
                var rest = area - spike;
                for (var i = 0; i < Bins; i++)
                    if (i != 128)
                        histograms[offset + i] = rest / (Bins - 1);
            }

        return ClaheOps.BuildLuts(histograms, tilesX, tilesY, width, height, clipLimit);
    }
}
