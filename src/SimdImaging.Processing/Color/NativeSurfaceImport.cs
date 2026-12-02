using SimdImaging.Abstractions;

namespace SimdImaging.Processing.Color;

/// <summary>
/// Reads a packed native surface into a working buffer, one row at a time, through the plane's own offset,
/// row stride and pixel stride — no tight copy first.
/// <para>
/// This is the inbound twin of <see cref="WorkingBuffer.TryCopyTo"/> and follows the same fixed mapping, so a
/// round trip through a surface is exact where the layout is lossless: a full-width 16-bit sample keeps its
/// high byte in an 8-bit destination, a narrow sample is rescaled by its valid bits, and a layout without an
/// alpha channel gains an opaque one instead of inventing a value.
/// </para>
/// <para>
/// What it does not do is decide policy. A surface whose valid bits exceed the destination's is narrowed here
/// only after <c>ImageImporter</c> has asked the caller for permission.
/// </para>
/// </summary>
internal static class NativeSurfaceImport
{
    /// <summary>Rejects a packed layout this converter does not read, before any buffer is rented.</summary>
    /// <exception cref="NotSupportedException">The layout is not a packed integer raster it can read.</exception>
    internal static void EnsureSupported(ImageDescriptor descriptor)
    {
        if (descriptor.Layout != ImageLayout.Packed)
            throw new NotSupportedException(
                $"{descriptor.Layout} is not a packed raster; only packed and planar YCbCr surfaces import.");
        if (descriptor.Planes.Count != 1)
            throw new NotSupportedException(
                $"A packed surface with {descriptor.Planes.Count} planes (colour and alpha apart) is not read here; " +
                "interleave it first or declare it as a planar surface.");

        var format = descriptor.PrimaryFormat;
        if (format.Sample is not (SampleType.UInt8 or SampleType.UInt16))
            throw new NotSupportedException(
                $"{format.Sample} samples have no integer import; there is no tone or float policy at this boundary.");
        if (format.Alpha == AlphaSemantics.Premultiplied)
            throw new NotSupportedException(
                "A premultiplied surface is not imported: the working core is straight alpha, and dividing here " +
                "would apply a rounding rule the caller never chose. Unpremultiply at the source.");
        if (format.Model == ColorModel.YCbCr)
            throw new NotSupportedException(
                "YCbCr is never packed; a video surface arrives as one or more planes.");
        if (format.Order is not (ComponentOrder.Gray or ComponentOrder.GrayAlpha
            or ComponentOrder.Rgb or ComponentOrder.Bgr or ComponentOrder.Rgba or ComponentOrder.Bgra))
            throw new NotSupportedException($"No integer import for {format.Order}.");
    }

    /// <summary>Converts the whole surface into <paramref name="destination"/> (Rgba8 or Rgba16).</summary>
    /// <exception cref="ArgumentException">The destination is not Rgba8 / Rgba16, or its size differs.</exception>
    internal static void Copy(PixelSurface surface, PixelView destination)
    {
        var descriptor = surface.Descriptor;
        var plane = descriptor.Planes[0];
        var format = plane.Format;

        var destBytes = destination.Format switch
        {
            WorkingFormat.Rgba8 => 1,
            WorkingFormat.Rgba16 => 2,
            _ => throw new ArgumentException(
                $"A packed surface imports to Rgba8 or Rgba16, not {destination.Format}.", nameof(destination)),
        };
        if (destination.Width != descriptor.Width || destination.Height != descriptor.Height)
            throw new ArgumentException(
                $"The destination is {destination.Width}x{destination.Height} but the surface is " +
                $"{descriptor.Width}x{descriptor.Height}.", nameof(destination));

        var plan = new Plan(format, plane.PixelStride, destBytes);
        var source = surface.Bytes;
        var rowBytes = checked((int)plane.RowBytes);

        for (var y = 0; y < descriptor.Height; y++)
        {
            var row = source.Slice(checked((int)(plane.Offset + (long)y * plane.RowStride)), rowBytes);
            plan.Row(row, destination.Row(y), descriptor.Width);
        }
    }

    /// <summary>Everything the pixel loop needs, hoisted out of it: the component positions, the sample width
    /// and the one depth rule this conversion follows.</summary>
    private readonly struct Plan
    {
        private readonly int _componentBytes;
        private readonly int _pixelStride;
        private readonly int _red;
        private readonly int _green;
        private readonly int _blue;
        private readonly int _alpha;      // -1 when the layout has no alpha channel
        private readonly SampleEndianness _endianness;
        private readonly uint _opaque;
        private readonly int _destBytes;

        // One of three depth rules, decided once per surface rather than per sample.
        private readonly bool _copy;
        private readonly bool _highByte;
        private readonly int _highByteShift;
        private readonly int _msbShift;
        private readonly uint _maxIn;
        private readonly uint _maxOut;

        internal Plan(PixelFormatDescriptor format, int pixelStride, int destBytes)
        {
            _componentBytes = format.BytesPerComponent;
            _pixelStride = pixelStride;
            _endianness = format.Endianness;
            _destBytes = destBytes;

            (_red, _green, _blue, _alpha) = format.Order switch
            {
                ComponentOrder.Gray => (0, 0, 0, -1),
                ComponentOrder.GrayAlpha => (0, 0, 0, 1),
                ComponentOrder.Rgb => (0, 1, 2, -1),
                ComponentOrder.Bgr => (2, 1, 0, -1),
                ComponentOrder.Rgba => (0, 1, 2, 3),
                ComponentOrder.Bgra => (2, 1, 0, 3),
                var order => throw new NotSupportedException($"No integer import for {order}."),
            };

            var destBits = destBytes * 8;
            _opaque = (1u << destBits) - 1;
            _copy = format.ValidBits == destBits;
            _highByte = format.ValidBits == format.ContainerBits && destBits < format.ContainerBits;
            _highByteShift = format.ContainerBits - destBits;
            _msbShift = format.Alignment == BitAlignment.MostSignificant
                ? format.ContainerBits - format.ValidBits
                : 0;
            _maxIn = (1u << format.ValidBits) - 1;
            _maxOut = _opaque;
        }

        internal void Row(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (var x = 0; x < width; x++)
            {
                var pixel = x * _pixelStride;
                var r = Convert(Read(source, pixel + _red * _componentBytes));
                var g = _green == _red ? r : Convert(Read(source, pixel + _green * _componentBytes));
                var b = _blue == _red ? r : Convert(Read(source, pixel + _blue * _componentBytes));
                var a = _alpha < 0 ? _opaque : Convert(Read(source, pixel + _alpha * _componentBytes));

                var offset = x * 4 * _destBytes;
                Write(destination, offset, r);
                Write(destination, offset + _destBytes, g);
                Write(destination, offset + 2 * _destBytes, b);
                Write(destination, offset + 3 * _destBytes, a);
            }
        }

        private uint Read(ReadOnlySpan<byte> row, int offset)
        {
            if (_componentBytes == 1)
                return row[offset];
            return _endianness == SampleEndianness.LittleEndian
                ? (uint)(row[offset] | (row[offset + 1] << 8))
                : (uint)((row[offset] << 8) | row[offset + 1]);
        }

        private uint Convert(uint value)
        {
            if (_msbShift != 0)
                value >>= _msbShift;
            if (_copy)
                return value;
            if (_highByte)
                return value >> _highByteShift;
            return (value * _maxOut + _maxIn / 2) / _maxIn;
        }

        private void Write(Span<byte> row, int offset, uint value)
        {
            if (_destBytes == 1)
            {
                row[offset] = (byte)value;
                return;
            }

            // The destination is our own working buffer, which is little-endian by construction.
            row[offset] = (byte)value;
            row[offset + 1] = (byte)(value >> 8);
        }
    }
}
