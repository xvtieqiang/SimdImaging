using SimdImaging.Abstractions;
namespace SimdImaging.Tests;

/// <summary>
/// The contract's own rectangle. It exists because the shipped surface already exposes the codec's
/// <c>ImageRect</c> in dozens of signatures; new types must not add more of it.
/// </summary>
public class ImageRectTests
{
    [Fact]
    public void Constructor_NegativeSize_Throws()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageRect(0, 0, -1, 4));
        Should.Throw<ArgumentOutOfRangeException>(() => new ImageRect(0, 0, 4, -1));
    }

    [Fact]
    public void Constructor_ZeroSize_IsAllowedAndEmpty()
    {
        var rect = new ImageRect(3, 4, 0, 0);
        rect.IsEmpty.ShouldBeTrue();
        rect.FitsIn(10, 10).ShouldBeTrue();
    }

    [Theory]
    [InlineData(0, 0, 10, 10, true)]
    [InlineData(0, 0, 11, 10, false)]
    [InlineData(5, 5, 5, 5, true)]
    [InlineData(6, 5, 5, 5, false)]
    [InlineData(-1, 0, 2, 2, false)]
    public void FitsIn_ComparesAgainstTheSurface(int x, int y, int w, int h, bool expected) =>
        new ImageRect(x, y, w, h).FitsIn(10, 10).ShouldBe(expected);

    [Fact]
    public void Edges_SaturateInsteadOfOverflowing()
    {
        var rect = new ImageRect(int.MaxValue - 1, int.MaxValue - 1, 10, 10);
        rect.Right.ShouldBe(int.MaxValue);
        rect.Bottom.ShouldBe(int.MaxValue);
    }

    [Fact]
    public void Equality_IsByValue()
    {
        new ImageRect(1, 2, 3, 4).ShouldBe(new ImageRect(1, 2, 3, 4));
        (new ImageRect(1, 2, 3, 4) == new ImageRect(1, 2, 3, 5)).ShouldBeFalse();
    }
}
