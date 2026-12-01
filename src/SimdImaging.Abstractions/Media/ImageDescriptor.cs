namespace SimdImaging.Abstractions;

/// <summary>How a surface's planes relate to each other.</summary>
public enum ImageLayout : byte
{
    /// <summary>One plane holding every component interleaved.</summary>
    Packed = 0,

    /// <summary>One plane per component group; chroma planes may be subsampled.</summary>
    Planar = 1,

    /// <summary>Luma in one plane, chroma pair interleaved in the next (NV12, NV21, P010).</summary>
    SemiPlanar = 2,
}

/// <summary>
/// What a surface is: its logical size, how its planes are arranged, and what its numbers mean. Storage and
/// lifetime are separate concerns (<see cref="PixelSurface"/>, <see cref="PixelLease"/>); this type only says
/// what the data is supposed to be.
/// <para>
/// Construction validates the arrangement, so a descriptor that exists is one whose planes are consistent with
/// each other and with the image grid. Whether the planes fit the leased bytes is checked by the surface,
/// because only it knows how much memory there is.
/// </para>
/// </summary>
public sealed class ImageDescriptor
{
    /// <summary>Creates and validates a descriptor.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive.</exception>
    /// <exception cref="ArgumentException">The planes do not form a valid arrangement.</exception>
    public ImageDescriptor(
        int width, int height, ImageLayout layout, PixelFormatDescriptor primaryFormat,
        IReadOnlyList<PlaneDescriptor> planes, MediaColorInfo color)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(planes);

        primaryFormat.Validate();

        var copy = new PlaneDescriptor[planes.Count];
        for (var i = 0; i < planes.Count; i++)
        {
            var plane = planes[i];
            plane.Format.Validate();
            if (plane.Format.Model != primaryFormat.Model)
                throw new ArgumentException(
                    $"Plane {i} is {plane.Format.Model} but the primary format is {primaryFormat.Model}.", nameof(planes));
            copy[i] = plane;
        }

        if (copy.Length == 0)
            throw new ArgumentException("A descriptor needs at least one plane.", nameof(planes));
        if (copy[0].Format != primaryFormat)
            throw new ArgumentException("The primary format must be the first plane's format.", nameof(primaryFormat));

        Width = width;
        Height = height;
        Layout = layout;
        PrimaryFormat = primaryFormat;
        Planes = copy;
        Color = color;

        ValidateArrangement();
    }

    /// <summary>Logical width, in pixels.</summary>
    public int Width { get; }

    /// <summary>Logical height, in rows.</summary>
    public int Height { get; }

    /// <summary>How the planes relate to each other.</summary>
    public ImageLayout Layout { get; }

    /// <summary>The first plane's format: the one a caller who ignores planes should read.</summary>
    public PixelFormatDescriptor PrimaryFormat { get; }

    /// <summary>The planes, in the order the layout requires.</summary>
    public IReadOnlyList<PlaneDescriptor> Planes { get; }

    /// <summary>What the numbers mean.</summary>
    public MediaColorInfo Color { get; }

    /// <summary>True when any chroma plane is subsampled.</summary>
    public bool IsSubsampled => Layout != ImageLayout.Packed
        && Planes.Any(p => p.Role is PlaneRole.ChromaCb or PlaneRole.ChromaCr && !p.IsFullResolution);

    /// <summary>The chroma subsampling of this surface, or 1×1 when it has none.</summary>
    public (int X, int Y) ChromaSubsampling
    {
        get
        {
            foreach (var plane in Planes)
            {
                if (plane.Role is PlaneRole.ChromaCb or PlaneRole.ChromaCr)
                    return (plane.SubsamplingX, plane.SubsamplingY);
            }

            return (1, 1);
        }
    }

    private void ValidateArrangement()
    {
        var model = PrimaryFormat.Model;
        switch (Layout)
        {
            case ImageLayout.Packed:
                RequirePlanes(1, 2);
                RequireRole(0, PlaneRole.Color);
                RequireFullSize(0);
                if (model == ColorModel.YCbCr)
                    throw new ArgumentException("YCbCr is never packed; use Planar or SemiPlanar.", nameof(Layout));
                if (Planes[0].IsFullResolution == false)
                    throw new ArgumentException("A packed plane cannot be subsampled.", nameof(Layout));
                break;

            case ImageLayout.Planar when model == ColorModel.YCbCr:
                RequirePlanes(3, 4);
                RequireRole(0, PlaneRole.Luma);
                RequireRole(1, PlaneRole.ChromaCb);
                RequireRole(2, PlaneRole.ChromaCr);
                RequireFullSize(0);
                RequireSameSubsampling(1, 2);
                RequireSubsampledSize(1, 2);
                if (Planes.Count == 4) RequireRole(3, PlaneRole.Alpha);
                break;

            case ImageLayout.Planar:
                RequirePlanes(1, 2);
                RequireRole(0, PlaneRole.Color);
                RequireFullSize(0);
                if (Planes.Count == 2) RequireRole(1, PlaneRole.Alpha);
                break;

            case ImageLayout.SemiPlanar:
                RequirePlanes(2, 3);
                RequireRole(0, PlaneRole.Luma);
                RequireFullSize(0);
                var chroma = Planes[1];
                if (chroma.Role is not (PlaneRole.ChromaCb or PlaneRole.ChromaCr))
                    throw new ArgumentException(
                        "A semi-planar surface's second plane is the interleaved chroma plane.", nameof(Planes));
                if (chroma.Format.Order is not (ComponentOrder.CbCr or ComponentOrder.CrCb))
                    throw new ArgumentException(
                        "A semi-planar chroma plane interleaves Cb and Cr; use ComponentOrder.CbCr or CrCb.",
                        nameof(Planes));
                RequireSubsampledSize(1, 1);
                if (Planes.Count == 3) RequireRole(2, PlaneRole.Alpha);
                break;

            default:
                throw new ArgumentException($"Unknown layout {Layout}.", nameof(Layout));
        }
    }

    private void RequirePlanes(int min, int max)
    {
        if (Planes.Count < min || Planes.Count > max)
            throw new ArgumentException(
                $"{Layout} takes {min}..{max} planes, but {Planes.Count} were given.", nameof(Planes));
    }

    private void RequireRole(int index, PlaneRole role)
    {
        if (Planes[index].Role != role)
            throw new ArgumentException(
                $"Plane {index} of a {Layout} {PrimaryFormat.Model} surface is {role}, but is {Planes[index].Role}.",
                nameof(Planes));
    }

    private void RequireFullSize(int index)
    {
        var plane = Planes[index];
        if (!plane.IsFullResolution || plane.Width != Width || plane.Height != Height)
            throw new ArgumentException(
                $"Plane {index} must cover the image at full resolution ({Width}x{Height}), " +
                $"but is {plane.Width}x{plane.Height} at {plane.SubsamplingX}x{plane.SubsamplingY}.",
                nameof(Planes));
    }

    private void RequireSameSubsampling(params int[] indices)
    {
        var first = Planes[indices[0]];
        foreach (var index in indices)
        {
            var plane = Planes[index];
            if (plane.SubsamplingX != first.SubsamplingX || plane.SubsamplingY != first.SubsamplingY)
                throw new ArgumentException(
                    $"Planes {string.Join(", ", indices)} must share a chroma subsampling factor.", nameof(Planes));
        }
    }

    private void RequireSubsampledSize(int firstIndex, int lastIndex)
    {
        for (var i = firstIndex; i <= lastIndex; i++)
        {
            var plane = Planes[i];
            var expectedWidth = CeilDiv(Width, plane.SubsamplingX);
            var expectedHeight = CeilDiv(Height, plane.SubsamplingY);
            if (plane.Width != expectedWidth || plane.Height != expectedHeight)
                throw new ArgumentException(
                    $"Plane {i} at {plane.SubsamplingX}x{plane.SubsamplingY} must be {expectedWidth}x{expectedHeight}, " +
                    $"but is {plane.Width}x{plane.Height}.", nameof(Planes));
        }
    }

    private static int CeilDiv(int value, int divisor) => (value + divisor - 1) / divisor;

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Width}x{Height} {Layout} {PrimaryFormat} {Planes.Count}p ({Color})";
}
