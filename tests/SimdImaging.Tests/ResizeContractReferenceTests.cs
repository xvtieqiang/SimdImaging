using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

public class ResizeContractReferenceTests
{
    [Theory]
    [InlineData(Resampler.Bilinear)]
    [InlineData(Resampler.Bicubic)]
    public void CompleteResize_MatchesFrozenInterleavedRowContract(Resampler sampler)
    {
        foreach (var shape in new[] { (1, 7, 65, 13), (7, 1, 8, 3), (37, 23, 17, 11),
                     (65, 49, 129, 97), (257, 193, 8, 7), (129, 97, 64, 48), (65, 7, 1, 1) })
        foreach (var alpha in new[] { 0, 1, 2 })
        {
            var (sw, sh, dw, dh) = shape;
            using var source = WorkingBuffer.Rent(sw, sh, WorkingFormat.Rgba8);
            new Random(sw * 71 + sh).NextBytes(source.View.Span);
            for (var y = 0; y < sh; y++)
            for (var x = 0; x < sw; x++)
                source.View.Row(y)[x * 4 + 3] = alpha == 0 ? (byte)0 : alpha == 1 ? (byte)255
                    : (byte)((x * 37 + y * 71) & 255);
            var expected = Reference(source.View, dw, dh, sampler);
            foreach (var degree in new[] { 1, 16 })
            {
                using var result = Resample.Resize(source.View, dw, dh, sampler, null,
                    new ExecuteOptions { MaxDegreeOfParallelism = degree });
                result.View.Span.ToArray().ShouldBe(expected, $"{sampler} {shape} alpha {alpha} degree {degree}");
            }
        }
    }

    // The previously shipped row arithmetic, kept only as a byte-contract reference in tests.
    private static byte[] Reference(PixelView source, int width, int height, Resampler sampler)
    {
        var wx = WeightTable.Build(source.Width, width, sampler);
        var wy = WeightTable.Build(source.Height, height, sampler);
        var ringRows = Math.Min(source.Height, wy.Taps + 2);
        var ring = new float[width * 4 * ringRows];
        var row = new float[source.Width * 4];
        var output = new float[width * 4];
        var bytes = new byte[width * height * 4];
        var filled = -1;
        for (var y = 0; y < height; y++)
        {
            var first = Math.Clamp(wy.Starts[y], 0, source.Height - 1);
            var last = Math.Clamp(wy.Starts[y] + wy.Taps - 1, 0, source.Height - 1);
            for (var sy = Math.Max(first, filled + 1); sy <= last; sy++)
            {
                Pixels.ReadRowPremultipliedScalar(source.Row(sy), source.Width, source.Format, row);
                Resample.HorizontalRow(row, source.Width,
                    ring.AsSpan(sy % ringRows * width * 4, width * 4), width, wx);
                filled = sy;
            }
            Resample.VerticalRow(ring, ringRows, source.Height, width, y, wy, output, null, null);
            Pixels.WriteRowUnpremultipliedScalar(output, width, source.Format, bytes.AsSpan(y * width * 4, width * 4));
        }
        return bytes;
    }
}
