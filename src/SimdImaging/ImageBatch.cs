using System.Collections.ObjectModel;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;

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
/// All sources must share one geometry and working format; that is what makes a single compiled plan valid.
/// A mismatch is refused at the boundary rather than silently recompiling per image. Results keep input order.
/// One image failing (a budget refusal, cancellation) is reported in its slot; the other images still run.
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
        for (var i = 1; i < sources.Count; i++)
        {
            var other = sources[i] ?? throw new ArgumentException("A batch source is null.", nameof(sources));
            if (other.Width != first.Width || other.Height != first.Height || other.Format != first.Format)
                throw new ArgumentException(
                    $"Source {i} is {other.Width}x{other.Height} {other.Format}; source 0 is " +
                    $"{first.Width}x{first.Height} {first.Format}. A batch compiles one plan and needs one geometry.",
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
    /// the input images are untouched. Disposing the batch after this call is harmless — it only prevents reuse.
    /// </summary>
    public BatchResult Run(BatchOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _finished = true;
        options ??= new BatchOptions();

        var first = _sources[0];
        var workspace = options.Workspace ?? new WorkspaceManager(options.MaxWorkingBytes);
        var compileOptions = new CompileOptions
        {
            SourceWidth = first.Width,
            SourceHeight = first.Height,
            SourceFormat = first.Format,
            Source = SourceCapabilities.Seekable | SourceCapabilities.Replayable | SourceCapabilities.StableContent,
            BandRows = options.BandRows,
            Execute = new ExecuteOptions
            {
                Workspace = workspace,
                MaxWorkingBytes = options.MaxWorkingBytes,
                MaxDegreeOfParallelism = 0, // the batch bounds its own outer parallelism; each frame stays scalar
                CancellationToken = options.CancellationToken,
            },
        };

        // An empty chain is an identity batch: each result is a clone of its source, still a distinct image.
        CompiledExecutionPlan? compiled = null;
        if (!_recipe.IsEmpty)
            compiled = PipelineCompiler.Compile(_recipe.Build(), compileOptions);

        var results = new Image?[_sources.Count];
        var errors = new Exception?[_sources.Count];
        var degree = options.MaxDegreeOfParallelism;

        Parallel.For(0, _sources.Count,
            new ParallelOptions
            {
                CancellationToken = options.CancellationToken,
                MaxDegreeOfParallelism = degree > 0 ? degree : -1,
            },
            i =>
            {
                try
                {
                    var source = _sources[i];
                    if (compiled is null)
                    {
                        results[i] = source.Clone(_pool);
                        return;
                    }

                    var buffer = CompiledPlanExecutor.ExecuteFrame(
                        compiled, source[0].Pixels.View, _pool, compileOptions.Execute);
                    results[i] = source.ReplaceBuffer(buffer);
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
    /// <summary>Maximum images processed at once. 0 lets the runtime size the pool.</summary>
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
