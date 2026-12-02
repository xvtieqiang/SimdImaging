using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// A 10-bit sample held in a 16-bit word is 0..1023. The codec's generic 16→8 path takes the high byte, which
/// maps that range to 0..3 — a nearly black image rather than a narrowed one. Authorised narrowing therefore
/// rescales by the source's real valid bits, and unauthorised narrowing is refused.
/// </summary>
public class NarrowDepthTests
{
    [Fact]
    public void DefaultLoadPolicy_StrictRefusesLoss() =>
        LoadOptions.Default.Conversion.ShouldBe(ConversionPolicy.Strict);

    [Theory]
    [InlineData(10, 1023, 255)]
    [InlineData(10, 0, 0)]
    [InlineData(10, 512, 128)]
    [InlineData(12, 4095, 255)]
    [InlineData(12, 2048, 128)]
    [InlineData(8, 255, 255)]
    public void RescaleNarrow_UsesTheValidBitsNotTheContainer(int validBits, ushort input, byte expected)
    {
        var destination = new byte[1];
        ImageImporter.RescaleNarrow([input], destination, validBits);
        destination[0].ShouldBe(expected);
    }

    [Fact]
    public void RescaleNarrow_EndpointsAreExact()
    {
        var source = new ushort[] { 0, 1023, 512, 256 };
        var destination = new byte[source.Length];
        ImageImporter.RescaleNarrow(source, destination, 10);

        destination.ShouldBe(new byte[] { 0, 255, 128, 64 });
        (1023 >> 8).ShouldBe((byte)3, "this is the codec's high-byte result we deliberately avoid");
    }

    [Fact]
    public void RescaleNarrow_InvalidDepth_IsRejected()
    {
        var destination = new byte[1];
        Should.Throw<ArgumentOutOfRangeException>(() => ImageImporter.RescaleNarrow([1], destination, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => ImageImporter.RescaleNarrow([1], destination, 17));
    }

    [Fact]
    public void RescaleNarrow_ShortDestination_IsRejected()
    {
        var destination = Array.Empty<byte>();
        Should.Throw<ArgumentException>(() => ImageImporter.RescaleNarrow([1], destination, 10));
    }
}
