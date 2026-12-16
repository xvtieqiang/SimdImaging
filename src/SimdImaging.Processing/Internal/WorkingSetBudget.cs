using SimdImaging.Abstractions;
using SimdImaging.Processing.Contracts;

namespace SimdImaging.Processing.Internal;

/// <summary>
/// The <see cref="ExecuteOptions.MaxWorkingBytes"/> rule, in one place: the two sequential-band executors and the
/// whole-image one must refuse the same plans for the same reasons, or a caller learns three different truths about
/// the same ceiling.
/// </summary>
internal static class WorkingSetBudget
{
    /// <summary>All fields refer to the same invocation. The shared and private maxima may come from
    /// different stages, so their sum cannot be used to reconstruct the active peak.</summary>
    internal readonly record struct Scratch(long PeakBytes, long PerWorker, long Shared, int Undeclared);

    internal static Scratch BindScratch(PlanStep step, int width, int height, int rows, WorkingFormat format,
        int workers, bool whole)
    {
        var workspace = step.Definition.Contract.Workspace;
        if (!workspace.IsDeclared) return new(0, 0, 0, 1);
        var shared = whole ? workspace.EstimateWholeImage(width, height, format)
            : workspace.WholeImageEstimate?.Invoke(width, height, height, format) ?? 0L;
        var local = whole ? workspace.EstimatePerWorkerScratch(width, height, rows, format)
            : workspace.EstimatePerWorker(width, height, rows, format);
        return new(checked(shared + local * workers), local, shared, 0);
    }

    /// <summary>Checks a measurement against <see cref="ExecuteOptions.MaxWorkingBytes"/>.</summary>
    internal static void Ensure(long estimate, int undeclared, int stepCount, ExecuteOptions options, string pathName)
    {
        if (options.MaxWorkingBytes <= 0)
            return;

        if (undeclared > 0 && !options.AllowUnestimatedScratch)
            throw new InvalidOperationException(
                $"{pathName} sets a {options.MaxWorkingBytes}-byte ceiling but {undeclared} of the {stepCount} "
                + "steps declare no scratch, so the estimate is a lower bound and cannot enforce that ceiling. "
                + "Declare the operator's scratch, raise the ceiling, drop it, or set "
                + "ExecuteOptions.AllowUnestimatedScratch to accept the lower bound.");

        if (estimate > options.MaxWorkingBytes)
            throw new InvalidOperationException(
                $"{pathName} would need an estimated peak of {estimate} bytes of working set, above the "
                + $"{options.MaxWorkingBytes}-byte ceiling in ExecuteOptions.MaxWorkingBytes.");
    }
}
