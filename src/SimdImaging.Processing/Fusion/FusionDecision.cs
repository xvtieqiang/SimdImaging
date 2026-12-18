using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Fusion;

/// <summary>Default block candidates. The physical schedule binds the exact layout and owner count.</summary>
internal static class FusionDecision
{
    internal const int PointBandBytes = 192 * 1024;
    private const int PumpBlockBytes = 2 * 1024 * 1024;
    private const int FrameBlockBytes = 4 * 1024 * 1024;

    internal static int BlockRows(IReadOnlyList<PlanStep> steps, int first, int count, int width, int height,
        int bytesPerPixel, int degree, bool pumped) =>
        BlockRows(steps, first, count, width, height, bytesPerPixel, degree, pumped, out _);

    internal static int BlockRows(IReadOnlyList<PlanStep> steps, int first, int count, int width, int height,
        int bytesPerPixel, int degree, bool pumped, out int minimum)
    {
        var floor = 1;
        var independent = true;
        for (var i = first; i < first + count; i++)
        {
            var step = steps[i];
            floor = Math.Max(floor, step.Definition.MinBandRows);
            // Only whole-window adapters can redo vertical context. A ring retains its
            // horizontal results. Increasing its radius increases storage, not the block floor.
            if (step.Definition.Kernels.SeparableKernel is null && step.Definition.Into is null)
                floor = Math.Max(floor, ProcessingPlan.HaloFloor(step.HaloY, height));
            independent &= step.HaloX == 0 && step.HaloY == 0;
        }
        minimum = Math.Min(height, Math.Max(4, floor));
        var stride = checked(width * bytesPerPixel);
        if (independent && !pumped)
        {
            // Full rows use the output as one side of the ping-pong. Keep the other side cache-sized
            // and balance the work across owners, even when the image fits in a handful of windows.
            var limit = Math.Max(4, PointBandBytes / stride);
            var workers = Math.Min(RowParallel.ResolveDegree(degree), Math.Max(1, height / 4));
            var blocksPerOwner = 1 + (height - 1) / ((long)limit * workers);
            return (int)(1 + (height - 1) / (blocksPerOwner * workers));
        }
        // Limit the published payload by the existing pixel and byte budgets. Reserve shapes
        // (including support, tails and rings) are evaluated separately by RowChainGroup.Plan.
        // A frame chain owns its windows for the whole call, so the pixel-band cap that keeps a
        // published row block cache-sized applies to pumped sources only; frames trade a larger
        // window for fewer block dispatches and fewer vertical halo restarts.
        var payload = (pumped ? PumpBlockBytes : FrameBlockBytes) / stride;
        if (!independent && pumped) payload = Math.Min(payload, ProcessingPlan.DefaultBandPixels / width);
        var rows = Math.Max(4, Math.Min(Math.Min(256, height / 4), payload));
        return Math.Min(height, Math.Max(floor, rows));
    }
}
