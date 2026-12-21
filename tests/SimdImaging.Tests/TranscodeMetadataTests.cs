using Sdcb.SimdCodecs.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// Metadata is information. A transcode must not decide whether to keep it based on which backend the planner
/// happened to choose, and "keep it" must be the default: dropping Exif is a loss, not a performance setting.
/// </summary>
public class TranscodeMetadataTests
{
    private static byte[] Exif() =>
    [
        0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00,
    ];

    private static string SourceWithExif()
    {
        var path = Path.Combine(Path.GetTempPath(), $"simdimaging-meta-{Guid.NewGuid():N}.jpg");
        using var image = Image.Create(32, 24, WorkingFormat.Rgba8);
        using var stamped = image.WithMetadata(new MediaMetadata(Exif()));
        Image.Save(stamped, path);
        return path;
    }

    private static bool HasExif(string path)
    {
        using var image = Image.Load(path);
        return image.Metadata.Exif.Length > 0;
    }

    [Theory]
    [InlineData(false)] // no operator: the streamed backend
    [InlineData(true)]  // Normalize is GlobalStep: the planner falls back to a materialised run
    public void DefaultTranscode_KeepsExifOnEitherBackend(bool forceMaterialised)
    {
        var source = SourceWithExif();
        var destination = Path.Combine(Path.GetTempPath(), $"simdimaging-out-{Guid.NewGuid():N}.jpg");
        try
        {
            var transcode = ImageTranscode.From(source);
            if (forceMaterialised)
                transcode = transcode.Normalize();
            transcode.Save(destination);

            HasExif(source).ShouldBeTrue("the fixture must carry Exif, or this test proves nothing");
            HasExif(destination).ShouldBeTrue(
                $"the default transcode dropped Exif (materialised={forceMaterialised})");
        }
        finally
        {
            File.Delete(source);
            File.Delete(destination);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OptOut_StripsExifOnEitherBackend(bool forceMaterialised)
    {
        var source = SourceWithExif();
        var destination = Path.Combine(Path.GetTempPath(), $"simdimaging-out-{Guid.NewGuid():N}.jpg");
        try
        {
            var transcode = ImageTranscode.From(source).WithOptions(new TranscodeOptions
            {
                PreserveMetadata = false,
            });
            if (forceMaterialised)
                transcode = transcode.Normalize();
            transcode.Save(destination);

            HasExif(destination).ShouldBeFalse(
                $"an explicit opt-out must strip Exif on both backends (materialised={forceMaterialised})");
        }
        finally
        {
            File.Delete(source);
            File.Delete(destination);
        }
    }

    [Fact]
    public void ReadingMetadata_DoesNotAllocateADecodedFrame()
    {
        // The codec session's Metadata property allocates a full decoded frame (127 MiB for an 8K PNG). The
        // streaming path reads the compressed bytes through TryReadMetadata instead; for a 4 MiB frame the
        // reading must stay far below one frame.
        var source = Path.Combine(Path.GetTempPath(), $"simdimaging-meta-{Guid.NewGuid():N}.png");
        try
        {
            using (var image = TestImages.Gradient(1024, 1024, WorkingFormat.Rgba8))
                Image.Save(image, source);

            // Warm the JIT and the codec's metadata reader first.
            using (var warm = File.OpenRead(source))
                Image.ResolveFormat(warm, 0, LoadOptions.Default, preserveMetadata: true, CancellationToken.None);

            using var stream = File.OpenRead(source);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var (format, _, metadata) = Image.ResolveFormat(stream, 0, LoadOptions.Default,
                preserveMetadata: true, CancellationToken.None);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            format.ShouldBe(WorkingFormat.Rgba8);
            metadata.ShouldNotBeNull();
            allocated.ShouldBeLessThan(1024 * 1024,
                $"reading metadata allocated {allocated} B; a decoded 1024x1024 frame is 4 MiB");
            stream.Position.ShouldBe(0);
        }
        finally
        {
            File.Delete(source);
        }
    }

    [Fact]
    public void SaveOptionsMetadata_OverridesTheCarryFlag()
    {
        var source = SourceWithExif();
        // PNG carries XMP; the JPEG encoder takes XMP from a separate structured packet and drops ours.
        var destination = Path.Combine(Path.GetTempPath(), $"simdimaging-out-{Guid.NewGuid():N}.png");
        try
        {
            ImageTranscode.From(source).WithOptions(new TranscodeOptions
            {
                Save = new SaveOptions { Metadata = new MediaMetadata(xmp: new byte[] { 1, 2, 3 }) },
            }).Save(destination);

            using var image = Image.Load(destination);
            image.Metadata.Exif.Length.ShouldBe(0);
            image.Metadata.Xmp.Length.ShouldBe(3);
        }
        finally
        {
            File.Delete(source);
            File.Delete(destination);
        }
    }
}
