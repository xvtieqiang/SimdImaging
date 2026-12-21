using System.Runtime.InteropServices;
using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Jpeg;
using Sdcb.SimdCodecs.Webp;
using SimdImaging.Abstractions;

namespace SimdImaging;

public sealed partial class Image
{
    /// <summary>Reads and decodes an image file.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="InvalidDataException">The bytes are not a recognised, decodable image.</exception>
    /// <exception cref="ArgumentException"><see cref="LoadOptions.Region"/> does not lie inside the image, or it is
    /// combined with <see cref="LoadOptions.PreferNativeScale"/>.</exception>
    /// <exception cref="InvalidOperationException">The output would exceed <see cref="LoadOptions.MaxPixels"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Image Load(string path, LoadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Load(File.ReadAllBytes(path), options, cancellationToken);
    }

    /// <summary>Decodes an image held in memory.</summary>
    /// <exception cref="InvalidDataException">The bytes are not a recognised, decodable image.</exception>
    /// <exception cref="ArgumentException"><see cref="LoadOptions.Region"/> does not lie inside the image, or it is
    /// combined with <see cref="LoadOptions.PreferNativeScale"/>.</exception>
    /// <exception cref="InvalidOperationException">The output would exceed <see cref="LoadOptions.MaxPixels"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Image Load(ReadOnlySpan<byte> data, LoadOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty)
            throw new InvalidDataException("Empty input.");
        options ??= LoadOptions.Default;

        if (!ImageCodecs.TryReadInfo(data, out var info))
            throw new InvalidDataException("The stream is not a recognised image format.");

        var scaleDenominator = options.ScaleDenominator ?? 1;
        if (options.PreferNativeScale && scaleDenominator > 1)
        {
            // A region is expressed in the pixels of the scale it is given at. Negotiating a different scale would
            // silently reinterpret those coordinates, so the two do not combine.
            if (options.Region is not null)
                throw new ArgumentException(
                    "PreferNativeScale changes the reduction, which would reinterpret Region's coordinates. " +
                    "Use one or the other.", nameof(options));

            // Which reduction the codec can do without a second pass. A native 1 means "this codec does not scale
            // natively at all": taking it would decode the full image, worse on every axis than the box filter.
            var targetWidth = (info.Width + scaleDenominator - 1) / scaleDenominator;
            var targetHeight = (info.Height + scaleDenominator - 1) / scaleDenominator;
            if (ImageCodecs.TryGetClosestSize(data, targetWidth, targetHeight, out _, out _, out var native)
                && native > 1 && native != scaleDenominator)
                scaleDenominator = native;
        }

        var decodeOptions = new DecodeOptions
        {
            Region = MediaContractAdapter.ToCodecRect(options.Region),
            ScaleDenominator = scaleDenominator,
            ApplyOrientation = options.ApplyOrientation,
        };

        // GetOutputSize(in ImageInfo) rather than the width/height overload: with ApplyOrientation it is the one
        // that knows orientations 5..8 exchange the axes.
        var (outputWidth, outputHeight) = decodeOptions.GetOutputSize(info);
        var outputPixels = (long)outputWidth * outputHeight;
        if (outputPixels > options.MaxPixels)
            throw new InvalidOperationException(
                $"The decoded image would be {outputWidth}x{outputHeight} = {outputPixels} pixels, above the {options.MaxPixels} pixel limit.");

        // An animation or a multi-page document needs the session: it owns the frame reader and the compositing
        // state. A still keeps the zero-copy span path.
        if (info.FrameCount > 1)
        {
            if (options.Representation == ImageRepresentation.Native)
                throw new NotSupportedException(
                    "A multi-frame source has no native representation: the frame reader composes each frame " +
                    "through the codec's RGBA path, so there is no decoder surface per frame to keep. Load it " +
                    "as Working and select a frame.");
            return LoadFrames(data.ToArray(), options, decodeOptions, info, cancellationToken);
        }

        if (options.Representation == ImageRepresentation.Native)
            return LoadNative(data, options, decodeOptions, info, cancellationToken);

        if (!ImageCodecs.TryDecode(data, out var decoded, decodeOptions, cancellationToken))
            throw new InvalidDataException("The header was recognised but the pixel data could not be decoded.");

        using (decoded)
        {
            var format = options.Format ?? MediaContractAdapter.FromCodecSampleFormat(decoded.SampleFormat);
            var buffer = ImageImporter.ToBuffer(decoded, format, options.Pool, options.Conversion, out var conversion);
            try
            {
                var outputInfo = new ImageInfo(decoded.Width, decoded.Height, 4, MediaContractAdapter.ToCodecSampleFormat(format))
                {
                    Format = info.Format,
                    BitDepth = info.BitDepth,
                    // The tag describes the stored pixels; once the codec has applied it the pixels are upright,
                    // and reporting the file's value would make the next save turn them again.
                    Orientation = options.ApplyOrientation ? ImageOrientation.Normal : info.Orientation,
                    FrameCount = 1,
                    ColorEncoding = decoded.ColorEncoding,
                    Resolution = info.Resolution,
                    HasThumbnail = info.HasThumbnail,
                };
                var image = new Image([new ImageFrame(buffer, null)], outputInfo, format,
                    decoded.ColorEncoding, decoded.Metadata)
                {
                    NativeFormat = ImageImporter.Describe(decoded).PrimaryFormat,
                    Conversion = conversion,
                };
                return image;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Decodes an image read from a stream, starting at its current position. The stream is left open — the caller
    /// owns it. Everything downstream works on bytes, so the rest of the stream is buffered first.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="InvalidDataException">The bytes are not a recognised, decodable image.</exception>
    /// <exception cref="ArgumentException"><see cref="LoadOptions.Region"/> does not lie inside the image, or it is
    /// combined with <see cref="LoadOptions.PreferNativeScale"/>.</exception>
    /// <exception cref="InvalidOperationException">The output would exceed <see cref="LoadOptions.MaxPixels"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static Image Load(Stream stream, LoadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return Load(ReadToEnd(stream, cancellationToken), options, cancellationToken);
    }

    /// <summary>Buffers what is left of <paramref name="stream"/>. Reads in chunks instead of calling
    /// <see cref="Stream.CopyTo(Stream)"/>, whose synchronous overload cannot observe the token: a 100 MB read that
    /// ignores cancellation is the kind of promise this library does not make.</summary>
    private static byte[] ReadToEnd(Stream stream, CancellationToken cancellationToken)
    {
        var capacity = stream.CanSeek && stream.Length > stream.Position
            ? (int)Math.Min(stream.Length - stream.Position, int.MaxValue)
            : 0;

        using var copy = new MemoryStream(capacity);
        var chunk = new byte[64 * 1024];
        for (var read = stream.Read(chunk); read > 0; read = stream.Read(chunk))
        {
            cancellationToken.ThrowIfCancellationRequested();
            copy.Write(chunk, 0, read);
        }

        return copy.ToArray();
    }

    /// <summary>
    /// Decodes every frame of an animation or a multi-page document. The codec hands back composited canvases,
    /// so frame <c>i</c> is what a viewer shows at that point — this method only converts and stores them.
    /// </summary>
    private static Image LoadFrames(ReadOnlyMemory<byte> data, LoadOptions options, DecodeOptions decodeOptions,
        ImageInfo info, CancellationToken cancellationToken)    {
        using var session = ImageDecoder.Open(data);
        var count = session.FrameCount;
        var frames = new ImageFrame[count];
        var format = options.Format;
        var metadata = ImageMetadata.Empty;
        ColorEncoding encoding = ColorEncoding.AssumedSrgb;
        var width = 0;
        var height = 0;
        PixelFormatDescriptor nativeFormat = PixelFormatDescriptor.Rgba8;
        ConversionReport conversion = ConversionReport.Empty;

        try
        {
            for (var i = 0; i < count; i++)
            {
                var frame = session.GetFrame(i);
                using var decoded = frame.Decode(decodeOptions, cancellationToken);

                format ??= MediaContractAdapter.FromCodecSampleFormat(decoded.SampleFormat);
                if (decoded.Width * decoded.Height > options.MaxPixels)
                    throw new InvalidOperationException(
                        $"Frame {i} decodes to {decoded.Width}x{decoded.Height}, above the {options.MaxPixels} pixel limit.");

                var buffer = ImageImporter.ToBuffer(decoded, format.Value, options.Pool, options.Conversion,
                    out var frameConversion);
                if (i == 0)
                {
                    nativeFormat = ImageImporter.NativeFormatOf(decoded);
                    conversion = frameConversion;
                }

                frames[i] = new ImageFrame(buffer, frame.Duration);
                metadata = decoded.Metadata;
                encoding = decoded.ColorEncoding;
                width = decoded.Width;
                height = decoded.Height;
            }
        }
        catch
        {
            foreach (var frame in frames)
                frame?.Dispose();
            throw;
        }

        var workingFormat = format ?? WorkingFormat.Rgba8;
        var outputInfo = new ImageInfo(width, height, 4, MediaContractAdapter.ToCodecSampleFormat(workingFormat))
        {
            Format = info.Format,
            BitDepth = info.BitDepth,
            // Same rule as the still path: applied by the frame decoder, so the pixels are upright already.
            Orientation = options.ApplyOrientation ? ImageOrientation.Normal : info.Orientation,
            FrameCount = count,
            ColorEncoding = encoding,
            Resolution = info.Resolution,
            HasThumbnail = info.HasThumbnail,
        };

        return new Image(frames, outputInfo, workingFormat, encoding, metadata)
        {
            NativeFormat = nativeFormat,
            Conversion = conversion,
        };
    }

    /// <summary>
    /// Decodes without converting: the image holds the decoder's own surface, and the first pixel read converts
    /// it under the load's loss policy. The planar path keeps the three planes and the matrix, range and siting
    /// the file declared; every other case copies the codec's interleaved raster into a lease the image owns.
    /// </summary>
    private static Image LoadNative(ReadOnlySpan<byte> data, LoadOptions options, DecodeOptions decodeOptions,
        ImageInfo info, CancellationToken cancellationToken)
    {
        var format = options.Format ?? MediaContractAdapter.FromCodecSampleFormat(info.SampleFormat);

        // The planar decoder takes the whole file and no decode options: a region, a scale or an orientation
        // would be silently ignored, so it is only used when the caller asked for none of them.
        var plain = !options.ApplyOrientation && options.Region is null && (options.ScaleDenominator ?? 1) == 1;
        if (plain && ImageImporter.TryImportPlanar(data, options.Pool, out var planar))
        {
            var surface = planar!;
            try
            {
                var descriptor = surface.Descriptor;
                var metadata = ReadMetadata(data);
                var image = BuildNative(surface, format, options, info, metadata, info.ColorEncoding);
                // The planes carry the matrix and range; the header carries primaries, transfer and ICC. A
                // conversion has not happened, so the surface's own signalling is the truthful one.
                var header = MediaContractAdapter.FromCodec(info.ColorEncoding, metadata);
                image.Color = new MediaColorInfo(
                    header.Signalling, header.Primaries, header.Transfer,
                    descriptor.Color.Matrix, descriptor.Color.FullRange, descriptor.Color.Chroma,
                    descriptor.Color.FloatSemantics, descriptor.Color.Icc, descriptor.Color.Hdr);
                return image;
            }
            catch
            {
                surface.Dispose();
                throw;
            }
        }

        if (!ImageCodecs.TryDecode(data, out var decoded, decodeOptions, cancellationToken))
            throw new InvalidDataException("The header was recognised but the pixel data could not be decoded.");

        using (decoded)
        {
            var color = MediaContractAdapter.FromCodec(decoded.ColorEncoding, decoded.Metadata);
            var descriptor = ImageImporter.Describe(decoded, color);
            if (descriptor.PrimaryFormat.Sample == SampleType.Float32)
                throw new NotSupportedException(
                    "The surface boundary has no float import: converting float samples to integers needs a tone " +
                    "policy it does not have. Load as Working, which widens floats through the codec's converter.");
            var lease = PixelLease.Own((options.Pool ?? ArrayPixelPool.Shared)
                .Rent(checked((int)descriptor.Planes[0].RequiredLength)));
            PixelSurface surface;
            try
            {
                decoded.Pixels.CopyTo(lease.WritableMemory.Span);
                surface = PixelSurface.Create(descriptor, lease, MediaContractAdapter.FromCodec(decoded.Metadata));
            }
            catch
            {
                lease.Dispose();
                throw;
            }

            try
            {
                return BuildNative(surface, format, options, info, decoded.Metadata, decoded.ColorEncoding);
            }
            catch
            {
                surface.Dispose();
                throw;
            }
        }
    }

    /// <summary>Wraps a decoder surface as an image whose frames still hold it.</summary>
    private static Image BuildNative(PixelSurface surface, WorkingFormat format, LoadOptions options,
        ImageInfo info, ImageMetadata metadata, ColorEncoding encoding)
    {
        var descriptor = surface.Descriptor;
        var outputInfo = new ImageInfo(descriptor.Width, descriptor.Height, 4,
            MediaContractAdapter.ToCodecSampleFormat(format))
        {
            Format = info.Format,
            BitDepth = info.BitDepth,
            Orientation = options.ApplyOrientation ? ImageOrientation.Normal : info.Orientation,
            FrameCount = 1,
            ColorEncoding = encoding,
            Resolution = info.Resolution,
            HasThumbnail = info.HasThumbnail,
        };

        return new Image([new ImageFrame(surface, format, options.Conversion, options.Pool, null)],
            outputInfo, format, encoding, metadata)
        {
            NativeFormat = descriptor.PrimaryFormat,
        };
    }

    /// <summary>The metadata blocks a planar decode does not carry. The codec documents this as a whole-file
    /// read, which is why it only happens on the opt-in native path. <c>TryReadMetadata</c> reads the blocks
    /// without decoding pixels; the session's <c>Metadata</c> property allocates a full decoded frame.</summary>
    private static ImageMetadata ReadMetadata(ReadOnlySpan<byte> data) =>
        ImageCodecs.TryReadMetadata(data, out var metadata) ? metadata : ImageMetadata.Empty;

    /// <summary>Like <see cref="Load(ReadOnlySpan{byte}, LoadOptions?, CancellationToken)"/>, but returns false instead
    /// of throwing when the bytes are not a decodable image.</summary>
    public static bool TryLoad(ReadOnlySpan<byte> data, out Image? image, LoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            image = Load(data, options, cancellationToken);
            return true;
        }
        catch (InvalidDataException)
        {
            image = null;
            return false;
        }
    }

    /// <summary>Like <see cref="Load(Stream, LoadOptions?, CancellationToken)"/>, but returns false instead of
    /// throwing when the bytes are not a decodable image. The stream is left open either way.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    public static bool TryLoad(Stream stream, out Image? image, LoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            image = Load(stream, options, cancellationToken);
            return true;
        }
        catch (InvalidDataException)
        {
            image = null;
            return false;
        }
    }

    /// <summary>
    /// Decodes an image read from a stream, awaiting the read. Only the read is asynchronous: the decode itself is
    /// CPU-bound and runs synchronously on the continuation. The stream is left open.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="InvalidDataException">The bytes are not a recognised, decodable image.</exception>
    /// <exception cref="ArgumentException"><see cref="LoadOptions.Region"/> does not lie inside the image, or it is
    /// combined with <see cref="LoadOptions.PreferNativeScale"/>.</exception>
    /// <exception cref="InvalidOperationException">The output would exceed <see cref="LoadOptions.MaxPixels"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<Image> LoadAsync(Stream stream, LoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var data = await ReadToEndAsync(stream, cancellationToken).ConfigureAwait(false);
        return Load(data, options, cancellationToken);
    }

    /// <summary>Reads and decodes an image file, awaiting the read (see
    /// <see cref="LoadAsync(Stream, LoadOptions?, CancellationToken)"/> for what is and is not asynchronous).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="InvalidDataException">The bytes are not a recognised, decodable image.</exception>
    /// <exception cref="ArgumentException"><see cref="LoadOptions.Region"/> does not lie inside the image, or it is
    /// combined with <see cref="LoadOptions.PreferNativeScale"/>.</exception>
    /// <exception cref="InvalidOperationException">The output would exceed <see cref="LoadOptions.MaxPixels"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public static async Task<Image> LoadAsync(string path, LoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        var data = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        return Load(data, options, cancellationToken);
    }

    /// <summary>Like <see cref="LoadAsync(Stream, LoadOptions?, CancellationToken)"/>, but returns null instead of
    /// throwing when the bytes are not a decodable image. The stream is left open either way.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    public static async Task<Image?> TryLoadAsync(Stream stream, LoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await LoadAsync(stream, options, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Like <see cref="LoadAsync(string, LoadOptions?, CancellationToken)"/>, but returns null instead of
    /// throwing when the file is not a decodable image.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static async Task<Image?> TryLoadAsync(string path, LoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await LoadAsync(path, options, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>The asynchronous twin of the chunked read in <see cref="ReadToEnd(Stream, CancellationToken)"/>:
    /// same capacity guess, same 64 KB chunks, but the loop yields to the caller between reads.</summary>
    private static async Task<byte[]> ReadToEndAsync(Stream stream, CancellationToken cancellationToken)
    {
        var capacity = stream.CanSeek && stream.Length > stream.Position
            ? (int)Math.Min(stream.Length - stream.Position, int.MaxValue)
            : 0;

        using var copy = new MemoryStream(capacity);
        var chunk = new byte[64 * 1024];
        for (var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
             read > 0;
             read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false))
            copy.Write(chunk, 0, read);

        return copy.ToArray();
    }

    /// <summary>Encodes the image and writes it to <paramref name="path"/>. The format comes from the extension.</summary>    /// <exception cref="NotSupportedException">The extension names no format this build can write, or the image has
    /// more than one frame — writing frame 0 of an animation would silently drop the rest.</exception>
    public static void Save(Image image, string path, SaveOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(path);
        var format = FormatFromExtension(Path.GetExtension(path));
        File.WriteAllBytes(path, Encode(image, format, options, cancellationToken));
    }

    /// <summary>Encodes the image to a byte array.</summary>
    /// <param name="image">The image; only frame 0 is written in this milestone.</param>
    /// <param name="format">The container to write.</param>
    /// <param name="options">Quality and metadata; null uses the image's own metadata and encoder defaults.</param>
    /// <param name="cancellationToken">Checked between coarse units of work.</param>
    /// <exception cref="ArgumentException"><paramref name="format"/> is <see cref="ContainerFormat.Unknown"/>, or
    /// <see cref="SaveOptions.JpegQuality"/> is set for a non-JPEG format.</exception>
    /// <exception cref="NotSupportedException">Float32 pixels: there is no integer projection without a tone map.</exception>
    public static byte[] Encode(Image image, ContainerFormat format, SaveOptions? options = null,
        CancellationToken cancellationToken = default) =>
        ImageExporter.Encode(image, format, options, cancellationToken);

    /// <summary>Encodes and reports what the encode gave up, including an authorised bit-depth reduction.</summary>
    public static byte[] Encode(Image image, ContainerFormat format, SaveOptions? options,
        CancellationToken cancellationToken, out ConversionReport report) =>
        ImageExporter.Encode(image, format, options, cancellationToken, out report);

    internal static Image FromDecodedImage(IDecodedImage decoded, WorkingFormat? format, IPixelPool? pool)
    {
        var working = format ?? MediaContractAdapter.FromCodecSampleFormat(decoded.SampleFormat);
        var buffer = ImageImporter.ToBuffer(decoded, working, pool, ConversionPolicy.Strict, out var conversion);
        try
        {
            var info = new ImageInfo(decoded.Width, decoded.Height, 4, MediaContractAdapter.ToCodecSampleFormat(working))
            {
                Orientation = ImageOrientation.Normal,
                FrameCount = 1,
                ColorEncoding = decoded.ColorEncoding,
            };

            return new Image([new ImageFrame(buffer, null)], info, working, decoded.ColorEncoding, decoded.Metadata)
            {
                NativeFormat = ImageImporter.NativeFormatOf(decoded),
                Conversion = conversion,
            };
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    internal static ContainerFormat FormatFromExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".png" => ContainerFormat.Png,
        ".jpg" or ".jpeg" or ".jpe" or ".jfif" => ContainerFormat.Jpeg,
        ".bmp" or ".dib" => ContainerFormat.Bmp,
        ".gif" => ContainerFormat.Gif,
        ".webp" => ContainerFormat.Webp,
        ".tif" or ".tiff" => ContainerFormat.Tiff,
        ".qoi" => ContainerFormat.Qoi,
        ".pbm" or ".pgm" or ".ppm" or ".pnm" or ".pam" => ContainerFormat.Pnm,
        ".ico" => ContainerFormat.Ico,
        ".cur" => ContainerFormat.Cur,
        ".jp2" or ".j2k" or ".jpc" or ".jpf" => ContainerFormat.Jpeg2000,
        ".jb2" or ".jbig2" => ContainerFormat.Jbig2,
        _ => throw new NotSupportedException($"No encoder is registered for '{extension}'."),
    };
}
