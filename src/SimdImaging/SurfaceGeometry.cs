using SimdImaging.Abstractions;

namespace SimdImaging;

/// <summary>
/// Geometry that only moves bytes, applied to a surface's own planes instead of a working buffer.
/// <para>
/// These steps do not depend on what the samples mean: a rectangle of a plane is the same rectangle of the same
/// plane. Running them here is what lets a planar frame be cropped without being converted to RGBA first, and
/// the equivalence test is the working path's own crop — for a rectangle aligned to the subsampling grid,
/// cutting the planes and cutting the converted pixels are the same picture.
/// </para>
/// <para>
/// A rectangle that does not fall on a subsampled plane's grid is refused rather than approximated: producing it
/// would mean resampling chroma, which is a different operation with a different result, and calling it "crop"
/// would hide that.
/// </para>
/// </summary>
internal static class SurfaceGeometry
{
    /// <summary>Cuts <paramref name="region"/> out of every plane into a new, tightly packed surface.</summary>
    /// <param name="source">The surface to read. It stays the caller's; nothing is taken over or disposed.</param>
    /// <param name="region">The rectangle, in image pixels.</param>
    /// <param name="pool">Where the result's lease is rented from; null uses the shared pool.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The rectangle is empty or outside the image.</exception>
    /// <exception cref="NotSupportedException">The rectangle is not aligned to a plane's subsampling grid, or the
    /// surface declares a visible region smaller than its storage.</exception>
    internal static PixelSurface Crop(PixelSurface source, ImageRect region, IPixelPool? pool)
    {
        ArgumentNullException.ThrowIfNull(source);
        var descriptor = source.Descriptor;

        // The visible region is a second grid. Resolving a rectangle against both would need a rule for what a
        // crop of the overscan means, and no decoder in the pipeline produces one, so it is refused by name.
        if (!descriptor.IsFullFrame)
            throw new NotSupportedException(
                $"A {descriptor.Width}x{descriptor.Height} surface declares a visible region of " +
                $"{descriptor.VisibleRegion.Width}x{descriptor.VisibleRegion.Height}; cropping it would have to " +
                "resolve the rectangle against the storage grid and the visible grid at once.");

        if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0
            || (long)region.X + region.Width > descriptor.Width
            || (long)region.Y + region.Height > descriptor.Height)
            throw new ArgumentOutOfRangeException(nameof(region), region,
                $"The crop must be a non-empty rectangle inside {descriptor.Width}x{descriptor.Height}.");

        var planes = new PlaneDescriptor[descriptor.Planes.Count];
        long length = 0;
        for (var i = 0; i < planes.Length; i++)
        {
            var plane = descriptor.Planes[i];
            if (region.X % plane.SubsamplingX != 0 || region.Width % plane.SubsamplingX != 0
                || region.Y % plane.SubsamplingY != 0 || region.Height % plane.SubsamplingY != 0)
                throw new NotSupportedException(
                    $"Crop {region.X},{region.Y} {region.Width}x{region.Height} does not fall on the " +
                    $"{plane.SubsamplingX}x{plane.SubsamplingY} grid of plane {plane.Role}; cutting it would " +
                    "require resampling chroma, which is not a crop.");

            var width = region.Width / plane.SubsamplingX;
            var height = region.Height / plane.SubsamplingY;
            planes[i] = new PlaneDescriptor(plane.Role, plane.Format, width, height, length,
                pixelStride: plane.PixelStride, subsamplingX: plane.SubsamplingX, subsamplingY: plane.SubsamplingY);
            length += (long)planes[i].RowStride * height;
        }

        var lease = PixelLease.Own((pool ?? ArrayPixelPool.Shared).Rent(checked((int)length)));
        try
        {
            var destination = lease.WritableMemory.Span;
            var bytes = source.Bytes;
            for (var i = 0; i < planes.Length; i++)
            {
                var from = descriptor.Planes[i];
                var to = planes[i];
                var startX = region.X / from.SubsamplingX;
                var startY = region.Y / from.SubsamplingY;
                var rowBytes = checked((int)to.RowBytes);
                for (var row = 0; row < to.Height; row++)
                {
                    var read = from.Offset + (long)(startY + row) * from.RowStride + (long)startX * from.PixelStride;
                    var write = to.Offset + (long)row * to.RowStride;
                    bytes.Slice((int)read, rowBytes).CopyTo(destination.Slice((int)write, rowBytes));
                }
            }

            var cropped = new ImageDescriptor(region.Width, region.Height, descriptor.Layout,
                descriptor.PrimaryFormat, planes, descriptor.Color,
                orientation: descriptor.Orientation, resolution: descriptor.Resolution);
            return PixelSurface.Create(cropped, lease, source.Metadata);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }
}
