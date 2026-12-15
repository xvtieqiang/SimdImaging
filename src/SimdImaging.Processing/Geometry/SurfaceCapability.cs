using SimdImaging.Abstractions;
using SimdImaging.Processing.Compilation;

namespace SimdImaging.Processing.Geometry;

/// <summary>
/// The answer to "can this step run on this surface, and what would it produce".
/// <para>
/// It carries the output descriptor because the check and the operation must not compute the plane geometry
/// twice: a planner that only asked "yes or no" would still have to derive the sizes itself, and the two copies
/// would drift the first time a rule changed. <see cref="SurfaceGeometry"/> builds the result from
/// <see cref="Descriptor"/> and never recomputes it.
/// </para>
/// </summary>
internal sealed class SurfacePlan
{
    private SurfacePlan(string reason)
    {
        Reason = reason;
        Descriptor = null!;
    }

    private SurfacePlan(ImageDescriptor descriptor, long length)
    {
        Descriptor = descriptor;
        Length = length;
    }

    /// <summary>Why the step cannot run on this surface; null when it can.</summary>
    internal string? Reason { get; }

    /// <summary>True when <see cref="Reason"/> is null.</summary>
    internal bool CanExecute => Reason is null;

    /// <summary>The surface the step would produce: same layout and colour, its own tight planes.</summary>
    internal ImageDescriptor Descriptor { get; }

    /// <summary>Bytes a lease must provide for <see cref="Descriptor"/>.</summary>
    internal long Length { get; }

    internal static SurfacePlan Refuse(string reason) => new(reason);

    internal static SurfacePlan Allow(ImageDescriptor descriptor, long length) => new(descriptor, length);
}

/// <summary>
/// Whether a layout-blind step can run on a particular surface.
/// <para>
/// This is the one place that answers the question, and it answers it from the descriptor alone: no pixels are
/// read, nothing is allocated, so a caller can ask before it commits to the surface path. The executor calls it
/// immediately before it copies; a planner calls it to decide whether the path exists at all. Both get the same
/// answer and the same wording, which is what keeps a plan from selecting a step the executor will refuse.
/// </para>
/// <para>
/// It answers the capability question only. A rectangle outside the image or a non-positive target size is a
/// caller mistake, not an unsupported layout, and stays an <see cref="ArgumentOutOfRangeException"/> in
/// <see cref="SurfaceGeometry"/>.
/// </para>
/// </summary>
internal static class SurfaceCapability
{
    /// <summary>Plans one step against <paramref name="descriptor"/>.</summary>
    internal static SurfacePlan Plan(ImageDescriptor descriptor, SurfaceStep step) => step.Kind switch
    {
        SurfaceStepKind.Crop => PlanCrop(descriptor, step.Rect),
        SurfaceStepKind.FlipHorizontal => PlanMirror(descriptor, horizontal: true),
        SurfaceStepKind.FlipVertical => PlanMirror(descriptor, horizontal: false),
        SurfaceStepKind.Rotate180 => PlanMirror(descriptor, horizontal: true),
        SurfaceStepKind.Rotate90 => PlanRotate90(descriptor),
        SurfaceStepKind.Resize => PlanResize(descriptor, step.Width, step.Height),
        _ => SurfacePlan.Refuse($"Unknown surface step {step.Kind}."),
    };

    private static SurfacePlan PlanCrop(ImageDescriptor descriptor, ImageRect region)
    {
        if (FullFrameReason(descriptor, "crop") is { } fullFrame)
            return SurfacePlan.Refuse(fullFrame);

        var planes = new PlaneDescriptor[descriptor.Planes.Count];
        long length = 0;
        for (var i = 0; i < planes.Length; i++)
        {
            var plane = descriptor.Planes[i];
            if (region.X % plane.SubsamplingX != 0 || region.Width % plane.SubsamplingX != 0
                || region.Y % plane.SubsamplingY != 0 || region.Height % plane.SubsamplingY != 0)
                return SurfacePlan.Refuse(
                    $"Crop {region.X},{region.Y} {region.Width}x{region.Height} does not fall on the " +
                    $"{plane.SubsamplingX}x{plane.SubsamplingY} grid of plane {plane.Role}; cutting it would " +
                    "require resampling chroma, which is not a crop.");

            planes[i] = TightPlane(plane, region.Width / plane.SubsamplingX,
                region.Height / plane.SubsamplingY, ref length);
        }

        return SurfacePlan.Allow(WithPlanes(descriptor, region.Width, region.Height, planes), length);
    }

    private static SurfacePlan PlanMirror(ImageDescriptor descriptor, bool horizontal)
    {
        if (FullFrameReason(descriptor, "flip") is { } fullFrame)
            return SurfacePlan.Refuse(fullFrame);

        // A subsampled plane's groups are chroma blocks; reversing them is exact only when the image width is a
        // whole number of blocks. Half a block cannot be flipped, and padding the last one would invent chroma.
        if (horizontal && descriptor.Width % descriptor.ChromaSubsampling.X != 0)
            return SurfacePlan.Refuse(
                $"A {descriptor.Width}-pixel-wide {descriptor.ChromaSubsampling.X}x{descriptor.ChromaSubsampling.Y} " +
                "surface cannot be flipped horizontally: the last chroma block would fall half outside the image.");

        var planes = new PlaneDescriptor[descriptor.Planes.Count];
        long length = 0;
        for (var i = 0; i < planes.Length; i++)
        {
            var plane = descriptor.Planes[i];
            planes[i] = TightPlane(plane, plane.Width, plane.Height, ref length);
        }

        return SurfacePlan.Allow(WithPlanes(descriptor, descriptor.Width, descriptor.Height, planes), length);
    }

    private static SurfacePlan PlanRotate90(ImageDescriptor descriptor)
    {
        if (FullFrameReason(descriptor, "rotate") is { } fullFrame)
            return SurfacePlan.Refuse(fullFrame);

        foreach (var plane in descriptor.Planes)
        {
            if (plane.PixelStride != plane.Format.BytesPerComponent)
                return SurfacePlan.Refuse(
                    $"A {plane.Format} plane stores {plane.PixelStride / plane.Format.BytesPerComponent} samples " +
                    "per group; a quarter turn would make that group vertical, which the layout cannot express.");
            if (plane.SubsamplingX != plane.SubsamplingY)
                return SurfacePlan.Refuse(
                    $"A {plane.SubsamplingX}x{plane.SubsamplingY} plane turned a quarter turn becomes " +
                    $"{plane.SubsamplingY}x{plane.SubsamplingX}, a layout no decoder here produces and the " +
                    "conversion has no geometry for.");
        }

        var planes = new PlaneDescriptor[descriptor.Planes.Count];
        long length = 0;
        for (var i = 0; i < planes.Length; i++)
        {
            var plane = descriptor.Planes[i];
            planes[i] = TightPlane(plane, plane.Height, plane.Width, ref length, plane.SubsamplingY,
                plane.SubsamplingX);
        }

        return SurfacePlan.Allow(WithPlanes(descriptor, descriptor.Height, descriptor.Width, planes), length);
    }

    private static SurfacePlan PlanResize(ImageDescriptor descriptor, int width, int height)
    {
        if (FullFrameReason(descriptor, "resize") is { } fullFrame)
            return SurfacePlan.Refuse(fullFrame);

        foreach (var plane in descriptor.Planes)
        {
            if (plane.PixelStride != plane.Format.BytesPerComponent)
                return SurfacePlan.Refuse(
                    $"A {plane.Format} plane stores {plane.PixelStride / plane.Format.BytesPerComponent} samples " +
                    "per group; resampling it as one channel would move one component into another's position.");
            if (plane.Format.Sample is SampleType.Float16 or SampleType.Float32)
                return SurfacePlan.Refuse(
                    "A float plane has no integer resampler here; import it into a working format first.");
            if (plane.Format.Endianness == SampleEndianness.BigEndian &&
                plane.Format.ValidBits == plane.Format.ContainerBits)
                return SurfacePlan.Refuse(
                    $"A {plane.Format} plane stores its full-width 16-bit samples big-endian; the plane resampler " +
                    "only supports byte-swapped narrow samples on the native path.");
        }

        var planes = new PlaneDescriptor[descriptor.Planes.Count];
        long length = 0;
        for (var i = 0; i < planes.Length; i++)
        {
            var plane = descriptor.Planes[i];
            planes[i] = TightPlane(plane, CeilDiv(width, plane.SubsamplingX), CeilDiv(height, plane.SubsamplingY),
                ref length);
        }

        return SurfacePlan.Allow(WithPlanes(descriptor, width, height, planes), length);
    }

    /// <summary>
    /// The visible region is a second grid. Resolving the result against both would need a rule for what the
    /// operation means for the overscan, and no decoder in the pipeline produces one, so it is refused.
    /// </summary>
    private static string? FullFrameReason(ImageDescriptor descriptor, string operation) =>
        descriptor.IsFullFrame
            ? null
            : $"A {descriptor.Width}x{descriptor.Height} surface declares a visible region of " +
              $"{descriptor.VisibleRegion.Width}x{descriptor.VisibleRegion.Height}; a {operation} would have to " +
              "resolve the result against the storage grid and the visible grid at once.";

    private static ImageDescriptor WithPlanes(ImageDescriptor source, int width, int height,
        PlaneDescriptor[] planes) =>
        new(width, height, source.Layout, source.PrimaryFormat, planes, source.Color,
            orientation: source.Orientation, resolution: source.Resolution);

    /// <summary>The same plane at a tight stride, appended after the planes already laid out.</summary>
    private static PlaneDescriptor TightPlane(PlaneDescriptor plane, int width, int height, ref long offset,
        int subsamplingX = -1, int subsamplingY = -1)
    {
        var tight = new PlaneDescriptor(plane.Role, plane.Format, width, height, offset,
            pixelStride: plane.PixelStride,
            subsamplingX: subsamplingX < 0 ? plane.SubsamplingX : subsamplingX,
            subsamplingY: subsamplingY < 0 ? plane.SubsamplingY : subsamplingY);
        offset += (long)tight.RowStride * height;
        return tight;
    }

    /// <summary>Bytes a descriptor's planes span, from the first plane's offset to the last plane's end.</summary>
    internal static long Length(ImageDescriptor descriptor)
    {
        long end = 0;
        foreach (var plane in descriptor.Planes)
            end = Math.Max(end, plane.Offset + (long)plane.RowStride * plane.Height);
        return end;
    }

    /// <summary>
    /// True when two descriptors describe the same surface for planning: the same grid, layout, primary format
    /// and per-plane geometry, offsets and strides included.
    /// <para>
    /// This is the key a caller uses when one compiled plan has to serve several sources. Strides are part of it
    /// because the plan's surface lengths are computed from them once, so a plan planned against a tight surface
    /// would under-reserve for a padded one. The visible region is part of it because a surface step is refused
    /// when the two grids disagree; leaving it out would let a plan choose a step the executor then refuses.
    /// Colour and orientation are not: they do not change a single copied byte, and each source keeps its own
    /// statement in its own result.
    /// </para>
    /// </summary>
    internal static bool Matches(ImageDescriptor left, ImageDescriptor right)
    {
        if (left.Width != right.Width || left.Height != right.Height || left.Layout != right.Layout
            || left.PrimaryFormat != right.PrimaryFormat || left.Planes.Count != right.Planes.Count
            || left.VisibleRegion != right.VisibleRegion)
            return false;

        for (var i = 0; i < left.Planes.Count; i++)
        {
            if (left.Planes[i] != right.Planes[i])
                return false;
        }

        return true;
    }

    private static int CeilDiv(int value, int divisor) => (value + divisor - 1) / divisor;
}
