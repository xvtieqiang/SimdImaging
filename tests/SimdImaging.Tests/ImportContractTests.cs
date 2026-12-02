using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// The import boundary has two promises that can be checked without trusting it: the description must match
/// what the codec actually produced, and the working buffer must equal the codec's own documented widening.
/// <para>
/// The second one is the oracle. <c>IDecodedImage.ToRgba8</c> / <c>ToRgba16</c> are the codec's statement of
/// what its raster means, so comparing against them pins our conversion to an independent implementation
/// rather than to a second copy of our own arithmetic.
/// </para>
/// </summary>
public class ImportContractTests
{
    private static Image Ramp(int width, int height, WorkingFormat format)
    {
        var image = Image.Create(width, height, format);
        var pixels = image.WritablePixels;
        var stride = format.BytesPerPixel();
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = y * width * stride + x * stride;
                switch (format)
                {
                    case WorkingFormat.Rgba8:
                        pixels[offset] = (byte)(x * 17);
                        pixels[offset + 1] = (byte)(y * 29);
                        pixels[offset + 2] = (byte)((x + y) * 7);
                        pixels[offset + 3] = (byte)(255 - x * 3);
                        break;
                    case WorkingFormat.Rgba16:
                        BitConverter.TryWriteBytes(pixels[(offset)..], (ushort)(x * 4099));
                        BitConverter.TryWriteBytes(pixels[(offset + 2)..], (ushort)(y * 8191));
                        BitConverter.TryWriteBytes(pixels[(offset + 4)..], (ushort)((x + y) * 2048));
                        BitConverter.TryWriteBytes(pixels[(offset + 6)..], (ushort)65535);
                        break;
                    default:
                        BitConverter.TryWriteBytes(pixels[(offset)..], x / (float)width);
                        BitConverter.TryWriteBytes(pixels[(offset + 4)..], y / (float)height);
                        BitConverter.TryWriteBytes(pixels[(offset + 8)..], 0.25f);
                        BitConverter.TryWriteBytes(pixels[(offset + 12)..], 1f);
                        break;
                }
            }
        }

        return image;
    }

    private static IDecodedImage Decode(byte[] encoded)
    {
        ImageCodecs.TryDecode(encoded, out var decoded, new DecodeOptions(), CancellationToken.None)
            .ShouldBeTrue("the fixture must decode; otherwise this test proves nothing");
        return decoded!;
    }

    [Fact]
    public void Describe_MatchesTheDecodedRaster()
    {
        using var source = Ramp(13, 7, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, ContainerFormat.Png);
        using var decoded = Decode(encoded);

        var descriptor = ImageImporter.Describe(decoded);

        descriptor.Width.ShouldBe(decoded.Width);
        descriptor.Height.ShouldBe(decoded.Height);
        descriptor.Layout.ShouldBe(ImageLayout.Packed);
        descriptor.Planes.Count.ShouldBe(1);
        descriptor.PrimaryFormat.Model.ShouldBe(ColorModel.Rgb);
        descriptor.PrimaryFormat.ContainerBits.ShouldBe(8);
        descriptor.PrimaryFormat.ValidBits.ShouldBe(8);
        descriptor.Planes[0].RequiredLength.ShouldBe(decoded.Pixels.Length);
    }

    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    public void ToBuffer_EqualsTheCodecWidening(WorkingFormat format)
    {
        using var source = Ramp(13, 7, format);
        var encoded = Image.Encode(source, ContainerFormat.Png);
        using var decoded = Decode(encoded);

        using var buffer = ImageImporter.ToBuffer(decoded, format);
        var actual = buffer.View.Span;
        var matches = format == WorkingFormat.Rgba8
            ? actual.SequenceEqual(decoded.ToRgba8())
            : actual.SequenceEqual(System.Runtime.InteropServices.MemoryMarshal.AsBytes(decoded.ToRgba16()));

        matches.ShouldBeTrue("the import boundary must land on exactly the bytes the codec documents");
    }

    [Fact]
    public void ToBuffer_OfAThreeChannelSource_BroadcastsAlpha()
    {
        // JPEG decodes to three channels; the fourth must be opaque, as the codec's widening says.
        using var source = Ramp(13, 7, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, ContainerFormat.Jpeg);
        using var decoded = Decode(encoded);
        decoded.Channels.ShouldBe(3);

        using var buffer = ImageImporter.ToBuffer(decoded, WorkingFormat.Rgba8);
        buffer.View.Span.SequenceEqual(decoded.ToRgba8()).ShouldBeTrue();
    }

    [Fact]
    public void Load_OfAnEncodedRamp_ReturnsTheSameBytes()
    {
        using var source = Ramp(13, 7, WorkingFormat.Rgba16);
        var encoded = Image.Encode(source, ContainerFormat.Png);

        using var loaded = Image.Load(encoded);

        loaded.Format.ShouldBe(WorkingFormat.Rgba16);
        loaded.Width.ShouldBe(13);
        loaded.Height.ShouldBe(7);
        loaded.WritablePixels.SequenceEqual(source.WritablePixels).ShouldBeTrue();
    }
}
