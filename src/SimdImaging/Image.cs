using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Color;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Geometry;

namespace SimdImaging;

/// <summary>
/// An image: one or more frames of RGBA pixels in a single <see cref="WorkingFormat"/>, plus the colour
/// signalling and metadata blocks the decoder reported.
/// <para>
/// Frames are owned; disposing the image releases their buffers to the pool. The static
/// <see cref="Load(string, LoadOptions?, CancellationToken)"/> family lives on this type on purpose: the
/// namespace is already <c>SimdImaging</c>, and <c>Image.Load(...)</c> is the shape .NET callers expect.
/// </para>
/// </summary>
public sealed partial class Image : IDisposable
{
    private ImageFrame[] _frames;
    private int _disposed;

    private Image(ImageFrame[] frames, ImageInfo info, WorkingFormat format,
        ColorEncoding colorEncoding, ImageMetadata metadata)
    {
        _frames = frames;
        foreach (var frame in _frames)
            frame.Converted = OnFrameConverted;
        CodecInfo = info;
        Info = MediaContractAdapter.FromHeader(info);
        Format = format;
        CodecColor = colorEncoding;
        CodecMetadata = metadata;
        Color = MediaContractAdapter.FromCodec(colorEncoding, metadata);
        Metadata = MediaContractAdapter.FromCodec(metadata);
        // An in-memory image has no decoder report, but its native layout is still its working layout.
        // Leaving this at Rgba8 would make a 16-bit image narrow as if it had 8 valid bits.
        NativeFormat = format switch
        {
            WorkingFormat.Rgba8 => PixelFormatDescriptor.Rgba8,
            WorkingFormat.Rgba16 => PixelFormatDescriptor.Rgba16,
            _ => PixelFormatDescriptor.Rgba32F,
        };
    }

    /// <summary>Pixel width.</summary>
    public int Width => Info.Width;

    /// <summary>Pixel height.</summary>
    public int Height => Info.Height;

    /// <summary>The layout every frame is stored in. For an image loaded as
    /// <see cref="ImageRepresentation.Native"/> this is the format its first pixel read converts into; the
    /// decoder's own layout is <see cref="NativeFormat"/>.</summary>
    public WorkingFormat Format { get; private set; }

    /// <summary>
    /// Frame 0's representation. Representation is per frame (<see cref="ImageFrame.Representation"/>), and a
    /// compiled plan is planned for one frame's descriptor, so this is the fact the plan sees.
    /// <para>
    /// A multi-frame source is refused at the entry when it asks for <see cref="ImageRepresentation.Native"/>
    /// (each frame would be codec-composed RGBA), so a sequence cannot mix representations today. Reading any
    /// frame's pixels turns that frame into a working one and records the conversion on
    /// <see cref="Conversion"/>.
    /// </para>
    /// </summary>
    public ImageRepresentation Representation =>
        _frames.Length > 0 ? _frames[0].Representation : ImageRepresentation.Working;

    /// <summary>Frame 0's decoder surface while that frame is native; null once it has been converted, and for
    /// an image created in memory. A caller that wants to keep the native bytes must copy them before reading
    /// <c>Pixels</c>.</summary>
    public PixelSurface? Surface => _frames.Length > 0 ? _frames[0].Surface : null;

    /// <summary>The source's storage layout as the decoder reported it: container width, valid bits and alpha
    /// semantics. Kept so a later conversion can tell "10 bits in 16" from "full 16 bits".</summary>
    public PixelFormatDescriptor NativeFormat { get; internal set; } = PixelFormatDescriptor.Rgba8;

    /// <summary>What importing this image gave up. Empty for an image created in memory. A native image that has
    /// not been read yet has given up nothing; the first pixel read fills this in with what its conversion cost.
    /// </summary>
    public ConversionReport Conversion
    {
        get => _conversion;
        internal set => _conversion = value;
    }

    private ConversionReport _conversion = ConversionReport.Empty;

    /// <summary>A frame converted itself: record the loss and restate the colour as what the working samples now
    /// are — an applied matrix is not a property of RGB pixels.</summary>
    private void OnFrameConverted(ConversionReport report)
    {
        _conversion = report;
        Color = new MediaColorInfo(
            Color.Signalling, Color.Primaries, Color.Transfer,
            MediaMatrixCoefficients.Identity, fullRange: true, MediaChromaLocation.Unspecified,
            Color.FloatSemantics, Color.Icc, Color.Hdr);
        // Same rule as `FromSurface`: the descriptor now describes the buffer that was produced. A 10-bit surface
        // converted into Rgba16 is full-range 16-bit data, and leaving 10 there would make a later 16-to-8
        // narrowing rescale by the wrong depth.
        NativeFormat = Format switch
        {
            WorkingFormat.Rgba8 => PixelFormatDescriptor.Rgba8,
            WorkingFormat.Rgba16 => PixelFormatDescriptor.Rgba16,
            _ => PixelFormatDescriptor.Rgba32F,
        };
    }

    /// <summary>Number of frames. One in this milestone; multi-frame arrives with the frame reader.</summary>
    public int FrameCount => _frames.Length;

    /// <summary>What the file said about itself: geometry, stored depth, orientation, frame count and density.
    /// None of these fields is a codec type.</summary>
    public ImageProperties Info { get; private set; }

    /// <summary>The codec's original header, kept verbatim for encoders that need its colour value.</summary>
    internal ImageInfo CodecInfo { get; private set; }

    /// <summary>What the samples mean: primaries, transfer, matrix, range, siting and ICC. Unknown and assumed
    /// are different values, so an unstated colour is never silently promoted to a fact.</summary>
    public MediaColorInfo Color { get; private set; }

    /// <summary>The Exif / XMP blocks the file carried. ICC lives on <see cref="Color"/> because it is colour
    /// semantics, not a metadata attachment.</summary>
    public MediaMetadata Metadata { get; private set; }

    /// <summary>The codec's original colour value, kept verbatim for encoders: <see cref="Color"/> cannot be
    /// mapped back to it, because the codec exposes no constructor for that type.</summary>
    internal ColorEncoding CodecColor { get; private set; }

    /// <summary>The codec's original metadata blocks, kept for encoders alongside the contract view.</summary>
    internal ImageMetadata CodecMetadata { get; private set; }

    /// <summary>One frame.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is outside the image.</exception>
    /// <exception cref="ObjectDisposedException">The image has been disposed.</exception>
    public ImageFrame this[int index]
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if ((uint)index >= (uint)_frames.Length)
                throw new ArgumentOutOfRangeException(nameof(index), index, $"Frame must be 0..{_frames.Length - 1}.");
            return _frames[index];
        }
    }

    /// <summary>The bytes of frame 0, for filling right after <see cref="Create"/>. Writing to an image someone
    /// else holds is the caller's problem; operators return new buffers instead.</summary>
    /// <exception cref="ObjectDisposedException">The image has been disposed.</exception>
    public Span<byte> WritablePixels => this[0].Pixels.View.Span;

    /// <summary>
    /// Creates a zero-filled image in <paramref name="format"/>, to fill through <see cref="WritablePixels"/>.
    /// This is the constructor the tests and tools use; decoded images come from <c>Load</c>.
    /// </summary>
    public static Image Create(int width, int height, WorkingFormat format, IPixelPool? pool = null)
    {
        var buffer = WorkingBuffer.Rent(width, height, format, pool, clear: true);
        var info = new ImageInfo(width, height, 4, MediaContractAdapter.ToCodecSampleFormat(format));
        return new Image([new ImageFrame(buffer, null)], info, format, ColorEncoding.AssumedSrgb, ImageMetadata.Empty);
    }

    /// <summary>
    /// Wraps an external surface as an image, converting it into the working format under an explicit loss
    /// policy. This is the entry for pixels that did not come from a file: a decoder frame, a camera buffer, a
    /// caller's own plane.
    /// <para>
    /// The descriptor's orientation and declared density travel into <see cref="Info"/>, so a later save writes
    /// the same tag instead of silently dropping it. The colour that survives is primaries, transfer, ICC and
    /// HDR: a YCbCr matrix and its range are consumed by the conversion, so the resulting RGB reports
    /// <see cref="MediaMatrixCoefficients.Identity"/> and full range — that is what the pixels now are, not an
    /// assumption about them.
    /// </para>
    /// <para>
    /// <see cref="NativeFormat"/> describes the buffer this method produced, not the surface it read. A 10-bit
    /// surface imported into Rgba16 is full-range 16-bit data, and reporting 10 there would make a later
    /// 16-to-8 narrowing rescale by the wrong depth.
    /// </para>
    /// </summary>
    /// <param name="surface">The surface to adopt. It stays the caller's; nothing is taken over or disposed.</param>
    /// <param name="options">Format, pool, loss policy and metadata; null uses the defaults.</param>
    /// <exception cref="ArgumentNullException"><paramref name="surface"/> is null.</exception>
    /// <exception cref="ObjectDisposedException">The surface has been disposed.</exception>
    /// <exception cref="NotSupportedException">The layout or working format has no conversion.</exception>
    /// <exception cref="ConversionNotAllowedException">The conversion would lose something the policy does not
    /// authorise.</exception>
    public static Image FromSurface(PixelSurface surface, SurfaceImportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (!surface.IsValid)
            throw new ObjectDisposedException(nameof(surface), "The surface has been disposed; its lease no longer covers the pixels.");
        options ??= SurfaceImportOptions.Default;

        if (options.Representation == ImageRepresentation.Native)
            return FromSurfaceNative(surface, options);

        var descriptor = surface.Descriptor;
        var buffer = ImageImporter.ToBuffer(surface, options.Format, options.Pool, options.Conversion, out var report);
        try
        {
            var properties = new ImageProperties(
                descriptor.Width, descriptor.Height, buffer.Format.BytesPerSample() * 8, 4,
                buffer.Format == WorkingFormat.Rgba16 ? SampleType.UInt16 : SampleType.UInt8,
                descriptor.Orientation, 1, ContainerFormat.Unknown, descriptor.Resolution);

            var image = new Image([new ImageFrame(buffer, null)], MediaContractAdapter.ToHeader(properties),
                buffer.Format, ColorEncoding.AssumedSrgb,
                MediaContractAdapter.ToCodec(options.Metadata ?? surface.Metadata))
            {
                NativeFormat = buffer.Format == WorkingFormat.Rgba16
                    ? PixelFormatDescriptor.Rgba16
                    : PixelFormatDescriptor.Rgba8,
                Conversion = report,
            };

            image.Color = new MediaColorInfo(
                descriptor.Color.Signalling,
                descriptor.Color.Primaries,
                descriptor.Color.Transfer,
                MediaMatrixCoefficients.Identity,
                fullRange: true,
                MediaChromaLocation.Unspecified,
                descriptor.Color.FloatSemantics,
                descriptor.Color.Icc,
                descriptor.Color.Hdr);
            return image;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Adopts a surface without converting it: the descriptor, plane offsets, strides and colour signalling
    /// survive, and <see cref="Format"/> names what the first pixel read will produce.
    /// </summary>
    private static Image FromSurfaceNative(PixelSurface surface, SurfaceImportOptions options)
    {
        var copy = ImageImporter.CopySurface(surface, options.Pool);
        try
        {
            var descriptor = copy.Descriptor;
            var properties = new ImageProperties(
                descriptor.Width, descriptor.Height, descriptor.PrimaryFormat.ContainerBits, 4,
                descriptor.PrimaryFormat.Sample, descriptor.Orientation, 1, ContainerFormat.Unknown,
                descriptor.Resolution);

            var image = new Image([new ImageFrame(copy, options.Format, options.Conversion, options.Pool, null)],
                MediaContractAdapter.ToHeader(properties), options.Format, ColorEncoding.AssumedSrgb,
                MediaContractAdapter.ToCodec(options.Metadata ?? surface.Metadata))
            {
                NativeFormat = descriptor.PrimaryFormat,
            };

            // The samples are still the surface's, so the surface's own colour statement is the truthful one.
            image.Color = descriptor.Color;
            return image;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes the first frame into a caller-owned packed surface, at the plane's own offset and row stride.
    /// <para>
    /// This is the outbound twin of <see cref="FromSurface"/>: the descriptor says the layout, and one
    /// conversion writes it. A narrow destination (10 or 12 valid bits in a 16-bit container) is written by
    /// mapping the full-range value into the bits the container carries, honouring
    /// <see cref="BitAlignment"/>; writing 16-bit working samples into fewer valid bits needs
    /// <see cref="ConversionPolicy.AllowBitDepthReduction"/>. Anything the row writer cannot express without
    /// inventing a rule — premultiplied alpha, padded pixels, a planar or YUV layout — is refused rather than
    /// approximated.
    /// </para>
    /// </summary>
    /// <param name="surface">The destination. Its lease must be writable and stay valid for the call.</param>
    /// <param name="policy">What losses the caller authorises. Narrowing Rgba16 to fewer valid bits needs
    /// <see cref="ConversionPolicy.AllowBitDepthReduction"/>.</param>
    /// <returns>What the conversion gave up, whether or not the policy allowed it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="surface"/> is null.</exception>
    /// <exception cref="ArgumentException">The surface is a different size, or its plane does not fit the lease.</exception>
    /// <exception cref="ObjectDisposedException">The image or the surface has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The lease is read-only.</exception>
    /// <exception cref="NotSupportedException">The layout has no integer row writer.</exception>
    /// <exception cref="ConversionNotAllowedException">The conversion would lose something the policy does not
    /// authorise.</exception>
    public ConversionReport CopyTo(PixelSurface surface, ConversionPolicy policy = ConversionPolicy.Strict) =>
        CopyTo(surface, frameIndex: 0, policy);

    /// <summary>Writes one frame of this image into <paramref name="surface"/>, converting depth and layout.</summary>
    /// <param name="surface">The destination. Its lease must be writable and stay valid for the call.</param>
    /// <param name="frameIndex">Which frame to write; 0 is the first.</param>
    /// <param name="policy">What losses the caller authorises.</param>
    /// <returns>What the conversion gave up, whether or not the policy allowed it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="frameIndex"/> is not a frame of this image.</exception>
    public ConversionReport CopyTo(PixelSurface surface, int frameIndex, ConversionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(surface);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if ((uint)frameIndex >= (uint)_frames.Length)
            throw new ArgumentOutOfRangeException(
                nameof(frameIndex), frameIndex, $"The image has {_frames.Length} frame(s).");
        if (!surface.IsValid)
            throw new ObjectDisposedException(nameof(surface),
                "The surface has been disposed; its lease no longer covers the pixels.");

        var descriptor = surface.Descriptor;
        if (descriptor.PrimaryFormat.Model == ColorModel.YCbCr)
            return CopyYuv(surface, descriptor, frameIndex, policy);

        if (descriptor.Layout != ImageLayout.Packed)
            throw new NotSupportedException(
                $"Only a packed surface with one colour plane can be written; this one is " +
                $"{descriptor.Layout} with {descriptor.Planes.Count} planes.");

        if (descriptor.Planes.Count != 1)
            throw new NotSupportedException(
                $"Only a packed surface with one colour plane can be written; this one is " +
                $"{descriptor.Layout} with {descriptor.Planes.Count} planes.");

        var plane = descriptor.Planes[0];
        var format = plane.Format;
        if (!PackedFormats.CanWrite(format))
            throw new NotSupportedException($"No integer row writer for {format}.");
        if (format.Alpha == AlphaSemantics.Premultiplied)
            throw new NotSupportedException(
                "A premultiplied destination is refused: the working core is straight alpha.");
        if (plane.PixelStride != format.BytesPerPixel)
            throw new NotSupportedException(
                $"A {plane.PixelStride}-byte pixel stride is not writable; components are stored tight.");
        if (descriptor.Width != Width || descriptor.Height != Height)
            throw new ArgumentException(
                $"The surface is {descriptor.Width}x{descriptor.Height} but the image is {Width}x{Height}.",
                nameof(surface));

        // The destination's precision is its valid bits, not its container width: 10-bit video in a 16-bit word
        // holds ten bits, so writing 16-bit working samples into it is a reduction. Writing 8-bit samples into a
        // wider destination is not a loss and needs no authorisation.
        ConversionLoss? loss = null;
        var sourceBits = Format == WorkingFormat.Rgba16 ? 16 : 8;
        if (sourceBits > format.ValidBits)
        {
            loss = new ConversionLoss(ConversionLossKind.BitDepth, sourceBits, format.ValidBits,
                $"{sourceBits}-bit working samples narrowed to {format.ValidBits} bits");
            if ((policy & ConversionPolicy.AllowBitDepthReduction) == 0)
                throw new ConversionNotAllowedException(loss.Value, policy);
        }

        var rowBytes = checked(Width * format.BytesPerPixel);
        var stride = plane.RowStride;
        var required = checked((long)stride * (Height - 1) + rowBytes);
        var bytes = surface.WritableBytes;
        if (plane.Offset < 0 || plane.Offset + required > bytes.Length)
            throw new ArgumentException(
                $"Plane {plane.Role} needs {required} B at offset {plane.Offset} but the lease covers " +
                $"{bytes.Length} B.", nameof(surface));

        if (!_frames[frameIndex].Pixels.TryCopyTo(bytes.Slice((int)plane.Offset, (int)required), stride, format))
            throw new ArgumentException("The destination could not hold a row of pixels.", nameof(surface));

        return loss is { } narrowed ? new ConversionReport([narrowed]) : ConversionReport.Empty;
    }

    /// <summary>
    /// Writes one frame as YCbCr into a planar or semi-planar surface, using the surface's own matrix, range,
    /// depth and strides. The inverse of the import path, so an export followed by an import returns the same
    /// picture up to one quantisation step.
    /// </summary>
    private ConversionReport CopyYuv(
        PixelSurface surface, ImageDescriptor descriptor, int frameIndex, ConversionPolicy policy)
    {
        if (descriptor.Width != Width || descriptor.Height != Height)
            throw new ArgumentException(
                $"The surface is {descriptor.Width}x{descriptor.Height} but the image is {Width}x{Height}.",
                nameof(surface));
        var componentBytes = descriptor.PrimaryFormat.BytesPerComponent;
        var bytes = surface.WritableBytes;
        var lumaPlane = descriptor.Planes[0];

        if (descriptor.Layout == ImageLayout.Packed)
        {
            // One plane holding 4-sample groups: Y Cb Y Cr (YUY2 / Y210) or Cb Y Cr Y (UYVY). Luma and both
            // chroma components address that one span, and the layout's component strides put them at the
            // positions the import reader looks for — so a packed export and a packed import are one rule.
            if (descriptor.Planes.Count != 1)
                throw new NotSupportedException(
                    $"A packed YCbCr surface has one plane; this one has {descriptor.Planes.Count}.");

            var packed = descriptor.PrimaryFormat;
            if (!PackedFormats.TryGetLayout(packed, out var group) || !group.IsYuv422)
                throw new NotSupportedException(
                    $"{packed.Order} is not a packed 4:2:2 group; a Gray order is a semi-planar chroma pair.");
            if (lumaPlane.PixelStride != packed.BytesPerPixel)
                throw new NotSupportedException(
                    $"{lumaPlane.Role} declares a {lumaPlane.PixelStride}-byte pixel group; a packed 4:2:2 group " +
                    $"is written at its tight {packed.BytesPerPixel}-byte size.");

            var rowSamples = lumaPlane.RowStride / componentBytes;
            if (rowSamples % 4 != 0)
                throw new NotSupportedException(
                    $"A packed 4:2:2 row is a whole number of 4-sample groups; this one is {rowSamples} samples.");

            var packedLayout = new YuvLayout(
                descriptor.Width, descriptor.Height, lumaPlane.Width, descriptor.Height,
                chromaSubsamplingX: 2, chromaSubsamplingY: 1, packed.ValidBits,
                descriptor.Color.Matrix, descriptor.Color.FullRange, descriptor.Color.Chroma,
                lumaRowStride: rowSamples,
                chromaRowStride: rowSamples / 4,
                chromaComponentStride: 4, group.Cb, group.Cr,
                 lumaComponentStride: 2, lumaOffset: group.Luma,
                 alignment: packed.Alignment, endianness: packed.Endianness,
                 containerBits: packed.ContainerBits);

            var packedSpan = bytes[(int)lumaPlane.Offset..];
            return YuvConversion.FromRgba(
                _frames[frameIndex].Pixels.View, packedLayout, packedSpan, packedSpan, packedSpan, policy);
        }

        var chromaPlane = descriptor.Planes[1];

        if (descriptor.Layout == ImageLayout.Planar)
        {
            if (descriptor.Planes.Count != 3)
                throw new NotSupportedException(
                    "A planar YCbCr destination with an alpha plane is not written: the working core has no " +
                    "YCbCr alpha, and inventing one would silently drop it.");

            foreach (var plane in descriptor.Planes)
            {
                if (plane.PixelStride != plane.Format.BytesPerComponent)
                    throw new NotSupportedException(
                        $"{plane.Role} declares a {plane.PixelStride}-byte pixel stride; a planar YCbCr plane is " +
                        $"written at its {plane.Format.BytesPerComponent}-byte sample size.");
            }

            var layout = new YuvLayout(
                descriptor.Width, descriptor.Height, chromaPlane.Width, chromaPlane.Height,
                chromaPlane.SubsamplingX, chromaPlane.SubsamplingY, descriptor.PrimaryFormat.ValidBits,
                descriptor.Color.Matrix, descriptor.Color.FullRange, descriptor.Color.Chroma,
                 lumaRowStride: lumaPlane.RowStride / componentBytes,
                 chromaRowStride: chromaPlane.RowStride / componentBytes,
                 chromaComponentStride: 1, cbOffset: 0, crOffset: 0,
                 lumaComponentStride: 1, lumaOffset: 0,
                 cbRowStride: chromaPlane.RowStride / componentBytes,
                 crRowStride: descriptor.Planes[2].RowStride / componentBytes,
                 alignment: descriptor.PrimaryFormat.Alignment,
                 endianness: descriptor.PrimaryFormat.Endianness,
                 containerBits: descriptor.PrimaryFormat.ContainerBits);

            return YuvConversion.FromRgba(
                _frames[frameIndex].Pixels.View, layout,
                bytes[(int)lumaPlane.Offset..],
                bytes[(int)chromaPlane.Offset..],
                bytes[(int)descriptor.Planes[2].Offset..],
                policy);
        }

        if (descriptor.Planes.Count != 2)
            throw new NotSupportedException(
                "A semi-planar YCbCr destination with an alpha plane is not written.");

        if (chromaPlane.PixelStride != 2 * componentBytes)
            throw new NotSupportedException(
                $"A chroma pair is {2 * componentBytes} bytes; this plane declares {chromaPlane.PixelStride}.");

        var cbFirst = chromaPlane.Format.Order == ComponentOrder.CbCr;
        var semiLayout = new YuvLayout(
            descriptor.Width, descriptor.Height, chromaPlane.Width, chromaPlane.Height,
            chromaPlane.SubsamplingX, chromaPlane.SubsamplingY, descriptor.PrimaryFormat.ValidBits,
            descriptor.Color.Matrix, descriptor.Color.FullRange, descriptor.Color.Chroma,
             lumaPlane.RowStride / componentBytes,
             chromaPlane.RowStride / (2 * componentBytes),
             2, cbFirst ? 0 : 1, cbFirst ? 1 : 0,
             lumaComponentStride: 1, lumaOffset: 0,
             alignment: descriptor.PrimaryFormat.Alignment,
             endianness: descriptor.PrimaryFormat.Endianness,
             containerBits: descriptor.PrimaryFormat.ContainerBits);

        // Both views address the same interleaved plane; the layout's offsets pick the component.
        var chromaSpan = bytes[(int)chromaPlane.Offset..];
        return YuvConversion.FromRgba(
            _frames[frameIndex].Pixels.View, semiLayout,
            bytes[(int)lumaPlane.Offset..], chromaSpan, chromaSpan, policy);
    }

    /// <summary>Copies every frame into new buffers the caller owns, keeping format, colour signalling and metadata.</summary>
    /// <exception cref="ObjectDisposedException">The image has been disposed.</exception>
    public Image Clone(IPixelPool? pool = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var frames = new ImageFrame[_frames.Length];
        try
        {
            for (var i = 0; i < _frames.Length; i++)
                frames[i] = _frames[i].CloneNative(pool);
        }
        catch
        {
            foreach (var frame in frames)
                frame?.Dispose();
            throw;
        }

        return new Image(frames, CodecInfo, Format, CodecColor, CodecMetadata).InheritContract(this);
    }


    /// <summary>Releases every frame's buffer. Afterwards the indexer and <see cref="WritablePixels"/> throw.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        foreach (var frame in _frames)
            frame.Dispose();
    }

    /// <summary>Turns an operator's output buffer into a new image with this image's metadata and colour signalling.</summary>
    /// <summary>
    /// Applies a chain to this image in place, returning it.
    /// </summary>
    /// <remarks>
    /// Same chain an <c>ImagePipeline</c> builds, but the result replaces this image's frames instead of
    /// coming back as a new image — for call sites that keep using the same variable. The old buffers go back to the pool once the
    /// new ones are in place, and a throw leaves the image untouched.
    /// </remarks>
    /// <param name="steps">Records the operations, e.g. <c>p =&gt; p.Resize(32, 24).Grayscale()</c>.</param>
    /// <param name="pool">Where the buffers are rented from; null uses <see cref="ArrayPixelPool.Shared"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="steps"/> is null.</exception>
    /// <exception cref="NotSupportedException">The image has more than one frame.</exception>
    /// <exception cref="ObjectDisposedException">The image has been disposed.</exception>
    public Image Mutate(Action<ImagePipeline> steps, IPixelPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_frames.Length > 1)
            throw new NotSupportedException(
                $"The image has {_frames.Length} frames and a chain edits one; select a frame with KeepFrames first.");

        var pipeline = new ImagePipeline(this, pool);
        steps(pipeline);

        // A chain that recorded nothing is a no-op, not a copy. Checking before ToImage rather than by identity
        // after it: ToImage now always returns an independent image, so identity no longer says anything.
        if (!pipeline.HasWork)
            return this;

        var replacement = pipeline.ToImage();

        try
        {
            Adopt(replacement);
        }
        finally
        {
            replacement.Dispose();
        }

        return this;
    }

    /// <summary>
    /// Takes over another image's frames and header, releasing the ones held here. The donor is left empty, so
    /// disposing it afterwards is harmless.
    /// </summary>
    private void Adopt(Image donor)
    {
        var previous = _frames;
        _frames = donor._frames;
        donor._frames = [];
        // The frames now report to this image, not to the donor they were built for.
        foreach (var frame in _frames)
            frame.Converted = OnFrameConverted;
        Info = donor.Info;
        CodecInfo = donor.CodecInfo;
        Format = donor.Format;
        CodecColor = donor.CodecColor;
        CodecMetadata = donor.CodecMetadata;
        Color = donor.Color;
        NativeFormat = donor.NativeFormat;
        _conversion = donor._conversion;

        foreach (var frame in previous)
            frame.Dispose();
    }

    internal Image ReplaceBuffer(WorkingBuffer buffer) => ReplaceBuffer(buffer, CodecMetadata, (ImageOrientation)(int)Info.Orientation);

    /// <summary>Same, with the metadata and orientation replaced — what a transcode or an auto-orient needs.</summary>
    internal Image ReplaceBuffer(WorkingBuffer buffer, ImageMetadata metadata, ImageOrientation orientation)
    {
        // The buffer's own format, not the source's: an operator that returns a different working format
        // (colour-space conversion returns floats) must not be relabelled as the input's.
        var info = new ImageInfo(buffer.Width, buffer.Height, 4, MediaContractAdapter.ToCodecSampleFormat(buffer.Format))
        {
            Format = CodecInfo.Format,
            // Same format keeps the decoder's reported depth (a 10-bit file stored as 16 stays 10); a
            // format-changing operator reports its own.
            BitDepth = buffer.Format == Format ? Info.BitDepth : buffer.Format.BytesPerSample() * 8,
            Orientation = orientation,
            FrameCount = 1,
            ColorEncoding = CodecColor,
            Resolution = CodecInfo.Resolution,
            HasThumbnail = CodecInfo.HasThumbnail,
        };
        return new Image([new ImageFrame(buffer, null)], info, buffer.Format, CodecColor, metadata)
            .InheritContract(this);
    }

    /// <summary>
    /// Re-binds the image's only frame to a surface this library produced — a crop of a native frame — without
    /// converting it. The surface's lease becomes the image's; the caller must not dispose it separately.
    /// <para>
    /// The image must hold exactly one frame: a plan is compiled from one descriptor, so a sequence has no
    /// single surface to replace. <see cref="RunSurfacePrefix"/> is the only caller, and every entry that reaches
    /// it refuses a sequence first.
    /// </para>
    /// </summary>
    internal Image ReplaceSurface(PixelSurface surface, IPixelPool? pool)
    {
        ArgumentNullException.ThrowIfNull(surface);
        var descriptor = surface.Descriptor;
        var properties = new ImageProperties(
            descriptor.Width, descriptor.Height, descriptor.PrimaryFormat.ContainerBits, 4,
            descriptor.PrimaryFormat.Sample, descriptor.Orientation, 1, ContainerFormat.Unknown,
            descriptor.Resolution);

        return new Image([_frames[0].Rebind(surface, pool)], MediaContractAdapter.ToHeader(properties),
            Format, CodecColor, CodecMetadata)
        {
            // The samples are still the surface's, so the surface's colour statement is the truthful one.
            Color = descriptor.Color,
        }.InheritContract(this);
    }

    /// <summary>
    /// Runs the plan's native-surface prefix on this image's surface, in order, and returns the image that carries
    /// the result. The receiver is not disposed; an intermediate this produces is. An empty prefix returns the
    /// receiver unchanged, so a working source costs one call and no allocation.
    /// <para>
    /// The prefix was planned against one descriptor, so it describes one frame. Every entry that calls this
    /// refuses a sequence first (<see cref="ImagePipeline"/> does it before it compiles), which is why the check
    /// is not repeated here.
    /// </para>
    /// </summary>
    private Image RunSurfacePrefix(CompiledExecutionPlan plan, IPixelPool? pool, CancellationToken cancellation = default)
    {
        var current = this;
        // The caller holds a single lease covering the surface prefix, import and working sections.
        try
        {
            foreach (var step in plan.Surface.Steps)
            {
                cancellation.ThrowIfCancellationRequested();
                var surface = SurfaceGeometry.Apply(current.Surface!, step.Step, pool);
                Image next;
                try { next = current.ReplaceSurface(surface, pool); }
                catch { surface.Dispose(); throw; }
                if (!ReferenceEquals(current, this))
                    current.Dispose();
                current = next;
            }

            return current;
        }
        catch
        {
            if (!ReferenceEquals(current, this)) current.Dispose();
            throw;
        }
    }

    /// <summary>Returns an 8-bit image rescaled from a wider container. A new buffer is required: the old one
    /// has a 16-bit stride, and relabelling it as 8-bit would make the encoder read the rows with the wrong
    /// pixel size. Only frame 0 is narrowed; the export path already refuses multi-frame images.</summary>
    internal Image NarrowTo8(int validBits)
    {
        if (Format != WorkingFormat.Rgba16)
            throw new InvalidOperationException("Only a 16-bit image narrows to 8 bits.");
        if (validBits is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(validBits));

        var narrow = WorkingBuffer.Rent(Width, Height, WorkingFormat.Rgba8);
        try
        {
            var source = this[0].Pixels.View;
            for (var y = 0; y < Height; y++)
            {
                var wideRow = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(source.Row(y));
                ImageImporter.RescaleNarrow(wideRow, narrow.View.Row(y), validBits);
            }

            var info = new ImageInfo(Width, Height, 4, MediaContractAdapter.ToCodecSampleFormat(WorkingFormat.Rgba8))
            {
                Format = CodecInfo.Format,
                BitDepth = 8,
                Orientation = CodecInfo.Orientation,
                FrameCount = CodecInfo.FrameCount,
                ColorEncoding = CodecColor,
                Resolution = CodecInfo.Resolution,
                HasThumbnail = CodecInfo.HasThumbnail,
            };
            var result = new Image([new ImageFrame(narrow, null)], info, WorkingFormat.Rgba8,
                CodecColor, CodecMetadata);
            result.NativeFormat = NativeFormat;
            result.Conversion = Conversion;
            return result;
        }
        catch
        {
            narrow.Dispose();
            throw;
        }
    }

    /// <summary>Copies the source-format description and the import loss report onto a derived image. Operators
    /// produce new images; information about where the pixels came from must not vanish with the old one.</summary>
    private Image InheritContract(Image donor)
    {
        NativeFormat = donor.NativeFormat;
        Conversion = donor.Conversion;
        Color = donor.Color;
        return this;
    }
}
