using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging;

/// <summary>
/// A decoded raster described in the library's own types. It borrows the codec-owned pixels: keep the
/// object that produced it alive for as long as this description is used. It does not dispose anything.
/// </summary>
public sealed class DecodedImage
{
    internal IDecodedImage CodecValue { get; }

    internal DecodedImage(IDecodedImage value) => CodecValue = value;

    /// <summary>
    /// Wraps caller-filled pixels as a decoded image. The array is borrowed, not copied: keep it alive while
    /// the wrapper is used. Colour is reported as assumed sRGB — the codec exposes no way to reconstruct
    /// arbitrary signalling from <see cref="MediaColorInfo"/>, so a caller needing an ICC profile should go
    /// through <c>Image.Load</c> instead.
    /// </summary>
    public static DecodedImage FromPixels(byte[] pixels, int width, int height, int channels,
        SampleType sample = SampleType.UInt8, int bitDepth = 0, MediaMetadata metadata = default)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        var codecSample = sample switch
        {
            SampleType.UInt8 => SampleFormat.UInt8,
            SampleType.UInt16 => SampleFormat.UInt16,
            _ => throw new NotSupportedException($"No integer codec sample for {sample}."),
        };
        return new DecodedImage(RasterImage.Wrap(width, height, channels, codecSample, pixels,
            ColorEncoding.AssumedSrgb, bitDepth, MediaContractAdapter.ToCodec(metadata)));
    }

    /// <summary>Pixel width.</summary>
    public int Width => CodecValue.Width;

    /// <summary>Pixel height.</summary>
    public int Height => CodecValue.Height;

    /// <summary>Samples per pixel: 1 to 4.</summary>
    public int Channels => CodecValue.Channels;

    /// <summary>The per-channel sample type.</summary>
    public SampleType Sample => MediaContractAdapter.FromCodecSampleType(CodecValue.SampleFormat);

    /// <summary>Bits of real precision per sample.</summary>
    public int BitDepth => CodecValue.BitDepth;

    /// <summary>EXIF and XMP exactly as the source carried them.</summary>
    public MediaMetadata Metadata => MediaContractAdapter.FromCodec(CodecValue.Metadata);

    /// <summary>What the source said about its colour, including any ICC profile.</summary>
    public MediaColorInfo Color => MediaContractAdapter.FromCodec(CodecValue.ColorEncoding, CodecValue.Metadata);

    /// <summary>The interleaved samples, borrowed from the codec.</summary>
    public ReadOnlySpan<byte> Pixels => CodecValue.Pixels;
}
