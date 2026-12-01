namespace SimdImaging.Abstractions;

/// <summary>What one plane of an image carries.</summary>
public enum PlaneRole : byte
{
    /// <summary>The only plane of an interleaved image, or the colour plane of a single-plane surface.</summary>
    Color = 0,

    /// <summary>Luma (Y).</summary>
    Luma = 1,

    /// <summary>Blue-difference chroma (Cb).</summary>
    ChromaCb = 2,

    /// <summary>Red-difference chroma (Cr).</summary>
    ChromaCr = 3,

    /// <summary>A separate alpha plane.</summary>
    Alpha = 4,
}

/// <summary>
/// Where one plane lives and how it is addressed: its logical size, its relation to the image grid, and the
/// byte geometry needed to validate every access before it happens.
/// <para>
/// The plane does not own memory. Ownership and lifetime belong to the <see cref="PixelLease"/> the surface
/// holds, so several planes can share one owner and there is exactly one place that releases it.
/// </para>
/// </summary>
public readonly struct PlaneDescriptor : IEquatable<PlaneDescriptor>
{
    /// <summary>Creates a plane descriptor.</summary>
    /// <param name="role">What the plane carries.</param>
    /// <param name="format">The layout of one sample group in this plane.</param>
    /// <param name="width">Logical width, in samples groups, not bytes.</param>
    /// <param name="height">Logical height, in rows.</param>
    /// <param name="offset">Byte offset from the start of the leased memory.</param>
    /// <param name="rowStride">Bytes between the start of consecutive rows.</param>
    /// <param name="pixelStride">Bytes between adjacent pixel groups; zero means tight.</param>
    /// <param name="subsamplingX">Horizontal relation to the image grid: 1 for full resolution, 2 for 4:2:0.</param>
    /// <param name="subsamplingY">Vertical relation to the image grid: 1 for full resolution, 2 for 4:2:0.</param>
    /// <exception cref="ArgumentOutOfRangeException">A size, stride, offset or subsampling factor is out of range.</exception>
    public PlaneDescriptor(
        PlaneRole role, PixelFormatDescriptor format, int width, int height,
        long offset = 0, int rowStride = 0, int pixelStride = 0, int subsamplingX = 1, int subsamplingY = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(rowStride);
        ArgumentOutOfRangeException.ThrowIfNegative(pixelStride);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(subsamplingX);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(subsamplingY);

        format.Validate();

        var tight = format.BytesPerPixel;
        if (pixelStride != 0 && pixelStride < tight)
            throw new ArgumentOutOfRangeException(nameof(pixelStride), pixelStride,
                $"A pixel group is at least {tight} bytes; a smaller stride would overlap samples.");
        if (rowStride != 0 && rowStride < (long)width * (pixelStride == 0 ? tight : pixelStride))
            throw new ArgumentOutOfRangeException(nameof(rowStride), rowStride,
                "A row stride smaller than one row would make rows overlap.");

        Role = role;
        Format = format;
        Width = width;
        Height = height;
        Offset = offset;
        PixelStride = pixelStride == 0 ? tight : pixelStride;
        RowStride = rowStride == 0 ? checked(width * PixelStride) : rowStride;
        SubsamplingX = subsamplingX;
        SubsamplingY = subsamplingY;
    }

    /// <summary>What the plane carries.</summary>
    public PlaneRole Role { get; }

    /// <summary>The layout of one pixel group in this plane.</summary>
    public PixelFormatDescriptor Format { get; }

    /// <summary>Logical width in pixel groups.</summary>
    public int Width { get; }

    /// <summary>Logical height in rows.</summary>
    public int Height { get; }

    /// <summary>Byte offset from the start of the leased memory.</summary>
    public long Offset { get; }

    /// <summary>Bytes between the start of consecutive rows. Always at least <see cref="RowBytes"/>.</summary>
    public int RowStride { get; }

    /// <summary>Bytes between adjacent pixel groups. Always at least the format's tight size.</summary>
    public int PixelStride { get; }

    /// <summary>Horizontal relation to the image grid.</summary>
    public int SubsamplingX { get; }

    /// <summary>Vertical relation to the image grid.</summary>
    public int SubsamplingY { get; }

    /// <summary>Bytes actually occupied by one row, excluding the padding a stride may add.</summary>
    public long RowBytes => (long)Width * PixelStride;

    /// <summary>
    /// Bytes a lease must provide for this plane to be readable: the last row's payload included, padding after
    /// it excluded. Computed in 64-bit so an absurd descriptor cannot wrap into a passing one.
    /// </summary>
    public long RequiredLength => Offset + (long)RowStride * (Height - 1) + RowBytes;

    /// <summary>True when the plane is at full resolution on both axes.</summary>
    public bool IsFullResolution => SubsamplingX == 1 && SubsamplingY == 1;

    /// <inheritdoc/>
    public bool Equals(PlaneDescriptor other) =>
        Role == other.Role && Format == other.Format && Width == other.Width && Height == other.Height
        && Offset == other.Offset && RowStride == other.RowStride && PixelStride == other.PixelStride
        && SubsamplingX == other.SubsamplingX && SubsamplingY == other.SubsamplingY;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is PlaneDescriptor other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Role, Format, Width, Height, Offset, RowStride, PixelStride, SubsamplingX);

    /// <summary>Value equality.</summary>
    public static bool operator ==(PlaneDescriptor left, PlaneDescriptor right) => left.Equals(right);

    /// <summary>Value inequality.</summary>
    public static bool operator !=(PlaneDescriptor left, PlaneDescriptor right) => !left.Equals(right);

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Role} {Width}x{Height} @{Offset} stride {RowStride}/{PixelStride} ({Format}, {SubsamplingX}x{SubsamplingY})";
}
