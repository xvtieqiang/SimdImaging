namespace SimdImaging.Abstractions;

/// <summary>
/// A rectangle in the coordinate space of an <see cref="ImageDescriptor"/>.
/// <para>
/// This is the contract's own rectangle. The shipped surface still exposes the codec's <c>PixelRect</c> in
/// dozens of signatures, and replacing those would break the additive-only public-API rule; the two are
/// bridged by conversions in the facade. New types never take the codec's rectangle, so the contract itself
/// stays free of codec types.
/// </para>
/// </summary>
public readonly struct ImageRect : IEquatable<ImageRect>
{
    /// <summary>Creates a rectangle. Width and height may be zero; negative values are rejected.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A width or height is negative.</exception>
    public ImageRect(int x, int y, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    /// <summary>Left edge, in pixels.</summary>
    public int X { get; }

    /// <summary>Top edge, in pixels.</summary>
    public int Y { get; }

    /// <summary>Width, in pixels. May be zero.</summary>
    public int Width { get; }

    /// <summary>Height, in pixels. May be zero.</summary>
    public int Height { get; }

    /// <summary>Right edge, exclusive. Saturates rather than overflowing.</summary>
    public int Right => X > int.MaxValue - Width ? int.MaxValue : X + Width;

    /// <summary>Bottom edge, exclusive. Saturates rather than overflowing.</summary>
    public int Bottom => Y > int.MaxValue - Height ? int.MaxValue : Y + Height;

    /// <summary>True when the rectangle is empty or lies outside a surface of the given size.</summary>
    public bool IsEmpty => Width == 0 || Height == 0;

    /// <summary>True when every pixel of this rectangle lies inside a surface of <paramref name="width"/> by
    /// <paramref name="height"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A surface dimension is negative.</exception>
    public bool FitsIn(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        return X >= 0 && Y >= 0 && (long)X + Width <= width && (long)Y + Height <= height;
    }

    /// <inheritdoc/>
    public bool Equals(ImageRect other) => X == other.X && Y == other.Y && Width == other.Width && Height == other.Height;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is ImageRect other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(X, Y, Width, Height);

    /// <summary>Value equality.</summary>
    public static bool operator ==(ImageRect left, ImageRect right) => left.Equals(right);

    /// <summary>Value inequality.</summary>
    public static bool operator !=(ImageRect left, ImageRect right) => !left.Equals(right);

    /// <inheritdoc/>
    public override string ToString() => $"{X},{Y} {Width}x{Height}";
}
