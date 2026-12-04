namespace SimdImaging.Abstractions;

/// <summary>What the samples of a pixel mean.</summary>
public enum ColorModel : byte
{
    /// <summary>One luma-like channel, possibly with alpha.</summary>
    Gray = 0,

    /// <summary>Red, green and blue, possibly with alpha.</summary>
    Rgb = 1,

    /// <summary>Luma plus chroma difference: planar, semi-planar, or a packed 4:2:2 group.</summary>
    YCbCr = 2,
}

/// <summary>The order components appear in memory.</summary>
public enum ComponentOrder : byte
{
    /// <summary>One component per pixel.</summary>
    Gray = 0,

    /// <summary>Luma then alpha.</summary>
    GrayAlpha = 1,

    /// <summary>R, G, B.</summary>
    Rgb = 2,

    /// <summary>B, G, R.</summary>
    Bgr = 3,

    /// <summary>R, G, B, A.</summary>
    Rgba = 4,

    /// <summary>B, G, R, A.</summary>
    Bgra = 5,

    /// <summary>Interleaved chroma pair, Cb then Cr: the chroma plane of NV12 and P010.</summary>
    CbCr = 6,

    /// <summary>Interleaved chroma pair, Cr then Cb: the chroma plane of NV21.</summary>
    CrCb = 7,

    /// <summary>
    /// One packed 4:2:2 group per two pixels, luma first: Y Cb Y Cr, the layout of YUY2 and — in 16-bit
    /// containers with ten valid bits — Y210.
    /// </summary>
    Yuyv = 8,

    /// <summary>One packed 4:2:2 group per two pixels, chroma first: Cb Y Cr Y, the layout of UYVY.</summary>
    Uyvy = 9,
}

/// <summary>The numeric type of one component sample.</summary>
public enum SampleType : byte
{
    /// <summary>Unsigned 8-bit.</summary>
    UInt8 = 0,

    /// <summary>Unsigned 16-bit.</summary>
    UInt16 = 1,

    /// <summary>Unsigned 32-bit.</summary>
    UInt32 = 2,

    /// <summary>IEEE 754 binary16.</summary>
    Float16 = 3,

    /// <summary>IEEE 754 binary32.</summary>
    Float32 = 4,
}

/// <summary>Where a sample narrower than its container sits inside it.</summary>
public enum BitAlignment : byte
{
    /// <summary>The low <c>ValidBits</c> of the container carry the value: 10-bit video in a 16-bit word.</summary>
    LeastSignificant = 0,

    /// <summary>The high <c>ValidBits</c> carry the value: MSB-aligned packed formats.</summary>
    MostSignificant = 1,
}

/// <summary>The byte order of a multi-byte sample. A one-byte sample has no order and is always
/// <see cref="LittleEndian"/>, the canonical spelling.</summary>
public enum SampleEndianness : byte
{
    /// <summary>Least-significant byte first.</summary>
    LittleEndian = 0,

    /// <summary>Most-significant byte first.</summary>
    BigEndian = 1,
}

/// <summary>How alpha relates to colour.</summary>
public enum AlphaSemantics : byte
{
    /// <summary>No alpha channel.</summary>
    None = 0,

    /// <summary>Alpha is not folded into colour.</summary>
    Straight = 1,

    /// <summary>Colour is already multiplied by alpha.</summary>
    Premultiplied = 2,
}

/// <summary>
/// How one pixel's components are stored. This describes the data, never the working representation: it is
/// what a decoder hands over, not what an operator computes in.
/// <para>
/// The fields are orthogonal rather than one enum per concrete format, because the concrete set is unbounded
/// (every depth, order, alignment and alpha convention) while the dimensions are not. Subsampling is not here:
/// it relates planes to each other and lives on <see cref="PlaneDescriptor"/>.
/// </para>
/// </summary>
public readonly struct PixelFormatDescriptor : IEquatable<PixelFormatDescriptor>
{
    /// <summary>Creates a descriptor. Call <see cref="Validate"/> before trusting it.</summary>
    public PixelFormatDescriptor(
        ColorModel model, ComponentOrder order, SampleType sample, int containerBits, int validBits,
        BitAlignment alignment = BitAlignment.LeastSignificant, AlphaSemantics alpha = AlphaSemantics.None,
        SampleEndianness endianness = SampleEndianness.LittleEndian)
    {
        Model = model;
        Order = order;
        Sample = sample;
        ContainerBits = containerBits;
        ValidBits = validBits;
        Alignment = alignment;
        Alpha = alpha;
        Endianness = endianness;
    }

    /// <summary>What the samples mean.</summary>
    public ColorModel Model { get; }

    /// <summary>The component order within a pixel.</summary>
    public ComponentOrder Order { get; }

    /// <summary>The numeric type of one component.</summary>
    public SampleType Sample { get; }

    /// <summary>Bits one component occupies in memory: 8, 16 or 32.</summary>
    public int ContainerBits { get; }

    /// <summary>Bits that actually carry the value. Never greater than <see cref="ContainerBits"/>.</summary>
    public int ValidBits { get; }

    /// <summary>Where the valid bits sit inside the container.</summary>
    public BitAlignment Alignment { get; }

    /// <summary>How alpha relates to colour.</summary>
    public AlphaSemantics Alpha { get; }

    /// <summary>The byte order of a multi-byte sample; always <see cref="SampleEndianness.LittleEndian"/>
    /// for a one-byte sample.</summary>
    public SampleEndianness Endianness { get; }

    /// <summary>Bytes one component occupies: 1, 2 or 4.</summary>
    public int BytesPerComponent => ContainerBits / 8;

    /// <summary>Components per pixel group in this layout: 1 to 4. A packed 4:2:2 group is four samples
    /// covering two pixels, so this is four and <see cref="BytesPerPixel"/> is the group's size.</summary>
    public int Components => Order switch
    {
        ComponentOrder.Gray => 1,
        ComponentOrder.GrayAlpha or ComponentOrder.CbCr or ComponentOrder.CrCb => 2,
        ComponentOrder.Rgb or ComponentOrder.Bgr => 3,
        ComponentOrder.Rgba or ComponentOrder.Bgra or ComponentOrder.Yuyv or ComponentOrder.Uyvy => 4,
        _ => 0,
    };

    /// <summary>Bytes one pixel occupies when tight. Zero for an undefined layout.</summary>
    public int BytesPerPixel => Components * BytesPerComponent;

    /// <summary>True when the samples are not plain integers at their full container width.</summary>
    public bool IsNarrowOrFloat => ValidBits != ContainerBits || Sample is SampleType.Float16 or SampleType.Float32;

    /// <summary>RGBA at 8 bits, straight alpha: four 8-bit components, 4 bytes per pixel.</summary>
    public static PixelFormatDescriptor Rgba8 =>
        new(ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt8, 8, 8, alpha: AlphaSemantics.Straight);

    /// <summary>RGBA at 16 bits, straight alpha: four 16-bit components, 8 bytes per pixel.</summary>
    public static PixelFormatDescriptor Rgba16 =>
        new(ColorModel.Rgb, ComponentOrder.Rgba, SampleType.UInt16, 16, 16, alpha: AlphaSemantics.Straight);

    /// <summary>RGBA at 32-bit float.</summary>
    public static PixelFormatDescriptor Rgba32F =>
        new(ColorModel.Rgb, ComponentOrder.Rgba, SampleType.Float32, 32, 32, alpha: AlphaSemantics.Straight);

    /// <summary>One 8-bit luma component.</summary>
    public static PixelFormatDescriptor Gray8 =>
        new(ColorModel.Gray, ComponentOrder.Gray, SampleType.UInt8, 8, 8);

    /// <summary>One 16-bit luma component.</summary>
    public static PixelFormatDescriptor Gray16 =>
        new(ColorModel.Gray, ComponentOrder.Gray, SampleType.UInt16, 16, 16);

    /// <summary>A single video component of <paramref name="validBits"/> in a 16-bit container, low-aligned.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The depth is not 8, 10, 12 or 16.</exception>
    public static PixelFormatDescriptor YCbCr(int validBits) => validBits switch
    {
        8 => new(ColorModel.YCbCr, ComponentOrder.Gray, SampleType.UInt8, 8, 8),
        10 or 12 => new(ColorModel.YCbCr, ComponentOrder.Gray, SampleType.UInt16, 16, validBits),
        16 => new(ColorModel.YCbCr, ComponentOrder.Gray, SampleType.UInt16, 16, 16),
        _ => throw new ArgumentOutOfRangeException(nameof(validBits), validBits,
            "A video component is 8, 10, 12 or 16 bits."),
    };

    /// <summary>
    /// A packed 4:2:2 group of <paramref name="validBits"/>: YUY2 when <paramref name="order"/> is
    /// <see cref="ComponentOrder.Yuyv"/> (8-bit) and Y210 when it is the same order in 16-bit containers with ten
    /// valid bits; UYVY when the order is <see cref="ComponentOrder.Uyvy"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The order is not a packed 4:2:2 order, or the depth is not
    /// 8, 10, 12 or 16.</exception>
    public static PixelFormatDescriptor Yuv422(ComponentOrder order, int validBits)
    {
        if (order is not (ComponentOrder.Yuyv or ComponentOrder.Uyvy))
            throw new ArgumentOutOfRangeException(nameof(order), order, "Not a packed 4:2:2 component order.");
        return validBits switch
        {
            8 => new(ColorModel.YCbCr, order, SampleType.UInt8, 8, 8),
            10 or 12 => new(ColorModel.YCbCr, order, SampleType.UInt16, 16, validBits),
            16 => new(ColorModel.YCbCr, order, SampleType.UInt16, 16, 16),
            _ => throw new ArgumentOutOfRangeException(nameof(validBits), validBits,
                "A video component is 8, 10, 12 or 16 bits."),
        };
    }

    /// <summary>
    /// Rejects layouts that cannot be read unambiguously: a sample type that disagrees with its container, a
    /// valid width outside the container, a non-canonical alignment, a component order that contradicts the
    /// colour model, or alpha declared on a layout that has no alpha channel.
    /// </summary>
    /// <exception cref="ArgumentException">The descriptor is not a valid layout.</exception>
    public void Validate()
    {
        var expected = Sample switch
        {
            SampleType.UInt8 => 8,
            SampleType.UInt16 or SampleType.Float16 => 16,
            SampleType.UInt32 or SampleType.Float32 => 32,
            _ => throw new ArgumentException($"Unknown sample type {Sample}.", nameof(Sample)),
        };
        if (ContainerBits != expected)
            throw new ArgumentException(
                $"A {Sample} sample occupies {expected} bits, not {ContainerBits}.", nameof(ContainerBits));
        if (ValidBits <= 0 || ValidBits > ContainerBits)
            throw new ArgumentException(
                $"ValidBits {ValidBits} must be in 1..{ContainerBits}.", nameof(ValidBits));

        // One spelling per layout: a full-width sample has nothing to align, so it is always low-aligned.
        if (ValidBits == ContainerBits && Alignment != BitAlignment.LeastSignificant)
            throw new ArgumentException(
                "A full-width sample has no spare bits to align; use BitAlignment.LeastSignificant.", nameof(Alignment));

        // A one-byte sample has no byte order; keep the single canonical spelling.
        if (ContainerBits == 8 && Endianness != SampleEndianness.LittleEndian)
            throw new ArgumentException(
                "An 8-bit sample has no byte order; use SampleEndianness.LittleEndian.", nameof(Endianness));

        if (Components == 0)
            throw new ArgumentException($"Unknown component order {Order}.", nameof(Order));

        var orderMatchesModel = Model switch
        {
            ColorModel.Gray => Order is ComponentOrder.Gray or ComponentOrder.GrayAlpha,
            ColorModel.Rgb => Order is ComponentOrder.Rgb or ComponentOrder.Bgr
                or ComponentOrder.Rgba or ComponentOrder.Bgra,
            ColorModel.YCbCr => Order is ComponentOrder.Gray or ComponentOrder.CbCr or ComponentOrder.CrCb
                or ComponentOrder.Yuyv or ComponentOrder.Uyvy,
            _ => throw new ArgumentException($"Unknown colour model {Model}.", nameof(Model)),
        };
        if (!orderMatchesModel)
            throw new ArgumentException($"{Order} is not a valid order for {Model}.", nameof(Order));

        if (Model == ColorModel.YCbCr && Sample is SampleType.Float16 or SampleType.Float32)
            throw new ArgumentException("YCbCr samples are integer; float video is not a layout this contract reads.",
                nameof(Sample));

        var hasAlpha = Order is ComponentOrder.GrayAlpha or ComponentOrder.Rgba or ComponentOrder.Bgra;
        if (hasAlpha && Alpha == AlphaSemantics.None)
            throw new ArgumentException($"{Order} has an alpha channel; say whether it is straight or premultiplied.",
                nameof(Alpha));
        if (!hasAlpha && Alpha != AlphaSemantics.None)
            throw new ArgumentException($"{Order} has no alpha channel, but Alpha is {Alpha}.", nameof(Alpha));
    }

    /// <inheritdoc/>
    public bool Equals(PixelFormatDescriptor other) =>
        Model == other.Model && Order == other.Order && Sample == other.Sample
        && ContainerBits == other.ContainerBits && ValidBits == other.ValidBits
        && Alignment == other.Alignment && Alpha == other.Alpha && Endianness == other.Endianness;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is PixelFormatDescriptor other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Model, Order, Sample, ContainerBits, ValidBits, Alignment, Alpha, Endianness);

    /// <summary>Value equality.</summary>
    public static bool operator ==(PixelFormatDescriptor left, PixelFormatDescriptor right) => left.Equals(right);

    /// <summary>Value inequality.</summary>
    public static bool operator !=(PixelFormatDescriptor left, PixelFormatDescriptor right) => !left.Equals(right);

    /// <inheritdoc/>
    public override string ToString()
    {
        var depth = ValidBits == ContainerBits ? string.Empty : $"{ValidBits}in{ContainerBits}/{Alignment}";
        var endian = Endianness == SampleEndianness.LittleEndian ? string.Empty : "/BE";
        return $"{Model}/{Order}/{Sample}{depth}{endian}";
    }
}
