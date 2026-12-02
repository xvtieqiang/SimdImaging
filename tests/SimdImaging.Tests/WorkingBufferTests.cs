using System.Buffers;
using System.Buffers.Binary;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

public class PixelBufferTests
{
    [Fact]
    public void Slice_IsZeroCopyAndKeepsStride()
    {
        using var image = Image.Create(4, 4, WorkingFormat.Rgba8);
        var pixels = image[0].Pixels;
        var span = image.WritablePixels;
        for (var i = 0; i < span.Length; i++)
            span[i] = (byte)i;

        var slice = pixels.View.Slice(new ImageRect(1, 1, 2, 2));

        slice.Width.ShouldBe(2);
        slice.Height.ShouldBe(2);
        slice.Stride.ShouldBe(pixels.Stride);
        slice.Row(0)[0].ShouldBe((byte)((1 * 4 + 1) * 4));
    }

    [Fact]
    public void TryCopyTo_Bgr24_SwizzlesChannels()
    {
        using var image = Image.Create(1, 1, WorkingFormat.Rgba8);
        var span = image.WritablePixels;
        span[0] = 10;   // R
        span[1] = 20;   // G
        span[2] = 30;   // B
        span[3] = 255;  // A

        var destination = new byte[3];
        var bgr24 = new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Bgr, SampleType.UInt8, 8, 8);
        image[0].Pixels.TryCopyTo(destination, stride: 0, bgr24).ShouldBeTrue();

        destination.ShouldBe(new byte[] { 30, 20, 10 });
    }

    [Fact]
    public void TryCopyTo_TooSmall_ReturnsFalse()
    {
        using var image = Image.Create(4, 4, WorkingFormat.Rgba8);
        var destination = new byte[10];

        image[0].Pixels.TryCopyTo(destination, stride: 0, PixelFormatDescriptor.Rgba8).ShouldBeFalse();
    }

    private static readonly (PixelFormat Codec, PixelFormatDescriptor Descriptor)[] CopyTargets =
    [
        (PixelFormat.Gray8, PixelFormatDescriptor.Gray8),
        (PixelFormat.Gray16, PixelFormatDescriptor.Gray16),
        (PixelFormat.Bgr24, new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Bgr, SampleType.UInt8, 8, 8)),
        (PixelFormat.Rgb24, new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt8, 8, 8)),
        (PixelFormat.Rgba32, PixelFormatDescriptor.Rgba8),
        (PixelFormat.Rgb48, new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt16, 16, 16)),
        (PixelFormat.Rgba64, PixelFormatDescriptor.Rgba16),
    ];

    /// <summary>
    /// The codec converter is the oracle: it is used as a black box here, before Abstractions drops its
    /// Sdcb dependency. Any change to the native converter must keep producing exactly these bytes.
    /// </summary>
    [Theory]
    [InlineData(WorkingFormat.Rgba8)]
    [InlineData(WorkingFormat.Rgba16)]
    public void TryCopyTo_MatchesCodecConverter(WorkingFormat format)
    {
        const int width = 17, height = 3;   // non-tight-friendly width; >1 row to exercise the stride
        using var buffer = WorkingBuffer.Rent(width, height, format);
        var pixels = buffer.View.Span;
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)((i * 37 + 11) & 0xFF);

        var codecSample = format == WorkingFormat.Rgba8 ? SampleFormat.UInt8 : SampleFormat.UInt16;

        foreach (var (codecFormat, descriptor) in CopyTargets)
        {
            var rowBytes = width * codecFormat.BytesPerPixel;
            var stride = rowBytes + 5;   // padding between rows must be left untouched
            var expected = new byte[stride * height];
            var actual = new byte[stride * height];
            expected.AsSpan().Fill(0xA5);
            actual.AsSpan().Fill(0xA5);

            for (var y = 0; y < height; y++)
                PixelConverter.ConvertRow(buffer.View.Row(y), 4, codecSample,
                    expected.AsSpan(y * stride, rowBytes), codecFormat, width);

            buffer.TryCopyTo(actual, stride, descriptor).ShouldBeTrue();
            actual.ShouldBe(expected, $"{format} -> {descriptor}");
        }
    }

    [Fact]
    public void TryCopyTo_BigEndian16_WritesMostSignificantByteFirst()
    {
        using var buffer = WorkingBuffer.Rent(1, 1, WorkingFormat.Rgba16);
        var px = buffer.View.Span;
        BinaryPrimitives.WriteUInt16LittleEndian(px, 0x0102);         // R
        BinaryPrimitives.WriteUInt16LittleEndian(px[2..], 0x0304);    // G
        BinaryPrimitives.WriteUInt16LittleEndian(px[4..], 0x0506);    // B
        BinaryPrimitives.WriteUInt16LittleEndian(px[6..], 0x0708);    // A

        var rgb48Big = new PixelFormatDescriptor(ColorModel.Rgb, ComponentOrder.Rgb, SampleType.UInt16, 16, 16,
            endianness: SampleEndianness.BigEndian);
        var destination = new byte[6];
        buffer.TryCopyTo(destination, 0, rgb48Big).ShouldBeTrue();

        destination.ShouldBe(new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 });
    }

    [Fact]
    public void TryCopyTo_Rgba32F_Throws()
    {
        using var buffer = WorkingBuffer.Rent(2, 1, WorkingFormat.Rgba32F);
        Should.Throw<NotSupportedException>(() =>
            buffer.TryCopyTo(new byte[8], 0, PixelFormatDescriptor.Rgba8));
    }

    [Fact]
    public void NonTightBuffer_IsNotExposedAsContiguous()
    {
        var memory = new byte[2 * 12];             // 2 rows of 2 Rgba8 pixels, 4 bytes of padding each
        using var buffer = WorkingBuffer.Wrap(new ArrayOwner(memory), 2, 2, stride: 12, WorkingFormat.Rgba8);

        buffer.IsTight.ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => { _ = ((IMemoryOwner<byte>)buffer).Memory; });
    }

    [Fact]
    public void Clone_IsIndependent()
    {
        using var image = Image.Create(2, 2, WorkingFormat.Rgba8);
        image.WritablePixels.Fill(7);

        using var clone = image[0].Pixels.Clone();
        clone.View.Span.Fill(9);

        image.WritablePixels[0].ShouldBe((byte)7);
        clone.View.Span[0].ShouldBe((byte)9);
        clone.IsTight.ShouldBeTrue();
    }

    [Fact]
    public void Rent_IsTightAndSizedInBytes()
    {
        using var buffer = WorkingBuffer.Rent(3, 2, WorkingFormat.Rgba16);

        buffer.Stride.ShouldBe(3 * 8);
        buffer.IsTight.ShouldBeTrue();
        buffer.View.Span.Length.ShouldBe(3 * 2 * 8);
    }

    private sealed class ArrayOwner(byte[] array) : IMemoryOwner<byte>
    {
        public Memory<byte> Memory => array;
        public void Dispose() { }
    }
}
