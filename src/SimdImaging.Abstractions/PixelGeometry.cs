namespace SimdImaging.Abstractions;

/// <summary>
/// The one place a pixel window's geometry is checked. <see cref="PixelView"/> and
/// <see cref="ReadOnlyPixelView"/> are the same window with a different write permission, so the rule that
/// decides whether a window is addressable must not exist twice: two copies drift, and the drift surfaces as a
/// read-only view that admits a stride the writable one rejects.
/// </summary>
internal static class PixelGeometry
{
    internal static void Validate(int memoryLength, int offset, int width, int height, int stride,
        WorkingFormat format, string memoryParameter)
    {
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "Width must be positive.");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "Height must be positive.");
        if (offset < 0)
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "Offset must not be negative.");

        var itemSize = format.BytesPerPixel();
        var rowBytes = checked(width * itemSize);
        if (stride < rowBytes)
            throw new ArgumentOutOfRangeException(nameof(stride), stride,
                $"Stride must be at least {rowBytes} bytes for {width} pixels of {format}.");
        if ((long)offset + (long)stride * height > memoryLength)
            throw new ArgumentException(
                $"A {width}x{height} {format} view at offset {offset} with stride {stride} does not fit in " +
                $"{memoryLength} bytes.", memoryParameter);
    }
}
