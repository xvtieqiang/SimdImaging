using System.Globalization;

namespace SimdImaging.Comparison;

/// <summary>
/// The image sizes this harness treats as a set, so a mode can be run across a matrix instead of one WxH at a time.
/// </summary>
/// <remarks>
/// <para>
/// Standard sizes alone are a biased sample: 1920×1080 splits into bands the pixel budget happens to like, and every
/// reporting size is a clean video format. A non-standard size at the same scale asks a different question — does the
/// band arithmetic hold when the height is prime, when it is one row short of a boundary, when the aspect ratio is
/// outside anything a codec produces.
/// </para>
/// <para>
/// Kept short on purpose. Each size runs 36 chains twice plus warm-up, so a five-size group is already several
/// minutes; a group of nineteen took over half an hour and was abandoned. Four shapes per group is enough to see
/// whether a defect is shape-specific, and short enough that the run actually happens.
/// </para>
/// </remarks>
internal static class Sizes
{
    /// <summary>Named groups, each a list of (Width, Height) pairs.</summary>
    internal static readonly Dictionary<string, (int W, int H)[]> Groups = new(StringComparer.OrdinalIgnoreCase)
    {
        // The shapes the reports have always used, kept as the reference column.
        ["standard"] =
        [
            (1920, 1080), (3840, 2160),
        ],

        // Medium and large panels that are not video formats. 4:3 and 5:3 stress the band loop at a size where
        // memory traffic dominates, without the extreme cost of 8K.
        ["real"] =
        [
            (1366, 768),    // 1.05 MPix, the most common laptop panel
            (2048, 1536),   // 3.15 MPix, 4:3
            (2880, 1800),   // 5.18 MPix, 16:10
            (3200, 1800),   // 5.76 MPix, 5:3
        ],

        // Wide and tall, both at ~2-5 MPix: the aspect ratios a codec never produces.
        ["shape"] =
        [
            (3440, 1440),   // 4.95 MPix, 21:9 ultrawide
            (1170, 2532),   // 2.96 MPix, 9:19.5 phone portrait
            (4000, 200),    // 0.80 MPix, 20:1: one band, most workers idle
            (200, 4000),    // 0.80 MPix, 1:20: the same area as many thin bands
        ],

        // Awkward numbers at scale: primes and band-boundary neighbours, where an off-by-one becomes a wrong row.
        ["odd"] =
        [
            (997, 733),     // 0.73 MPix, both prime
            (1919, 1079),   // 2.07 MPix, one under 1080p in both directions
            (2047, 1151),   // 2.36 MPix, one under 2048x1152
            (2999, 1999),   // 6.00 MPix, both prime, near 3:2
        ],

        // Small enough that fixed per-call cost dominates. Kept apart so it never pollutes the memory conclusions.
        ["tiny"] =
        [
            (16, 16), (256, 144), (854, 480),
        ],

        // The default non-standard sweep: real panels, shapes, and odd numbers. What "run the non-standard sizes"
        // means unless a caller asks for one group specifically.
        ["nonstandard"] = [],

        // Every group, de-duplicated.
        ["all"] = [],
    };

    /// <summary>Expands a group name, or parses a single <c>WxH</c> into a one-element set.</summary>
    /// <param name="spec">A group name or <c>WxH</c>.</param>
    /// <returns>The sizes to run, in the order given.</returns>
    internal static (int W, int H)[] Resolve(string spec)
    {
        if (Groups.TryGetValue(spec, out var group))
        {
            if (spec.Equals("all", StringComparison.OrdinalIgnoreCase))
                return All();
            if (spec.Equals("nonstandard", StringComparison.OrdinalIgnoreCase))
                return NonStandard();
            return group;
        }

        var parts = spec.Split('x');
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var w)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)
            && w > 0 && h > 0)
            return [(w, h)];

        throw new ArgumentException(
            $"'{spec}' is neither a size (WxH) nor one of: {string.Join(", ", Groups.Keys)}");
    }

    private static (int W, int H)[] All()
    {
        var seen = new HashSet<(int, int)>();
        var list = new List<(int, int)>();
        foreach (var key in new[] { "standard", "real", "shape", "odd", "tiny" })
            foreach (var size in Groups[key])
                if (seen.Add(size))
                    list.Add(size);

        return list.ToArray();
    }

    /// <summary>The default non-standard sweep: real panels, extreme shapes, and awkward numbers.</summary>
    private static (int W, int H)[] NonStandard()
    {
        var seen = new HashSet<(int, int)>();
        var list = new List<(int, int)>();
        foreach (var key in new[] { "real", "shape", "odd" })
            foreach (var size in Groups[key])
                if (seen.Add(size))
                    list.Add(size);

        return list.ToArray();
    }
}
