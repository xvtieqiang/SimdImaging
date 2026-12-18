using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading;
using SimdImaging.Abstractions;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing;

/// <summary>
/// One step of a plan: what it is called, how much context it needs, and the code that fills a destination
/// rectangle. The kernel receives absolute coordinates on both views, so it never has to reason about which
/// band it is in.
/// </summary>
/// <param name="source">The previous step's image, in full.</param>
/// <param name="destination">The buffer being filled. Its contents are undefined; the kernel must write every
/// byte of <paramref name="destinationRect"/>, alpha included, or the result depends on what the pool
/// happened to hand out.</param>
/// <param name="destinationRect">The rectangle this call must fill, in destination coordinates.</param>
/// <param name="sourceRect">The part of <paramref name="source"/> that rectangle may read, halo included and
/// clamped to the image.</param>
public delegate void OpKernel(PixelView source, PixelView destination, ImageRect destinationRect,
    ImageRect sourceRect);

/// <summary>
/// A step kernel that reads a second input as well: the overlay view the plan carries on the step, not one captured
/// by the closure. The executor supplies it, so the value that reaches the kernel is the one the plan recorded.
/// </summary>
/// <param name="source">The image being transformed.</param>
/// <param name="second">The step's second input, as recorded by <see cref="ProcessingPlan.Add(ImageOp, PixelView)"/>.</param>
/// <param name="destination">The buffer this call fills.</param>
/// <param name="destinationRect">The rectangle this call must fill.</param>
/// <param name="sourceRect">The part of <paramref name="source"/> that rectangle may read.</param>
public delegate void OpKernel2(PixelView source, PixelView second, PixelView destination, ImageRect destinationRect,
    ImageRect sourceRect);

/// <summary>
/// Writes <paramref name="rows"/> rows into <paramref name="destination"/> starting at
/// <paramref name="destinationY"/>, reading from a window whose first produced row is
/// <paramref name="sourceRowOffset"/> rows into it.
/// </summary>
public delegate void IntoKernel(PixelView sourceWindow, PixelView destination, int destinationY, int rows,
    int sourceRowOffset);

/// <summary>
/// The column-aware form of <see cref="IntoKernel"/> used by the row chain: writes only
/// <paramref name="outputColumns"/> columns starting at <paramref name="firstOutput"/> in the source window
/// into <paramref name="destination"/> at <paramref name="destinationX"/>.
/// </summary>
internal delegate void IntoColumnsKernel(PixelView sourceWindow, PixelView destination, int destinationY,
    int rows, int sourceRowOffset, int firstOutput, int outputColumns, int destinationX);

/// <summary>
/// One compiled step in a <see cref="ProcessingPlan"/>: a reference to the operator definition plus the kernel
/// closure the executor dispatches. The metadata is read from the definition, never copied.
/// </summary>
/// <remarks>
/// Before 2026-11-26 this type carried its own copy of the name, category, halos, scratch and whole-source flag,
/// filled at <c>Add</c> time. Two copies of the same facts drift: the estimator and the classifier read one while
/// the operator changed the other. A step is now a view over <see cref="ImageOp"/>, and the kernel is the only
/// value copied here — the fused executor dispatches it once per band and should not walk three references first.
/// </remarks>
public readonly record struct PlanStep
{
    internal PlanStep(ImageOp definition, byte[]? lut = null, PixelView? secondary = null,
        WorkingBuffer? owner = null)
    {
        Definition = definition ?? throw new ArgumentNullException(nameof(definition));
        Kernel = definition.Kernels.PlanKernel;
        Lut = lut;
        Secondary = secondary;
        SecondaryOwner = owner;
    }

    /// <summary>The operator this step was compiled from.</summary>
    internal ImageOp Definition { get; }

    /// <summary>
    /// The step's second input, when it has one. The view is owned by the caller and must outlive the execution;
    /// recording it on the step is what lets the executor supply it instead of a closure capturing it.
    /// </summary>
    internal PixelView? Secondary { get; init; }

    /// <summary>The buffer <see cref="Secondary"/> was taken from, when the caller supplied one. Only this form can be
    /// checked: a view carries no owner, so the executor cannot tell a live buffer from one that went back to the
    /// pool. Not owned — the plan never disposes it.</summary>
    internal WorkingBuffer? SecondaryOwner { get; init; }

    /// <summary>The second-input kernel, when the operator was built for injection; null for an operator that
    /// declares no second input.</summary>
    internal OpKernel2? SecondKernel => Definition.Kernels.SecondKernel;

    /// <summary>The exact rectangle the injected second input occupies in its declared coordinates, or null when the
    /// operator declares no injected rectangle.</summary>
    internal ImageRect? SecondaryRegion => Secondary is { } view && Definition.InjectedRect is { } rect
        ? rect(view)
        : null;

    /// <summary>Dispatches to the second-input kernel when the step has one, and checks that the view is present.</summary>
    internal void Invoke(PixelView source, PixelView destination, ImageRect destinationRect, ImageRect sourceRect)
    {
        if (SecondKernel is not { } kernel)
        {
            Kernel(source, destination, destinationRect, sourceRect);
            return;
        }

        if (Secondary is not { } second)
            throw new InvalidOperationException(
                $"The step '{Name}' needs its second input, which was not recorded on the step. Add it with " +
                "ProcessingPlan.Add(operator, second) instead of Add(operator).");

        kernel(source, second, destination, destinationRect, sourceRect);
    }

    /// <summary>Stable name, used in diagnostics.</summary>
    public string Name => Definition.Name;

    /// <summary>How the step reads its source; <see cref="OpCategory.Global"/> and <see cref="OpCategory.Composite"/>
    /// run whole.</summary>
    public OpCategory Category => Definition.Category;

    /// <summary>Columns read on each side of a destination pixel.</summary>
    public int HaloX => Definition.HaloX;

    /// <summary>Rows read on each side.</summary>
    public int HaloY => Definition.HaloY;

    /// <summary>The code that fills a rectangle. Copied once so a band dispatch is a field read.</summary>
    public OpKernel Kernel { get; }

    /// <summary>The 4×256 byte table when this step came from <see cref="ProcessingPlan.AddPointLut"/>;
    /// consecutive table steps compose into a single pass. Internal: the table is an execution detail,
    /// not part of the step's identity.</summary>
    internal byte[]? Lut { get; init; }

    /// <summary>
    /// What this step allocates privately, per worker, for a band of <c>height</c> rows — or null when the
    /// operator has not declared its footprint. Read from the definition; <c>MemoryEstimator</c> turns it into the
    /// per-worker term and refuses a ceiling it cannot enforce.
    /// </summary>
    public Func<int, int, int, WorkingFormat, long>? Scratch => Definition.Contract.Workspace.Estimate;

    /// <summary>
    /// True when the kernel reads the whole source image and not just its window — the general convolution's
    /// Mirror and Wrap borders reflect or wrap about the <b>image</b> edge, and a band-only source cannot supply
    /// that. A streaming executor must refuse such a plan instead of handing the kernel a band and letting it
    /// reflect about the band edge, which would seam.
    /// </summary>
    internal bool NeedsWholeSource => Definition.Contract.Footprint.CoversWholeImage;
}

/// <summary>
/// Called after a step finished, while that step's output is still alive.
/// <para>
/// <b>The view is only valid for the duration of the call.</b> The buffer behind it is the plan's
/// ping-pong slot: it becomes the next step's source and is disposed on the following iteration.
/// Copy whatever you need — and expect the copy to cost more than the step did, so this is a
/// verification hook, not something to leave switched on in production.
/// </para>
/// </summary>
/// <param name="index">Zero-based step index.</param>
/// <param name="name">The step's name, as passed to <c>ProcessingPlan.Add</c>.</param>
/// <param name="result">The step's full output.</param>
public delegate void PlanObserver(int index, string name, PixelView result);

/// <summary>
/// A sequence of operators executed over one source with a bounded working set: same-size steps run in row
/// bands, so a neighbourhood kernel only ever sees its own band plus its halo.
/// <para>
/// The destination of each step is one buffer the size of the image — that part is unavoidable — but the
/// scratch a kernel allocates inside a call is band-sized, which is what keeps a large-radius filter from
/// materialising several full planes.
/// </para>
/// <para>
/// <see cref="OpCategory.Global"/> steps (histogram, quantise, CLAHE) still run whole: their answer depends on
/// every pixel, so splitting them would change the result. <see cref="OpCategory.Geometric"/> steps are
/// rejected — they change the image size, which a same-size chain cannot represent.
/// </para>
/// </summary>
public sealed class ProcessingPlan
{
    /// <summary>Reference row count for the pixel target at width 1920. An explicit zero selects automatic sizing.</summary>
    public const int DefaultBandRows = 128;

    /// <summary>Target pixel count used when sizing automatic strips and neighbourhood blocks.</summary>
    /// <remarks>Parallel grain, support and live storage can change the selected height. The pixel count
    /// alone does not determine the working set or whether an operator's data will fit in cache.</remarks>
    public const int DefaultBandPixels = 128 * 1920;

    /// <summary>Target extra input rows per useful row for an independent strip.</summary>
    /// <remarks>For an interior strip of height h and vertical radius r this ratio is 2r/h.
    /// The project target of 0.25 gives h &gt;= 8r before balancing and clipping. A continuous
    /// horizontal ring does not restart at block boundaries. See docs/theory-baseline.md, section 2.</remarks>
    internal const double HaloRedundancyBudget = 0.25;

    internal static int HaloFloor(int radius, int height) =>
        (int)Math.Min(height, Math.Ceiling(2.0 * radius / HaloRedundancyBudget));

    private readonly List<PlanStep> _steps = [];
    private int _resizeWidth;
    private int _resizeHeight;
    private Resampler _resizeResampler;
    private ReadOnlyCollection<PlanStep>? _readOnlySteps;

    /// <summary>Bumped on every <c>Add</c>; the execution cache below is keyed on it.</summary>
    private int _version;

    internal int Version => Volatile.Read(ref _version);

    // A single immutable binding is safe to publish to concurrent readers. The version and geometry
    // travel with its result so a cache hit cannot combine fields from two different executions.
    private PhysicalRun? _bound;

    internal static void ValidateInputs(IReadOnlyList<PlanStep> steps)
    {
        foreach (var step in steps)
            if (step.SecondaryOwner is { IsDisposed: true })
                throw new ObjectDisposedException(nameof(WorkingBuffer),
                    $"The second input of step '{step.Name}' was disposed; it must stay rented until the plan finishes.");
    }

    internal PhysicalRun Bind(int width, int height, WorkingFormat format, ExecuteOptions options, bool observe = false)
    {
        var key = PhysicalRun.BindKey(Volatile.Read(ref _version), width, height, format, BandRows, options, observe);
        var cached = Volatile.Read(ref _bound);
        if (cached?.Binding == key) return cached;
        var run = new PhysicalRun(_steps, key, ResizeSpec);
        Volatile.Write(ref _bound, run);
        return run;
    }

    /// <summary>The frozen defaults: fusion on, no diagnostics, no ceiling, no cancellation.</summary>
    private static readonly ExecuteOptions DefaultOptions = new();

    /// <summary>The steps, in execution order.</summary>
    /// <remarks>
    /// Wrapped, not cast: returning the backing <see cref="List{T}"/> as <see cref="IReadOnlyList{T}"/> still hands
    /// out an object a caller can cast back and mutate, which would change a plan between its estimate and its run.
    /// </remarks>
    public IReadOnlyList<PlanStep> Steps
    {
        get
        {
            // Publish once, without the `??=` race: two threads executing the same plan would both build a wrapper,
            // and a reader could otherwise observe the field before the wrapper's own fields were written. The hit
            // path is one Volatile read — this property is on every Execute.
            var cached = Volatile.Read(ref _readOnlySteps);
            if (cached is not null)
                return cached;

            var created = _steps.AsReadOnly();
            return Interlocked.CompareExchange(ref _readOnlySteps, created, null) ?? created;
        }
    }

    /// <summary>Whether the plan ends with a size change.</summary>
    public bool HasResize => _resizeWidth > 0;

    /// <summary>The trailing resize, for the compiled path; null when there is none.</summary>
    internal (int Width, int Height, Resampler Resampler)? ResizeSpec =>
        HasResize ? (_resizeWidth, _resizeHeight, _resizeResampler) : null;

    /// <summary>
    /// Ends the plan with a resize. Steps before it run at the source size, the resize changes it, and nothing may be
    /// added after — a plan with a resize <em>between</em> steps is not expressible yet (§6.7).
    /// <para>For a streamed run the rows are resized as they are produced, so the size change never becomes an
    /// intermediate image; for <see cref="Execute"/> the same-size steps run first and the result is resampled.</para>
    /// <para>In memory the idiomatic form is <c>image.Pipe().Resize(width, height)</c>; this exists so a file pipeline
    /// (<c>ImageTranscode</c>), which has no <c>Image</c> to pipe, can describe the same chain in one pass.</para>
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A dimension is not positive.</exception>
    /// <exception cref="InvalidOperationException">The plan already ends with a resize.</exception>
    public ProcessingPlan Resize(int width, int height, Resampler resampler = Resampler.Bicubic)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (HasResize)
            throw new InvalidOperationException(
                "The plan already ends with a resize; a second one is a second call, not a second step.");

        _resizeWidth = width;
        _resizeHeight = height;
        _resizeResampler = resampler;
        Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>Appends another plan's steps. Used by the file builder to keep one plan per side of a resize.</summary>
    internal void Append(ProcessingPlan other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (HasResize || other.HasResize)
            throw new InvalidOperationException("A plan that ends with a resize cannot be merged with another.");
        if (other._steps.Count == 0)
            return;

        _steps.AddRange(other._steps);
        Interlocked.Increment(ref _version);
    }

    /// <summary>The size <see cref="Execute"/> and a streamed run produce for a given input.</summary>
    public (int Width, int Height) OutputSize(int width, int height) =>
        HasResize ? (_resizeWidth, _resizeHeight) : (width, height);

    /// <summary>
    /// Whether this plan can run against a forward-only row source (<see cref="TryExecuteTo"/>): every step must be
    /// able to produce its output from a band of rows. A <see cref="OpCategory.Global"/> or
    /// <see cref="OpCategory.Composite"/> step cannot, and neither can a step whose kernel reads the whole image
    /// (the general convolution's Mirror and Wrap borders).
    /// <para>A refused plan is refused, not approximated: run it over a whole image instead. The answer depends on
    /// the plan alone, so a caller can decide before it opens a stream it could not re-read.</para>
    /// </summary>
    public StreamRefusal CanStream() => StreamingExecutor.Classify(_steps, out _);

    /// <summary>
    /// Runs the plan over a forward-only row source, writing finished rows to <paramref name="sink"/>: the
    /// file-level streaming counterpart of <see cref="Execute"/>. Nothing but a band of rows and the operators'
    /// own scratch is ever held, so memory does not grow with the image height.
    /// <para>The result is byte-identical to <c>Execute</c> over the same pixels: both use the same halo
    /// recursion. An empty plan is a straight copy of the rows.</para>
    /// <para>
    /// This entry point has no pool parameter, so the band windows come from <c>ArrayPixelPool.Shared</c>; the
    /// compiled file path forwards the pool its caller supplied. Either way the windows are pooled and returned, not
    /// allocated per band.
    /// </para>
    /// <para>
    /// The plan the planner returned is the plan that runs: one row source per operator section, linked as a pull
    /// chain, so <see cref="StreamResult.Execution"/>'s sections and working-set figure describe the stages rather than
    /// a shape that was considered and dropped. <see cref="CanStream"/> says whether the plan can stream, not what its
    /// halo costs.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">The source reports a non-positive size.</exception>
    /// <exception cref="InvalidDataException">The source ends before its declared height.</exception>
    /// <exception cref="InvalidOperationException"><see cref="ExecuteOptions.MaxWorkingBytes"/> cannot be met, or
    /// cannot be enforced because a step declares no scratch and
    /// <see cref="ExecuteOptions.AllowUnestimatedScratch"/> is false.</exception>
    /// <exception cref="OperationCanceledException">The token in <paramref name="options"/> was cancelled.</exception>
    public StreamResult TryExecuteTo(IRowSource source, IRowSink sink, ExecuteOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sink);
        var execute = options ?? new ExecuteOptions();

        // Strict streaming: the planner admits only the Stream candidate, using the source's real geometry, so a
        // budget or a step that needs whole rows is refused before the sink is touched. The executor below then
        // runs the same strict path; it cannot switch to a whole-image fallback.
        var recipe = new PipelineRecipeBuilder();
        foreach (var step in _steps)
            recipe.Append(step.Definition, step.Lut, step.Secondary);
        if (HasResize)
            recipe.Append(GeometryDescriptor.Resize(_resizeWidth, _resizeHeight, _resizeResampler));
        var decision = ExecutionPlanner.Plan(new ExecutionRequest
        {
            Recipe = recipe.Build(),
            Width = source.Width,
            Height = source.Height,
            Format = source.Format,
            Source = SourceCapabilities.ForwardOnly,
            Sink = SinkCapabilities.RowWritable,
            Preferred = ExecutionBackend.Stream,
            Policy = ExecutionPolicy.RequireStreaming,
            Execute = execute,
            BandRows = BandRows,
        });

        if (!decision.Succeeded)
        {
            var failure = decision.TerminalRefusal ?? decision.Refusal!;
            if (failure.Reason == ExecutionRefusalReason.Capability)
            {
                var refusal = StreamingExecutor.Classify(_steps, out var refusingStep);
                return new StreamResult(
                    refusal == StreamRefusal.None ? StreamRefusal.StepNeedsWholeSource : refusal, 0, 0, 0)
                {
                    RefusingStep = refusingStep,
                    Execution = decision.ToReport(OutputStrategy.Banded),
                };
            }

            throw failure.Reason is ExecutionRefusalReason.Budget or ExecutionRefusalReason.BudgetUnverifiable
                ? new InvalidOperationException(failure.Message)
                : new NotSupportedException(failure.Message);
        }

        // Execute the plan the planner produced, not the step list it was produced from: the sections the report
        // names are then the stages that run, and one working-set figure covers both.
        var result = StreamingExecutor.Execute(decision.Plan!, source, sink, execute);
        return result with { Execution = decision.ToReport(OutputStrategy.Banded) };
    }

    /// <summary>
    /// Whether this plan can run over a rectangle of a <see cref="IRegionSource"/>. The conditions are the same as
    /// <see cref="CanStream"/> — a <see cref="OpCategory.Global"/> or <see cref="OpCategory.Composite"/> step, or one
    /// whose kernel reads the whole image, cannot produce its output from a window.
    /// </summary>
    public RegionRefusal CanExecuteRegion() => RegionExecutor.Classify(_steps, HasResize, out _);

    /// <summary>
    /// Runs the plan over <paramref name="region"/> only, reading through <paramref name="source"/>: the
    /// two-dimensional counterpart of <see cref="Execute"/>. The result is byte-identical to
    /// <c>Execute(whole).Slice(region)</c> for every pixel of the region.
    /// <para>Nothing is written when the plan is refused. Memory is the windows plus the operators' declared
    /// scratch, and does not grow with the source's width or height. The destination is the caller's: this call does
    /// not rent it, so it is not part of the estimate or the reservation — the facade and the tile walk reserve the
    /// targets they rent.</para>
    /// </summary>
    /// <exception cref="ArgumentException">The region is empty or lies outside the source, or the destination is not
    /// the region's size or format.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="BandRows"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException"><see cref="ExecuteOptions.MaxWorkingBytes"/> cannot be met, or
    /// cannot be enforced because a step declares no scratch and
    /// <see cref="ExecuteOptions.AllowUnestimatedScratch"/> is false.</exception>
    /// <exception cref="OperationCanceledException">The token in <paramref name="options"/> was cancelled.</exception>
    public RegionResult TryExecuteRegion(IRegionSource source, ImageRect region, PixelView destination,
        ExecuteOptions? options = null, IPixelPool? pool = null) =>
        RegionExecutor.Execute(this, source, region, destination, options, pool);

    /// <summary>Rows per band, or 0 to let the executor size the band for the chain and the image.</summary>
    /// <remarks>
    /// Zero is the sentinel, so every positive value — 128 included — is a geometry request the executor honours.
    /// That is deliberately different from "leave it alone and get the policy": a caller who asked for 128 rows
    /// gets 128 rows, and only the caller who asked for nothing gets the halo- and cache-aware band. The same
    /// convention already governs <c>CompileOptions.BandRows</c> and <c>ExecutionRequest.BandRows</c>.
    /// </remarks>
    public int BandRows { get; init; }

    // Internal on purpose: a caller who can pass a halo can pass the wrong one, and the wrong one does not
    // throw - it returns a wrong pixel at a band boundary. Plans are built from ImageOps, which owns the number.
    internal ProcessingPlan Add(string name, OpCategory category, OpKernel kernel, int haloX = 0, int haloY = 0) =>
        Add(name, category, kernel, haloX, haloY, scratch: null);

    /// <summary>
    /// Appends an operator that carries its own support radius. This is the only public way to add a step: a
    /// caller cannot state a halo, so a caller cannot state one wrongly.
    /// </summary>
    public ProcessingPlan Add(ImageOp op)
    {
        ArgumentNullException.ThrowIfNull(op);
        if (op.Kernels.SecondKernel is not null || op.Kernels.WholeImageSecond is not null)
            throw new InvalidOperationException(
                $"The step '{op.Name}' needs its second input injected; use Add(operator, second) so the plan " +
                "records the view.");
        return AddCore(op, secondary: null);
    }

    /// <summary>
    /// Appends an operator whose second input is supplied here and recorded on the step: the executor reads the
    /// view from the plan, the compiler derives the port's regions from the same contract, and the caller keeps
    /// ownership — the view must stay valid until the plan finishes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The plan holds a reference to the memory, not a copy of it. Returning a rented buffer before the plan
    /// finishes hands the pixels to the pool while the executor is still reading them, and the result is another
    /// band's data in the composite — a wrong image, not a throw.
    /// </para>
    /// <para>
    /// <b>This overload cannot check that.</b> A view carries no owner, so the executor cannot tell a live buffer
    /// from one that went back to the pool. Use <see cref="Add(ImageOp, WorkingBuffer)"/> unless the second input
    /// lives in memory the engine does not pool: that overload records the buffer and refuses to run once it has
    /// been disposed.
    /// </para>
    /// </remarks>
    /// <param name="op">The operator; it must declare a second input and an injectable kernel.</param>
    /// <param name="second">The second input, in the format its port accepts.</param>
    /// <exception cref="ArgumentException">The operator has no injectable second input, or the format is not accepted.</exception>
    public ProcessingPlan Add(ImageOp op, PixelView second) => AddValidated(op, second, owner: null);

    /// <summary>
    /// Appends an operator whose second input is a pooled buffer the plan holds a reference to, so a buffer that
    /// went back to its pool is reported instead of read.
    /// </summary>
    /// <remarks>
    /// The plan does not take ownership: it never disposes <paramref name="second"/>, it only keeps the reference so
    /// <see cref="Execute(PixelView,IPixelPool?,PlanObserver?)"/> can fail fast when it has been disposed. The
    /// reference also keeps the buffer out of the collector, so a caller who finishes with the plan should let it
    /// go rather than hold it for the life of the process.
    /// </remarks>
    /// <param name="op">The operator; it must declare a second input and an injectable kernel.</param>
    /// <param name="second">The second input, in the format its port accepts.</param>
    /// <exception cref="ObjectDisposedException"><paramref name="second"/> is already disposed.</exception>
    /// <exception cref="ArgumentException">The operator has no injectable second input, or the format is not accepted.</exception>
    public ProcessingPlan Add(ImageOp op, WorkingBuffer second)
    {
        ArgumentNullException.ThrowIfNull(second);
        return AddValidated(op, second.View, second);
    }

    private ProcessingPlan AddValidated(ImageOp op, PixelView second, WorkingBuffer? owner)
    {
        ArgumentNullException.ThrowIfNull(op);
        if (op.Contract.Inputs.Count < 2 ||
            (op.Kernels.SecondKernel is null && op.Kernels.WholeImageSecond is null))
            throw new ArgumentException(
                $"The operator '{op.Name}' does not declare an injectable second input.", nameof(op));
        if (second.Width <= 0 || second.Height <= 0)
            throw new ArgumentException("The second input is empty.", nameof(second));
        if (!Supports(op.Contract.Inputs[1].Formats, second.Format))
            throw new ArgumentException(
                $"The second input is {second.Format}, which '{op.Name}' does not accept on that port.", nameof(second));

        return AddCore(op, second, owner);
    }

    private ProcessingPlan AddCore(ImageOp op, PixelView? secondary, WorkingBuffer? owner = null)
    {
        if (op.Category == OpCategory.Geometric)
            throw new NotSupportedException(
                "A geometric step changes the image size, which a same-size plan cannot represent; run it outside the plan.");
        if (op.Contract.Output.Format is { } outputFormat)
            throw new NotSupportedException(
                $"The step '{op.Name}' changes the working format to {outputFormat}; a same-size plan keeps one " +
                "format, so run it as a compiled recipe section instead.");
        if (HasResize)
            throw new InvalidOperationException(
                "A resize ends the plan; add the steps before processing the size change, or run the resize outside.");

        _steps.Add(new PlanStep(op, secondary: secondary, owner: owner));
        Interlocked.Increment(ref _version);
        return this;
    }

    private static bool Supports(WorkingFormatMask mask, WorkingFormat format) => mask.HasFlag(format switch
    {
        WorkingFormat.Rgba8 => WorkingFormatMask.Rgba8,
        WorkingFormat.Rgba16 => WorkingFormatMask.Rgba16,
        WorkingFormat.Rgba32F => WorkingFormatMask.Rgba32F,
        _ => WorkingFormatMask.None,
    });

    /// <summary>Appends a step that also declares its own scratch. Tests and the benchmark harness use this to
    /// build plans whose operators are not in <see cref="PlanOps"/>.</summary>
    /// <param name="scratch">What the step allocates per worker for a band of the given height; null when nothing
    /// is known, which the budget reports as a lower bound rather than as zero.</param>
    /// <param name="needsWholeSource">The kernel reads the whole image, not just its window.</param>
    internal ProcessingPlan Add(string name, OpCategory category, OpKernel kernel, int haloX, int haloY,
        Func<int, int, int, WorkingFormat, long>? scratch, bool needsWholeSource = false)
    {
        if (category == OpCategory.Geometric)
            throw new NotSupportedException(
                "A geometric step changes the image size, which a same-size plan cannot represent; run it outside the plan.");

        return Add(ImageOp.AdHoc(name, category, haloX, haloY, kernel, scratch, needsWholeSource));
    }

    /// <summary>
    /// Builds a plan from steps a <c>PipelineCompiler</c> already validated and segmented. No re-validation: the
    /// compiler produced these from <see cref="ImageOp"/> definitions, so the halos and scratch are the same ones
    /// the definition carries.
    /// </summary>
    internal static ProcessingPlan FromCompiled(IReadOnlyList<PlanStep> steps, int bandRows)
    {
        // Zero means "use the policy"; anything else is the geometry the compiler was given and is passed through.
        var plan = bandRows > 0 ? new ProcessingPlan { BandRows = bandRows } : new ProcessingPlan();
        foreach (var step in steps)
            plan._steps.Add(step);
        Interlocked.Increment(ref plan._version);
        return plan;
    }

    /// <summary>
    /// Appends a point step defined by an explicit 4×256 byte table (R, G, B, A — 1024 bytes). Consecutive
    /// table steps are composed into one table at execution time and run in a single pass over the band,
    /// which is exact because each step in the chain quantises to bytes anyway. Rgba8 only: another
    /// working format throws <see cref="NotSupportedException"/> when the plan runs (no silent fallback).
    /// </summary>
    /// <param name="name">Stable name, used in diagnostics.</param>
    /// <param name="rgbaTable">Four 256-entry tables, concatenated: R then G then B then A.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or the table is not 1024 bytes.</exception>
    public ProcessingPlan AddPointLut(string name, ReadOnlySpan<byte> rgbaTable)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (rgbaTable.Length != 4 * 256)
            throw new ArgumentException(
                $"The table must be 4 channels × 256 entries, not {rgbaTable.Length} bytes.", nameof(rgbaTable));

        if (HasResize)
            throw new InvalidOperationException(
                "A resize ends the plan; add the steps before processing the size change, or run the resize outside.");

        var table = rgbaTable.ToArray();
        _steps.Add(new PlanStep(ImageOp.PointLut(name, table), table));
        Interlocked.Increment(ref _version);
        return this;
    }

    /// <summary>
    /// Runs every step and returns a new buffer. Same-size steps run in row bands; global and composite
    /// steps run whole.
    /// <para><b>Kernels may be invoked concurrently.</b> Bands execute in parallel, so a kernel must be
    /// thread-safe and must only touch the rows inside <c>destinationRect</c>. This changed on 2026-11-06:
    /// the band loop used to be a plain sequential <c>for</c>, which left the whole plan single-threaded and
    /// depended on each operator's own <c>Parallel.For</c> re-entering the pool once per band. Parallel bands
    /// took a three-step point chain from 14.5 ms to 10.1 ms and a blur chain from 67.3 ms to 25.9 ms.</para>
    /// <para><b>Consecutive band-able steps are costed for fusion by default.</b> Each segment runs through band-sized
    /// windows (up to two per worker) instead of one full-size buffer per step, and the output is byte-identical
    /// to the step-by-step path — <c>ExecuteOptions.AllowFusion = false</c> restores it. A
    /// <see cref="PlanObserver"/> forces the step-by-step path, because the observer has to see every
    /// full-size intermediate; that fallback is reported as
    /// <see cref="FusionFallbackReason.ObserverPresent"/>.</para>
    /// </summary>
    /// <param name="source">The input pixels.</param>
    /// <param name="pool">Where the intermediate and output buffers are rented.</param>
    /// <param name="observe">Optional per-step hook, called while the step's output is still alive. Off by
    /// default: the callback is invoked on the calling thread, once per step, after that step finished.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="BandRows"/> is not positive.</exception>
    public WorkingBuffer Execute(PixelView source, IPixelPool? pool = null, PlanObserver? observe = null) =>
        ExecuteWithOptions(source, DefaultOptions, pool, observe);

    /// <summary>Runs the plan with explicit execution knobs. See
    /// <see cref="ExecuteWithOptions(PixelView,ExecuteOptions,out PlanReport?,IPixelPool?,PlanObserver?)"/>
    /// for the full contract.</summary>
    public WorkingBuffer ExecuteWithOptions(PixelView source, ExecuteOptions options,
        IPixelPool? pool = null, PlanObserver? observe = null) =>
        ExecuteWithOptions(source, options, out _, pool, observe);

    /// <summary>Runs the plan with explicit execution knobs and optionally collects a
    /// <see cref="PlanReport"/>.</summary>
    /// <param name="source">The input pixels.</param>
    /// <param name="options">Degree, working-set ceiling, fusion switch, diagnostics and cancellation.</param>
    /// <param name="report">The diagnostics report, or null when <c>options.Diagnostics</c> is off. With
    /// diagnostics off no report object, timing call or pool wrapper is created.</param>
    /// <param name="pool">Where buffers are rented. Defaults to <c>ArrayPixelPool.Shared</c>.</param>
    /// <param name="observe">Forces the step-by-step path when present.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="BandRows"/> is not positive.</exception>
    /// <exception cref="InvalidOperationException">The estimated working set exceeds
    /// <see cref="ExecuteOptions.MaxWorkingBytes"/>.</exception>
    public WorkingBuffer ExecuteWithOptions(PixelView source, ExecuteOptions options, out PlanReport? report,
        IPixelPool? pool = null, PlanObserver? observe = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        var run = Bind(source.Width, source.Height, source.Format, options, observe is not null);
        return ExecuteBound(run, source, options, out report, pool, observe);
    }

    internal static WorkingBuffer ExecuteBound(PhysicalRun run, PixelView source, ExecuteOptions options,
        out PlanReport? report, IPixelPool? pool, PlanObserver? observe)
    {
        var execution = run.Steps;
        report = null;
        options.CancellationToken.ThrowIfCancellationRequested();
        if (execution.Count == 0 && run.TrailingResize is null)
        {
            var bytes = (long)source.Width * source.Height * source.Format.BytesPerPixel();
            if (options.MaxWorkingBytes > 0 && bytes > options.MaxWorkingBytes)
                throw new InvalidOperationException(
                    $"Copying an empty plan needs {bytes} bytes, above ExecuteOptions.MaxWorkingBytes = {options.MaxWorkingBytes}.");
            using var copyLease = options.Workspace?.Reserve(bytes, "empty plan destination");

            // The empty plan is a copy, and it was the one run that left `report` null while diagnostics was on —
            // `FusionFallbackReason.EmptyPlan` existed but nothing could produce it. "Nothing was compiled, the
            // source was copied" is exactly what that value says, so the report is built here too. The copy rents
            // one destination, so the counters are measured instead of being written down as zeros.
            var copyCounting = options.Diagnostics ? new CountingPool(pool ?? ArrayPixelPool.Shared) : null;
            var copyStartTicks = options.Diagnostics ? Stopwatch.GetTimestamp() : 0;
            var copy = Geometry.Transforms.Copy(source, (IPixelPool?)copyCounting ?? pool);
            if (options.Diagnostics)
            {
                report = new PlanReport
                {
                    SegmentCount = 0,
                    Segments = [],
                    FallbackReason = FusionFallbackReason.EmptyPlan,
                    // One sequential pass on the caller's thread: no band loop ran. `RowParallel.LastWorkerCount`
                    // is thread-static and is not reset by a copy, so reading it here would report the last other
                    // call's degree.
                    WorkerCount = 1,
                    BandCount = 0,
                    PoolRentCount = copyCounting!.Rents,
                    PoolReturnCount = copyCounting.Returns,
                    ElapsedTicks = Stopwatch.GetTimestamp() - copyStartTicks,
                    Execution = new ExecutionReport
                    {
                        SelectedMode = ExecutionMode.Materialized,
                        RequestedPolicy = options.Policy,
                        FallbackReason = ExecutionFallbackReason.None,
                        OutputStrategy = OutputStrategy.Buffered,
                        Steps = [],
                        PredictedWorkingBytes = bytes,
                        PeakWorkingBytes = copyCounting.PeakBytes,
                        Passes = 1,
                        SourceReads = 1,
                        ReplayRequired = false,
                        BudgetBestEffort = false,
                        PlanningTicks = 0,
                    },
                };
            }

            return copy;
        }

        // A recorded second input is only a live reference while it is still rented. The executor reads it from band
        // workers at a point where a returned buffer holds some other band's pixels: check here, once, rather than
        // let a wrong image through. Only Add(operator, WorkingBuffer) can be checked at all — a bare view has no
        // owner to ask.
        ValidateInputs(execution);

        var width = source.Width;
        var height = source.Height;
        var segments = run.Segments;
        var reason = observe is not null ? FusionFallbackReason.ObserverPresent
            : !options.AllowFusion ? FusionFallbackReason.AllowFusionDisabled
            : run.HasCategoryBoundary ? FusionFallbackReason.CategoryBoundary : FusionFallbackReason.None;
        var estimate = run.Estimate;
        WorkingSetBudget.Ensure(estimate.PeakBytes, estimate.UndeclaredSteps, execution.Count, options,
            run.TrailingResize is null ? "The plan" : "Resize plan");
        using var workspaceLease = options.Workspace?.Reserve(estimate.PeakBytes, "plan");

        var counting = options.Diagnostics ? new CountingPool(pool ?? ArrayPixelPool.Shared) : null;
        var execPool = (IPixelPool?)counting ?? pool;
        var startTicks = options.Diagnostics ? Stopwatch.GetTimestamp() : 0;
        var cancellation = options.CancellationToken;

        var current = source;
        WorkingBuffer? owned = null;
        // The buffer rented for the CURRENT segment, until ownership is handed over to `owned`.
        // Without this, a kernel or observer throwing between Rent and the hand-over leaked a
        // whole image-sized buffer: the catch below only ever disposed the previous step's frame.
        WorkingBuffer? pending = null;

        try
        {
            foreach (var segment in segments)
            {
                var first = segment.First;
                var count = segment.Count;
                var bandRows = segment.Rows;
                cancellation.ThrowIfCancellationRequested();

                WorkingBuffer destination;
                if (segment.Layout.Owners > 0)
                {
                    destination = FusedExecutor.ExecuteSegment(current, execution, first, count, segment.Layout,
                        cancellation, execPool);
                    pending = destination;
                }
                else
                {
                    var step = execution[first];
                    // Initialise a folded table once on the caller after admission, before launching workers.
                    if (run.OriginalCount[first] > 1) step.Definition.Kernels.Prepare?.Invoke(current.Width, current.Height, current.Format);
                    var whole = new ImageRect(0, 0, width, height);

                    var requirements = step.Definition.Contract.Requirements;
                    if (segment.Whole)
                    {
                        var degree = segment.Workers;
                        using var topLevel = RowParallel.EnterTopLevel(degree);
                        if (step.Definition.Kernels.OwnedResult is { } ownedResult)
                        {
                            destination = ownedResult(current, execPool);
                            pending = destination;
                            if (destination.Width != width || destination.Height != height ||
                                destination.Format != current.Format)
                                throw new InvalidOperationException($"Step '{step.Name}' returned an incompatible output.");
                        }
                        else
                        {
                            destination = WorkingBuffer.Rent(width, height, current.Format, execPool);
                            pending = destination;
                            step.Invoke(current, destination.View, whole, whole);
                        }
                    }
                    else
                    {
                        destination = WorkingBuffer.Rent(width, height, current.Format, execPool);
                        pending = destination;
                        if (segment.Workers == 1)
                        {
                            RowParallel.LastWorkerCount = 1;
                            using var singleThread = RowParallel.EnterTopLevel(1);
                            using var lease = FloatScratch.RentExecution();
                            using var scope = lease.Enter();
                            // One worker is a plain loop: RowParallel would wrap it in a delegate, and that
                            // closure is a per-call allocation for a path that is meant to be allocation-free.
                            var bands = segment.Bands;
                            for (var b = 0; b < bands; b++)
                            {
                                cancellation.ThrowIfCancellationRequested();
                                var top = b * bandRows;
                                var band = new ImageRect(0, top, width, Math.Min(bandRows, height - top));
                                step.Invoke(current, destination.View, band,
                                    MapSource(band, step.HaloX, step.HaloY, width, height));
                            }
                        }
                        else
                        {
                            // Without fusion a band is just a unit of work for one worker, so it is sized for the
                            // thread count rather than for the fusion window: at 360 rows and 128-row bands the old
                            // split gave three workers on a sixteen-core machine and lost 40-80% to the stepwise
                            // chain it was supposed to match (`fusion` mode, "点算子 ×3" at 640×360).
                            var stepwiseBands = segment.Bands;
                            var stepwiseRows = segment.Rows;

                            RowParallel.ForBands(stepwiseBands, (start, end) =>
                            {
                                using var lease = FloatScratch.RentExecution();
                                using var scope = lease.Enter();
                                for (var b = start; b < end; b++)
                                {
                                    var top = b * stepwiseRows;
                                    var band = new ImageRect(0, top, width, Math.Min(stepwiseRows, height - top));
                                    step.Invoke(current, destination.View, band,
                                        MapSource(band, step.HaloX, step.HaloY, width, height));
                                }
                            }, segment.Workers, cancellation);
                        }
                    }

                }

                // An observer sees every logical step, including a single step scheduled by columns.
                // Keep the result pending until the callback succeeds so a throwing observer cannot leak it.
                observe?.Invoke(run.FirstOriginal[first], execution[first].Name, destination.View);
                owned?.Dispose();
                owned = destination;
                pending = null;
                current = destination.View;
            }
            if (run.TrailingResize is { } resize)
            {
                pending = Resample.ExecuteBound(current, resize, execPool, cancellation);
                owned?.Dispose();
                owned = pending;
                pending = null;
            }
        }
        catch
        {
            // `pending` and `owned` never point at the same buffer: pending is cleared as soon as
            // ownership is handed over. Disposing both exactly once covers kernel, band-worker,
            // observer and hand-over failures without a double release.
            pending?.Dispose();
            pending = null;
            owned?.Dispose();
            owned = null;
            throw;
        }

        if (options.Diagnostics)
        {
            var described = DescribeSegments(execution, segments, run.FirstOriginal, run.OriginalCount);
            var reportedSteps = new List<string>(segments.Length + 1);
            foreach (var segment in segments) reportedSteps.Add($"OperatorRun x{segment.Count}");
            if (run.TrailingResize is not null)
            {
                described.Add(new PlanSegment(run.OriginalCount.Sum(), 1, false, "Resize"));
                reportedSteps.Add("Resize");
            }
            report = new PlanReport
            {
                SegmentCount = described.Count,
                Segments = described,
                FallbackReason = reason,
                WorkerCount = RowParallel.LastWorkerCount,
                BandCount = run.BandCount,
                PoolRentCount = counting!.Rents,
                PoolReturnCount = counting.Returns,
                ElapsedTicks = Stopwatch.GetTimestamp() - startTicks,
                Execution = new ExecutionReport
                {
                    SelectedMode = ExecutionMode.Materialized,
                    RequestedPolicy = options.Policy,
                    FallbackReason = ExecutionFallbackReason.None,
                    OutputStrategy = OutputStrategy.Buffered,
                    Steps = reportedSteps.ToArray(),
                    PredictedWorkingBytes = estimate.PeakBytes,
                    PeakWorkingBytes = counting.PeakBytes,
                    // The in-memory view is read once and needs no replay; there is no second pass to report.
                    Passes = 1,
                    SourceReads = 1,
                    ReplayRequired = false,
                    BudgetBestEffort = estimate.UndeclaredSteps > 0,
                    // No planner ran: this entry point executes a plan it was handed, so there is no planning
                    // cost to attribute. 0 means "not measured", not "free".
                    PlanningTicks = 0,
                },
            };
        }

        return owned!;
    }

    /// <summary>The band height for this image: the caller's, or the pixel budget expressed in rows.</summary>
    internal int BandRowsFor(int width, int height) => ResolveBandRows(width, height, _steps, BandRows);

    /// <summary>The same automatic band policy for concrete execution and geometry-only workspace estimates.</summary>
    internal static int ResolveBandRows(int width, int height, IReadOnlyList<PlanStep> steps, int bandRows = 0, int degree = 0)
    {
        if (bandRows > 0)
            return bandRows;

        // The pixel target limits the payload on wide images, and
        // height/degree keeps it small enough to keep every worker busy on short ones. Without the second bound a
        // 1920-wide budget gives 640×360 a single band of 384 rows — one worker for the whole image.
        var byPixels = DefaultBandPixels / Math.Max(1, width);
        var byThreads = Math.Max(8, height / RowParallel.ResolveDegree(degree));
        var rows = Math.Clamp(Math.Min(byPixels, byThreads), 8, 1024);

        // An independent strip of h rows may read 2r extra rows. Bound this ratio against
        // useful work, not total work. This floor applies to strips that restart their
        // state. A continuous ring uses the separate block policy in FusionDecision.
        var byHalo = HaloFloor(MaxHaloOverSteps(steps), height);
        rows = Math.Max(rows, byHalo);

        // A step that pays a fixed setup per band raises the floor. The worker bound above assumes a band costs
        // nothing but its pixels, which holds for a point operator and does not hold for one that runs a whole-image
        // operator internally: the setup is constant while the work shrinks with the band, so fine bands stop paying.
        // Only a floor — a step with no such cost leaves it at 0 and keeps the parallelism its fine bands buy.
        rows = Math.Max(rows, MinBandRowsOverSteps(steps));

        // Never taller than the image: a floor larger than the frame would otherwise be clamped to 1024 and could
        // still exceed a short image, producing one band that is mostly halo.
        return Math.Min(rows, Math.Max(1, height));
    }

    /// <summary>The largest vertical halo among the steps this plan would run, or 0 when none reads context.</summary>
    private static int MaxHaloOverSteps(IReadOnlyList<PlanStep> steps)
    {
        var halo = 0;
        foreach (var step in steps)
        {
            var request = step.Definition.HaloY;
            if (request > halo)
                halo = request;
        }

        return halo;
    }

    /// <summary>
    /// The tallest band floor among the steps this plan would run, or 0 when none asks for one.
    /// </summary>
    /// <remarks>
    /// The maximum, not the sum: bands are shared by every step in the plan, so the most demanding step sets the
    /// floor and the others simply get taller bands than they need. Summing would multiply the image into one band.
    /// </remarks>
    private static int MinBandRowsOverSteps(IReadOnlyList<PlanStep> steps)
    {
        var floor = 0;
        foreach (var step in steps)
        {
            var request = step.Definition.MinBandRows;
            if (request > floor)
                floor = request;
        }

        return floor;
    }


    /// <summary>
    /// Bands for an unfused segment: enough to keep every worker busy, no finer than a few rows each.
    /// </summary>
    internal static int StepwiseBandCountFor(int height, int bandRows, int degree)
    {
        // The worker-sized split, but the band passed in is not just a starting point: BandRowsFor may already have
        // raised it because a step in this plan pays a fixed setup per band (ExecutionRequirements.MinBandRows).
        // Deriving the count from `height / 32` alone re-decided that question here, so an auto plan ran 16 bands of
        // 45 rows while the identical plan with BandRows = 64 ran 12 bands of 60 — the same pixels, 2.0x apart.
        // Use the smaller count to respect both limits before balancing the resulting strips.
        var byRows = Math.Max(1, height / 32);
        var workerBands = Math.Max(1, Math.Min(RowParallel.ResolveDegree(degree), byRows));
        var floorBands = Math.Max(1, (height + Math.Max(1, bandRows) - 1) / Math.Max(1, bandRows));
        return Math.Min(workerBands, floorBands);
    }

    private static List<PlanSegment> DescribeSegments(IReadOnlyList<PlanStep> steps,
        ReadOnlySpan<PhysicalSegment> segments, IReadOnlyList<int> firstOriginal, IReadOnlyList<int> originalCount)
    {
        var described = new List<PlanSegment>(segments.Length);
        foreach (var segment in segments)
        {
            var first = segment.First;
            var count = segment.Count;
            var name = steps[first].Name;
            var originalSteps = originalCount[first];
            for (var i = 1; i < count; i++)
            {
                name += " + " + steps[first + i].Name;
                originalSteps += originalCount[first + i];
            }

            described.Add(new PlanSegment(firstOriginal[first], originalSteps, count > 1, name));
        }

        return described;
    }

    /// <summary>The read rectangle of one band, clamped to the image. The stepwise band loop's only use of the halo
    /// contract; it delegates so there is one implementation of the clamping, not two that agree today.</summary>
    private static ImageRect MapSource(ImageRect band, int haloX, int haloY, int width, int height) =>
        HaloFootprint.Expand(band, haloX, haloY, width, height);
}
