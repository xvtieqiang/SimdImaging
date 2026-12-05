using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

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
/// What one compiled plan is predicted to hold, by term, plus the list of things it cannot see. This is a report,
/// not an enforcement mechanism: <c>MaxWorkingBytes</c> still refuses inside the executors, using the same arithmetic
/// these terms come from.
/// </summary>
internal sealed class WorkspacePlan
{
    internal WorkspacePlan(IReadOnlyList<WorkspaceTerm> terms, IReadOnlyList<UnmanagedTerm> unmanaged,
        int undeclaredSteps, long? boundedBytes = null)
    {
        Terms = Array.AsReadOnly(terms.ToArray());
        Unmanaged = Array.AsReadOnly(unmanaged.ToArray());
        UndeclaredSteps = undeclaredSteps;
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

    /// <summary>Steps whose operator declared no workspace: the figure is then a lower bound.</summary>
    internal int UndeclaredSteps { get; }

    internal bool IsLowerBound => UndeclaredSteps > 0;
}

/// <summary>
/// The native-surface prefix the compiler planned: the bytes each step produces, the decoder's own footprint, and
/// whether an import follows. It is what lets the frame estimate charge the surface that is resident before any
/// working frame exists.
/// </summary>
internal readonly record struct SurfacePrefix(IReadOnlyList<long> Lengths, long SourceLength, bool Imports)
{
    internal static readonly SurfacePrefix None = new([], 0, false);
}

/// <summary>Builds a <see cref="WorkspacePlan"/> from the same helpers the executors use.</summary>
internal static class WorkspacePlanner
{
    internal static WorkspacePlan Estimate(PipelineRecipe recipe, IReadOnlyList<PlanStep> steps,
        IReadOnlyList<SectionState> states, ExecutionBackend backend, CompileOptions options, int outputWidth,
        int outputHeight, SurfacePrefix surface = default)
    {
        var terms = new List<WorkspaceTerm>();
        var unmanaged = new List<UnmanagedTerm>
        {
            new("weight tables", "reconstruction weights cached process-wide, bounded by MemoryBudget"),
            new("float scratch", "per-thread idle retention, bounded by MemoryBudget"),
            new("pixel pool", "retained large blocks, bounded by MemoryBudget"),
            new("codec buffers", "decoder and encoder rows are outside the engine's allocator"),
        };

        return backend switch
        {
            ExecutionBackend.Stream => EstimateStream(recipe, steps, states, options, outputWidth, outputHeight,
                terms, unmanaged),
            ExecutionBackend.Tile => EstimateTile(steps, options, terms, unmanaged),
            ExecutionBackend.Region => EstimateRegion(steps, options, terms, unmanaged),
            _ => EstimateFrame(recipe, steps, states, options, outputWidth, outputHeight, terms, unmanaged,
                surface),
        };
    }

    private static WorkspacePlan EstimateFrame(PipelineRecipe recipe, IReadOnlyList<PlanStep> steps,
        IReadOnlyList<SectionState> states, CompileOptions options, int outputWidth, int outputHeight,
        List<WorkspaceTerm> terms, List<UnmanagedTerm> unmanaged, SurfacePrefix surface)
    {
        // 0 goes through, not DefaultBandRows: the estimator resolves it with the same policy the executor will use
        // (BandRowsFor, then ExecBandRows over the section's own segmentation). Passing 128 made the literal number a
        // proxy for "the automatic band", which is 67 at 1080p, 16 for a zero-halo segment — and 250 on a narrow tall
        // image, where the proxy stops being an upper bound at all.
        var bandRows = options.BandRows;

        // A format section's output is one frame of the new format, and the sections after it run in that format.
        var width = options.SourceWidth;
        var height = options.SourceHeight;
        var finalFormat = options.SourceFormat;
        var sourceBytes = checked((long)options.SourceWidth * options.SourceHeight
            * options.SourceFormat.BytesPerPixel());
        var formatTerms = new List<WorkspaceTerm>();
        var geometryUndeclared = 0;
        var geometryScratch = 0L;
        var formatScratch = 0L;
        var formatUndeclared = 0;
        var framePeak = 0L;
        foreach (var step in recipe.Steps)
        {
            // A step the plan runs on the native surface never allocates a working frame: its bytes are the
            // surface prefix's peak, charged below. Counting it here would charge a working pair for a step that
            // copies planes, and map its geometry onto a frame that already has it applied.
            if (step is GeometryStep surfaceStep && surfaceStep.Index < surface.Lengths.Count)
                continue;

            if (step is GeometryStep geometry)
            {
                // Exact when the size is known, an upper bound when it is not (a content-derived crop only
                // shrinks). The declaration covers the step's own scratch; the input+output frame pair is the
                // SectionTransition term. A declared content-derived step is therefore bounded, not a lower bound.
                var (nextWidth, nextHeight) = geometry.Geometry.Map(width, height);
                var declared = geometry.Descriptor.WorkspaceModel;
                var scratchBytes = 0L;
                if (!declared.IsDeclared)
                {
                    geometryUndeclared++;
                }
                else
                {
                    var wholeImageInvocation = true; // Geometry.Reshape is one whole-frame call in the frame backend.
                    if (declared.HasWholeImageEstimate ||
                        (wholeImageInvocation && declared.PerCallEstimate is not null))
                        scratchBytes = checked(scratchBytes
                            + declared.EstimateWholeImage(nextWidth, nextHeight, finalFormat));

                    if (declared.HasPerWorkerEstimate ||
                        (!wholeImageInvocation && declared.PerCallEstimate is not null))
                    {
                        var workers = geometry.Descriptor.Requirements.Threading == ThreadSafety.SingleThread
                            ? 1
                            : Math.Min(RowParallel.ResolveDegree(options.Execute.MaxDegreeOfParallelism), nextHeight);
                        scratchBytes = checked(scratchBytes + checked(
                            declared.EstimatePerWorkerScratch(nextWidth, nextHeight, nextHeight, finalFormat) * workers));
                    }

                    geometryScratch = Math.Max(geometryScratch, scratchBytes);
                }

                var transitionBytes = checked(
                    checked((long)width * height * finalFormat.BytesPerPixel())
                    + checked((long)nextWidth * nextHeight * finalFormat.BytesPerPixel()));
                var retainedSourceBytes = geometry.Index > 0 ? sourceBytes : 0L;
                framePeak = Math.Max(framePeak,
                    checked(transitionBytes + scratchBytes + retainedSourceBytes));

                width = nextWidth;
                height = nextHeight;
                continue;
            }

            if (step is OperatorStep formatStep &&
                formatStep.Operator.Contract.Output.Format is { } outputFormat)
            {
                formatTerms.Add(new WorkspaceTerm(WorkspaceTermKind.FormatStep,
                    (long)width * height * outputFormat.BytesPerPixel(), $"{width}x{height} {outputFormat}"));

                var workspace = formatStep.Operator.Contract.Workspace;
                var scratchBytes = 0L;
                if (!workspace.IsDeclared)
                {
                    formatUndeclared++;
                }
                else
                {
                    var wholeImageInvocation = true; // The compiled format kernel is invoked once for the frame.
                    if (workspace.HasWholeImageEstimate ||
                        (wholeImageInvocation && workspace.PerCallEstimate is not null))
                        scratchBytes = checked(scratchBytes
                            + workspace.EstimateWholeImage(width, height, finalFormat));

                    if (workspace.HasPerWorkerEstimate ||
                        (!wholeImageInvocation && workspace.PerCallEstimate is not null))
                    {
                        var workers = formatStep.Operator.Contract.Requirements.Threading == ThreadSafety.SingleThread
                            ? 1
                            : Math.Min(RowParallel.ResolveDegree(options.Execute.MaxDegreeOfParallelism), height);
                        scratchBytes = checked(scratchBytes + checked(
                            workspace.EstimatePerWorkerScratch(width, height, height, finalFormat) * workers));
                    }

                    formatScratch = Math.Max(formatScratch, scratchBytes);
                }

                var oldBytes = checked((long)width * height * finalFormat.BytesPerPixel());
                var newBytes = checked((long)width * height * outputFormat.BytesPerPixel());
                var retainedSourceBytes = formatStep.Index > 0 ? sourceBytes : 0L;
                framePeak = Math.Max(framePeak,
                    checked(oldBytes + newBytes + scratchBytes + retainedSourceBytes));

                finalFormat = outputFormat;
            }
        }

        // Each operator run is estimated at the size and format it actually sees. Taking the maximum of the
        // sections is the right peak: sections run one after another, so their windows are never alive together.
        long maxPlan = 0;
        long maxOperatorScratchPeak = 0;
        var undeclared = 0;
        foreach (var state in states)
        {
            if (state.Kind != CompiledSectionKind.OperatorRun || state.StepCount == 0)
                continue;

            var slice = new PlanStep[state.StepCount];
            for (var i = 0; i < slice.Length; i++)
                slice[i] = steps[state.FirstStep + i];

            // The section was already segmented by the compiler, so the estimate must be told what that decision
            // was rather than re-deriving it from the options: a section the compiler left stepwise is estimated
            // stepwise even when the caller allowed fusion.
            var estimate = MemoryEstimator.Estimate(state.InputWidth, state.InputHeight, state.InputFormat, slice,
                options.Execute with { AllowFusion = state.Fused }, bandRows);
            maxPlan = Math.Max(maxPlan, estimate.PlanScratchBytes);
            maxOperatorScratchPeak = Math.Max(maxOperatorScratchPeak, estimate.OperatorScratchPeakBytes);
            var retainedSourceBytes = state.RecipeIndex > 0 ? sourceBytes : 0L;
            framePeak = Math.Max(framePeak, checked(estimate.PeakBytes + retainedSourceBytes));
            undeclared += estimate.UndeclaredSteps;
        }

        // A geometry or format section holds the previous frame while it produces the next one. That pair is the
        // real peak, not either frame alone, and it is engine memory, so it belongs in the bound.
        long transition = 0;
        foreach (var state in states)
        {
            if (state.Kind is not (CompiledSectionKind.Geometry or CompiledSectionKind.Format))
                continue;

            var inBytes = (long)state.InputWidth * state.InputHeight * state.InputFormat.BytesPerPixel();
            var outBytes = (long)state.OutputWidth * state.OutputHeight * state.OutputFormat.BytesPerPixel();
            transition = Math.Max(transition, inBytes + outBytes);
        }

        terms.Add(new WorkspaceTerm(WorkspaceTermKind.Source,
            surface.SourceLength > 0
                ? surface.SourceLength
                : (long)options.SourceWidth * options.SourceHeight * options.SourceFormat.BytesPerPixel(),
            surface.SourceLength > 0 ? "decoder surface" : "decoded source"));
        terms.Add(new WorkspaceTerm(WorkspaceTermKind.Destination,
            (long)outputWidth * outputHeight * finalFormat.BytesPerPixel(), "result image"));
        terms.AddRange(formatTerms);
        if (maxPlan > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.Window, maxPlan,
                "largest operator-run structural buffers beyond its input"));
        if (maxOperatorScratchPeak > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.OperatorScratchPeak, maxOperatorScratchPeak,
                "maximum combined scratch peak of one operator invocation across sequential sections"));

        if (transition > 0)
        {
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.SectionTransition, transition,
                "largest geometry/format input+output frame pair"));
        }

        if (geometryScratch > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.GeometryScratch, geometryScratch, "geometry scratch"));
        if (formatScratch > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.FormatScratch, formatScratch,
                "largest format operator scratch"));

        // The decoder's own surface is resident while the prefix produces the next one, and while the import
        // converts the last one. It is engine memory — the pool owns it — so it belongs in the bound even though
        // it is not a WorkingFormat frame.
        var surfacePeak = 0L;
        var held = surface.SourceLength;
        foreach (var produced in surface.Lengths)
        {
            surfacePeak = Math.Max(surfacePeak, checked(held + produced));
            held = produced;
        }

        if (surface.Imports)
            surfacePeak = Math.Max(surfacePeak, checked(held + sourceBytes));

        if (surfacePeak > 0)
        {
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.SurfaceFrame, surfacePeak,
                "largest native surface input+output pair before the import"));
            framePeak = Math.Max(framePeak, surfacePeak);
        }

        if (states.Count == 0)
        {
            // An empty plan copies the source into a working frame. A chain that is entirely surface work never
            // allocates one, so it must not be charged for it — only the surface it ends with.
            var emptyPeak = surface.Lengths.Count > 0 && !surface.Imports
                ? held
                : checked(sourceBytes + (long)outputWidth * outputHeight * finalFormat.BytesPerPixel());
            framePeak = Math.Max(framePeak, emptyPeak);
        }

        return new WorkspacePlan(terms, unmanaged, undeclared + geometryUndeclared + formatUndeclared,
            framePeak);
    }

    /// <summary>
    /// A region call owns one result rectangle and the RegionExecutor windows for its sequential bands. The full
    /// source is random-access input, not a resident frame, so it must not be charged as a frame allocation.
    /// </summary>
    private static WorkspacePlan EstimateRegion(IReadOnlyList<PlanStep> steps, CompileOptions options,
        List<WorkspaceTerm> terms, List<UnmanagedTerm> unmanaged)
    {
        var region = options.Region ?? throw new InvalidOperationException("Region backend needs a requested rectangle.");
        var haloX = 0;
        var haloY = 0;
        foreach (var step in steps)
        {
            haloX = checked(haloX + step.HaloX);
            haloY = checked(haloY + step.HaloY);
        }

        var sourceWindow = MapSourceWindow(steps, region, options.SourceWidth, options.SourceHeight);
        var windowWidth = sourceWindow.Width;
        var degree = options.Execute.MaxDegreeOfParallelism;
        // 0 goes through, not DefaultBandRows: `SequentialBands.For` treats a positive value as the caller's literal
        // geometry, so 128 made the prediction use a band the region executor never picks (it sizes the band from the
        // worker count: 512 rows at 1920 wide).
        var plan = ProcessingPlan.FromCompiled(steps, options.BandRows);
        var bandRows = SequentialBands.For(plan, windowWidth, region.Height, options.SourceFormat, degree);
        var windowHeight = (int)Math.Min(options.SourceHeight,
            (long)Math.Min(bandRows, region.Height) + 2L * haloY);

        var workers = RowParallel.ResolveWorkers(windowWidth, windowHeight, degree);
        var operatorScratchPeak = 0L;
        var undeclared = 0;
        foreach (var step in steps)
        {
            if (step.Scratch is not { } scratch)
            {
                undeclared++;
                continue;
            }

            var stepScratchPeak = EstimateStepScratchPeak(step, windowWidth, options.SourceHeight,
                windowHeight, options.SourceFormat, workers);
            operatorScratchPeak = Math.Max(operatorScratchPeak, stepScratchPeak);
        }

        var windows = SequentialBands.Windows(steps);
        var targetBytes = TargetBuffer.Bytes(region.Width, region.Height, options.SourceFormat);
        var windowBytes = (long)windows * windowWidth * windowHeight * options.SourceFormat.BytesPerPixel();
        terms.Add(new WorkspaceTerm(WorkspaceTermKind.Destination, targetBytes, "requested result rectangle"));
        if (windowBytes > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.Window, windowBytes,
                $"{windows} windows of {windowWidth}x{windowHeight}"));
        if (operatorScratchPeak > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.OperatorScratchPeak, operatorScratchPeak,
                "largest simultaneous scratch peak of one region operator call"));

        unmanaged.Add(new UnmanagedTerm("region source",
            "random-access source and codec segments are owned outside the processing executor"));
        return new WorkspacePlan(terms, unmanaged, undeclared);
    }

    private static ImageRect MapSourceWindow(IReadOnlyList<PlanStep> steps, ImageRect destination,
        int width, int height)
    {
        var current = destination;
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            current = steps[i].Definition.Contract.Footprint
                .MapSourceRegions(current, width, height)
                .Normalize()
                .Clamp(width, height)
                .BoundingBox;
            if (current.Width == 0 || current.Height == 0)
                return current;
        }

        return current;
    }

    /// <summary>
    /// Tile execution owns one target tile and the RegionExecutor window set for that tile. It does not retain a
    /// decoded source frame or a full-frame destination, so reusing EstimateFrame here defeats the tile memory knob.
    /// </summary>
    private static WorkspacePlan EstimateTile(IReadOnlyList<PlanStep> steps, CompileOptions options,
        List<WorkspaceTerm> terms, List<UnmanagedTerm> unmanaged)
    {
        var width = Math.Min(options.SourceWidth, options.TileWidth > 0 ? options.TileWidth : options.SourceWidth);
        var height = Math.Min(options.SourceHeight, options.TileHeight > 0 ? options.TileHeight : options.SourceHeight);
        var haloX = 0;
        var haloY = 0;
        var undeclared = 0;
        foreach (var step in steps)
        {
            haloX = checked(haloX + step.HaloX);
            haloY = checked(haloY + step.HaloY);
        }

        var windowWidth = (int)Math.Min(options.SourceWidth, (long)width + 2L * haloX);
        var degree = options.Execute.MaxDegreeOfParallelism;
        // 0 goes through: the tile executor sizes its band from the worker count, not from a fixed 128 (see the same
        // note in EstimateRegion).
        var plan = ProcessingPlan.FromCompiled(steps, options.BandRows);
        var bandRows = SequentialBands.For(plan, windowWidth, height, options.SourceFormat, degree);
        var windowHeight = (int)Math.Min(options.SourceHeight,
            (long)Math.Min(bandRows, height) + 2L * haloY);
        var workers = RowParallel.ResolveWorkers(windowWidth, windowHeight, degree);
        var operatorScratchPeak = 0L;
        foreach (var step in steps)
        {
            if (step.Scratch is not { } scratch)
            {
                undeclared++;
                continue;
            }

            var stepScratchPeak = EstimateStepScratchPeak(step, windowWidth, options.SourceHeight,
                windowHeight, options.SourceFormat, workers);
            operatorScratchPeak = Math.Max(operatorScratchPeak, stepScratchPeak);
        }
        var windows = SequentialBands.Windows(steps);
        var tileBytes = TargetBuffer.Bytes(width, height, options.SourceFormat);
        var windowBytes = (long)windows * windowWidth * windowHeight * options.SourceFormat.BytesPerPixel();
        terms.Add(new WorkspaceTerm(WorkspaceTermKind.Destination, tileBytes, "one resident destination tile"));
        if (windowBytes > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.Window, windowBytes,
                $"{windows} windows of {windowWidth}x{windowHeight}"));
        if (operatorScratchPeak > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.OperatorScratchPeak, operatorScratchPeak,
                "largest simultaneous scratch peak of one tile operator call"));

        unmanaged.Add(new UnmanagedTerm("region source",
            "the caller or codec owns the source; no full decoded frame is retained by the tile executor"));
        unmanaged.Add(new UnmanagedTerm("sink",
            "the caller owns the sink; encoder band memory is reported by the tile-to-encoder facade"));
        return new WorkspacePlan(terms, unmanaged, undeclared);
    }

    private static WorkspacePlan EstimateStream(PipelineRecipe recipe, IReadOnlyList<PlanStep> steps,
        IReadOnlyList<SectionState> states, CompileOptions options, int outputWidth, int outputHeight,
        List<WorkspaceTerm> terms, List<UnmanagedTerm> unmanaged)
    {
        // The band is resolved the way the pump resolves it, per stage, from the same two arguments (worker rule,
        // and "the window set may not exceed a frame"). Passing a literal instead made the prediction describe a
        // band nothing would use; see the note in EstimateRegion.

        // Every operator run has its own width, height and format; a plan after a resize must be estimated at the
        // resized geometry, not at the source. Unlike the frame path, the sections do not run one after another: a
        // pull chain keeps every stage's windows and workspace reservations alive at once, so the peak is their sum,
        // not the largest one. Scratch is summed for the same reason — each PlanRowSource reserves its own figure in
        // the shared account and releases it only when disposed.
        long windowBytes = 0;
        long operatorScratchPeak = 0;
        var undeclared = 0;
        var sections = 0;
        var windowNote = string.Empty;
        foreach (var state in states)
        {
            if (state.Kind != CompiledSectionKind.OperatorRun || state.StepCount == 0)
                continue;

            var slice = new PlanStep[state.StepCount];
            var halo = 0;
            for (var i = 0; i < slice.Length; i++)
            {
                slice[i] = steps[state.FirstStep + i];
                halo += slice[i].HaloY;
            }

            var plan = ProcessingPlan.FromCompiled(slice, options.BandRows);
            // Same two arguments the pump passes: the worker rule, and this stage's window set may not exceed a frame.
            var bandRows = SequentialBands.For(plan, state.InputWidth, state.InputHeight, state.InputFormat,
                options.Execute.MaxDegreeOfParallelism, withinOneFrame: true);
            var windowRows = Math.Min(state.InputHeight, bandRows + (2 * halo));
            var windows = SequentialBands.Windows(slice);
            windowBytes += (long)windows * state.InputWidth * windowRows * state.InputFormat.BytesPerPixel();
            var sectionCount = sections == 0 ? "1 operator section" : $"{sections + 1} operator sections";
            windowNote = $"{sectionCount}, largest {windows} windows of {state.InputWidth}x{windowRows}";
            sections++;

            var sectionScratchPeak = 0L;
            foreach (var step in slice)
            {
                if (step.Scratch is not { } scratch)
                {
                    undeclared++;
                    continue;
                }

                // The same scope rule as MemoryEstimator and WorkingSetBudget: WholeImage is one copy, not one per
                // worker. A streaming stage has no whole-image step today, but the accounting must not disagree with
                // the other two executors about what a declaration means.
                var stepScratchPeak = EstimateStepScratchPeak(step, state.InputWidth, state.InputHeight,
                    windowRows, state.InputFormat, RowParallel.ResolveWorkers(state.InputWidth, windowRows,
                        options.Execute.MaxDegreeOfParallelism));
                sectionScratchPeak = Math.Max(sectionScratchPeak, stepScratchPeak);
            }

            // Each row-source stage has its own dimensions and its own persistent reservation. Its
            // per-worker scratch is therefore multiplied by the workers that stage can actually run,
            // not by one guessed worker count shared by every stage in the chain.
            // Pull stages coexist, but the operators within one stage run sequentially.
            operatorScratchPeak = checked(operatorScratchPeak + sectionScratchPeak);
        }

        // The row-copy driver has its own transfer buffer, separate from every row-source stage.
        // It remains live while the entire pull chain (operator and geometry wrappers) is resident.
        var copyRows = Math.Min(Pipeline.TransferRows, outputHeight);
        var copyBytes = checked((long)outputWidth * copyRows * options.SourceFormat.BytesPerPixel());
        terms.Add(new WorkspaceTerm(WorkspaceTermKind.CopyBuffer, copyBytes,
            $"{outputWidth}x{copyRows} pipeline transfer buffer"));

        if (windowBytes > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.Window, windowBytes, windowNote));

        if (operatorScratchPeak > 0)
        {
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.OperatorScratchPeak, operatorScratchPeak,
                $"summed per-stage operator scratch peaks across {sections} sections"));
        }

        AddResizeTerms(recipe, options, terms);
        AddGeometryRowScratch(recipe, options, terms);

        foreach (var step in recipe.Steps)
        {
            if (step is GeometryStep geometry &&
                (!geometry.Descriptor.WorkspaceModel.IsDeclared || !geometry.Geometry.SizeKnown))
                undeclared++;
        }

        unmanaged.Add(new UnmanagedTerm("decoder and encoder rows",
            "the row reader and encoder own their buffers; ProcessReport says whether either streamed"));
        unmanaged.Add(new UnmanagedTerm("destination",
            "the sink writes as rows arrive; there is no engine-held destination image"));
        return new WorkspacePlan(terms, unmanaged, undeclared);
    }



    /// <summary>
    /// Row wrappers are constructed up front and remain alive with the pull chain. Count their private buffers
    /// alongside plan windows and resize stages; the wrapper classes use the same geometry arithmetic below.
    /// </summary>
    private static void AddGeometryRowScratch(PipelineRecipe recipe, CompileOptions options,
        List<WorkspaceTerm> terms)
    {
        var width = options.SourceWidth;
        var height = options.SourceHeight;
        var bytesPerPixel = options.SourceFormat.BytesPerPixel();
        long bytes = 0;

        foreach (var step in recipe.Steps)
        {
            if (step is not GeometryStep geometry)
                continue;

            var (nextWidth, nextHeight) = geometry.Geometry.Map(width, height);
            if (geometry.Wrap is not null)
            {
                var rowBytes = checked((long)width * bytesPerPixel);
                var stepBytes = geometry.Kind switch
                {
                    GeometryKind.Crop => checked(rowBytes * Math.Min(256L, (long)nextHeight + 1)),
                    GeometryKind.Pad or GeometryKind.FlipHorizontal => rowBytes,
                    GeometryKind.Resize => 0L, // Counted by ResizeWorkspace in AddResizeTerms.
                    _ => 0L,
                };
                bytes = checked(bytes + stepBytes);
            }

            width = nextWidth;
            height = nextHeight;
        }

        if (bytes > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.GeometryRowScratch, bytes,
                "resident crop bands and pad/flip source rows across geometry stages"));
    }

    private static long EstimateStepScratchPeak(PlanStep step, int width, int height, int rows,
        WorkingFormat format, int workers)
    {
        var workspace = step.Definition.Contract.Workspace;
        var wholeImageInvocation = step.Definition.Contract.Requirements.RequiresWholeImageInvocation;
        var wholeImage = workspace.HasWholeImageEstimate ||
                         (wholeImageInvocation && workspace.PerCallEstimate is not null)
            ? workspace.EstimateWholeImage(width, height, format)
            : 0L;
        var perWorker = workspace.HasPerWorkerEstimate ||
                        (!wholeImageInvocation && workspace.PerCallEstimate is not null)
            ? wholeImageInvocation
                ? workspace.EstimatePerWorkerScratch(width, height, rows, format)
                : workspace.EstimatePerWorker(width, height, rows, format)
            : 0L;
        return checked(wholeImage + checked(perWorker * workers));
    }

    private static void AddResizeTerms(PipelineRecipe recipe, CompileOptions options, List<WorkspaceTerm> terms)
    {
        var width = options.SourceWidth;
        var height = options.SourceHeight;
        long ring = 0, staging = 0, batch = 0, worker = 0, sourceRow = 0, workerTap = 0;
        var ringNote = string.Empty;
        var stagingNote = string.Empty;
        var batchNote = string.Empty;
        var workerNote = string.Empty;
        var sourceRowNote = string.Empty;

        foreach (var step in recipe.Steps)
        {
            if (step is not GeometryStep geometry)
                continue;

            if (!geometry.Geometry.SizeKnown)
                break;

            var (destWidth, destHeight) = geometry.Geometry.Map(width, height);
            if (geometry.Kind == GeometryKind.Resize && geometry.Resampler is { } resampler)
            {
                var weightsX = WeightTable.Build(width, destWidth, resampler);
                var weightsY = WeightTable.Build(height, destHeight, resampler);
                var nearest = resampler == Resampler.Nearest && options.SourceFormat == WorkingFormat.Rgba8
                    && Resample.TryNearestTap(weightsX, out _) && Resample.TryNearestTap(weightsY, out _);

                var workspace = ResizeWorkspace.Estimate(width, height, destWidth, destHeight, weightsY.Taps,
                    nearest, options.SourceFormat, options.Execute);

                // CreateStreamChain constructs every geometry row source up front. Each resize keeps its ring,
                // staging, ready batch and source row alive until the outer chain is disposed, so these are
                // simultaneous resident allocations and must be summed rather than taking the largest stage.
                ring = checked(ring + workspace.RingBytes);
                staging = checked(staging + workspace.StagingBytes);
                batch = checked(batch + workspace.ReadyBytes);
                worker = checked(worker + workspace.WorkerRowBytes);
                sourceRow = checked(sourceRow + workspace.SourceRowBytes);
                workerTap = checked(workerTap + workspace.WorkerTapBytes);
                ringNote = $"{ring / 1024} KiB across resize stages";
                stagingNote = $"{staging / 1024} KiB across resize stages";
                batchNote = $"{batch / 1024} KiB across resize stages";
                workerNote = $"{worker / 1024} KiB across resize stages";
                sourceRowNote = $"{sourceRow / 1024} KiB across resize stages";
            }

            width = destWidth;
            height = destHeight;
        }

        // Every resize row source is constructed before pulling begins, so all of their resident buffers overlap.
        if (ring > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.ResizeRing, ring, ringNote));
        if (staging > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.ResizeStaging, staging, stagingNote));
        if (batch > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.ResizeBatch, batch, batchNote));
        if (worker > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.ResizeWorkerRows, worker, workerNote));
        if (sourceRow > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.ResizeSourceRow, sourceRow, sourceRowNote));
        if (workerTap > 0)
            terms.Add(new WorkspaceTerm(WorkspaceTermKind.ResizeWorkerTapScratch, workerTap,
                $"{workerTap / 1024} KiB across resize stages"));
    }
}
