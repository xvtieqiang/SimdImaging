using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// The planar path is the point of the whole contract: it keeps the decoder's YCbCr planes, its matrix, its
/// range and its chroma siting instead of throwing them away at the RGBA boundary.
/// <para>
/// The oracle is the codec's own conversion: the same file decoded to RGBA and decoded to planes must agree
/// on a flat colour. A flat patch is used because chroma upsampling filters differ between implementations, so
/// a textured image would measure the filter rather than the matrix and range.
/// </para>
/// </summary>
public class PlanarImportTests
{
    private static Image Flat(int width, int height, byte r, byte g, byte b)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        for (var i = 0; i < width * height; i++)
        {
            pixels[i * 4] = r;
            pixels[i * 4 + 1] = g;
            pixels[i * 4 + 2] = b;
            pixels[i * 4 + 3] = 255;
        }

        return image;
    }

    [Theory]
    [InlineData(ContainerFormat.Jpeg)]
    [InlineData(ContainerFormat.Avif)]
    public void PlanarDecode_OfAFlatPatch_AgreesWithTheCodecRgbaDecode(ContainerFormat format)
    {
        using var source = Flat(32, 24, 200, 120, 40);
        byte[] encoded;
        try
        {
            encoded = Image.Encode(source, format);
        }
        catch (NotSupportedException)
        {
            Assert.Skip($"no registered encoder writes {format} in Sdcb.SimdCodecs 2.1.0");
            return;
        }

        if (!ImageImporter.TryImportPlanar(encoded, null, out var surface))
        {
            Assert.Skip($"no registered planar decoder for {format} in Sdcb.SimdCodecs 2.1.0");
            return;
        }

        using var imported = surface!;
        imported.Descriptor.Layout.ShouldBe(ImageLayout.Planar);
        imported.Descriptor.Planes.Count.ShouldBe(3);
        imported.Descriptor.PrimaryFormat.Model.ShouldBe(ColorModel.YCbCr);
        imported.Descriptor.Planes[0].Role.ShouldBe(PlaneRole.Luma);
        imported.Descriptor.Planes[1].Role.ShouldBe(PlaneRole.ChromaCb);

        using var ours = ImageImporter.ToBuffer(
            imported, WorkingFormat.Rgba8, null, ConversionPolicy.BestEffort, out var report);
        report.Contains(ConversionLossKind.ChromaResample).ShouldBe(
            imported.Descriptor.IsSubsampled, "the report must say whether chroma was resampled");

        using var reference = Image.Load(encoded);
        reference.Format.ShouldBe(WorkingFormat.Rgba8);

        // Compare the centre pixel, away from any edge the decoder may pad.
        var x = reference.Width / 2;
        var y = reference.Height / 2;
        var mine = ours.View.Row(y).Slice(x * 4, 4);
        var theirs = reference[0].Pixels.View.Row(y).Slice(x * 4, 4);

        for (var channel = 0; channel < 3; channel++)
        {
            var difference = Math.Abs(mine[channel] - theirs[channel]);
            difference.ShouldBeLessThanOrEqualTo((byte)4,
                $"channel {channel} differs by {difference} between the planar and RGBA paths");
        }
    }

    [Fact]
    public void PlanarDecode_ReportsTheSignalledColour()
    {
        using var source = Flat(16, 16, 128, 128, 128);
        byte[] encoded;
        try
        {
            encoded = Image.Encode(source, ContainerFormat.Jpeg);
        }
        catch (NotSupportedException)
        {
            Assert.Skip("no registered encoder writes Jpeg in Sdcb.SimdCodecs 2.1.0");
            return;
        }

        if (!ImageImporter.TryImportPlanar(encoded, null, out var surface))
        {
            Assert.Skip("no registered planar decoder for Jpeg in Sdcb.SimdCodecs 2.1.0");
            return;
        }

        using var imported = surface!;
        var color = imported.Descriptor.Color;

        // The matrix and the range are what the conversion needs, and both must come from the file, not
        // from a default: an Unspecified matrix makes YuvConversion refuse rather than guess.
        color.Signalling.ShouldBe(ColorSignalling.Signalled);
        color.Matrix.ShouldNotBe(MediaMatrixCoefficients.Unspecified);
        imported.Descriptor.PrimaryFormat.ValidBits.ShouldBeInRange(8, 16);
    }
}
