using System.Buffers;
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
    /// <param name="source">The decoded raster.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    public static ImportedImage Import(DecodedImage source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var decoded = source.CodecValue;
        var metadata = new MediaMetadata(decoded.Metadata.Exif, decoded.Metadata.Xmp);
        return new ImportedImage(decoded, Describe(decoded), metadata);
    }

    /// <summary>Describes a decoded raster without taking ownership of it.</summary>
    /// <param name="source">The decoded raster.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="InvalidDataException">The raster's channel count or sample format is not one this
    /// contract reads, or the data is shorter than the layout requires.</exception>
    public static ImageDescriptor Describe(DecodedImage source) =>
        Describe(source, MediaColorInfo.Unknown);

    internal static ImageDescriptor Describe(DecodedImage source, MediaColorInfo color)
    {
        ArgumentNullException.ThrowIfNull(source);
        var decoded = source.CodecValue;

        var (order, alpha, model) = decoded.Channels switch
        {
            1 => (ComponentOrder.Gray, AlphaSemantics.None, ColorModel.Gray),
            2 => (ComponentOrder.GrayAlpha, AlphaSemantics.Straight, ColorModel.Gray),
            3 => (ComponentOrder.Rgb, AlphaSemantics.None, ColorModel.Rgb),
            4 => (ComponentOrder.Rgba, AlphaSemantics.Straight, ColorModel.Rgb),
            var channels => throw new InvalidDataException(
                $"A decoded raster has 1 to 4 channels; the decoder reported {channels}."),
        };

        var format = NativeFormatOf(decoded);

        var plane = new PlaneDescriptor(PlaneRole.Color, format, decoded.Width, decoded.Height);
        var descriptor = new ImageDescriptor(decoded.Width, decoded.Height, ImageLayout.Packed, format, [plane],
            color);

        var required = plane.RequiredLength;
        if (decoded.Pixels.Length < required)
            throw new InvalidDataException(
                $"The decoder reported {decoded.Width}x{decoded.Height} at {decoded.Channels} channels, " +
                $"which needs {required} B, but produced {decoded.Pixels.Length} B.");

        return descriptor;
    }

    /// <summary>Copies a surface byte for byte, keeping its descriptor, strides and metadata. Used where the
    /// pixels must outlive the lease they arrived on and must not be converted to do so.</summary>
    internal static PixelSurface CopySurface(PixelSurface source, IPixelPool? pool)
    {
        ArgumentNullException.ThrowIfNull(source);
        var lease = PixelLease.Own((pool ?? ArrayPixelPool.Shared).Rent(checked((int)source.Length)));
        try
        {
            source.Bytes.CopyTo(lease.WritableMemory.Span);
            return PixelSurface.Create(source.Descriptor, lease, source.Metadata);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    /// <summary>The source's storage format: container width plus the number of valid bits the decoder reported.
    /// Kept separate from the working format so "10 bits in 16" is never mistaken for "full 16 bits".</summary>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="InvalidDataException">The channel count or sample format is not one this contract reads.</exception>
    public static PixelFormatDescriptor NativeFormatOf(DecodedImage source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var decoded = source.CodecValue;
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
        var reported = decoded.BitDepth;
        var validBits = reported > 0 && reported <= containerBits ? reported : containerBits;
        return new PixelFormatDescriptor(model, order, sample, containerBits, validBits, alpha: alpha);
    }

    /// <summary>Rents a working buffer and converts a decoded raster into it. This is the one conversion path
    /// every decode entry shares.</summary>
    /// <param name="source">The decoded raster.</param>
    /// <param name="format">The working format to produce.</param>
    /// <param name="pool">The pool to rent from; null uses the shared pool.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
    /// <exception cref="NotSupportedException">Integer output was asked for but the samples are float.</exception>
    public static WorkingBuffer ToBuffer(DecodedImage source, WorkingFormat format, IPixelPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var decoded = source.CodecValue;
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

    /// <summary>Rents a working buffer, converting to it under an explicit loss policy.</summary>
    /// <param name="source">The decoded raster.</param>
    /// <param name="format">The working format to produce.</param>
    /// <param name="pool">The pool to rent from; null uses the shared pool.</param>
    /// <param name="policy">What the caller authorised losing.</param>
    /// <param name="report">What the conversion actually gave up.</param>
    /// <exception cref="ConversionNotAllowedException">The source has more valid bits than the destination can
    /// hold and the policy did not authorise narrowing.</exception>
    /// <exception cref="NotSupportedException">Integer output was asked for but the samples are float.</exception>
    public static WorkingBuffer ToBuffer(
        DecodedImage source, WorkingFormat format, IPixelPool? pool, ConversionPolicy policy,
        out ConversionReport report)
    {
        ArgumentNullException.ThrowIfNull(source);
        var decoded = source.CodecValue;

        var containerBits = decoded.SampleFormat switch
        {
            SampleFormat.UInt8 => 8,
            SampleFormat.UInt16 => 16,
            SampleFormat.Float32 => 32,
            _ => throw new NotSupportedException($"Unsupported sample format {decoded.SampleFormat}."),
        };
        var validBits = decoded.BitDepth > 0 && decoded.BitDepth <= containerBits
            ? decoded.BitDepth
            : containerBits;

        if (format == WorkingFormat.Rgba8 && validBits > 8)
        {
            var loss = new ConversionLoss(ConversionLossKind.BitDepth, validBits, 8,
                $"{validBits}-bit samples narrowed to 8 bits");
            if ((policy & ConversionPolicy.AllowBitDepthReduction) == 0)
                throw new ConversionNotAllowedException(loss, policy);

            return NarrowTo8(decoded, pool, loss, out report);
        }

        report = ConversionReport.Empty;
        return ToBuffer(decoded, format, pool);
    }

    // PixelConverter's 16->8 path takes the high byte. For a 10-bit source held in 16-bit words that maps
    // 0..1023 to 0..3 — a nearly black image, not a narrowing. Going through Rgba16 and rescaling by the
    // source's real valid bits makes the authorised loss behave like a loss instead of a corruption.
    private static WorkingBuffer NarrowTo8(
        IDecodedImage decoded, IPixelPool? pool, ConversionLoss loss, out ConversionReport report)
    {
        var wide = WorkingBuffer.Rent(decoded.Width, decoded.Height, WorkingFormat.Rgba16, pool);
        try
        {
            DecodedConverter.Copy(decoded, wide.View);
            var narrow = WorkingBuffer.Rent(decoded.Width, decoded.Height, WorkingFormat.Rgba8, pool);
            try
            {
                RescaleNarrow(MemoryMarshal.Cast<byte, ushort>(wide.View.Span), narrow.View.Span, loss.From);

                report = new ConversionReport([loss]);
                return narrow;
            }
            catch
            {
                narrow.Dispose();
                throw;
            }
        }
        finally
        {
            wide.Dispose();
        }
    }

    /// <summary>Rescales samples that occupy only <paramref name="validBits"/> of a ushort into full-width bytes.
    /// Rounding is to nearest, with the half-sum added once, so the endpoints are exact.</summary>
    internal static void RescaleNarrow(ReadOnlySpan<ushort> source, Span<byte> destination, int validBits)
    {
        if (validBits is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(validBits), validBits, "Valid bits must be 1..16.");
        if (destination.Length < source.Length)
            throw new ArgumentException("The destination is shorter than the source.", nameof(destination));

        var maxIn = (1 << validBits) - 1;
        for (var i = 0; i < source.Length; i++)
            destination[i] = (byte)Math.Clamp((source[i] * 255 + maxIn / 2) / maxIn, 0, 255);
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
    /// <returns>False when this format has no planar decoder, or the image carries an alpha channel the three
    /// planes cannot hold; the caller should fall back to
    /// <see cref="ToBuffer(DecodedImage, WorkingFormat, IPixelPool?)"/>.</returns>
    /// <exception cref="InvalidDataException">The layout was read but the planes could not be decoded.</exception>
    public static bool TryImportPlanar(ReadOnlySpan<byte> encoded, IPixelPool? pool, out PixelSurface? surface)
    {
        surface = null;

        // The planar contract is Y, Cb and Cr. An image with an alpha channel has a fourth sample this path
        // cannot carry, and a three-plane surface would make a transparent frame opaque without saying so —
        // the caller must fall back to the RGBA decode instead.
        if (ImageCodecs.TryReadInfo(encoded, out var header) && (header.Channels is 2 or 4))
            return false;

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

    /// <summary>Converts a native surface into a working buffer: planar YCbCr through the matrix and range it
    /// declares, or a packed integer raster through the same row mapping <see cref="WorkingBuffer.TryCopyTo"/>
    /// writes.</summary>
    /// <param name="surface">The surface to convert.</param>
    /// <param name="format">The working format to produce: <see cref="WorkingFormat.Rgba8"/> or
    /// <see cref="WorkingFormat.Rgba16"/>.</param>
    /// <param name="pool">The pool to rent from; null uses the shared pool.</param>
    /// <param name="policy">What the caller authorised losing.</param>
    /// <param name="report">What the conversion gave up.</param>
    /// <exception cref="ArgumentNullException"><paramref name="surface"/> is null.</exception>
    /// <exception cref="NotSupportedException">The layout is not one this boundary reads, or a planar surface's
    /// matrix is not implemented.</exception>
    /// <exception cref="ConversionNotAllowedException">The conversion would lose something the policy does not
    /// authorise.</exception>
    public static WorkingBuffer ToBuffer(
        PixelSurface surface, WorkingFormat format, IPixelPool? pool, ConversionPolicy policy,
        out ConversionReport report)
    {
        ArgumentNullException.ThrowIfNull(surface);
        var descriptor = surface.Descriptor;

        if (descriptor.Layout == ImageLayout.SemiPlanar && descriptor.PrimaryFormat.Model == ColorModel.YCbCr)
            return ConvertSemiPlanarYuv(surface, descriptor, format, pool, policy, out report);

        if (descriptor.Layout == ImageLayout.Planar && descriptor.PrimaryFormat.Model == ColorModel.YCbCr)
            return ConvertPlanarYuv(surface, descriptor, format, pool, policy, out report);

        if (descriptor.Layout == ImageLayout.Packed && descriptor.PrimaryFormat.Model == ColorModel.YCbCr)
            return ConvertPackedYuv(surface, descriptor, format, pool, policy, out report);

        if (descriptor.Layout != ImageLayout.Packed)
            throw new NotSupportedException(
                $"A {descriptor.Layout} {descriptor.PrimaryFormat.Model} surface has no conversion here.");

        return ConvertPacked(surface, descriptor, format, pool, policy, out report);
    }

    private static WorkingBuffer ConvertPacked(
        PixelSurface surface, ImageDescriptor descriptor, WorkingFormat format, IPixelPool? pool,
        ConversionPolicy policy, out ConversionReport report)
    {
        NativeSurfaceImport.EnsureSupported(descriptor);

        var destBits = format switch
        {
            WorkingFormat.Rgba8 => 8,
            WorkingFormat.Rgba16 => 16,
            _ => throw new NotSupportedException(
                $"A packed surface imports to Rgba8 or Rgba16, not {format}."),
        };

        var sourceBits = descriptor.PrimaryFormat.ValidBits;
        ConversionLoss? loss = null;
        if (sourceBits > destBits)
        {
            loss = new ConversionLoss(ConversionLossKind.BitDepth, sourceBits, destBits,
                $"{sourceBits}-bit samples narrowed to {destBits} bits");
            if ((policy & ConversionPolicy.AllowBitDepthReduction) == 0)
                throw new ConversionNotAllowedException(loss.Value, policy);
        }

        var buffer = WorkingBuffer.Rent(descriptor.Width, descriptor.Height, format, pool);
        try
        {
            NativeSurfaceImport.Copy(surface, buffer.View);
            report = loss is { } narrowed ? new ConversionReport([narrowed]) : ConversionReport.Empty;
            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>Converts NV12 / NV21 / P010: luma in one plane, Cb and Cr alternating in a second one. The
    /// interleaved plane stays where it is for a 16-bit surface; an 8-bit one is widened into pooled scratch
    /// because the conversion indexes 16-bit samples.</summary>
    private static WorkingBuffer ConvertSemiPlanarYuv(
        PixelSurface surface, ImageDescriptor descriptor, WorkingFormat format, IPixelPool? pool,
        ConversionPolicy policy, out ConversionReport report)
    {
        if (descriptor.Planes.Count != 2)
            throw new NotSupportedException(
                "A semi-planar surface with an alpha plane is not converted: dropping it silently would " +
                "turn a transparent frame opaque.");

        var lumaPlane = descriptor.Planes[0];
        var chromaPlane = descriptor.Planes[1];
        var componentBytes = descriptor.PrimaryFormat.BytesPerComponent;
        if (chromaPlane.Format.BytesPerComponent != componentBytes)
            throw new NotSupportedException("Luma and chroma must use the same sample width.");
        if (chromaPlane.PixelStride != 2 * componentBytes)
            throw new NotSupportedException(
                $"A chroma pair is {2 * componentBytes} bytes; this plane declares {chromaPlane.PixelStride}.");

        var cbFirst = chromaPlane.Format.Order == ComponentOrder.CbCr;
        IMemoryOwner<byte>? scratch = null;
        try
        {
            ReadOnlySpan<ushort> y, chroma;
            int lumaStride, chromaPairStride;
            if (componentBytes == 2)
            {
                if ((lumaPlane.RowStride & 1) != 0 || (chromaPlane.RowStride & 3) != 0)
                    throw new NotSupportedException(
                        "A 16-bit semi-planar surface needs even luma and four-byte-aligned chroma strides.");
                var samples = MemoryMarshal.Cast<byte, ushort>(surface.Bytes);
                y = samples[(int)(lumaPlane.Offset / 2)..];
                chroma = samples[(int)(chromaPlane.Offset / 2)..];
                lumaStride = lumaPlane.RowStride / 2;
                chromaPairStride = chromaPlane.RowStride / 4;
            }
            else if (componentBytes == 1)
            {
                var lumaSamples = checked(lumaPlane.RowStride * lumaPlane.Height);
                var chromaSamples = checked(chromaPlane.RowStride * chromaPlane.Height);
                if ((chromaPlane.RowStride & 1) != 0)
                    throw new NotSupportedException("An interleaved 8-bit chroma row needs an even byte stride.");

                scratch = (pool ?? ArrayPixelPool.Shared).Rent(checked((lumaSamples + chromaSamples) * 2));
                var all = MemoryMarshal.Cast<byte, ushort>(
                    scratch.Memory.Span[..checked((lumaSamples + chromaSamples) * 2)]);
                Widen(surface.Bytes, lumaPlane, all[..lumaSamples]);
                Widen(surface.Bytes, chromaPlane, all.Slice(lumaSamples, chromaSamples));
                y = all[..lumaSamples];
                chroma = all.Slice(lumaSamples, chromaSamples);
                lumaStride = lumaPlane.RowStride;
                chromaPairStride = chromaPlane.RowStride / 2;
            }
            else
            {
                throw new NotSupportedException($"{descriptor.PrimaryFormat} has no semi-planar conversion.");
            }

            var layout = new YuvLayout(
                descriptor.Width, descriptor.Height, chromaPlane.Width, chromaPlane.Height,
                chromaPlane.SubsamplingX, chromaPlane.SubsamplingY, descriptor.PrimaryFormat.ValidBits,
                descriptor.Color.Matrix, descriptor.Color.FullRange, descriptor.Color.Chroma,
                lumaStride, chromaPairStride, 2, cbFirst ? 0 : 1, cbFirst ? 1 : 0,
                lumaComponentStride: 1, lumaOffset: 0,
                alignment: descriptor.PrimaryFormat.Alignment,
                endianness: descriptor.PrimaryFormat.Endianness,
                containerBits: descriptor.PrimaryFormat.ContainerBits);

            var buffer = WorkingBuffer.Rent(descriptor.Width, descriptor.Height, format, pool);
            try
            {
                // Both views address the same interleaved plane; the layout's offsets pick the component.
                report = YuvConversion.ToRgba(y, chroma, chroma, layout, buffer.View, policy);
                return buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }
        finally
        {
            scratch?.Dispose();
        }
    }

    /// <summary>
    /// Converts a packed 4:2:2 group — YUY2, UYVY, Y210 — reading luma and chroma from the one plane at their own
    /// offsets. Nothing is de-interleaved into a scratch first: the conversion already addresses every sample
    /// through the layout, so a packed group is a layout, not a second path.
    /// </summary>
    private static WorkingBuffer ConvertPackedYuv(
        PixelSurface surface, ImageDescriptor descriptor, WorkingFormat format, IPixelPool? pool,
        ConversionPolicy policy, out ConversionReport report)
    {
        var plane = descriptor.Planes[0];
        var packedFormat = plane.Format;
        if (!PackedFormats.TryGetLayout(packedFormat, out var group) || !group.IsYuv422)
            throw new NotSupportedException($"{packedFormat.Order} is not a packed 4:2:2 layout.");
        if (plane.SubsamplingX != 2 || plane.SubsamplingY != 1)
            throw new NotSupportedException(
                $"A packed 4:2:2 surface covers two pixels per group; this plane declares " +
                $"{plane.SubsamplingX}x{plane.SubsamplingY}.");

        var componentBytes = packedFormat.BytesPerComponent;
        IMemoryOwner<byte>? scratch = null;
        try
        {
            ReadOnlySpan<ushort> samples;
            int rowStrideSamples;
            if (componentBytes == 2)
            {
                if ((plane.Offset & 1) != 0 || (plane.RowStride & 1) != 0)
                    throw new NotSupportedException(
                        "A 16-bit sample needs an even offset and byte stride; this surface declares an odd one.");
                samples = MemoryMarshal.Cast<byte, ushort>(surface.Bytes)[(int)(plane.Offset / 2)..];
                rowStrideSamples = plane.RowStride / 2;
            }
            else if (componentBytes == 1)
            {
                // The conversion indexes 16-bit samples, so an 8-bit group is widened once into pooled scratch;
                // the row padding is carried over so the same strides address the widened plane.
                var total = checked(plane.RowStride * plane.Height);
                scratch = (pool ?? ArrayPixelPool.Shared).Rent(checked(total * 2));
                var widened = MemoryMarshal.Cast<byte, ushort>(scratch.Memory.Span[..checked(total * 2)]);
                Widen(surface.Bytes, plane, widened);
                samples = widened;
                rowStrideSamples = plane.RowStride;
            }
            else
            {
                throw new NotSupportedException($"{packedFormat} has no packed 4:2:2 conversion.");
            }

            var groups = plane.Width;
            // A group is four samples, so a row stride that is not a whole number of groups cannot be addressed
            // as a group grid at all — and the chroma row stride is derived from it rather than assumed tight,
            // because a padded packed row would otherwise read the wrong group's chroma.
            if (rowStrideSamples % 4 != 0)
                throw new NotSupportedException(
                    $"A packed 4:2:2 row is a whole number of 4-sample groups; this one is {rowStrideSamples} " +
                    "samples wide.");
            var layout = new YuvLayout(
                descriptor.Width, descriptor.Height, groups, descriptor.Height,
                chromaSubsamplingX: 2, chromaSubsamplingY: 1,
                packedFormat.ValidBits, descriptor.Color.Matrix, descriptor.Color.FullRange,
                descriptor.Color.Chroma,
                lumaRowStride: rowStrideSamples,
                chromaRowStride: rowStrideSamples / 4,
                chromaComponentStride: 4,
                cbOffset: group.Cb,
                crOffset: group.Cr,
                lumaComponentStride: 2,
                lumaOffset: group.Luma);

            var buffer = WorkingBuffer.Rent(descriptor.Width, descriptor.Height, format, pool);
            try
            {
                // Both chroma views address the same group; the layout's offsets pick the component.
                report = YuvConversion.ToRgba(samples, samples, samples, layout, buffer.View, policy);
                return buffer;
            }
            catch
            {
                buffer.Dispose();
                throw;
            }
        }
        finally
        {
            scratch?.Dispose();
        }
    }

    private static WorkingBuffer ConvertPlanarYuv(
        PixelSurface surface, ImageDescriptor descriptor, WorkingFormat format, IPixelPool? pool,
        ConversionPolicy policy, out ConversionReport report)
    {
        if (descriptor.Planes.Count != 3)
            throw new NotSupportedException(
                "A planar YCbCr surface with an alpha plane is not converted: dropping it silently would " +
                "turn a transparent frame opaque.");

        var lumaPlane = descriptor.Planes[0];
        var chromaPlane = descriptor.Planes[1];
        var crPlane = descriptor.Planes[2];
        var componentBytes = descriptor.PrimaryFormat.BytesPerComponent;

        // The conversion indexes samples one after another, so a padded pixel stride has no meaning to it.
        // Refusing here beats reading the padding as chroma.
        foreach (var plane in descriptor.Planes)
        {
            if (plane.PixelStride != plane.Format.BytesPerPixel)
                throw new NotSupportedException(
                    $"{plane.Role} declares a {plane.PixelStride}-byte pixel stride; a planar YCbCr plane is " +
                    $"addressed at its {plane.Format.BytesPerPixel}-byte sample size.");
        }

        // Address the planes inside the lease at their own offsets and strides. A decoder's padded 16-bit
        // planes convert in place; nothing is copied into a tight buffer just to be read row by row. An 8-bit
        // surface is widened into a pooled scratch instead, because the conversion indexes 16-bit samples: one
        // pass over the frame, and nothing allocated per frame once the pool is warm.
        IMemoryOwner<byte>? scratch = null;
        try
        {
            ReadOnlySpan<ushort> luma, cb, cr;
            int lumaStride, chromaStride;
            if (componentBytes == 2)
            {
                if ((lumaPlane.RowStride & 1) != 0 || (chromaPlane.RowStride & 1) != 0)
                    throw new NotSupportedException(
                        "A 16-bit sample needs an even byte stride; this surface declares an odd one.");

                var samples = MemoryMarshal.Cast<byte, ushort>(surface.Bytes);
                luma = samples[(int)(lumaPlane.Offset / 2)..];
                cb = samples[(int)(chromaPlane.Offset / 2)..];
                cr = samples[(int)(crPlane.Offset / 2)..];
                lumaStride = lumaPlane.RowStride / 2;
                chromaStride = chromaPlane.RowStride / 2;
            }
            else if (componentBytes == 1)
            {
                var (lumaLength, chromaLength, crLength) =
                    WidenPlanes(surface, lumaPlane, chromaPlane, crPlane, pool, out scratch);
                var widened = MemoryMarshal.Cast<byte, ushort>(
                    scratch.Memory.Span[..checked((lumaLength + chromaLength + crLength) * 2)]);
                luma = widened[..lumaLength];
                cb = widened.Slice(lumaLength, chromaLength);
                cr = widened.Slice(lumaLength + chromaLength, crLength);
                lumaStride = lumaPlane.RowStride;
                chromaStride = chromaPlane.RowStride;
            }
            else
            {
                throw new NotSupportedException($"{descriptor.PrimaryFormat} has no planar YCbCr conversion.");
            }

            var layout = new YuvLayout(
                descriptor.Width, descriptor.Height, chromaPlane.Width, chromaPlane.Height,
                chromaPlane.SubsamplingX, chromaPlane.SubsamplingY, descriptor.PrimaryFormat.ValidBits,
                descriptor.Color.Matrix, descriptor.Color.FullRange, descriptor.Color.Chroma,
                 lumaRowStride: lumaStride, chromaRowStride: chromaStride,
                chromaComponentStride: 1, cbOffset: 0, crOffset: 0,
                lumaComponentStride: 1, lumaOffset: 0,
                 cbRowStride: chromaPlane.RowStride / componentBytes,
                crRowStride: crPlane.RowStride / componentBytes,
                alignment: descriptor.PrimaryFormat.Alignment,
                endianness: descriptor.PrimaryFormat.Endianness,
                containerBits: descriptor.PrimaryFormat.ContainerBits);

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
        finally
        {
            scratch?.Dispose();
        }
    }

    /// <summary>Widens three 8-bit planes into one pooled block of 16-bit samples, keeping each plane's row
    /// padding so the conversion still addresses it with the strides the descriptor declared.</summary>
    private static (int LumaLength, int ChromaLength, int CrLength) WidenPlanes(
        PixelSurface surface, PlaneDescriptor luma, PlaneDescriptor cb, PlaneDescriptor cr,
        IPixelPool? pool, out IMemoryOwner<byte> owner)
    {
        var lumaLength = checked(luma.RowStride * luma.Height);
        var chromaLength = checked(cb.RowStride * cb.Height);
        var crLength = checked(cr.RowStride * cr.Height);
        var total = checked(lumaLength + chromaLength + crLength);

        owner = (pool ?? ArrayPixelPool.Shared).Rent(checked(total * 2));
        var samples = MemoryMarshal.Cast<byte, ushort>(owner.Memory.Span[..checked(total * 2)]);

        Widen(surface.Bytes, luma, samples[..lumaLength]);
        Widen(surface.Bytes, cb, samples.Slice(lumaLength, chromaLength));
        Widen(surface.Bytes, cr, samples.Slice(lumaLength + chromaLength, crLength));
        return (lumaLength, chromaLength, crLength);
    }

    private static void Widen(ReadOnlySpan<byte> source, PlaneDescriptor plane, Span<ushort> destination)
    {
        var rowBytes = checked((int)plane.RowBytes);
        for (var y = 0; y < plane.Height; y++)
        {
            var row = source.Slice(checked((int)(plane.Offset + (long)y * plane.RowStride)), rowBytes);
            var target = destination.Slice(y * plane.RowStride, plane.RowStride);
            for (var x = 0; x < rowBytes; x++)
                target[x] = row[x];

            // The padding is never read; filling it keeps a pooled scratch from making the result depend on
            // whoever used the buffer last.
            target[rowBytes..].Fill(128);
        }
    }

    // Internal codec-facing overloads: the decode paths already hold an IDecodedImage. They wrap once here
    // instead of at every call site; the public surface only ever names our own type.
    internal static ImageDescriptor Describe(IDecodedImage decoded) => Describe(new DecodedImage(decoded));

    internal static ImageDescriptor Describe(IDecodedImage decoded, MediaColorInfo color) =>
        Describe(new DecodedImage(decoded), color);

    internal static PixelFormatDescriptor NativeFormatOf(IDecodedImage decoded) =>
        NativeFormatOf(new DecodedImage(decoded));

    internal static WorkingBuffer ToBuffer(IDecodedImage decoded, WorkingFormat format, IPixelPool? pool = null) =>
        ToBuffer(new DecodedImage(decoded), format, pool);

    internal static WorkingBuffer ToBuffer(
        IDecodedImage decoded, WorkingFormat format, IPixelPool? pool, ConversionPolicy policy,
        out ConversionReport report) =>
        ToBuffer(new DecodedImage(decoded), format, pool, policy, out report);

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
