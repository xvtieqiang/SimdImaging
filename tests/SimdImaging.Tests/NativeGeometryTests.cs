using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Tests;

/// <summary>
/// A crop is the first step that runs on a native surface instead of a working buffer. The point is not that it
/// is faster: it is that a planar frame can be cut without being converted to RGBA first, and the proof is the
/// working path's own crop — for a rectangle on the subsampling grid the two must produce the same picture.
/// </summary>
public class NativeGeometryTests
{
    private const int Width = 16;
    private const int Height = 8;

    private static PixelFormatDescriptor Format => PixelFormatDescriptor.YCbCr(8);

    private static MediaColorInfo Color => new(
        ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
        MediaMatrixCoefficients.Bt709, fullRange: false, MediaChromaLocation.Left);

    private static byte Luma(int x, int y) => (byte)(16 + (x * 13 + y * 29) % 200);

    private static byte Cb(int group, int y) => (byte)(16 + (group * 31 + y * 7) % 220);

    private static byte Cr(int group, int y) => (byte)(16 + (group * 11 + y * 41) % 220);

    /// <summary>A 16x8 planar 4:2:0 surface.</summary>
    private static PixelSurface Planar420(IPixelPool? pool = null) => Planar420(Width, Height, pool);

    /// <summary>A planar 4:2:0 surface of the given size: luma, then two chroma planes of ceil(w/2) x ceil(h/2).</summary>
    private static PixelSurface Planar420(int width, int height, IPixelPool? pool = null)
    {
        var format = Format;
        var chromaWidth = (width + 1) / 2;
        var chromaHeight = (height + 1) / 2;
        var lumaBytes = (long)width * height;
        var chromaBytes = (long)chromaWidth * chromaHeight;
        var descriptor = new ImageDescriptor(width, height, ImageLayout.Planar, format,
            [
                new PlaneDescriptor(PlaneRole.Luma, format, width, height),
                new PlaneDescriptor(PlaneRole.ChromaCb, format, chromaWidth, chromaHeight, offset: lumaBytes,
                    subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, format, chromaWidth, chromaHeight,
                    offset: lumaBytes + chromaBytes, subsamplingX: 2, subsamplingY: 2),
            ], Color);

        var bytes = new byte[lumaBytes + (2 * chromaBytes)];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bytes[(y * width) + x] = Luma(x, y);
        for (var y = 0; y < chromaHeight; y++)
            for (var g = 0; g < chromaWidth; g++)
            {
                bytes[lumaBytes + (y * chromaWidth) + g] = Cb(g, y);
                bytes[lumaBytes + chromaBytes + (y * chromaWidth) + g] = Cr(g, y);
            }

        var lease = PixelLease.Own((pool ?? ArrayPixelPool.Shared).Rent(bytes.Length));
        bytes.AsSpan().CopyTo(lease.WritableMemory.Span);
        return PixelSurface.Create(descriptor, lease);
    }

    // The source is 4:2:0, so reading it at all resamples chroma; both paths must authorise the same loss for
    // the comparison to be about the crop rather than about the policy.
    private static SurfaceImportOptions NativeOptions(IPixelPool? pool = null) => new()
    {
        Representation = ImageRepresentation.Native,
        Format = WorkingFormat.Rgba8,
        Pool = pool,
        Conversion = ConversionPolicy.AllowChromaResample,
    };

    private static SurfaceImportOptions WorkingOptions() => new()
    {
        Format = WorkingFormat.Rgba8,
        Conversion = ConversionPolicy.AllowChromaResample,
    };

    [Fact]
    public void CropOfANativeFrame_StaysNative_AndCutsEveryPlane()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());
        image.Representation.ShouldBe(ImageRepresentation.Native);

        using var cropped = image.Pipe().Crop(new ImageRect(4, 2, 8, 4)).ToImage();

        cropped.Representation.ShouldBe(ImageRepresentation.Native);
        cropped.Width.ShouldBe(8);
        cropped.Height.ShouldBe(4);
        var surface = cropped.Surface!;
        surface.Descriptor.Layout.ShouldBe(ImageLayout.Planar);
        surface.Descriptor.Planes.Count.ShouldBe(3);
        surface.Descriptor.Planes[0].Width.ShouldBe(8);
        surface.Descriptor.Planes[1].Width.ShouldBe(4);
        surface.Descriptor.Planes[1].Height.ShouldBe(2);

        // Luma is a straight rectangle of the source plane.
        var luma = surface.Planes[0].Span;
        for (var y = 0; y < 4; y++)
            for (var x = 0; x < 8; x++)
                luma[y * 8 + x].ShouldBe(Luma(4 + x, 2 + y));

        // Chroma starts at the block the rectangle starts on: x=4 → group 2, y=2 → row 1.
        var cb = surface.Planes[1].Span;
        for (var y = 0; y < 2; y++)
            for (var g = 0; g < 4; g++)
                cb[y * 4 + g].ShouldBe(Cb(2 + g, 1 + y));

        // The colour statement travels with the samples.
        cropped.Color.Matrix.ShouldBe(MediaMatrixCoefficients.Bt709);
        cropped.Color.FullRange.ShouldBeFalse();
    }

    [Fact]
    public void CropOfANativeFrame_MatchesTheWorkingPath_ByteForByte()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        var region = new ImageRect(4, 2, 8, 4);
        using var fromNative = native.Pipe().Crop(region).ToImage();
        using var fromWorking = working.Pipe().Crop(region).ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void CropOfANativeFrame_RentsOneSurfaceAndNoRgbaFrame()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());
        var pool = new CountingPool();

        using var cropped = image.Pipe(pool).Crop(new ImageRect(4, 2, 8, 4)).ToImage();

        // One lease: the cropped surface itself. A converted frame would have rented a full-size RGBA buffer.
        pool.Rented.ShouldBe(1);
        cropped.Representation.ShouldBe(ImageRepresentation.Native);
    }

    [Fact]
    public void UnalignedCrop_ConvertsFirst_AndMatchesTheWorkingPath()
    {
        // 4:2:0 cannot cut a rectangle that misses its 2x2 grid without resampling chroma, so the plan leaves the
        // surface path at that step and the chain converts once. The picture is still exact: it is the working
        // path's crop, not an approximation of it.
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        var region = new ImageRect(1, 0, 8, 4);
        using var fromNative = native.Pipe().Crop(region).ToImage();
        using var fromWorking = working.Pipe().Crop(region).ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Working);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void CropOutsideTheImage_IsRejected()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());

        Should.Throw<ArgumentOutOfRangeException>(() => image.Pipe().Crop(new ImageRect(12, 0, 8, 4)).ToImage());
        Should.Throw<ArgumentOutOfRangeException>(() => image.Pipe().Crop(new ImageRect(0, 0, 0, 4)).ToImage());
    }

    [Fact]
    public void Resize_OnABigEndianPlane_EndsTheSurfaceRun()
    {
        // The plane resampler reads a 16-bit sample in little-endian order. A big-endian plane is a legal
        // descriptor, but not one this kernel reads, so the step ends the surface run and the import byte-swaps
        // first — refusing here is what keeps a byte-swapped sample out of the output.
        var format = new PixelFormatDescriptor(ColorModel.YCbCr, ComponentOrder.Gray, SampleType.UInt16, 16, 16,
            endianness: SampleEndianness.BigEndian);
        var descriptor = new ImageDescriptor(8, 8, ImageLayout.Planar, format,
            [
                new PlaneDescriptor(PlaneRole.Luma, format, 8, 8),
                new PlaneDescriptor(PlaneRole.ChromaCb, format, 4, 4, offset: 128, subsamplingX: 2,
                    subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, format, 4, 4, offset: 160, subsamplingX: 2,
                    subsamplingY: 2),
            ], Color);

        var plan = SurfaceCapability.Plan(descriptor, new SurfaceStep(SurfaceStepKind.Resize, Width: 4, Height: 4));

        plan.CanExecute.ShouldBeFalse();
        plan.Reason.ShouldNotBeNull().ShouldContain("big-endian", Case.Insensitive);
    }

    [Fact]
    public void AChainWithANonLayoutBlindStep_ConvertsOnceAndMatchesTheWorkingPath()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        var region = new ImageRect(4, 2, 8, 4);
        using var fromNative = native.Pipe().Crop(region).Brightness(0.1f).ToImage();
        using var fromWorking = working.Pipe().Crop(region).Brightness(0.1f).ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Working);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void TwoCrops_ComposeOnTheSurface()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = image.Pipe()
            .Crop(new ImageRect(4, 0, 8, 8))
            .Crop(new ImageRect(2, 2, 4, 4))
            .ToImage();
        using var fromWorking = working.Pipe()
            .Crop(new ImageRect(4, 0, 8, 8))
            .Crop(new ImageRect(2, 2, 4, 4))
            .ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative.Width.ShouldBe(4);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void FlipHorizontal_OnANativeFrame_MatchesTheWorkingPath()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = native.Pipe().FlipHorizontal().ToImage();
        using var fromWorking = working.Pipe().FlipHorizontal().ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void FlipVertical_OnANativeFrame_MatchesTheWorkingPath()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = native.Pipe().FlipVertical().ToImage();
        using var fromWorking = working.Pipe().FlipVertical().ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void Rotate180_OnANativeFrame_MatchesTheWorkingPath()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = native.Pipe().Rotate180().ToImage();
        using var fromWorking = working.Pipe().Rotate180().ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void Rotate90_OnANativeFrame_MatchesTheWorkingPath()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = native.Pipe().Rotate90().ToImage();
        using var fromWorking = working.Pipe().Rotate90().ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative.Width.ShouldBe(Height);
        fromNative.Height.ShouldBe(Width);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();

        using var anticlockwise = native.Pipe().Rotate90(clockwise: false).ToImage();
        using var anticlockwiseWorking = working.Pipe().Rotate90(clockwise: false).ToImage();
        anticlockwise.Representation.ShouldBe(ImageRepresentation.Native);
        anticlockwise[0].Pixels.View.Span.SequenceEqual(anticlockwiseWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void FlipHorizontal_OnAHalfBlockWidth_ConvertsInsteadOfInventingChroma()
    {
        // 15 pixels of 4:2:0 is seven whole chroma blocks and half of an eighth. Reversing the blocks would move
        // that half block to the other edge, so the surface run stops there and the chain converts once: the flip
        // then happens on pixels, where it is defined.
        using var odd = Planar420(15, 8);
        using var native = Image.FromSurface(odd, NativeOptions());
        using var working = Image.FromSurface(odd, WorkingOptions());

        using var fromNative = native.Pipe().FlipHorizontal().ToImage();
        using var fromWorking = working.Pipe().FlipHorizontal().ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Working);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();

        // 14 is even but not a multiple of four: seven blocks, and reversing seven blocks is exact.
        using var even = Planar420(14, 8);
        using var evenImage = Image.FromSurface(even, NativeOptions());
        using var flipped = evenImage.Pipe().FlipHorizontal().ToImage();
        flipped.Representation.ShouldBe(ImageRepresentation.Native);
        flipped.Width.ShouldBe(14);
    }

    [Fact]
    public void AWholeChainOfLayoutBlindSteps_StaysNative()
    {
        using var source = Planar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = native.Pipe()
            .Crop(new ImageRect(0, 0, 16, 8))
            .FlipHorizontal()
            .FlipVertical()
            .Rotate180()
            .ToImage();
        using var fromWorking = working.Pipe()
            .Crop(new ImageRect(0, 0, 16, 8))
            .FlipHorizontal()
            .FlipVertical()
            .Rotate180()
            .ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Native);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void Resize_OnANativeFrame_MatchesAPlaneByPlaneReference()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());

        using var resized = image.Pipe().Resize(10, 6, Resampler.Bicubic).ToImage();

        resized.Representation.ShouldBe(ImageRepresentation.Native);
        resized.Width.ShouldBe(10);
        resized.Height.ShouldBe(6);
        var surface = resized.Surface!;
        surface.Descriptor.Planes[0].Width.ShouldBe(10);
        surface.Descriptor.Planes[1].Width.ShouldBe(5);
        surface.Descriptor.Planes[1].Height.ShouldBe(3);

        // The reference is the same filter applied as a direct two-dimensional convolution: no bands, no scratch,
        // no reuse of a horizontal row between destination rows. It is the structure that is being checked.
        var luma = ReferenceResize(source.Planes[0].Span, Width, Height, 10, 6, Resampler.Bicubic);
        surface.Planes[0].Span.SequenceEqual(luma).ShouldBeTrue();
    }

    [Fact]
    public void ResizeByOne_OnANativeFrame_IsByteIdentical()
    {
        using var source = Planar420();
        using var image = Image.FromSurface(source, NativeOptions());

        using var resized = image.Pipe().Resize(Width, Height, Resampler.Bicubic).ToImage();

        resized.Representation.ShouldBe(ImageRepresentation.Native);
        var planes = resized.Surface!.Planes;
        for (var i = 0; i < planes.Count; i++)
            planes[i].Span.SequenceEqual(source.Planes[i].Span).ShouldBeTrue($"plane {i} changed");
    }

    [Fact]
    public void ALaterStepTheLayoutCannotExpress_ConvertsTheCroppedFrameNotTheWholeOne()
    {
        // The crop runs on the surface, so the import converts 8x8 rather than the 16x8 the decoder produced. The
        // largest single rent is the proof: a whole-frame conversion would ask for 16x8x4 = 512 bytes.
        using var source = SemiPlanar420();
        using var image = Image.FromSurface(source, NativeOptions());
        var pool = new CountingPool();

        using var resized = image.Pipe(pool).Crop(new ImageRect(0, 0, 8, 8)).Resize(4, 4).ToImage();

        resized.Representation.ShouldBe(ImageRepresentation.Working);
        resized.Width.ShouldBe(4);
        pool.MaxRent.ShouldBeLessThan(Width * Height * 4);
    }

    [Fact]
    public void Resize_OnASemiPlanarFrame_ConvertsFirst_AndMatchesTheWorkingPath()
    {
        // An interleaved chroma pair carries two samples per position; resampling it as one channel would move Cb
        // into Cr's place. The plan stops the surface run there, so the chain converts once and resizes pixels.
        using var source = SemiPlanar420();
        using var native = Image.FromSurface(source, NativeOptions());
        using var working = Image.FromSurface(source, WorkingOptions());

        using var fromNative = native.Pipe().Resize(8, 4).ToImage();
        using var fromWorking = working.Pipe().Resize(8, 4).ToImage();

        fromNative.Representation.ShouldBe(ImageRepresentation.Working);
        fromNative[0].Pixels.View.Span.SequenceEqual(fromWorking[0].Pixels.View.Span).ShouldBeTrue();
    }

    [Fact]
    public void ThePlanPutsTheSurfaceRunBeforeTheImport()
    {
        // A crop the layout can express runs on the surface; the step after it needs pixels, so the import lands
        // between them. This is the decision the entry no longer makes.
        using var source = Planar420();
        var recipe = new PipelineRecipeBuilder()
            .Append(GeometrySteps.Crop(new ImageRect(4, 2, 8, 4)))
            .Append(PlanOps.Brightness(0.1f))
            .Build();

        var compiled = Compile(recipe, source.Descriptor);

        compiled.Surface.Steps.Count.ShouldBe(1);
        compiled.Surface.Steps[0].Descriptor.Width.ShouldBe(8);
        compiled.Surface.Steps[0].Descriptor.Layout.ShouldBe(ImageLayout.Planar);
        compiled.Surface.ImportTarget.ShouldBe(WorkingFormat.Rgba8);
        compiled.Sections[0].Kind.ShouldBe(CompiledSectionKind.Surface);

        var timeline = PlanExplanation.From(compiled).Representation;
        timeline.Select(stage => stage.Kind).ShouldBe(
            [PlanRepresentationStageKind.Surface, PlanRepresentationStageKind.Import,
             PlanRepresentationStageKind.Working]);
        timeline[0].RecipeIndex.ShouldBe(0);
        timeline[1].RecipeIndex.ShouldBe(1);
        timeline[1].StepCount.ShouldBe(0);
        timeline[1].Format.ShouldBe(WorkingFormat.Rgba8);
        timeline[2].RecipeIndex.ShouldBe(1);
        timeline[2].StepCount.ShouldBe(1);
    }

    [Fact]
    public void AStepTheLayoutCannotExpressEndsTheSurfaceRun()
    {
        // The refusal is a property of the step, not of the request: the crop still runs on the surface, and the
        // resize converts first instead of failing the whole chain.
        using var source = SemiPlanar420();
        var recipe = new PipelineRecipeBuilder()
            .Append(GeometrySteps.Crop(new ImageRect(0, 0, 8, 8)))
            .Append(GeometrySteps.Resize(4, 4, Resampler.Bicubic))
            .Build();

        var compiled = Compile(recipe, source.Descriptor);

        compiled.Surface.Steps.Count.ShouldBe(1);
        compiled.Surface.ImportTarget.ShouldNotBeNull();
        compiled.Surface.ImportReason.ShouldNotBeNull();
        compiled.Surface.ImportReason!.ShouldContain("samples per group", Case.Insensitive);
    }

    [Fact]
    public void AChainTheSurfaceCoversEntirelyHasNoImport()
    {
        using var source = Planar420();
        var recipe = new PipelineRecipeBuilder()
            .Append(GeometrySteps.Crop(new ImageRect(4, 2, 8, 4)))
            .Append(GeometrySteps.FlipHorizontal())
            .Build();

        var compiled = Compile(recipe, source.Descriptor);

        compiled.Surface.Steps.Count.ShouldBe(2);
        compiled.Surface.ImportTarget.ShouldBeNull();
        PlanExplanation.From(compiled).Representation.ShouldAllBe(stage =>
            stage.Kind == PlanRepresentationStageKind.Surface);
    }

    [Fact]
    public void ANativeSourceWithNoSurfaceStepsStillChargesTheImport()
    {
        // The shape a batch compiles: no geometry to run on the surface, so every step is a working step, but
        // the source is still a decoder surface. The import has to appear in the plan and in the budget, or
        // MaxWorkingBytes is short by one surface plus the frame it converts into.
        using var source = Planar420();
        var recipe = new PipelineRecipeBuilder().Append(PlanOps.Invert()).Build();

        var compiled = Compile(recipe, source.Descriptor);

        compiled.Surface.Steps.ShouldBeEmpty();
        compiled.Surface.ImportTarget.ShouldBe(WorkingFormat.Rgba8);
        compiled.Surface.ImportReason.ShouldBeNull("the first step needs pixels; no surface step was refused");
        compiled.Workspace.Terms.ShouldContain(term => term.Kind == WorkspaceTermKind.SurfaceFrame
            && term.Bytes >= source.Length);
        PlanExplanation.From(compiled).Representation.Select(stage => stage.Kind).ShouldBe(
            [PlanRepresentationStageKind.Import, PlanRepresentationStageKind.Working]);
    }

    [Fact]
    public void TheSurfaceRunIsNotChargedAsWorkingFrames()
    {
        // The surface steps copy planes; they never allocate a working frame pair. Replaying them through the
        // frame estimator would charge that pair anyway — 32 KiB for a 64x64 RGBA pair against 6 KiB of planes —
        // and map their geometry onto a frame that already has it applied.
        using var source = Planar420();
        var recipe = new PipelineRecipeBuilder()
            .Append(GeometrySteps.Resize(64, 64, Resampler.Nearest))
            .Build();

        var compiled = Compile(recipe, source.Descriptor);

        compiled.Surface.Steps.Count.ShouldBe(1);
        compiled.Surface.ImportTarget.ShouldBeNull();
        compiled.Workspace.Terms.ShouldNotContain(term => term.Kind == WorkspaceTermKind.SectionTransition,
            "a surface step allocates planes, not the working input+output pair");

        // A chain the surface covers entirely holds one surface pair and nothing else.
        var surfaceTerm = compiled.Workspace.Terms.Single(term => term.Kind == WorkspaceTermKind.SurfaceFrame);
        compiled.Workspace.BoundedBytes.ShouldBe(surfaceTerm.Bytes);
    }

    private static CompiledExecutionPlan Compile(PipelineRecipe recipe, ImageDescriptor surface) =>
        PipelineCompiler.Compile(recipe, new CompileOptions
        {
            SourceWidth = surface.Width,
            SourceHeight = surface.Height,
            SourceFormat = WorkingFormat.Rgba8,
            SourceSurface = surface,
        });

    /// <summary>The same filter as a direct 2-D convolution over one plane, in tap order.</summary>
    private static byte[] ReferenceResize(ReadOnlySpan<byte> plane, int sourceWidth, int sourceHeight,
        int width, int height, Resampler resampler)
    {
        var weightsX = WeightTable.Build(sourceWidth, width, resampler);
        var weightsY = WeightTable.Build(sourceHeight, height, resampler);
        var destination = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                float sum = 0f;
                for (var ky = 0; ky < weightsY.Taps; ky++)
                {
                    var sy = Math.Clamp(weightsY.Starts[y] + ky, 0, sourceHeight - 1);
                    float row = 0f;
                    for (var kx = 0; kx < weightsX.Taps; kx++)
                    {
                        var sx = Math.Clamp(weightsX.Starts[x] + kx, 0, sourceWidth - 1);
                        row += weightsX.Weights[(x * weightsX.Taps) + kx] * plane[(sy * sourceWidth) + sx];
                    }

                    sum += weightsY.Weights[(y * weightsY.Taps) + ky] * row;
                }

                destination[(y * width) + x] = (byte)Math.Clamp((int)(sum + 0.5f), 0, 255);
            }
        }

        return destination;
    }

    /// <summary>A 16x8 NV12 surface: full-size luma, then one interleaved chroma plane.</summary>
    private static PixelSurface SemiPlanar420()
    {
        var luma = Format;
        var chroma = new PixelFormatDescriptor(ColorModel.YCbCr, ComponentOrder.CbCr, SampleType.UInt8, 8, 8);
        var descriptor = new ImageDescriptor(Width, Height, ImageLayout.SemiPlanar, luma,
            [
                new PlaneDescriptor(PlaneRole.Luma, luma, Width, Height),
                new PlaneDescriptor(PlaneRole.ChromaCb, chroma, Width / 2, Height / 2, offset: Width * Height,
                    subsamplingX: 2, subsamplingY: 2),
            ], Color);

        var bytes = new byte[Width * Height + 2 * (Width / 2) * (Height / 2)];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                bytes[(y * Width) + x] = Luma(x, y);
        for (var y = 0; y < Height / 2; y++)
            for (var g = 0; g < Width / 2; g++)
            {
                var at = Width * Height + ((y * (Width / 2)) + g) * 2;
                bytes[at] = Cb(g, y);
                bytes[at + 1] = Cr(g, y);
            }

        var lease = PixelLease.Own(ArrayPixelPool.Shared.Rent(bytes.Length));
        bytes.AsSpan().CopyTo(lease.WritableMemory.Span);
        return PixelSurface.Create(descriptor, lease);
    }
}
