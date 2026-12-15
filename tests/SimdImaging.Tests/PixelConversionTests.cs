using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Tests;

public class PixelConversionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(254)]
    [InlineData(255)]
    public void Rgba8Read_MatchesIndependentScalarAtEveryVectorTail(int alpha)
    {
        for (var width = 1; width <= 65; width++)
        {
            var row = new byte[width * 4];
            new Random(20261211 + width).NextBytes(row);
            for (var x = 0; x < width; x++) row[x * 4 + 3] = (byte)alpha;
            var raw = new float[row.Length];
            var premultiplied = new float[row.Length];
            Pixels.ReadRowRaw(row, width, WorkingFormat.Rgba8, raw);
            Pixels.ReadRowPremultiplied(row, width, WorkingFormat.Rgba8, premultiplied);
            for (var i = 0; i < row.Length; i++)
            {
                var expected = row[i] * (1f / 255f);
                raw[i].ShouldBe(expected);
                if (i % 4 != 3) expected *= alpha * (1f / 255f);
                BitConverter.SingleToInt32Bits(premultiplied[i]).ShouldBe(BitConverter.SingleToInt32Bits(expected));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rgba8Write_MatchesScalarForOpaqueMixedAndOutOfRangeSamples(bool premultiplied)
    {
        float[] extremes = [0f, -0f, 1f, -1f, 2f, float.NaN, float.NegativeInfinity, float.PositiveInfinity,
            float.Epsilon, 0.5f / 255f, 254.5f / 255f, MathF.BitDecrement(1f), MathF.BitIncrement(1f)];
        for (var width = 1; width <= 65; width++)
        {
            var row = new float[width * 4];
            for (var pass = 0; pass < extremes.Length; pass++)
            {
                for (var i = 0; i < row.Length; i++) row[i] = extremes[(i + pass) % extremes.Length];
                // Alternate entirely opaque vector blocks and partial/zero/NaN alpha blocks.
                for (var x = 0; x < width; x++)
                    if (x / 4 % 2 == 0) row[x * 4 + 3] = 1f;
                var expected = new byte[row.Length];
                var guarded = Enumerable.Repeat((byte)173, row.Length + 16).ToArray();
                var target = guarded.AsSpan(8, row.Length);
                if (premultiplied)
                {
                    Pixels.WriteRowUnpremultipliedScalar(row, width, WorkingFormat.Rgba8, expected);
                    Pixels.WriteRowUnpremultiplied(row, width, WorkingFormat.Rgba8, target);
                }
                else
                {
                    for (var i = 0; i < row.Length; i++) expected[i] = Pixels.ToByte(row[i]);
                    Pixels.WriteRowRaw(row, width, WorkingFormat.Rgba8, target);
                }
                target.ToArray().ShouldBe(expected);
                guarded.AsSpan(0, 8).ToArray().ShouldAllBe(value => value == 173);
                guarded.AsSpan(row.Length + 8).ToArray().ShouldAllBe(value => value == 173);
            }
        }
    }

    [Fact]
    public void Rgba8ReadWrite_AllCodesRoundTripWithOpaqueAlpha()
    {
        var row = new byte[256 * 4];
        for (var code = 0; code < 256; code++)
        {
            row[code * 4] = (byte)code;
            row[code * 4 + 1] = (byte)(255 - code);
            row[code * 4 + 2] = (byte)(code ^ 85);
            row[code * 4 + 3] = 255;
        }
        var decoded = new float[row.Length];
        var encoded = new byte[row.Length];
        Pixels.ReadRowPremultiplied(row, 256, WorkingFormat.Rgba8, decoded);
        Pixels.WriteRowUnpremultiplied(decoded, 256, WorkingFormat.Rgba8, encoded);
        encoded.ShouldBe(row);
    }
}
