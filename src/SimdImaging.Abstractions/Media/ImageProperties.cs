namespace SimdImaging.Abstractions;

/// <summary>The container a file was read from. Values are our own: an encoder change must not rewrite the
/// public surface, and a container with no registered codec can still be named.</summary>
public enum ContainerFormat : byte
{
    /// <summary>Not a container.</summary>
    Unknown = 0,
    Png, Jpeg, Bmp, Gif, Webp, Tiff, Qoi, Pnm, Ico, Cur, Jpeg2000, Jbig2, JpegXl, JpegXr,
    OpenExr, Pfm, Psd, Avif, Heif,
}

/// <summary>How stored pixels must be turned to appear upright. Values are the EXIF orientation codes.</summary>
public enum PixelOrientation : byte
{
    /// <summary>Stored pixels are already upright.</summary>
    Normal = 1,

    /// <summary>Mirrored horizontally.</summary>
    FlipHorizontal = 2,

    /// <summary>Turned 180 degrees.</summary>
    Rotate180 = 3,

    /// <summary>Mirrored vertically.</summary>
    FlipVertical = 4,

    /// <summary>Main diagonal transposed.</summary>
    Transpose = 5,

    /// <summary>Turned 90 degrees clockwise.</summary>
    Rotate90 = 6,

    /// <summary>Anti-diagonal transposed.</summary>
    Transverse = 7,

    /// <summary>Turned 270 degrees clockwise.</summary>
    Rotate270 = 8,
}

/// <summary>The unit a pixel density was declared in.</summary>
public enum DensityUnit : byte
{
    /// <summary>Unknown or absent.</summary>
    Unknown = 0,

    /// <summary>Dots per inch.</summary>
    Inch = 1,

    /// <summary>Dots per centimetre.</summary>
    Centimetre = 2,

    /// <summary>Dots per metre.</summary>
    Metre = 3,
}

/// <summary>A declared pixel density, kept with its unit rather than silently converted to DPI.</summary>
public readonly struct ImageDensity
{
    /// <summary>Creates a density.</summary>
    public ImageDensity(double x, double y, DensityUnit unit)
    {
        X = x;
        Y = y;
        Unit = unit;
    }

    /// <summary>Horizontal density.</summary>
    public double X { get; }

    /// <summary>Vertical density.</summary>
    public double Y { get; }

    /// <summary>What <see cref="X"/> and <see cref="Y"/> are measured in.</summary>
    public DensityUnit Unit { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{X:F2}x{Y:F2} {Unit}";
}

/// <summary>
/// What the file said about itself: geometry, stored depth, orientation, frame count and density.
/// <para>
/// This is deliberately separate from <see cref="ImageDescriptor"/> (how pixels are laid out) and from
/// <see cref="MediaColorInfo"/> (what the numbers mean). None of these fields is a codec type: the facade maps
/// the codec's header once, at the import boundary, and keeps its original value internally for encoders.
/// </para>
/// </summary>
public readonly struct ImageProperties
{
    /// <summary>Creates the header description.</summary>
    public ImageProperties(
        int width, int height, int bitDepth, int channels, SampleType sample, PixelOrientation orientation,
        int frameCount, ContainerFormat container, ImageDensity? resolution = null, bool hasThumbnail = false)
    {
        Width = width;
        Height = height;
        BitDepth = bitDepth;
        Channels = channels;
        Sample = sample;
        Orientation = orientation;
        FrameCount = frameCount;
        Container = container;
        Resolution = resolution;
        HasThumbnail = hasThumbnail;
    }

    /// <summary>Stored width, before any orientation is applied.</summary>
    public int Width { get; }

    /// <summary>Stored height, before any orientation is applied.</summary>
    public int Height { get; }

    /// <summary>Bits per channel the file declared, not necessarily the working format's width.</summary>
    public int BitDepth { get; }

    /// <summary>Samples per pixel the full decode produces: 1 to 4.</summary>
    public int Channels { get; }

    /// <summary>The per-channel sample type the full decode produces.</summary>
    public SampleType Sample { get; }

    /// <summary>The orientation tag as read. Operators may bake it in and report <see cref="PixelOrientation.Normal"/>.</summary>
    public PixelOrientation Orientation { get; }

    /// <summary>How many frames the file declares.</summary>
    public int FrameCount { get; }

    /// <summary>The container the file came from.</summary>
    public ContainerFormat Container { get; }

    /// <summary>The declared density, or null when the file declared none.</summary>
    public ImageDensity? Resolution { get; }

    /// <summary>True when the file carries an embedded preview.</summary>
    public bool HasThumbnail { get; }

    /// <summary>True when orientation 5..8 exchanges the stored width and height.</summary>
    public bool SwapsDimensions => Orientation is PixelOrientation.Transpose or PixelOrientation.Rotate90
        or PixelOrientation.Transverse or PixelOrientation.Rotate270;

    /// <inheritdoc/>
    public override string ToString() =>
        $"{Width}x{Height} {Channels}ch {BitDepth}-bit {Orientation} ({Container}, {FrameCount}f)";
}
