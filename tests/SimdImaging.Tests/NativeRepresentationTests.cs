using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Gif;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

namespace SimdImaging.Tests;

/// <summary>
/// The entry used to convert before a plan existed: <see cref="Image.Load"/> always produced working pixels, and
/// the decoder's own layout died at the door. These tests pin the opt-in that keeps it — the surface survives the
/// load, the first pixel read converts it under the load's loss policy, and the plan says an import happened.
/// <para>
/// The default is still <see cref="ImageRepresentation.Working"/>; nothing here changes what a plain
/// <c>Image.Load</c> returns.
/// </para>
/// </summary>
public class NativeRepresentationTests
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
                if (format == WorkingFormat.Rgba8)
                {
                    pixels[offset] = (byte)(x * 13 + 7);
                    pixels[offset + 1] = (byte)(y * 19 + 3);
                    pixels[offset + 2] = (byte)((x + y) * 11);
                    pixels[offset + 3] = 255;
                }
                else
                {
                    BitConverter.TryWriteBytes(pixels[offset..], (ushort)(x * 4099 + 257));
                    BitConverter.TryWriteBytes(pixels[(offset + 2)..], (ushort)(y * 8191 + 513));
                    BitConverter.TryWriteBytes(pixels[(offset + 4)..], (ushort)((x + y) * 2048 + 1));
                    BitConverter.TryWriteBytes(pixels[(offset + 6)..], (ushort)65535);
                }
            }
        }

        return image;
    }

    private static SaveOptions SaveFor(ContainerFormat container) =>
        container == ContainerFormat.Jpeg ? new SaveOptions { JpegQuality = 100 } : SaveOptions.Default;

    [Theory]
    [InlineData(ContainerFormat.Png)]
    [InlineData(ContainerFormat.Jpeg)]
    public void NativeLoad_KeepsTheSurface_UntilPixelsAreRead(ContainerFormat container)
    {
        using var source = Ramp(17, 9, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, container, SaveFor(container));

        using var image = Image.Load(encoded, new LoadOptions { Representation = ImageRepresentation.Native });

        image.Representation.ShouldBe(ImageRepresentation.Native);
        image.Surface.ShouldNotBeNull();
        image.Surface!.Descriptor.Width.ShouldBe(17);
        image.Surface.Descriptor.Height.ShouldBe(9);
        image.Conversion.IsLossless.ShouldBeTrue("nothing has been converted yet");

        _ = image[0].Pixels;

        image.Representation.ShouldBe(ImageRepresentation.Working);
        image.Surface.ShouldBeNull("the native lease is released once its pixels have been converted");
    }

    [Theory]
    [InlineData(ContainerFormat.Png)]
    [InlineData(ContainerFormat.Jpeg)]
    public void NativeLoad_ConvertsToTheSamePixelsAsTheWorkingLoad(ContainerFormat container)
    {
        using var source = Ramp(23, 11, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, container, SaveFor(container));

        using var working = Image.Load(encoded);
        using var native = Image.Load(encoded, new LoadOptions { Representation = ImageRepresentation.Native });

        native.Format.ShouldBe(working.Format);
        native.Width.ShouldBe(working.Width);
        native.Height.ShouldBe(working.Height);

        native[0].Pixels.View.Span.SequenceEqual(working[0].Pixels.View.Span)
            .ShouldBeTrue("both loads decode the same file; the only difference is when the conversion runs");
    }

    [Fact]
    public void NativeLoad_ReportsTheConversionItDeferred()
    {
        using var source = Ramp(8, 6, WorkingFormat.Rgba16);
        var encoded = Image.Encode(source, ContainerFormat.Png);

        using var image = Image.Load(encoded, new LoadOptions
        {
            Representation = ImageRepresentation.Native,
            Format = WorkingFormat.Rgba8,
            Conversion = ConversionPolicy.AllowBitDepthReduction,
        });

        image.Conversion.IsLossless.ShouldBeTrue("the 16-bit surface is still intact");

        _ = image[0].Pixels;

        image.Conversion.Contains(ConversionLossKind.BitDepth)
            .ShouldBeTrue("the deferred conversion is the one that narrowed 16 bits to 8, and it says so");
        // The descriptor now describes the buffer that was produced, not the surface that was read.
        image.NativeFormat.ShouldBe(PixelFormatDescriptor.Rgba8);
    }

    [Fact]
    public void NativeLoad_ConvertsOnce_NotOnEveryRead()
    {
        using var source = Ramp(12, 5, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, ContainerFormat.Png);

        using var image = Image.Load(encoded, new LoadOptions { Representation = ImageRepresentation.Native });
        var first = image[0].Pixels;

        image[0].Pixels.ShouldBeSameAs(first, "a converted frame keeps its buffer");
        image.Representation.ShouldBe(ImageRepresentation.Working);
    }

    [Fact]
    public void NativeLoad_ExplainsTheImportThePlanWillRun()
    {
        using var source = Ramp(16, 12, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, ContainerFormat.Png);
        using var image = Image.Load(encoded, new LoadOptions { Representation = ImageRepresentation.Native });

        var plan = new ProcessingPlan().Add(PlanOps.Contrast(1.1f));
        var explanation = image.Explain(plan);

        // The plan says the source is native and where it converts: an import before step 0, then working steps.
        explanation.Representation.Select(stage => stage.Kind).ShouldBe(
            [PlanRepresentationStageKind.Import, PlanRepresentationStageKind.Working]);
        explanation.Representation[0].RecipeIndex.ShouldBe(0);
        explanation.Representation[0].Format.ShouldBe(WorkingFormat.Rgba8);
        explanation.Representation[0].Reason.ShouldBeNull();
        explanation.Representation[1].StepCount.ShouldBe(1);
    }

    [Fact]
    public void PipelineOnANativeImage_MatchesTheWorkingPath()
    {
        using var source = Ramp(31, 17, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, ContainerFormat.Png);

        using var working = Image.Load(encoded);
        using var native = Image.Load(encoded, new LoadOptions { Representation = ImageRepresentation.Native });

        using var expected = working.Pipe().Contrast(1.2f).GaussianBlur(0.8f).ToImage();
        using var actual = native.Pipe().Contrast(1.2f).GaussianBlur(0.8f).ToImage();

        actual[0].Pixels.View.Span.SequenceEqual(expected[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void NativeLoad_IsRefusedForAMultiFrameSource()
    {
        var pixels = new byte[4 * 4 * 4];
        Array.Fill(pixels, (byte)200);
        var encoded = GifEncoder.EncodeAnimation(
            [
                new GifAnimationFrame(pixels, TimeSpan.FromMilliseconds(100)),
                new GifAnimationFrame(pixels, TimeSpan.FromMilliseconds(100)),
            ], 4, 4, 4);

        using var image = Image.Load(encoded);
        image.FrameCount.ShouldBe(2, "the fixture must actually be an animation");

        Should.Throw<NotSupportedException>(() => Image.Load(encoded,
            new LoadOptions { Representation = ImageRepresentation.Native }));
    }

    [Fact]
    public void Transcode_RefusesANativeRepresentation()
    {
        Should.Throw<NotSupportedException>(() => new TranscodeOptions
        {
            Load = new LoadOptions { Representation = ImageRepresentation.Native },
        });
    }

    private static ImageDescriptor Packed(int width, int height, PixelFormatDescriptor format) =>
        new(width, height, ImageLayout.Packed, format,
            [new PlaneDescriptor(PlaneRole.Color, format, width, height)],
            MediaColorInfo.AssumedSrgb);

    [Fact]
    public void FromSurfaceNative_CopiesWithoutConverting_AndOutlivesTheCaller()
    {
        var format = new PixelFormatDescriptor(
            ColorModel.Rgb, ComponentOrder.Bgra, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.Straight);
        var bytes = new byte[5 * 3 * format.BytesPerPixel];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(i * 31 + 5);

        var descriptor = Packed(5, 3, format);
        var surface = PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes));

        using var image = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Representation = ImageRepresentation.Native,
        });

        image.Representation.ShouldBe(ImageRepresentation.Native);
        image.Surface.ShouldNotBeNull();
        // The pooled lease may be longer than the surface; only the bytes the descriptor addresses matter.
        image.Surface!.Bytes[..bytes.Length].SequenceEqual(bytes).ShouldBeTrue("the copy is byte for byte");
        image.Color.ShouldBe(descriptor.Color, "the surface's own colour statement survives the copy");
        image.Conversion.IsLossless.ShouldBeTrue();

        // The caller's lease dies here; the image must not alias it.
        surface.Dispose();

        var pixels = image[0].Pixels.View.Span;
        pixels[0].ShouldBe(bytes[2], "BGRA reads red from the third byte");
        pixels[1].ShouldBe(bytes[1]);
        pixels[2].ShouldBe(bytes[0]);
        pixels[3].ShouldBe(bytes[3]);
    }

    [Fact]
    public void CloneOfANativeImage_StaysNative()
    {
        using var source = Ramp(9, 4, WorkingFormat.Rgba8);
        var encoded = Image.Encode(source, ContainerFormat.Png);
        using var image = Image.Load(encoded, new LoadOptions { Representation = ImageRepresentation.Native });

        using var clone = image.Clone();

        clone.Representation.ShouldBe(ImageRepresentation.Native);
        clone.Surface.ShouldNotBeNull();
        clone[0].Pixels.View.Span.SequenceEqual(image[0].Pixels.View.Span).ShouldBeTrue();
    }
}
