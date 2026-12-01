using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;
using SimdImaging.Internal;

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
}
