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
    /// <exception cref="ArgumentException"><paramref name="format"/> is <see cref="ImageFormat.Unknown"/>, or
    /// <see cref="SaveOptions.JpegQuality"/> is set for a non-JPEG format.</exception>
    /// <exception cref="NotSupportedException">Float32 pixels: there is no integer projection without a tone map.</exception>
    public static byte[] Encode(Image image, ImageFormat format, SaveOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (format == ImageFormat.Unknown)
            throw new ArgumentException("Unknown is not an encodable format.", nameof(format));
        if (image.FrameCount > 1)
            throw new NotSupportedException(
                $"The image has {image.FrameCount} frames and this build writes one; encoding it would drop every frame after the first. Select a frame with KeepFrames first.");
        options ??= SaveOptions.Default;

        var pixelFormat = image.Format.ToPixelFormat();
        var encodeOptions = BuildEncodeOptions(format, options);

        var frame = image[0];
        var view = frame.Pixels.View;
        return ImageCodecs.Encode(view.Span, image.Width, image.Height, pixelFormat, format,
            stride: view.Stride,
            options: encodeOptions,
            metadata: options.Metadata ?? image.Metadata,
            cancellationToken: cancellationToken);
    }

    /// <summary>The encoder options a <see cref="SaveOptions"/> implies, with the "wrong format" checks that make a
    /// silently ignored field impossible. Shared by <see cref="Encode"/> and the file-side chain in
    /// <see cref="ImageTranscode"/>: two copies of this rule would drift, and the drift would show up as a quality
    /// or lossless setting that stopped applying.</summary>
    internal static EncodeOptions? BuildEncodeOptions(ImageFormat format, SaveOptions options)
    {
        EncodeOptions? encodeOptions = null;
        if (format == ImageFormat.Jpeg)
            encodeOptions = new JpegEncodeOptions { Quality = options.JpegQuality ?? 90 };
        else if (options.JpegQuality is not null)
            throw new ArgumentException("JpegQuality only applies to ImageFormat.Jpeg.", nameof(options));

        // Sdcb.SimdCodecs 2.0 encodes WebP lossily unless told otherwise; this is the knob that says otherwise.
        // Exact keeps the RGB under alpha 0, which the codec otherwise flattens: "lossless" should mean the bytes
        // come back unchanged, hidden pixels included.
        if (format == ImageFormat.Webp)
        {
            if (options.WebpLossless == true)
                encodeOptions = new WebpLosslessEncodeOptions { Exact = true };
        }
        else if (options.WebpLossless is not null)
        {
            throw new ArgumentException("WebpLossless only applies to ImageFormat.Webp.", nameof(options));
        }

        return encodeOptions;
    }
}
