using System.Security.Cryptography;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// P3's real-data gate: decode public AVIF samples through the planar contract and compare against the
/// codec's own RGBA decode. The images are not CC0, so they are never committed; point
/// <c>SIMDIMAGING_AVIF_CORPUS</c> at a directory holding them and each file is checked by SHA-256 before use.
/// <para>
/// These tests only run when the codec registered a planar decoder —that is the NuGet 2.1.0 default has none
/// and every case is skipped. Build with <c>-p:CodecSource=local-main</c> to exercise codec main, where the
/// AVIF planar decoder is registered. This keeps the default clone green without an out-of-tree corpus.
/// </para>
/// </summary>
public class RealAvifPlanarTests
{
    // SHA-256 of the AOMediaCodec/av1-avif testFiles/Microsoft samples used by the out-of-repo probe.
    // Pinned so a substituted or truncated file fails loudly rather than silently changing the comparison.
    // The set covers 4:4:4 and 4:2:0, 8/10/12-bit, full and limited range, and one BT.2020
    // non-constant-luminance file — that last one is what caught the luma coefficients being shared with
    // BT.709 (see known-gaps.md).
    private static readonly (string Name, string Sha256)[] Samples =
    [
        ("Mexico_YUV444.avif", "0b19224abea8055ee82295bd1d1171ef18d713dff7782c70b943fbdd837c8af7"),
        ("kids_720p.avif", "a68913ccfff7194f0de62de88e09b2d0b65df463aa98d00df068e17436759c98"),
        ("bbb_4k.avif", "5ba24612f2a7a8a6eae122e8422a723413b969bca4253ab2ce19eb65e3e15abf"),
        ("reduced_still_picture_header.avif", "89e803ae15fa438bcce2b955c36b174b836daf93a1fff9187bb9ee0ec1b2f5a7"),
        ("still_picture.avif", "6f06c9fb62908bff0165dcbd3e51b143cc80619f46b41b382f8cf6e634b009bd"),
        ("fox.profile2.12bpc.yuv420.avif", "a324988b58d5e2a0865aa6d9161c6a10bd73a4098e67c57db986a4adc3de41e5"),
        ("hdr_cosmos01000_cicp9-16-9_yuv420_limited_qp10.avif", "7795531dda81d609b47c2172ad543750bda1bf576c5da9f040bd81127a2040fc"),
    ];

    // Samples the planar path refuses on purpose — a transform (crop / rotation), an overlay, monochrome
    // luma-only content, or an alpha channel the three planes cannot carry. They are pinned here so the
    // refusal stays a decision rather than drifting into a silent wrong answer, and each is still checked
    // to decode through the RGBA path.
    private static readonly (string Name, string Sha256)[] RefusedSamples =
    [
        ("Chimera_8bit_cropped_480x256.avif", "d86d67a6c37e61dfa34e071116daa467afe6304b9ca110ab87ba898631f262fc"),
        ("Chimera_10bit_cropped_to_1920x1008_with_HDR_metadata.avif", "b52996d7dc8bde2145770fc1977ccd45e7faf78c561599f325b48669d5ff6aee"),
        ("Monochrome.avif", "deeb37c2cf321d3ccacff085a6fed50cc774dd38d7ed271c15517ccd01bd7a4f"),
        ("Ronda_rotate90.avif", "3909699e338935e7934591c0bc20da5e698e5d968d29c29cc37c02de4576996b"),
        ("bbb_alpha_inverted.avif", "83d68084a93f043a89d10373f0ca26dafc988eec811b8076cabb2ff1580c1817"),
    ];

    private static string? CorpusDirectory => Environment.GetEnvironmentVariable("SIMDIMAGING_AVIF_CORPUS");

    /// <summary>
    /// What the reader needs when the corpus is absent. "Set SIMDIMAGING_AVIF_CORPUS" alone leaves them guessing
    /// which files, where they come from, and why the repository does not simply carry them.
    /// </summary>
    private static string MissingCorpusHint =>
        "SIMDIMAGING_AVIF_CORPUS is unset or empty; the P3 planar gate needs these files in one directory:" +
        string.Concat(Samples.Select(s => $"\n  {s.Name}  sha256={s.Sha256}")) +
        "\nwhy not committed: the samples are not CC0, so the repository never carries them." +
        "\nthen: SIMDIMAGING_AVIF_CORPUS=<dir> dotnet test --filter RealAvifPlanarTests -p:CodecSource=local-main";

    private static string MissingSamplesHint(string corpus) =>
        $"{corpus} does not hold every pinned sample. The gate compares all {Samples.Length} files:" +
        string.Concat(Samples.Select(s => $"\n  {s.Name}")) +
        "\n(the refusal test also pins " + RefusedSamples.Length + " samples that must decode through RGBA)";

    [Fact]
    public void PlanarDecode_MatchesCodecRgbaDecode_OnRealAvifSamples()
    {
        var corpus = CorpusDirectory;
        if (string.IsNullOrEmpty(corpus))
        {
            Assert.Skip(MissingCorpusHint);
            return;
        }

        var firstPath = Path.Combine(corpus, Samples[0].Name);
        if (!File.Exists(firstPath))
        {
            Assert.Skip(MissingSamplesHint(corpus));
            return;
        }

        // Probe with a real sample: under the NuGet codec no planar decoder is registered, so
        // TryImportPlanar returns false. Under -p:CodecSource=local-main it finds the AVIF decoder.
        if (!ImageImporter.TryImportPlanar(File.ReadAllBytes(firstPath), null, out _))
        {
            Assert.Skip("no registered planar decoder: the NuGet codec ships none, so build with -p:CodecSource=local-main (gates.sh step 7 does exactly this)");
            return;
        }

        var compared = 0;
        foreach (var (name, expectedSha) in Samples)
        {
            var path = Path.Combine(corpus, name);
            if (!File.Exists(path))
            {
                Assert.Skip(MissingSamplesHint(corpus));
                return;
            }

            var bytes = File.ReadAllBytes(path);
            var actualSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            actualSha.ShouldBe(expectedSha, $"SHA-256 mismatch for {name}; the corpus is not the pinned set");

            if (!ImageImporter.TryImportPlanar(bytes, null, out var maybeSurface))
                throw new InvalidDataException($"{name} has no planar decode path even though a decoder is registered");

            using var surface = maybeSurface!;
            using var reference = Image.Load(bytes);

            if (name.StartsWith("hdr_", StringComparison.Ordinal))
            {
                // This sample is the only BT.2020 content in the set. If the coefficients ever drift back
                // to BT.709's pair, this comparison is the thing that notices (0.35/255 instead of 0.001).
                surface.Descriptor.Color.Matrix.ShouldBe(MediaMatrixCoefficients.Bt2020Ncl,
                    $"{name} is the BT.2020 case; without it the coefficient mapping is untested");
                surface.Descriptor.Color.FullRange.ShouldBeFalse($"{name} is limited range");
            }

            var target = reference.Format is WorkingFormat.Rgba8 or WorkingFormat.Rgba16
                ? reference.Format
                : WorkingFormat.Rgba16;
            using var ours = ImageImporter.ToBuffer(
                surface, target, null, ConversionPolicy.BestEffort | ConversionPolicy.AllowUnknownColor, out _);

            ours.Width.ShouldBe(reference.Width, $"{name} width");
            ours.Height.ShouldBe(reference.Height, $"{name} height");

            var bpp = target.BytesPerPixel();
            var scale = target == WorkingFormat.Rgba8 ? 255.0 : 65535.0;
            var maxCodeDifference = target == WorkingFormat.Rgba8 ? 1 : 257;
            var samples = 0;
            for (var y = 0; y < ours.Height; y++)
            {
                var ourRow = ours.View.Row(y);
                var theirRow = reference[0].Pixels.View.Row(y);
                for (var x = 0; x < ours.Width; x++)
                {
                    var offset = x * bpp;
                    for (var c = 0; c < 3; c++)
                    {
                        var a = target == WorkingFormat.Rgba8
                            ? ourRow[offset + c]
                            : BitConverter.ToUInt16(ourRow[(offset + c * 2)..]);
                        var b = reference.Format == WorkingFormat.Rgba8
                            ? theirRow[offset + c]
                            : BitConverter.ToUInt16(theirRow[(offset + c * 2)..]);
                        var codeDifference = Math.Abs((long)a - b);
                        if (codeDifference > maxCodeDifference)
                        {
                            var diff = codeDifference * 255.0 / scale;
                            diff.ShouldBeLessThanOrEqualTo(1.0,
                                $"{name} at ({x},{y}) channel {c}: planar and RGBA paths disagree by {diff:F2}/255");
                        }
                    }

                    samples++;
                }
            }

            samples.ShouldBeGreaterThan(0, $"{name} produced no samples");
            compared++;
        }

        compared.ShouldBe(Samples.Length, "every pinned AVIF sample was compared");
    }

    [Fact]
    public void PlanarDecode_RefusesTransformedOverlayAndMonochromeSamples_ThatStillDecodeThroughRgba()
    {
        var corpus = CorpusDirectory;
        if (string.IsNullOrEmpty(corpus))
        {
            Assert.Skip(MissingCorpusHint);
            return;
        }

        var probe = Path.Combine(corpus, Samples[0].Name);
        if (!File.Exists(probe))
        {
            Assert.Skip(MissingSamplesHint(corpus));
            return;
        }

        if (!ImageImporter.TryImportPlanar(File.ReadAllBytes(probe), null, out _))
        {
            Assert.Skip("no registered planar decoder: the NuGet codec ships none, so build with -p:CodecSource=local-main (gates.sh step 7 does exactly this)");
            return;
        }

        foreach (var (name, expectedSha) in RefusedSamples)
        {
            var path = Path.Combine(corpus, name);
            if (!File.Exists(path))
            {
                Assert.Skip(MissingSamplesHint(corpus));
                return;
            }

            var bytes = File.ReadAllBytes(path);
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()
                .ShouldBe(expectedSha, $"SHA-256 mismatch for {name}");

            ImageImporter.TryImportPlanar(bytes, null, out var surface)
                .ShouldBeFalse($"{name} carries a transform, overlay or monochrome plane; the planar path must refuse it");
            surface.ShouldBeNull();

            // The refusal is about this path, not the file: the RGBA decode still works.
            using var decoded = Image.Load(bytes);
            decoded.Width.ShouldBeGreaterThan(0);
            decoded.Height.ShouldBeGreaterThan(0);
            if (name.Contains("alpha", StringComparison.Ordinal))
            {
                // Pinned so the alpha file is refused for the right reason: it really has a fourth sample,
                // and a three-plane surface would turn its transparency opaque without saying so.
                decoded.Info.Channels.ShouldBe(4, $"{name} carries alpha; the planar contract has three planes");
            }
        }
    }

    /// <summary>
    /// The entry that keeps the native representation has to keep the planes, not just the pixels: a load with
    /// <see cref="ImageRepresentation.Native"/> must hand over a three-plane surface whose matrix and range are
    /// the file's, and its deferred conversion must produce exactly what the surface boundary produces.
    /// </summary>
    [Fact]
    public void NativeLoad_KeepsThePlanarSurface_AndConvertsThroughTheSameBoundary()
    {
        var corpus = CorpusDirectory;
        if (string.IsNullOrEmpty(corpus))
        {
            Assert.Skip(MissingCorpusHint);
            return;
        }

        var path = Path.Combine(corpus, Samples[0].Name);
        if (!File.Exists(path))
        {
            Assert.Skip(MissingSamplesHint(corpus));
            return;
        }

        var bytes = File.ReadAllBytes(path);
        if (!ImageImporter.TryImportPlanar(bytes, null, out _))
        {
            Assert.Skip("no registered planar decoder: the NuGet codec ships none, so build with -p:CodecSource=local-main");
            return;
        }

        const ConversionPolicy policy = ConversionPolicy.BestEffort | ConversionPolicy.AllowUnknownColor;
        using var image = Image.Load(bytes, new LoadOptions
        {
            Representation = ImageRepresentation.Native,
            Conversion = policy,
        });

        image.Representation.ShouldBe(ImageRepresentation.Native);
        image.Surface.ShouldNotBeNull();
        image.Surface!.Descriptor.Layout.ShouldBe(ImageLayout.Planar);
        image.Surface.Descriptor.Planes.Count.ShouldBe(3);
        image.Color.Matrix.ShouldNotBe(MediaMatrixCoefficients.Identity,
            "the pixels are still YCbCr; the matrix is applied when the frame converts, not before");

        using var expected = ImageImporter.ToBuffer(image.Surface!, image.Format, null, policy, out _);
        var pixels = image[0].Pixels.View;

        image.Representation.ShouldBe(ImageRepresentation.Working);
        image.Surface.ShouldBeNull();
        image.Color.Matrix.ShouldBe(MediaMatrixCoefficients.Identity,
            "after the conversion the samples are RGB, and the matrix that produced them is no longer theirs");

        pixels.Width.ShouldBe(expected.Width);
        pixels.Height.ShouldBe(expected.Height);
        pixels.Span.SequenceEqual(expected.View.Span).ShouldBeTrue(
            "the deferred conversion is the surface boundary, so it cannot produce different bytes");
    }
}
