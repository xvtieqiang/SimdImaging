namespace SimdImaging.Abstractions;

/// <summary>Which representation an image's frames hold right now.
/// <para>
/// The two are not interchangeable and are not the same question as <see cref="WorkingFormat"/>: a working image
/// is RGBA samples in a format every kernel reads, and a native image is the layout the decoder produced
/// (packed or planar, its own depth and colour signalling) with nothing converted yet.
/// </para>
/// <para>
/// Native is opt-in at the entry, because converting is a decision with a cost and a loss, not a rule of the
/// door. An image that has not been asked to keep its native representation is a working image, exactly as
/// before.
/// </para>
/// </summary>
public enum ImageRepresentation : byte
{
    /// <summary>RGBA samples in <c>Image.Format</c>. Every operator reads this directly.</summary>
    Working = 0,

    /// <summary>The decoder's own layout, described by <c>Image.NativeFormat</c> and <c>Image.Surface</c>.
    /// The first read of <c>Pixels</c> converts it, and records what that conversion gave up.</summary>
    Native = 1,
}
