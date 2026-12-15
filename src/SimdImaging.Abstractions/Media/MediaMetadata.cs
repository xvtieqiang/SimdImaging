namespace SimdImaging.Abstractions;

/// <summary>
/// Opaque metadata blocks that travel with a surface. They are carried, never interpreted: an ICC profile is
/// colour semantics and lives on <see cref="MediaColorInfo.Icc"/>, not here.
/// </summary>
public readonly struct MediaMetadata : IEquatable<MediaMetadata>
{
    /// <summary>Creates a metadata carrier.</summary>
    public MediaMetadata(ReadOnlyMemory<byte> exif = default, ReadOnlyMemory<byte> xmp = default)
    {
        Exif = exif.IsEmpty ? default : new ReadOnlyMemory<byte>(exif.ToArray());
        Xmp = xmp.IsEmpty ? default : new ReadOnlyMemory<byte>(xmp.ToArray());
    }

    /// <summary>An EXIF block, exactly as the source carried it.</summary>
    public ReadOnlyMemory<byte> Exif { get; }

    /// <summary>An XMP packet, exactly as the source carried it.</summary>
    public ReadOnlyMemory<byte> Xmp { get; }

    /// <summary>True when neither block is present.</summary>
    public bool IsEmpty => Exif.Length == 0 && Xmp.Length == 0;

    /// <summary>Nothing carried.</summary>
    public static MediaMetadata Empty => default;

    /// <inheritdoc/>
    public bool Equals(MediaMetadata other) =>
        Exif.Span.SequenceEqual(other.Exif.Span) && Xmp.Span.SequenceEqual(other.Xmp.Span);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is MediaMetadata other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Exif.Length, Xmp.Length);

    /// <summary>Value equality.</summary>
    public static bool operator ==(MediaMetadata left, MediaMetadata right) => left.Equals(right);

    /// <summary>Value inequality.</summary>
    public static bool operator !=(MediaMetadata left, MediaMetadata right) => !left.Equals(right);

    /// <inheritdoc/>
    public override string ToString() => $"exif {Exif.Length} B, xmp {Xmp.Length} B";
}
