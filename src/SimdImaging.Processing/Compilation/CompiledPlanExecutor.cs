using SimdImaging.Abstractions;
using SimdImaging.Processing.Contracts;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging.Processing.Compilation;

/// <summary>
/// Runs an immutable <see cref="CompiledExecutionPlan"/> on the backend it chose, using the executors that already
/// implement that backend. Both facades call this, so "the compiler said Stream" and "these rows were pulled" are the
/// same code path rather than two copies that agree by inspection.
/// </summary>
internal static class CompiledPlanExecutor
{
    /// <summary>
    /// Runs the plan over an in-memory image: operator sections become <see cref="ProcessingPlan"/>s, geometry
    /// sections call the reshape they carry. The source view is not disposed; the returned buffer is the caller's.
    /// </summary>
    internal static WorkingBuffer ExecuteFrame(CompiledExecutionPlan plan, PixelView source, IPixelPool? pool = null,
        ExecuteOptions? options = null, PlanObserver? observe = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Backend != ExecutionBackend.Frame)
            throw new InvalidOperationException($"Cannot run {plan.Backend} as a frame plan.");
        var physical = plan.Physical;
        options ??= physical.Defaults;
        physical.RequireSource(source.Width, source.Height, source.Format);
        options.CancellationToken.ThrowIfCancellationRequested();
        if (physical.Sections.Count == 0)
        {
            var bytes = checked((long)source.Width * source.Height * source.Format.BytesPerPixel());
            CheckBudget(options, checked(2 * bytes), "the empty frame plan copy");
            using var copy = options.Workspace?.Reserve(bytes, "empty frame plan destination");
            return Transforms.Copy(source, pool);
        }

        // A cached binding has no execution-owned state. A different degree or an observer needs a fresh
        // binding, while a different account or cancellation token can reuse the existing layout.
        if (physical.RequiresBinding(options, observe is not null))
            physical = physical.Rebind(plan, options, observe is not null);
        var budget = physical == plan.Physical ? plan.Workspace : WorkspacePlanner.Estimate(physical,
            ExecutionBackend.Frame, plan.Width, plan.Height,
            new SurfacePrefix(plan.Surface.Steps, plan.Surface.SourceLength, plan.Surface.ImportTarget is not null));
        budget.Ensure(plan.Recipe, options);
        using var reservation = options.Workspace?.Reserve(budget.BoundedBytes, "compiled frame");
        var inner = options.Workspace is null && options.MaxWorkingBytes == 0 ? options
            : options with { Workspace = null, MaxWorkingBytes = 0 };
        var current = source;
        var sourceBytes = checked((long)source.Width * source.Height * source.Format.BytesPerPixel());
        WorkingBuffer? owned = null;
        try
        {
            foreach (var bound in physical.Sections)
            {
                options.CancellationToken.ThrowIfCancellationRequested();
                var section = bound;
                var state = bound.State;
                var step = plan.Recipe.Steps[state.RecipeIndex];
                if (current.Width != state.InputWidth || current.Height != state.InputHeight)
                {
                    // Only a content-derived boundary can change the geometry after compilation.
                    var (width, height) = step.Geometry.Map(current.Width, current.Height);
                    state = state with { InputWidth = current.Width, InputHeight = current.Height,
                        OutputWidth = width, OutputHeight = height, Sampling = null };
                    section = PhysicalSection.Bind(state, step, bound.Operators, ExecutionBackend.Frame, inner,
                        physical.Observe);
                }
                var bytes = checked(section.FrameBytes + (owned is null ? 0 : sourceBytes));
                CheckBudget(options, bytes, step.Name);
                using var extra = bytes > budget.BoundedBytes
                    ? options.Workspace?.Reserve(bytes - budget.BoundedBytes, "content-dependent frame") : null;
                WorkingBuffer next;
                if (section.Run is { } run)
                {
                    PlanObserver? observer = observe is null ? null :
                        (index, name, view) => observe(state.FirstStep + index, name, view);
                    next = ProcessingPlan.ExecuteBound(run, current, inner, out _, pool, observer);
                }
                else if (section.FrameResize is { } resize)
                    next = Resample.ExecuteBound(current, resize, pool, options.CancellationToken);
                else
                {
                    using var topLevel = RowParallel.EnterTopLevel(section.Degree);
                    if (step is GeometryStep geometry) next = geometry.Reshape(current, pool);
                    else
                    {
                        var format = (OperatorStep)step;
                        var kernels = format.Operator.Kernels;
                        next = format.Second is { } second && kernels.WholeImageSecond is { } two
                            ? two(current, second) : kernels.WholeImage!(current, pool);
                    }
                }
                owned?.Dispose();
                owned = next;
                current = next.View;
            }
            return owned!;
        }
        catch { owned?.Dispose(); throw; }
    }

    /// <summary>
    /// Runs the plan one rectangle at a time through an <see cref="IRegionSource"/> and an
    /// <see cref="IRegionSink"/>; the per-tile work is <see cref="RegionExecutor"/>'s, the walk is
    /// <see cref="TileExecutor"/>'s.
    /// </summary>
    /// <exception cref="InvalidOperationException">The plan did not choose the tile backend.</exception>
    internal static void ExecuteTiles(CompiledExecutionPlan plan, IRegionSource source, IRegionSink sink,
        int tileWidth, int tileHeight, ExecuteOptions? options = null, IPixelPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Backend != ExecutionBackend.Tile)
            throw new InvalidOperationException(
                $"The compiler chose {plan.Backend}, so there is no tile walk to run ({plan.TileRefusal}).");

        var physical = plan.Physical;
        physical.RequireSource(source.Width, source.Height, source.Format);
        options ??= physical.Defaults;
        TileExecutor.Execute(plan.WholePlan, source, sink, tileWidth, tileHeight, options, pool,
            physical.RequiresBinding(options, false) ? null : physical.Region);
    }

    /// <summary>
    /// Builds the pull chain the stream backend promised: one <see cref="PlanRowSource"/> per operator section, one
    /// geometry wrapper per geometry section, all owned by the returned source. The caller disposes it when the sink
    /// has taken the last row.
    /// </summary>
    /// <exception cref="InvalidOperationException">The plan did not choose the stream backend.</exception>
    internal static IRowSource CreateStreamChain(CompiledExecutionPlan plan, IRowSource source,
        ExecuteOptions? options = null, IPixelPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(source);
        if (plan.Backend != ExecutionBackend.Stream)
            throw new InvalidOperationException($"Cannot build a pull chain for {plan.Backend} ({plan.StreamRefusal}).");
        var physical = plan.Physical;
        options ??= physical.Defaults;
        physical.RequireSource(source.Width, source.Height, source.Format);
        if (physical.RequiresBinding(options, false)) physical = physical.Rebind(plan, options, false);
        var budget = physical == plan.Physical ? plan.Workspace : WorkspacePlanner.Estimate(physical,
            ExecutionBackend.Stream, plan.Width, plan.Height, SurfacePrefix.None);
        budget.Ensure(plan.Recipe, options);
        options.CancellationToken.ThrowIfCancellationRequested();
        var owned = new List<IDisposable>(physical.Sections.Count + 1);
        IRowSource current = source;
        try
        {
            // The pull chain and its transfer buffer overlap. Reserve their sum before constructing any stage.
            var account = options.Workspace;
            if (account is not null) owned.Add(account.Reserve(budget.BoundedBytes, "compiled stream"));
            var inner = options with { Workspace = null, MaxWorkingBytes = 0 };
            foreach (var section in physical.Sections)
            {
                var state = section.State;
                if (current.Width != state.InputWidth || current.Height != state.InputHeight || current.Format != state.InputFormat)
                    throw new InvalidOperationException("A row stage returned a different shape from its contract.");
                var next = section.Rows is { } rows ? new PlanRowSource(rows, current, inner, pool)
                    : section.Sampling is { } sampling ? new ResizeRowSource(current, sampling, inner, section.StreamResize, pool)
                    : ((GeometryStep)plan.Recipe.Steps[state.RecipeIndex]).Wrap!(current, pool, inner);
                if (next is IDisposable disposable && !ReferenceEquals(next, current)) owned.Add(disposable);
                current = next;
            }
            return new OwnedRowChain(current, owned, account, physical.TransferRows);
        }
        catch
        {
            ReleaseStages(owned);
            throw;
        }
    }

    /// <summary>
    /// Runs the plan over one rectangle of an <see cref="IRegionSource"/>: the compiler picked the region backend and
    /// derived the source regions; the per-rectangle work is <see cref="RegionExecutor"/>'s.
    /// </summary>
    /// <exception cref="InvalidOperationException">The plan did not choose the region backend.</exception>
    internal static RegionResult ExecuteRegion(CompiledExecutionPlan plan, IRegionSource source, ImageRect region,
        PixelView destination, ExecuteOptions? options = null, IPixelPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Backend != ExecutionBackend.Region)
            throw new InvalidOperationException(
                $"The compiler chose {plan.Backend}, so there is no region run ({plan.RegionRefusal}).");

        var physical = plan.Physical;
        physical.RequireSource(source.Width, source.Height, source.Format);
        options ??= physical.Defaults;
        var bound = physical.Region!;
        if (bound.Target != region || physical.RequiresBinding(options, false))
            bound = PhysicalRows.Bind(plan.WholePlan, source.Width, source.Height, source.Format, options, region);
        return RegionExecutor.Execute(plan.WholePlan, source, region, destination, options, pool, bound);
    }

    // The account is first in the list and must be returned even if an upstream pool throws on disposal.
    private static void ReleaseStages(List<IDisposable> owned)
    {
        Exception? failure = null;
        for (var i = owned.Count - 1; i >= 0; i--)
        {
            try { owned[i].Dispose(); }
            catch (Exception error) { failure ??= error; }
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    private static void CheckBudget(ExecuteOptions options, long bytes, string what)
    {
        if (options.MaxWorkingBytes > 0 && bytes > options.MaxWorkingBytes)
            throw new InvalidOperationException(
                $"{what} needs {bytes} bytes, above ExecuteOptions.MaxWorkingBytes = {options.MaxWorkingBytes}.");
    }

    /// <summary>
    /// The pull chain, wrapped so its ownership is unconditional: disposing it releases the stages it built and never
    /// the <see cref="IRowSource"/> it was given. An empty plan has no stages, and that is the case this wrapper used
    /// to skip — which made "dispose what BuildChain returned" mean "dispose the caller's decoder".
    /// </summary>
    internal sealed class OwnedRowChain(IRowSource inner, List<IDisposable> owned, WorkspaceManager? account,
        int transferRows) : IRowSource, IDisposable
    {
        internal WorkspaceManager? ReservedAccount => account;
        internal int TransferRows => transferRows;
        internal PlanRowSource? PackedOutput => transferRows == 0 ? (PlanRowSource)inner : null;
        public int Width => inner.Width;
        public int Height => inner.Height;
        public WorkingFormat Format => inner.Format;
        public int ReadRows(Span<byte> destination, int stride, int maxRows) =>
            inner.ReadRows(destination, stride, maxRows);

        /// <summary>Bands produced by the busiest stage; a stage that has not run reports 0.</summary>
        internal int Bands
        {
            get
            {
                var bands = 0;
                foreach (var stage in owned)
                {
                    if (stage is PlanRowSource rows) bands = Math.Max(bands, rows.Bands);
                    if (stage is ResizeRowSource resize) bands = Math.Max(bands, resize.Batches);
                }

                return bands;
            }
        }

        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseStages(owned);
        }
    }
}
