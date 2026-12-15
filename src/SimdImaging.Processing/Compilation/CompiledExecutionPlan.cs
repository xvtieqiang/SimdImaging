using SimdImaging.Abstractions;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Processing.Compilation;

/// <summary>Which executor the compiler chose.</summary>
internal enum ExecutionBackend : byte
{
    /// <summary>Decode, run, encode whole.</summary>
    Frame = 0,

    /// <summary>Rows in, rows out.</summary>
    Stream = 1,

    /// <summary>A rectangle decoded and processed on its own.</summary>
    Region = 2,

    /// <summary>Rectangles in, rectangles out.</summary>
    Tile = 3,
}

/// <summary>A contiguous run of compiled steps: either operator steps or one geometry change.</summary>
internal enum CompiledSectionKind : byte
{
    OperatorRun = 0,
    Geometry = 1,

    /// <summary>One whole-image step that changes the working format; only Frame can run it.</summary>
    Format = 2,

    /// <summary>A run of layout-blind geometry that runs on the source's own surface, before the import. Only the
    /// frame entry can run it, because it is what supplies the surface.</summary>
    Surface = 3,
}

/// <summary>
/// One section of a compiled plan. Operator runs index into <see cref="CompiledExecutionPlan.Steps"/>; a geometry
/// section points back into the recipe for its execution forms.
/// </summary>
internal readonly record struct CompiledSection(CompiledSectionKind Kind, int FirstStep, int StepCount, int RecipeIndex)
{
    /// <summary>Logical indices remain stable even when several tables compose into one lookup.</summary>
    internal int PhysicalStepCount { get; init; } = StepCount;
    internal int DispatchCount { get; init; } = 1;
    internal bool Fused => Kind == CompiledSectionKind.OperatorRun && PhysicalStepCount > DispatchCount;
}


/// <summary>One section's geometry at the moment it runs: what it reads and what it produces.</summary>
internal readonly record struct SectionState(CompiledSectionKind Kind, int FirstStep, int StepCount, int RecipeIndex,
    int InputWidth, int InputHeight, int OutputWidth, int OutputHeight, WorkingFormat InputFormat,
    WorkingFormat OutputFormat, ResizeLayout? Sampling = null);

/// <summary>Why a tile request was refused. No sink advertises random region writes yet, so most requests stop at
/// <see cref="NoRegionSink"/>; the other values exist so the reason survives once one does.</summary>
internal enum TileRefusal : byte
{
    None = 0,

    /// <summary>The destination cannot accept a rectangle.</summary>
    NoRegionSink = 1,

    /// <summary>A step needs the whole image before it writes a pixel.</summary>
    GlobalStep = 2,

    /// <summary>A step needs a second input the tile path does not carry.</summary>
    CompositeStep = 3,

    /// <summary>A step reads a block grid that crosses tile boundaries.</summary>
    BlockAlignedOperator = 4,

    /// <summary>No step declares tile partitioning.</summary>
    NotTileable = 5,

    /// <summary>A step changes the working format, which a tile destination cannot splice.</summary>
    FormatChange = 6,

    /// <summary>A step needs the whole source image (Mirror/Wrap borders); a tile's halo is not enough.</summary>
    WholeSourceStep = 7,
}

/// <summary>
/// The immutable result of compiling a recipe: what runs, in which order, on which backend, and why. It contains no
/// buffers and no delegates other than those already held by the recipe and its steps.
/// </summary>
internal sealed class CompiledExecutionPlan
{
    internal CompiledExecutionPlan(
        PipelineRecipe recipe,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyList<CompiledSection> sections,
        ExecutionBackend backend,
        StreamRefusal streamRefusal,
        RegionRefusal regionRefusal,
        TileRefusal? tileRefusal,
        int width,
        int height,
        bool sizeKnown,
        int bandRows,
        PhysicalPlan physical,
        WorkspacePlan workspace,
        IReadOnlyList<CompiledStepInfo> stepInfo,
        RegionCost regionCost,
        IReadOnlyList<string> explanation,
        SurfaceRun? surface = null)
    {
        Recipe = recipe;
        Steps = Array.AsReadOnly(steps.ToArray());
        Sections = Array.AsReadOnly(sections.ToArray());
        Backend = backend;
        StreamRefusal = streamRefusal;
        RegionRefusal = regionRefusal;
        TileRefusal = tileRefusal;
        Width = width;
        Height = height;
        SizeKnown = sizeKnown;
        BandRows = bandRows;
        Workspace = workspace;
        StepInfo = Array.AsReadOnly(stepInfo.ToArray());
        RegionCost = regionCost;
        Explanation = Array.AsReadOnly(explanation.ToArray());
        Surface = surface ?? SurfaceRun.None;

        Physical = physical;
    }

    internal PhysicalPlan Physical { get; }
    internal ProcessingPlan? SectionPlan(int index) => Sections[index].Kind != CompiledSectionKind.OperatorRun
        ? null : Physical.Region is not null ? WholePlan
        : Physical.Sections[index - (Surface.Steps.Count > 0 ? 1 : 0)].Operators;
    internal ProcessingPlan WholePlan => Physical.WholePlan;

    internal PipelineRecipe Recipe { get; }

    /// <summary>The operator steps, in recipe order, with geometry removed. Sections index into this list.</summary>
    internal IReadOnlyList<PlanStep> Steps { get; }

    internal IReadOnlyList<CompiledSection> Sections { get; }

    internal ExecutionBackend Backend { get; }

    /// <summary>The first reason a stream backend was refused, or <see cref="StreamRefusal.None"/>.</summary>
    internal StreamRefusal StreamRefusal { get; }

    /// <summary>The first reason a region backend was refused, or <see cref="RegionRefusal.None"/>.</summary>
    internal RegionRefusal RegionRefusal { get; }

    /// <summary>Set only when a tile backend was requested and refused.</summary>
    internal TileRefusal? TileRefusal { get; }

    /// <summary>Output width after every geometry step; meaningless when <see cref="SizeKnown"/> is false.</summary>
    internal int Width { get; }

    internal int Height { get; }

    /// <summary>False when a geometry step's size depends on the content (trim, seam carve).</summary>
    internal bool SizeKnown { get; }

    /// <summary>Rows per band the sections will run with.</summary>
    internal int BandRows { get; }

    /// <summary>The bound used for both admission and reporting, including declared exclusions.</summary>
    internal WorkspacePlan Workspace { get; }

    /// <summary>Per-step output geometry and source regions, derived backwards from the requested output.</summary>
    internal IReadOnlyList<CompiledStepInfo> StepInfo { get; }

    /// <summary>The source pixels the whole chain reads for the requested output rectangle.</summary>
    internal RegionCost RegionCost { get; }

    /// <summary>One line per decision: step semantics, fusion, backend, refusal.</summary>
    internal IReadOnlyList<string> Explanation { get; }

    /// <summary>
    /// The leading steps that run on the source's surface, in order, the descriptor each produces, and the import
    /// that follows them. Empty steps when the source is a working buffer or the first step needs pixels. The entry
    /// applies these before it reads a pixel, so the import — when there is one — converts what is left of the frame
    /// rather than all of it.
    /// </summary>
    internal SurfaceRun Surface { get; }
}
