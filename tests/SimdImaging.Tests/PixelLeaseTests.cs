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

    /// <summary>8x6 planar 4:2:0 whose three planes are at different offsets with row padding between them.</summary>
    private static ImageDescriptor Planar420Strided()
    {
        var y = PixelFormatDescriptor.YCbCr(8);
        return new ImageDescriptor(8, 6, ImageLayout.Planar, y,
            [
                new PlaneDescriptor(PlaneRole.Luma, y, 8, 6, offset: 0, rowStride: 10),
                new PlaneDescriptor(PlaneRole.ChromaCb, y, 4, 3, offset: 64, rowStride: 6,
                    subsamplingX: 2, subsamplingY: 2),
                new PlaneDescriptor(PlaneRole.ChromaCr, y, 4, 3, offset: 96, rowStride: 6,
                    subsamplingX: 2, subsamplingY: 2),
            ], MediaColorInfo.Unknown);
    }

    [Fact]
    public void NonCpuMemory_IsRefusedAtTheSurfaceBoundary()
    {
        // The only kind that exists is Cpu; anything else is a memory the process cannot address, and a surface
        // is a CPU view. The refusal lives here so a future hardware-frame path has one place to plug into.
        using var lease = PixelLease.Borrow((Memory<byte>)new byte[16], kind: (PixelMemoryKind)99);
        lease.Kind.ShouldBe((PixelMemoryKind)99);

        var descriptor = new ImageDescriptor(
            2, 2, ImageLayout.Packed, PixelFormatDescriptor.Rgba8,
            [new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 2, 2)],
            MediaColorInfo.AssumedSrgb);

        Should.Throw<NotSupportedException>(() => PixelSurface.Create(descriptor, lease))
            .Message.ShouldContain("no CPU addressable view");
    }

    [Fact]
    public void DefaultKind_IsCpu()
    {
        using var lease = PixelLease.Borrow((Memory<byte>)new byte[4]);
        lease.Kind.ShouldBe(PixelMemoryKind.Cpu);
    }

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

    [Fact]
    public void NonZeroPlaneOffset_AddressesTheRightBytes()
    {
        var memory = new byte[8];
        memory[4] = 9;
        memory[5] = 8;
        memory[6] = 7;
        memory[7] = 6;
        var plane = new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 1, 1, offset: 4);
        var surface = PixelSurface.Create(
            new ImageDescriptor(1, 1, ImageLayout.Packed, PixelFormatDescriptor.Rgba8, [plane],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Borrow((ReadOnlyMemory<byte>)memory));

        surface.Planes[0].Row(0).ToArray().ShouldBe(new byte[] { 9, 8, 7, 6 });
        surface.Dispose();
    }

    [Fact]
    public void PlaneOffsetPastTheLease_IsRejected()
    {
        var plane = new PlaneDescriptor(PlaneRole.Color, PixelFormatDescriptor.Rgba8, 1, 1, offset: 8);
        Should.Throw<ArgumentException>(() => PixelSurface.Create(
            new ImageDescriptor(1, 1, ImageLayout.Packed, PixelFormatDescriptor.Rgba8, [plane],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Borrow((ReadOnlyMemory<byte>)new byte[8]))).Message.ShouldContain("needs 12 B");
    }

    [Fact]
    public async Task DisposeAsync_InvalidatesTheLeaseAndReleasesOnce()
    {
        var owner = new TrackingOwner(new byte[16]);
        var lease = PixelLease.Own(owner);

        await lease.DisposeAsync();

        lease.IsValid.ShouldBeFalse();
        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task Lease_StaysValidAcrossAnAwaitUntilDisposed()
    {
        var memory = new byte[16];
        await using (var lease = PixelLease.Borrow((Memory<byte>)memory))
        {
            await Task.Yield();
            lease.IsValid.ShouldBeTrue();
            lease.WritableMemory.Span[0] = 3;
            memory[0].ShouldBe((byte)3);
        }
    }

    [Fact]
    public async Task CancelledAsyncWork_StillReleasesTheLease()
    {
        var owner = new TrackingOwner(new byte[16]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await using var lease = PixelLease.Own(owner);
            await Task.Delay(1, cts.Token);
        });

        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public async Task AwaitUsingSurface_DisposesTheLease()
    {
        var owner = new TrackingOwner(new byte[64]);
        await using (var surface = PixelSurface.Create(PackedRgba(4, 4), PixelLease.Own(owner)))
        {
            surface.IsValid.ShouldBeTrue();
            surface.Planes[0].Row(0).Length.ShouldBe(16);
        }

        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void NonContiguousPlanes_AreAddressedAtTheirOwnOffsetsAndStrides()
    {
        // Luma rows are 8 bytes of payload every 10 (2 padding); chroma starts at 64 and 96.
        var memory = new byte[112];
        memory[0] = 0x10;
        memory[10] = 0x11;   // luma row 1, after the padding at 8..9
        memory[64] = 0xC0;   // Cb origin
        memory[96] = 0xCA;   // Cr origin
        memory[58] = 0xFF;   // padding after luma must never be read as a pixel

        var surface = PixelSurface.Create(Planar420Strided(), PixelLease.Borrow((Memory<byte>)memory));

        surface.Planes[0].Row(0)[0].ShouldBe((byte)0x10);
        surface.Planes[0].Row(1)[0].ShouldBe((byte)0x11);
        surface.Planes[1].Row(0)[0].ShouldBe((byte)0xC0);
        surface.Planes[2].Row(0)[0].ShouldBe((byte)0xCA);
        surface.Planes[0].Row(0).Length.ShouldBe(8);
        surface.Planes[1].Row(0).Length.ShouldBe(4);
        surface.Dispose();
    }

    [Fact]
    public async Task SharedOwnerPlanes_StayValidAcrossAwaitAndInvalidateTogether()
    {
        var owner = new TrackingOwner(new byte[112]);
        var surface = PixelSurface.Create(Planar420Strided(), PixelLease.Own(owner));
        var luma = surface.Planes[0];
        var cb = surface.Planes[1];

        await Task.Yield();
        luma.IsValid.ShouldBeTrue();
        cb.IsValid.ShouldBeTrue();

        await surface.DisposeAsync();

        luma.IsValid.ShouldBeFalse();
        cb.IsValid.ShouldBeFalse();
        owner.DisposeCount.ShouldBe(1);
    }

    [Fact]
    public void RepeatedSurfaceLifecycle_ReleasesEachOwnerExactlyOnce()
    {
        // Long-running continuous processing: a surface is created and dropped many times, and every owner
        // must be released exactly once — a double release or a leak shows up as a wrong count.
        const int rounds = 2000;
        for (var i = 0; i < rounds; i++)
        {
            var owner = new TrackingOwner(new byte[64]);
            var surface = PixelSurface.Create(PackedRgba(4, 4), PixelLease.Own(owner));
            surface.Planes[0].Row(0).Length.ShouldBe(16);
            surface.Dispose();
            owner.DisposeCount.ShouldBe(1);
        }
    }
}
