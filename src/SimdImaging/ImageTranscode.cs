using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;
using SimdImaging.Processing.Geometry;

namespace SimdImaging;

/// <summary>Everything a <see cref="ImageTranscode"/> needs beyond the chain itself: read, write and execution
/// options, plus the region knobs when <see cref="ImageTranscode.Region"/> is used.</summary>
public sealed record TranscodeOptions
{
    /// <summary>Defaults: whole file, default load/save options, default execution, no region.</summary>
    public static TranscodeOptions Default { get; } = new();

    /// <summary>Decode options shared with <see cref="Image.Load(string, LoadOptions?, CancellationToken)"/>.
    /// <para><see cref="ImageRepresentation.Native"/> is refused: a transcode pulls rows straight from the codec,
    /// so there is no decoded surface for it to hand to a plan. The native path is
    /// <c>Image.Load(..., Native)</c> followed by a pipeline.</para>
    /// </summary>
    /// <exception cref="NotSupportedException">The options ask for a native representation.</exception>
    public LoadOptions Load
    {
        get => _load;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Representation == ImageRepresentation.Native)
                throw new NotSupportedException(
                    "ImageTranscode reads rows straight from the codec, so it has no native surface to hand to a " +
                    "plan. Load the file with Image.Load and Representation.Native, then run the chain on the image.");
            _load = value;
        }
    }

    private readonly LoadOptions _load = LoadOptions.Default;

    /// <summary>Encode options shared with <see cref="Image.Save(Image, string, SaveOptions?, CancellationToken)"/>.</summary>
    public SaveOptions Save { get; init; } = SaveOptions.Default;

    /// <summary>Band height, degree, working-set ceiling and cancellation.</summary>
    public ExecuteOptions Execute { get; init; } = new();

    /// <summary>Carry the source's Exif / XMP / ICC into the output; costs a full pass over the source.
    /// <para>On by default: metadata is information, and dropping it silently is a defect. Opting out is an
    /// explicit, recorded decision, not the natural state of a transcode.</para>
    /// </summary>
    public bool PreserveMetadata { get; init; } = true;

    /// <summary>Page, working format, segment ceiling and pool for the region path. Null means the first page and the
    /// native format.</summary>
    public RegionOptions? Region { get; init; }
}

/// <summary>
/// A file (or stream) described as a pipeline: <c>ImageTranscode.From(path).GaussianBlur(1f).Resize(w, h).Save(dest)</c>.
/// The chain is one <see cref="PipelineRecipe"/>, the same object <see cref="ImagePipeline"/> builds; the compiler
/// decides whether it runs as rows or has to be materialised, and why. <see cref="Run(string, CancellationToken)"/>
/// routes the compiled result to the existing executors.
/// <para>Without <see cref="Region(ImageRect)"/> every stage streams or materialises as one chain, holding a band and
/// a ring. With a region only the rectangle is decoded (TIFF), and <see cref="ToImage"/> materialises the result by
/// nature.</para>
/// <para>A chain is single use over a stream: the source stream is read once and destination streams are written once.
/// A path source reopens, so it can be run more than once.</para>
/// </summary>
public sealed class ImageTranscode : ImageOpPipeline<ImageTranscode>
{
    private readonly string? _path;
    private readonly Stream? _stream;
    private readonly PipelineRecipeBuilder _recipe = new();
    private ImageRect? _region;
    private TranscodeOptions _options = TranscodeOptions.Default;
    private long _predictedBytes;
    private byte[]? _twoPassTable;
    private CompiledExecutionPlan? _streamPlan;
    private bool _ran;

    // The region pool is the more specific choice; otherwise the load pool is the transcode's pool for both
    // decoded pixels and plan buffers. Null falls back to the shared pool at the rent site.
    private IPixelPool? Pool => _options.Region?.Pool ?? _options.Load.Pool;

    private ImageTranscode(string? path, Stream? stream)
    {
        _path = path;
        _stream = stream;
    }

    /// <summary>Opens a file by path. Nothing is read until the chain is run or materialised.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    public static ImageTranscode From(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return new ImageTranscode(path, null);
    }

    /// <summary>Opens a source stream. It is read once, from its current position, and left open.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    public static ImageTranscode From(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return new ImageTranscode(null, stream);
    }

    /// <summary>
    /// Restricts the chain to one rectangle of a TIFF page. The rectangle is the source image: it decodes only the
    /// strips or tiles it intersects, and the plan and resize see it at its own size.
    /// </summary>
    /// <exception cref="InvalidOperationException">A region is already set.</exception>
    public ImageTranscode Region(ImageRect region)
    {
        if (_region is not null)
            throw new InvalidOperationException("The region is already set.");
        _region = region;
        return this;
    }

    /// <summary>
    /// Starts the chain from a rectangle of the source. It runs before every other stage, so the plan and the resize
    /// see the crop as their image; with <see cref="Region"/> the rectangle is already chosen, and this is refused.
    /// </summary>
    /// <exception cref="InvalidOperationException">A region is already set.</exception>
    public ImageTranscode Crop(ImageRect rect)
    {
        if (_region is not null)
            throw new InvalidOperationException(
                "Region already selects the rectangle; a crop on top of it is not supported.");
        if (rect.Width <= 0 || rect.Height <= 0)
            throw new ArgumentException($"The crop {rect} is empty.", nameof(rect));
        _recipe.Append(GeometrySteps.Crop(rect));
        return this;
    }

    /// <summary>Adds an even margin around every row, and background rows above and below. Row-local: streamable.</summary>
    public ImageTranscode Pad(int margin, RgbaColor background = default) =>
        Pad(margin, margin, margin, margin, background);

    /// <summary>Adds the given margins. Row-local: streamable.</summary>
    public ImageTranscode Pad(int left, int top, int right, int bottom, RgbaColor background = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(left);
        ArgumentOutOfRangeException.ThrowIfNegative(top);
        ArgumentOutOfRangeException.ThrowIfNegative(right);
        ArgumentOutOfRangeException.ThrowIfNegative(bottom);
        _recipe.Append(GeometrySteps.Pad(left, top, right, bottom, background));
        return this;
    }

    /// <summary>Mirrors every row left to right. Row-local: streamable (vertical flips are not).</summary>
    public ImageTranscode FlipHorizontal()
    {
        _recipe.Append(GeometrySteps.FlipHorizontal());
        return this;
    }

    /// <summary>Appends a plan at the current position. Internal: the public surface is the operator methods, not
    /// the compiled form — a file-side chain never asks a caller to build a plan.</summary>
    internal ImageTranscode Append(ProcessingPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.HasResize)
            throw new InvalidOperationException(
                "A plan that ends with a resize cannot be a stage; call Resize on the transcode instead.");
        foreach (var step in plan.Steps)
            _recipe.Append(step.Definition, step.Lut);
        return this;
    }

    /// <summary>Appends one plan step at the current position.</summary>
    protected override ImageTranscode Step(ImageOp op) => Append(op);

    private ImageTranscode Append(ImageOp op)
    {
        _recipe.Append(op);
        return this;
    }

    /// <summary>
    /// Ends the current stage with a resize; later operator calls run at the new size, at row cost.
    /// <para>A chain may resize more than once. Each resize is its own row stage — it pulls the rows the previous
    /// stage produced and hands out resized rows — so <c>decode → shrink → sharpen → shrink → encode</c> runs in one
    /// pass over the file with one ring per stage, instead of decoding and encoding the intermediate size.</para>
    /// </summary>
    public ImageTranscode Resize(int width, int height, Resampler resampler = Resampler.Bicubic)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        _recipe.Append(GeometrySteps.Resize(width, height, resampler));
        return this;
    }

    /// <summary>Replaces the read / write / execution options. The chain itself is unchanged.</summary>
    public ImageTranscode WithOptions(TranscodeOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>The output size with every stage applied, given the decoded size.</summary>
    private (int Width, int Height) SizeOf(int sourceWidth, int sourceHeight)
    {
        var width = sourceWidth;
        var height = sourceHeight;
        foreach (var step in _recipe.Steps)
        {
            if (step is not GeometryStep geometry)
                continue;

            if (!geometry.Geometry.SizeKnown)
                throw new NotSupportedException(
                    $"The geometry step '{geometry.Name}' derives its size from the content; this path needs the " +
                    "output size before it can encode.");

            (width, height) = geometry.Geometry.Map(width, height);
        }

        return (width, height);
    }

    /// <summary>
    /// What this transcode would do before the encoder opens: the compiler's backend, refusals, sections, per-step
    /// regions and workspace prediction.
    /// <para>It reads the source header and restores a seekable stream's position; it decodes no pixels and does not
    /// consume the single run a stream source allows. A forward-only stream cannot be explained (the header cannot be
    /// replayed), and a region transcode has no compiled plan to explain.</para>
    /// </summary>
    /// <exception cref="NotSupportedException">The source is forward-only, or the transcode carries a region.</exception>
    public PlanExplanation Explain(CancellationToken cancellationToken = default)
    {
        if (_region is not null)
            throw new NotSupportedException(
                "A region transcode runs through the region executor, which has no compiled plan to explain. Run it, " +
                "or explain the whole-file path and use Image.Explain on the decoded region.");

        if (_stream is not null && !_stream.CanSeek)
            throw new NotSupportedException(
                "Explaining a stream transcode reads the header, which a forward-only stream cannot replay. Use a " +
                "seekable stream or a path source.");

        using var file = _path is not null
            ? new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read)
            : null;
        var source = file ?? _stream!;
        var start = source.Position;

        try
        {
            var load = _options.Load ?? LoadOptions.Default;
            var (working, rowStream, _) = Image.ResolveFormat(source, start, load, preserveMetadata: false,
                cancellationToken);
            var decode = new DecodeOptions
            {
                Region = MediaContractAdapter.ToCodecRect(load.Region),
                ScaleDenominator = load.ScaleDenominator ?? 1,
                ApplyOrientation = load.ApplyOrientation,
            };

            int width;
            int height;
            bool readerStreams;
            using (var reader = ImageCodecs.OpenRowReader(rowStream, MediaContractAdapter.ToCodecPixelFormat(working), decode,
                       leaveOpen: true, cancellationToken))
            {
                width = reader.Width;
                height = reader.Height;
                readerStreams = reader.IsStreaming;
            }

            // A whole-input load cannot stream before the decoder has settled its size; the compiler would pick
            // Stream for the recipe alone, so the prediction is compiled without a row sink and the reason is
            // reported on top.
            var wholeInput = Image.RequiresWholeInput(load);
            var recipe = _recipe.Build();
            var twoPass = _path is not null && !wholeInput && TryFindTwoPassEqualize(recipe, out _);
            if (twoPass)
                recipe = ReplaceEqualize(recipe, new byte[4 * 256]); // geometry only; the LUT values do not size it
            var compiled = PipelineCompiler.Compile(recipe, new CompileOptions
            {
                SourceWidth = width,
                SourceHeight = height,
                SourceFormat = working,
                Source = SourceCapabilitiesFor(),
                // This plan is compiled to be streamed, so its boundaries are stages rather than frames. When the
                // decoder needs the whole input the sink below is absent and the compiler falls back to Frame; the
                // segmentation it gets is the pump's, which is byte-identical and only changes window sizes.
                Sink = wholeInput ? SinkCapabilities.None : SinkCapabilities.RowWritable,
                Execute = _options.Execute,
            });

            var explanation = PlanExplanation.From(compiled);
            if (explanation.Backend == PlanBackend.Stream && !readerStreams)
            {
                // The encoder has not been opened. Report only the known input-side exposure.
                var footprint = CodecFootprint.Bind(width, height, working, readerStreams);
                var workspace = explanation.Workspace;
                explanation = explanation with
                {
                    Workspace = workspace with
                    {
                        Unmanaged = workspace.Unmanaged.Select(term => term.Name == "codec buffers"
                            ? term with { Note = footprint.Describe(workspace.PredictedBytes) + ", encoder pending" }
                            : term).ToArray(),
                    },
                };
            }
            if (twoPass)
                explanation = explanation with
                {
                    Notes = [.. explanation.Notes,
                        "Equalize: the first pass analyzes decoded rows, the second applies the table as a point step"],
                };
            return wholeInput
                ? explanation with
                {
                    Backend = PlanBackend.Frame,
                    Refusals = explanation.Refusals with { Stream = StreamRefusal.DecodeNeedsWholeInput },
                }
                : explanation;
        }
        finally
        {
            if (source.CanSeek)
                source.Position = start;
        }
    }

    /// <summary>Runs the chain and writes the result to <paramref name="destinationPath"/>.</summary>
    public void Save(string destinationPath, CancellationToken cancellationToken = default) =>
        Run(destinationPath, cancellationToken);

    /// <summary>The stream form of <see cref="Save(string, CancellationToken)"/>.</summary>
    public void Save(Stream destination, ContainerFormat format, CancellationToken cancellationToken = default) =>
        Run(destination, format, cancellationToken);

    /// <summary>
    /// The asynchronous form of <see cref="Run(string, CancellationToken)"/>.
    /// <para>Honest about what it is: the codec's row reader and encoder are synchronous, so the work is offloaded to
    /// the thread pool rather than overlapped with the IO. It keeps a UI thread free and is cancellable between
    /// bands; it does not make a slow disk faster. <see cref="Image.LoadAsync(Stream, LoadOptions?, CancellationToken)"/>
    /// is the one entry where the read itself is awaited.</para>
    /// </summary>
    public Task<ProcessReport> RunAsync(string destinationPath, CancellationToken cancellationToken = default) =>
        Task.Run(() => Run(destinationPath, cancellationToken), cancellationToken);

    /// <summary>The asynchronous form of <see cref="Run(Stream, ContainerFormat, CancellationToken)"/>; same caveat as
    /// <see cref="RunAsync(string, CancellationToken)"/>.</summary>
    public Task<ProcessReport> RunAsync(Stream destination, ContainerFormat format,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Run(destination, format, cancellationToken), cancellationToken);

    /// <summary>The asynchronous form of <see cref="Save(string, CancellationToken)"/>.</summary>
    public async Task SaveAsync(string destinationPath, CancellationToken cancellationToken = default) =>
        await RunAsync(destinationPath, cancellationToken).ConfigureAwait(false);

    /// <summary>The asynchronous form of <see cref="Save(Stream, ContainerFormat, CancellationToken)"/>.</summary>
    public async Task SaveAsync(Stream destination, ContainerFormat format,
        CancellationToken cancellationToken = default) =>
        await RunAsync(destination, format, cancellationToken).ConfigureAwait(false);

    /// <summary>The asynchronous form of <see cref="ToImage(CancellationToken)"/>.</summary>
    public Task<Image> ToImageAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => ToImage(cancellationToken), cancellationToken);

    /// <summary>
    /// Runs the chain, writes the result and reports how it ran. Without a region this streams when the compiler says
    /// the stream can run the whole recipe; with one the region is materialised and encoded.
    /// </summary>
    public ProcessReport Run(string destinationPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destinationPath);
        EnsureSingleUse();
        return Execute(destinationPath, destination: null,
            Image.FormatFromExtension(Path.GetExtension(destinationPath)), cancellationToken);
    }

    /// <summary>The stream form of <see cref="Run(string, CancellationToken)"/>; the container is
    /// <paramref name="format"/>.</summary>
    public ProcessReport Run(Stream destination, ContainerFormat format, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (format == ContainerFormat.Unknown)
            throw new ArgumentException("Unknown is not an encodable format.", nameof(format));
        if (_stream is not null && ReferenceEquals(_stream, destination))
            throw new ArgumentException(
                "The source and the destination are the same stream; writing while reading would corrupt both. " +
                "Use two streams, a path, or write to a separate destination.", nameof(destination));
        EnsureSingleUse();
        return Execute(null, destination, format, cancellationToken);
    }

    private ProcessReport Execute(string? destinationPath, Stream? destination, ContainerFormat format,
        CancellationToken cancellationToken)
    {
        // Each run accounts for its reservations; a caller-supplied account is used as-is, otherwise one is created
        // with the same ceiling so the report can carry the peak.
        var saved = _options;
        var workspace = saved.Execute.Workspace ?? new WorkspaceManager(saved.Execute.MaxWorkingBytes);
        _predictedBytes = 0;
        _options = saved with { Execute = saved.Execute with { Workspace = workspace } };
        try
        {
            var report = ExecuteCore(destinationPath, destination, format, cancellationToken);
            return report with
            {
                Execution = report.Execution with
                {
                    PeakWorkingBytes = workspace.PeakBytes,
                    PredictedWorkingBytes = _predictedBytes,
                    Steps = report.Codec == default ? report.Execution.Steps :
                        [.. report.Execution.Steps, report.Codec.Describe(_predictedBytes)],
                },
            };
        }
        finally
        {
            _options = saved;
        }
    }

    private ProcessReport ExecuteCore(string? destinationPath, Stream? destination, ContainerFormat format,
        CancellationToken cancellationToken)
    {
        var recipe = _recipe.Build();
        _twoPassTable = null;

        // Equalize followed by streamable steps is the one global pattern with a cheap analysis: one pass over
        // the decoded rows builds the same LUT the frame kernel would build, and a second pass applies it as a
        // point table. It is only possible when the source can be reopened (a path), because the row pump is
        // forward-only. A stream source keeps the materialised fallback and its GlobalStep refusal.
        // Only invest the first pass when the rest of the chain can actually stream without it: a later global
        // step would still force the materialised path, and reading the source twice would be wasted work.
        var sourcePath = _path;
        var twoPassProbe = sourcePath is not null && _region is null &&
            !Image.RequiresWholeInput(_options.Load) && TryFindTwoPassEqualize(recipe, out _)
            ? ReplaceEqualize(recipe, new byte[4 * 256])
            : null;
        if (sourcePath is not null && twoPassProbe is not null &&
            PipelineCompiler.CanStream(twoPassProbe, PreflightOptions(), out _) == StreamRefusal.None)
        {
            try
            {
                using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[]? table = null;
                Image.ScanRows(input, _options.Load,
                    rows => table = HistogramOps.AnalyzeEqualizeTable(rows, _options.Execute),
                    cancellationToken);
                _twoPassTable = table ?? throw new InvalidOperationException(
                    "The two-pass equalize analysis produced no table.");
                recipe = CurrentRecipe(recipe);
            }
            catch (NotSupportedException)
            {
                // The resolved working format is not Rgba8; the byte-domain LUT does not apply.
                _twoPassTable = null;
            }
        }

        if (_region is { } region)
        {
            using var image = ToRegionCore(region, cancellationToken);
            using var materialized = ReserveImage(image);
            return Write(image, destinationPath, destination, format, StreamRefusal.None, cancellationToken);
        }

        _streamPlan = null;

        // A whole-input decode has to be read once; planning cannot probe a header that the decoder only settles
        // after reading the pixels. It is materialised exactly as before.
        if (Image.RequiresWholeInput(_options.Load))
        {
            using var image = ToImageCore(cancellationToken);
            using var materialized = ReserveImage(image);
            return Write(image, destinationPath, destination, format, StreamRefusal.DecodeNeedsWholeInput,
                cancellationToken);
        }

        // Paths and seekable streams can be probed without consuming the pixel data: plan on the real geometry
        // before opening the encoder, so the budget decision is not made from a 1x1 preflight.
        ExecutionDecision? plannedDecision = null;

        // A two-pass equalize really does traverse the source twice (once for the histogram, once to apply it
        // through the table). The report has to say so: a `SourceReads` of 1 on a run that reopened the file is a
        // measurement that is simply wrong, and the field's whole purpose is to let a caller reason about cost.
        var twoPass = _twoPassTable is not null;
        ProcessReport WithPlan(ProcessReport report) => plannedDecision is null
            ? report
            : report with
            {
                Execution = plannedDecision.ToReport(OutputStrategy.Banded,
                        passes: twoPass ? 2 : 1,
                        sourceReads: twoPass ? 2 : 1,
                        replayRequired: twoPass)
                    with { PeakWorkingBytes = report.PeakWorkingBytes },
            };

        if (_path is not null)
        {
            var geometry = ProbeGeometry(cancellationToken);
            if (geometry is { } probed)
            {
                var decision = ExecutionPlanner.Plan(new ExecutionRequest
                {
                    Recipe = recipe,
                    Width = probed.Width,
                    Height = probed.Height,
                    Format = probed.Format,
                    Source = PlanSourceCapabilities(),
                    Sink = SinkCapabilities.RowWritable,
                    Preferred = ExecutionBackend.Stream,
                    Policy = _options.Execute.Policy,
                    Execute = _options.Execute,
                });

                plannedDecision = decision;
                if (!decision.Succeeded)
                    throw new InvalidOperationException(decision.Message ??
                        "The chain cannot run with the requested constraints.");

                if (decision.Plan!.Backend == ExecutionBackend.Frame)
                {
                    // The planner's fallback is whole-image; keep the historical reason in the report.
                    var reason = PipelineCompiler.CanStream(recipe, PreflightOptions(), out _);
                    using var image = ToImageCore(cancellationToken);
                    using var materialized = ReserveImage(image);
                    var materializedReport = Write(image, destinationPath, destination, format, reason,
                        cancellationToken);
                    return materializedReport with
                    {
                        Execution = decision.ToReport(OutputStrategy.Buffered,
                                passes: twoPass ? 2 : 1,
                                sourceReads: twoPass ? 2 : 1,
                                replayRequired: twoPass)
                            with { PeakWorkingBytes = materializedReport.PeakWorkingBytes },
                    };
                }

                if (decision.Plan.Backend != ExecutionBackend.Stream)
                    throw new InvalidOperationException(
                        $"The planner selected {decision.Plan.Backend}, which the transcode entry cannot execute.");

                _streamPlan = decision.Plan;
            }
        }

        // The plan-level refusals next: they keep the reason the caller sees, and materialising is the only thing a
        // whole-image step can do. A planned stream skips this preflight entirely.
        var refusal = _streamPlan is null
            ? PipelineCompiler.CanStream(recipe, PreflightOptions(), out _)
            : StreamRefusal.None;
        if (refusal != StreamRefusal.None)
        {
            using var image = ToImageCore(cancellationToken);
            using var materialized = ReserveImage(image);
            return Write(image, destinationPath, destination, format, refusal, cancellationToken);
        }

        // Source first: a missing input must not truncate an existing destination.
        if (destinationPath is not null)
        {
            return WithPlan(WritePathAtomically(destinationPath, temporaryPath =>
            {
                using var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None);
                if (_path is not null)
                {
                    using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    return Image.ProcessChain(input, output, format, SizeOf, BuildChain, ProcessOptions(),
                        cancellationToken);
                }

                return Image.ProcessChain(_stream!, output, format, SizeOf, BuildChain, ProcessOptions(),
                    cancellationToken);
            }));
        }

        if (_path is not null)
        {
            using var input = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return WithPlan(Image.ProcessChain(input, destination!, format, SizeOf, BuildChain, ProcessOptions(),
                cancellationToken));
        }

        return WithPlan(Image.ProcessChain(_stream!, destination!, format, SizeOf, BuildChain, ProcessOptions(),
            cancellationToken));
    }


    /// <summary>
    /// Writes beside the destination and only replaces it after the complete operation succeeds. Budget refusal,
    /// decode failure and encoder failure therefore leave an existing destination file untouched.
    /// </summary>
    private static T WritePathAtomically<T>(string destinationPath, Func<string, T> write)
    {
        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath)!;
        var extension = Path.GetExtension(fullPath);
        var name = Path.GetFileNameWithoutExtension(fullPath);
        var temporaryPath = Path.Combine(directory, $".{name}.{Guid.NewGuid():N}{extension}");
        try
        {
            var result = write(temporaryPath);
            File.Move(temporaryPath, fullPath, overwrite: true);
            return result;
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private IDisposable? ReserveImage(Image image) => _options.Execute.Workspace?.Reserve(
        (long)image.Width * image.Height * image.Format.BytesPerPixel(), "materialized image");

    private ProcessReport Write(Image image, string? destinationPath, Stream? destination, ContainerFormat format,
        StreamRefusal refusal, CancellationToken cancellationToken)
    {
        // Both backends reach this method: the row-fed stream carries whatever the header probe read, and the
        // materialised fallback carries whatever Image.Load kept. Applying the opt-out here makes the flag mean
        // the same thing on either path instead of depending on which backend the compiler happened to pick.
        var save = _options.PreserveMetadata
            ? _options.Save
            : _options.Save with { Metadata = MediaMetadata.Empty };

        if (destinationPath is not null)
        {
            return WritePathAtomically(destinationPath, temporaryPath =>
            {
                Image.Save(image, temporaryPath, save, cancellationToken);
                return MaterializedReport(image, refusal);
            });
        }

        var bytes = Image.Encode(image, format, save, cancellationToken);
        destination!.Write(bytes, 0, bytes.Length);
        return MaterializedReport(image, refusal);
    }

    /// <summary>What the compiler needs to know before the source is decoded. Sizes do not affect the stream
    /// decision (only the sections do), so they are placeholders here.</summary>
    private CompileOptions PreflightOptions() => new()
    {
        SourceWidth = 1,
        SourceHeight = 1,
        SourceFormat = WorkingFormat.Rgba8,
        Source = SourceCapabilitiesFor(),
        Sink = SinkCapabilities.RowWritable,
        Execute = _options.Execute,
    };

    private SourceCapabilities SourceCapabilitiesFor()
    {
        if (_path is not null)
            return SourceCapabilities.Seekable | SourceCapabilities.Replayable | SourceCapabilities.StableContent;
        return _stream!.CanSeek
            ? SourceCapabilities.Seekable | SourceCapabilities.StableContent
            : SourceCapabilities.ForwardOnly;
    }

    /// <summary>The recipe as this run will execute it: the caller's chain, or the same chain with Equalize
    /// replaced by the table its first pass produced.</summary>
    private PipelineRecipe CurrentRecipe() => CurrentRecipe(_recipe.Build());

    private PipelineRecipe CurrentRecipe(PipelineRecipe recipe) =>
        _twoPassTable is null ? recipe : ReplaceEqualize(recipe, _twoPassTable);

    /// <summary>Only an Equalize at the head of the chain qualifies: the analysis must see the same pixels the
    /// table is applied to, so a crop or resize in front of it would need its own analysis stage.</summary>
    private static bool TryFindTwoPassEqualize(PipelineRecipe recipe, out int index)
    {
        index = -1;
        for (var i = 0; i < recipe.Steps.Count; i++)
        {
            if (recipe.Steps[i] is not OperatorStep step ||
                step.Operator.Category != OpCategory.Global ||
                step.Operator.Name != nameof(HistogramOps.Equalize))
                continue;

            if (index >= 0)
                return false;
            index = i;
        }

        return index == 0;
    }

    private static PipelineRecipe ReplaceEqualize(PipelineRecipe recipe, byte[] table)
    {
        var builder = new PipelineRecipeBuilder();
        foreach (var step in recipe.Steps)
        {
            switch (step)
            {
                case OperatorStep op when op.Operator.Category == OpCategory.Global &&
                                          op.Operator.Name == nameof(HistogramOps.Equalize):
                    builder.Append(ImageOp.PointLut("Equalize (two-pass)", table));
                    break;
                case OperatorStep op:
                    builder.Append(op.Operator, op.Lut, op.Second);
                    break;
                case GeometryStep geometry:
                    builder.Append(geometry.Descriptor);
                    break;
            }
        }

        return builder.Build();
    }

    /// <summary>Header geometry, read without consuming pixels. Paths reopen; a seekable stream is restored.
    /// A forward-only stream returns null and keeps the preflight path.</summary>
    private (int Width, int Height, WorkingFormat Format)? ProbeGeometry(CancellationToken cancellationToken)
    {
        FileStream? file = null;
        var stream = _stream;
        if (_path is not null)
            stream = file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream is null)
            return null;

        var start = stream.CanSeek ? stream.Position : 0;
        try
        {
            var load = _options.Load ?? LoadOptions.Default;
            var (working, rowStream, _) = Image.ResolveFormat(stream, start, load,
                preserveMetadata: false, cancellationToken);
            var decode = new DecodeOptions
            {
                Region = MediaContractAdapter.ToCodecRect(load.Region),
                ScaleDenominator = load.ScaleDenominator ?? 1,
                ApplyOrientation = load.ApplyOrientation,
            };
            using var reader = ImageCodecs.OpenRowReader(rowStream, MediaContractAdapter.ToCodecPixelFormat(working), decode,
                leaveOpen: true, cancellationToken);
            return (reader.Width, reader.Height, working);
        }
        finally
        {
            if (stream.CanSeek)
                stream.Position = start;
            file?.Dispose();
        }
    }

    private SourceCapabilities PlanSourceCapabilities()
    {
        if (_path is not null)
            return SourceCapabilities.Seekable | SourceCapabilities.Replayable |
                   SourceCapabilities.StableContent;
        if (_stream?.CanSeek == true)
            return SourceCapabilities.Seekable | SourceCapabilities.Replayable;
        return SourceCapabilities.ForwardOnly;
    }

    /// <summary>The pull chain the compiled sections describe, with every stage's buffers owned by the returned
    /// source.</summary>
    private IRowSource BuildChain(IRowSource source)
    {
        if (_streamPlan is { } planned)
        {
            _predictedBytes = planned.Workspace.BoundedBytes;
            return CompiledPlanExecutor.CreateStreamChain(planned, source, _options.Execute, Pool);
        }

        var recipe = CurrentRecipe();
        var compiled = PipelineCompiler.Compile(recipe, new CompileOptions
        {
            SourceWidth = source.Width,
            SourceHeight = source.Height,
            SourceFormat = source.Format,
            Source = SourceCapabilitiesFor(),
            Sink = SinkCapabilities.RowWritable,
            // Compiled for the pump it is about to build: a section boundary here is a stage, not a frame.
            Execute = _options.Execute,
            Explain = false,
        });

        if (compiled.Backend != ExecutionBackend.Stream)
            throw new InvalidOperationException(
                $"The stream pre-flight accepted a plan the compiler refused ({compiled.StreamRefusal}).");

        _predictedBytes = compiled.Workspace.BoundedBytes;
        return CompiledPlanExecutor.CreateStreamChain(compiled, source, _options.Execute, Pool);
    }

    /// <summary>
    /// Runs the chain into memory. With a region this decodes the rectangle only; without one it loads the source,
    /// then executes the compiled sections: operator runs as plans, geometry as the reshape it used to call.
    /// </summary>
    public Image ToImage(CancellationToken cancellationToken = default)
    {
        EnsureSingleUse();
        return ToImageCore(cancellationToken);
    }

    private Image ToImageCore(CancellationToken cancellationToken)
    {
        if (_region is { } region)
            return ToRegionCore(region, cancellationToken);

        var recipe = _recipe.Build();
        var current = _path is not null
            ? Image.Load(_path, _options.Load, cancellationToken)
            : Image.Load(_stream!, _options.Load, cancellationToken);

        try
        {
            if (recipe.Count == 0)
                return current;

            var compiled = PipelineCompiler.Compile(recipe, new CompileOptions
            {
                SourceWidth = current.Width,
                SourceHeight = current.Height,
                SourceFormat = current.Format,
                Source = SourceCapabilitiesFor(),
                Sink = SinkCapabilities.None,
                Execute = _options.Execute,
                Explain = false,
            });

            _predictedBytes = compiled.Workspace.BoundedBytes;
            var buffer = CompiledPlanExecutor.ExecuteFrame(compiled, current[0].Pixels.View,
                Pool, _options.Execute);
            var result = current.ReplaceBuffer(buffer);
            current.Dispose();
            return result;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>The region path: operator steps over the decoded rectangle, then at most one trailing resize on the
    /// materialised result. Anything else would silently produce a different image from the whole-file path.</summary>
    private Image ToRegionCore(ImageRect region, CancellationToken cancellationToken)
    {
        var recipe = _recipe.Build();
        var steps = new List<PlanStep>(recipe.Count);
        GeometryStep? resize = null;
        foreach (var step in recipe.Steps)
        {
            if (step is OperatorStep op)
            {
                if (resize is not null)
                    throw new NotSupportedException(
                        "A region run supports operator steps before the resize only; run the rest on the returned image.");
                steps.Add(new PlanStep(op.Operator, op.Lut, op.Second));
                continue;
            }

            var geometry = (GeometryStep)step;
            if (geometry.Kind == GeometryKind.Resize && step.Index == recipe.Count - 1)
            {
                resize = geometry;
                continue;
            }

            throw new NotSupportedException(
                "Region already selects the rectangle; crop/pad/flip and other geometry stages on top of it are not " +
                "supported. Use Region for the rectangle and run the rest on the returned image.");
        }

        var plan = ProcessingPlan.FromCompiled(steps, 0);

        var width = 0;
        var height = 0;
        if (resize is not null)
        {
            (width, height) = resize.Geometry.Map(region.Width, region.Height);
            if ((long)width * height > _options.Load.MaxPixels)
                throw new InvalidOperationException(
                    $"The destination would be {width}x{height} = {(long)width * height} pixels, above the "
                    + $"{_options.Load.MaxPixels} pixel limit.");
        }

        var regionImage = _path is not null
            ? Image.ProcessRegion(_path, plan, region, _options, cancellationToken, out var predicted)
            : Image.ProcessRegion(_stream!, plan, region, _options, cancellationToken, out predicted);

        if (resize is null)
        {
            _predictedBytes = predicted;
            return regionImage;
        }

        // The region executor produces the rectangle at its own size; the trailing resize is a second compiled
        // section over that image. Both halves are compiled plans, and the pixels are exactly
        // Load → Apply → Crop → Resize.
        try
        {
            var builder = new PipelineRecipeBuilder();
            builder.Append(GeometrySteps.Resize(width, height, resize.Resampler ?? Resampler.Bicubic));
            var compiled = PipelineCompiler.Compile(builder.Build(), new CompileOptions
            {
                SourceWidth = regionImage.Width,
                SourceHeight = regionImage.Height,
                SourceFormat = regionImage.Format,
                Sink = SinkCapabilities.None,
                Execute = _options.Execute,
                Explain = false,
            });

            // The region owner group has been released. Its result is the resize input, already in both peaks.
            _predictedBytes = Math.Max(predicted, compiled.Workspace.BoundedBytes);
            var buffer = CompiledPlanExecutor.ExecuteFrame(compiled, regionImage[0].Pixels.View,
                Pool, _options.Execute);
            var resized = regionImage.ReplaceBuffer(buffer);
            regionImage.Dispose();
            return resized;
        }
        catch
        {
            regionImage.Dispose();
            throw;
        }
    }

    /// <summary>One options bag for the pipeline; the region-specific execution knobs are unified here so a caller
    /// never has to remember which of the two carries the degree.</summary>
    private ProcessOptions ProcessOptions() => new()
    {
        Load = _options.Load,
        Save = _options.Save,
        Execute = _options.Execute,
        PreserveMetadata = _options.PreserveMetadata,
    };

    /// <summary>A path source reopens for each call; a stream has only one pass in it, and reading it twice would
    /// silently produce a truncated image. Say so instead.</summary>
    private void EnsureSingleUse()
    {
        if (_stream is null)
            return;

        if (_ran)
            throw new InvalidOperationException(
                "A transcode over a stream runs once: the stream has already been read to its end. Build a new " +
                "ImageTranscode over a fresh stream, or use a path source, which reopens.");

        _ran = true;
    }

    private ProcessReport MaterializedReport(Image image, StreamRefusal refusal) =>
        new(new ExecutionReport
        {
            SelectedMode = ExecutionMode.Materialized,
            RequestedPolicy = _options.Execute.Policy,
            FallbackReason = refusal == StreamRefusal.None
                ? ExecutionFallbackReason.None
                : ExecutionFallbackReason.Capability,
            OutputStrategy = OutputStrategy.Buffered,
        }, refusal, ReaderIsStreaming: false, EncoderIsStreaming: false,
            image.Width, image.Height, image.Height,
            _options.Save.Metadata is not null || (_options.PreserveMetadata && !image.Metadata.IsEmpty));
}
