using System.ComponentModel;
using System.Runtime.CompilerServices;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;

namespace SimdImaging;

/// <summary>Planned execution: a chain of kernels run band by band.</summary>
public sealed partial class Image
{
    /// <summary>
    /// Fuses several exposures of the same scene into one frame.
    /// </summary>
    /// <param name="frames">At least two frames, all the same size. The first one supplies the format and header.</param>
    /// <param name="contrast">Exponent on local contrast in the per-pixel score.</param>
    /// <param name="saturation">Exponent on colour saturation.</param>
    /// <param name="exposure">Exponent on well-exposedness.</param>
    /// <param name="pool">Where the destination is rented.</param>
    /// <returns>A new image; the frames are not modified.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="frames"/> is null.</exception>
    /// <exception cref="ArgumentException">Fewer than two frames, or their sizes differ.</exception>
    public static Image FuseExposures(IReadOnlyList<Image> frames,
        float contrast = 1f, float saturation = 1f, float exposure = 1f, IPixelPool? pool = null)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count < 2)
            throw new ArgumentException("Fusion needs at least two frames.", nameof(frames));

        var views = new PixelView[frames.Count];
        for (var i = 0; i < frames.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(frames[i]);
            views[i] = frames[i][0].Pixels.View;
        }

        return frames[0].ReplaceBuffer(
            ExposureFusionOps.Fuse(views, pool: pool, contrast: contrast, saturation: saturation, exposure: exposure));
    }

    /// <summary>
    /// Runs <paramref name="plan"/> over this image and returns the last step's result.
    /// <para>Advanced entry: <c>Image.Pipe()</c> is the user-facing chain, and every operator it exposes is also a
    /// plan step; use this only for a compiled recipe or per-step observation. It is hidden from IntelliSense for
    /// the same reason.</para> Same-size steps are
    /// split into row bands; global steps run whole.
    /// </summary>
    /// <param name="plan">The steps, in order.</param>
    /// <param name="pool">Where the intermediate and output buffers are rented.</param>
    /// <param name="observe">Optional per-step hook, called while the step's output is still alive.</param>
    /// <exception cref="ArgumentNullException"><paramref name="plan"/> is null.</exception>
    /// <exception cref="NotSupportedException">The image has more than one frame.</exception>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public Image Apply(ProcessingPlan plan, IPixelPool? pool = null, PlanObserver? observe = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ThrowIfMultiFrame();
        return ApplyCompiled(plan, ApplyDefaults, pool, observe);
    }

    /// <summary>
    /// Runs <paramref name="plan"/> with explicit execution knobs (degree, working-set ceiling, fusion
    /// switch, cancellation). Output bytes are identical to <see cref="Apply"/>; only the memory profile
    /// and the failure modes (cancellation, <c>MaxWorkingBytes</c>) differ.
    /// </summary>
    /// <param name="plan">The steps, in order.</param>
    /// <param name="options">Execution knobs.</param>
    /// <param name="pool">Where the intermediate and output buffers are rented.</param>
    /// <param name="observe">Optional per-step hook; present forces the step-by-step path.</param>
    /// <exception cref="ArgumentNullException"><paramref name="plan"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="NotSupportedException">The image has more than one frame.</exception>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public Image ApplyWithOptions(ProcessingPlan plan, ExecuteOptions options, IPixelPool? pool = null,
        PlanObserver? observe = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfMultiFrame();
        return ApplyCompiled(plan, options, pool, observe);
    }

    /// <summary>
    /// The compiler's account of this image and plan: backend, refusals, sections, per-step requirements and source
    /// regions, and the workspace prediction. It compiles without executing.
    /// </summary>
    public PlanExplanation Explain(ProcessingPlan plan, ImageRect? region = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ThrowIfMultiFrame();
        ArgumentOutOfRangeException.ThrowIfNegative(plan.BandRows);

        var compiled = PipelineCompiler.Compile(BuildRecipe(plan), new CompileOptions
        {
            SourceWidth = Width,
            SourceHeight = Height,
            SourceFormat = Format,
            SourceSurface = Surface?.Descriptor,
            Sink = SinkCapabilities.None,
            BandRows = plan.BandRows,
            Region = region,
            Execute = new ExecuteOptions(),
        });

        return PlanExplanation.From(compiled);
    }

    private static PipelineRecipe BuildRecipe(ProcessingPlan plan)
    {
        var builder = new PipelineRecipeBuilder();
        foreach (var step in plan.Steps)
            builder.Append(step.Definition, step.Lut, step.Secondary);
        if (plan.ResizeSpec is { } resize)
            builder.Append(GeometrySteps.Resize(resize.Width, resize.Height, resize.Resampler));
        return builder.Build();
    }

    /// <summary>
    /// The one compiled entry behind both Apply overloads: the plan's steps become a Recipe, a trailing resize
    /// becomes a geometry step, and the compiler produces the sections the frame executor runs. LUT steps keep their
    /// table so consecutive point tables still fuse.
    /// </summary>
    private Image ApplyCompiled(ProcessingPlan plan, ExecuteOptions options, IPixelPool? pool, PlanObserver? observe)
    {
        options.CancellationToken.ThrowIfCancellationRequested();
        ProcessingPlan.ValidateInputs(plan.Steps);
        var binding = PhysicalRun.BindKey(plan.Version, Width, Height, Format, plan.BandRows, options,
            observe is not null);
        var descriptor = Surface?.Descriptor;
        var cache = ApplyCompilations.GetValue(plan, static _ => new ApplyCompilation());
        var entry = Volatile.Read(ref cache.Entry);
        if (entry is null || entry.Binding != binding || entry.Observe != (observe is not null) ||
            !ReferenceEquals(entry.Surface, descriptor))
        {
            var compiled = PipelineCompiler.Compile(BuildRecipe(plan), new CompileOptions
            {
                SourceWidth = Width,
                SourceHeight = Height,
                SourceFormat = Format,
                SourceSurface = descriptor,
                Sink = SinkCapabilities.None,
                BandRows = plan.BandRows,
                Execute = options,
                ObserveSteps = observe is not null,
                Explain = false,
            });
            entry = new(binding, observe is not null, descriptor, compiled);
            Volatile.Write(ref cache.Entry, entry);
        }
        entry.Plan.Workspace.Ensure(entry.Plan.Recipe, options);

        // The plan decides how much of the chain runs on the surface. Running that part first means the import
        // converts only what the remaining steps read, and a plan that is entirely surface work never converts.
        return ExecuteCompiledImage(entry.Plan, options, pool, observe);
    }

    private static readonly ExecuteOptions ApplyDefaults = new();

    // One layout per live caller plan. Weak keys and single-entry replacement bound retention across both
    // discarded plans and changing image shapes. Entries contain no image, account, token or worker lease.
    private static readonly ConditionalWeakTable<ProcessingPlan, ApplyCompilation> ApplyCompilations = new();

    private sealed class ApplyCompilation
    {
        internal ApplyCompilationEntry? Entry;
    }

    private sealed record ApplyCompilationEntry(PhysicalRun.Key Binding, bool Observe, ImageDescriptor? Surface,
        CompiledExecutionPlan Plan);

    internal Image ExecuteCompiledImage(CompiledExecutionPlan compiled, ExecuteOptions options, IPixelPool? pool,
        PlanObserver? observe = null, ImageOrientation? orientation = null)
    {
        // Reading Pixels can import a native frame. Reserve the complete timeline before that first rent.
        var inner = options;
        using var lease = compiled.Surface.SourceLength > 0
            ? compiled.Workspace.Reserve(options, "native frame and import", out inner) : null;
        var working = RunSurfacePrefix(compiled, pool, options.CancellationToken);

        // A non-empty chain the surface covers entirely is the result. An empty recipe is not: it is a copy, and
        // returning the receiver would make the caller's dispose release the caller's own buffer.
        if (compiled.Recipe.Count > 0 && compiled.Surface.Steps.Count == compiled.Recipe.Count)
            return working;

        try
        {
            var buffer = CompiledPlanExecutor.ExecuteFrame(compiled, working[0].Pixels.View, pool, inner, observe);
            try
            {
                return orientation is { } value
                    ? working.ReplaceBuffer(buffer, working.CodecMetadata, value)
                    : working.ReplaceBuffer(buffer);
            }
            catch { buffer.Dispose(); throw; }
        }
        finally
        {
            if (!ReferenceEquals(working, this)) working.Dispose();
        }
    }

    /// <summary>
    /// A plan runs one frame; an image with several would lose the rest without saying so. Encoding already refuses
    /// for the same reason, and so does <see cref="Image.Mutate"/>, so this refuses rather than being the one entry
    /// point that quietly returns a single frame.
    /// </summary>
    /// <exception cref="NotSupportedException">The image has more than one frame.</exception>
    private void ThrowIfMultiFrame()
    {
        if (FrameCount > 1)
            throw new NotSupportedException(
                $"The image has {FrameCount} frames and a plan runs one; select a frame with KeepFrames first.");
    }
}
