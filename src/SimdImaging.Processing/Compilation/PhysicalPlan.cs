using SimdImaging.Abstractions;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Compilation;

/// <summary>One section after source capabilities, representation and geometry have been resolved.</summary>
internal sealed record PhysicalSection(SectionState State, int Degree, long Scratch, int Undeclared,
    ProcessingPlan? Operators = null, PhysicalRun? Run = null, PhysicalRows? Rows = null,
    FrameResizeLayout? FrameResize = null, ResizeLayout? Sampling = null, ResizeWorkspace? StreamResize = null)
{
    internal long InputBytes => checked((long)State.InputWidth * State.InputHeight * State.InputFormat.BytesPerPixel());
    internal long OutputBytes => checked((long)State.OutputWidth * State.OutputHeight * State.OutputFormat.BytesPerPixel());
    internal long FrameBytes => Run?.Estimate.PeakBytes ?? checked(InputBytes + OutputBytes + Scratch);

    internal static PhysicalSection Bind(SectionState state, RecipeStep step, ProcessingPlan? operators,
        ExecutionBackend backend, ExecuteOptions options, bool observe, int producerRows = 0)
    {
        var degree = RowParallel.ResolveDegree(options.MaxDegreeOfParallelism);
        if (operators is not null)
        {
            if (backend == ExecutionBackend.Stream)
            {
                var rows = PhysicalRows.Bind(operators, state.InputWidth, state.InputHeight, state.InputFormat, options);
                return new(state, degree, rows.ScratchBytes, rows.Undeclared, operators, Rows: rows);
            }
            var run = operators.Bind(state.InputWidth, state.InputHeight, state.InputFormat, options, observe);
            return new(state, degree, run.Estimate.OperatorScratchPeakBytes, run.Estimate.UndeclaredSteps, operators, run);
        }

        if (step is GeometryStep { Kind: GeometryKind.Resize, Resampler: { } sampler })
        {
            var sampling = state.Sampling ?? ResizeLayout.Bind(state.InputWidth, state.InputHeight, state.InputFormat,
                state.OutputWidth, state.OutputHeight, sampler);
            if (backend == ExecutionBackend.Stream)
            {
                var stream = sampling.Stream(options, producerRows);
                return new(state, degree, stream.TotalBytes, 0, Sampling: sampling, StreamResize: stream);
            }
            var frame = sampling.Frame(degree);
            return new(state, degree, frame.ScratchBytes, 0, FrameResize: frame);
        }

        var geometry = step as GeometryStep;
        var contract = (step as OperatorStep)?.Operator.Contract;
        var declaration = geometry?.Descriptor.WorkspaceModel ?? contract!.Workspace;
        var requirements = geometry?.Descriptor.Requirements ?? contract!.Requirements;
        if (requirements.Threading == ThreadSafety.SingleThread) degree = 1;
        var unknown = declaration.IsDeclared ? 0 : 1;
        if (backend == ExecutionBackend.Stream)
        {
            var stride = checked((long)state.InputWidth * state.InputFormat.BytesPerPixel());
            var bytes = geometry!.Kind switch
            {
                GeometryKind.Crop => checked(stride * Math.Min(256L, (long)state.OutputHeight + 1)),
                GeometryKind.Pad or GeometryKind.FlipHorizontal => stride,
                _ => 0L,
            };
            return new(state, degree, bytes, unknown);
        }
        var width = geometry is null ? state.InputWidth : state.OutputWidth;
        var height = geometry is null ? state.InputHeight : state.OutputHeight;
        var scratch = declaration.IsDeclared ? checked(declaration.EstimateWholeImage(width, height, state.InputFormat)
            + declaration.EstimatePerWorkerScratch(width, height, height, state.InputFormat) * Math.Min(degree, height)) : 0;
        return new(state, degree, scratch, unknown);
    }
}

/// <summary>Backend-specific layouts. Stage state and workspace leases belong to an individual execution.</summary>
internal sealed class PhysicalPlan
{
    internal IReadOnlyList<PhysicalSection> Sections { get; }
    internal ProcessingPlan WholePlan { get; }
    internal PhysicalRows? Region { get; }
    internal int SourceWidth { get; }
    internal int SourceHeight { get; }
    internal WorkingFormat SourceFormat { get; }
    internal int Degree { get; }
    internal bool AllowFusion { get; }
    internal bool Observe { get; }
    internal int BandRows { get; }
    internal ExecuteOptions Defaults { get; }
    internal void RequireSource(int width, int height, WorkingFormat format)
    {
        if (width != SourceWidth || height != SourceHeight || format != SourceFormat)
            throw new ArgumentException($"Expected {SourceWidth}x{SourceHeight} {SourceFormat}, got {width}x{height} {format}.");
    }

    internal bool RequiresBinding(ExecuteOptions options, bool observe) =>
        RowParallel.ResolveDegree(options.MaxDegreeOfParallelism) != Degree ||
        (options.MaxDegreeOfParallelism == 1) != (Defaults.MaxDegreeOfParallelism == 1) ||
        options.ForceFusion != Defaults.ForceFusion ||
        (observe && !Observe) || (!options.AllowFusion && AllowFusion);

    internal PhysicalPlan Rebind(CompiledExecutionPlan plan, ExecuteOptions options, bool observe)
    {
        var allowFusion = options.AllowFusion && AllowFusion && !observe;
        var states = new List<SectionState>(Sections.Count);
        foreach (var section in Sections)
        {
            var state = section.State;
            if (allowFusion || state.Kind != CompiledSectionKind.OperatorRun || state.StepCount == 1)
            {
                states.Add(state);
                continue;
            }
            // A pump has a resident stage per section. Disabling fusion must split the stages as well as
            // the logical steps, otherwise the advertised windows and the chain being built disagree.
            for (var i = 0; i < state.StepCount; i++)
                states.Add(state with { FirstStep = state.FirstStep + i, StepCount = 1, RecipeIndex = state.RecipeIndex + i });
        }
        return new(plan.Recipe, plan.Steps, states, plan.Backend, new CompileOptions
        {
            SourceWidth = SourceWidth, SourceHeight = SourceHeight, SourceFormat = SourceFormat,
            Execute = options with { AllowFusion = allowFusion }, ObserveSteps = observe || Observe, BandRows = BandRows,
        }, plan.Width, plan.Height);
    }

    internal long StreamTarget { get; }
    internal int TransferRows { get; }
    internal long TransferBytes { get; }

    internal PhysicalPlan(PipelineRecipe recipe, IReadOnlyList<PlanStep> steps, IReadOnlyList<SectionState> states,
        ExecutionBackend backend, CompileOptions options, int outputWidth, int outputHeight)
    {
        SourceWidth = options.SourceWidth;
        SourceHeight = options.SourceHeight;
        SourceFormat = options.SourceFormat;
        BandRows = options.BandRows;
        Degree = RowParallel.ResolveDegree(options.Execute.MaxDegreeOfParallelism);
        Defaults = options.Execute with { Workspace = null, CancellationToken = default };
        Observe = options.ObserveSteps;
        AllowFusion = options.Execute.AllowFusion && !Observe;
        WholePlan = ProcessingPlan.FromCompiled(steps, BandRows);
        var limit = options.ScheduleLimit > 0 ? options.ScheduleLimit : options.Execute.MaxWorkingBytes;
        var sourceBytes = checked((long)SourceWidth * SourceHeight * SourceFormat.BytesPerPixel());
        if (backend is ExecutionBackend.Region or ExecutionBackend.Tile)
        {
            var target = options.Region ?? new ImageRect(0, 0,
                options.TileWidth > 0 ? Math.Min(SourceWidth, options.TileWidth) : SourceWidth,
                options.TileHeight > 0 ? Math.Min(SourceHeight, options.TileHeight) : SourceHeight);
            var available = limit > 0 ? Math.Max(1, limit - TargetBuffer.Bytes(target.Width, target.Height, SourceFormat)) : 0;
            Region = PhysicalRows.Bind(WholePlan, SourceWidth, SourceHeight, SourceFormat,
                options.Execute with { MaxWorkingBytes = available },
                target, backend == ExecutionBackend.Tile);
            Sections = [];
            return;
        }
        var operators = new ProcessingPlan?[states.Count];
        for (var i = 0; i < states.Count; i++)
        {
            var state = states[i];
            if (state.Kind == CompiledSectionKind.OperatorRun)
                operators[i] = state.StepCount == steps.Count ? WholePlan : ProcessingPlan.FromCompiled(
                    steps.Skip(state.FirstStep).Take(state.StepCount).ToArray(), BandRows);
        }
        if (backend == ExecutionBackend.Stream)
        {
            TransferRows = operators.LastOrDefault() is { Steps.Count: > 0 } ? 0 : Math.Min(Pipeline.TransferRows, outputHeight);
            TransferBytes = checked((long)outputWidth * TransferRows * SourceFormat.BytesPerPixel());
            var available = limit > 0 ? Math.Max(1, limit - TransferBytes) : 0;
            var stream = StreamPlanner.Bind(recipe, states, operators, options.Execute, available, BandRows);
            StreamTarget = stream.Target;
            Sections = Array.AsReadOnly(stream.Sections);
            return;
        }
        // Materialized section boundaries have fixed sizes and disjoint scratch lifetimes. For a
        // peak constraint and additive time their optimum separates once the borrowed source is held.
        var bound = new PhysicalSection[states.Count];
        for (var i = 0; i < states.Count; i++)
        {
            var state = states[i];
            var execute = limit > 0 ? options.Execute with { MaxWorkingBytes = Math.Max(1, limit - (i > 0 ? sourceBytes : 0)) }
                : options.Execute;
            bound[i] = PhysicalSection.Bind(state, recipe.Steps[state.RecipeIndex], operators[i], backend, execute, Observe);
        }
        Sections = Array.AsReadOnly(bound);
    }
}
