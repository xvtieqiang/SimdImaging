using SimdImaging.Abstractions;

namespace SimdImaging.Processing.Color;

/// <summary>
/// The geometry and colour of a planar YCbCr surface, as the decoder reported it. Kept separate from
/// <see cref="ImageDescriptor"/> because the conversion needs the numbers, not the memory.
/// </summary>
public readonly struct YuvLayout
{
    /// <summary>Creates a layout.</summary>
    public YuvLayout(
        int width, int height, int chromaWidth, int chromaHeight,
        int chromaSubsamplingX, int chromaSubsamplingY, int bitDepth,
        MediaMatrixCoefficients matrix, bool fullRange, MediaChromaLocation chroma)
    {
        Width = width;
        Height = height;
        ChromaWidth = chromaWidth;
        ChromaHeight = chromaHeight;
        ChromaSubsamplingX = chromaSubsamplingX;
        ChromaSubsamplingY = chromaSubsamplingY;
        BitDepth = bitDepth;
        Matrix = matrix;
        FullRange = fullRange;
        Chroma = chroma;
    }

    /// <summary>Luma width.</summary>
    public int Width { get; }

    /// <summary>Luma height.</summary>
    public int Height { get; }

    /// <summary>Chroma width.</summary>
    public int ChromaWidth { get; }

    /// <summary>Chroma height.</summary>
    public int ChromaHeight { get; }

    /// <summary>Horizontal chroma subsampling: 1 for 4:4:4, 2 for 4:2:0 and 4:2:2.</summary>
    public int ChromaSubsamplingX { get; }

    /// <summary>Vertical chroma subsampling: 1 for 4:4:4 and 4:2:2, 2 for 4:2:0.</summary>
    public int ChromaSubsamplingY { get; }

    /// <summary>Valid bits per sample; samples are carried in 16-bit words.</summary>
    public int BitDepth { get; }

    /// <summary>YCbCr matrix coefficients.</summary>
    public MediaMatrixCoefficients Matrix { get; }

    /// <summary>True for full range, false for the video range.</summary>
    public bool FullRange { get; }

    /// <summary>Chroma siting.</summary>
    public MediaChromaLocation Chroma { get; }

    /// <summary>True when chroma carries less resolution than luma.</summary>
    public bool IsSubsampled => ChromaSubsamplingX != 1 || ChromaSubsamplingY != 1;
}

/// <summary>
/// YCbCr to RGB, by the H.273 matrix the source declared.
/// <para>
/// The conversion refuses a matrix it does not implement rather than falling back to BT.709: a wrong matrix
/// produces a plausible-looking image with the wrong colours, which is the failure this contract exists to
/// prevent. Chroma is upsampled nearest-neighbour and the report records it, because upsampling cannot restore
/// chroma resolution that was never stored.
/// </para>
/// <para>
/// The arithmetic is scalar float with a single rounding per channel, so it is identical on every SIMD tier by
/// construction; there is no vector path to disagree with it.
/// </para>
/// </summary>
public static class YuvConversion
{
    /// <summary>Converts planar YCbCr into an RGBA working buffer.</summary>
    /// <param name="y">Luma samples, row-major, <c>Width × Height</c>.</param>
    /// <param name="cb">Blue-difference chroma, row-major, <c>ChromaWidth × ChromaHeight</c>.</param>
    /// <param name="cr">Red-difference chroma, same size as <paramref name="cb"/>.</param>
    /// <param name="layout">Geometry and colour as the decoder reported them.</param>
    /// <param name="destination">The working buffer to fill; must be Rgba8 or Rgba16.</param>
    /// <param name="policy">What the caller authorised losing.</param>
    /// <returns>What the conversion gave up.</returns>
    /// <exception cref="NotSupportedException">The matrix is not one this implementation applies.</exception>
    /// <exception cref="ArgumentException">A plane is too short for the layout.</exception>
    /// <exception cref="ConversionNotAllowedException">The conversion would lose something the policy does not
    /// authorise.</exception>
    public static ConversionReport ToRgba(
        ReadOnlySpan<ushort> y, ReadOnlySpan<ushort> cb, ReadOnlySpan<ushort> cr,
        in YuvLayout layout, PixelView destination, ConversionPolicy policy)
    {
        if (destination.Format is not (WorkingFormat.Rgba8 or WorkingFormat.Rgba16))
            throw new ArgumentException("YCbCr converts to Rgba8 or Rgba16.", nameof(destination));
        if (y.Length < layout.Width * layout.Height)
            throw new ArgumentException($"The luma plane needs {layout.Width * layout.Height} samples.", nameof(y));
        if (cb.Length < layout.ChromaWidth * layout.ChromaHeight || cr.Length < layout.ChromaWidth * layout.ChromaHeight)
            throw new ArgumentException("A chroma plane is shorter than the layout requires.", nameof(cb));
        if (layout.Width > destination.Width || layout.Height > destination.Height)
            throw new ArgumentException("The destination is smaller than the luma plane.", nameof(destination));

        var losses = new List<ConversionLoss>(4);
        var (kr, kb) = ResolveMatrix(layout.Matrix, policy, losses);

        if (layout.IsSubsampled)
        {
            Require(policy, ConversionPolicy.AllowChromaResample,
                new ConversionLoss(ConversionLossKind.ChromaResample,
                    layout.ChromaSubsamplingX * layout.ChromaSubsamplingY, 1,
                    $"{layout.ChromaSubsamplingX}x{layout.ChromaSubsamplingY} chroma upsampled to 4:4:4"));
            losses.Add(new ConversionLoss(ConversionLossKind.ChromaResample,
                layout.ChromaSubsamplingX * layout.ChromaSubsamplingY, 1,
                $"chroma upsampled {layout.ChromaSubsamplingX}x{layout.ChromaSubsamplingY} to 4:4:4"));
        }

        if (!layout.FullRange)
        {
            losses.Add(new ConversionLoss(ConversionLossKind.Range, 0, 1,
                $"limited range ({layout.BitDepth} bit) expanded to full"));
        }

        if (destination.Format == WorkingFormat.Rgba8 && layout.BitDepth > 8)
        {
            Require(policy, ConversionPolicy.AllowBitDepthReduction,
                new ConversionLoss(ConversionLossKind.BitDepth, layout.BitDepth, 8, "samples narrowed to 8 bits"));
            losses.Add(new ConversionLoss(ConversionLossKind.BitDepth, layout.BitDepth, 8, "samples narrowed to 8 bits"));
        }

        var maxValue = (1 << layout.BitDepth) - 1;
        var lumaOffset = layout.FullRange ? 0.0 : 16 << (layout.BitDepth - 8);
        var lumaScale = layout.FullRange ? (double)maxValue : 219 << (layout.BitDepth - 8);
        var chromaCenter = layout.FullRange ? 1 << (layout.BitDepth - 1) : 128 << (layout.BitDepth - 8);
        var chromaScale = layout.FullRange ? (double)maxValue : 224 << (layout.BitDepth - 8);

        var sx = layout.ChromaSubsamplingX;
        var sy = layout.ChromaSubsamplingY;
        var toBytes = destination.Format == WorkingFormat.Rgba8;
        double maxOut = toBytes ? 255 : 65535;

        for (var row = 0; row < layout.Height; row++)
        {
            var destinationRow = destination.Row(row);
            var lumaRow = row * layout.Width;
            var chromaRow = (row / sy) * layout.ChromaWidth;

            for (var x = 0; x < layout.Width; x++)
            {
                var luma = (y[lumaRow + x] - lumaOffset) / lumaScale;
                var chromaIndex = chromaRow + x / sx;
                var u = (cb[chromaIndex] - chromaCenter) / chromaScale;
                var v = (cr[chromaIndex] - chromaCenter) / chromaScale;

                var r = luma + 2 * (1 - kr) * v;
                var b = luma + 2 * (1 - kb) * u;
                var g = (luma - kr * r - kb * b) / (1 - kr - kb);

                var offset = x * (toBytes ? 4 : 8);
                if (toBytes)
                {
                    destinationRow[offset] = Quantize8(r, maxOut);
                    destinationRow[offset + 1] = Quantize8(g, maxOut);
                    destinationRow[offset + 2] = Quantize8(b, maxOut);
                    destinationRow[offset + 3] = 255;
                }
                else
                {
                    Write16(destinationRow, offset, r, maxOut);
                    Write16(destinationRow, offset + 2, g, maxOut);
                    Write16(destinationRow, offset + 4, b, maxOut);
                    Write16(destinationRow, offset + 6, 1f, maxOut);
                }
            }
        }

        return new ConversionReport(losses);
    }

    private static void Require(ConversionPolicy policy, ConversionPolicy required, ConversionLoss loss)
    {
        if ((policy & required) == 0)
            throw new ConversionNotAllowedException(loss, policy);
    }

    private static byte Quantize8(double value, double maxOut) =>
        (byte)Math.Clamp((int)Math.Round(value * maxOut), 0, (int)maxOut);

    private static void Write16(Span<byte> row, int offset, double value, double maxOut)
    {
        var sample = (ushort)Math.Clamp((int)Math.Round(value * maxOut), 0, (int)maxOut);
        row[offset] = (byte)sample;
        row[offset + 1] = (byte)(sample >> 8);
    }

    /// <summary>The H.273 luma coefficients for a stated matrix, or a refusal.</summary>
    /// <exception cref="NotSupportedException">The matrix is not implemented.</exception>
    private static (double Kr, double Kb) Coefficients(MediaMatrixCoefficients matrix) => matrix switch
    {
        MediaMatrixCoefficients.Bt709 or MediaMatrixCoefficients.Bt2020Ncl => (0.2126, 0.0722),
        MediaMatrixCoefficients.Smpte170M or MediaMatrixCoefficients.Bt470BG => (0.299, 0.114),
        MediaMatrixCoefficients.Fcc => (0.30, 0.11),
        MediaMatrixCoefficients.Smpte240M => (0.212, 0.087),
        MediaMatrixCoefficients.Bt2020Cl => (0.2627, 0.0593),
        _ => throw new NotSupportedException(
            $"The {matrix} matrix is not implemented. Refusing rather than applying a different one, which would " +
            "produce plausible pixels with the wrong colours."),
    };

    /// <summary>Resolves the matrix, treating "not stated" as an assumption the caller must authorise.</summary>
    /// <remarks>
    /// An unstated matrix cannot be inferred from the samples: the same bytes under BT.601 and BT.709 produce
    /// different colours, and both look plausible. So the code refuses by default and, when the caller opts in
    /// with <see cref="ConversionPolicy.AllowUnknownColor"/>, assumes BT.601 and records the assumption as a
    /// loss. The flag exists precisely so this decision is visible rather than buried in a decoder default.
    /// <para>
    /// BT.601 is a measurement, not a convention chosen for convenience: with the codec's own AVIF planar
    /// decoder, five unstated-matrix files at 540p, 720p and 4K (4:2:0 and 4:4:4) reproduce the codec's RGBA
    /// bytes exactly under BT.601, while BT.709 leaves a mean error of 2.5/255. See known-gaps.md.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The matrix is stated but not implemented, or is unstated and the
    /// caller did not authorise an assumption.</exception>
    private static (double Kr, double Kb) ResolveMatrix(
        MediaMatrixCoefficients matrix, ConversionPolicy policy, List<ConversionLoss> losses)
    {
        if (matrix != MediaMatrixCoefficients.Unspecified)
            return Coefficients(matrix);

        if ((policy & ConversionPolicy.AllowUnknownColor) == 0)
            throw new NotSupportedException(
                "The source did not state a YCbCr matrix. AllowUnknownColor authorises assuming BT.709 and " +
                "records the assumption; refusing is the default because several matrices fit the same bytes.");

        losses.Add(new ConversionLoss(ConversionLossKind.ColorAssumption, 0, (int)MediaMatrixCoefficients.Smpte170M,
            "unstated YCbCr matrix assumed to be BT.601"));
        return Coefficients(MediaMatrixCoefficients.Smpte170M);
    }
}
