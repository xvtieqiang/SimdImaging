using SimdImaging.Abstractions;

namespace SimdImaging.Processing.Contracts;

internal enum WorkKind : byte { Point, Dense, Separable, Sparse, Iterative, FootprintEstimate }

/// <summary>Per-output work in four-channel visit equivalents. Dependency radius specifies legality,
/// independently of the visits, channel count and iteration count used to estimate a schedule.</summary>
internal readonly record struct OperatorWork(WorkKind Kind, double Visits, bool UpperBound = false)
{
    internal static OperatorWork For(OpCategory category, PassModel pass, int x, int y)
    {
        if (category == OpCategory.Point || (x == 0 && y == 0)) return new(WorkKind.Point, 1);
        if (pass == PassModel.SeparableRows) return new(WorkKind.Separable, 2.0 * (x + (double)y + 1));
        return new(WorkKind.FootprintEstimate, (2.0 * x + 1) * (2.0 * y + 1));
    }

    // Richardson-Lucy uses three scalar channels, forward and adjoint convolutions, a ratio
    // and a correction per iteration. Quantized motion offsets may coincide, so length bounds
    // the number of sparse taps. Zero iterations only copies the input.
    internal static OperatorWork Deconvolution(int iterations, double visits, bool upperBound = false) =>
        iterations == 0 ? new(WorkKind.Point, 1) :
            new(WorkKind.Iterative, 0.75 * iterations * (2 * visits + 2), upperBound);
}
