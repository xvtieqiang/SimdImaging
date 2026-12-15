using SimdImaging.Abstractions;

namespace SimdImaging.Processing.Internal;

/// <summary>Size a destination once, at the layer that owns it. The plan reserves it together with
/// the windows and scratch that overlap its lifetime.</summary>
internal static class TargetBuffer
{
    /// <summary>Bytes a <paramref name="width"/> × <paramref name="height"/> target at
    /// <paramref name="format"/> holds.</summary>
    internal static long Bytes(int width, int height, WorkingFormat format) =>
        checked((long)width * height * format.BytesPerPixel());
}
