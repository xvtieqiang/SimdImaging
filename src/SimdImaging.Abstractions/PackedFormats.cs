namespace SimdImaging.Abstractions;

/// <summary>
/// The one table of packed pixel layouts this library reads and writes.
/// <para>
/// The list used to exist twice — once as the reader's component positions and once as the writer's supported
/// orders — and two copies of a list drift. A layout is described here once and both directions answer from it,
/// so "the importer accepts this but the exporter does not" is a decision in this file rather than an omission
/// somewhere else. A caller can ask the same question before building a surface.
/// </para>
/// </summary>
public static class PackedFormats
{
    /// <summary>
    /// Where the components of one packed pixel group sit: colour positions for an RGB or grey layout, or the
    /// luma and chroma positions for a 4:2:2 group, which covers two pixels.
    /// </summary>
    public readonly struct Layout
    {
        internal Layout(int red, int green, int blue, int alpha)
            : this(red, green, blue, alpha, false, 0, 0, 0)
        {
        }

        internal Layout(int luma, int cb, int cr)
            : this(0, 0, 0, -1, true, luma, cb, cr)
        {
        }

        private Layout(int red, int green, int blue, int alpha, bool isYuv422, int luma, int cb, int cr)
        {
            Red = red;
            Green = green;
            Blue = blue;
            Alpha = alpha;
            IsYuv422 = isYuv422;
            Luma = luma;
            Cb = cb;
            Cr = cr;
        }

        /// <summary>Position of red inside the group, or of the only sample of a grey layout.</summary>
        public int Red { get; }

        /// <summary>Position of green, or the same as <see cref="Red"/> for a grey layout.</summary>
        public int Green { get; }

        /// <summary>Position of blue, or the same as <see cref="Red"/> for a grey layout.</summary>
        public int Blue { get; }

        /// <summary>Position of alpha, or -1 when the layout has no alpha channel.</summary>
        public int Alpha { get; }

        /// <summary>True for a packed 4:2:2 group: two luma samples and one chroma pair covering two pixels.</summary>
        public bool IsYuv422 { get; }

        /// <summary>Position of the first luma sample of a 4:2:2 group.</summary>
        public int Luma { get; }

        /// <summary>Position of Cb in a 4:2:2 group.</summary>
        public int Cb { get; }

        /// <summary>Position of Cr in a 4:2:2 group.</summary>
        public int Cr { get; }
    }

    /// <summary>
    /// The layout <paramref name="format"/> describes, when this library knows it. Depth, alignment and byte
    /// order are not part of the answer: one depth rule applies to every layout.
    /// </summary>
    /// <param name="format">The layout to look up.</param>
    /// <param name="layout">Where the components sit, when the result is true.</param>
    public static bool TryGetLayout(PixelFormatDescriptor format, out Layout layout)
    {
        // One list. The orders appear here and nowhere else, so "the reader knows this layout" and "the writer
        // knows it" cannot drift apart the way two hand-maintained lists did.
        var found = format.Order switch
        {
            ComponentOrder.Gray => new Layout(0, 0, 0, -1),
            ComponentOrder.GrayAlpha => new Layout(0, 0, 0, 1),
            ComponentOrder.Rgb => new Layout(0, 1, 2, -1),
            ComponentOrder.Bgr => new Layout(2, 1, 0, -1),
            ComponentOrder.Rgba => new Layout(0, 1, 2, 3),
            ComponentOrder.Bgra => new Layout(2, 1, 0, 3),
            // YUY2 and Y210 are Y Cb Y Cr; UYVY is Cb Y Cr Y. Either way one group covers two pixels.
            ComponentOrder.Yuyv => new Layout(0, 1, 3),
            ComponentOrder.Uyvy => new Layout(1, 0, 2),
            _ => (Layout?)null,
        };
        layout = found ?? default;
        return found.HasValue;
    }

    /// <summary>
    /// True when the integer row converter can read <paramref name="format"/>: the layout is known and the
    /// samples are integers. Alpha semantics is not part of the answer — a premultiplied surface is refused by
    /// the boundary that knows the working core is straight, not by the converter, which only moves bytes.
    /// </summary>
    /// <param name="format">The source layout.</param>
    public static bool CanRead(PixelFormatDescriptor format) =>
        format.Sample is SampleType.UInt8 or SampleType.UInt16 && TryGetLayout(format, out _);

    /// <summary>
    /// True when the integer row writer can write <paramref name="format"/>. The writer takes a four-component
    /// working pixel and lays it out in this order, so every colour order qualifies and a 4:2:2 group — which
    /// needs its chroma averaged over two pixels first — does not. Alpha semantics is excluded for the same
    /// reason as <see cref="CanRead"/>.
    /// </summary>
    /// <param name="format">The destination layout.</param>
    public static bool CanWrite(PixelFormatDescriptor format) =>
        format.Sample is SampleType.UInt8 or SampleType.UInt16
        && TryGetLayout(format, out var layout) && !layout.IsYuv422;
}
