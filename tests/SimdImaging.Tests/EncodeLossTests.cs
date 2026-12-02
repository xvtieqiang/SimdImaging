using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// In Sdcb.SimdCodecs 2.1.0, PNG / TIFF / PNM keep 16-bit samples while JPEG / WebP / BMP / GIF / QOI take only
/// 8. Writing a 16-bit image to one of the latter used to hand the codec the samples and let it take the high
/// byte in silence. The export boundary now refuses by default and rescales with the caller's authorisation.
/// </summary>
public class EncodeLossTests
{
    private static Image Ramp(WorkingFormat format, Func<int, int> sample)
    {
        var image = Image.Create(16, 16, format);
        var pixels = image.WritablePixels;
        var stride = format.BytesPerPixel();
        for (var i = 0; i < 16 * 16; i++)
        {
            var value = (ushort)sample(i);
            for (var c = 0; c < 3; c++)
            {
                var offset = i * stride + c * format.BytesPerSample();
                if (format == WorkingFormat.Rgba8)
                    pixels[offset] = (byte)value;
                else
                    BitConverter.TryWriteBytes(pixels[offset..], value);
            }

            var alpha = i * stride + 3 * format.BytesPerSample();
            if (format == WorkingFormat.Rgba8)
                pixels[alpha] = 255;
            else
                BitConverter.TryWriteBytes(pixels[alpha..], (ushort)65535);
        }

        return image;
    }

    [Theory]
    [InlineData(ContainerFormat.Jpeg)]
    [InlineData(ContainerFormat.Webp)]
    [InlineData(ContainerFormat.Bmp)]
    [InlineData(ContainerFormat.Gif)]
    [InlineData(ContainerFormat.Qoi)]
    public void EightBitOnlyContainer_RefusesSixteenBitSourceByDefault(ContainerFormat format)
    {
        using var image = Ramp(WorkingFormat.Rgba16, i => i * 37 % 65536);

        Should.Throw<ConversionNotAllowedException>(() => Image.Encode(image, format))
            .Message.ShouldContain("BitDepth");
    }

    [Theory]
    [InlineData(ContainerFormat.Png)]
    [InlineData(ContainerFormat.Tiff)]
    [InlineData(ContainerFormat.Pnm)]
    public void SixteenBitCapableContainer_NeedsNoAuthorisation(ContainerFormat format)
    {
        using var image = Ramp(WorkingFormat.Rgba16, i => i * 37 % 65536);

        var bytes = Image.Encode(image, format, null, CancellationToken.None, out var report);

        report.IsLossless.ShouldBeTrue();
        using var back = Image.Load(bytes);
        back.Format.ShouldBe(WorkingFormat.Rgba16);
    }

    [Fact]
    public void AuthorisedNarrowing_MatchesEncodingTheSameEightBitImage()
    {
        // 16-bit value = 8-bit value * 257 is the exact map 0..255 -> 0..65535, so a correct rescale
        // must land back on the original byte and produce identical JPEG bytes.
        using var wide = Ramp(WorkingFormat.Rgba16, i => (i * 7 % 256) * 257);
        using var narrow = Ramp(WorkingFormat.Rgba8, i => i * 7 % 256);

        var fromWide = Image.Encode(wide, ContainerFormat.Jpeg,
            new SaveOptions { Conversion = ConversionPolicy.AllowBitDepthReduction },
            CancellationToken.None, out var report);
        var fromNarrow = Image.Encode(narrow, ContainerFormat.Jpeg);

        report.Contains(ConversionLossKind.BitDepth).ShouldBeTrue();
        report.Losses[0].From.ShouldBe(16);
        report.Losses[0].To.ShouldBe(8);
        fromWide.SequenceEqual(fromNarrow).ShouldBeTrue(
            "an authorised narrowing must rescale, not take the high byte");
    }

    [Fact]
    public void StreamedTranscode_RefusesTheSameLossInsteadOfTruncatingRows()
    {
        using var source = Ramp(WorkingFormat.Rgba16, i => i * 37 % 65536);
        var encoded = Image.Encode(source, ContainerFormat.Png);
        var sourcePath = Path.Combine(Path.GetTempPath(), $"simdimaging-deep-{Guid.NewGuid():N}.png");
        var destination = Path.Combine(Path.GetTempPath(), $"simdimaging-out-{Guid.NewGuid():N}.jpg");
        try
        {
            File.WriteAllBytes(sourcePath, encoded);
            var transcode = ImageTranscode.From(sourcePath);

            Should.Throw<ConversionNotAllowedException>(() => transcode.Save(destination))
                .Message.ShouldContain("BitDepth");
        }
        finally
        {
            File.Delete(sourcePath);
            File.Delete(destination);
        }
    }

    [Fact]
    public void NarrowSourceInSixteenBitContainer_RescalesByValidBits()
    {
        using var wide = Ramp(WorkingFormat.Rgba16, i => i * 1023 / 256);
        wide.NativeFormat = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt16, 16, 10,
            alpha: AlphaSemantics.Straight);

        var bytes = Image.Encode(wide, ContainerFormat.Jpeg,
            new SaveOptions { Conversion = ConversionPolicy.AllowBitDepthReduction });

        using var back = Image.Load(bytes);
        // Endpoint samples survive JPEG quantisation closely; the crucial fact is that a 10-bit ramp maps
        // across 0..255 rather than collapsing into 0..3 as the codec's high-byte path would.
        var row = back[0].Pixels.View.Row(8);
        row.Slice(0, 16).ToArray().Distinct().Count().ShouldBeGreaterThan(4,
            "the narrowed image must still carry a range of values");
    }
}
