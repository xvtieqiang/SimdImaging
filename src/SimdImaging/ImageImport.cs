using System.Runtime.InteropServices;
using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;
using SimdImaging.Internal;
using SimdImaging.Processing.Color;

namespace SimdImaging;

/// <summary>
/// One decoded rendition, described in the contract's own vocabulary.
/// <para>
/// The codec hands over an interleaved raster through a <c>ReadOnlySpan</c>, so it cannot be wrapped as a
/// <see cref="PixelSurface"/> without copying. What can be done without a copy is to describe it and to convert
/// it once, through <see cref="DecodedConverter"/>. This type is that description; it borrows the codec object
/// and does not dispose it, so the caller's <c>using</c> around the decoded image still owns its lifetime.
/// </para>
/// </summary>
public sealed class ImportedImage
{
    private readonly IDecodedImage _decoded;

    internal ImportedImage(IDecodedImage decoded, ImageDescriptor descriptor, MediaMetadata metadata)
    {
        _decoded = decoded;
        Descriptor = descriptor;
        Metadata = metadata;
    }

    /// <summary>What the decoded data is: a packed raster in the codec's interleaved layout.</summary>
    public ImageDescriptor Descriptor { get; }

    /// <summary>EXIF and XMP as the source carried them. An ICC profile travels on the colour info.</summary>
    public MediaMetadata Metadata { get; }

    /// <summary>Rents a working buffer and converts the decoded raster into it.</summary>
    /// <param name="format">The working format to produce.</param>
    /// <param name="pool">The pool to rent from; null uses the shared pool.</param>
    /// <exception cref="NotSupportedException">Integer output was asked for but the samples are float.</exception>
    public WorkingBuffer ToBuffer(WorkingFormat format, IPixelPool? pool = null) =>
        ImageImporter.ToBuffer(_decoded, format, pool);
}

/// <summary>
/// The import boundary: everything that turns external pixels into something this library can process goes
/// through here, so the layout rules and the conversion have one home instead of one per entry point.
/// <para>
/// This adapter is the one place allowed to know a codec. The types it produces — <see cref="ImageDescriptor"/>,
/// <see cref="MediaMetadata"/>, <see cref="PixelSurface"/> — are codec-free, so an adapter for a different codec
/// maps into the same contract instead of forcing the processing core to learn a second vocabulary.
/// </para>
/// </summary>
public static class ImageImporter
{
    /// <summary>Describes a decoded raster. The result borrows the decoded image; it must stay alive while the
    /// description is used to convert.</summary>
    /// <param name="decoded">The decoded raster.</param>
    /// <exception cref="ArgumentNullException"><paramref name="decoded"/> is null.</exception>
    public static ImportedImage Import(IDecodedImage decoded)
    {
        ArgumentNullException.ThrowIfNull(decoded);
        var metadata = new MediaMetadata(decoded.Metadata.Exif, decoded.Metadata.Xmp);
        return new ImportedImage(decoded, Describe(decoded), metadata);
    }

    /// <summary>Describes a decoded raster without taking ownership of it.</summary>
    /// <param name="decoded">The decoded raster.</param>
    /// <exception cref="ArgumentNullException"><paramref name="decoded"/> is null.</exception>
    /// <exception cref="InvalidDataException">The raster's channel count or sample format is not one this
    /// contract reads, or the data is shorter than the layout requires.</exception>
    public static ImageDescriptor Describe(IDecodedImage decoded)
    {
        ArgumentNullException.ThrowIfNull(decoded);

        var (order, alpha, model) = decoded.Channels switch
        {
            1 => (ComponentOrder.Gray, AlphaSemantics.None, ColorModel.Gray),
            2 => (ComponentOrder.GrayAlpha, AlphaSemantics.Straight, ColorModel.Gray),
            3 => (ComponentOrder.Rgb, AlphaSemantics.None, ColorModel.Rgb),
            4 => (ComponentOrder.Rgba, AlphaSemantics.Straight, ColorModel.Rgb),
            var channels => throw new InvalidDataException(
                $"A decoded raster has 1 to 4 channels; the decoder reported {channels}."),
        };

        var (sample, containerBits) = decoded.SampleFormat switch
        {
            SampleFormat.UInt8 => (SampleType.UInt8, 8),
            SampleFormat.UInt16 => (SampleType.UInt16, 16),
            SampleFormat.Float32 => (SampleType.Float32, 32),
            var other => throw new InvalidDataException($"Unsupported sample format {other}."),
        };

        // A decoder may report a depth narrower than its container (10-bit video in 16-bit words). Both are
        // kept, so a later conversion can tell "full 16 bits" from "10 bits in 16" instead of assuming.
        var reported = decoded.BitDepth;
        var validBits = reported > 0 && reported <= containerBits ? reported : containerBits;
        var format = new PixelFormatDescriptor(model, order, sample, containerBits, validBits, alpha: alpha);

        var plane = new PlaneDescriptor(PlaneRole.Color, format, decoded.Width, decoded.Height);
        var descriptor = new ImageDescriptor(decoded.Width, decoded.Height, ImageLayout.Packed, format, [plane],
            MediaColorInfo.Unknown);

        var required = plane.RequiredLength;
        if (decoded.Pixels.Length < required)
            throw new InvalidDataException(
                $"The decoder reported {decoded.Width}x{decoded.Height} at {decoded.Channels} channels, " +
                $"which needs {required} B, but produced {decoded.Pixels.Length} B.");

        return descriptor;
    }

    /// <summary>Rents a working buffer and converts a decoded raster into it. This is the one conversion path
    /// every decode entry shares.</summary>
    /// <param name="decoded">The decoded raster.</param>
    /// <param name="format">The working format to produce.</param>
    /// <param name="pool">The pool to rent from; null uses the shared pool.</param>
    /// <exception cref="ArgumentNullException"><paramref name="decoded"/> is null.</exception>
    /// <exception cref="NotSupportedException">Integer output was asked for but the samples are float.</exception>
    public static WorkingBuffer ToBuffer(IDecodedImage decoded, WorkingFormat format, IPixelPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(decoded);
        var buffer = WorkingBuffer.Rent(decoded.Width, decoded.Height, format, pool);
        try
        {
            DecodedConverter.Copy(decoded, buffer.View);
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decodes a planar YCbCr image into a surface, without converting it to RGB.
    /// <para>
    /// The codec writes the three planes as 16-bit samples whatever the depth is, so the surface describes
    /// them as 16-bit containers with the reported number of valid bits. The colour info carries the matrix,
    /// range and siting the decoder stated — those are exactly what the conversion needs and exactly what is
    /// lost when a decoder is asked for RGBA instead.
    /// </para>
    /// </summary>
    /// <param name="encoded">The whole encoded file. Planar decoding takes the bytes, not a stream.</param>
    /// <param name="pool">The pool to rent the plane buffer from; null uses the shared pool.</param>
    /// <param name="surface">The decoded surface, when the codec offers a planar path for this format.</param>
    /// <returns>False when this format has no planar decoder; the caller should fall back to
    /// <see cref="ToBuffer(IDecodedImage, WorkingFormat, IPixelPool?)"/>.</returns>
    /// <exception cref="InvalidDataException">The layout was read but the planes could not be decoded.</exception>
    public static bool TryImportPlanar(ReadOnlySpan<byte> encoded, IPixelPool? pool, out PixelSurface? surface)
    {
        surface = null;
        if (!ImageCodecs.TryReadPlanarInfo(encoded, out var info))
            return false;

        var lumaSamples = info.LumaLength;
        var chromaSamples = info.ChromaLength;
        var totalBytes = checked((lumaSamples + 2L * chromaSamples) * 2);
        if (totalBytes > int.MaxValue)
            throw new InvalidDataException($"A planar surface of {totalBytes} B does not fit one buffer.");

        var lease = PixelLease.Own((pool ?? ArrayPixelPool.Shared).Rent((int)totalBytes));
        try
        {
            var samples = MemoryMarshal.Cast<byte, ushort>(lease.WritableMemory.Span);
            var luma = samples[..lumaSamples];
            var cb = samples.Slice(lumaSamples, chromaSamples);
            var cr = samples.Slice(lumaSamples + chromaSamples, chromaSamples);

            if (!ImageCodecs.TryDecodePlanes(encoded, luma, cb, cr, CancellationToken.None))
                throw new InvalidDataException("The planar layout was read but the planes could not be decoded.");

            var validBits = Math.Clamp(info.BitDepth, 1, 16);
            var format = new PixelFormatDescriptor(
                ColorModel.YCbCr, ComponentOrder.Gray, SampleType.UInt16, 16, validBits);

            var lumaBytes = (long)lumaSamples * 2;
            var chromaBytes = (long)chromaSamples * 2;
            var sx = info.ChromaSubsamplingX;
            var sy = info.ChromaSubsamplingY;

            var descriptor = new ImageDescriptor(
                info.Width, info.Height, ImageLayout.Planar, format,
                [
                    new PlaneDescriptor(PlaneRole.Luma, format, info.Width, info.Height),
                    new PlaneDescriptor(PlaneRole.ChromaCb, format, info.ChromaWidth, info.ChromaHeight,
                        offset: lumaBytes, subsamplingX: sx, subsamplingY: sy),
                    new PlaneDescriptor(PlaneRole.ChromaCr, format, info.ChromaWidth, info.ChromaHeight,
                        offset: lumaBytes + chromaBytes, subsamplingX: sx, subsamplingY: sy),
                ],
                new MediaColorInfo(
                    ColorSignalling.Signalled,
                    MediaColorPrimaries.Unspecified,
                    SampleTransferCurve.Srgb,
                    MapMatrix(info.Matrix),
                    info.FullRange,
                    MapChromaLocation(info.ChromaLocation)));

            surface = PixelSurface.Create(descriptor, lease);
            return true;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>Converts a planar YCbCr surface into a working buffer.</summary>
    /// <param name="surface">The surface to convert.</param>
    /// <param name="format">The working format to produce: <see cref="WorkingFormat.Rgba8"/> or
    /// <see cref="WorkingFormat.Rgba16"/>.</param>
    /// <param name="pool">The pool to rent from; null uses the shared pool.</param>
    /// <param name="policy">What the caller authorised losing.</param>
    /// <param name="report">What the conversion gave up.</param>
    /// <exception cref="ArgumentNullException"><paramref name="surface"/> is null.</exception>
    /// <exception cref="NotSupportedException">The surface is not planar YCbCr, or its matrix is not implemented.</exception>
    /// <exception cref="ConversionNotAllowedException">The conversion would lose something the policy does not
    /// authorise.</exception>
    public static WorkingBuffer ToBuffer(
        PixelSurface surface, WorkingFormat format, IPixelPool? pool, ConversionPolicy policy,
        out ConversionReport report)
    {
        ArgumentNullException.ThrowIfNull(surface);
        var descriptor = surface.Descriptor;
        if (descriptor.Layout != ImageLayout.Planar || descriptor.PrimaryFormat.Model != ColorModel.YCbCr)
            throw new NotSupportedException(
                "Only planar YCbCr surfaces convert here; a packed surface arrives through IDecodedImage.");

        var luma = MemoryMarshal.Cast<byte, ushort>(surface.Planes[0].Span);
        var cb = MemoryMarshal.Cast<byte, ushort>(surface.Planes[1].Span);
        var cr = MemoryMarshal.Cast<byte, ushort>(surface.Planes[2].Span);
        var chroma = descriptor.Planes[1];

        var layout = new YuvLayout(
            descriptor.Width, descriptor.Height, chroma.Width, chroma.Height,
            chroma.SubsamplingX, chroma.SubsamplingY, descriptor.PrimaryFormat.ValidBits,
            descriptor.Color.Matrix, descriptor.Color.FullRange, descriptor.Color.Chroma);

        var buffer = WorkingBuffer.Rent(descriptor.Width, descriptor.Height, format, pool);
        try
        {
            report = YuvConversion.ToRgba(luma, cb, cr, layout, buffer.View, policy);
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    private static MediaMatrixCoefficients MapMatrix(MatrixCoefficients matrix) => matrix switch
    {
        MatrixCoefficients.Identity => MediaMatrixCoefficients.Identity,
        MatrixCoefficients.BT709 => MediaMatrixCoefficients.Bt709,
        MatrixCoefficients.Fcc => MediaMatrixCoefficients.Fcc,
        MatrixCoefficients.BT470BG => MediaMatrixCoefficients.Bt470BG,
        MatrixCoefficients.SMPTE170M => MediaMatrixCoefficients.Smpte170M,
        MatrixCoefficients.SMPTE240M => MediaMatrixCoefficients.Smpte240M,
        MatrixCoefficients.YCgCo => MediaMatrixCoefficients.YCgCo,
        MatrixCoefficients.BT2020NCL => MediaMatrixCoefficients.Bt2020Ncl,
        MatrixCoefficients.BT2020CL => MediaMatrixCoefficients.Bt2020Cl,
        MatrixCoefficients.SMPTE2085 => MediaMatrixCoefficients.Smpte2085,
        MatrixCoefficients.Ictcp => MediaMatrixCoefficients.Ictcp,
        _ => MediaMatrixCoefficients.Unspecified,
    };

    private static MediaChromaLocation MapChromaLocation(ChromaLocation location) => location switch
    {
        ChromaLocation.Left => MediaChromaLocation.Left,
        ChromaLocation.Center => MediaChromaLocation.Center,
        ChromaLocation.TopLeft => MediaChromaLocation.TopLeft,
        ChromaLocation.Top => MediaChromaLocation.Top,
        ChromaLocation.BottomLeft => MediaChromaLocation.BottomLeft,
        ChromaLocation.Bottom => MediaChromaLocation.Bottom,
        _ => MediaChromaLocation.Unspecified,
    };
}
