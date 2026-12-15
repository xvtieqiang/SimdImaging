using System.Buffers.Binary;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Geometry;

/// <summary>
/// Geometry that only moves samples, applied to a surface's own planes instead of a working buffer.
/// <para>
/// These steps do not depend on what the samples mean: a rectangle of a plane is the same rectangle of the same
/// plane, and reversing a row of samples is reversing samples. Running them here is what lets a planar frame be
/// cropped or flipped without being converted to RGBA first.
/// </para>
/// <para>
/// Every rule is per layout, because "flip" is not one byte operation: a planar plane reverses its groups, a
/// semi-planar chroma plane reverses its Cb/Cr pairs without touching the pair's order, and a packed 4:2:2 group
/// reverses the group and swaps its two luma samples. A rectangle or a rotation that a layout cannot express is
/// refused by name rather than approximated — and <see cref="SurfaceCapability.Plan"/> decides that before a lease
/// is taken, so a planner can ask the same question without executing anything.
/// </para>
/// </summary>
internal static class SurfaceGeometry
{
    /// <summary>Runs one layout-blind step.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A crop is empty or outside the image, or a target size is not
    /// positive. This is a caller mistake, not an unsupported layout.</exception>
    /// <exception cref="NotSupportedException">The layout cannot express the step. The message is the one
    /// <see cref="SurfaceCapability.Plan"/> produced.</exception>
    internal static PixelSurface Apply(PixelSurface source, SurfaceStep step, IPixelPool? pool)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (step.Kind == SurfaceStepKind.Crop)
            RequireCropInside(source.Descriptor, step.Rect);
        else if (step.Kind == SurfaceStepKind.Resize)
            RequirePositiveSize(step.Width, step.Height);

        var plan = SurfaceCapability.Plan(source.Descriptor, step);
        if (plan.Reason is { } reason)
            throw new NotSupportedException(reason);

        var lease = PixelLease.Own((pool ?? ArrayPixelPool.Shared).Rent(checked((int)plan.Length)));
        try
        {
            var destination = lease.WritableMemory.Span;
            switch (step.Kind)
            {
                case SurfaceStepKind.Crop:
                    CopyCrop(source, step.Rect, plan, destination);
                    break;
                case SurfaceStepKind.FlipHorizontal:
                    CopyMirror(source, plan, destination, horizontal: true, vertical: false);
                    break;
                case SurfaceStepKind.FlipVertical:
                    CopyMirror(source, plan, destination, horizontal: false, vertical: true);
                    break;
                case SurfaceStepKind.Rotate180:
                    CopyMirror(source, plan, destination, horizontal: true, vertical: true);
                    break;
                case SurfaceStepKind.Rotate90:
                    CopyRotate90(source, plan, destination, step.Clockwise);
                    break;
                case SurfaceStepKind.Resize:
                    CopyResize(source, plan, destination, step.Resampler);
                    break;
            }

            return PixelSurface.Create(plan.Descriptor, lease, source.Metadata);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Throws when the rectangle is not a non-empty area inside the image.</summary>
    internal static void RequireCropInside(ImageDescriptor descriptor, ImageRect region)
    {
        if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0
            || (long)region.X + region.Width > descriptor.Width
            || (long)region.Y + region.Height > descriptor.Height)
            throw new ArgumentOutOfRangeException(nameof(region), region,
                $"The crop must be a non-empty rectangle inside {descriptor.Width}x{descriptor.Height}.");
    }

    /// <summary>Throws when a resize target is not positive.</summary>
    internal static void RequirePositiveSize(int width, int height)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
    }

    /// <summary>Cuts <paramref name="region"/> out of every plane into the plan's tight planes.</summary>
    private static void CopyCrop(PixelSurface source, ImageRect region, SurfacePlan plan, Span<byte> destination)
    {
        var bytes = source.Bytes;
        var from = source.Descriptor.Planes;
        for (var i = 0; i < plan.Descriptor.Planes.Count; i++)
        {
            var plane = from[i];
            var target = plan.Descriptor.Planes[i];
            var startX = region.X / plane.SubsamplingX;
            var startY = region.Y / plane.SubsamplingY;
            var rowBytes = checked((int)target.RowBytes);
            for (var row = 0; row < target.Height; row++)
            {
                var read = plane.Offset + (long)(startY + row) * plane.RowStride + (long)startX * plane.PixelStride;
                var write = target.Offset + (long)row * target.RowStride;
                bytes.Slice((int)read, rowBytes).CopyTo(destination.Slice((int)write, rowBytes));
            }
        }
    }

    /// <summary>Reverses rows, groups, or both, into the plan's planes.</summary>
    private static void CopyMirror(PixelSurface source, SurfacePlan plan, Span<byte> destination, bool horizontal,
        bool vertical)
    {
        var bytes = source.Bytes;
        var from = source.Descriptor.Planes;
        for (var i = 0; i < plan.Descriptor.Planes.Count; i++)
        {
            var plane = from[i];
            var target = plan.Descriptor.Planes[i];
            var groupBytes = plane.PixelStride;
            var rowBytes = checked((int)target.RowBytes);
            var swapLuma = horizontal && IsPackedYuv422(plane.Format);
            for (var row = 0; row < target.Height; row++)
            {
                var sourceRow = plane.Offset + (long)(vertical ? plane.Height - 1 - row : row) * plane.RowStride;
                var targetRow = target.Offset + (long)row * target.RowStride;
                if (!horizontal)
                {
                    bytes.Slice((int)sourceRow, rowBytes).CopyTo(destination.Slice((int)targetRow, rowBytes));
                    continue;
                }

                for (var group = 0; group < plane.Width; group++)
                {
                    var read = sourceRow + (long)(plane.Width - 1 - group) * groupBytes;
                    var write = targetRow + (long)group * groupBytes;
                    var span = destination.Slice((int)write, groupBytes);
                    bytes.Slice((int)read, groupBytes).CopyTo(span);
                    if (swapLuma)
                        SwapLuma(span, plane.Format);
                }
            }
        }
    }

    /// <summary>Turns each plane a quarter turn, sample by sample.</summary>
    private static void CopyRotate90(PixelSurface source, SurfacePlan plan, Span<byte> destination, bool clockwise)
    {
        var bytes = source.Bytes;
        var from = source.Descriptor.Planes;
        for (var i = 0; i < plan.Descriptor.Planes.Count; i++)
        {
            var plane = from[i];
            var target = plan.Descriptor.Planes[i];
            var sample = plane.Format.BytesPerComponent;
            for (var y = 0; y < target.Height; y++)
            {
                var targetRow = target.Offset + (long)y * target.RowStride;
                for (var x = 0; x < target.Width; x++)
                {
                    // Clockwise: the source's bottom-left column becomes the destination's top row.
                    var sx = clockwise ? y : plane.Width - 1 - y;
                    var sy = clockwise ? plane.Height - 1 - x : x;
                    var read = plane.Offset + (long)sy * plane.RowStride + (long)sx * plane.PixelStride;
                    bytes.Slice((int)read, sample)
                        .CopyTo(destination.Slice((int)(targetRow + (long)x * target.PixelStride), sample));
                }
            }
        }
    }

    /// <summary>Resamples every plane onto the plan's grid.</summary>
    private static void CopyResize(PixelSurface source, SurfacePlan plan, Span<byte> destination, Resampler resampler)
    {
        var from = source.Descriptor.Planes;
        for (var i = 0; i < plan.Descriptor.Planes.Count; i++)
            ResizePlane(source.Bytes, from[i], destination, plan.Descriptor.Planes[i], resampler);
    }

    private static void ResizePlane(ReadOnlySpan<byte> source, PlaneDescriptor from, Span<byte> destination,
        PlaneDescriptor to, Resampler resampler)
    {
        var weightsX = WeightTable.Build(from.Width, to.Width, resampler);
        var weightsY = WeightTable.Build(from.Height, to.Height, resampler);
        var sampleBytes = from.Format.BytesPerComponent;

        if (weightsX.TryUnitTap(out var tapX) && weightsY.TryUnitTap(out var tapY))
        {
            for (var y = 0; y < to.Height; y++)
            {
                var sourceRow = from.Offset + (long)(weightsY.Starts[y] + tapY) * from.RowStride;
                var targetRow = to.Offset + (long)y * to.RowStride;
                for (var x = 0; x < to.Width; x++)
                {
                    var read = sourceRow + (long)(weightsX.Starts[x] + tapX) * from.PixelStride;
                    source.Slice((int)read, sampleBytes)
                        .CopyTo(destination.Slice((int)(targetRow + (long)x * to.PixelStride), sampleBytes));
                }
            }

            return;
        }

        var tapsX = weightsX.Taps;
        var tapsY = weightsY.Taps;
        var startsX = weightsX.Starts;
        var startsY = weightsY.Starts;
        var weightsFlatX = weightsX.Weights;
        var weightsFlatY = weightsY.Weights;
        // Source tap windows move forward. Keep exactly their support in a ring, independently of the
        // scale: treating output rows as source rows made a 2x downscale overrun its band scratch.
        var ringRows = Math.Min(from.Height, tapsY);
        var scratch = FloatScratch.Rent(checked(ringRows * to.Width));
        var filledThrough = -1;
        try
        {
            for (var y = 0; y < to.Height; y++)
            {
                var sourceFirst = Math.Clamp(startsY[y], 0, from.Height - 1);
                var sourceLast = Math.Clamp(startsY[y] + tapsY - 1, 0, from.Height - 1);

                // Horizontal pass, one source row at a time, into the tap ring.
                for (var sy = Math.Max(filledThrough + 1, sourceFirst); sy <= sourceLast; sy++)
                {
                    var row = from.Offset + (long)sy * from.RowStride;
                    var target = scratch.AsSpan((sy % ringRows) * to.Width, to.Width);
                    for (var x = 0; x < to.Width; x++)
                    {
                        float sum = 0f;
                        var offset = x * tapsX;
                        for (var k = 0; k < tapsX; k++)
                        {
                            var sx = Math.Clamp(startsX[x] + k, 0, from.Width - 1);
                            sum += weightsFlatX[offset + k]
                                   * ReadSample(source, row + (long)sx * from.PixelStride, from.Format);
                        }

                        target[x] = sum;
                    }
                    filledThrough = sy;
                }

                // Vertical pass, then one rounding step per output sample.
                var maximum = from.Format.ValidBits == 16 ? 65535 : (1 << from.Format.ValidBits) - 1;
                var targetRow = to.Offset + (long)y * to.RowStride;
                var weightOffset = y * tapsY;
                for (var x = 0; x < to.Width; x++)
                {
                    float sum = 0f;
                    for (var k = 0; k < tapsY; k++)
                    {
                        var sy = Math.Clamp(startsY[y] + k, 0, from.Height - 1);
                        sum += weightsFlatY[weightOffset + k] * scratch[((sy % ringRows) * to.Width) + x];
                    }

                    WriteSample(destination, targetRow + (long)x * to.PixelStride, to.Format, sum, maximum);
                }
            }
        }
        finally
        {
            FloatScratch.Return(scratch);
        }
    }

    /// <summary>Maximum active ring across the planes, which are processed sequentially.</summary>
    internal static long ScratchBytes(ImageDescriptor source, SurfaceStep step)
    {
        if (step.Kind != SurfaceStepKind.Resize)
            return 0;
        var plan = SurfaceCapability.Plan(source, step);
        long peak = 0;
        for (var i = 0; i < source.Planes.Count; i++)
        {
            var from = source.Planes[i];
            var to = plan.Descriptor.Planes[i];
            var wx = WeightTable.Build(from.Width, to.Width, step.Resampler);
            var wy = WeightTable.Build(from.Height, to.Height, step.Resampler);
            if (!wx.TryUnitTap(out _) || !wy.TryUnitTap(out _))
                peak = Math.Max(peak, checked((long)Math.Min(from.Height, wy.Taps) * to.Width * sizeof(float)));
        }
        return peak;
    }

    private static float ReadSample(ReadOnlySpan<byte> bytes, long offset, PixelFormatDescriptor format)
    {
        var sampleBytes = format.BytesPerComponent;
        var raw = sampleBytes == 1
            ? bytes[(int)offset]
            : format.Endianness == SampleEndianness.BigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice((int)offset, 2))
                : BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice((int)offset, 2));
        return format.Alignment == BitAlignment.MostSignificant
            ? raw >> (format.ContainerBits - format.ValidBits)
            : raw & ((1 << format.ValidBits) - 1);
    }

    private static void WriteSample(Span<byte> bytes, long offset, PixelFormatDescriptor format, float value, int maximum)
    {
        var rounded = Math.Clamp((int)(value + 0.5f), 0, maximum);
        if (format.Alignment == BitAlignment.MostSignificant)
            rounded <<= format.ContainerBits - format.ValidBits;
        var sampleBytes = format.BytesPerComponent;
        if (sampleBytes == 1)
        {
            bytes[(int)offset] = (byte)rounded;
        }
        else if (format.Endianness == SampleEndianness.BigEndian)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.Slice((int)offset, 2), (ushort)rounded);
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.Slice((int)offset, 2), (ushort)rounded);
        }
    }

    /// <summary>True for the one packed shape that is two pixels per group: YUY2, UYVY and Y210.</summary>
    private static bool IsPackedYuv422(PixelFormatDescriptor format) =>
        format.Model == ColorModel.YCbCr && format.Order is ComponentOrder.Yuyv or ComponentOrder.Uyvy;

    /// <summary>Swaps the two luma samples inside a packed 4:2:2 group, leaving the chroma pair where it is.</summary>
    private static void SwapLuma(Span<byte> group, PixelFormatDescriptor format)
    {
        var sample = format.BytesPerComponent;
        // YUY2 / Y210 are Y Cb Y Cr; UYVY is Cb Y Cr Y. The luma positions follow the order, not a guess.
        var first = format.Order == ComponentOrder.Uyvy ? 1 : 0;
        var second = first + 2;
        var left = group.Slice(first * sample, sample);
        var right = group.Slice(second * sample, sample);
        Span<byte> swap = stackalloc byte[4];
        var temporary = swap[..sample];
        left.CopyTo(temporary);
        right.CopyTo(left);
        temporary.CopyTo(right);
    }
}
