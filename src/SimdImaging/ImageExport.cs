using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Jpeg;
using Sdcb.SimdCodecs.Webp;
using SimdImaging.Abstractions;

namespace SimdImaging;

/// <summary>
/// The export boundary: the one place that turns a working image into encoded bytes, and the one place that
/// decides what a <see cref="SaveOptions"/> means for a given container.
/// <para>
/// It exists so the file-side entries — <c>Image.Save</c>, <c>Image.Encode</c>, the streaming writer and the
/// tile writer — cannot grow a second set of format rules. A quality or lossless setting that stopped
/// applying because one of them built its options differently would be invisible until someone compared
/// outputs, so the options are built here and nowhere else.
/// </para>
/// </summary>
public static class ImageExporter
{
    /// <summary>Encodes the image to a byte array.</summary>
    /// <param name="image">The image; only frame 0 is written in this milestone.</param>
    /// <param name="format">The container to write.</param>
    /// <param name="options">Quality and metadata; null uses the image's own metadata and encoder defaults.</param>
    /// <param name="cancellationToken">Checked between coarse units of work.</param>
    /// <exception cref="ArgumentNullException"><paramref name="image"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="format"/> is <see cref="ContainerFormat.Unknown"/>, or
    /// <see cref="SaveOptions.JpegQuality"/> is set for a non-JPEG format.</exception>
    /// <exception cref="NotSupportedException">Float32 pixels: there is no integer projection without a tone map.</exception>
    public static byte[] Encode(Image image, ContainerFormat format, SaveOptions? options = null,
        CancellationToken cancellationToken = default) => Encode(image, format, options, cancellationToken, out _);

    /// <summary>Encodes the image and reports what the encode gave up.</summary>
    /// <param name="image">The image; only frame 0 is written in this milestone.</param>
    /// <param name="format">The container to write.</param>
    /// <param name="options">Quality, metadata and the loss policy; null uses the encoder defaults.</param>
    /// <param name="cancellationToken">Checked between coarse units of work.</param>
    /// <param name="report">What the encode gave up, including an authorised bit-depth reduction.</param>
    /// <exception cref="ConversionNotAllowedException">A 16-bit image was written to an 8-bit-only container
    /// without <see cref="ConversionPolicy.AllowBitDepthReduction"/>.</exception>
    /// <exception cref="NotSupportedException">Float32 pixels, or a container with no registered encoder.</exception>
    public static byte[] Encode(Image image, ContainerFormat format, SaveOptions? options,
        CancellationToken cancellationToken, out ConversionReport report)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (format == ContainerFormat.Unknown)
            throw new ArgumentException("Unknown is not an encodable format.", nameof(format));
        if (image.FrameCount > 1)
            throw new NotSupportedException(
                $"The image has {image.FrameCount} frames and this build writes one; encoding it would drop every frame after the first. Select a frame with KeepFrames first.");
        options ??= SaveOptions.Default;

        Image source = image;
        Image? narrowed = null;
        try
        {
            if (image.Format == WorkingFormat.Rgba16 && IsEightBitOnly(format))
            {
                var loss = new ConversionLoss(ConversionLossKind.BitDepth, 16, 8,
                    $"a 16-bit image was written to an 8-bit-only {format} container");
                if ((options.Conversion & ConversionPolicy.AllowBitDepthReduction) == 0)
                    throw new ConversionNotAllowedException(loss, options.Conversion);

                // Rescale by our own rule instead of the codec's high-byte truncation, which maps a 10-bit
                // sample in a 16-bit word to 0..3 and silently destroys the picture.
                narrowed = image.NarrowTo8(image.NativeFormat.ValidBits);
                source = narrowed;
                report = new ConversionReport([loss]);
            }
            else
            {
                report = ConversionReport.Empty;
            }

            var pixelFormat = MediaContractAdapter.ToCodecPixelFormat(source.Format);
            var encodeOptions = BuildEncodeOptions(format, options);

            var frame = source[0];
            var view = frame.Pixels.View;
            return ImageCodecs.Encode(view.Span, source.Width, source.Height, pixelFormat,
                MediaContractAdapter.ToCodec(format),
                stride: view.Stride,
                options: encodeOptions,
                metadata: options.Metadata is { } supplied
                    ? MediaContractAdapter.ToCodec(supplied)
                    : MediaContractAdapter.ToCodec(source.Metadata),
                cancellationToken: cancellationToken);
        }
        finally
        {
            narrowed?.Dispose();
        }
    }

    /// <summary>Containers whose encoders in Sdcb.SimdCodecs 2.1.0 take only 8-bit samples. Measured by encoding
    /// an Rgba16 ramp and reading the result back: PNG / TIFF / PNM return Rgba16, these five return Rgba8.
    /// A container not on this list is assumed capable of 16 bits; a wrong assumption here would be a silent
    /// loss, so additions must come from the same measurement rather than from the format's name.</summary>
    private static bool IsEightBitOnly(ContainerFormat format) => format is
        ContainerFormat.Jpeg or ContainerFormat.Webp or ContainerFormat.Bmp or ContainerFormat.Gif or ContainerFormat.Qoi;

    /// <summary>Guard for the row-fed writers, which cannot rescale a stream of 16-bit rows into an 8-bit
    /// container without buffering a whole frame. Refuse rather than hand the codec samples it will truncate;
    /// a caller that authorises the loss can use the in-memory export, which does the rescale correctly.</summary>
    /// <exception cref="ConversionNotAllowedException">The policy did not authorise the reduction.</exception>
    /// <exception cref="NotSupportedException">The reduction was authorised but this entry cannot perform it.</exception>
    internal static void GuardEncodingDepth(
        WorkingFormat working, ContainerFormat container, SaveOptions options, string entry)
    {
        if (working != WorkingFormat.Rgba16 || !IsEightBitOnly(container))
            return;

        var loss = new ConversionLoss(ConversionLossKind.BitDepth, 16, 8,
            $"a 16-bit row stream was written to an 8-bit-only {container} container");
        if ((options.Conversion & ConversionPolicy.AllowBitDepthReduction) == 0)
            throw new ConversionNotAllowedException(loss, options.Conversion);

        throw new NotSupportedException(
            $"{entry} cannot narrow 16-bit rows to {container}: the rescaled destination needs a new buffer layout. " +
            "Use Image.Encode, which applies the same policy and rescales by the source's valid bits.");
    }

    /// <summary>The encoder options a <see cref="SaveOptions"/> implies, with the "wrong format" checks that make a
    /// silently ignored field impossible. Shared by <c>Encode</c> and the file-side chain in
    /// <see cref="ImageTranscode"/>: two copies of this rule would drift, and the drift would show up as a quality
    /// or lossless setting that stopped applying.</summary>
    internal static EncodeOptions? BuildEncodeOptions(ContainerFormat format, SaveOptions options)
    {
        EncodeOptions? encodeOptions = null;
        if (format == ContainerFormat.Jpeg)
            encodeOptions = new JpegEncodeOptions { Quality = options.JpegQuality ?? 90 };
        else if (options.JpegQuality is not null)
            throw new ArgumentException("JpegQuality only applies to ContainerFormat.Jpeg.", nameof(options));

        // Sdcb.SimdCodecs 2.0 encodes WebP lossily unless told otherwise; this is the knob that says otherwise.
        // Exact keeps the RGB under alpha 0, which the codec otherwise flattens: "lossless" should mean the bytes
        // come back unchanged, hidden pixels included.
        if (format == ContainerFormat.Webp)
        {
            if (options.WebpLossless == true)
                encodeOptions = new WebpLosslessEncodeOptions { Exact = true };
        }
        else if (options.WebpLossless is not null)
        {
            throw new ArgumentException("WebpLossless only applies to ContainerFormat.Webp.", nameof(options));
        }

        return encodeOptions;
    }
}
