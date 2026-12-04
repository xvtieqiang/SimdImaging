using System.Runtime.Intrinsics;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>One non-zero entry of a sparse two-dimensional kernel, in destination-relative coordinates.</summary>
internal readonly record struct SparseTap(int Dx, int Dy, float Weight);

/// <summary>
/// Convolution over planar float data, the shape deconvolution needs: one plane per colour channel, no
/// per-iteration quantisation to the working format. Two kernels are offered because the two PSFs differ in
/// structure, not in spirit.
/// <para>
/// <b>Determinism.</b> The vector axis is <i>pixels</i> and every lane sums its taps in ascending index
/// order, so a lane's addition sequence is character-for-character the scalar twin's. That is the same
/// discipline the separable blur uses, and it is why the two paths agree byte for byte rather than within a
/// tolerance. Nothing is reduced across lanes.
/// </para>
/// </summary>
internal static class PlanarConvolve
{
    /// <summary>Rows per band when the caller does not pin one.</summary>
    private const int DefaultBandRows = 64;

    /// <summary>Whether the 512-bit stencil path will run; see <see cref="RowConvolve.Use512"/>.</summary>
    internal static bool Use512 => RowConvolve.Use512;

    /// <summary>
    /// Symmetric separable kernel: horizontal pass into a band scratch of <c>rows + 2·radius</c> filtered
    /// rows, then the vertical pass reads it. Rows outside the image are clamped, which is edge replication
    /// and matches <see cref="FilterOps.GaussianBlur"/>.
    /// </summary>
    /// <param name="source">Input plane, <c>width * height</c> floats, row-major.</param>
    /// <param name="destination">Output plane, same size. May not alias <paramref name="source"/>.</param>
    /// <param name="width">Plane width in samples.</param>
    /// <param name="height">Plane height in rows.</param>
    /// <param name="kernel">Odd-length symmetric taps, ascending.</param>
    public static void Separable(float[] source, float[] destination, int width, int height, float[] kernel)
    {
        var radius = kernel.Length / 2;
        var bandRows = Math.Clamp(height / Math.Max(1, RowParallel.Degree * 2), 16, DefaultBandRows);
        var bandCount = (height + bandRows - 1) / bandRows;

        RowParallel.ForBands(bandCount, (start, end) =>
        {
            // A band writes at most `bandRows` rows plus one radius of context above and below; a short
            // image still needs every row plus the halo, so the bound is the band, not the height.
            var scratch = FloatScratch.Rent((bandRows + 2 * radius) * width);
            try
            {
                for (var b = start; b < end; b++)
                {
                    var top = b * bandRows;
                    var bottom = Math.Min(height, top + bandRows);

                    // Rows [top - radius, bottom + radius), clamped to the image, filtered horizontally.
                    for (var i = 0; i < bottom - top + 2 * radius; i++)
                    {
                        var y = Math.Clamp(top - radius + i, 0, height - 1);
                        RowConvolve.Horizontal(source, y * width, width, scratch, i * width, kernel, radius);
                    }

                    for (var y = top; y < bottom; y++)
                        RowConvolve.Vertical(scratch, (y - top) * width, width, destination, y * width, kernel);
                }
            }
            finally
            {
                FloatScratch.Return(scratch);
            }
        });
    }

    /// <summary>
    /// Direct two-dimensional convolution with a sparse kernel: only the non-zero entries cost anything. A
    /// motion PSF of length <c>L</c> has about <c>L</c> of them, against <c>(2r+1)²</c> for the dense form —
    /// 15 against 529 at the default length. Taps are applied in the order given; the caller sorts them.
    /// </summary>
    public static void Sparse(float[] source, float[] destination, int width, int height, SparseTap[] taps)
    {
        var leftEdge = 0;
        var rightEdge = width;
        foreach (var tap in taps)
        {
            leftEdge = Math.Max(leftEdge, -tap.Dx);
            rightEdge = Math.Min(rightEdge, width - tap.Dx);
        }

        leftEdge = Math.Clamp(leftEdge, 0, width);
        rightEdge = Math.Clamp(rightEdge, leftEdge, width);

        var bandRows = Math.Clamp(height / Math.Max(1, RowParallel.Degree * 2), 16, DefaultBandRows);
        var bandCount = (height + bandRows - 1) / bandRows;

        RowParallel.ForBands(bandCount, (start, end) =>
        {
            for (var b = start; b < end; b++)
            {
                var top = b * bandRows;
                var bottom = Math.Min(height, top + bandRows);
                for (var y = top; y < bottom; y++)
                {
                    var output = y * width;
                    Array.Clear(destination, output, width);

                    foreach (var tap in taps)
                    {
                        var row = Math.Clamp(y + tap.Dy, 0, height - 1) * width;
                        var weight = tap.Weight;
                        var column = 0;
                        for (; column < leftEdge; column++)
                            destination[output + column] +=
                                source[row + Math.Clamp(column + tap.Dx, 0, width - 1)] * weight;

                        if (Use512)
                        {
                            var vector = Vector512.Create(weight);
                            for (; column + 15 < rightEdge; column += 16)
                            {
                                var partial = Vector512.LoadUnsafe(ref destination[output + column]);
                                var sample = Vector512.LoadUnsafe(ref source[row + column + tap.Dx]);
                                (partial + sample * vector).StoreUnsafe(ref destination[output + column]);
                            }
                        }
                        else if (RowConvolve.Use256)
                        {
                            var vector = Vector256.Create(weight);
                            for (; column + 7 < rightEdge; column += 8)
                            {
                                var partial = Vector256.LoadUnsafe(ref destination[output + column]);
                                var sample = Vector256.LoadUnsafe(ref source[row + column + tap.Dx]);
                                (partial + sample * vector).StoreUnsafe(ref destination[output + column]);
                            }
                        }

                        for (; column < width; column++)
                            destination[output + column] +=
                                source[row + Math.Clamp(column + tap.Dx, 0, width - 1)] * weight;
                    }
                }
            }
        });
    }
}
