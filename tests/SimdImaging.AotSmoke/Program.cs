using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Geometry;
using Sdcb.SimdCodecs.Tiff;

// Prints the tier first so run.sh can prove the AOT build actually kept its vector paths:
// ILC folds IsHardwareAccelerated to false against a lower baseline, which would make a green
// run meaningless.
Console.WriteLine($"tier avx512={Vector512.IsHardwareAccelerated} avx2={Vector256.IsHardwareAccelerated} v128={Vector128.IsHardwareAccelerated} runtime={RuntimeInformation.FrameworkDescription}");
Console.WriteLine($"dynamic-code-supported={RuntimeFeature.IsDynamicCodeSupported}");

// A real multi-worker halo chain: small smoke fixtures cannot enter the shared-window schedule.
using (var sharedSource = Image.Create(3840, 1080, WorkingFormat.Rgba8))
{
    var bytes = sharedSource.WritablePixels;
    for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((i * 29 + i / 97) & 255);
    var sharedPlan = new ProcessingPlan { BandRows = 48 };
    for (var i = 0; i < 4; i++)
        sharedPlan.Add(PlanOps.BoxBlur(2)).Add(PlanOps.Invert()).Add(PlanOps.Grayscale());
    using var sharedResult = sharedSource.ApplyWithOptions(sharedPlan,
        new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 16 });
    using var sharedReference = sharedSource.ApplyWithOptions(sharedPlan,
        new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
    if (!sharedResult.WritablePixels.SequenceEqual(sharedReference.WritablePixels))
        throw new InvalidOperationException("Shared worker windows changed the stepwise output.");
    Console.WriteLine($"fusion.shared-windows sha={Hash(sharedResult.WritablePixels)}");
}

// Stage-owned rings survive many short blocks, including widths larger than a direct-call strip.
foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
{
    using var cachedSource = Image.Create(577, 73, format);
    var cacheBytes = cachedSource.WritablePixels;
    for (var i = 0; i < cacheBytes.Length; i++) cacheBytes[i] = (byte)((i * 29 + i / 97) & 255);
    if (format == WorkingFormat.Rgba32F)
    {
        var samples = MemoryMarshal.Cast<byte, float>(cacheBytes);
        for (var i = 0; i < samples.Length; i++) samples[i] = ((i * 37 + i / 71) & 255) / 255f;
    }
    using (var gradient = cachedSource.Pipe().Brightness(0.13f).ToImage())
    {
        var cachedPlan = new ProcessingPlan { BandRows = 7 };
        for (var i = 0; i < 3; i++)
            cachedPlan.Add(PlanOps.GaussianBlur(1)).Add(PlanOps.BoxBlur(2)).Add(PlanOps.Invert());
        using var cachedResult = gradient.ApplyWithOptions(cachedPlan,
            new ExecuteOptions { MaxDegreeOfParallelism = 1 });
        using var cachedReference = gradient.ApplyWithOptions(cachedPlan,
            new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
        if (!cachedResult.WritablePixels.SequenceEqual(cachedReference.WritablePixels))
            throw new InvalidOperationException("Stage-owned separable rings changed the reference bytes.");
        Console.WriteLine($"fusion.stage-cache.{format} sha={Hash(cachedResult.WritablePixels)}");
    }
}

// A caller-specified block can exceed the entire source. Every working format must retain the real edge.
foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
{
    using var tiny = Image.Create(8, 2, format);
    tiny.Fill(new RgbaColor(37, 83, 159, 211));
    var tinyPlan = new ProcessingPlan { BandRows = 64 };
    for (var i = 0; i < 3; i++) tinyPlan.Add(PlanOps.GaussianBlur(1)).Add(PlanOps.Invert());
    using var actual = tiny.ApplyWithOptions(tinyPlan,
        new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 });
    using var expected = tiny.ApplyWithOptions(tinyPlan,
        new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
    if (!actual.WritablePixels.SequenceEqual(expected.WritablePixels))
        throw new InvalidOperationException("A block taller than the source changed its boundary pixels.");
    Console.WriteLine($"fusion.short.{format} sha={Hash(actual.WritablePixels)}");
}

// Crossing the halo budget must reuse the owned frame without changing boundary pixels.
foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
{
    using var reuseSource = Image.Create(1024, 1024, format);
    if (format == WorkingFormat.Rgba32F)
    {
        var values = MemoryMarshal.Cast<byte, float>(reuseSource.WritablePixels);
        for (var i = 0; i < values.Length; i++) values[i] = (i % 257) / 256f;
    }
    else
        for (var i = 0; i < reuseSource.WritablePixels.Length; i++)
            reuseSource.WritablePixels[i] = (byte)((i * 37 + i / 19) & 255);
    var reusePlan = new ProcessingPlan { BandRows = 64 };
    for (var i = 0; i < 20; i++)
        reusePlan.Add(PlanOps.BoxBlur(3)).Add(PlanOps.Grayscale());
    using var reused = reuseSource.ApplyWithOptions(reusePlan,
        new ExecuteOptions { MaxDegreeOfParallelism = 7 });
    using var reference = reuseSource.ApplyWithOptions(reusePlan,
        new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
    if (!reused.WritablePixels.SequenceEqual(reference.WritablePixels))
        throw new InvalidOperationException("Owned frame reuse changed the stepwise output.");
    Console.WriteLine($"fusion.owned.{format} sha={Hash(reused.WritablePixels)}");
}

// A small owned point segment needs collaborators even though it carries no halo.
using (var zeroSource = Image.Create(193, 127, WorkingFormat.Rgba8))
{
    for (var i = 0; i < zeroSource.WritablePixels.Length; i++)
        zeroSource.WritablePixels[i] = (byte)((i * 11 + i / 17) & 255);
    var zeroPlan = new ProcessingPlan { BandRows = 33 }.Add(PlanOps.Equalize())
        .Add(PlanOps.Brightness(0.1f)).Add(PlanOps.Grayscale()).Add(PlanOps.Invert());
    using var actual = zeroSource.ApplyWithOptions(zeroPlan,
        new ExecuteOptions { MaxDegreeOfParallelism = 16 });
    using var expected = zeroSource.ApplyWithOptions(zeroPlan,
        new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
    if (!actual.WritablePixels.SequenceEqual(expected.WritablePixels))
        throw new InvalidOperationException("Owned zero-halo collaborators changed the output.");
    Console.WriteLine($"fusion.owned.zero sha={Hash(actual.WritablePixels)}");
}

const int Width = 64;
const int Height = 48;

using var image = Image.Create(Width, Height, WorkingFormat.Rgba8);
var pixels = image.WritablePixels;
for (var i = 0; i < pixels.Length; i++)
    pixels[i] = (byte)((i * 37 + 11) & 0xFF);

var png = Image.Encode(image, ContainerFormat.Png);
Console.WriteLine($"png.bytes={png.Length} sha={Hash(png)}");

using (var decoded = Image.Load(png))
{
    decoded.Width.ShouldBe(Width);
    Console.WriteLine($"png.pixels sha={Hash(decoded.WritablePixels)}");
}

var jpeg = Image.Encode(image, ContainerFormat.Jpeg, new SaveOptions { JpegQuality = 90 });
Console.WriteLine($"jpeg.bytes={jpeg.Length} sha={Hash(jpeg)}");

using (var decoded = Image.Load(jpeg))
    Console.WriteLine($"jpeg.pixels sha={Hash(decoded.WritablePixels)}");

// The opt-in native entry, under ILC: the load keeps the decoder's surface and the first read converts it
// through the same boundary `FromSurface` uses, so these two hashes prove the deferred conversion and the
// plan's import head survived trimming and kept the working bytes.
using (var native = Image.Load(png, new LoadOptions { Representation = ImageRepresentation.Native }))
{
    if (native.Representation != ImageRepresentation.Native || native.Surface is null)
        throw new InvalidOperationException("A native load did not keep its decoder surface.");

    Console.WriteLine($"import.native sha={Hash(native.WritablePixels)}");
    if (native.Representation != ImageRepresentation.Working)
        throw new InvalidOperationException("Reading a native frame's pixels did not convert it.");

    using var again = Image.Load(png, new LoadOptions { Representation = ImageRepresentation.Native });
    using var piped = again.Pipe().Contrast(1.1f).ToImage();
    Console.WriteLine($"import.native.plan sha={Hash(piped.WritablePixels)}");
}

// The native-surface boundary, under ILC: an external frame is imported through the row mapping instead of a
// decoder, so the hash here is the only proof that the mapping survived trimming.
{
    var packed = new byte[Width * Height * 4];
    if (!image[0].Pixels.TryCopyTo(packed, 0, PixelFormatDescriptor.Rgba8))
        throw new InvalidOperationException("The working buffer did not fit the packed surface.");

    var packedFormat = PixelFormatDescriptor.Rgba8;
    using var packedSurface = PixelSurface.Create(
        new ImageDescriptor(Width, Height, ImageLayout.Packed, packedFormat,
            [new PlaneDescriptor(PlaneRole.Color, packedFormat, Width, Height)], MediaColorInfo.AssumedSrgb),
        PixelLease.Borrow((Memory<byte>)packed));

    using var imported = Image.FromSurface(packedSurface);
    if (!imported.WritablePixels.SequenceEqual(image.WritablePixels))
        throw new InvalidOperationException("A packed surface did not round trip through the import boundary.");
    Console.WriteLine($"import.surface sha={Hash(imported.WritablePixels)}");

    // The outbound twin, in the same ILC run: write a described surface at its own row stride and read the
    // same bytes back. A trimmed row writer that silently changed a component order fails this hash.
    var exported = new byte[(Width * 4 + 8) * Height];
    using var exportSurface = PixelSurface.Create(
        new ImageDescriptor(Width, Height, ImageLayout.Packed, packedFormat,
            [new PlaneDescriptor(PlaneRole.Color, packedFormat, Width, Height, rowStride: Width * 4 + 8)],
            MediaColorInfo.AssumedSrgb),
        PixelLease.Borrow((Memory<byte>)exported));
    imported.CopyTo(exportSurface);
    if (!exported.AsSpan(0, Width * 4).SequenceEqual(packed.AsSpan(0, Width * 4)))
        throw new InvalidOperationException("The export boundary wrote the wrong pixels.");
    Console.WriteLine($"export.surface sha={Hash(exported)}");

    // YCbCr export under ILC: 4:2:0 limited-range planar, then back through the import path. The hash pins the
    // matrix, the range and the chroma averaging together — a trimmed float path that changed one constant
    // fails it, and the round trip proves the two directions still describe one layout.
    {
        var outFormat = PixelFormatDescriptor.YCbCr(8);
        var outChromaWidth = Width / 2;
        var outChromaHeight = Height / 2;
        var outLumaBytes = Width * Height;
        var outChromaBytes = outChromaWidth * outChromaHeight;
        var outYuvBytes = new byte[outLumaBytes + 2 * outChromaBytes];
        var outYuvColor = new MediaColorInfo(ColorSignalling.Signalled, MediaColorPrimaries.Bt709,
            SampleTransferCurve.Srgb, MediaMatrixCoefficients.Bt709, fullRange: false);
        using var outYuvSurface = PixelSurface.Create(
            new ImageDescriptor(Width, Height, ImageLayout.Planar, outFormat,
                [
                    new PlaneDescriptor(PlaneRole.Luma, outFormat, Width, Height),
                    new PlaneDescriptor(PlaneRole.ChromaCb, outFormat, outChromaWidth, outChromaHeight,
                        offset: outLumaBytes, subsamplingX: 2, subsamplingY: 2),
                    new PlaneDescriptor(PlaneRole.ChromaCr, outFormat, outChromaWidth, outChromaHeight,
                        offset: outLumaBytes + outChromaBytes, subsamplingX: 2, subsamplingY: 2),
                ],
                outYuvColor),
            PixelLease.Borrow((Memory<byte>)outYuvBytes));

        imported.CopyTo(outYuvSurface, ConversionPolicy.AllowChromaResample);
        using var roundTripped = Image.FromSurface(outYuvSurface,
            new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });
        Console.WriteLine($"export.yuv sha={Hash(outYuvBytes)}");
        Console.WriteLine($"export.yuv.roundtrip sha={Hash(roundTripped.WritablePixels)}");
    }

    // Packed 4:2:2 under ILC: one plane of Y Cb Y Cr groups, written through the same layout the reader uses and
    // then read back. The luma write is strided (every other sample of the group), so a trimmed path that lost
    // the component stride would still produce plausible bytes — the hash and the round trip are what notice.
    // The round trip equals the 4:2:0 one because this test image is vertically constant (the pattern steps by 37
    // and a row is 256 bytes, so 37 × 256 ≡ 0 mod 256): chroma averaged over 2×2 and over 2×1 are the same picture
    // here. The group hash above is the one that pins the packed layout.
    {
        var yuy2 = PixelFormatDescriptor.Yuv422(ComponentOrder.Yuyv, 8);
        var groupBytes = new byte[Width * Height * 2];
        using var groupSurface = PixelSurface.Create(
            new ImageDescriptor(Width, Height, ImageLayout.Packed, yuy2,
                [new PlaneDescriptor(PlaneRole.Color, yuy2, Width / 2, Height, subsamplingX: 2)],
                new MediaColorInfo(ColorSignalling.Signalled, MediaColorPrimaries.Bt709,
                    SampleTransferCurve.Srgb, MediaMatrixCoefficients.Bt709, fullRange: false)),
            PixelLease.Borrow((Memory<byte>)groupBytes));

        imported.CopyTo(groupSurface, ConversionPolicy.AllowChromaResample);
        using var back = Image.FromSurface(groupSurface,
            new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });
        Console.WriteLine($"export.yuy2 sha={Hash(groupBytes)}");
        Console.WriteLine($"export.yuy2.roundtrip sha={Hash(back.WritablePixels)}");
    }

    // Batch and frame orchestration under ILC: both compile one plan and reuse it, so their hashes prove the
    // shared-plan path trims to the same bytes as the single-image path. The batch output must equal the
    // single-image pipeline byte for byte; the frame run must equal it too, with timing preserved.
    {
        using var second = Image.Create(Width, Height, WorkingFormat.Rgba8);
        var secondPixels = second.WritablePixels;
        for (var i = 0; i < secondPixels.Length; i++)
            secondPixels[i] = (byte)((i * 19 + 5) & 0xFF);

        using var batch = ImageBatch.Create([image, second]);
        batch.Contrast(1.2f).GaussianBlur(1f);
        var batchResult = batch.Run();
        if (batchResult.Failures.Count != 0 || batchResult.Images.Count != 2)
            throw new InvalidOperationException("The batch did not run both images cleanly.");
        using var batchExpected = image.Pipe().Contrast(1.2f).GaussianBlur(1f).ToImage();
        if (!batchResult.Images[0].WritablePixels.SequenceEqual(batchExpected.WritablePixels))
            throw new InvalidOperationException("The batch path differs from the single-image path.");
        Console.WriteLine($"batch.run sha={Hash(batchResult.Images[0].WritablePixels)}");
        foreach (var result in batchResult.Images)
            result.Dispose();
    }

    {
        var frameBytes = new byte[Width * Height * 4];
        image[0].Pixels.TryCopyTo(frameBytes, 0, PixelFormatDescriptor.Rgba8);
        var frameFormat = PixelFormatDescriptor.Rgba8;
        var frameDescriptor = new ImageDescriptor(Width, Height, ImageLayout.Packed, frameFormat,
            [new PlaneDescriptor(PlaneRole.Color, frameFormat, Width, Height)], MediaColorInfo.AssumedSrgb);

        static async IAsyncEnumerable<MediaFrame> OneFrame(
            ImageDescriptor descriptor, byte[] bytes, TimeBase timeBase)
        {
            await Task.Yield();
            yield return new MediaFrame(
                PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)bytes)), timeBase, 0, 3000);
        }

        var frameHashes = new List<byte[]>();
        using var sequence = FrameSequence.Create();
        sequence.Contrast(1.2f).GaussianBlur(1f);
        // Synchronous wait keeps top-level Main synchronous: an `await` here would turn the whole program into
        // an async state machine and invalidate the Span locals the earlier surface checks rely on.
        var report = sequence.RunAsync(
            OneFrame(frameDescriptor, frameBytes, new TimeBase(1, 90_000)),
            frame =>
            {
                if (frame.Pts != 0 || frame.Duration != 3000 || frame.TimeBase != new TimeBase(1, 90_000))
                    throw new InvalidOperationException("The frame run did not preserve time semantics.");
                frameHashes.Add(frame.Image.WritablePixels.ToArray());
                return ValueTask.CompletedTask;
            }).GetAwaiter().GetResult();
        if (report.Processed != 1)
            throw new InvalidOperationException("The frame run did not process the single frame.");
        using var frameExpected = image.Pipe().Contrast(1.2f).GaussianBlur(1f).ToImage();
        if (!frameHashes[0].AsSpan().SequenceEqual(frameExpected.WritablePixels))
            throw new InvalidOperationException("The frame path differs from the single-image path.");
        Console.WriteLine($"frame.run sha={Hash(frameHashes[0])}");
    }

    var yuvFormat = PixelFormatDescriptor.YCbCr(8);
    var chromaWidth = Width / 2;
    var chromaHeight = Height / 2;
    var planar = new byte[Width * Height + 2 * chromaWidth * chromaHeight];
    for (var i = 0; i < planar.Length; i++)
        planar[i] = (byte)((i * 53 + 7) & 0xFF);

    using var yuvSurface = PixelSurface.Create(
        new ImageDescriptor(Width, Height, ImageLayout.Planar, yuvFormat,
            [
                new PlaneDescriptor(PlaneRole.Luma, yuvFormat, Width, Height),
                new PlaneDescriptor(PlaneRole.ChromaCb, yuvFormat, chromaWidth, chromaHeight,
                    offset: Width * Height, subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, yuvFormat, chromaWidth, chromaHeight,
                    offset: Width * Height + chromaWidth * chromaHeight, subsamplingX: 2, subsamplingY: 2),
            ],
            new MediaColorInfo(ColorSignalling.Signalled, MediaColorPrimaries.Bt709,
                SampleTransferCurve.Srgb, MediaMatrixCoefficients.Bt709, fullRange: true)),
        PixelLease.Borrow((Memory<byte>)planar));

    using var yuvImage = Image.FromSurface(yuvSurface,
        new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });
    Console.WriteLine($"import.planar sha={Hash(yuvImage.WritablePixels)}");

    // A crop that never converts: the same planar surface kept native, cut on the subsampling grid, hashed both
    // as surface bytes and as the pixels its first read produces. A trimmed surface path that lost a plane, a
    // stride or the colour tag fails one of the two.
    using (var nativePlanar = Image.FromSurface(yuvSurface, new SurfaceImportOptions
           {
               Representation = ImageRepresentation.Native,
               Conversion = ConversionPolicy.AllowChromaResample,
           }))
    {
        using var cropped = nativePlanar.Pipe().Crop(new ImageRect(8, 4, 32, 24)).ToImage();
        if (cropped.Representation != ImageRepresentation.Native || cropped.Surface is null)
            throw new InvalidOperationException("A crop of a native frame converted it.");
        Console.WriteLine($"crop.native.surface sha={HashPlanes(cropped.Surface)}");
        Console.WriteLine($"crop.native sha={Hash(cropped.WritablePixels)}");

        // The rest of the surface geometry, each hash covering both the plane bytes and the pixels they convert
        // to: a trimmed group-reversal, luma swap or resampling table shows up as one of them moving.
        using var flipped = nativePlanar.Pipe().FlipHorizontal().ToImage();
        if (flipped.Representation != ImageRepresentation.Native || flipped.Surface is null)
            throw new InvalidOperationException("A flip of a native frame converted it.");
        Console.WriteLine($"flip.native.surface sha={HashPlanes(flipped.Surface)}");
        Console.WriteLine($"flip.native sha={Hash(flipped.WritablePixels)}");

        using var rotated = nativePlanar.Pipe().Rotate90().ToImage();
        Console.WriteLine($"rotate.native.surface sha={HashPlanes(rotated.Surface!)}");
        Console.WriteLine($"rotate.native sha={Hash(rotated.WritablePixels)}");

        using var scaled = nativePlanar.Pipe().Resize(48, 32, Resampler.Bicubic).ToImage();
        if (scaled.Width != 48 || scaled.Height != 32 || scaled.Surface is null)
            throw new InvalidOperationException("A resize of a native frame did not keep its surface.");
        Console.WriteLine($"resize.native.surface sha={HashPlanes(scaled.Surface)}");
        Console.WriteLine($"resize.native sha={Hash(scaled.WritablePixels)}");
    }

    // And the interleaved variant: same pixels presented as an NV12 pair, proving the component stride in
    // YuvLayout survived trimming.
    var semiFormat = PixelFormatDescriptor.YCbCr(8);
    var semiChroma = new PixelFormatDescriptor(
        ColorModel.YCbCr, ComponentOrder.CbCr, SampleType.UInt8, 8, 8);
    var semiBytes = new byte[planar.Length];
    for (var i = 0; i < Width * Height; i++)
        semiBytes[i] = planar[i];
    for (var i = 0; i < chromaWidth * chromaHeight; i++)
    {
        semiBytes[Width * Height + i * 2] = planar[Width * Height + i];
        semiBytes[Width * Height + i * 2 + 1] =
            planar[Width * Height + chromaWidth * chromaHeight + i];
    }

    using var semiSurface = PixelSurface.Create(
        new ImageDescriptor(Width, Height, ImageLayout.SemiPlanar, semiFormat,
            [
                new PlaneDescriptor(PlaneRole.Luma, semiFormat, Width, Height),
                new PlaneDescriptor(PlaneRole.ChromaCb, semiChroma, chromaWidth, chromaHeight,
                    offset: Width * Height, subsamplingX: 2, subsamplingY: 2),
            ],
            new MediaColorInfo(ColorSignalling.Signalled, MediaColorPrimaries.Bt709,
                SampleTransferCurve.Srgb, MediaMatrixCoefficients.Bt709, fullRange: true)),
        PixelLease.Borrow((Memory<byte>)semiBytes));

    using var semiImage = Image.FromSurface(semiSurface,
        new SurfaceImportOptions { Conversion = ConversionPolicy.AllowChromaResample });
    if (!semiImage.WritablePixels.SequenceEqual(yuvImage.WritablePixels))
        throw new InvalidOperationException("NV12 and planar YUV disagreed under ILC.");
    Console.WriteLine($"import.semiplanar sha={Hash(semiImage.WritablePixels)}");
}

// The band pump, under ILC: same bytes as the whole-image path, or the streaming claim is not a claim.
var streamPlan = new ProcessingPlan().Add(PlanOps.GaussianBlur(1f)).Add(PlanOps.Contrast(1.1f));
using (var streamSource = new MemoryStream(png))
using (var streamSink = new MemoryStream())
{
    var streamReport = ImageTranscode.From(streamSource).GaussianBlur(1f).Contrast(1.1f).Run(streamSink, ContainerFormat.Png);
    ((int)streamReport.Mode).ShouldBe((int)ProcessMode.Streamed);
    ((int)streamReport.Refusal).ShouldBe((int)StreamRefusal.None);
    using var streamExpected = image.Apply(streamPlan);
    var expectedBytes = Image.Encode(streamExpected, ContainerFormat.Png);
    if (!streamSink.ToArray().AsSpan().SequenceEqual(expectedBytes))
        throw new InvalidOperationException("Streamed output differs from the whole-image path.");
    Console.WriteLine($"stream.plan sha={Hash(streamSink.ToArray())}");
}

// The region path, under ILC: a rectangle of an in-memory source, and a rectangle of a TIFF, both compared with
// the whole-image path inside the entry so a green hash means the promise held.
var regionPlan = new ProcessingPlan().Add(PlanOps.GaussianBlur(1f)).Add(PlanOps.Contrast(1.1f));
var region = new ImageRect(11, 9, 20, 16);
using (var wholeRegion = image.Apply(regionPlan))
using (var expectedRegion = wholeRegion.Pipe().Crop(region).ToImage())
using (var actualRegion = Image.Create(region.Width, region.Height, WorkingFormat.Rgba8))
{
    var result = regionPlan.TryExecuteRegion(new SmokeRegionSource(image[0].Pixels.View), region,
        actualRegion[0].Pixels.View);
    ((int)result.Refusal).ShouldBe((int)RegionRefusal.None);
    if (!actualRegion.WritablePixels.SequenceEqual(expectedRegion.WritablePixels))
        throw new InvalidOperationException("The region run differs from the whole-image slice.");
    Console.WriteLine($"region.plan sha={Hash(actualRegion.WritablePixels)}");
}

using (var tiffBytes = new MemoryStream())
{
    // RGB24, not the Rgba32 this image holds: a 4-sample TIFF is refused by the region source, by design.
    var rgb = new byte[Width * Height * 3];
    for (var i = 0; i < Width * Height; i++)
    {
        rgb[i * 3] = pixels[i * 4];
        rgb[i * 3 + 1] = pixels[i * 4 + 1];
        rgb[i * 3 + 2] = pixels[i * 4 + 2];
    }

    tiffBytes.Write(ImageCodecs.Encode(rgb, Width, Height, PixelFormat.Rgb24, ImageFormat.Tiff,
        options: new TiffEncodeOptions { Page = new TiffPageOptions { RowsPerStrip = 8 } }));

    tiffBytes.Position = 0;
    using var fromRegion = ImageTranscode.From(tiffBytes).Region(region).GaussianBlur(1f).Contrast(1.1f).ToImage();
    tiffBytes.Position = 0;
    using var whole = Image.Load(tiffBytes.ToArray());
    using var applied = whole.Apply(regionPlan);
    using var expected = applied.Pipe().Crop(region).ToImage();
    if (!fromRegion.WritablePixels.SequenceEqual(expected.WritablePixels))
        throw new InvalidOperationException("The TIFF region run differs from the whole-image slice.");
    Console.WriteLine($"region.tiff sha={Hash(fromRegion.WritablePixels)}");

    tiffBytes.Position = 0;
    using var regionResized = ImageTranscode.From(tiffBytes).Region(region).Resize(15, 11).ToImage();
    using var cropResized = whole.Pipe().Crop(region).Resize(15, 11, Resampler.Bicubic).ToImage();
    if (!regionResized.WritablePixels.SequenceEqual(cropResized.WritablePixels))
        throw new InvalidOperationException("The region resize differs from crop then resize.");
    Console.WriteLine($"region.resize sha={Hash(regionResized.WritablePixels)}");

    tiffBytes.Position = 0;
    using var regionPlanResized = ImageTranscode.From(tiffBytes).Region(region).GaussianBlur(1f).Contrast(1.1f).Resize(15, 11).ToImage();
    tiffBytes.Position = 0;
    using var planWhole = Image.Load(tiffBytes.ToArray());
    using var planApplied = planWhole.Apply(regionPlan);
    using var planExpected = planApplied.Pipe().Crop(region).Resize(15, 11, Resampler.Bicubic).ToImage();
    if (!regionPlanResized.WritablePixels.SequenceEqual(planExpected.WritablePixels))
        throw new InvalidOperationException("The planned region resize differs from apply, crop, resize.");
    Console.WriteLine($"region.resizeplan sha={Hash(regionPlanResized.WritablePixels)}");
}

// The streaming resize, under ILC: a geometric operator inside the row model, byte-identical to Load -> Resize.
using (var resizeSource = new MemoryStream(png))
using (var resizeSink = new MemoryStream())
{
    var resizeReport = ImageTranscode.From(resizeSource).Resize(31, 23).Run(resizeSink, ContainerFormat.Png);
    resizeReport.Height.ShouldBe(23);
    using var resizeExpected = image.Pipe().Resize(31, 23, Resampler.Bicubic).ToImage();
    var resizeBytes = Image.Encode(resizeExpected, ContainerFormat.Png);
    if (!resizeSink.ToArray().AsSpan().SequenceEqual(resizeBytes))
        throw new InvalidOperationException("The streaming resize differs from the whole-image resize.");
    Console.WriteLine($"resize.stream sha={Hash(resizeSink.ToArray())}");
}

// Mixed/hidden RGB, odd dimensions and successive resizes must agree with streaming under every tier.
using (var planarInput = Image.Create(65, 49, WorkingFormat.Rgba8))
{
    var planarPixels = planarInput.WritablePixels;
    for (var i = 0; i < planarPixels.Length; i++) planarPixels[i] = (byte)((i * 71 + 29) & 255);
    for (var i = 3; i < planarPixels.Length; i += 4) planarPixels[i] = (byte)((i / 4 * 37) & 255);
    var planarPng = Image.Encode(planarInput, ContainerFormat.Png);
    foreach (var sampler in new[] { Resampler.Bilinear, Resampler.Bicubic })
    {
        foreach (var shape in new[] { (Width: 32, Height: 24, Name: "half"),
                     (Width: 43, Height: 31, Name: "shrink"), (Width: 129, Height: 97, Name: "up") })
        {
            using var resized = planarInput.Pipe().Resize(shape.Width, shape.Height, sampler).ToImage();
            Console.WriteLine($"resize.planar.{sampler}.{shape.Name} sha={Hash(resized.WritablePixels)}");
            using var inputRows = new MemoryStream(planarPng);
            using var outputRows = new MemoryStream();
            ImageTranscode.From(inputRows).Resize(shape.Width, shape.Height, sampler).Run(outputRows, ContainerFormat.Png);
            using var streamed = Image.Load(outputRows.ToArray());
            if (!streamed.WritablePixels.SequenceEqual(resized.WritablePixels))
                throw new InvalidOperationException("The mixed-alpha streaming output changed bytes.");
            Console.WriteLine($"resize.planar.{sampler}.{shape.Name}.stream sha={Hash(streamed.WritablePixels)}");
        }

        var second = sampler == Resampler.Bilinear ? Resampler.Bicubic : Resampler.Bilinear;
        using var chain = planarInput.Pipe().Invert().Resize(43, 31, sampler).Contrast(1.1f)
            .Resize(87, 65, second).Invert().ToImage();
        Console.WriteLine($"resize.planar.{sampler}.chain sha={Hash(chain.WritablePixels)}");
        using var chainInput = new MemoryStream(planarPng);
        using var chainOutput = new MemoryStream();
        var chainReport = ImageTranscode.From(chainInput).Invert().Resize(43, 31, sampler).Contrast(1.1f)
            .Resize(87, 65, second).Invert().Run(chainOutput, ContainerFormat.Png);
        using var chainStreamed = Image.Load(chainOutput.ToArray());
        if (chainReport.Mode != ProcessMode.Streamed || !chainStreamed.WritablePixels.SequenceEqual(chain.WritablePixels))
            throw new InvalidOperationException("The mixed-alpha resize chain changed bytes or stopped streaming.");
        Console.WriteLine($"resize.planar.{sampler}.chain.stream sha={Hash(chainStreamed.WritablePixels)}");
    }
}

// A same-size plan followed by the resize, still one pass.
using (var planResizeSource = new MemoryStream(png))
using (var planResizeSink = new MemoryStream())
{
    var resizePlan = new ProcessingPlan().Add(PlanOps.GaussianBlur(1f));
    var planReport = ImageTranscode.From(planResizeSource).GaussianBlur(1f).Resize(31, 23)
        .Run(planResizeSink, ContainerFormat.Png);
    planReport.Width.ShouldBe(31);
    using var planExpected = image.Pipe().GaussianBlur(1f).Resize(31, 23, Resampler.Bicubic).ToImage();
    var planBytes = Image.Encode(planExpected, ContainerFormat.Png);
    if (!planResizeSink.ToArray().AsSpan().SequenceEqual(planBytes))
        throw new InvalidOperationException("The planned streaming resize differs from the whole chain.");
    Console.WriteLine($"resize.plan sha={Hash(planResizeSink.ToArray())}");

    // The resize between two plans, still one pass.
    using var afterResizeSource = new MemoryStream(png);
    using var afterResizeSink = new MemoryStream();
    var afterPlan = new ProcessingPlan().Add(PlanOps.Contrast(1.05f));
    var afterReport = ImageTranscode.From(afterResizeSource).GaussianBlur(1f).Resize(31, 23).Contrast(1.05f)
        .Run(afterResizeSink, ContainerFormat.Png);
    afterReport.Width.ShouldBe(31);
    using var afterWhole = image.Apply(resizePlan);
    using var afterResized = afterWhole.Pipe().Resize(31, 23, Resampler.Bicubic).ToImage();
    using var afterExpected = afterResized.Apply(afterPlan);
    var afterBytes = Image.Encode(afterExpected, ContainerFormat.Png);
    if (!afterResizeSink.ToArray().AsSpan().SequenceEqual(afterBytes))
        throw new InvalidOperationException("The resize between two plans differs from apply, resize, apply.");
    Console.WriteLine($"resize.after sha={Hash(afterResizeSink.ToArray())}");
}

// A plan that ends with a size change, in memory: the same bytes as the steps then resize.
var planResize = new ProcessingPlan().Add(PlanOps.GaussianBlur(1f)).Resize(31, 23);
using (var planResizeImage = image.Apply(planResize))
{
    planResizeImage.Width.ShouldBe(31);
    using var planResizeExpectedFiltered = image.Apply(new ProcessingPlan().Add(PlanOps.GaussianBlur(1f)));
    using var planResizeExpected = planResizeExpectedFiltered.Pipe().Resize(31, 23).ToImage();
    if (!planResizeImage.WritablePixels.SequenceEqual(planResizeExpected.WritablePixels))
        throw new InvalidOperationException("A plan ending in a resize differs from the steps then resize.");
    Console.WriteLine($"plan.resize sha={Hash(planResizeImage.WritablePixels)}");
}

// The same bound row chain and terminal resampler must survive trimming together.
var physicalPlan = new ProcessingPlan { BandRows = 7 };
physicalPlan.Add(PlanOps.GaussianBlur(1f)).Add(PlanOps.BoxBlur(2)).Resize(31, 23, Resampler.Bicubic);
using (var direct = physicalPlan.ExecuteWithOptions(image[0].Pixels.View,
    new ExecuteOptions { MaxDegreeOfParallelism = 3 }, out _))
using (var compiledImage = image.ApplyWithOptions(physicalPlan,
    new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 }))
{
    if (!direct.View.Span.SequenceEqual(compiledImage.WritablePixels))
        throw new InvalidOperationException("The bound frame chain differs from serial execution.");
    Console.WriteLine($"plan.physical.resize sha={Hash(direct.View.Span)}");
}

// The file builder, under ILC: same chain, same bytes as the plan path.
using (var builderSource = new MemoryStream(png))
using (var builderSink = new MemoryStream())
{
    var builderReport = ImageTranscode.From(builderSource)
        .GaussianBlur(1f)
        .Resize(31, 23)
        .Run(builderSink, ContainerFormat.Png);
    builderReport.Width.ShouldBe(31);
    using var builderExpected = image.Pipe().GaussianBlur(1f).Resize(31, 23).ToImage();
    var builderBytes = Image.Encode(builderExpected, ContainerFormat.Png);
    if (!builderSink.ToArray().AsSpan().SequenceEqual(builderBytes))
        throw new InvalidOperationException("The file builder differs from the fluent chain.");
    Console.WriteLine($"file.builder sha={Hash(builderSink.ToArray())}");
}

// Row-local geometry inside the streaming chain, under ILC: crop, pad, flip, filter, resize, in that order.
using (var cropSource = new MemoryStream(png))
using (var cropSink = new MemoryStream())
{
    var cropRect = new ImageRect(10, 8, 40, 30);
    var padColor = new RgbaColor(20, 40, 60, 255);
    var cropReport = ImageTranscode.From(cropSource).Crop(cropRect).Pad(3, padColor).FlipHorizontal()
        .GaussianBlur(1f).Resize(21, 17).Run(cropSink, ContainerFormat.Png);
    cropReport.Width.ShouldBe(21);
    using var cropCropped = image.Pipe().Crop(cropRect).ToImage();
    using var cropPadded = cropCropped.Pipe().Pad(3, padColor).ToImage();
    using var cropFlipped = cropPadded.Pipe().FlipHorizontal().ToImage();
    using var cropFiltered = cropFlipped.Pipe().GaussianBlur(1f).ToImage();
    using var cropExpected = cropFiltered.Pipe().Resize(21, 17).ToImage();
    var cropBytes = Image.Encode(cropExpected, ContainerFormat.Png);
    if (!cropSink.ToArray().AsSpan().SequenceEqual(cropBytes))
        throw new InvalidOperationException("The streaming geometry chain differs from the in-memory one.");
    Console.WriteLine($"file.geometry sha={Hash(cropSink.ToArray())}");
}

using var wide = Image.Create(32, 24, WorkingFormat.Rgba16);
var widePixels = MemoryMarshal.Cast<byte, ushort>(wide.WritablePixels);
for (var i = 0; i < widePixels.Length; i++)
    widePixels[i] = (ushort)(i * 1031 + 13);

var png16 = Image.Encode(wide, ContainerFormat.Png);
Console.WriteLine($"png16.bytes={png16.Length} sha={Hash(png16)}");

using (var decoded = Image.Load(png16))
    Console.WriteLine($"png16.pixels sha={Hash(decoded.WritablePixels)}");

// Processing operators are in the smoke on purpose: float resampling must produce the same bytes
// under ILC as under the JIT, or "AOT output == JIT output" only covers the codec boundary.
using (var cropped = image.Pipe().Crop(new ImageRect(8, 6, 32, 24)).ToImage())
    Console.WriteLine($"crop sha={Hash(cropped.WritablePixels)}");

// Cover both branches of the Rgba8 row conversion and the shared horizontal row kernel.
using (var resized = image.Pipe().Resize(23, 17, Resampler.Bilinear).ToImage())
    Console.WriteLine($"resize.bilinear sha={Hash(resized.WritablePixels)}");
// Cross column-strip boundaries and worker slab boundaries under both AOT tiers.
foreach (var format in new[] { WorkingFormat.Rgba8, WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
{
    using var stripInput = Image.Create(1025, 29, format);
    var data = stripInput.WritablePixels;
    if (format == WorkingFormat.Rgba32F)
    {
        var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(data);
        for (var i = 0; i < values.Length; i++)
            values[i] = i % 4 == 3 ? (i % 12 == 3 ? 0f : 0.75f) : (i % 137 - 17) / 31f;
    }
    else
        for (var i = 0; i < data.Length; i++) data[i] = (byte)((i * 37 + 11) & 255);
    using var box = stripInput.Pipe().BoxBlur(5).ToImage();
    Console.WriteLine($"blur.columns.box.{format} sha={Hash(box.WritablePixels)}");
    using var gaussian = stripInput.Pipe().GaussianBlur(3f).ToImage();
    Console.WriteLine($"blur.columns.gaussian.{format} sha={Hash(gaussian.WritablePixels)}");
    using var compact = stripInput.Pipe().Invert().Brightness(0.125f).Contrast(1.25f).Gamma(1.1f).Posterize(11)
        .GaussianBlur(3f).BoxBlur(3).Resize(stripInput.Width / 2, 23, Resampler.Bicubic).ToImage();
    Console.WriteLine($"plan.compact.{format} sha={Hash(compact.WritablePixels)}");
    // A certified point chain runs in place without an intermediate pixel window. Its tables and
    // matrix kernels are shared by every tier and ILC; the odd width keeps the AVX2 tail overlap.
    var pointPlan = new ProcessingPlan { BandRows = 7 }
        .Add(PlanOps.Saturation(1.6f)).Add(PlanOps.Grayscale()).Add(PlanOps.Invert())
        .Add(PlanOps.Brightness(0.05f)).Add(PlanOps.Sepia(0.7f));
    using (var pointFused = stripInput.ApplyWithOptions(pointPlan,
        new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 }))
    using (var pointSteps = stripInput.ApplyWithOptions(pointPlan,
        new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 }))
    {
        if (!pointFused.WritablePixels.SequenceEqual(pointSteps.WritablePixels))
            throw new InvalidOperationException("The in-place point chain changed bytes.");
        Console.WriteLine($"point.inplace.{format} sha={Hash(pointFused.WritablePixels)}");
    }
    var costed = new ProcessingPlan().Add(PlanOps.GaussianBlur(4)).Add(PlanOps.BoxBlur(18))
        .Add(PlanOps.GaussianBlur(3)).Add(PlanOps.BoxBlur(12));
    using var partitioned = stripInput.ApplyWithOptions(costed, new ExecuteOptions { MaxDegreeOfParallelism = 5 });
    Console.WriteLine($"plan.costed.{format} sha={Hash(partitioned.WritablePixels)}");
    // A true 2:1 ratio exercises the shared interior phase as well as clamped endpoints.
    using var half = stripInput.Pipe().Crop(new ImageRect(0, 0, 1024, 28)).Resize(512, 14, Resampler.Bicubic).ToImage();
    Console.WriteLine($"resize.phase.{format} sha={Hash(half.WritablePixels)}");
    using var polyphase = stripInput.Pipe().Crop(new ImageRect(0, 0, 1023, 27)).Resize(511, 13, Resampler.Bicubic).ToImage();
    Console.WriteLine($"resize.polyphase.{format} sha={Hash(polyphase.WritablePixels)}");
    var chain = new ProcessingPlan { BandRows = 7 }.Add(PlanOps.GaussianBlur(3f))
        .Add(PlanOps.Invert()).Add(PlanOps.Grayscale())
        .Add(PlanOps.Saturation(1.2f)).Add(PlanOps.Sepia(0.7f));
    using var fused = stripInput.ApplyWithOptions(chain,
        new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 });
    Console.WriteLine($"plan.slabs.{format} sha={Hash(fused.WritablePixels)}");
}

using (var blurred = image.Pipe().GaussianBlur(1.3f).ToImage())
    Console.WriteLine($"blur.gaussian sha={Hash(blurred.WritablePixels)}");
using (var blurred = image.Pipe().BoxBlur(3).ToImage())
    Console.WriteLine($"blur.box sha={Hash(blurred.WritablePixels)}");
using (var opaque = Image.Create(37, 23, WorkingFormat.Rgba8))
{
    image.WritablePixels[..opaque.WritablePixels.Length].CopyTo(opaque.WritablePixels);
    for (var offset = 3; offset < opaque.WritablePixels.Length; offset += 4)
        opaque.WritablePixels[offset] = 255;
    using var resized = opaque.Pipe().Resize(19, 11, Resampler.Bicubic).ToImage();
    Console.WriteLine($"resize.opaque.bicubic sha={Hash(resized.WritablePixels)}");
}

using (var resized = image.Pipe().Resize(31, 19, Resampler.Bicubic).ToImage())
    Console.WriteLine($"resize.bicubic sha={Hash(resized.WritablePixels)}");

// Nearest's Rgba8 fast path is a 32-bit bit-copy; hash its output directly so the JIT/AOT/tier
// comparison actually covers the operator whose inner loop was optimised (AGENTS.md: keep the
// changed operator in the hash list, or a green smoke verifies nothing about it).
using (var resized = image.Pipe().Resize(23, 17, Resampler.Nearest).ToImage())
    Console.WriteLine($"resize.nearest sha={Hash(resized.WritablePixels)}");

using (var resized = image.Pipe().Resize(97, 71, Resampler.Lanczos3).ToImage())
    Console.WriteLine($"resize.lanczos3 sha={Hash(resized.WritablePixels)}");

using (var resized = wide.Pipe().Resize(13, 9, Resampler.Bilinear).ToImage())
    Console.WriteLine($"resize16 sha={Hash(resized.WritablePixels)}");

using (var rotated = image.Pipe().Rotate90().ToImage())
    Console.WriteLine($"rotate90 sha={Hash(rotated.WritablePixels)}");

using (var flipped = image.Pipe().FlipHorizontal().ToImage())
    Console.WriteLine($"flip sha={Hash(flipped.WritablePixels)}");

// 2026-11-12: Pixelate moved to an integer path and Rotate180 gained an AVX2 body. Both are hashed here or
// "AOT output == JIT output" would stop covering the two operators that changed most.
using (var pixelated = image.Pipe().Pixelate(5).ToImage())
    Console.WriteLine($"pixelate sha={Hash(pixelated.WritablePixels)}");

using (var flipped180 = image.Pipe().Rotate180().ToImage())
    Console.WriteLine($"rotate180 sha={Hash(flipped180.WritablePixels)}");

using (var padded = image.Pipe().Pad(3, new RgbaColor(1, 2, 3, 255)).ToImage())
    Console.WriteLine($"pad sha={Hash(padded.WritablePixels)}");

using (var filtered = image.Pipe().Grayscale().GaussianBlur(1.5f).Invert().ToImage())
    Console.WriteLine($"filter sha={Hash(filtered.WritablePixels)}");

using (var styled = image.Pipe().HueRotate(35f).Levels(0.1f, 0.9f, 1.2f).Sepia(0.6f).Emboss(0.8f).Normalize().ToImage())
    Console.WriteLine($"style sha={Hash(styled.WritablePixels)}");

using (var tone = image.Pipe().Vibrance(0.4f).Temperature(0.3f).Tint(new RgbaColor(255, 200, 150, 255), 0.2f).Sharpen(0.8f, 1f).ToImage())
    Console.WriteLine($"tone sha={Hash(tone.WritablePixels)}");

using (var variant = image.Pipe().ChannelSwap(2, 1, 0).MotionBlur(5, 30f).BokehBlur(2).ToImage())
    Console.WriteLine($"variant sha={Hash(variant.WritablePixels)}");

using (var graded = image.Pipe().Curves(new[] { new CurvePoint(0f, 0f), new CurvePoint(0.5f, 0.6f), new CurvePoint(1f, 1f) }).Opacity(0.8f).ToImage())
    Console.WriteLine($"curves sha={Hash(graded.WritablePixels)}");

using (var rotated = image.Pipe().Rotate(17f, new RgbaColor(0, 0, 0, 255)).ToImage())
    Console.WriteLine($"rotate17 sha={Hash(rotated.WritablePixels)}");

using (var skewed = image.Pipe().Perspective(new[] { 1f, 0.2f, 0f, 0f, 1f, 0f, 0.002f, 0f }, 64, 48, new RgbaColor(0, 0, 0, 255)).ToImage())
    Console.WriteLine($"perspective sha={Hash(skewed.WritablePixels)}");

// The delegate warp and the point-sample chain were absent from this list. Sampling.cs is the
// precision-critical path, so a green smoke that never hashed it proved nothing about it.
using (var warped = image.Pipe().Warp(64, 48,
    (float x, float y, out float sx, out float sy) => { sx = x; sy = y; },
    Resampler.Bilinear, new RgbaColor(0, 0, 0, 255)).ToImage())
    Console.WriteLine($"warp sha={Hash(warped.WritablePixels)}");

var sampled = image.SamplePixel(3.25f, 5.5f, Resampler.Bilinear);
Span<byte> sampleBytes = stackalloc byte[4];
sampleBytes[0] = sampled.R;
sampleBytes[1] = sampled.G;
sampleBytes[2] = sampled.B;
sampleBytes[3] = sampled.A;
Console.WriteLine($"samplepixel sha={Hash(sampleBytes)}");

// M8 explicit-contract path: linear-light domain, premultiplied alpha and a 5-kernel warp all
// have to produce the same bytes under ILC as under the JIT.
using (var linearWarp = image.Pipe().WarpWithOptions(64, 48,
    (float x, float y, out float sx, out float sy) => { sx = x; sy = y; },
    Resampler.Bicubic, new SimdImaging.Abstractions.SampleOptions
    {
        Domain = SimdImaging.Abstractions.SampleDomain.LinearLight,
    }).ToImage())
    Console.WriteLine($"warp.linear sha={Hash(linearWarp.WritablePixels)}");

using (var premulWarp = image.Pipe().WarpWithOptions(64, 48,
    (float x, float y, out float sx, out float sy) => { sx = x - 0.25f; sy = y; },
    Resampler.Lanczos3, new SimdImaging.Abstractions.SampleOptions
    {
        Alpha = SimdImaging.Abstractions.AlphaMode.Premultiplied,
        Edge = SimdImaging.Abstractions.EdgeMode.Background,
    }).ToImage())
    Console.WriteLine($"warp.premul sha={Hash(premulWarp.WritablePixels)}");

// M8 second wave: the Mapping/Resize WithOptions entry points (explicit contracts across the
// remaining geometry chains) must match the JIT byte for byte under ILC too.
using (var resizeOptions = image.Pipe().ResizeWithOptions(32, 24, Resampler.Bicubic,
    new SimdImaging.Abstractions.SampleOptions
    {
        Domain = SimdImaging.Abstractions.SampleDomain.LinearLight,
    }).ToImage())
    Console.WriteLine($"resize.options sha={Hash(resizeOptions.WritablePixels)}");

using (var rotateOptions = image.Pipe().RotateWithOptions(17f, Resampler.Bicubic,
    new SimdImaging.Abstractions.SampleOptions
    {
        Alpha = SimdImaging.Abstractions.AlphaMode.Premultiplied,
    }, new RgbaColor(0, 0, 0, 255)).ToImage())
    Console.WriteLine($"rotate.options sha={Hash(rotateOptions.WritablePixels)}");

using (var perspectiveOptions = image.Pipe().PerspectiveWithOptions(
    new[] { 1f, 0.2f, 0f, 0f, 1f, 0f, 0.002f, 0f }, 64, 48, Resampler.Lanczos3,
    new SimdImaging.Abstractions.SampleOptions
    {
        Edge = SimdImaging.Abstractions.EdgeMode.Background,
    }, new RgbaColor(0, 0, 0, 255)).ToImage())
    Console.WriteLine($"perspective.options sha={Hash(perspectiveOptions.WritablePixels)}");

// M9 EWA: the elliptical footprint path must produce the same bytes under ILC as under the JIT.
using (var ewaRotate = image.Pipe().RotateWithOptions(17f, Resampler.Bicubic,
    new SimdImaging.Abstractions.SampleOptions
    {
        AaMode = SimdImaging.Abstractions.SampleAaMode.Elliptical,
    }, new RgbaColor(0, 0, 0, 255)).ToImage())
    Console.WriteLine($"ewa.rotate sha={Hash(ewaRotate.WritablePixels)}");

// M10 fusion: a banded chain through ProcessingPlan must produce the same bytes under ILC as under
// the JIT. The equality to the step-by-step executor is covered by FusedExecutorEquivalenceTests;
// this entry is what proves the fused window recursion survives AOT.
// The shape a caller writes: three steps, no planning vocabulary anywhere in sight.
using (var planned = image.Pipe().BandRows(8).Brightness(0.05f).GaussianBlur(1f).Invert().ToImage())
    Console.WriteLine($"plan.fused sha={Hash(planned.WritablePixels)}");

// M11 photo algorithms: non-local means (integer distances plus Math.Exp weights) and the local
// Laplacian pyramid (Math.Pow remap table plus the Burt-Adcock kernels) must both match under ILC.
using (var nlm = image.Pipe().NonLocalMeans(2, 1, 0.15f).ToImage())
    Console.WriteLine($"nlm sha={Hash(nlm.WritablePixels)}");

using (var llf = image.Pipe().LocalLaplacian(levels: 3, samples: 8, alpha: 0.3f).ToImage())
    Console.WriteLine($"ll sha={Hash(llf.WritablePixels)}");

// Odd pyramid widths exercise vector interiors, scalar clamping and the final partial vector under ILC.
using (var pyramidOdd = Image.Create(65, 33, WorkingFormat.Rgba8))
{
    for (var i = 0; i < pyramidOdd.WritablePixels.Length; i++)
        pyramidOdd.WritablePixels[i] = (byte)((i * 97 + i / 3 * 11) & 255);
    using var local = pyramidOdd.Pipe().LocalLaplacian(levels: 3, samples: 8).ToImage();
    Console.WriteLine($"ll.pyramid.odd sha={Hash(local.WritablePixels)}");
    using var inverted = pyramidOdd.Pipe().Invert().ToImage();
    using var fusionOdd = ExposureFusionOps.Fuse([pyramidOdd[0].Pixels.View, inverted[0].Pixels.View], levels: 3);
    Console.WriteLine($"fusion.pyramid.odd sha={Hash(((System.Buffers.IMemoryOwner<byte>)fusionOdd).Memory.Span)}");
}
using (var pyramidHdr = Image.Create(65, 33, WorkingFormat.Rgba32F))
{
    var values = MemoryMarshal.Cast<byte, float>(pyramidHdr.WritablePixels);
    for (var i = 0; i < values.Length; i++)
        values[i] = (i & 3) == 3 ? (i % 17) / 16f : ((i * 37 % 101) - 30) / 17f;
    using var localHdr = pyramidHdr.Pipe().LocalLaplacian(levels: 3, samples: 8).ToImage();
    Console.WriteLine($"ll.pyramid.hdr sha={Hash(localHdr.WritablePixels)}");
}

// Morphology with a large window (van Herk, not the 3x3 specialisation) and the Laplacian's signed kernel.
using (var morph = image.Pipe().Morph(3, Morphology.Erode).ToImage())
    Console.WriteLine($"morph sha={Hash(morph.WritablePixels)}");

// The combinations exist only by composition, so a trimming change that drops the second primitive would show up
// here and nowhere else.
using (var open = image.Pipe().Morph(2, Morphology.Open).ToImage())
    Console.WriteLine($"morph.open sha={Hash(open.WritablePixels)}");

using (var topHat = image.Pipe().Morph(2, Morphology.TopHat).ToImage())
    Console.WriteLine($"morph.tophat sha={Hash(topHat.WritablePixels)}");

using (var lap = image.Pipe().Laplacian().ToImage())
    Console.WriteLine($"laplacian sha={Hash(lap.WritablePixels)}");

var Box5 = new float[25];
for (var i = 0; i < Box5.Length; i++)
    Box5[i] = 1f / 25f;

using (var chain = image.Pipe().PointChain(PointOps.ContrastRow(1.2f), PointOps.InvertRow()).ToImage())
    Console.WriteLine($"pointchain sha={Hash(chain.WritablePixels)}");

// The general convolution and the wide median: both are new code paths (a border-mapped kernel and a sliding
// histogram) and neither is exercised by the 3x3 specialisations above.
using (var conv = image.Pipe().Convolve(Box5, 2, BorderMode.Mirror).ToImage())
    Console.WriteLine($"convolve sha={Hash(conv.WritablePixels)}");

using (var med = image.Pipe().Median(2).ToImage())
    Console.WriteLine($"median5 sha={Hash(med.WritablePixels)}");

// Dehazing and exposure fusion: both go through code paths the other operators do not - a guided filter driven by
// a luma guide, and a Laplacian pyramid whose levels are rebuilt per channel - so neither is covered by the
// operators above. Without a hash here, "AOT is a first-class citizen" would not be true of them.
using (var dh = image.Pipe().Dehaze(patchRadius: 4, omega: 0.95f, tMin: 0.1f, refineRadius: 6).ToImage())
    Console.WriteLine($"dehaze sha={Hash(dh.WritablePixels)}");

using (var fuse = Image.FuseExposures([image, image]))
    Console.WriteLine($"fusion sha={Hash(fuse.WritablePixels)}");

// M12: deconvolution (separable and sparse kernels through PlanarConvolve) and seam carving (integer DP
// path selection, then pixel moves through the lossless transpose for the horizontal axis).
using (var rl = image.Pipe().RichardsonLucy(1.2f, 3).ToImage())
    Console.WriteLine($"rl sha={Hash(rl.WritablePixels)}");

using (var rlm = image.Pipe().RichardsonLucyMotion(7, 30f, 2).ToImage())
    Console.WriteLine($"rl.motion sha={Hash(rlm.WritablePixels)}");

using (var sharpened = image.Pipe().Sharpen(0.6f, 1f).ToImage())
    Console.WriteLine($"sharpen sha={Hash(sharpened.WritablePixels)}");

// Above the 64K-pixel combine-table floor: the single call takes the table path through
// TwoInputLut.Applies, and a fused banded chain prepares the table in RowChainGroup and writes
// rows through SharpenInto/RowInto. Both must keep the same bytes under every tier and ILC.
using (var largeSharpen = Image.Create(320, 240, WorkingFormat.Rgba8))
{
    var largePixels = largeSharpen.WritablePixels;
    for (var i = 0; i < largePixels.Length; i++) largePixels[i] = (byte)((i * 37 + i / 17) & 0xFF);
    using var sharpLarge = largeSharpen.Pipe().Sharpen(0.6f, 1f).ToImage();
    Console.WriteLine($"sharpen.large sha={Hash(sharpLarge.WritablePixels)}");

    var sharpPlan = new ProcessingPlan { BandRows = 32 }
        .Add(PlanOps.Invert()).Add(PlanOps.Sharpen(0.5f, 1f)).Add(PlanOps.Contrast(1.2f));
    using var fusedSharp = largeSharpen.ApplyWithOptions(sharpPlan,
        new ExecuteOptions { ForceFusion = true, MaxDegreeOfParallelism = 4 });
    using var stepSharp = largeSharpen.ApplyWithOptions(sharpPlan,
        new ExecuteOptions { AllowFusion = false, MaxDegreeOfParallelism = 1 });
    if (!fusedSharp.WritablePixels.SequenceEqual(stepSharp.WritablePixels))
        throw new InvalidOperationException("The fused sharpen chain changed bytes.");
    Console.WriteLine($"sharpen.fused sha={Hash(fusedSharp.WritablePixels)}");
}

// Channel-at-a-time deconvolution writes each working format directly; an 8-bit hash alone cannot cover
// the ushort and float writers or their preservation of alpha.
foreach (var format in new[] { WorkingFormat.Rgba16, WorkingFormat.Rgba32F })
{
    using var input = Image.Create(37, 23, format);
    if (format == WorkingFormat.Rgba16)
    {
        var samples = MemoryMarshal.Cast<byte, ushort>(input.WritablePixels);
        for (var i = 0; i < samples.Length; i++) samples[i] = (ushort)(i * 7919 + 3);
    }
    else
    {
        var samples = MemoryMarshal.Cast<byte, float>(input.WritablePixels);
        for (var i = 0; i < samples.Length; i++) samples[i] = (i * 7919 % 4000) / 1000f - 1f;
    }
    using var restored = input.Pipe().RichardsonLucy(1.2f, 3).ToImage();
    Console.WriteLine($"rl.{(format == WorkingFormat.Rgba16 ? "u16" : "f32")} sha={Hash(restored.WritablePixels)}");
    using var motion = input.Pipe().RichardsonLucyMotion(15, 25f, 3).ToImage();
    Console.WriteLine($"rl.motion.{(format == WorkingFormat.Rgba16 ? "u16" : "f32")} sha={Hash(motion.WritablePixels)}");
    using var box = input.Pipe().BoxBlur(5).ToImage();
    Console.WriteLine($"blur.box.{(format == WorkingFormat.Rgba16 ? "u16" : "f32")} sha={Hash(box.WritablePixels)}");
    using var gaussian = input.Pipe().GaussianBlur(3f).ToImage();
    Console.WriteLine($"blur.gaussian.{(format == WorkingFormat.Rgba16 ? "u16" : "f32")} sha={Hash(gaussian.WritablePixels)}");
}

// Whole-image kernels return their output to the executor rather than copying into a second frame.
// Two steps force the compiled path, so these hashes exercise that ownership handoff as well as arithmetic.
foreach (var (name, op) in new (string, ImageOp)[]
{
    ("global.glow", PlanOps.Glow(sigma: 2f)),
    ("global.normalize", PlanOps.Normalize()),
    ("global.vignette", PlanOps.Vignette()),
    ("global.clahe", PlanOps.Clahe()),
    ("global.noise", PlanOps.Noise()),
    ("global.tonemap", PlanOps.ToneMap()),
    ("global.dither", PlanOps.Dither(4)),
    ("global.reducecolors", PlanOps.ReduceColors(8)),
    ("global.chroma", PlanOps.ChromaResample(SimdImaging.Processing.ChromaSubsampling.Yuv420)),
    ("global.threshold", PlanOps.AdaptiveThreshold()),
})
{
    using var result = image.Apply(new ProcessingPlan().Add(PlanOps.Invert()).Add(op));
    Console.WriteLine($"{name} sha={Hash(result.WritablePixels)}");
}

using (var seam = image.Pipe().RemoveSeams(SeamAxis.Vertical, 2).ToImage())
    Console.WriteLine($"seam sha={Hash(seam.WritablePixels)}");

// Insertion shares FindSeam with removal but is the only user of the blocked mask, and it had no hash entry
// at all - so nothing covered the path the mask change touches.
// Thirty-two-bit float takes the sixteen-byte transpose arm, which the Rgba8 image above cannot reach.
using (var floatImage = Image.Create(37, 23, WorkingFormat.Rgba32F))
{
    var samples = MemoryMarshal.Cast<byte, float>(floatImage.WritablePixels);
    for (var i = 0; i < samples.Length; i++)
        samples[i] = (i * 7919 % 1000) / 1000f;

    using var resized = floatImage.Pipe().Resize(19, 11, Resampler.Bicubic).ToImage();
    Console.WriteLine($"resize.f32 sha={Hash(resized.WritablePixels)}");

    using var turned = floatImage.Pipe().Rotate90().ToImage();
    Console.WriteLine($"rotate90.f32 sha={Hash(turned.WritablePixels)}");
}

using (var inserted = image.Pipe().InsertSeams(SeamAxis.Vertical, 3).ToImage())
    Console.WriteLine($"seam.insert sha={Hash(inserted.WritablePixels)}");

// ANL-9: the exact squared EDT (float parabolas on a serial envelope sweep) goes through the facade here,
// which also proves the Rgba32F result is not relabelled as the 8-bit input.
using (var mask = Image.Create(Width, Height, WorkingFormat.Rgba8))
{
    var maskPixels = mask.WritablePixels;
    for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
        {
            var offset = (y * Width + x) * 4;
            maskPixels[offset + 3] = ((x / 7) + (y / 5)) % 3 == 0 ? (byte)255 : (byte)0;
        }

    using var distance = mask.Pipe().DistanceTransform().ToImage();
    Console.WriteLine($"dt sha={Hash(distance.WritablePixels)}");
}

// M13: the ICC LUT path (integer curves, a tetrahedral CLUT, a float PCS seam) and the hdrgm gain-map
// reconstruction (gamma and exp2 over a bilinearly upsampled map). Both produce pixels, so both are
// hashed — otherwise "AOT output == JIT output" would stop covering the newest arithmetic.
var lutProfile = BuildLut16Profile(3);
using (var iccLut = image.Pipe().IccTransform(lutProfile).ToImage())
    Console.WriteLine($"icc.lut sha={Hash(iccLut.WritablePixels)}");

using (var gainMapImage = Image.Create(16, 12, WorkingFormat.Rgba8))
{
    var gainPixels = gainMapImage.WritablePixels;
    for (var i = 0; i < gainPixels.Length; i++)
        gainPixels[i] = (byte)((i * 29 + 3) & 0xFF);

    // The pair owns both images, so it gets a copy: `image` is hashed again below.
    using var pair = new GainMappedImage(image.Clone(), gainMapImage, GainMapParameters.Default);
    using var hdr = pair.ToHdr(4f);
    Console.WriteLine($"gainmap.hdr sha={Hash(hdr.WritablePixels)}");
}

using (var dithered = image.Pipe().DitherToPalette(PaletteQuantizer.WebSafe).ToImage())
    Console.WriteLine($"dither sha={Hash(dithered.WritablePixels)}");

using (var gradient = Image.Create(64, 48, WorkingFormat.Rgba8))
{
    gradient.LinearGradient(new ImageRect(0, 0, 64, 24), new RgbaColor(0, 0, 0, 255), new RgbaColor(255, 120, 0, 255), 30f);
    gradient.RadialGradient(new ImageRect(0, 24, 64, 24), 32f, 36f, 24f, new RgbaColor(255, 255, 255, 255), new RgbaColor(0, 0, 128, 255));
    Console.WriteLine($"gradient sha={Hash(gradient.WritablePixels)}");
}

using (var edges = image.Pipe().Median3x3().Sobel().ToImage())
    Console.WriteLine($"median.sobel sha={Hash(edges.WritablePixels)}");

// Sixteen-bit point operator: it now goes through a 4 x 65536 table instead of the float row path, so its
// bytes have to survive both the tier matrix and ILC.
using (var widePoint = Image.Create(160, 120, WorkingFormat.Rgba16))
{
    // 19200 pixels, above PointOps.Lut16PixelFloor, so this hash covers the 4 x 65536 table rather than the
    // float path the small `wide` image would take.
    var samples = MemoryMarshal.Cast<byte, ushort>(widePoint.WritablePixels);
    for (var i = 0; i < samples.Length; i++)
        samples[i] = (ushort)((i * 7919 + 3) & 0xFFFF);

    using var inverted16 = widePoint.Pipe().Invert().ToImage();
    Console.WriteLine($"invert16 sha={Hash(inverted16.WritablePixels)}");
}

using (var quantized = image.Pipe().Quantize(8).ToImage())
    Console.WriteLine($"quantize sha={Hash(quantized.WritablePixels)}");

using (var equalized = image.Pipe().EqualizeHistogram().ToImage())
    Console.WriteLine($"equalize sha={Hash(equalized.WritablePixels)}");

using (var wu = image.Pipe().Quantize(8, Quantizer.Wu).ToImage())
    Console.WriteLine($"quantize.wu sha={Hash(wu.WritablePixels)}");

using (var opened = image.Pipe().Open3x3().ToImage())
    Console.WriteLine($"morph.open.plan sha={Hash(opened.WritablePixels)}");

using (var bilateral = image.Pipe().GaussianBlur(2f).Bilateral(2, 0f, 0.2f).ToImage())
    Console.WriteLine($"bilateral sha={Hash(bilateral.WritablePixels)}");

// Oil paint is the sliding-window histogram: the second call uses a window wider than the row, which is the
// clamped-slide path rather than the interior one, and the two are different code.
// Self-guided has its own inner loop (it must keep its bytes), and it had no hash entry at all until the
// cross path was reworked - only the cross kernel was covered.
using (var selfGuided = image.Pipe().GuidedFilter(3, 1e-4f).ToImage())
    Console.WriteLine($"guided sha={Hash(selfGuided.WritablePixels)}");

// Octree had no hash at all: the other two quantisers were covered, this one never was.
using (var octree = image.Pipe().Quantize(8, Quantizer.Octree).ToImage())
    Console.WriteLine($"quantize.octree sha={Hash(octree.WritablePixels)}");

using (var painted = image.Pipe().OilPaint(2, 20).ToImage())
    Console.WriteLine($"oilpaint sha={Hash(painted.WritablePixels)}");

using (var paintedWide = image.Pipe().OilPaint(40, 5).ToImage())
    Console.WriteLine($"oilpaint.clamp sha={Hash(paintedWide.WritablePixels)}");

// Cross-guided filter: cov(I, G) and var(G) from a guide that is not the source, so the second box-pass
// layout is hashed too. The self-guided path is already covered through the one-argument call.
using (var guide = image.Pipe().GaussianBlur(1f).ToImage())
using (var crossGuided = image.Pipe().GuidedFilter(guide, 2, 1e-4f).ToImage())
    Console.WriteLine($"guided.cross sha={Hash(crossGuided.WritablePixels)}");

using (var canvas = Image.Create(64, 48, WorkingFormat.Rgba8))
{
    canvas.Fill(new RgbaColor(7, 8, 9, 255));
    canvas.FillRect(new ImageRect(4, 3, 20, 10), new RgbaColor(200, 100, 50, 128));
    canvas.DrawRect(new ImageRect(2, 2, 40, 30), new RgbaColor(0, 255, 0, 255), 2);
    canvas.DrawLine(0, 47, 63, 0, new RgbaColor(255, 255, 255, 255));
    canvas.FillEllipse(new ImageRect(10, 10, 20, 14), new RgbaColor(90, 20, 200, 255));
    canvas.FillPolygon(new[] { new PixelPoint(40, 30), new PixelPoint(60, 34), new PixelPoint(44, 46) },
        new RgbaColor(250, 240, 10, 255));
    Console.WriteLine($"draw sha={Hash(canvas.WritablePixels)}");
}

using (var overlay = image.Pipe().Crop(new ImageRect(2, 3, 9, 7)).Resize(9, 7, Resampler.Nearest).ToImage())
using (var baseImage = image.Pipe().Resize(64, 48, Resampler.Nearest).ToImage())
{
    using (var composed = baseImage.Pipe().Composite(overlay, 5, 5).ToImage())
        Console.WriteLine($"composite sha={Hash(composed.WritablePixels)}");

    using (var xored = baseImage.Pipe().Composite(overlay, 5, 5, PorterDuff.Xor).ToImage())
        Console.WriteLine($"composite.xor sha={Hash(xored.WritablePixels)}");

    using (var multiplied = baseImage.Pipe().Blend(overlay, 5, 5, BlendMode.Multiply).ToImage())
        Console.WriteLine($"blend.multiply sha={Hash(multiplied.WritablePixels)}");
}

static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data))[..16];

// The planes, not the lease: a pool may hand back a larger block than the surface needs, and the slack past the
// last plane is not part of the result — hashing it made this probe depend on what the pool had recycled.
static string HashPlanes(PixelSurface surface)
{
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var plane in surface.Planes)
        hash.AppendData(plane.Span);
    return Convert.ToHexString(hash.GetHashAndReset())[..16];
}


// A minimal lut16 profile with an identity A2B0 CLUT, hand-written here so the smoke needs no fixture:
// what it exercises is the parser and the tetrahedral evaluation, not a particular real-world profile.
static byte[] BuildLut16Profile(byte grid)
{
    const int headerSize = 128 + 16;
    var samples = grid * grid * grid * 3;
    var tagSize = 48 + 3 * 256 * 2 + samples * 2 + 3 * 256 * 2;
    var profile = new byte[headerSize + tagSize];

    BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(0, 4), profile.Length);
    BinaryPrimitives.WriteUInt32BigEndian(profile.AsSpan(8, 4), 0x02300000);
    "scnr"u8.CopyTo(profile.AsSpan(12));
    "RGB "u8.CopyTo(profile.AsSpan(16));
    "XYZ "u8.CopyTo(profile.AsSpan(20));
    "acsp"u8.CopyTo(profile.AsSpan(36));
    BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(128, 4), 1);
    "A2B0"u8.CopyTo(profile.AsSpan(132));
    BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(136, 4), headerSize);
    BinaryPrimitives.WriteInt32BigEndian(profile.AsSpan(140, 4), tagSize);

    var tag = profile.AsSpan(headerSize);
    "mft2"u8.CopyTo(tag);
    tag[8] = 3;
    tag[9] = 3;
    tag[10] = grid;
    for (var i = 0; i < 9; i++)
        BinaryPrimitives.WriteInt32BigEndian(tag.Slice(12 + i * 4, 4), i % 4 == 0 ? 65536 : 0);

    var offset = 48;
    for (var channel = 0; channel < 3; channel++)
        for (var i = 0; i < 256; i++, offset += 2)
            BinaryPrimitives.WriteUInt16BigEndian(tag.Slice(offset, 2), (ushort)(i * 257));

    for (var r = 0; r < grid; r++)
        for (var g = 0; g < grid; g++)
            for (var b = 0; b < grid; b++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(tag.Slice(offset, 2), (ushort)(r * 32768 / (grid - 1)));
                offset += 2;
                BinaryPrimitives.WriteUInt16BigEndian(tag.Slice(offset, 2), (ushort)(g * 32768 / (grid - 1)));
                offset += 2;
                BinaryPrimitives.WriteUInt16BigEndian(tag.Slice(offset, 2), (ushort)(b * 32768 / (grid - 1)));
                offset += 2;
            }

    for (var channel = 0; channel < 3; channel++)
        for (var i = 0; i < 256; i++, offset += 2)
            BinaryPrimitives.WriteUInt16BigEndian(tag.Slice(offset, 2), (ushort)(i * 257));

    return profile;
}

/// <summary>An in-memory image read as rectangles, for the region entry.</summary>
internal sealed class SmokeRegionSource(PixelView image) : IRegionSource
{
    public int Width => image.Width;

    public int Height => image.Height;

    public WorkingFormat Format => image.Format;

    public void ReadRegion(ImageRect region, PixelView destination)
    {
        var rowBytes = region.Width * image.Format.BytesPerPixel();
        for (var y = 0; y < region.Height; y++)
            image.Row(region.Y + y).Slice(region.X * image.Format.BytesPerPixel(), rowBytes).CopyTo(destination.Row(y));
    }
}

internal static class SmokeAssert
{
    public static void ShouldBe(this int actual, int expected)
    {
        if (actual != expected)
            throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }
}
