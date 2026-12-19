using SimdImaging.Abstractions;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Fusion;

/// <summary>Frame adapter for the row-chain engine shared with streaming and region inputs.</summary>
internal static class FusedExecutor
{
    internal static RowChainGroup.Layout Schedule(int width, int height, WorkingFormat format,
        IReadOnlyList<PlanStep> steps, int first, int count, int block, int degree) =>
        RowChainGroup.Plan(width, height, format, steps, first, count, block, degree);

    internal static WorkingBuffer ExecuteSegment(PixelView source, IReadOnlyList<PlanStep> steps, int first,
        int count, RowChainGroup.Layout layout, CancellationToken cancellation, IPixelPool? pool)
    {
        cancellation.ThrowIfCancellationRequested();
        var output = WorkingBuffer.Rent(source.Width, source.Height, source.Format, pool);
        try
        {
            using var group = new RowChainGroup(new RowChain.ViewInput(source), source, steps, first, count, source.Format,
                layout, 0, 0, source.Width, cancellation, pool);
            group.CopyFrame(output.View, source.Height);
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    internal static long EstimateSegmentBytes(PixelView source, IReadOnlyList<PlanStep> steps, int first,
        int count, int bandRows, int degree) => EstimateSegmentBytes(source.Width, source.Height, source.Format,
            steps, first, count, bandRows, degree);

    internal static long EstimateSegmentBytes(int width, int height, WorkingFormat format,
        IReadOnlyList<PlanStep> steps, int first, int count, int bandRows, int degree) =>
        checked((long)width * height * format.BytesPerPixel() + Schedule(width, height, format, steps, first, count, bandRows, degree).WindowBytes);
}
