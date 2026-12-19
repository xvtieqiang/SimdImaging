using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>
/// Point operators: every output pixel depends on the same input pixel only. They work on straight alpha —
/// a colour adjustment must not change coverage, so alpha is never touched. Rounding and clamping happen
/// once, in <see cref="Pixels.WriteRowRaw"/>.
/// </summary>
public static class PointOps
{
    /// <summary>Inverts the colour channels; alpha is preserved.</summary>
    public static WorkingBuffer Invert(PixelView source, IPixelPool? pool = null) =>
        ApplyLut(source, pool, InvertRow());

    /// <summary>Adds <paramref name="amount"/> to the colour channels, in sample units (0.5 = half range).</summary>
    public static WorkingBuffer Brightness(PixelView source, float amount, IPixelPool? pool = null)
    {
        // NaN/+Inf used to pass straight through the float transform and silently produce a black image.
        // Untrusted/caller-mistake values must fail loudly, never degrade to a plausible-looking result.
        if (!float.IsFinite(amount))
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "Brightness must be finite.");

        return ApplyLut(source, pool, BrightnessRow(amount));
    }

    /// <summary>Multiplies the colour channels: 1 is identity, above 1 brightens, below 1 darkens.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="factor"/> is negative.</exception>
    public static WorkingBuffer Lightness(PixelView source, float factor, IPixelPool? pool = null) =>
        ApplyLut(source, pool, LightnessRow(factor));

    internal static RowTransform LightnessRow(float factor)
    {
        RequireFinite(factor, nameof(factor));
        ArgumentOutOfRangeException.ThrowIfNegative(factor);
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] *= factor;
                row[i + 1] *= factor;
                row[i + 2] *= factor;
            }
        };
    }

    /// <summary>Scales the colour channels around mid-grey: <c>(v - 0.5)·amount + 0.5</c>.</summary>
    public static WorkingBuffer Contrast(PixelView source, float amount, IPixelPool? pool = null) =>
        ApplyLut(source, pool, ContrastRow(amount));

    /// <summary>Scales colour away from its luma: <c>luma + (v - luma)·amount</c>; 0 is greyscale, 1 is identity.</summary>
    /// <param name="source">The pixels.</param>
    /// <param name="amount">0..1 (and beyond, to oversaturate).</param>
    /// <param name="bt709">True uses BT.709 luma weights, false BT.601.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Saturation(PixelView source, float amount, bool bt709 = false, IPixelPool? pool = null) =>
        ColorMatrixCore(source, SaturationCoefficients(amount, bt709), pool);

    internal static float[] SaturationCoefficients(float amount, bool bt709)
    {
        RequireFinite(amount, nameof(amount));
        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);

        // out_c = luma + (c - luma) * amount is linear in (r, g, b), so it is a matrix:
        //     out_c = Σ_j (amount·δ_cj + (1 - amount)·w_j) · c_j
        // Pushing it through the matrix path instead of a per-pixel float loop is what Grayscale and Sepia already
        // do; the old loop measured 0.67 ms against the oracle's 0.18 at 640x480. At amount = 0 the matrix is
        // exactly Grayscale's, so the two stay byte-identical (Saturation_ZeroEqualsGrayscale).
        var k = 1f - amount;
        return
        [
            amount + k * lr, k * lg, k * lb, 0f,
            k * lr, amount + k * lg, k * lb, 0f,
            k * lr, k * lg, amount + k * lb, 0f,
        ];
    }

    /// <summary>Replaces colour with its luma (BT.601 or BT.709); alpha is preserved.</summary>
    public static WorkingBuffer Grayscale(PixelView source, bool bt709 = false, IPixelPool? pool = null) =>
        ColorMatrixCore(source, GrayscaleCoefficients(bt709), pool);

    internal static float[] GrayscaleCoefficients(bool bt709)
    {
        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        return
        [
            lr, lg, lb, 0f,
            lr, lg, lb, 0f,
            lr, lg, lb, 0f,
        ];
    }

    /// <summary>Applies the sRGB-style power curve <c>v^(1/gamma)</c> to the colour channels.</summary>
    /// <param name="gamma">Greater than 0. 1 is identity, 2.2 approximates a display gamma decode.</param>
    public static WorkingBuffer Gamma(PixelView source, float gamma, IPixelPool? pool = null) =>
        ApplyLut(source, pool, GammaRow(gamma));

    internal static RowTransform GammaRow(float gamma)
    {
        if (!(gamma > 0f) || float.IsInfinity(gamma))
            throw new ArgumentOutOfRangeException(nameof(gamma), gamma, "Gamma must be finite and greater than 0.");

        var exponent = 1f / gamma;
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] = MathF.Pow(row[i], exponent);
                row[i + 1] = MathF.Pow(row[i + 1], exponent);
                row[i + 2] = MathF.Pow(row[i + 2], exponent);
            }
        };
    }

    /// <summary>
    /// One pass of work over a row of straight colour in 0..1 floats, four samples per pixel.
    /// </summary>
    /// <param name="row">The row's samples, RGBA per pixel.</param>
    /// <param name="width">Pixels in the row.</param>
    public delegate void RowTransform(Span<float> row, int width);

    /// <summary>The transform behind <see cref="Contrast"/>.</summary>
    /// <param name="amount">Contrast multiplier about mid-grey.</param>
    public static RowTransform ContrastRow(float amount)
    {
        RequireFinite(amount, nameof(amount));
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] = (row[i] - 0.5f) * amount + 0.5f;
                row[i + 1] = (row[i + 1] - 0.5f) * amount + 0.5f;
                row[i + 2] = (row[i + 2] - 0.5f) * amount + 0.5f;
            }
        };
    }

    /// <summary>The transform behind <see cref="Invert"/>.</summary>
    public static RowTransform InvertRow() => (row, width) =>
    {
        for (var i = 0; i < width * 4; i += 4)
        {
            row[i] = 1f - row[i];
            row[i + 1] = 1f - row[i + 1];
            row[i + 2] = 1f - row[i + 2];
        }
    };

    /// <summary>The transform behind <see cref="Brightness"/>.</summary>
    /// <param name="amount">Added to the colour channels, in sample units.</param>
    public static RowTransform BrightnessRow(float amount)
    {
        RequireFinite(amount, nameof(amount));
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] += amount;
                row[i + 1] += amount;
                row[i + 2] += amount;
            }
        };
    }

    /// <summary>The transform behind <see cref="Sepia"/>; channel-mixing, so it cannot be collapsed into tables.</summary>
    /// <param name="amount">Blend towards sepia, 0 to 1.</param>
    public static RowTransform SepiaRow(float amount = 1f)
    {
        RequireFinite(amount, nameof(amount));

        // Rejected rather than clamped. Truncating 2 to 1 would turn a caller's mistake into a plausible picture,
        // which is the failure mode the Brightness guard above exists to prevent.
        if (amount < 0f || amount > 1f)
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "Sepia blend must be within 0..1.");

        var a = amount;
        var inverse = 1f - a;
        var m0 = inverse + (0.393f * a);
        var m1 = 0.769f * a;
        var m2 = 0.189f * a;
        var m3 = 0.349f * a;
        var m4 = inverse + (0.686f * a);
        var m5 = 0.168f * a;
        var m6 = 0.272f * a;
        var m7 = 0.534f * a;
        var m8 = inverse + (0.131f * a);

        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                var r = row[i];
                var g = row[i + 1];
                var b = row[i + 2];
                row[i] = (m0 * r) + (m1 * g) + (m2 * b);
                row[i + 1] = (m3 * r) + (m4 * g) + (m5 * b);
                row[i + 2] = (m6 * r) + (m7 * g) + (m8 * b);
            }
        };
    }

    /// <summary>Test hook: forces the original float row path so the LUT twin can be compared byte for byte.</summary>
    internal static bool ForceScalarPoint;

    /// <summary>Caller mistakes must fail loudly: NaN/Infinity used to flow through a float transform and
    /// silently turn into a black (or fully clamped) image.</summary>
    private static void RequireFinite(float value, string name)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(name, value, "Value must be finite.");
    }

    /// <summary>
    /// For channel-independent operators on Rgba8, precompute the 256-entry byte LUT instead of doing
    /// eight float conversions per pixel. The scalar twin is the reference and must match exactly.
    /// </summary>
    private static WorkingBuffer ApplyLut(PixelView source, IPixelPool? pool, RowTransform transform)
    {
        if (ForceScalarPoint)
            return Apply(source, pool, transform);

        if (source.Format == WorkingFormat.Rgba8)
            return PointLut.ApplyRgba8(source, pool, transform);

        // Sixteen bits needs a 4 x 65536 table (512 KiB) to be worth building: below this the build costs more
        // than the float work it replaces. The threshold is a measurement, not a guess - see known-gaps.
        if (source.Format == WorkingFormat.Rgba16 && (long)source.Width * source.Height >= Lut16PixelFloor)
            return PointLut.ApplyRgba16(source, pool, transform);

        return Apply(source, pool, transform);
    }

    /// <summary>Pixels below which the 16-bit table costs more to build than it saves.</summary>
    /// <remarks>
    /// Building the table is 65536 transform invocations - about 2.3 ms, and it is paid on every call because the
    /// table is a reused buffer, not a cached result. The float row path costs roughly 5 ns per pixel, so the
    /// crossover sits near half a million pixels. The first value here was 16384, which is four times too low:
    /// at 640x360 invert read 0.19x against the oracle, six runs out of six, because a 230K-pixel image paid
    /// 2.3 ms to save 1.2.
    /// </remarks>
    internal const long Lut16PixelFloor = 512 * 1024;

    private static WorkingBuffer Apply(PixelView source, IPixelPool? pool, RowTransform transform)
    {
        var destination = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        ApplyInto(source, destination.View, 0, source.Height, 0, transform, 0, source.Width, 0);
        return destination;
    }

    internal static WorkingBuffer ApplyTransform(PixelView source, IPixelPool? pool, RowTransform transform) =>
        Apply(source, pool, transform);

    /// <summary>
    /// Writes a channel-independent transform straight into the caller's destination. The table selection
    /// mirrors <see cref="ApplyLut"/> for the band the kernel was handed, so the output is byte-identical to
    /// calling the operator on a band and copying the result.
    /// </summary>
    internal static void ApplyLutInto(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, RowTransform transform, int firstOutput, int outputColumns, int destinationX,
        Lazy<ushort[]> table)
    {
        if (outputColumns <= 0)
            outputColumns = source.Width - firstOutput;

        if (ForceScalarPoint)
        {
            ApplyInto(source, destination, destinationY, rows, sourceRowOffset, transform, firstOutput, outputColumns,
                destinationX);
            return;
        }

        if (source.Format == WorkingFormat.Rgba8)
        {
            PointLut.ApplyRgba8Into(source, destination, destinationY, rows, sourceRowOffset, transform, firstOutput,
                outputColumns, destinationX);
            return;
        }

        if (source.Format == WorkingFormat.Rgba16 && (long)source.Width * rows >= Lut16PixelFloor)
        {
            PointLut.ApplyRgba16Into(table.Value, source, destination, destinationY, rows, sourceRowOffset, firstOutput,
                outputColumns, destinationX);
            return;
        }

        ApplyInto(source, destination, destinationY, rows, sourceRowOffset, transform, firstOutput, outputColumns,
            destinationX);
    }

    internal static void ApplyInto(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, RowTransform transform, int firstOutput = 0, int outputColumns = 0, int destinationX = 0)
    {
        if (outputColumns <= 0)
            outputColumns = source.Width - firstOutput;

        if (RowParallel.IsInline(outputColumns, rows))
        {
            RowParallel.NoteInline();
            ApplyRows(source, destination, destinationY, rows, sourceRowOffset, transform, 0, rows, firstOutput,
                outputColumns, destinationX);
            return;
        }

        ApplyParallel(source, destination, destinationY, rows, sourceRowOffset, transform, firstOutput, outputColumns,
            destinationX);
    }

    private static void ApplyParallel(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, RowTransform transform, int firstOutput, int outputColumns, int destinationX)
    {
        RowParallel.For(outputColumns, rows, (start, end) => ApplyRows(source, destination, destinationY, rows,
            sourceRowOffset, transform, start, end, firstOutput, outputColumns, destinationX));
    }

    private static void ApplyRows(PixelView source, PixelView destination, int destinationY, int rows,
        int sourceRowOffset, RowTransform transform, int start, int end, int firstOutput, int outputColumns,
        int destinationX)
    {
        // One scratch row per worker: FloatScratch is thread-local, so bands never share a buffer.
        var row = FloatScratch.Rent(outputColumns * 4);
        var pixelBytes = source.Format.BytesPerPixel();
        try
        {
            for (var y = start; y < end; y++)
            {
                var from = source.Row(sourceRowOffset + y).Slice(firstOutput * pixelBytes, outputColumns * pixelBytes);
                var to = destination.Row(destinationY + y).Slice(destinationX * pixelBytes, outputColumns * pixelBytes);
                Pixels.ReadRowRaw(from, outputColumns, source.Format, row);
                transform(row, outputColumns);
                Pixels.WriteRowRaw(row, outputColumns, source.Format, to);
            }
        }
        finally
        {
            FloatScratch.Return(row);
        }
    }

    /// <summary>Reduces each colour channel to <paramref name="levels"/> evenly spaced values.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="levels"/> is less than 2.</exception>
    public static WorkingBuffer Posterize(PixelView source, int levels, IPixelPool? pool = null) =>
        ApplyLut(source, pool, PosterizeRow(levels));

    internal static RowTransform PosterizeRow(int levels)
    {
        if (levels < 2)
            throw new ArgumentOutOfRangeException(nameof(levels), levels, "Posterize needs at least 2 levels.");

        var steps = levels - 1;
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] = MathF.Round(row[i] * steps) / steps;
                row[i + 1] = MathF.Round(row[i + 1] * steps) / steps;
                row[i + 2] = MathF.Round(row[i + 2] * steps) / steps;
            }
        };
    }

    /// <summary>Black or white by luma against <paramref name="threshold"/> (0..1); alpha is preserved.</summary>
    public static WorkingBuffer Threshold(PixelView source, float threshold, bool bt709 = false,
        IPixelPool? pool = null) =>
        Apply(source, pool, ThresholdRow(threshold, bt709));

    internal static RowTransform ThresholdRow(float threshold, bool bt709)
    {
        if (!(threshold >= 0f) || threshold > 1f)
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "Threshold must be within 0..1.");

        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                var luma = row[i] * lr + row[i + 1] * lg + row[i + 2] * lb;
                var value = luma >= threshold ? 1f : 0f;
                row[i] = value;
                row[i + 1] = value;
                row[i + 2] = value;
            }
        };
    }

    /// <summary>
    /// Applies a 3×4 colour matrix (row-major: <c>R' = m0·R + m1·G + m2·B + m3</c>). Alpha is untouched.
    /// Values are straight samples in [0,1] for integer formats.
    /// </summary>
    /// <exception cref="ArgumentException">The matrix is not 12 floats.</exception>
    public static WorkingBuffer ColorMatrix(PixelView source, ReadOnlySpan<float> matrix, IPixelPool? pool = null)
    {
        ValidateMatrix(matrix);
        return ColorMatrixCore(source, matrix, pool);
    }

    internal static void ValidateMatrix(ReadOnlySpan<float> matrix)
    {
        if (matrix.Length != 12)
            throw new ArgumentException("A colour matrix needs 12 floats (3 rows × 4 columns).", nameof(matrix));
        for (var i = 0; i < matrix.Length; i++)
            RequireFinite(matrix[i], nameof(matrix));
    }

    private static WorkingBuffer ColorMatrixCore(PixelView source, ReadOnlySpan<float> matrix, IPixelPool? pool)
    {
        var output = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        try
        {
            ColorMatrixInto(source, matrix, output.View, 0, source.Height, 0);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    internal static void ColorMatrixInto(PixelView source, ReadOnlySpan<float> matrix, PixelView destination,
        int destinationY, int rows, int sourceOffset, int firstOutput = 0, int outputColumns = 0,
        int destinationX = 0)
    {
        if (outputColumns <= 0) outputColumns = source.Width - firstOutput;
        if (source.Format == WorkingFormat.Rgba8 && !ForceScalarPoint)
        {
            PointLut.ApplyMatrixRgba8Into(source, matrix, destination, destinationY, rows, sourceOffset,
                firstOutput, outputColumns, destinationX);
            return;
        }
        if (RowParallel.IsInline(outputColumns, rows))
        {
            RowParallel.NoteInline();
            ApplyColorMatrixRows(source, destination, destinationY, sourceOffset, matrix, 0, rows,
                firstOutput, outputColumns, destinationX);
            return;
        }
        ApplyColorMatrixParallel(source, destination, destinationY, rows, sourceOffset, matrix,
            firstOutput, outputColumns, destinationX);
    }

    private static void ApplyColorMatrixParallel(PixelView source, PixelView destination, int destinationY,
        int rows, int sourceOffset, ReadOnlySpan<float> matrix, int firstOutput, int outputColumns,
        int destinationX)
    {
        var coefficients = matrix.ToArray();
        RowParallel.For(outputColumns, rows,
            (start, end) => ApplyColorMatrixRows(source, destination, destinationY, sourceOffset, coefficients,
                start, end, firstOutput, outputColumns, destinationX));
    }

    private static void ApplyColorMatrixRows(PixelView source, PixelView destination, int destinationY,
        int sourceOffset, ReadOnlySpan<float> coefficients, int start, int end, int firstOutput,
        int outputColumns, int destinationX)
    {
        var samples = outputColumns * 4;
        var pixelBytes = source.Format.BytesPerPixel();
        var row = FloatScratch.Rent(samples);
        try
        {
            for (var y = start; y < end; y++)
            {
                Pixels.ReadRowRaw(source.Row(sourceOffset + y).Slice(firstOutput * pixelBytes, outputColumns * pixelBytes),
                    outputColumns, source.Format, row);
                for (var i = 0; i < samples; i += 4)
                {
                    var r = row[i];
                    var g = row[i + 1];
                    var b = row[i + 2];
                    row[i] = coefficients[0] * r + coefficients[1] * g + coefficients[2] * b + coefficients[3];
                    row[i + 1] = coefficients[4] * r + coefficients[5] * g + coefficients[6] * b + coefficients[7];
                    row[i + 2] = coefficients[8] * r + coefficients[9] * g + coefficients[10] * b + coefficients[11];
                }
                Pixels.WriteRowRaw(row, outputColumns, source.Format,
                    destination.Row(destinationY + y).Slice(destinationX * pixelBytes, outputColumns * pixelBytes));
            }
        }
        finally { FloatScratch.Return(row); }
    }

    /// <summary>Rotates hue by <paramref name="degrees"/> using the standard RGB axis rotation.</summary>
    public static WorkingBuffer HueRotate(PixelView source, float degrees, IPixelPool? pool = null) =>
        ColorMatrixCore(source, HueRotateCoefficients(degrees), pool);

    internal static float[] HueRotateCoefficients(float degrees)
    {
        RequireFinite(degrees, nameof(degrees));
        var radians = degrees * MathF.PI / 180f;
        var cos = MathF.Cos(radians);
        var sin = MathF.Sin(radians);

        return
        [
            0.213f + cos * 0.787f - sin * 0.213f, 0.715f - cos * 0.715f - sin * 0.715f, 0.072f - cos * 0.072f + sin * 0.928f, 0f,
            0.213f - cos * 0.213f + sin * 0.143f, 0.715f + cos * 0.285f + sin * 0.140f, 0.072f - cos * 0.072f - sin * 0.283f, 0f,
            0.213f - cos * 0.213f - sin * 0.787f, 0.715f - cos * 0.715f + sin * 0.715f, 0.072f + cos * 0.928f + sin * 0.072f, 0f,
        ];
    }

    /// <summary>Blends towards a sepia tone; <paramref name="amount"/> 0 is identity, 1 is full sepia.</summary>
    public static WorkingBuffer Sepia(PixelView source, float amount = 1f, IPixelPool? pool = null) =>
        ColorMatrixCore(source, SepiaCoefficients(amount), pool);

    internal static float[] SepiaCoefficients(float amount)
    {
        RequireFinite(amount, nameof(amount));

        // Rejected rather than clamped. Truncating 2 to 1 would turn a caller's mistake into a plausible picture,
        // which is the failure mode the Brightness guard above exists to prevent.
        if (amount < 0f || amount > 1f)
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "Sepia blend must be within 0..1.");

        var a = amount;
        var inverse = 1f - a;

        return
        [
            inverse + 0.393f * a, 0.769f * a, 0.189f * a, 0f,
            0.349f * a, inverse + 0.686f * a, 0.168f * a, 0f,
            0.272f * a, 0.534f * a, inverse + 0.131f * a, 0f,
        ];
    }

    /// <summary>
    /// Levels: maps <paramref name="inputBlack"/>..<paramref name="inputWhite"/> onto
    /// <paramref name="outputBlack"/>..<paramref name="outputWhite"/> through a gamma curve. One 1024-entry
    /// lookup, so the power function runs per table slot rather than per pixel.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The input range is empty or gamma is not positive.</exception>
    public static WorkingBuffer Levels(PixelView source, float inputBlack, float inputWhite, float gamma,
        float outputBlack = 0f, float outputWhite = 1f, IPixelPool? pool = null) =>
        ApplyLut(source, pool, LevelsRow(inputBlack, inputWhite, gamma, outputBlack, outputWhite));

    internal static RowTransform LevelsRow(float inputBlack, float inputWhite, float gamma, float outputBlack,
        float outputWhite)
    {
        RequireFinite(inputBlack, nameof(inputBlack));
        RequireFinite(inputWhite, nameof(inputWhite));
        RequireFinite(gamma, nameof(gamma));
        RequireFinite(outputBlack, nameof(outputBlack));
        RequireFinite(outputWhite, nameof(outputWhite));
        if (!(inputWhite > inputBlack))
            throw new ArgumentOutOfRangeException(nameof(inputWhite), inputWhite, "inputWhite must be greater than inputBlack.");
        if (!(gamma > 0f) || float.IsInfinity(gamma))
            throw new ArgumentOutOfRangeException(nameof(gamma), gamma, "Gamma must be finite and positive.");

        const int Size = 1024;
        var lut = new float[Size];
        var span = inputWhite - inputBlack;
        var exponent = 1f / gamma;
        for (var i = 0; i < Size; i++)
        {
            var value = i / (Size - 1f);
            var normalised = Math.Clamp((value - inputBlack) / span, 0f, 1f);
            lut[i] = outputBlack + (outputWhite - outputBlack) * MathF.Pow(normalised, exponent);
        }

        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] = Lookup(row[i]);
                row[i + 1] = Lookup(row[i + 1]);
                row[i + 2] = Lookup(row[i + 2]);
            }

            float Lookup(float value)
            {
                var index = (int)(value * (Size - 1) + 0.5f);
                return lut[Math.Clamp(index, 0, Size - 1)];
            }
        };
    }

    /// <summary>Clamps the colour channels into [<paramref name="low"/>, <paramref name="high"/>]; alpha untouched.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The range is inverted or outside 0..1.</exception>
    public static WorkingBuffer Clamp(PixelView source, float low, float high, IPixelPool? pool = null) =>
        ApplyLut(source, pool, ClampRow(low, high));

    internal static RowTransform ClampRow(float low, float high)
    {
        RequireFinite(low, nameof(low));
        RequireFinite(high, nameof(high));
        if (low < 0f || high > 1f || low > high)
            throw new ArgumentOutOfRangeException(nameof(low), low, "The clamp range must satisfy 0 <= low <= high <= 1.");

        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] = Math.Clamp(row[i], low, high);
                row[i + 1] = Math.Clamp(row[i + 1], low, high);
                row[i + 2] = Math.Clamp(row[i + 2], low, high);
            }
        };
    }

    /// <summary>Makes every pixel fully transparent or fully opaque by its alpha, without changing colour.</summary>
    public static WorkingBuffer AlphaThreshold(PixelView source, float threshold = 0.5f, IPixelPool? pool = null) =>
        ApplyLut(source, pool, AlphaThresholdRow(threshold));

    internal static RowTransform AlphaThresholdRow(float threshold)
    {
        if (!(threshold >= 0f) || threshold > 1f)
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "Threshold must be within 0..1.");

        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
                row[i + 3] = row[i + 3] >= threshold ? 1f : 0f;
        };
    }

    /// <summary>Stretches each colour channel's min..max to the full range; a flat channel is left alone.</summary>
    public static WorkingBuffer Normalize(PixelView source, IPixelPool? pool = null)
    {
        var row = new float[source.Width * 4];
        Span<float> minimum = [1f, 1f, 1f];
        Span<float> maximum = [0f, 0f, 0f];

        for (var y = 0; y < source.Height; y++)
        {
            Pixels.ReadRowRaw(source.Row(y), source.Width, source.Format, row);
            for (var i = 0; i < source.Width * 4; i += 4)
            {
                for (var c = 0; c < 3; c++)
                {
                    minimum[c] = Math.Min(minimum[c], row[i + c]);
                    maximum[c] = Math.Max(maximum[c], row[i + c]);
                }
            }
        }

        // Arrays, not stackalloc: these are captured by the row lambda below.
        var offset = new float[3];
        var scale = new float[3];
        for (var c = 0; c < 3; c++)
        {
            var span = maximum[c] - minimum[c];
            offset[c] = minimum[c];
            scale[c] = span > 0f ? 1f / span : 0f;
        }

        return Apply(source, pool, (values, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                for (var c = 0; c < 3; c++)
                {
                    values[i + c] = scale[c] > 0f ? (values[i + c] - offset[c]) * scale[c] : values[i + c];
                }
            }
        });
    }

    /// <summary>
    /// Vibrance: saturation boost weighted by how unsaturated the pixel already is, so already-saturated
    /// colours move less than muted ones.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="amount">-1..1; 0 is identity, positive boosts, negative mutes.</param>
    /// <param name="bt709">True uses BT.709 luma weights.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Vibrance(PixelView source, float amount, bool bt709 = false, IPixelPool? pool = null) =>
        Apply(source, pool, VibranceRow(amount, bt709));

    internal static RowTransform VibranceRow(float amount, bool bt709)
    {
        RequireFinite(amount, nameof(amount));
        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                var r = row[i];
                var g = row[i + 1];
                var b = row[i + 2];
                var luma = r * lr + g * lg + b * lb;

                var max = MathF.Max(r, MathF.Max(g, b));
                var min = MathF.Min(r, MathF.Min(g, b));
                var saturation = max - min;

                var factor = 1f + amount * (1f - saturation);
                row[i] = luma + (r - luma) * factor;
                row[i + 1] = luma + (g - luma) * factor;
                row[i + 2] = luma + (b - luma) * factor;
            }
        };
    }

    /// <summary>White-balance shift: positive warms (more red, less blue), negative cools.</summary>
    /// <param name="source">The pixels.</param>
    /// <param name="amount">-1..1; 0 is identity.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Temperature(PixelView source, float amount, IPixelPool? pool = null) =>
        ApplyLut(source, pool, TemperatureRow(amount));

    internal static RowTransform TemperatureRow(float amount)
    {
        RequireFinite(amount, nameof(amount));

        // Same rule as sepia: ±1 is where the shift stops meaning anything, so going past it is a mistake worth
        // reporting rather than a value worth truncating.
        if (amount < -1f || amount > 1f)
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "Temperature shift must be within -1..1.");

        var clamped = amount;
        var redGain = 1f + clamped * 0.3f;
        var blueGain = 1f - clamped * 0.3f;

        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] *= redGain;
                row[i + 2] *= blueGain;
            }
        };
    }

    /// <summary>Blends the colour towards <paramref name="tint"/>; alpha is untouched.</summary>
    /// <param name="source">The pixels.</param>
    /// <param name="tint">The target colour.</param>
    /// <param name="amount">0..1 blend weight.</param>
    /// <param name="pool">Where the destination is rented.</param>
    public static WorkingBuffer Tint(PixelView source, RgbaColor tint, float amount = 0.5f, IPixelPool? pool = null) =>
        ApplyLut(source, pool, TintRow(tint, amount));

    internal static RowTransform TintRow(RgbaColor tint, float amount)
    {
        RequireFinite(amount, nameof(amount));
        var weight = Math.Clamp(amount, 0f, 1f);
        var (tr, tg, tb) = (tint.R / 255f, tint.G / 255f, tint.B / 255f);

        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] += (tr - row[i]) * weight;
                row[i + 1] += (tg - row[i + 1]) * weight;
                row[i + 2] += (tb - row[i + 2]) * weight;
            }
        };
    }

    /// <summary>
    /// Colour balance across shadows, midtones and highlights. Each tonal range gets a smooth weight from the
    /// pixel's luma — <c>(1-l)²</c>, <c>1 - s - h</c>, <c>l²</c> — so the three ranges sum to 1 and no
    /// brightness is created or lost.
    /// </summary>
    public static WorkingBuffer ColorBalance(PixelView source, ColorBalanceShifts shadows, ColorBalanceShifts midtones,
        ColorBalanceShifts highlights, bool bt709 = false, IPixelPool? pool = null) =>
        Apply(source, pool, ColorBalanceRow(shadows, midtones, highlights, bt709));

    internal static RowTransform ColorBalanceRow(ColorBalanceShifts shadows, ColorBalanceShifts midtones,
        ColorBalanceShifts highlights, bool bt709)
    {
        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                var luma = row[i] * lr + row[i + 1] * lg + row[i + 2] * lb;
                var shadowWeight = (1f - luma) * (1f - luma);
                var highlightWeight = luma * luma;
                var midWeight = Math.Max(0f, 1f - shadowWeight - highlightWeight);

                row[i] += shadows.R * shadowWeight + midtones.R * midWeight + highlights.R * highlightWeight;
                row[i + 1] += shadows.G * shadowWeight + midtones.G * midWeight + highlights.G * highlightWeight;
                row[i + 2] += shadows.B * shadowWeight + midtones.B * midWeight + highlights.B * highlightWeight;
            }
        };
    }

    /// <summary>Reorders the colour channels; 0 = R, 1 = G, 2 = B. Alpha is untouched.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A source index is outside 0..2.</exception>
    public static WorkingBuffer ChannelSwap(PixelView source, int redSource, int greenSource, int blueSource,
        IPixelPool? pool = null) =>
        Apply(source, pool, ChannelSwapRow(redSource, greenSource, blueSource));

    internal static RowTransform ChannelSwapRow(int redSource, int greenSource, int blueSource)
    {
        if ((uint)redSource > 2 || (uint)greenSource > 2 || (uint)blueSource > 2)
            throw new ArgumentOutOfRangeException(nameof(redSource), "Channel indices must be 0..2.");

        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                var r = row[i];
                var g = row[i + 1];
                var b = row[i + 2];
                Span<float> channels = [r, g, b];
                row[i] = channels[redSource];
                row[i + 1] = channels[greenSource];
                row[i + 2] = channels[blueSource];
            }
        };
    }

    /// <summary>Pure black or white by luma; a hard threshold with no in-between values.</summary>
    public static WorkingBuffer BlackWhite(PixelView source, float threshold = 0.5f, bool bt709 = false,
        IPixelPool? pool = null) =>
        Apply(source, pool, BlackWhiteRow(threshold, bt709));

    internal static RowTransform BlackWhiteRow(float threshold, bool bt709)
    {
        RequireFinite(threshold, nameof(threshold));
        if (!(threshold >= 0f) || threshold > 1f)
            throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "Threshold must be within 0..1.");

        var (lr, lg, lb) = bt709 ? (0.2126f, 0.7152f, 0.0722f) : (0.299f, 0.587f, 0.114f);
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                var luma = row[i] * lr + row[i + 1] * lg + row[i + 2] * lb;
                var value = luma >= threshold ? 1f : 0f;
                row[i] = value;
                row[i + 1] = value;
                row[i + 2] = value;
            }
        };
    }

    /// <summary>Multiplies alpha by <paramref name="opacity"/>; colour is untouched.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="opacity"/> is outside 0..1.</exception>
    public static WorkingBuffer Opacity(PixelView source, float opacity, IPixelPool? pool = null) =>
        ApplyLut(source, pool, OpacityRow(opacity));

    internal static RowTransform OpacityRow(float opacity)
    {
        if (!(opacity >= 0f) || opacity > 1f)
            throw new ArgumentOutOfRangeException(nameof(opacity), opacity, "Opacity must be within 0..1.");

        return (row, width) =>
        {
            for (var i = 3; i < width * 4; i += 4)
                row[i] *= opacity;
        };
    }

    /// <summary>
    /// Curves: a tonal transfer function through control points, evaluated with monotone cubic (Fritsch–Carlson)
    /// interpolation so the curve never overshoots between points — an S-curve must not invert locally.
    /// </summary>
    /// <param name="source">The pixels.</param>
    /// <param name="points">At least two points, sorted by X; the ends are extended flat.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <exception cref="ArgumentException">Fewer than two points, or X is not strictly increasing.</exception>
    public static WorkingBuffer Curves(PixelView source, ReadOnlySpan<CurvePoint> points, IPixelPool? pool = null) =>
        ApplyLut(source, pool, CurvesRow(points));

    internal static RowTransform CurvesRow(ReadOnlySpan<CurvePoint> points)
    {
        if (points.Length < 2)
            throw new ArgumentException("Curves needs at least two control points.", nameof(points));

        var xs = new float[points.Length];
        var ys = new float[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            xs[i] = points[i].X;
            ys[i] = points[i].Y;
            if (i > 0 && xs[i] <= xs[i - 1])
                throw new ArgumentException("Control points must be sorted by strictly increasing X.", nameof(points));
        }

        var tangents = ComputeMonotoneTangents(xs, ys);

        const int Size = 1024;
        var lut = new float[Size];
        for (var i = 0; i < Size; i++)
            lut[i] = Evaluate(xs, ys, tangents, i / (Size - 1f));

        // ApplyLut, not Apply. On Rgba8 the byte path runs this exact closure once per byte value and
        // thereafter costs four table loads per pixel instead of eight float conversions — measured 3.6 ms
        // down to 0.4 ms at 800×600. PointLut builds the table through the same ReadRowRaw/WriteRowRaw pair
        // the float path uses, so the bytes match by construction; PointLutTests holds Curves to that
        // like every other operator on the fast path. Non-Rgba8 falls through to the float path unchanged.
        return (row, width) =>
        {
            for (var i = 0; i < width * 4; i += 4)
            {
                row[i] = Lookup(row[i]);
                row[i + 1] = Lookup(row[i + 1]);
                row[i + 2] = Lookup(row[i + 2]);
            }

            float Lookup(float value)
            {
                var index = (int)(value * (Size - 1) + 0.5f);
                return lut[Math.Clamp(index, 0, Size - 1)];
            }
        };
    }

    private static float[] ComputeMonotoneTangents(float[] xs, float[] ys)
    {
        var count = xs.Length;
        var slopes = new float[count - 1];
        for (var i = 0; i < count - 1; i++)
            slopes[i] = (ys[i + 1] - ys[i]) / (xs[i + 1] - xs[i]);

        var tangents = new float[count];
        tangents[0] = slopes[0];
        tangents[count - 1] = slopes[count - 2];
        for (var i = 1; i < count - 1; i++)
        {
            if (slopes[i - 1] * slopes[i] <= 0f)
                tangents[i] = 0f;                       // local extremum: flat tangent, no overshoot
            else
                tangents[i] = (slopes[i - 1] + slopes[i]) / 2f;
        }

        // Fritsch-Carlson limiter: keep each tangent inside the circle of radius 3 around the slope.
        for (var i = 0; i < count - 1; i++)
        {
            if (slopes[i] == 0f)
            {
                tangents[i] = 0f;
                tangents[i + 1] = 0f;
                continue;
            }

            var a = tangents[i] / slopes[i];
            var b = tangents[i + 1] / slopes[i];
            var lengthSquared = a * a + b * b;
            if (lengthSquared > 9f)
            {
                var scale = 3f / MathF.Sqrt(lengthSquared);
                tangents[i] = scale * a * slopes[i];
                tangents[i + 1] = scale * b * slopes[i];
            }
        }

        return tangents;
    }

    private static float Evaluate(float[] xs, float[] ys, float[] tangents, float x)
    {
        if (x <= xs[0]) return ys[0];
        if (x >= xs[^1]) return ys[^1];

        var i = 0;
        while (i < xs.Length - 2 && x > xs[i + 1])
            i++;

        var h = xs[i + 1] - xs[i];
        var t = (x - xs[i]) / h;
        var t2 = t * t;
        var t3 = t2 * t;

        var h00 = 2f * t3 - 3f * t2 + 1f;
        var h10 = t3 - 2f * t2 + t;
        var h01 = -2f * t3 + 3f * t2;
        var h11 = t3 - t2;

        return h00 * ys[i] + h10 * h * tangents[i] + h01 * ys[i + 1] + h11 * h * tangents[i + 1];
    }

}
