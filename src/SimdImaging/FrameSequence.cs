using System.Runtime.CompilerServices;
using System.Threading.Channels;
using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Compilation;

namespace SimdImaging;

/// <summary>
/// Applies one operator chain to a stream of external video frames with bounded work in flight.
/// </summary>
/// <remarks>
/// <para>
/// The plan is compiled once from the first frame's geometry and format, then reused for every frame — this is
/// not a per-frame <c>image.Pipe()...</c>. Each frame is imported into a working image, run through the same
/// compiled plan, and handed to the sink. The operator set is the shared <see cref="ImageOpPipeline{TSelf}"/>,
/// so a frame chain has exactly the same operators and bytes as a single-image chain.
/// </para>
/// <para>
/// A bounded channel provides backpressure: the producer cannot enqueue more than
/// <see cref="FrameSequenceOptions.MaxInFlightFrames"/> frames ahead of the consumer, so a decoder that outruns
/// processing is throttled instead of allocating without limit. Cancellation stops both the pump and the plan
/// between bands, and every frame still in the channel or being processed is disposed — a borrowed decoder
/// buffer is not silently kept past the frame's lifetime.
/// </para>
/// <para>
/// <b>Order and time.</b> Output order is input order, always: the pump is single-consumer and never reorders.
/// Presentation timestamps are carried, not enforced — a non-monotonic stream is counted in
/// <see cref="FrameSequenceReport.OutOfOrderTimestamps"/> and still processed in arrival order, because a
/// source may legitimately reset its clock and only the caller knows whether that is a fault.
/// </para>
/// </remarks>
public sealed class FrameSequence : ImageOpPipeline<FrameSequence>, IDisposable
{
    private readonly PipelineRecipeBuilder _recipe = new();
    private readonly IPixelPool? _pool;
    private bool _finished;

    internal FrameSequence(IPixelPool? pool = null) => _pool = pool;

    /// <summary>Starts a frame chain. Frames keep their own geometry; all frames in one run must match the first.</summary>
    public static FrameSequence Create(IPixelPool? pool = null) => new(pool);

    protected override FrameSequence Step(ImageOp op)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _recipe.Append(op);
        return this;
    }

    protected override FrameSequence Step(ImageOp op, PixelView second)
    {
        ObjectDisposedException.ThrowIf(_finished, this);
        _recipe.Append(op, second: second);
        return this;
    }

    /// <summary>
    /// Pumps frames from <paramref name="source"/> through the chain, calling <paramref name="sink"/> for each
    /// processed frame in input order. The sink is awaited before the next frame is released, so a slow sink
    /// applies backpressure to the producer through the bounded channel.
    /// </summary>
    public async Task<FrameSequenceReport> RunAsync(
        IAsyncEnumerable<MediaFrame> source,
        Func<ProcessedFrame, ValueTask> sink,
        FrameSequenceOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sink);
        ObjectDisposedException.ThrowIf(_finished, this);
        _finished = true;

        options ??= new FrameSequenceOptions();
        if (options.MaxInFlightFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxInFlightFrames must be at least 1.");

        var workspace = options.Workspace ?? new WorkspaceManager(options.MaxWorkingBytes);
        var channel = Channel.CreateBounded<MediaFrame>(new BoundedChannelOptions(options.MaxInFlightFrames)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });

        // The plan is built once on the first frame and kept for the whole run. Geometry is tracked here so a
        // later frame of a different size is refused instead of silently recompiled.
        CompiledExecutionPlan? compiled = null;
        ExecuteOptions? execute = null;
        var sourceWidth = 0;
        var sourceHeight = 0;
        var sourceFormat = default(WorkingFormat);
        var geometryKnown = false;
        var processed = 0;
        var failed = 0;
        var dropped = 0;
        var outOfOrder = 0;
        long? lastPts = null;
        var importOptions = options.Import;
        var inFlight = new InFlightCounter();

        // Producer runs ahead by at most MaxInFlightFrames because WriteAsync waits when the channel is full.
        // A frame that fails to enqueue is disposed by this task, so a cancelled pump leaks no borrowed buffer.
        var producer = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in source.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    inFlight.Enter();
                    try
                    {
                        await channel.Writer.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        inFlight.Exit();
                        frame.Dispose();
                        throw;
                    }
                }

                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    // Presentation time is a diagnostic, not a gate: a source may reset its clock mid-stream,
                    // and only the caller knows whether that is an error. Count it, keep the input order.
                    if (frame.Pts is { } pts)
                    {
                        if (lastPts is { } previous && pts <= previous)
                            outOfOrder++;
                        lastPts = pts;
                    }

                    // Dropping is the caller's policy, expressed as a predicate on the input frame. The frame
                    // is released by the finally block either way; a dropped frame never reaches the sink.
                    if (options.ShouldProcess is { } keep && !keep(frame))
                    {
                        dropped++;
                        continue;
                    }

                    if (!frame.Surface.IsValid)
                        throw new ObjectDisposedException(nameof(frame), "A frame's surface was released before processing.");

                    // FromSurface copies the frame's pixels into an owned working image; the input frame's lease
                    // can then be released without invalidating the result.
                    using var image = Image.FromSurface(frame.Surface, importOptions);

                    if (!geometryKnown)
                    {
                        sourceWidth = image.Width;
                        sourceHeight = image.Height;
                        sourceFormat = image.Format;
                        geometryKnown = true;
                        execute = new ExecuteOptions
                        {
                            Workspace = workspace,
                            MaxWorkingBytes = options.MaxWorkingBytes,
                            CancellationToken = cancellationToken,
                        };
                        if (!_recipe.IsEmpty)
                        {
                            var compileOptions = new CompileOptions
                            {
                                SourceWidth = sourceWidth,
                                SourceHeight = sourceHeight,
                                SourceFormat = sourceFormat,
                                Source = SourceCapabilities.Seekable | SourceCapabilities.Replayable |
                                         SourceCapabilities.StableContent,
                                BandRows = options.BandRows,
                                Execute = execute,
                            };
                            compiled = PipelineCompiler.Compile(_recipe.Build(), compileOptions);
                        }
                    }
                    else if (image.Width != sourceWidth || image.Height != sourceHeight || image.Format != sourceFormat)
                    {
                        throw new InvalidDataException(
                            $"Frame geometry {image.Width}x{image.Height} {image.Format} differs from the first " +
                            $"frame {sourceWidth}x{sourceHeight} {sourceFormat}; one plan cannot serve both.");
                    }

                    Image result;
                    if (compiled is null)
                    {
                        result = image.Clone(_pool);
                    }
                    else
                    {
                        var buffer = CompiledPlanExecutor.ExecuteFrame(
                            compiled, image[0].Pixels.View, _pool, execute);
                        result = image.ReplaceBuffer(buffer);
                    }

                    var output = new ProcessedFrame(result, frame.TimeBase, frame.Pts, frame.Duration, frame.SequenceIndex);
                    try
                    {
                        await sink(output).ConfigureAwait(false);
                    }
                    finally
                    {
                        output.Dispose();
                    }

                    processed++;
                }
                catch (Exception ex) when (!options.StopOnFrameError)
                {
                    failed++;
                    options.OnFrameError?.Invoke(frame.Pts, ex);
                }
                finally
                {
                    frame.Dispose();
                    inFlight.Exit();
                }
            }

            // Surface the producer's fault, if any, once buffered frames have drained.
            await producer.ConfigureAwait(false);
        }
        finally
        {
            channel.Writer.TryComplete();
            while (channel.Reader.TryRead(out var abandoned))
            {
                abandoned.Dispose();
                inFlight.Exit();
            }
            if (!producer.IsCompleted)
            {
                try { await producer.ConfigureAwait(false); } catch { /* surfaced above or by cancellation */ }
            }
        }

        return new FrameSequenceReport(
            processed, failed, dropped, outOfOrder, workspace.PeakBytes,
            options.MaxInFlightFrames, inFlight.Peak);
    }

    /// <summary>Prevents further configuration. Does not own or dispose any frame.</summary>
    public void Dispose() => _finished = true;

    /// <summary>
    /// Counts frames the pump is holding — awaiting enqueue, queued in the channel, or inside the sink — and
    /// keeps the high-water mark. A frame is counted before <c>WriteAsync</c> so a frame blocked on a full
    /// channel is visible, which is why the peak can reach <c>MaxInFlightFrames + 2</c> and no further.
    /// </summary>
    private sealed class InFlightCounter
    {
        private int _current;
        private int _peak;

        public int Peak => Volatile.Read(ref _peak);

        public void Enter()
        {
            var now = Interlocked.Increment(ref _current);
            var seen = Volatile.Read(ref _peak);
            while (now > seen)
            {
                var prior = Interlocked.CompareExchange(ref _peak, now, seen);
                if (prior == seen)
                    return;
                seen = prior;
            }
        }

        public void Exit() => Interlocked.Decrement(ref _current);
    }
}

/// <summary>Knobs for one <see cref="FrameSequence.RunAsync"/> call.</summary>
public sealed record FrameSequenceOptions
{
    /// <summary>How many frames the producer may run ahead. Bounds in-flight memory; default 2.</summary>
    public int MaxInFlightFrames { get; init; } = 2;

    /// <summary>How each frame's surface is imported into a working image. Defaults match <see cref="Image.FromSurface"/>.</summary>
    public SurfaceImportOptions Import { get; init; } = SurfaceImportOptions.Default;

    /// <summary>Shared ceiling on working memory across the run; 0 is unlimited.</summary>
    public long MaxWorkingBytes { get; init; }

    /// <summary>Rows per band for the compiled plan; 0 lets the executor choose.</summary>
    public int BandRows { get; init; }

    /// <summary>Reservation account to use; null creates one scoped to this run.</summary>
    public WorkspaceManager? Workspace { get; init; }

    /// <summary>Abort the whole run on the first frame error instead of reporting it and continuing.</summary>
    public bool StopOnFrameError { get; init; }

    /// <summary>
    /// Decides whether a frame is processed. Returning false drops the frame — it is released without
    /// reaching the sink and counted in <see cref="FrameSequenceReport.Dropped"/>. Dropping is the caller's
    /// policy; the pump never decides on its own that a frame is not worth processing.
    /// </summary>
    public Func<MediaFrame, bool>? ShouldProcess { get; init; }

    /// <summary>Optional callback for a per-frame error when <see cref="StopOnFrameError"/> is false.</summary>
    public Action<long?, Exception>? OnFrameError { get; init; }
}

/// <summary>
/// One processed frame: pixels plus the input frame's unchanged time semantics. It is valid only for the
/// duration of the sink callback — <see cref="FrameSequence.RunAsync"/> disposes it once the callback returns,
/// so a sink that needs the pixels past that point must copy them into its own buffer.
/// </summary>
public sealed class ProcessedFrame : IDisposable
{
    private int _disposed;

    internal ProcessedFrame(Image image, TimeBase timeBase, long? pts, long duration, long? sequenceIndex)
    {
        Image = image;
        TimeBase = timeBase;
        Pts = pts;
        Duration = duration;
        SequenceIndex = sequenceIndex;
    }

    /// <summary>The processed pixels. Valid until this frame is disposed.</summary>
    public Image Image { get; }

    /// <summary>Presentation timestamp in <see cref="TimeBase"/> ticks, or null when the source carried none.</summary>
    public long? Pts { get; }

    /// <summary>Duration in <see cref="TimeBase"/> ticks, copied from the input frame.</summary>
    public long Duration { get; }

    /// <summary>The clock <see cref="Pts"/> and <see cref="Duration"/> are expressed in.</summary>
    public TimeBase TimeBase { get; }

    /// <summary>The input frame's sequence index, or null when the source did not number its frames.</summary>
    public long? SequenceIndex { get; }

    /// <summary>Releases the processed pixels. Idempotent.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        Image.Dispose();
    }
}

/// <summary>
/// Outcome of a frame run. <paramref name="PeakInFlightFrames"/> is the measured high-water mark of frames the
/// pump held at once (awaiting enqueue, queued, or in the sink); it stays at or below
/// <paramref name="MaxInFlightFrames"/> + 2 no matter how many frames the run processed.
/// <para>
/// <paramref name="Dropped"/> counts frames the caller's <see cref="FrameSequenceOptions.ShouldProcess"/>
/// rejected, and <paramref name="OutOfOrderTimestamps"/> counts frames whose presentation timestamp did not
/// increase — a reset clock or a genuinely unordered source. Neither aborts the run: the first is policy, the
/// second is the caller's to judge.
/// </para>
/// </summary>
public sealed record FrameSequenceReport(
    int Processed,
    int Failed,
    int Dropped,
    int OutOfOrderTimestamps,
    long PeakWorkingBytes,
    int MaxInFlightFrames,
    int PeakInFlightFrames);
