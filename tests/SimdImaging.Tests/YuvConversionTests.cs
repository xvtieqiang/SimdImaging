using SimdImaging.Abstractions;
using SimdImaging.Processing.Color;

namespace SimdImaging.Tests;

/// <summary>
/// YCbCr to RGB is the one conversion where a mistake still looks like a photograph. These tests pin the two
/// properties that make it checkable: known colours land on their analytic values, and a matrix the
/// implementation does not know is refused instead of silently replaced by a different one.
/// </summary>
public class YuvConversionTests
{
    private static YuvLayout Layout(
        int width, int height, int sx = 1, int sy = 1, int bitDepth = 8,
        MediaMatrixCoefficients matrix = MediaMatrixCoefficients.Bt709, bool fullRange = false) =>
        new(width, height, (width + sx - 1) / sx, (height + sy - 1) / sy, sx, sy, bitDepth, matrix, fullRange,
            MediaChromaLocation.Left);

    private static (ushort[] Y, ushort[] Cb, ushort[] Cr) Flat(
        int width, int height, int sx, int sy, ushort luma, ushort chroma)
    {
        var y = new ushort[width * height];
        Array.Fill(y, luma);
        var c = new ushort[((width + sx - 1) / sx) * ((height + sy - 1) / sy)];
        Array.Fill(c, chroma);
        return (y, c, (ushort[])c.Clone());
    }

    [Fact]
    public void LimitedRangeWhite_MapsToFullWhite()
    {
        // 8-bit limited: Y=235 is white, chroma 128 is neutral.
        var (y, cb, cr) = Flat(4, 4, 1, 1, 235, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        YuvConversion.ToRgba(y, cb, cr, Layout(4, 4), buffer.View, ConversionPolicy.BestEffort);

        var pixels = buffer.View.Span;
        for (var i = 0; i < 4 * 4; i++)
        {
            pixels[i * 4].ShouldBeInRange((byte)253, (byte)255);
            pixels[i * 4 + 1].ShouldBeInRange((byte)253, (byte)255);
            pixels[i * 4 + 2].ShouldBeInRange((byte)253, (byte)255);
            pixels[i * 4 + 3].ShouldBe((byte)255);
        }
    }

    [Fact]
    public void LimitedRangeBlack_MapsToZero()
    {
        var (y, cb, cr) = Flat(4, 4, 1, 1, 16, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        YuvConversion.ToRgba(y, cb, cr, Layout(4, 4), buffer.View, ConversionPolicy.BestEffort);

        buffer.View.Span[0].ShouldBeInRange((byte)0, (byte)2);
    }

    [Fact]
    public void FullRangeWhite_MapsToFullWhite()
    {
        var (y, cb, cr) = Flat(4, 4, 1, 1, 255, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        YuvConversion.ToRgba(y, cb, cr, Layout(4, 4, fullRange: true), buffer.View, ConversionPolicy.BestEffort);

        buffer.View.Span[0].ShouldBe((byte)255);
    }

    [Fact]
    public void SubsampledChroma_IsBroadcastOverItsCoveredPixels()
    {
        var (y, cb, cr) = Flat(4, 4, 2, 2, 235, 128);
        using var buffer = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        var report = YuvConversion.ToRgba(y, cb, cr, Layout(4, 4, 2, 2), buffer.View, ConversionPolicy.BestEffort);

        // Every pixel sees the same neutral chroma, so the whole 4x4 block is white.
        for (var i = 0; i < 16; i++)
            buffer.View.Span[i * 4].ShouldBeInRange((byte)253, (byte)255);
        report.Contains(ConversionLossKind.ChromaResample).ShouldBeTrue();
    }

    [Fact]
    public void UnimplementedMatrix_IsRefusedRatherThanSubstituted()
    {
        var (y, cb, cr) = Flat(2, 2, 1, 1, 128, 128);
        using var buffer = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);

        Should.Throw<NotSupportedException>(() => YuvConversion.ToRgba(
            y, cb, cr, Layout(2, 2, matrix: MediaMatrixCoefficients.Unspecified), buffer.View,
            ConversionPolicy.BestEffort));
    }

    [Fact]
    public void UnstatedMatrix_UnderExplicitAuthorisation_AssumesBt601AndRecordsIt()
    {
        var (y, cb, cr) = Flat(4, 4, 1, 1, 140, 132);
        using var assumed = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);
        using var stated = WorkingBuffer.Rent(4, 4, WorkingFormat.Rgba8);

        var report = YuvConversion.ToRgba(
            y, cb, cr, Layout(4, 4, matrix: MediaMatrixCoefficients.Unspecified), assumed.View,
            ConversionPolicy.BestEffort | ConversionPolicy.AllowUnknownColor);
        YuvConversion.ToRgba(
            y, cb, cr, Layout(4, 4, matrix: MediaMatrixCoefficients.Smpte170M), stated.View,
            ConversionPolicy.BestEffort);

        report.Contains(ConversionLossKind.ColorAssumption).ShouldBeTrue();
        assumed.View.Span.SequenceEqual(stated.View.Span).ShouldBeTrue(
            "the calibrated assumption must produce exactly the bytes of an explicitly stated BT.601 source");
    }

    [Fact]
    public void NarrowingToEightBits_IsALossThePolicyMustAuthorise()
    {
        var (y, cb, cr) = Flat(2, 2, 1, 1, 940, 512);
        using var buffer = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);

        Should.Throw<ConversionNotAllowedException>(() => YuvConversion.ToRgba(
            y, cb, cr, Layout(2, 2, bitDepth: 10, fullRange: true), buffer.View, ConversionPolicy.Strict));
    }

    [Fact]
    public void LimitedRange_IsRecordedEvenWhenAllowed()
    {
        var (y, cb, cr) = Flat(2, 2, 1, 1, 126, 128);
        using var buffer = WorkingBuffer.Rent(2, 2, WorkingFormat.Rgba8);
        var report = YuvConversion.ToRgba(y, cb, cr, Layout(2, 2), buffer.View, ConversionPolicy.BestEffort);

        report.Contains(ConversionLossKind.Range).ShouldBeTrue();
        report.IsLossless.ShouldBeFalse();
    }
}
