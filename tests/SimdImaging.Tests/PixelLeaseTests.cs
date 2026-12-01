using System.Buffers;

namespace SimdImaging.Tests;

/// <summary>
/// Lifetime is the part a bare <c>Span</c> cannot express. These tests pin the three properties that make the
/// contract safe: a borrowed lease never releases the caller's memory, an owned lease releases it exactly once,
/// and every access through a disposed lease throws instead of reading memory that may have been reused.
/// </summary>
public class PixelLeaseTests
{
    private sealed class TrackingOwner(byte[] buffer) : IMemoryOwner<byte>
    {
        public int DisposeCount { get; private set; }

        public Memory<byte> Memory => buffer;

        public void Dispose() => DisposeCount++;
    }

    private static ImageDescriptor PackedRgba(int w, int h) => new(
        w, h, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
        [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, w, h)],
        MediaColorInfo.AssumedSrgb);

    [Fact]
    public void BorrowedReadOnly_RefusesWritesAndNeverReleases()
    {
        var memory = new byte[4 * 4 * 4];
        using var lease = PixelLease.Borrow((ReadOnlyMemory<byte>)memory);

        lease.Ownership.ShouldBe(PixelOwnership.Borrowed);
        lease.Access.ShouldBe(PixelAccess.Read);
        lease.Length.ShouldBe(memory.Length);
        lease.Memory.Length.ShouldBe(memory.Length);
        Should.Throw<InvalidOperationException>(() => _ = lease.WritableMemory);
    }

    [Fact]
    public void BorrowedWritable_AllowsWrites()
    {
        var memory = new byte[16];
        using var lease = PixelLease.Borrow((Memory<byte>)memory);
        lease.Access.ShouldBe(PixelAccess.Write);
        lease.WritableMemory.Span[0] = 7;
        memory[0].ShouldBe((byte)7);
    }

    [Fact]
    public void DisposedLease_ThrowsOnAccessButStillReportsItsLength()
    {
        var lease = PixelLease.Borrow((ReadOnlyMemory<byte>)new byte[16]);
        lease.Dispose();

        lease.IsValid.ShouldBeFalse();
        lease.Length.ShouldBe(16);
        Should.Throw<ObjectDisposedException>(() => _ = lease.Memory);
    }

    [Fact]
    public void DisposingTwice_IsHarmless()
    {
        var owner = new TrackingOwner(new byte[16]);
        var lease = PixelLease.Own(owner);
        lease.Dispose();
        lease.Dispose();
        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void OwnedLease_ReleasesItsOwner()
    {
        var owner = new TrackingOwner(new byte[64]);
        var lease = PixelLease.Own(owner);
        owner.DisposeCount.ShouldBe(0);
        lease.Dispose();
        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void Surface_RejectsAPlaneThatReachesPastTheLease()
    {
        // 4x4 RGBA8 needs 64 B; the lease has 32.
        var lease = PixelLease.Borrow((ReadOnlyMemory<byte>)new byte[32]);
        Should.Throw<ArgumentException>(() => PixelSurface.Create(PackedRgba(4, 4), lease))
            .Message.ShouldContain("needs 64 B");
    }

    [Fact]
    public void Surface_InvalidatesEveryPlaneWhenDisposed()
    {
        var surface = PixelSurface.Create(PackedRgba(4, 4), PixelLease.Own(new TrackingOwner(new byte[64])));
        var plane = surface.Planes[0];
        plane.Row(0).Length.ShouldBe(16);
        plane.IsValid.ShouldBeTrue();

        surface.Dispose();

        plane.IsValid.ShouldBeFalse();
        Should.Throw<ObjectDisposedException>(() => _ = plane.Row(0));
    }

    [Fact]
    public void PlanesSharingOneLease_ReleaseTheOwnerOnce()
    {
        var y = PixelFormatDescriptor.YCbCr(8);
        var descriptor = new ImageDescriptor(8, 6, ImageLayout.Planar, y,
            [
                new PlaneDescriptor(PlaneRole.Luma, y, 8, 6),
                new PlaneDescriptor(PlaneRole.ChromaCb, y, 4, 3, subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, y, 4, 3, subsamplingX: 2, subsamplingY: 2),
            ], MediaColorInfo.Unknown);

        // 8x6 luma + two 4x3 chroma planes = 48 + 12 + 12 bytes.
        var owner = new TrackingOwner(new byte[72]);
        var surface = PixelSurface.Create(descriptor, PixelLease.Own(owner));

        surface.Planes[0].Row(5).Length.ShouldBe(8);
        surface.Planes[1].Row(2).Length.ShouldBe(4);
        surface.Planes.Count.ShouldBe(3);

        surface.Dispose();
        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void StridedPlane_AddressesRowsWithoutReadingPadding()
    {
        // 4x2 RGBA8 with a 24-byte stride: 16 payload + 8 padding per row.
        var memory = new byte[24 * 2];
        var plane = new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 4, 2, rowStride: 24);
        var surface = PixelSurface.Create(
            new ImageDescriptor(4, 2, ImageLayout.Packed, PixelFormatDescriptor.Rgba8, [plane],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Borrow((Memory<byte>)memory));

        surface.Planes[0].Row(0).Length.ShouldBe(16);
        surface.Planes[0].Row(1).Length.ShouldBe(16);
        plane.RequiredLength.ShouldBe(40);
    }

    [Fact]
    public void PlaneRow_OutsideTheHeight_Throws()
    {
        var surface = PixelSurface.Create(PackedRgba(2, 2), PixelLease.Own(new TrackingOwner(new byte[16])));
        Should.Throw<ArgumentOutOfRangeException>(() => _ = surface.Planes[0].Row(2));
        Should.Throw<ArgumentOutOfRangeException>(() => _ = surface.Planes[0].Row(-1));
        surface.Dispose();
    }
}
