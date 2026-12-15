using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;
using SimdImaging.Processing;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Tests;

public class ResizeRowKernelTests
{
    [Theory]
    [InlineData(3069, 1534, Resampler.Bicubic)]
    [InlineData(201, 55, Resampler.Lanczos3)]
    [InlineData(377, 17, Resampler.Bilinear)]
    [InlineData(479, 45, Resampler.Box)]
    public void WidePhases_UseFourIndependentOutputsWithExactEdgesAndAscendingSums(int width, int target, Resampler sampler)
    {
        var table = WeightTable.Build(width, target, sampler);
        table.Taps.ShouldBeGreaterThan(8);
        var pixels = new float[width * 4];
        var random = new Random(105);
        for (var i = 0; i < pixels.Length; i++) pixels[i] = random.NextSingle() * 4 - 2;
        var result = new float[target * 4];
        Resample.HorizontalRow(pixels, width, result, target, table);
        for (var x = 0; x < target; x++)
        for (var c = 0; c < 4; c++)
        {
            var sum = 0f;
            for (var k = 0; k < table.Taps; k++)
                sum += pixels[Math.Clamp(table.Starts[x] + k, 0, width - 1) * 4 + c] * table.Weights[x * table.Taps + k];
            if (BitConverter.SingleToInt32Bits(result[4 * x + c]) != BitConverter.SingleToInt32Bits(sum))
                throw new InvalidOperationException($"Unexpected sum at {x}, channel {c}.");
        }
        // Only complete footprints qualify, even when the padded coefficient happens to be zero.
        var safe = table.Starts.Count(start => start >= 0 && start <= width - table.Taps);
        table.VectorOutputs.ShouldBe(System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated ? safe / 4 * 4 : 0);
    }

    [Theory]
    [InlineData(128)]
    [InlineData(129)]
    [InlineData(257)]
    public void ZeroPaddedTaps_PreserveNonFiniteBehaviorOfTheOriginalInterior(int width)
    {
        var table = WeightTable.Build(width, 128, Resampler.Bicubic);
        var pixels = Enumerable.Repeat(1f, width * 4).ToArray();
        var k = Array.IndexOf(table.Weights, 0f, table.FirstInterior * table.Taps);
        k.ShouldBeGreaterThanOrEqualTo(0);
        var x = k / table.Taps;
        x.ShouldBe(table.FirstInterior);
        var channel = 4 * (table.Starts[x] + k % table.Taps);
        pixels[channel] = float.PositiveInfinity;
        var result = new float[128 * 4];
        Resample.HorizontalRow(pixels, width, result, 128, table);
        // The former four-output interior multiplied all taps, including padding.
        // Single-output accumulation skipped zeros on other tiers and on wide supports.
        if (width != 257 && System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated)
            float.IsNaN(result[4 * x]).ShouldBeTrue();
        else
            float.IsFinite(result[4 * x]).ShouldBeTrue();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(37)]
    [InlineData(160)]
    public void VerticalRingEightTaps_MatchesAscendingReferenceAtEdgesAndWraps(int width)
    {
        var weights = WeightTable.Build(42, 21, Resampler.Bicubic);
        const int rows = 10;
        var ring = new float[rows * width * 4];
        for (var i = 0; i < ring.Length; i++) ring[i] = MathF.Cos(0.01f * i);
        var result = new float[width * 4];
        for (var y = 0; y < 21; y++)
        {
            Resample.VerticalRow(ring, rows, 42, width, y, weights, result, null, null);
            for (var i = 0; i < result.Length; i++)
            {
                var sum = 0f;
                for (var k = 0; k < weights.Taps; k++)
                {
                    var sy = Math.Clamp(weights.Starts[y] + k, 0, 41);
                    sum += ring[sy % rows * result.Length + i] * weights.Weights[y * weights.Taps + k];
                }
                BitConverter.SingleToInt32Bits(result[i]).ShouldBe(BitConverter.SingleToInt32Bits(sum));
            }
        }
    }

    [Theory]
    [InlineData(19)]
    [InlineData(40)]
    [InlineData(62)]
    [InlineData(128)]
    [InlineData(1920)]
    public void BicubicInteriorAndScalarTailKeepTapOrder(int width)
    {
        var target = width / 2;
        var x = WeightTable.Build(width, target, Resampler.Bicubic);
        var input = new float[width * 4];
        for (var i = 0; i < input.Length; i++) input[i] = MathF.Sin(i * 0.123f);
        var result = new float[target * 4];
        Resample.HorizontalRow(input, width, result, target, x);
        for (var i = 0; i < result.Length; i++)
        {
            var sum = 0f;
            for (var k = 0; k < x.Taps; k++)
            {
                var offset = Math.Clamp(x.Starts[i / 4] + k, 0, width - 1);
                sum += input[4 * offset + i % 4] * x.Weights[i / 4 * x.Taps + k];
            }
            BitConverter.SingleToInt32Bits(result[i]).ShouldBe(BitConverter.SingleToInt32Bits(sum));
        }
    }

    [Theory]
    [InlineData(Resampler.Nearest)]
    [InlineData(Resampler.Bilinear)]
    [InlineData(Resampler.Bicubic)]
    [InlineData(Resampler.Lanczos3)]
    [InlineData(Resampler.Box)]
    public void HorizontalRow_MatchesIndependentAscendingTapReference(Resampler sampler)
    {
        foreach (var sourceWidth in new[] { 1, 2, 7, 31, 64, 129, 640 })
        foreach (var destinationWidth in new[] { 1, 3, 8, 17, 63, 128, 320 })
        {
            var weights = WeightTable.Build(sourceWidth, destinationWidth, sampler);
            var source = new float[sourceWidth * 4];
            var random = new Random(sourceWidth * 71 + destinationWidth);
            for (var i = 0; i < source.Length; i++) source[i] = (float)random.NextDouble() * 3f - 1f;
            var expected = new float[destinationWidth * 4];
            for (var x = 0; x < destinationWidth; x++)
            for (var channel = 0; channel < 4; channel++)
            {
                var sum = 0f;
                for (var tap = 0; tap < weights.Taps; tap++)
                {
                    var sx = Math.Clamp(weights.Starts[x] + tap, 0, sourceWidth - 1);
                    sum += source[sx * 4 + channel] * weights.Weights[x * weights.Taps + tap];
                }
                expected[x * 4 + channel] = sum;
            }
            var guarded = Enumerable.Repeat(12345f, destinationWidth * 4 + 8).ToArray();
            var actual = guarded.AsSpan(4, destinationWidth * 4);
            Resample.HorizontalRow(source, sourceWidth, actual, destinationWidth, weights);
            for (var i = 0; i < expected.Length; i++)
                BitConverter.SingleToInt32Bits(actual[i]).ShouldBe(BitConverter.SingleToInt32Bits(expected[i]),
                    $"{sampler} {sourceWidth}->{destinationWidth} sample {i}");
            guarded.AsSpan(0, 4).ToArray().ShouldAllBe(value => value == 12345f);
            guarded.AsSpan(destinationWidth * 4 + 4).ToArray().ShouldAllBe(value => value == 12345f);
        }
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8, false)]
    [InlineData(WorkingFormat.Rgba8, true)]
    [InlineData(WorkingFormat.Rgba16, false)]
    [InlineData(WorkingFormat.Rgba16, true)]
    [InlineData(WorkingFormat.Rgba32F, false)]
    [InlineData(WorkingFormat.Rgba32F, true)]
    public void Resize_FormatsAlphaDegreesAndExactBudgetKeepIdenticalBytes(WorkingFormat format, bool opaque)
    {
        using var source = WorkingBuffer.Rent(129, 97, format);
        var row = new float[129 * 4];
        for (var y = 0; y < source.Height; y++)
        {
            for (var i = 0; i < row.Length; i++) row[i] = ((i * 53 + y * 37) & 255) * (1f / 255f);
            if (opaque)
                for (var x = 0; x < 129; x++) row[x * 4 + 3] = 1f;
            Pixels.WriteRowRaw(row, 129, format, source.View.Row(y));
        }
        foreach (var sampler in new[] { Resampler.Bilinear, Resampler.Bicubic })
        {
            using var serial = Resample.Resize(source.View, 67, 51, sampler, null,
                new ExecuteOptions { MaxDegreeOfParallelism = 1 });
            foreach (var degree in new[] { 1, 16 })
            {
                var peak = ResizeLayout.Bind(129, 97, format, 67, 51, sampler).Frame(degree).PeakBytes;
                var workspace = new WorkspaceManager();
                using var actual = Resample.Resize(source.View, 67, 51, sampler, null,
                    new ExecuteOptions { MaxDegreeOfParallelism = degree, MaxWorkingBytes = peak, Workspace = workspace });
                actual.View.Span.ToArray().ShouldBe(serial.View.Span.ToArray());
                workspace.PeakBytes.ShouldBe(peak);
                workspace.OutstandingBytes.ShouldBe(0);
                Should.Throw<InvalidOperationException>(() => Resample.Resize(source.View, 67, 51, sampler, null,
                    new ExecuteOptions { MaxDegreeOfParallelism = degree, MaxWorkingBytes = peak - 1 }));
            }
        }
    }
}
