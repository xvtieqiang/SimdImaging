using System.Runtime.InteropServices;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging.Internal;

/// <summary>
/// The single place where a decoder's interleaved raster becomes one of our working buffers.
/// <para>
/// It moved out of <c>ImageIo</c> when the import boundary arrived: <c>Load</c>, <c>LoadFrames</c>, the
/// gain-map pair and the embedded thumbnail all decode through different codec calls but must land on the
/// same bytes, so they must share one converter rather than four copies of the same switch.
/// </para>
/// <para>
/// The arithmetic is unchanged on purpose — this is a move, not a rewrite. The integer paths delegate to the
/// codec's <c>PixelConverter</c>; the float path widens exactly as <c>IDecodedImage.ToFloats()</c> documents
/// (integers normalize to 0..1, floats copy verbatim, gray broadcasts, missing alpha becomes 1).
/// </para>
/// </summary>
internal static class DecodedConverter
{
    /// <summary>Copies a decoded raster into <paramref name="destination"/>, converting to its working format.</summary>
    /// <exception cref="NotSupportedException">Integer output was asked for but the samples are float.</exception>
    public static void Copy(IDecodedImage decoded, PixelView destination)
    {
        var pixelCount = checked(decoded.Width * decoded.Height);
        switch (destination.Format)
        {
            case WorkingFormat.Rgba8:
                RequireIntegerSamples(decoded);
                PixelConverter.ConvertRow(decoded.Pixels, decoded.Channels, decoded.SampleFormat,
                    destination.Span, PixelFormat.Rgba32, pixelCount);
                break;

            case WorkingFormat.Rgba16:
                RequireIntegerSamples(decoded);
                PixelConverter.ConvertRow(decoded.Pixels, decoded.Channels, decoded.SampleFormat,
                    destination.Span, PixelFormat.Rgba64, pixelCount);
                break;

            default:
                ExpandToFloat(decoded, destination);
                break;
        }
    }

    private static void RequireIntegerSamples(IDecodedImage decoded)
    {
        if (decoded.SampleFormat == SampleFormat.Float32)
            throw new NotSupportedException(
                "Float32 samples have no integer projection without an explicit tone/stretch policy; load as Rgba32F and convert explicitly.");
    }

    // Container widening, exactly like IDecodedImage.ToFloats(): integer samples normalize to [0,1]
    // (0 -> 0, max -> exactly 1), float samples copy verbatim, gray broadcasts, missing alpha becomes 1.
    private static void ExpandToFloat(IDecodedImage decoded, PixelView destination)
    {
        var pixelCount = checked(decoded.Width * decoded.Height);
        var channels = decoded.Channels;
        var destinationFloats = MemoryMarshal.Cast<byte, float>(destination.Span)[..(pixelCount * 4)];
        var source = decoded.Pixels;

        switch (decoded.SampleFormat)
        {
            case SampleFormat.UInt8:
                for (int p = 0, s = 0, d = 0; p < pixelCount; p++, s += channels, d += 4)
                {
                    float r = source[s];
                    float g, b, a;
                    switch (channels)
                    {
                        case 1: g = b = r; a = 1f; break;
                        case 2: g = b = r; a = source[s + 1]; break;
                        case 3: g = source[s + 1]; b = source[s + 2]; a = 1f; break;
                        default: g = source[s + 1]; b = source[s + 2]; a = source[s + 3]; break;
                    }

                    destinationFloats[d] = r / 255f;
                    destinationFloats[d + 1] = g / 255f;
                    destinationFloats[d + 2] = b / 255f;
                    destinationFloats[d + 3] = a / 255f;
                }
                break;

            case SampleFormat.UInt16:
            {
                var samples = MemoryMarshal.Cast<byte, ushort>(source);
                for (int p = 0, s = 0, d = 0; p < pixelCount; p++, s += channels, d += 4)
                {
                    float r = samples[s];
                    float g, b, a;
                    switch (channels)
                    {
                        case 1: g = b = r; a = 1f; break;
                        case 2: g = b = r; a = samples[s + 1]; break;
                        case 3: g = samples[s + 1]; b = samples[s + 2]; a = 1f; break;
                        default: g = samples[s + 1]; b = samples[s + 2]; a = samples[s + 3]; break;
                    }

                    destinationFloats[d] = r / 65535f;
                    destinationFloats[d + 1] = g / 65535f;
                    destinationFloats[d + 2] = b / 65535f;
                    destinationFloats[d + 3] = a / 65535f;
                }
                break;
            }

            default:
            {
                var samples = MemoryMarshal.Cast<byte, float>(source);
                for (int p = 0, s = 0, d = 0; p < pixelCount; p++, s += channels, d += 4)
                {
                    var r = samples[s];
                    switch (channels)
                    {
                        case 1:
                            destinationFloats[d] = destinationFloats[d + 1] = destinationFloats[d + 2] = r;
                            destinationFloats[d + 3] = 1f;
                            break;
                        case 2:
                            destinationFloats[d] = destinationFloats[d + 1] = destinationFloats[d + 2] = r;
                            destinationFloats[d + 3] = samples[s + 1];
                            break;
                        case 3:
                            destinationFloats[d] = r;
                            destinationFloats[d + 1] = samples[s + 1];
                            destinationFloats[d + 2] = samples[s + 2];
                            destinationFloats[d + 3] = 1f;
                            break;
                        default:
                            destinationFloats[d] = r;
                            destinationFloats[d + 1] = samples[s + 1];
                            destinationFloats[d + 2] = samples[s + 2];
                            destinationFloats[d + 3] = samples[s + 3];
                            break;
                    }
                }
                break;
            }
        }
    }
}
