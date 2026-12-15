using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;
using SimdImaging.Processing.Fusion;

namespace SimdImaging.Processing.Compilation;

/// <summary>One engine-managed term of a workspace estimate.</summary>
internal enum WorkspaceTermKind : byte
{
    Source = 0,
    Destination = 1,
    Window = 2,
    PerWorkerScratch = 3,
    WholeImageScratch = 4,
    ResizeRing = 5,
    ResizeStaging = 6,
    ResizeBatch = 7,
    ResizeWorkerRows = 8,
    ResizeSourceRow = 9,
    FormatStep = 10,
    GeometryScratch = 11,
    SectionTransition = 12,
    ResizeWorkerTapScratch = 13,
    FormatScratch = 14,
    OperatorScratchPeak = 15,
    CopyBuffer = 16,
    GeometryRowScratch = 17,
    SurfaceFrame = 18,
}

internal readonly record struct WorkspaceTerm(WorkspaceTermKind Kind, long Bytes, string Note);

/// <summary>Memory the engine does not own and therefore cannot budget.</summary>
internal readonly record struct UnmanagedTerm(string Name, string Note);

/// <summary>
/// The physical plan's live-set bound and its exclusions. Compilation, admission, reservation and reporting
/// share this result. Sequential peaks cannot be recovered by adding the diagnostic terms together.
/// </summary>
internal sealed class WorkspacePlan
{
    internal WorkspacePlan(IReadOnlyList<WorkspaceTerm> terms, IReadOnlyList<UnmanagedTerm> unmanaged,
        int undeclaredSteps, long? boundedBytes = null, int? peakStep = null)
    {
        Terms = Array.AsReadOnly(terms.ToArray());
        Unmanaged = Array.AsReadOnly(unmanaged.ToArray());
        UndeclaredSteps = undeclaredSteps;
        PeakStep = peakStep;
        BoundedBytes = boundedBytes ?? terms.Sum(term => term.Bytes);
    }

    internal IReadOnlyList<WorkspaceTerm> Terms { get; }

    internal IReadOnlyList<UnmanagedTerm> Unmanaged { get; }

    /// <summary>
    /// Backend-specific upper bound. Frame plans use the largest sequential section peak; Region and Tile include
    /// their target, windows and one operator-scratch peak; Stream sums the simultaneously resident pull stages.
    /// Terms remain a diagnostic breakdown and are not necessarily additive for Frame.
    /// </summary>
    internal long BoundedBytes { get; }
    internal int? PeakStep { get; }

    /// <summary>Reserve before an adapter rents or imports pixels. The child receives only the budget
    /// remaining after adapter-owned storage and never charges the same account again.</summary>
    internal IDisposable? Reserve(ExecuteOptions options, string name, out ExecuteOptions inner, long extraBytes = 0)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        var total = checked(BoundedBytes + extraBytes);
        if (options.MaxWorkingBytes > 0 && total > options.MaxWorkingBytes)
            throw new InvalidOperationException(
                $"{name} needs {total} bytes, above ExecuteOptions.MaxWorkingBytes = {options.MaxWorkingBytes}.");
        inner = options.Workspace is null && extraBytes == 0 ? options : options with
        {
            Workspace = null,
            MaxWorkingBytes = options.MaxWorkingBytes > 0 ? options.MaxWorkingBytes - extraBytes : 0,
        };
        return options.Workspace?.Reserve(total, name);
    }

    internal void Ensure(PipelineRecipe recipe, ExecuteOptions options)
    {
        if (options.MaxWorkingBytes <= 0) return;
        var reason = "The plan";
        if (PeakStep is { } index && BoundedBytes > options.MaxWorkingBytes)
        {
            var step = recipe.Steps[index];
            var kind = step is GeometryStep ? "geometry step" : step is OperatorStep op &&
                op.Operator.Contract.Output.Format is not null ? "format step" : "operator run";
            reason = $"The {kind} '{step.Name}'";
        }
        WorkingSetBudget.Ensure(BoundedBytes, UndeclaredSteps, recipe.Count, options, reason);
    }

    /// <summary>Steps whose operator declared no workspace: the figure is then a lower bound.</summary>
    internal int UndeclaredSteps { get; }

    internal bool IsLowerBound => UndeclaredSteps > 0;
}

/// <summary>
/// The native-surface prefix the compiler planned: the bytes each step produces, the decoder's own footprint, and
/// whether an import follows. It is what lets the frame estimate charge the surface that is resident before any
/// working frame exists.
/// </summary>
internal readonly record struct SurfacePrefix(IReadOnlyList<SurfaceStepPlan> Steps, long SourceLength, bool Imports)
{
    internal static readonly SurfacePrefix None = new([], 0, false);
}

/// <summary>Account for live allocations in the bound layout without scheduling any kernels.</summary>
internal static class WorkspacePlanner
{
    internal static WorkspacePlan Estimate(PhysicalPlan plan, ExecutionBackend backend,
        int outputWidth, int outputHeight, SurfacePrefix surface)
    {
        var terms = new List<WorkspaceTerm>();
        var unmanaged = new List<UnmanagedTerm>
        {
            new("weight tables", "process-wide reconstruction weight cache"),
            new("float scratch", "idle thread and execution-lease retention"),
            new("pixel pool", "idle pixel pool capacity"),
            new("codec buffers", "decoder and encoder allocations"),
        };
        if (plan.Region is { } region)
        {
            terms.Add(new(WorkspaceTermKind.Destination,
                TargetBuffer.Bytes(region.Target.Width, region.Target.Height, plan.SourceFormat),
                backend == ExecutionBackend.Tile ? "one resident destination tile" : "requested result rectangle"));
            Add(WorkspaceTermKind.Window, region.WindowBytes, "region row-chain windows");
            Add(WorkspaceTermKind.OperatorScratchPeak, region.ScratchBytes, "region row-chain worker scratch");
            unmanaged.Add(new("region source", "random access source owned by the caller or codec"));
            if (backend == ExecutionBackend.Tile) unmanaged.Add(new("sink", "caller-owned region sink"));
            return new(terms, unmanaged, region.Undeclared);
        }

        var undeclared = plan.Sections.Sum(section => section.Undeclared);
        if (backend == ExecutionBackend.Stream)
        {
            // Every pull stage remains live until the last consumer is disposed.
            Add(WorkspaceTermKind.CopyBuffer, plan.TransferBytes, $"{outputWidth}x{plan.TransferRows} pipeline transfer buffer");
            Add(WorkspaceTermKind.Window, plan.Sections.Sum(s => s.Rows is { } rows
                ? checked(rows.WindowBytes + rows.OutputBytes) : 0L), "operator row chains");
            Add(WorkspaceTermKind.OperatorScratchPeak, plan.Sections.Sum(s => s.Rows?.ScratchBytes ?? 0L),
                "summed per-stage operator scratch");
            Add(WorkspaceTermKind.GeometryRowScratch, plan.Sections.Sum(s => s.Rows is null && s.StreamResize is null
                ? s.Scratch : 0L), "resident crop bands and pad/flip source rows");
            AddResize(WorkspaceTermKind.ResizeRing, w => w.RingBytes);
            AddResize(WorkspaceTermKind.ResizeStaging, w => w.StagingBytes);
            AddResize(WorkspaceTermKind.ResizeBatch, w => w.ReadyBytes);
            AddResize(WorkspaceTermKind.ResizeWorkerRows, w => w.WorkerRowBytes);
            AddResize(WorkspaceTermKind.ResizeSourceRow, w => w.SourceRowBytes);
            AddResize(WorkspaceTermKind.ResizeWorkerTapScratch, w => w.WorkerTapBytes);
            unmanaged.Add(new("destination", "caller-owned row sink"));
            return new(terms, unmanaged, undeclared);
        }

        var sourceBytes = checked((long)plan.SourceWidth * plan.SourceHeight * plan.SourceFormat.BytesPerPixel());
        var finalFormat = plan.Sections.Count > 0 ? plan.Sections[^1].State.OutputFormat : plan.SourceFormat;
        var destination = checked((long)outputWidth * outputHeight * finalFormat.BytesPerPixel());
        terms.Add(new(WorkspaceTermKind.Source, surface.SourceLength > 0 ? surface.SourceLength : sourceBytes,
            surface.SourceLength > 0 ? "decoder surface" : "decoded source"));
        terms.Add(new(WorkspaceTermKind.Destination, destination, "result image"));
        int? peakStep = null;
        long peak = 0, structural = 0, opScratch = 0, geometryScratch = 0, formatScratch = 0, transition = 0;
        for (var i = 0; i < plan.Sections.Count; i++)
        {
            var section = plan.Sections[i];
            // Sequential sections overlap through the current frame. The original source is still borrowed.
            var live = checked(section.FrameBytes + (i == 0 ? 0 : sourceBytes));
            if (live > peak)
            {
                peak = live;
                peakStep = section.State.RecipeIndex;
            }
            if (section.Run is { } run)
            {
                structural = Math.Max(structural, run.Estimate.PlanScratchBytes);
                opScratch = Math.Max(opScratch, section.Scratch);
                continue;
            }
            transition = Math.Max(transition, checked(section.InputBytes + section.OutputBytes));
            if (section.State.Kind == CompiledSectionKind.Format)
            {
                terms.Add(new(WorkspaceTermKind.FormatStep, section.OutputBytes, $"{section.State.OutputFormat}"));
                formatScratch = Math.Max(formatScratch, section.Scratch);
            }
            else geometryScratch = Math.Max(geometryScratch, section.Scratch);
        }
        Add(WorkspaceTermKind.Window, structural, "largest operator-run structural buffers");
        Add(WorkspaceTermKind.OperatorScratchPeak, opScratch, "largest operator-run scratch");
        Add(WorkspaceTermKind.SectionTransition, transition, "largest geometry/format input+output frame pair");
        Add(WorkspaceTermKind.GeometryScratch, geometryScratch, "geometry scratch including resize workers");
        Add(WorkspaceTermKind.FormatScratch, formatScratch, "largest format operator scratch");

        long surfacePeak = 0;
        var held = surface.SourceLength;
        for (var i = 0; i < surface.Steps.Count; i++)
        {
            var produced = surface.Steps[i];
            surfacePeak = Math.Max(surfacePeak, checked((i == 0 ? 0 : surface.SourceLength) + held
                + produced.Length + produced.ScratchBytes));
            held = produced.Length;
        }
        if (surface.Imports)
            surfacePeak = Math.Max(surfacePeak, checked(held + sourceBytes + (surface.Steps.Count > 0 ? surface.SourceLength : 0L)));
        Add(WorkspaceTermKind.SurfaceFrame, surfacePeak, "native surface prefix and import");
        if (plan.Sections.Count == 0) peak = surface.Steps.Count > 0 ? held : checked(sourceBytes + destination);
        // Import releases the surface it reads. A transformed prefix leaves the caller's original native
        // surface alive alongside the imported frame until the whole chain has returned.
        if (surface.Imports && surface.Steps.Count > 0) peak = checked(peak + surface.SourceLength);
        return new(terms, unmanaged, undeclared, Math.Max(peak, surfacePeak), peak >= surfacePeak ? peakStep : null);

        void Add(WorkspaceTermKind kind, long bytes, string description)
        {
            if (bytes > 0) terms.Add(new(kind, bytes, description));
        }
        void AddResize(WorkspaceTermKind kind, Func<ResizeWorkspace, long> measure) =>
            Add(kind, plan.Sections.Sum(s => s.StreamResize is { } resize ? measure(resize) : 0L), "across resize stages");
    }
}
