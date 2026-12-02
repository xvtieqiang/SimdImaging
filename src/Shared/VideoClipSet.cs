using System.Runtime.CompilerServices;
using SimdImaging.Abstractions;

namespace SimdImaging.Shared;

/// <summary>
/// One clip decoded by <c>tests/Fixtures/make-video.sh</c>: raw 4:2:0 frames plus what the sidecar declared.
/// <para>
/// The surface factory lives here, next to the loader, because the frame test and the video benchmark must
/// wrap a decoded frame the same way. Two wrappers would drift, and the benchmark would then measure
/// something the test never validated.
/// </para>
/// </summary>
internal sealed record VideoClip(string Name, string Codec, int Width, int Height, int Fps, int FrameCount, byte[] Yuv)
{
    public int FrameBytes => Width * Height * 3 / 2;

    public string Id => $"{Name}.{Codec}";

    /// <summary>The clip's clock: one tick is one frame at its declared rate.</summary>
    public TimeBase TimeBase => new(1, Fps);

    /// <summary>
    /// A planar 4:2:0 surface over one frame of <see cref="Yuv"/>, no copy. The sidecar's matrix and range
    /// are what the encoder was told to produce (BT.709, limited), not an assumption about the bytes.
    /// </summary>
    public PixelSurface Surface(int index)
    {
        if (index < 0 || index >= FrameCount)
            throw new ArgumentOutOfRangeException(nameof(index), index, $"The clip has {FrameCount} frames.");

        var luma = PixelFormatDescriptor.YCbCr(8);
        var descriptor = new ImageDescriptor(
            Width, Height, ImageLayout.Planar, luma,
            [
                new PlaneDescriptor(PlaneRole.Luma, luma, Width, Height),
                new PlaneDescriptor(PlaneRole.ChromaCb, luma, Width / 2, Height / 2,
                    offset: Width * Height, subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, luma, Width / 2, Height / 2,
                    offset: Width * Height * 5 / 4, subsamplingX: 2, subsamplingY: 2),
            ],
            new MediaColorInfo(
                ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
                MediaMatrixCoefficients.Bt709, fullRange: false, chroma: MediaChromaLocation.Left));

        var memory = new Memory<byte>(Yuv, index * FrameBytes, FrameBytes);
        return PixelSurface.Create(descriptor, PixelLease.Borrow(memory));
    }

    /// <summary>
    /// The clip as a frame stream: pts in frames of <see cref="TimeBase"/>, one frame of duration, the index
    /// carried through. A real demuxer hands over exactly this shape, which is why the test and the
    /// benchmark share it instead of each writing their own.
    /// </summary>
    public async IAsyncEnumerable<MediaFrame> ReadFrames(
        int count, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (count > FrameCount)
            throw new ArgumentOutOfRangeException(nameof(count), count, $"The clip has {FrameCount} frames.");

        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new MediaFrame(Surface(i), TimeBase, pts: i, duration: 1, sequenceIndex: i);
            await Task.Yield();
        }
    }
}

/// <summary>
/// Reads the fixture directory <c>tests/Fixtures/make-video.sh</c> writes. A missing or unset directory is an
/// empty set, not an error: the clips are generated artifacts, so a clean clone has none. A directory that
/// exists but holds no clip is an error, because that is a half-run script, not an absent corpus.
/// </summary>
internal static class VideoClipSet
{
    /// <summary>What the caller has to do when the corpus is absent, in the words the test skip and the
    /// benchmark both print. Kept next to <see cref="Load"/> so the instructions cannot describe a different
    /// layout from the one the loader parses.</summary>
    public const string MissingCorpusHint =
        "SIMDIMAGING_VIDEO_CORPUS is unset or names no directory. The fixture is generated, never committed.\n" +
        "  wants: <dir>/<clip>.<codec>.yuv + <clip>.<codec>.txt  (raw yuv420p, frames concatenated, no padding)\n" +
        "  make:  bash tests/Fixtures/make-video.sh                # synthetic: CC0 photo + gradients, needs ffmpeg\n" +
        "         bash tests/Fixtures/make-video.sh --real <dir>   # your own 8-bit 4:2:0 BT.709 footage\n" +
        "  then:  SIMDIMAGING_VIDEO_CORPUS=<dir>  (absolute, or relative to the repository root)";

    /// <summary>
    /// The import policy a decoded 4:2:0 clip needs. Upsampling chroma to 4:4:4 is a loss, so it is authorised
    /// explicitly — and both the test and the benchmark use this one instance, so neither can quietly measure
    /// or assert a different policy from the other.
    /// </summary>
    public static SurfaceImportOptions ImportOptions { get; } = new()
    {
        Conversion = ConversionPolicy.BestEffort,
    };

    /// <summary>
    /// The directory the environment variable names, or null when it names none.
    /// <para>
    /// A relative path is resolved against the working directory first and then against the repository root,
    /// because the documented value is <c>tests/Fixtures/.cache/video</c> while the test host runs from
    /// <c>bin/&lt;config&gt;/&lt;tfm&gt;</c>. Without the second attempt the documented command silently skips.
    /// </para>
    /// </summary>
    public static string? Resolve(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        if (Directory.Exists(directory))
            return Path.GetFullPath(directory);

        if (Path.IsPathRooted(directory))
            return null;

        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "SimdImaging.slnx")))
                continue;

            var candidate = Path.GetFullPath(Path.Combine(dir.FullName, directory));
            return Directory.Exists(candidate) ? candidate : null;
        }

        return null;
    }

    public static IReadOnlyList<VideoClip> Load(string? directory)
    {
        var resolved = Resolve(directory);
        if (resolved is null)
            return [];

        var clips = new List<VideoClip>();
        foreach (var path in Directory.GetFiles(resolved, "*.yuv").OrderBy(p => p, StringComparer.Ordinal))
        {
            var sidecar = Path.ChangeExtension(path, ".txt");
            if (!File.Exists(sidecar))
                throw new InvalidDataException(
                    $"{Path.GetFileName(path)} has no sidecar; regenerate with tests/Fixtures/make-video.sh");

            var fields = File.ReadAllLines(sidecar)
                .Where(line => line.Contains('='))
                .Select(line => line.Split('=', 2))
                .ToDictionary(parts => parts[0].Trim(), parts => parts[1].Trim());

            var width = int.Parse(fields["width"]);
            var height = int.Parse(fields["height"]);
            var frames = int.Parse(fields["frames"]);
            var bytes = File.ReadAllBytes(path);
            var frameBytes = width * height * 3 / 2;
            if (bytes.Length != frames * frameBytes)
                throw new InvalidDataException(
                    $"{Path.GetFileName(path)} is {bytes.Length} B; {frames} frames of {width}x{height} need " +
                    $"{frames * frameBytes} B");

            clips.Add(new VideoClip(
                fields["clip"], fields["codec"], width, height, int.Parse(fields["fps"]), frames, bytes));
        }

        if (clips.Count == 0)
            throw new InvalidDataException(
                $"{resolved} holds no <clip>.<codec>.yuv pairs. Run tests/Fixtures/make-video.sh to write them " +
                "(a directory with nothing in it is a half-run script, not an absent corpus).");

        return clips;
    }
}
