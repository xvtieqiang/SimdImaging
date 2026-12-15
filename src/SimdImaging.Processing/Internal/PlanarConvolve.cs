using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    private const int SparseTapBatch = 64;
    internal const int SparseWorkerScratchBytes = SparseTapBatch * sizeof(int);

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
            // Fixed stack storage: resolve row clamping once per tap and row, outside the pixel loop.
            // Longer kernels are processed in batches while each sample keeps the original tap order.
            Span<int> offsets = stackalloc int[SparseTapBatch];
            ref var sourceRef = ref MemoryMarshal.GetArrayDataReference(source);
            ref var destinationRef = ref MemoryMarshal.GetArrayDataReference(destination);
            for (var b = start; b < end; b++)
            {
                var top = b * bandRows;
                var bottom = Math.Min(height, top + bandRows);
                for (var y = top; y < bottom; y++)
                {
                    var output = y * width;
                    if (taps.Length == 0)
                    {
                        Array.Clear(destination, output, width);
                        continue;
                    }

                    for (var first = 0; first < taps.Length; first += SparseTapBatch)
                    {
                        var count = Math.Min(SparseTapBatch, taps.Length - first);
                        for (var k = 0; k < count; k++)
                        {
                            var tap = taps[first + k];
                            offsets[k] = Math.Clamp(y + tap.Dy, 0, height - 1) * width + tap.Dx;
                        }
                        var firstBatch = first == 0;
                        for (var x = 0; x < leftEdge; x++)
                            destination[output + x] = SampleSparse(source, width, x, taps, first, count, offsets,
                                firstBatch ? 0f : destination[output + x]);
                        for (var x = rightEdge; x < width; x++)
                            destination[output + x] = SampleSparse(source, width, x, taps, first, count, offsets,
                                firstBatch ? 0f : destination[output + x]);
                        var column = leftEdge;
                        if (Use512)
                        {
                            for (; column + 63 < rightEdge; column += 64)
                            {
                                var a0 = firstBatch ? Vector512<float>.Zero
                                    : Vector512.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                var a1 = firstBatch ? Vector512<float>.Zero
                                    : Vector512.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 16));
                                var a2 = firstBatch ? Vector512<float>.Zero
                                    : Vector512.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 32));
                                var a3 = firstBatch ? Vector512<float>.Zero
                                    : Vector512.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 48));
                                for (var k = 0; k < count; k++)
                                {
                                    var weight = Vector512.Create(taps[first + k].Weight);
                                    var sample = offsets[k] + column;
                                    a0 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample)) * weight;
                                    a1 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 16)) * weight;
                                    a2 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 32)) * weight;
                                    a3 += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 48)) * weight;
                                }
                                a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 16));
                                a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 32));
                                a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 48));
                            }
                            for (; column + 15 < rightEdge; column += 16)
                            {
                                var sum = firstBatch ? Vector512<float>.Zero
                                    : Vector512.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                for (var k = 0; k < count; k++)
                                    sum += Vector512.LoadUnsafe(ref Unsafe.Add(ref sourceRef, offsets[k] + column))
                                        * Vector512.Create(taps[first + k].Weight);
                                sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                            }
                        }
                        else if (RowConvolve.Use256)
                        {
                            for (; column + 31 < rightEdge; column += 32)
                            {
                                var a0 = firstBatch ? Vector256<float>.Zero
                                    : Vector256.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                var a1 = firstBatch ? Vector256<float>.Zero
                                    : Vector256.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 8));
                                var a2 = firstBatch ? Vector256<float>.Zero
                                    : Vector256.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 16));
                                var a3 = firstBatch ? Vector256<float>.Zero
                                    : Vector256.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 24));
                                for (var k = 0; k < count; k++)
                                {
                                    var weight = Vector256.Create(taps[first + k].Weight);
                                    var sample = offsets[k] + column;
                                    a0 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample)) * weight;
                                    a1 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 8)) * weight;
                                    a2 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 16)) * weight;
                                    a3 += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 24)) * weight;
                                }
                                a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 8));
                                a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 16));
                                a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 24));
                            }
                            for (; column + 7 < rightEdge; column += 8)
                            {
                                var sum = firstBatch ? Vector256<float>.Zero
                                    : Vector256.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                for (var k = 0; k < count; k++)
                                    sum += Vector256.LoadUnsafe(ref Unsafe.Add(ref sourceRef, offsets[k] + column))
                                        * Vector256.Create(taps[first + k].Weight);
                                sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                            }
                        }
                        else if (!RowConvolve.ForceScalar && Vector128.IsHardwareAccelerated)
                        {
                            for (; column + 15 < rightEdge; column += 16)
                            {
                                var a0 = firstBatch ? Vector128<float>.Zero
                                    : Vector128.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                var a1 = firstBatch ? Vector128<float>.Zero
                                    : Vector128.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 4));
                                var a2 = firstBatch ? Vector128<float>.Zero
                                    : Vector128.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 8));
                                var a3 = firstBatch ? Vector128<float>.Zero
                                    : Vector128.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 12));
                                for (var k = 0; k < count; k++)
                                {
                                    var weight = Vector128.Create(taps[first + k].Weight);
                                    var sample = offsets[k] + column;
                                    a0 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample)) * weight;
                                    a1 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 4)) * weight;
                                    a2 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 8)) * weight;
                                    a3 += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, sample + 12)) * weight;
                                }
                                a0.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                a1.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 4));
                                a2.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 8));
                                a3.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column + 12));
                            }
                            for (; column + 3 < rightEdge; column += 4)
                            {
                                var sum = firstBatch ? Vector128<float>.Zero
                                    : Vector128.LoadUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                                for (var k = 0; k < count; k++)
                                    sum += Vector128.LoadUnsafe(ref Unsafe.Add(ref sourceRef, offsets[k] + column))
                                        * Vector128.Create(taps[first + k].Weight);
                                sum.StoreUnsafe(ref Unsafe.Add(ref destinationRef, output + column));
                            }
                        }
                        for (; column < rightEdge; column++)
                        {
                            var sum = firstBatch ? 0f : destination[output + column];
                            for (var k = 0; k < count; k++)
                                sum += source[offsets[k] + column] * taps[first + k].Weight;
                            destination[output + column] = sum;
                        }
                    }
                }
            }
        });
    }

    private static float SampleSparse(float[] source, int width, int x, SparseTap[] taps,
        int first, int count, ReadOnlySpan<int> offsets, float sum)
    {
        for (var k = 0; k < count; k++)
        {
            var tap = taps[first + k];
            sum += source[offsets[k] - tap.Dx + Math.Clamp(x + tap.Dx, 0, width - 1)] * tap.Weight;
        }
        return sum;
    }
}
