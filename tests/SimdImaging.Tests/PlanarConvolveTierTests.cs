using SimdImaging.Processing;

namespace SimdImaging.Tests;

/// <summary>
/// The shared stencil (<see cref="RowConvolve"/>) now has a fourth tier, and every operator that reaches it
/// inherits that tier: deconvolution, seam carving, gaussian and box blur. This machine has no AVX-512, so the
/// 512 path is exercised through <c>Vector512&lt;T&gt;</c>'s software implementation: the arithmetic — and
/// therefore the bytes — can be checked here, the throughput cannot.
/// <para>
/// All three paths must agree exactly, not approximately. The kernel's determinism argument is that the vector
/// axis is pixels and every lane sums its taps in ascending index order, so a lane's addition sequence is
/// character-for-character the scalar twin's. These tests are what stops that argument from becoming folklore.
/// </para>
/// </summary>
public class PlanarConvolveTierTests
{
    private static readonly float[] Gaussian = [1f / 16, 4f / 16, 6f / 16, 4f / 16, 1f / 16];

    [Fact]
    public void Separable_AllTiersAgreeExactly()
    {
        const int width = 97;      // odd width: the vector tail and the clamped prefix both get exercised
        const int height = 23;
        var source = Plane(width, height);
        var scalar = new float[width * height];
        var hardware = new float[width * height];
        var software512 = new float[width * height];

        WithTiers(
            scalarRun: () => PlanarConvolve.Separable(source, scalar, width, height, Gaussian),
            hardwareRun: () => PlanarConvolve.Separable(source, hardware, width, height, Gaussian),
            software512Run: () => PlanarConvolve.Separable(source, software512, width, height, Gaussian));

        hardware.ShouldBe(scalar);
        software512.ShouldBe(scalar);
    }

    [Fact]
    public void Sparse_AllTiersAgreeExactly()
    {
        const int width = 89;
        const int height = 17;
        var source = Plane(width, height);
        var scalar = new float[width * height];
        var hardware = new float[width * height];
        var software512 = new float[width * height];

        // A 15-tap motion PSF: dense enough to hit the vector body, sparse enough to use the tap walk.
        var taps = new SparseTap[15];
        for (var i = 0; i < taps.Length; i++)
            taps[i] = new SparseTap(i - 7, 0, 1f / 15);

        WithTiers(
            scalarRun: () => PlanarConvolve.Sparse(source, scalar, width, height, taps),
            hardwareRun: () => PlanarConvolve.Sparse(source, hardware, width, height, taps),
            software512Run: () => PlanarConvolve.Sparse(source, software512, width, height, taps));

        hardware.ShouldBe(scalar);
        software512.ShouldBe(scalar);
    }

    [Theory]
    [InlineData(1, 3)]
    [InlineData(7, 5)]
    [InlineData(33, 9)]
    [InlineData(97, 17)]
    [InlineData(257, 19)]
    public void Sparse_MatchesIndependentClampedReference(int width, int height)
    {
        // Cross both vector block sizes, the 64-tap batches and supports wider than the image.
        var source = Plane(width, height);
        var taps = Enumerable.Range(0, 137)
            .Select(i => new SparseTap(i % 23 - 11, i % 17 - 8, (i % 9 - 3) / 137f))
            .ToArray();
        var expected = new float[source.Length];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var sum = 0f;
            foreach (var tap in taps)
                sum += source[Math.Clamp(y + tap.Dy, 0, height - 1) * width
                    + Math.Clamp(x + tap.Dx, 0, width - 1)] * tap.Weight;
            expected[y * width + x] = sum;
        }

        var scalar = Enumerable.Repeat(float.NaN, source.Length + 16).ToArray();
        var hardware = (float[])scalar.Clone();
        var wide = (float[])scalar.Clone();
        WithTiers(
            () => PlanarConvolve.Sparse(source, scalar, width, height, taps),
            () => PlanarConvolve.Sparse(source, hardware, width, height, taps),
            () => PlanarConvolve.Sparse(source, wide, width, height, taps));
        foreach (var actual in new[] { scalar, hardware, wide })
        {
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(actual.AsSpan(0, source.Length)).ToArray()
                .ShouldBe(System.Runtime.InteropServices.MemoryMarshal.AsBytes(expected.AsSpan()).ToArray());
            actual.AsSpan(source.Length).ToArray().All(float.IsNaN).ShouldBeTrue();
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 9)]
    [InlineData(17, 3)]
    [InlineData(97, 9)]
    [InlineData(258, 5)]
    public void InterleavedHorizontal_MatchesIndependentReference(int width, int radius)
    {
        var random = new Random(173);
        var source = Enumerable.Range(0, width * 4).Select(_ => random.NextSingle() * 4f - 1f).ToArray();
        var kernel = Enumerable.Range(0, 2 * radius + 1).Select(i => (i + 1f) / 97f).ToArray();
        var expected = new float[source.Length];
        for (var x = 0; x < width; x++)
        for (var c = 0; c < 4; c++)
        {
            var sum = 0f;
            for (var k = -radius; k <= radius; k++)
                sum += source[Math.Clamp(x + k, 0, width - 1) * 4 + c] * kernel[k + radius];
            expected[x * 4 + c] = sum;
        }
        var scalar = new float[source.Length + 16];
        var hardware = new float[source.Length + 16];
        var wide = new float[source.Length + 16];
        WithTiers(
            () => RowConvolve.Horizontal(source, 0, width, scalar, 0, kernel, radius, channels: 4),
            () => RowConvolve.Horizontal(source, 0, width, hardware, 0, kernel, radius, channels: 4),
            () => RowConvolve.Horizontal(source, 0, width, wide, 0, kernel, radius, channels: 4));
        foreach (var actual in new[] { scalar, hardware, wide })
        {
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(actual.AsSpan(0, source.Length)).ToArray()
                .ShouldBe(System.Runtime.InteropServices.MemoryMarshal.AsBytes(expected.AsSpan()).ToArray());
            actual.AsSpan(source.Length).ToArray().ShouldAllBe(v => v == 0f);
        }
    }

    [Theory]
    [InlineData(0, 67)]
    [InlineData(9, 79)]
    [InlineData(31, 66)]
    [InlineData(94, 3)]
    public void CroppedHorizontal_UsesFullInputAndPacksOnlyTheRequestedColumns(int first, int count)
    {
        const int width = 97, radius = 9, inputStart = 7, outputStart = 3;
        var source = Plane(width * 4 + inputStart, 1);
        var kernel = Enumerable.Range(0, 2 * radius + 1).Select(i => (i + 1f) / 97f).ToArray();
        var expected = Enumerable.Repeat(-100f, outputStart + count * 4 + 5).ToArray();
        var actual = (float[])expected.Clone();
        for (var x = 0; x < count; x++)
        for (var c = 0; c < 4; c++)
        {
            var sum = 0f;
            for (var k = -radius; k <= radius; k++)
                sum += source[inputStart + Math.Clamp(first + x + k, 0, width - 1) * 4 + c] * kernel[k + radius];
            expected[outputStart + x * 4 + c] = sum;
        }
        void Check()
        {
            Array.Fill(actual, -100f);
            RowConvolve.Horizontal(source, inputStart, width, actual, outputStart, kernel, radius, 4, first, count);
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(actual.AsSpan()).SequenceEqual(
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(expected.AsSpan())).ShouldBeTrue();
        }
        WithTiers(Check, Check, Check);
        Should.Throw<ArgumentOutOfRangeException>(() => RowConvolve.Horizontal(source, inputStart, width,
            actual, outputStart, kernel, radius, 4, width - count + 1, count));
        Should.Throw<ArgumentOutOfRangeException>(() => RowConvolve.Horizontal(source, inputStart, width,
            actual, outputStart + 6, kernel, radius, 4, first, count));
    }

    [Fact]
    public void Vector512Hook_ReallySelectsTheWiderTier()
    {
        // Guards the two tests above from passing vacuously: if the hook stopped reaching the 512 branch they
        // would compare 256 against 256 and go green without ever running the tier they claim to check.
        try
        {
            RowConvolve.ForceScalar = true;
            RowConvolve.Use512.ShouldBeFalse("scalar is forced");

            RowConvolve.ForceScalar = false;
            RowConvolve.ForceVector512 = true;
            RowConvolve.Use512.ShouldBeTrue("the hook must select the 512 path");
        }
        finally
        {
            RowConvolve.ForceScalar = false;
            RowConvolve.ForceVector512 = false;
        }
    }

    [Fact]
    public void Blur_AllTiersAgreeExactly()
    {
        // RowConvolve is the stencil behind the separable blur too, so the tier contract cannot be a
        // deconvolution-only promise. Two things here are specific to the blur: alpha varies, so the
        // premultiply round trip is inside the comparison, and the blur convolves each channel inside the
        // same plane array it de-interleaved from — source and destination alias, which the stencil's
        // "every read of a block happens before its store" rule has to survive.
        const int width = 101;
        const int height = 37;
        using var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var pixels = image.WritablePixels;
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((i * 37 + (i >> 5) * 11) & 0xFF);

        var scalar = BlurBytes(image, scalar: true, wide: false);
        var hardware = BlurBytes(image, scalar: false, wide: false);
        var software512 = BlurBytes(image, scalar: false, wide: true);

        hardware.ShouldBe(scalar);
        software512.ShouldBe(scalar);
    }

    private static byte[] BlurBytes(Image image, bool scalar, bool wide)
    {
        try
        {
            RowConvolve.ForceScalar = scalar;
            RowConvolve.ForceVector512 = wide;
            using var blurred = FilterOps.GaussianBlur(image[0].Pixels.View, 3f);
            return blurred.View.Span.ToArray();
        }
        finally
        {
            RowConvolve.ForceScalar = false;
            RowConvolve.ForceVector512 = false;
        }
    }

    private static void WithTiers(Action scalarRun, Action hardwareRun, Action software512Run)
    {
        try
        {
            RowConvolve.ForceScalar = true;
            scalarRun();

            RowConvolve.ForceScalar = false;
            hardwareRun();

            RowConvolve.ForceVector512 = true;
            software512Run();
        }
        finally
        {
            RowConvolve.ForceScalar = false;
            RowConvolve.ForceVector512 = false;
        }
    }

    private static float[] Plane(int width, int height)
    {
        var plane = new float[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                plane[(y * width) + x] = (float)(Math.Sin((x * 0.7) + (y * 1.3)) * 0.5 + 0.5);
        return plane;
    }
}
