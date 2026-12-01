namespace SimdImaging.Abstractions;

/// <summary>How much is known about a surface's colour semantics.</summary>
public enum ColorSignalling : byte
{
    /// <summary>Nothing is known. Any transform must be authorised explicitly.</summary>
    Unknown = 0,

    /// <summary>The source did not say, and the caller accepted the contract's default (sRGB).</summary>
    Assumed = 1,

    /// <summary>The source stated its primaries, transfer, matrix and range.</summary>
    Signalled = 2,
}

/// <summary>Colour primaries, by the H.273 code point they are usually signalled with.</summary>
public enum MediaColorPrimaries : byte
{
    /// <summary>Not stated.</summary>
    Unspecified = 0,

    /// <summary>Rec. ITU-R BT.709.</summary>
    Bt709 = 1,

    /// <summary>BT.470 System M.</summary>
    Bt470M = 2,

    /// <summary>BT.470 System BG.</summary>
    Bt470BG = 3,

    /// <summary>SMPTE 170M.</summary>
    Smpte170M = 4,

    /// <summary>SMPTE 240M.</summary>
    Smpte240M = 5,

    /// <summary>Generic film.</summary>
    GenericFilm = 6,

    /// <summary>Rec. ITU-R BT.2020 / BT.2100.</summary>
    Bt2020 = 7,

    /// <summary>SMPTE ST 428-1 (DCI).</summary>
    Smpte428 = 8,

    /// <summary>DCI-P3.</summary>
    DciP3 = 9,

    /// <summary>Display P3.</summary>
    DisplayP3 = 10,

    /// <summary>EBU Tech 3213-E.</summary>
    Ebu3213 = 11,
}

/// <summary>YCbCr matrix coefficients, by the H.273 code point they are usually signalled with.</summary>
public enum MediaMatrixCoefficients : byte
{
    /// <summary>Not stated. Converting YCbCr with this value is refused unless the caller authorises a guess.</summary>
    Unspecified = 0,

    /// <summary>The samples are already R, G, B: no matrix to apply.</summary>
    Identity = 1,

    /// <summary>BT.709 / BT.2020 non-constant luminance.</summary>
    Bt709 = 2,

    /// <summary>FCC.</summary>
    Fcc = 3,

    /// <summary>BT.470 System BG.</summary>
    Bt470BG = 4,

    /// <summary>SMPTE 170M.</summary>
    Smpte170M = 5,

    /// <summary>SMPTE 240M.</summary>
    Smpte240M = 6,

    /// <summary>YCgCo.</summary>
    YCgCo = 7,

    /// <summary>BT.2020 non-constant luminance.</summary>
    Bt2020Ncl = 8,

    /// <summary>BT.2020 constant luminance.</summary>
    Bt2020Cl = 9,

    /// <summary>SMPTE ST 2085.</summary>
    Smpte2085 = 10,

    /// <summary>ICtCp.</summary>
    Ictcp = 11,
}

/// <summary>Where a chroma sample sits relative to the luma samples it covers.</summary>
public enum MediaChromaLocation : byte
{
    /// <summary>Not stated.</summary>
    Unspecified = 0,

    /// <summary>Co-sited with the left luma sample.</summary>
    Left = 1,

    /// <summary>Centred between the two luma samples it covers.</summary>
    Center = 2,

    /// <summary>Co-sited with the top-left luma sample.</summary>
    TopLeft = 3,

    /// <summary>Co-sited with the top luma sample.</summary>
    Top = 4,

    /// <summary>Co-sited with the bottom-left luma sample.</summary>
    BottomLeft = 5,

    /// <summary>Co-sited with the bottom luma sample.</summary>
    Bottom = 6,
}

/// <summary>What a float buffer means, when the source says.</summary>
public enum MediaFloatSemantics : byte
{
    /// <summary>Not a float surface, or not stated.</summary>
    NotApplicable = 0,

    /// <summary>Values are display-referred code values scaled to 0..1.</summary>
    DisplayReferred = 1,

    /// <summary>Values are scene-referred linear light.</summary>
    SceneReferred = 2,
}

/// <summary>
/// The colour semantics of a surface: what the numbers mean, not how they are stored.
/// <para>
/// <see cref="ColorSignalling"/> is part of the value on purpose. "Nobody said" and "the caller accepted sRGB"
/// are different facts, and a conversion that treats them alike is a silent assumption; the contract keeps
/// them distinguishable so a strict policy can refuse the first and proceed on the second.
/// </para>
/// </summary>
public readonly struct MediaColorInfo : IEquatable<MediaColorInfo>
{
    /// <summary>Creates a colour description.</summary>
    public MediaColorInfo(
        ColorSignalling signalling,
        MediaColorPrimaries primaries = MediaColorPrimaries.Unspecified,
        SampleTransferCurve transfer = SampleTransferCurve.Srgb,
        MediaMatrixCoefficients matrix = MediaMatrixCoefficients.Identity,
        bool fullRange = true,
        MediaChromaLocation chroma = MediaChromaLocation.Unspecified,
        MediaFloatSemantics floatSemantics = MediaFloatSemantics.NotApplicable,
        ReadOnlyMemory<byte> icc = default)
    {
        Signalling = signalling;
        Primaries = primaries;
        Transfer = transfer;
        Matrix = matrix;
        FullRange = fullRange;
        Chroma = chroma;
        FloatSemantics = floatSemantics;
        Icc = icc;
    }

    /// <summary>How much of the rest of this value is actually known.</summary>
    public ColorSignalling Signalling { get; }

    /// <summary>Colour primaries.</summary>
    public MediaColorPrimaries Primaries { get; }

    /// <summary>Transfer function, shared with the sampling layer's enum.</summary>
    public SampleTransferCurve Transfer { get; }

    /// <summary>YCbCr matrix coefficients; <see cref="MediaMatrixCoefficients.Identity"/> for RGB data.</summary>
    public MediaMatrixCoefficients Matrix { get; }

    /// <summary>True for full range (0..2^n-1), false for the video range (16..235 / 16..240 at 8 bits).</summary>
    public bool FullRange { get; }

    /// <summary>Chroma siting, for subsampled surfaces.</summary>
    public MediaChromaLocation Chroma { get; }

    /// <summary>What a float surface means, when the source says.</summary>
    public MediaFloatSemantics FloatSemantics { get; }

    /// <summary>An embedded ICC profile, when the source carried one. Empty otherwise.</summary>
    public ReadOnlyMemory<byte> Icc { get; }

    /// <summary>True when the source stated its colour semantics.</summary>
    public bool IsSignalled => Signalling == ColorSignalling.Signalled;

    /// <summary>True when nothing at all is known.</summary>
    public bool IsUnknown => Signalling == ColorSignalling.Unknown;

    /// <summary>True when an ICC profile travels with the surface.</summary>
    public bool HasIcc => Icc.Length > 0;

    /// <summary>Nothing is known. A strict conversion refuses to transform this.</summary>
    public static MediaColorInfo Unknown => new(ColorSignalling.Unknown);

    /// <summary>The contract's documented default for RGB data whose source said nothing, and the value a
    /// caller gets when it accepts that default explicitly.</summary>
    public static MediaColorInfo AssumedSrgb => new(
        ColorSignalling.Assumed, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
        MediaMatrixCoefficients.Identity, fullRange: true, MediaChromaLocation.Unspecified);

    /// <summary>A signalled sRGB surface, for codecs that state it.</summary>
    public static MediaColorInfo Srgb => new(
        ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
        MediaMatrixCoefficients.Identity, fullRange: true, MediaChromaLocation.Unspecified);

    /// <inheritdoc/>
    public bool Equals(MediaColorInfo other) =>
        Signalling == other.Signalling && Primaries == other.Primaries && Transfer == other.Transfer
        && Matrix == other.Matrix && FullRange == other.FullRange && Chroma == other.Chroma
        && FloatSemantics == other.FloatSemantics && Icc.Span.SequenceEqual(other.Icc.Span);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is MediaColorInfo other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Signalling, Primaries, Transfer, Matrix, FullRange, Chroma, FloatSemantics, Icc.Length);

    /// <summary>Value equality.</summary>
    public static bool operator ==(MediaColorInfo left, MediaColorInfo right) => left.Equals(right);

    /// <summary>Value inequality.</summary>
    public static bool operator !=(MediaColorInfo left, MediaColorInfo right) => !left.Equals(right);

    /// <inheritdoc/>
    public override string ToString() => Signalling == ColorSignalling.Unknown
        ? "colour unknown"
        : $"{Signalling}: {Primaries}/{Transfer}/{Matrix}/{(FullRange ? "full" : "limited")}/{Chroma}";
}
