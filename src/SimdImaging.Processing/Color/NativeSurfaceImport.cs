using System.Runtime.InteropServices;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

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
/// <para>
/// The row loop is split across workers because this is a boundary, not a kernel: the caller hands over a
/// buffer it already has, and spending a whole core on it is what made <c>Image.FromSurface</c> run at a flat
/// 500 MiB/s regardless of size. Rows are independent, so the split cannot change a byte.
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
                "A packed YCbCr surface is not read as RGBA; it converts through its own matrix and range, " +
                "which the importer routes to the YCbCr path.");
        if (!PackedFormats.CanRead(format))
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
        var rowBytes = checked((int)plane.RowBytes);
        var offset = checked((int)plane.Offset);
        var rowStride = checked((int)plane.RowStride);
        var width = descriptor.Width;

        if (plan.IsByteCopy)
        {
            // Same order, same depth, no padding inside a pixel: the pixel loop would write exactly the bytes
            // that are already there, so a per-row move is not an approximation of it, it is it.
            RowParallel.For(width, descriptor.Height, (start, end) =>
            {
                var bytes = surface.Bytes;
                for (var y = start; y < end; y++)
                    bytes.Slice(offset + y * rowStride, rowBytes).CopyTo(destination.Row(y));
            });
            return;
        }

        // `PixelSurface` is a class, so the body may re-read `Bytes` per band instead of pinning a span that a
        // delegate cannot capture.
        RowParallel.For(width, descriptor.Height, (start, end) =>
        {
            var bytes = surface.Bytes;
            for (var y = start; y < end; y++)
                plan.Row(bytes.Slice(offset + y * rowStride, rowBytes), destination.Row(y), width);
        });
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
        private readonly bool _littleEndian;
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
            _littleEndian = format.Endianness == SampleEndianness.LittleEndian;
            _destBytes = destBytes;

            (_red, _green, _blue, _alpha) = PackedFormats.TryGetLayout(format, out var layout)
                ? (layout.Red, layout.Green, layout.Blue, layout.Alpha)
                : throw new NotSupportedException($"No integer import for {format.Order}.");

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

        /// <summary>True when this surface and the destination are the same layout at the same depth, so a row
        /// is a byte move. Checked once per surface, not per row.</summary>
        internal bool IsByteCopy =>
            _copy && _msbShift == 0 && _destBytes == _componentBytes
            && _pixelStride == 4 * _componentBytes
            && _red == 0 && _green == 1 && _blue == 2 && _alpha == 3;

        internal void Row(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            // The component width and the destination width are properties of the surface, so branching on them
            // per pixel bought nothing and cost eight compares per pixel. Dispatch once per row instead.
            switch (_componentBytes, _destBytes)
            {
                case (1, 1):
                    // A four-byte pixel at the same depth is a permutation of four bytes, and BGRA is the only
                    // order that is not already the destination: swapping red and blue as one 32-bit word costs
                    // three masks instead of eight loads and four stores.
                    if (_wordSwap && BitConverter.IsLittleEndian)
                        RowBgra8AsWords(source, destination, width);
                    else
                        Row8To8(source, destination, width);
                    break;
                case (1, 2):
                    // Eight bits into a sixteen-bit buffer is x257, and x257 is the input byte in both halves:
                    // a four-component pixel is four byte pairs, no depth rule to apply.
                    if (_maxIn == 255 && _maxOut == 65535 && _pixelStride == 4 && _alpha == 3)
                    {
                        if (_red == 0)
                        {
                            Row8To16Rgba(source, destination, width);
                            break;
                        }
                        if (_red == 2)
                        {
                            Row8To16Bgra(source, destination, width);
                            break;
                        }
                    }
                    Row8To16(source, destination, width);
                    break;
                case (2, 1):
                    // A true 16-bit surface into an 8-bit buffer keeps the high byte, and a four-component pixel
                    // is a fixed byte pattern: two bytes in, one out, no depth rule to apply.
                    if (_highByte && _pixelStride == 8 && _alpha == 3 && _littleEndian)
                    {
                        if (_red == 0)
                        {
                            Row16To8Rgba(source, destination, width);
                            break;
                        }
                        if (_red == 2)
                        {
                            Row16To8Bgra(source, destination, width);
                            break;
                        }
                    }
                    Row16To8(source, destination, width);
                    break;
                default:
                    Row16To16(source, destination, width);
                    break;
            }
        }

        /// <summary>True when the row is BGRA at the destination depth in a four-byte pixel: only then is the
        /// 32-bit red/blue swap the same thing as the per-component loop.</summary>
        private bool _wordSwap => _copy && _destBytes == 1 && _pixelStride == 4
            && _alpha == 3 && _red == 2 && _blue == 0;

        /// <summary>Little-endian only: the masks name byte positions, and on a big-endian machine the first
        /// byte of the word is the most significant one.</summary>
        private static void RowBgra8AsWords(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var src = MemoryMarshal.Cast<byte, uint>(source);
            var dst = MemoryMarshal.Cast<byte, uint>(destination);
            for (var x = 0; x < width; x++)
            {
                var pixel = src[x];   // B, G, R, A from the low byte up
                dst[x] = (pixel & 0xFF00FF00u) | ((pixel & 0x00FF0000u) >> 16) | ((pixel & 0x000000FFu) << 16);
            }
        }

        private void Row8To8(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var stride = _pixelStride;
            for (var x = 0; x < width; x++)
            {
                var pixel = x * stride;
                var r = Convert(source[pixel + _red]);
                var g = _green == _red ? r : Convert(source[pixel + _green]);
                var b = _blue == _red ? r : Convert(source[pixel + _blue]);
                var a = _alpha < 0 ? _opaque : Convert(source[pixel + _alpha]);

                var offset = x * 4;
                destination[offset] = (byte)r;
                destination[offset + 1] = (byte)g;
                destination[offset + 2] = (byte)b;
                destination[offset + 3] = (byte)a;
            }
        }

        private void Row8To16(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var stride = _pixelStride;
            for (var x = 0; x < width; x++)
            {
                var pixel = x * stride;
                var r = Convert(source[pixel + _red]);
                var g = _green == _red ? r : Convert(source[pixel + _green]);
                var b = _blue == _red ? r : Convert(source[pixel + _blue]);
                var a = _alpha < 0 ? _opaque : Convert(source[pixel + _alpha]);

                var offset = x * 8;
                destination[offset] = (byte)r;
                destination[offset + 1] = (byte)(r >> 8);
                destination[offset + 2] = (byte)g;
                destination[offset + 3] = (byte)(g >> 8);
                destination[offset + 4] = (byte)b;
                destination[offset + 5] = (byte)(b >> 8);
                destination[offset + 6] = (byte)a;
                destination[offset + 7] = (byte)(a >> 8);
            }
        }

        private void Row16To8(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var stride = _pixelStride;
            for (var x = 0; x < width; x++)
            {
                var pixel = x * stride;
                var r = Convert(Read16(source, pixel + _red * 2));
                var g = _green == _red ? r : Convert(Read16(source, pixel + _green * 2));
                var b = _blue == _red ? r : Convert(Read16(source, pixel + _blue * 2));
                var a = _alpha < 0 ? _opaque : Convert(Read16(source, pixel + _alpha * 2));

                var offset = x * 4;
                destination[offset] = (byte)r;
                destination[offset + 1] = (byte)g;
                destination[offset + 2] = (byte)b;
                destination[offset + 3] = (byte)a;
            }
        }

        private void Row16To16(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            var stride = _pixelStride;
            for (var x = 0; x < width; x++)
            {
                var pixel = x * stride;
                var r = Convert(Read16(source, pixel + _red * 2));
                var g = _green == _red ? r : Convert(Read16(source, pixel + _green * 2));
                var b = _blue == _red ? r : Convert(Read16(source, pixel + _blue * 2));
                var a = _alpha < 0 ? _opaque : Convert(Read16(source, pixel + _alpha * 2));

                var offset = x * 8;
                destination[offset] = (byte)r;
                destination[offset + 1] = (byte)(r >> 8);
                destination[offset + 2] = (byte)g;
                destination[offset + 3] = (byte)(g >> 8);
                destination[offset + 4] = (byte)b;
                destination[offset + 5] = (byte)(b >> 8);
                destination[offset + 6] = (byte)a;
                destination[offset + 7] = (byte)(a >> 8);
            }
        }

        /// <summary>Eight-bit RGBA in, sixteen-bit RGBA out: each sample byte written twice.</summary>
        private static void Row8To16Rgba(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 8)
            {
                destination[d] = destination[d + 1] = source[s];
                destination[d + 2] = destination[d + 3] = source[s + 1];
                destination[d + 4] = destination[d + 5] = source[s + 2];
                destination[d + 6] = destination[d + 7] = source[s + 3];
            }
        }

        private static void Row8To16Bgra(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 4, d += 8)
            {
                destination[d] = destination[d + 1] = source[s + 2];
                destination[d + 2] = destination[d + 3] = source[s + 1];
                destination[d + 4] = destination[d + 5] = source[s];
                destination[d + 6] = destination[d + 7] = source[s + 3];
            }
        }

        /// <summary>Sixteen-bit RGBA in, eight-bit RGBA out: every second byte, starting at the high byte of the
        /// first sample.</summary>
        private static void Row16To8Rgba(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 8, d += 4)
            {
                destination[d] = source[s + 1];
                destination[d + 1] = source[s + 3];
                destination[d + 2] = source[s + 5];
                destination[d + 3] = source[s + 7];
            }
        }

        private static void Row16To8Bgra(ReadOnlySpan<byte> source, Span<byte> destination, int width)
        {
            for (int x = 0, s = 0, d = 0; x < width; x++, s += 8, d += 4)
            {
                destination[d] = source[s + 5];
                destination[d + 1] = source[s + 3];
                destination[d + 2] = source[s + 1];
                destination[d + 3] = source[s + 7];
            }
        }

        private uint Read16(ReadOnlySpan<byte> row, int offset) => _littleEndian
            ? (uint)(row[offset] | (row[offset + 1] << 8))
            : (uint)((row[offset] << 8) | row[offset + 1]);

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
    }
}
