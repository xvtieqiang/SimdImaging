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
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive, or the visible region
    /// does not lie inside the image.</exception>
    /// <exception cref="ArgumentException">The planes do not form a valid arrangement.</exception>
    public ImageDescriptor(
        int width, int height, ImageLayout layout, PixelFormatDescriptor primaryFormat,
        IReadOnlyList<PlaneDescriptor> planes, MediaColorInfo color, ImageRect? visibleRegion = null,
        PixelOrientation orientation = PixelOrientation.Normal, ImageDensity? resolution = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(planes);

        primaryFormat.Validate();

        var visible = visibleRegion ?? new ImageRect(0, 0, width, height);
        if (visible.X < 0 || visible.Y < 0
            || (long)visible.X + visible.Width > width || (long)visible.Y + visible.Height > height)
            throw new ArgumentOutOfRangeException(nameof(visibleRegion), visible,
                $"The visible region must lie inside the {width}x{height} image.");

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
        // IReadOnlyList is a view contract, not an immutability guarantee. Keep the validated array private so a
        // caller cannot replace a plane after PixelSurface has built its views from the original descriptor.
        Planes = Array.AsReadOnly(copy);
        Color = color;
        VisibleRegion = visible;
        Orientation = orientation;
        Resolution = resolution;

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

    /// <summary>The part of the logical image intended for display or processing; the rest is padding or
    /// overscan. Defaults to the whole image. The planes still cover the full <see cref="Width"/> ×
    /// <see cref="Height"/>; this only says which part is meaningful.</summary>
    public ImageRect VisibleRegion { get; }

    /// <summary>True when <see cref="VisibleRegion"/> covers the whole image.</summary>
    public bool IsFullFrame => VisibleRegion.X == 0 && VisibleRegion.Y == 0
        && VisibleRegion.Width == Width && VisibleRegion.Height == Height;

    /// <summary>The orientation tag: how the stored pixels must be turned to appear upright. Defaults to
    /// <see cref="PixelOrientation.Normal"/>.</summary>
    public PixelOrientation Orientation { get; }

    /// <summary>The declared pixel density, or null when none was declared.</summary>
    public ImageDensity? Resolution { get; }

    /// <summary>True when <see cref="Orientation"/> exchanges the axes (EXIF 5..8).</summary>
    public bool SwapsDimensions => Orientation is PixelOrientation.Transpose or PixelOrientation.Rotate90
        or PixelOrientation.Transverse or PixelOrientation.Rotate270;

    /// <summary>Width after the orientation is applied; orientations 5..8 exchange the axes.</summary>
    public int DisplayWidth => SwapsDimensions ? Height : Width;

    /// <summary>Height after the orientation is applied; orientations 5..8 exchange the axes.</summary>
    public int DisplayHeight => SwapsDimensions ? Width : Height;

    /// <summary>True when any chroma is subsampled — a separate chroma plane, or a packed 4:2:2 group.</summary>
    public bool IsSubsampled =>
        Planes.Any(p => p.Role is PlaneRole.ChromaCb or PlaneRole.ChromaCr && !p.IsFullResolution)
        || (Layout == ImageLayout.Packed && PrimaryFormat.Model == ColorModel.YCbCr && !Planes[0].IsFullResolution);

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

            // A packed 4:2:2 group carries its own chroma pair, subsampled inside the same plane.
            return Layout == ImageLayout.Packed && PrimaryFormat.Model == ColorModel.YCbCr
                ? (Planes[0].SubsamplingX, Planes[0].SubsamplingY)
                : (1, 1);
        }
    }

    private void ValidateArrangement()
    {
        var model = PrimaryFormat.Model;
        switch (Layout)
        {
            case ImageLayout.Packed when model == ColorModel.YCbCr:
                // A packed 4:2:2 group — YUY2, UYVY, Y210 — is the one packed YCbCr shape: two luma samples and
                // one chroma pair per group, so the plane's width is counted in groups, not pixels.
                RequirePlanes(1, 1);
                RequireRole(0, PlaneRole.Color);
                RequirePackedYuv422();
                break;

            case ImageLayout.Packed:
                RequirePlanes(1, 2);
                RequireRole(0, PlaneRole.Color);
                RequireFullSize(0);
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

    private void RequirePackedYuv422()
    {
        if (PrimaryFormat.Order is not (ComponentOrder.Yuyv or ComponentOrder.Uyvy))
            throw new ArgumentException(
                $"A packed YCbCr surface is a 4:2:2 group ({ComponentOrder.Yuyv} or {ComponentOrder.Uyvy}); " +
                $"{PrimaryFormat.Order} is a chroma pair and belongs to a semi-planar surface.",
                nameof(PrimaryFormat));
        if ((Width & 1) != 0)
            throw new ArgumentException(
                $"A packed 4:2:2 surface covers two pixels per group, so its width must be even; {Width} is not.",
                nameof(Width));

        var groups = Width / 2;
        var plane = Planes[0];
        if (plane.Width != groups || plane.Height != Height
            || plane.SubsamplingX != 2 || plane.SubsamplingY != 1)
            throw new ArgumentException(
                $"A packed 4:2:2 plane covers {groups}x{Height} groups at 2x1, but is {plane.Width}x{plane.Height} " +
                $"at {plane.SubsamplingX}x{plane.SubsamplingY}.", nameof(Planes));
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
    public override string ToString()
    {
        var crop = IsFullFrame
            ? string.Empty
            : $" visible {VisibleRegion.Width}x{VisibleRegion.Height}+{VisibleRegion.X}+{VisibleRegion.Y}";
        var orientation = Orientation == PixelOrientation.Normal ? string.Empty : $" {Orientation}";
        var resolution = Resolution is { } density ? $" {density}" : string.Empty;
        return $"{Width}x{Height} {Layout} {PrimaryFormat} {Planes.Count}p ({Color}){crop}{orientation}{resolution}";
    }
}
