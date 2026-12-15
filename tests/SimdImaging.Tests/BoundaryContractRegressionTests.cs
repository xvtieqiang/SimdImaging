using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Color;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Tests;

public class BoundaryContractRegressionTests
{
    [Theory]
    [InlineData(8, 8)]
    [InlineData(8, 16)]
    [InlineData(10, 16)]
    [InlineData(12, 16)]
    [InlineData(16, 16)]
    public void YuvStorageVariants_ImportAndExportTheSameSamples(int bits, int container)
    {
        using var image = Image.Create(8, 4, WorkingFormat.Rgba8);
        for (var i = 0; i < image.WritablePixels.Length; i++)
            image.WritablePixels[i] = (byte)(i * 31 + 17);
        using var reference = Yuv(bits, container, BitAlignment.LeastSignificant, SampleEndianness.LittleEndian);
        image.CopyTo(reference, ConversionPolicy.BestEffort);
        using var expected = Image.FromSurface(reference, new() { Format = WorkingFormat.Rgba16 });
        foreach (var alignment in new[] { BitAlignment.LeastSignificant, BitAlignment.MostSignificant })
        foreach (var endian in new[] { SampleEndianness.LittleEndian, SampleEndianness.BigEndian })
        {
            if ((bits == container && alignment != BitAlignment.LeastSignificant)
                || (container == 8 && endian != SampleEndianness.LittleEndian)) continue;
            using var variant = Yuv(bits, container, alignment, endian, crPadding: 8);
            image.CopyTo(variant, ConversionPolicy.BestEffort);
            for (var p = 0; p < 3; p++)
            for (var y = 0; y < 4; y++)
            for (var x = 0; x < 8; x++)
                Read(variant, p, x, y).ShouldBe(Read(reference, p, x, y));
            using var actual = Image.FromSurface(variant, new() { Format = WorkingFormat.Rgba16 });
            actual.WritablePixels.SequenceEqual(expected.WritablePixels).ShouldBeTrue();
        }
    }

    [Fact]
    public void NarrowNativeResize_StaysInItsSampleDomain()
    {
        using var surface = Yuv(10, 16, BitAlignment.MostSignificant, SampleEndianness.BigEndian);
        foreach (var plane in surface.Descriptor.Planes)
        for (var y = 0; y < plane.Height; y++)
        for (var x = 0; x < plane.Width; x++)
            BinaryPrimitives.WriteUInt16BigEndian(surface.WritableBytes.Slice((int)plane.Offset + y * plane.RowStride + x * 2, 2),
                x < 4 ? (ushort)0 : (ushort)(1023 << 6));
        using var image = Image.FromSurface(surface, new() { Representation = ImageRepresentation.Native,
            Format = WorkingFormat.Rgba16 });
        using var result = image.Pipe().Resize(32, 4, Resampler.Bicubic).ToImage();
        result.Representation.ShouldBe(ImageRepresentation.Native);
        foreach (var plane in result.Surface!.Planes)
        foreach (var word in MemoryMarshal.Cast<byte, ushort>(plane.Span))
            (BinaryPrimitives.ReverseEndianness(word) & 63).ShouldBe(0);
    }

    [Fact]
    public void YuvDestinationSizeMismatch_IsRejectedBeforeWriting()
    {
        using var image = Image.Create(9, 4, WorkingFormat.Rgba8);
        using var target = Yuv(8, 8, BitAlignment.LeastSignificant, SampleEndianness.LittleEndian);
        target.WritableBytes.Fill(0xA5);
        Should.Throw<ArgumentException>(() => image.CopyTo(target));
        target.Bytes.ToArray().ShouldAllBe(b => b == 0xA5);
    }

    [Fact]
    public void ColorAndMetadata_AreOwnedAndSurviveDerivedImages()
    {
        byte[] icc = [1, 2, 3], exif = [4, 5, 6];
        var color = new MediaColorInfo(ColorSignalling.Signalled, MediaColorPrimaries.Bt2020,
            SampleTransferCurve.Pq, icc: icc);
        var metadata = new MediaMetadata(exif);
        icc[0] = exif[0] = 99;
        color.Icc.Span[0].ShouldBe((byte)1);
        metadata.Exif.Span[0].ShouldBe((byte)4);
        using var image = Image.Create(8, 4, WorkingFormat.Rgba8);
        using var changed = image.WithColor(color);
        using var clone = changed.Clone();
        using var processed = changed.Pipe().Contrast(1f).ToImage();
        changed.Color.ShouldBe(color);
        clone.Color.ShouldBe(color);
        processed.Color.ShouldBe(color);
    }

    [Fact]
    public void PlaneLists_CannotBeChangedAfterValidation()
    {
        using var surface = Yuv(8, 8, BitAlignment.LeastSignificant, SampleEndianness.LittleEndian);
        (surface.Descriptor.Planes is PlaneDescriptor[]).ShouldBeFalse();
        (surface.Planes is PixelPlane[]).ShouldBeFalse();
    }

    [Fact]
    public void IdentityBatch_EnforcesBudget()
    {
        using var source = Image.Create(128, 128, WorkingFormat.Rgba8);
        using var batch = ImageBatch.Create(source, source);
        var report = batch.Run(new() { MaxWorkingBytes = 1 });
        try { report.Failures.Count.ShouldBe(2); }
        finally { foreach (var image in report.Images) image.Dispose(); }
    }

    [Fact]
    public async Task SinkFailure_CancelsProducerWaitingForAnotherFrame()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<MediaFrame> Source([EnumeratorCancellation] CancellationToken token = default)
        {
            yield return new MediaFrame(Yuv(8, 8, BitAlignment.LeastSignificant, SampleEndianness.LittleEndian),
                TimeBase.Seconds, 0, 1);
            waiting.SetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { cancelled.TrySetResult(); }
        }
        using var sequence = FrameSequence.Create();
        var run = sequence.RunAsync(Source(), async _ =>
        {
            await waiting.Task;
            throw new InvalidOperationException("sink failure");
        }, new() { StopOnFrameError = true });
        await Should.ThrowAsync<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));
        cancelled.Task.IsCompleted.ShouldBeTrue();
    }

    internal static PixelSurface Yuv(int bits, int container, BitAlignment alignment,
        SampleEndianness endian, int crPadding = 0)
    {
        var format = new PixelFormatDescriptor(ColorModel.YCbCr, ComponentOrder.Gray,
            container == 8 ? SampleType.UInt8 : SampleType.UInt16, container, bits, alignment, endianness: endian);
        var size = 8 * 4 * container / 8;
        var planes = new PlaneDescriptor[]
        {
            new(PlaneRole.Luma, format, 8, 4),
            new(PlaneRole.ChromaCb, format, 8, 4, size),
            new(PlaneRole.ChromaCr, format, 8, 4, 2 * size, rowStride: container + crPadding),
        };
        var descriptor = new ImageDescriptor(8, 4, ImageLayout.Planar, format, planes,
            new MediaColorInfo(ColorSignalling.Signalled, MediaColorPrimaries.Bt709,
                matrix: MediaMatrixCoefficients.Bt709));
        return PixelSurface.Create(descriptor, PixelLease.Borrow((Memory<byte>)new byte[3 * size + 4 * crPadding]));
    }

    private static int Read(PixelSurface surface, int p, int x, int y)
    {
        var plane = surface.Descriptor.Planes[p];
        var format = plane.Format;
        var offset = (int)plane.Offset + y * plane.RowStride + x * format.BytesPerComponent;
        var value = format.ContainerBits == 8 ? surface.Bytes[offset]
            : format.Endianness == SampleEndianness.BigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(surface.Bytes.Slice(offset, 2))
                : BinaryPrimitives.ReadUInt16LittleEndian(surface.Bytes.Slice(offset, 2));
        return format.Alignment == BitAlignment.MostSignificant ? value >> (format.ContainerBits - format.ValidBits) : value;
    }
}
