using System.Buffers;
using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// Copy accounting for the boundary paths, pinned structurally: how many buffers a conversion rents, and
/// therefore how many passes it makes. P3 asks for "数据复制量" and P1 asks that the plain RGB path have no
/// unnecessary copy; both are answerable without instrumenting the inner loops, because one rent per buffer is
/// the only place a copy can happen.
/// </summary>
public class TransferCostTests
{
    /// <summary>Counts rents and delegates to the shared pool, so a test can assert the pass count.</summary>
    private sealed class CountingPool : IPixelPool
    {
        private readonly ArrayPool<byte> _inner = ArrayPool<byte>.Shared;

        public int RentCalls { get; private set; }

        public List<int> Sizes { get; } = [];

        public IMemoryOwner<byte> Rent(int length)
        {
            RentCalls++;
            Sizes.Add(length);
            return new Owner(_inner, _inner.Rent(length));
        }

        private sealed class Owner(ArrayPool<byte> pool, byte[] array) : IMemoryOwner<byte>
        {
            private byte[]? _array = array;

            public Memory<byte> Memory => _array ?? throw new ObjectDisposedException(nameof(Owner));

            public void Dispose()
            {
                var array = Interlocked.Exchange(ref _array, null);
                if (array is not null)
                    pool.Return(array);
            }
        }
    }

    private static PixelSurface Packed(int width, int height, PixelFormatDescriptor format, byte[] bytes) =>
        PixelSurface.Create(
            new ImageDescriptor(width, height, ImageLayout.Packed, format,
                [new PlaneDescriptor(PlaneRole.Color, format, width, height)],
                MediaColorInfo.AssumedSrgb),
            PixelLease.Borrow((Memory<byte>)bytes));

    private static MediaColorInfo YuvColor => new(
        ColorSignalling.Signalled, MediaColorPrimaries.Bt709, SampleTransferCurve.Srgb,
        MediaMatrixCoefficients.Bt709, fullRange: true);

    private static PixelSurface Planar(int width, int height, int validBits, byte[] bytes)
    {
        var luma = PixelFormatDescriptor.YCbCr(validBits);
        var chromaWidth = width / 2;
        var chromaHeight = height / 2;
        var lumaSamples = width * height;
        var chromaSamples = chromaWidth * chromaHeight;
        return PixelSurface.Create(
            new ImageDescriptor(width, height, ImageLayout.Planar, luma,
                [
                    new PlaneDescriptor(PlaneRole.Luma, luma, width, height),
                    new PlaneDescriptor(PlaneRole.ChromaCb, luma, chromaWidth, chromaHeight,
                        offset: lumaSamples * 2, subsamplingX: 2, subsamplingY: 2),
                    new PlaneDescriptor(PlaneRole.ChromaCr, luma, chromaWidth, chromaHeight,
                        offset: (lumaSamples + chromaSamples) * 2, subsamplingX: 2, subsamplingY: 2),
                ],
                YuvColor),
            PixelLease.Borrow((Memory<byte>)bytes));
    }

    [Fact]
    public void PackedRgba8Import_RentsExactlyOneBuffer()
    {
        // One rent = one destination = one copy. A second rent here would mean the RGB path copies twice for no
        // reason, which is the regression P1 names explicitly.
        var bytes = new byte[8 * 6 * 4];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(i * 7 + 3);
        using var surface = Packed(8, 6, PixelFormatDescriptor.Rgba8, bytes);
        var pool = new CountingPool();

        using var image = Image.FromSurface(surface, new SurfaceImportOptions { Pool = pool });

        pool.RentCalls.ShouldBe(1);
        pool.Sizes[0].ShouldBe(8 * 6 * 4);
        image.WritablePixels.ToArray().ShouldBe(bytes);
    }

    [Fact]
    public void PlanarTenBitImport_RentsOnlyTheDestination()
    {
        // 10-bit planar arrives in 16-bit containers, so there is no widening pass: the converter reads the
        // plane in place and writes the destination once.
        var bytes = new byte[(8 * 6 + 2 * 4 * 3) * 2];
        using var surface = Planar(8, 6, validBits: 10, bytes);
        var pool = new CountingPool();

        // Rgba16 destination: ten bits fit, so the only loss is the chroma resample and no narrowing is asked for.
        using var image = Image.FromSurface(surface, new SurfaceImportOptions
        {
            Pool = pool,
            Format = WorkingFormat.Rgba16,
            Conversion = ConversionPolicy.AllowChromaResample,
        });

        pool.RentCalls.ShouldBe(1);
    }

    [Fact]
    public void PlanarEightBitImport_RentsTheWideningScratchAndTheDestination()
    {
        // 8-bit planar must be widened to 16-bit samples before the shared YUV converter sees it, so exactly two
        // buffers exist: the scratch and the output. Any more is a second conversion pass.
        var luma = PixelFormatDescriptor.YCbCr(8);
        var bytes = new byte[8 * 6 + 2 * 4 * 3];
        using var surface = PixelSurface.Create(
            new ImageDescriptor(8, 6, ImageLayout.Planar, luma,
                [
                    new PlaneDescriptor(PlaneRole.Luma, luma, 8, 6),
                    new PlaneDescriptor(PlaneRole.ChromaCb, luma, 4, 3, offset: 48, subsamplingX: 2, subsamplingY: 2),
                    new PlaneDescriptor(PlaneRole.ChromaCr, luma, 4, 3, offset: 60, subsamplingX: 2, subsamplingY: 2),
                ],
                YuvColor),
            PixelLease.Borrow((Memory<byte>)bytes));
        var pool = new CountingPool();

        using var image = Image.FromSurface(surface,
            new SurfaceImportOptions { Pool = pool, Conversion = ConversionPolicy.AllowChromaResample });

        pool.RentCalls.ShouldBe(2);
    }

    [Fact]
    public void Export_RentsNothing()
    {
        using var image = Image.Create(8, 6, WorkingFormat.Rgba8);
        var bytes = new byte[8 * 6 * 4];
        using var surface = Packed(8, 6, PixelFormatDescriptor.Rgba8, bytes);
        var pool = new CountingPool();

        image.CopyTo(surface);

        // Export writes into the caller's surface; it has nowhere to rent from and nothing to allocate.
        pool.RentCalls.ShouldBe(0);
    }
}
