using SimdImaging.Abstractions;

namespace SimdImaging;

/// <summary>
/// What <see cref="Image.FromSurface"/> produces beyond the pixels themselves: the working format, where its
/// buffer comes from, what the conversion may lose, and any metadata to attach.
/// </summary>
public sealed record SurfaceImportOptions
{
    /// <summary>Defaults: Rgba8 from the shared pool, strict loss policy, the surface's own metadata.</summary>
    public static SurfaceImportOptions Default { get; } = new();

    /// <summary>The working format to convert into. Rgba8 or Rgba16; float is refused, because there is no
    /// tone policy at this boundary.</summary>
    public WorkingFormat Format { get; init; } = WorkingFormat.Rgba8;

    /// <summary>Where the working buffer is rented from; null uses the shared pool.</summary>
    public IPixelPool? Pool { get; init; }

    /// <summary>What the conversion is allowed to lose. Strict by default: a surface with more valid bits than
    /// the destination can hold is refused unless <see cref="ConversionPolicy.AllowBitDepthReduction"/> is set,
    /// and the loss is still recorded on <see cref="Image.Conversion"/>.</summary>
    public ConversionPolicy Conversion { get; init; } = ConversionPolicy.Strict;

    /// <summary>Metadata to attach instead of the surface's own blocks. Null passes the surface's through.</summary>
    public MediaMetadata? Metadata { get; init; }
}
