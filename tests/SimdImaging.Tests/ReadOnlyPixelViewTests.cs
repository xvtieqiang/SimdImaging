using SimdImaging.Processing;

namespace SimdImaging.Tests;

/// <summary>
/// <see cref="ReadOnlyPixelView"/> exists so memory that was never granted write access — a decoder's borrowed
/// lease, a caller's pinned frame — can reach the operators that only measure it. These tests pin the two
/// properties that make that worth doing: the widening shares bytes instead of copying them, and the read-only
/// view admits exactly the geometry the writable one does, because both answer to one validator.
/// </summary>
public class ReadOnlyPixelViewTests
{
    private const int Width = 7;
    private const int Height = 5;

    private static byte[] Pattern()
    {
        var bytes = new byte[Width * Height * 4];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)((i * 37 + (i >> 3) * 11) & 0xFF);
        // Opaque everywhere, so the alpha-bounds measurement covers the whole frame and the assertion below
        // is about the view rather than about which pixels the pattern left transparent.
        for (var p = 3; p < bytes.Length; p += 4)
            bytes[p] = 0xFF;
        return bytes;
    }

    [Fact]
    public void BorrowedReadOnlyLease_CanBeViewedAndMeasured()
    {
        var bytes = Pattern();
        using var lease = PixelLease.Borrow(new ReadOnlyMemory<byte>(bytes));
        var view = new ReadOnlyPixelView(lease.Memory, 0, Width, Height, Width * 4, WorkingFormat.Rgba8);

        AnalysisOps.Psnr(view, view).ShouldBe(double.PositiveInfinity);
        AnalysisOps.Diff(view, view).MaxDifference.ShouldBe(0f);
        AnalysisOps.AlphaBounds(view).ShouldBe(new ImageRect(0, 0, Width, Height));
    }

    [Fact]
    public void WritableView_WidensWithoutCopying()
    {
        using var image = Image.Create(Width, Height, WorkingFormat.Rgba8);
        var writable = image[0].Pixels.View;
        ReadOnlyPixelView readOnly = writable;

        readOnly.Width.ShouldBe(Width);
        readOnly.RowBytes.ShouldBe(writable.RowBytes);

        // The widening is a pointer copy, not a buffer copy: a write through the writable view is visible
        // through the read-only one, and vice versa there is no way to write at all.
        writable.Row(1)[0] = 0xAB;
        readOnly.Row(1)[0].ShouldBe((byte)0xAB);
        readOnly.Span.SequenceEqual(writable.Span).ShouldBeTrue();
    }

    [Fact]
    public void ReadOnlyView_AdmitsExactlyTheGeometryTheWritableViewDoes()
    {
        var bytes = new byte[Width * Height * 4];
        var memory = new ReadOnlyMemory<byte>(bytes);

        // A stride below one row's pixels is refused by name, and so is a window that runs past the end.
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new ReadOnlyPixelView(memory, 0, Width, Height, Width * 4 - 1, WorkingFormat.Rgba8));
        Should.Throw<ArgumentException>(() =>
            new ReadOnlyPixelView(memory, 4, Width, Height, Width * 4, WorkingFormat.Rgba8));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new ReadOnlyPixelView(memory, 0, 0, Height, 4, WorkingFormat.Rgba8));

        // The writable view rejects the same three, which is the point of sharing one validator.
        var writable = new Memory<byte>(bytes);
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new PixelView(writable, 0, Width, Height, Width * 4 - 1, WorkingFormat.Rgba8));
        Should.Throw<ArgumentException>(() =>
            new PixelView(writable, 4, Width, Height, Width * 4, WorkingFormat.Rgba8));
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new PixelView(writable, 0, 0, Height, 4, WorkingFormat.Rgba8));
    }

    [Fact]
    public void Slice_KeepsTheStrideAndTheBytes()
    {
        var bytes = Pattern();
        var view = new ReadOnlyPixelView(new ReadOnlyMemory<byte>(bytes), 0, Width, Height, Width * 4,
            WorkingFormat.Rgba8);

        var sub = view.Slice(new ImageRect(2, 1, 3, 2));

        sub.Width.ShouldBe(3);
        sub.Height.ShouldBe(2);
        sub.Stride.ShouldBe(view.Stride);
        sub.Row(0).SequenceEqual(view.Row(1).Slice(2 * 4, 3 * 4)).ShouldBeTrue();
        sub.Row(1).SequenceEqual(view.Row(2).Slice(2 * 4, 3 * 4)).ShouldBeTrue();
    }

    [Fact]
    public void ReadOnlyBufferView_CannotWriteEvenWhenTheBufferCan()
    {
        using var buffer = WorkingBuffer.Rent(Width, Height, WorkingFormat.Rgba8);
        buffer.View.Span[0] = 0x11;

        // The same bytes, under a type that has no writable member at all.
        buffer.ReadOnlyView.Span[0].ShouldBe((byte)0x11);
        buffer.ReadOnlyView.Row(0)[0].ShouldBe((byte)0x11);
    }
}
