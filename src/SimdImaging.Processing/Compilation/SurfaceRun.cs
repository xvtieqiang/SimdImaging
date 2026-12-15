using SimdImaging.Abstractions;

namespace SimdImaging.Processing.Compilation;

/// <summary>One step of the surface run: what to run, what it produces, and how many bytes that takes.</summary>
internal readonly record struct SurfaceStepPlan(SurfaceStep Step, ImageDescriptor Descriptor, long Length,
    long ScratchBytes);

/// <summary>
/// The plan's native-surface prefix: the steps that run on the decoder's surface before the first pixel read,
/// what each of them produces, how many bytes each needs, and the import that follows.
/// <para>
/// These facts are produced together and consumed together — the entry runs <see cref="Steps"/>, the workspace
/// report charges their lengths, and the plan explanation renders the timeline — so each step carries its own
/// output rather than the plan holding parallel lists a caller could zip in the wrong order.
/// </para>
/// </summary>
internal sealed record SurfaceRun(
    IReadOnlyList<SurfaceStepPlan> Steps,
    long SourceLength,
    WorkingFormat? ImportTarget,
    string? ImportReason)
{
    /// <summary>No surface prefix and no import: the source is already a working buffer.</summary>
    internal static readonly SurfaceRun None = new([], 0, null, null);
}
