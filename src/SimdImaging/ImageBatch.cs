using System.Collections.ObjectModel;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Geometry;
using SimdImaging.Processing.Internal;

namespace SimdImaging;

/// <summary>
/// Runs one operator chain over many same-sized images with a single compiled plan.
/// </summary>
/// <remarks>
/// <para>
/// This is deliberately not a <c>foreach (image) image.Pipe()...</c>. That would rebuild and recompile the
/// plan for every image, and each image would reserve its own workspace without knowing about the others.
/// A batch records the chain once, compiles it once, and executes the same plan over each source in parallel —
/// the compiled plan is immutable and <see cref="CompiledPlanExecutor.ExecuteFrame"/> takes a per-call source,
/// so it is safe to share across workers.
/// </para>
/// <para>
/// All sources must share one frame, one geometry, one working format and one representation; that is what
/// makes a single compiled plan valid. A mismatch is refused at the boundary rather than silently recompiling
/// per image. Results keep input order. One image failing (a budget refusal, cancellation) is reported in its
/// slot; the other images still run.
/// </para>
/// </remarks>
public sealed class ImageBatch : ImageOpPipeline<ImageBatch>, IDisposable
{
    private readonly ReadOnlyCollection<Image> _sources;
    private readonly IPixelPool? _pool;
    private readonly PipelineRecipeBuilder _recipe = new();
    private bool _finished;

    private ImageBatch(IReadOnlyList<Image> sources, IPixelPool? pool)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (sources.Count == 0)
            throw new ArgumentException("A batch needs at least one image.", nameof(sources));

        var first = sources[0] ?? throw new ArgumentException("A batch source is null.", nameof(sources));
        if (first.FrameCount != 1)
            throw new ArgumentException(
                $"Source 0 has {first.FrameCount} frames and a batch runs one frame per image; select a frame " +
                "with KeepFrames first.",
                nameof(sources));

        for (var i = 1; i < sources.Count; i++)
        {
            var other = sources[i] ?? throw new ArgumentException("A batch source is null.", nameof(sources));
            if (other.Width != first.Width || other.Height != first.Height || other.Format != first.Format)
                throw new ArgumentException(
                    $"Source {i} is {other.Width}x{other.Height} {other.Format}; source 0 is " +
                    $"{first.Width}x{first.Height} {first.Format}. A batch compiles one plan and needs one geometry.",
                    nameof(sources));
            if (other.FrameCount != 1)
                throw new ArgumentException(
                    $"Source {i} has {other.FrameCount} frames and a batch runs one frame per image; select a " +
                    "frame with KeepFrames first.",
                    nameof(sources));

            // The plan records the representation it was compiled for, so a batch cannot mix a native source
            // with a working one: the plan for one would read the other's pixels through the wrong path.
            if (other.Representation != first.Representation)
                throw new ArgumentException(
                    $"Source {i} is {other.Representation}; source 0 is {first.Representation}. A batch compiles " +
                    "one plan, and the representation is part of what that plan decides.",
                    nameof(sources));

            // Two native surfaces can share a geometry and a format and still lay their planes out differently.
            // The plan's surface lengths were computed from source 0's descriptor, so a different one is a
            // different plan, not a different image for the same plan.
            if (first.Representation == ImageRepresentation.Native
                && !SurfaceCapability.Matches(first.Surface!.Descriptor, other.Surface!.Descriptor))
                throw new ArgumentException(
                    $"Source {i}'s native surface has a different plane geometry from source 0's. A batch " +
                    "compiles one plan from one descriptor; run it through its own pipeline instead.",
                    nameof(sources));
        }

        _sources = Array.AsReadOnly(sources.ToArray());
        _pool = pool;
    }

    /// <summary>Starts a batch over a set of same-sized images. The batch does not own or dispose the sources.</summary>
    public static ImageBatch Create(IReadOnlyList<Image> sources, IPixelPool? pool = null) => new(sources, pool);

    /// <summary>Starts a batch over a set of same-sized images.</summary>
    public static ImageBatch Create(params Image[] sources) => new(sources, null);

    protected override ImageBatch Step(ImageOp op)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _recipe.Append(op);
        return this;
    }

    protected override ImageBatch Step(ImageOp op, PixelView second)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _recipe.Append(op, second: second);
        return this;
    }

    /// <summary>
    /// Compiles the chain once and runs it over every source. The returned results are owned by the caller;
    /// the inputs' pixels are untouched — a native source is converted on its first read, as it would be at any
    /// other entry. Disposing the batch after this call is harmless — it only prevents reuse.
    /// </summary>
    public BatchResult Run(BatchOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _finished = true;
        options ??= new BatchOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.BandRows);
        var parallelism = RowParallel.BatchDegrees(_sources.Count, options.MaxDegreeOfParallelism);

        var first = _sources[0];
        var workspace = options.Workspace ?? new WorkspaceManager(options.MaxWorkingBytes);
        var compileOptions = new CompileOptions
        {
            SourceWidth = first.Width,
            SourceHeight = first.Height,
            SourceFormat = first.Format,
            // The plan, not the first read, decides whether the decoder's surface is converted: passing the
            // descriptor here records the import and charges its bytes, which is the difference between an
            // honest budget and one short by a whole frame per worker.
            SourceSurface = first.Representation == ImageRepresentation.Native ? first.Surface!.Descriptor : null,
            Source = SourceCapabilities.Seekable | SourceCapabilities.Replayable | SourceCapabilities.StableContent,
            BandRows = options.BandRows,
            Execute = new ExecuteOptions
            {
                Workspace = workspace,
                MaxWorkingBytes = options.MaxWorkingBytes,
                MaxDegreeOfParallelism = parallelism.Rows,
                CancellationToken = options.CancellationToken,
            },
            Explain = false,
        };

        // An empty chain is an identity batch: each result is a clone of its source, still a distinct image.
        CompiledExecutionPlan? compiled = null;
        if (!_recipe.IsEmpty)
        {
            using var planningDegree = RowParallel.LimitDegree(parallelism.Rows);
            compiled = PipelineCompiler.Compile(_recipe.Build(), compileOptions);
        }

        var results = new Image?[_sources.Count];
        var errors = new Exception?[_sources.Count];
        try
        {
            Parallel.For(0, _sources.Count,
                new ParallelOptions
                {
                    CancellationToken = options.CancellationToken,
                    MaxDegreeOfParallelism = parallelism.Images,
                },
                i =>
                {
                    using var frameDegree = RowParallel.LimitDegree(parallelism.Rows);
                    try
                    {
                        var source = _sources[i];
                        if (compiled is null)
                        {
                            var bytes = source.Surface?.Length
                                ?? checked((long)source.Width * source.Height * source.Format.BytesPerPixel());
                            using var reservation = workspace.Reserve(bytes, "identity batch result");
                            results[i] = source.Clone(_pool);
                            return;
                        }

                        results[i] = source.ExecuteCompiledImage(compiled, compileOptions.Execute, _pool);
                    }
                    catch (OperationCanceledException) when (options.CancellationToken.IsCancellationRequested)
                    {
                        // Swallowing this turns a cancel into a BatchFailure and lets the remaining items keep
                        // running until Parallel.For notices the same token; the caller asked to stop, so stop.
                        throw;
                    }
                    catch (OutOfMemoryException)
                    {
                        // The next source allocates the same buffers and fails the same way.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        errors[i] = ex;
                    }
                });
        }
        catch
        {
            // Completed outputs belong to this call until BatchResult transfers them. Cancellation or a fatal
            // worker error cannot leave those already-produced frames waiting for a finalizer.
            foreach (var result in results) result?.Dispose();
            throw;
        }

        var images = new List<Image>(_sources.Count);
        var failures = new List<BatchFailure>();
        for (var i = 0; i < _sources.Count; i++)
        {
            if (errors[i] is { } error)
                failures.Add(new BatchFailure(i, error));
            else
                images.Add(results[i]!);
        }

        return new BatchResult(images.AsReadOnly(), failures.AsReadOnly(), workspace.PeakBytes);
    }

    /// <summary>Prevents further configuration or execution. Does not dispose the source images.</summary>
    public void Dispose() => _finished = true;
}

/// <summary>Knobs for one <see cref="ImageBatch.Run"/> call.</summary>
public sealed record BatchOptions
{
    /// <summary>Maximum images processed at once. 0 uses the available row degree. That degree is divided
    /// between concurrent images and each image's row workers, so they share one parallel budget.</summary>
    public int MaxDegreeOfParallelism { get; init; }

    /// <summary>
    /// Shared ceiling on all in-flight working memory. 0 is unlimited. The batch's own workspace bounds the
    /// sum across workers, not just one image's scratch.
    /// </summary>
    public long MaxWorkingBytes { get; init; }

    /// <summary>Rows per band for the compiled plan; 0 lets the executor choose.</summary>
    public int BandRows { get; init; }

    /// <summary>Reservation account to use; null creates one scoped to this run.</summary>
    public WorkspaceManager? Workspace { get; init; }

    /// <summary>Cooperative cancellation, checked between images and between bands.</summary>
    public CancellationToken CancellationToken { get; init; }
}

/// <summary>One image's failure in a batch, with its input index.</summary>
public sealed record BatchFailure(int Index, Exception Error);

/// <summary>The outcome of a batch run: successful images in input order, failures by index, and peak working set.</summary>
public sealed class BatchResult
{
    internal BatchResult(
        ReadOnlyCollection<Image> images,
        ReadOnlyCollection<BatchFailure> failures,
        long peakWorkingBytes)
    {
        Images = images;
        Failures = failures;
        PeakWorkingBytes = peakWorkingBytes;
    }

    /// <summary>Successful results, in the same relative order as the sources.</summary>
    public ReadOnlyCollection<Image> Images { get; }

    /// <summary>Failed source indices and their exceptions. A failure does not abort the other images.</summary>
    public ReadOnlyCollection<BatchFailure> Failures { get; }

    /// <summary>Largest concurrent working-memory reservation observed during the run.</summary>
    public long PeakWorkingBytes { get; }
}
