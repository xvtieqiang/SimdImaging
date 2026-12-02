using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging;

/// <summary>
/// The one place where codec colour and metadata values are translated into the contract's own types.
/// <para>
/// The facade keeps the codec value alongside the contract value: encoders need the original colour encoding
/// verbatim, and the contract cannot reconstruct it (the codec exposes no constructor for <c>ColorEncoding</c>).
/// Keeping both avoids a lossy round trip through a mapping that cannot be inverted.
/// </para>
/// </summary>
internal static class MediaContractAdapter
{
    internal static MediaMetadata FromCodec(ImageMetadata metadata) =>
        new(metadata.Exif, metadata.Xmp);

    internal static ImageMetadata ToCodec(MediaMetadata metadata) => new()
    {
        Exif = metadata.Exif,
        Xmp = metadata.Xmp,
    };

    internal static MediaColorInfo FromCodec(ColorEncoding encoding, ImageMetadata metadata)
    {
        var signalling = encoding == ColorEncoding.AssumedSrgb
            ? ColorSignalling.Assumed
            : ColorSignalling.Signalled;

        return new MediaColorInfo(
            signalling,
            FromPrimaries(encoding.Primaries),
            FromTransfer(encoding.Transfer),
            // A decoded raster is RGB: the codec has already applied any YCbCr matrix, and ColorEncoding
            // has no slot for one. Recording Identity is the only statement the data supports.
            MediaMatrixCoefficients.Identity,
            encoding.FullRange,
            MediaChromaLocation.Unspecified,
            FromFloat(encoding.Float),
            metadata.Icc);
    }

    internal static PixelRect? ToCodecRect(ImageRect? rect) => rect is { } value
        ? new PixelRect(value.X, value.Y, value.Width, value.Height)
        : null;

    internal static ImageRect FromCodecRect(PixelRect rect) =>
        new(rect.X, rect.Y, rect.Width, rect.Height);

    internal static ImageProperties FromHeader(ImageInfo info)
    {
        var resolution = info.Resolution is { } density
            ? new ImageDensity(density.X, density.Y, FromUnit(density.Unit))
            : (ImageDensity?)null;

        return new ImageProperties(
            info.Width, info.Height, info.BitDepth, info.Channels,
            FromCodecSampleType(info.SampleFormat),
            (PixelOrientation)(int)info.Orientation,
            info.FrameCount,
            FromCodec(info.Format),
            resolution,
            info.HasThumbnail);
    }

    internal static ImageInfo ToHeader(ImageProperties properties)
    {
        return new ImageInfo(
            properties.Width, properties.Height, properties.Channels, ToSample(properties.Sample))
        {
            BitDepth = properties.BitDepth,
            Orientation = (ImageOrientation)(int)properties.Orientation,
            FrameCount = properties.FrameCount,
            HasThumbnail = properties.HasThumbnail,
            Resolution = properties.Resolution is { } density
                ? new Resolution(density.X, density.Y, ToUnit(density.Unit))
                : null,
        };
    }

    internal static SampleType FromCodecSampleType(SampleFormat sample) => sample switch
    {
        SampleFormat.UInt8 => SampleType.UInt8,
        SampleFormat.UInt16 => SampleType.UInt16,
        SampleFormat.Float32 => SampleType.Float32,
        _ => SampleType.UInt8,
    };

    private static SampleFormat ToSample(SampleType sample) => sample switch
    {
        SampleType.UInt16 => SampleFormat.UInt16,
        SampleType.Float16 or SampleType.Float32 => SampleFormat.Float32,
        SampleType.UInt32 => SampleFormat.UInt16,
        _ => SampleFormat.UInt8,
    };

    private static DensityUnit FromUnit(ResolutionUnit unit) => unit switch
    {
        global::Sdcb.SimdCodecs.Abstractions.ResolutionUnit.PerInch => DensityUnit.Inch,
        global::Sdcb.SimdCodecs.Abstractions.ResolutionUnit.PerCentimeter => DensityUnit.Centimetre,
        global::Sdcb.SimdCodecs.Abstractions.ResolutionUnit.PerMeter => DensityUnit.Metre,
        _ => DensityUnit.Unknown,
    };

    private static ResolutionUnit ToUnit(DensityUnit unit) => unit switch
    {
        DensityUnit.Inch => global::Sdcb.SimdCodecs.Abstractions.ResolutionUnit.PerInch,
        DensityUnit.Centimetre => global::Sdcb.SimdCodecs.Abstractions.ResolutionUnit.PerCentimeter,
        DensityUnit.Metre => global::Sdcb.SimdCodecs.Abstractions.ResolutionUnit.PerMeter,
        _ => global::Sdcb.SimdCodecs.Abstractions.ResolutionUnit.PerInch,
    };

    internal static ContainerFormat FromCodec(ImageFormat format) => format switch
    {
        ImageFormat.Png => ContainerFormat.Png,
        ImageFormat.Jpeg => ContainerFormat.Jpeg,
        ImageFormat.Bmp => ContainerFormat.Bmp,
        ImageFormat.Gif => ContainerFormat.Gif,
        ImageFormat.Webp => ContainerFormat.Webp,
        ImageFormat.Tiff => ContainerFormat.Tiff,
        ImageFormat.Qoi => ContainerFormat.Qoi,
        ImageFormat.Pnm => ContainerFormat.Pnm,
        ImageFormat.Ico => ContainerFormat.Ico,
        ImageFormat.Cur => ContainerFormat.Cur,
        ImageFormat.Jpeg2000 => ContainerFormat.Jpeg2000,
        ImageFormat.Jbig2 => ContainerFormat.Jbig2,
        ImageFormat.JpegXl => ContainerFormat.JpegXl,
        ImageFormat.JpegXr => ContainerFormat.JpegXr,
        ImageFormat.OpenExr => ContainerFormat.OpenExr,
        ImageFormat.Pfm => ContainerFormat.Pfm,
        ImageFormat.Psd => ContainerFormat.Psd,
        ImageFormat.Avif => ContainerFormat.Avif,
        ImageFormat.Heif => ContainerFormat.Heif,
        _ => ContainerFormat.Unknown,
    };

    internal static ImageFormat ToCodec(ContainerFormat format) => format switch
    {
        ContainerFormat.Png => ImageFormat.Png,
        ContainerFormat.Jpeg => ImageFormat.Jpeg,
        ContainerFormat.Bmp => ImageFormat.Bmp,
        ContainerFormat.Gif => ImageFormat.Gif,
        ContainerFormat.Webp => ImageFormat.Webp,
        ContainerFormat.Tiff => ImageFormat.Tiff,
        ContainerFormat.Qoi => ImageFormat.Qoi,
        ContainerFormat.Pnm => ImageFormat.Pnm,
        ContainerFormat.Ico => ImageFormat.Ico,
        ContainerFormat.Cur => ImageFormat.Cur,
        ContainerFormat.Jpeg2000 => ImageFormat.Jpeg2000,
        ContainerFormat.Jbig2 => ImageFormat.Jbig2,
        ContainerFormat.JpegXl => ImageFormat.JpegXl,
        ContainerFormat.JpegXr => ImageFormat.JpegXr,
        ContainerFormat.OpenExr => ImageFormat.OpenExr,
        ContainerFormat.Pfm => ImageFormat.Pfm,
        ContainerFormat.Psd => ImageFormat.Psd,
        ContainerFormat.Avif => ImageFormat.Avif,
        ContainerFormat.Heif => ImageFormat.Heif,
        _ => ImageFormat.Unknown,
    };

    internal static SampleFormat ToCodecSampleFormat(WorkingFormat format) => format switch
    {
        WorkingFormat.Rgba8 => SampleFormat.UInt8,
        WorkingFormat.Rgba16 => SampleFormat.UInt16,
        WorkingFormat.Rgba32F => SampleFormat.Float32,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Not a defined working format."),
    };

    internal static WorkingFormat FromCodecSampleFormat(SampleFormat sample) => sample switch
    {
        SampleFormat.UInt8 => WorkingFormat.Rgba8,
        SampleFormat.UInt16 => WorkingFormat.Rgba16,
        SampleFormat.Float32 => WorkingFormat.Rgba32F,
        _ => throw new ArgumentOutOfRangeException(nameof(sample), sample, "Not a defined sample format."),
    };

    internal static PixelFormat ToCodecPixelFormat(WorkingFormat format) => format switch
    {
        WorkingFormat.Rgba8 => PixelFormat.Rgba32,
        WorkingFormat.Rgba16 => PixelFormat.Rgba64,
        _ => throw new NotSupportedException(
            "Float32 samples have no integer PixelFormat. Apply a tone map or Linearize() to 8/16 bits before encoding."),
    };

    private static MediaColorPrimaries FromPrimaries(ColorPrimaries primaries) => primaries switch
    {
        ColorPrimaries.BT709 => MediaColorPrimaries.Bt709,
        ColorPrimaries.BT470M => MediaColorPrimaries.Bt470M,
        ColorPrimaries.BT470BG => MediaColorPrimaries.Bt470BG,
        ColorPrimaries.SMPTE170M => MediaColorPrimaries.Smpte170M,
        ColorPrimaries.SMPTE240M => MediaColorPrimaries.Smpte240M,
        ColorPrimaries.Generic => MediaColorPrimaries.GenericFilm,
        ColorPrimaries.BT2020 => MediaColorPrimaries.Bt2020,
        ColorPrimaries.SMPTE428 => MediaColorPrimaries.Smpte428,
        ColorPrimaries.DciP3 => MediaColorPrimaries.DciP3,
        ColorPrimaries.DisplayP3 => MediaColorPrimaries.DisplayP3,
        ColorPrimaries.EBU3213 => MediaColorPrimaries.Ebu3213,
        _ => MediaColorPrimaries.Unspecified,
    };

    private static SampleTransferCurve FromTransfer(TransferFunction transfer) => transfer switch
    {
        TransferFunction.Srgb => SampleTransferCurve.Srgb,
        TransferFunction.Linear => SampleTransferCurve.Linear,
        TransferFunction.BT709 or TransferFunction.BT1361 => SampleTransferCurve.Rec709,
        TransferFunction.Iec6196624 => SampleTransferCurve.Gamma22,
        TransferFunction.Pq => SampleTransferCurve.Pq,
        TransferFunction.Hlg => SampleTransferCurve.Hlg,
        _ => SampleTransferCurve.Srgb,
    };

    private static MediaFloatSemantics FromFloat(FloatSemantics semantics) => semantics switch
    {
        FloatSemantics.SceneReferred => MediaFloatSemantics.SceneReferred,
        FloatSemantics.DisplayReferred => MediaFloatSemantics.DisplayReferred,
        _ => MediaFloatSemantics.NotApplicable,
    };
}
