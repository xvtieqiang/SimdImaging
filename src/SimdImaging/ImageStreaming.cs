using System.Buffers;
using Sdcb.SimdCodecs;
using Sdcb.SimdCodecs.Abstractions;
using Sdcb.SimdCodecs.Tiff;
using SimdImaging.Abstractions;
using SimdImaging.Processing;

namespace SimdImaging;

/// <summary>What <see cref="ImageTranscode"/> asks of the decode, the plan and the encode.</summary>
public sealed record ProcessOptions
{
    /// <summary>Defaults: native depth, whole image, encoder defaults.</summary>
    public static ProcessOptions Default { get; } = new();

    /// <summary>
    /// Decode options. <see cref="LoadOptions.Region"/>, <see cref="LoadOptions.ScaleDenominator"/> and
    /// <see cref="LoadOptions.ApplyOrientation"/> are handed to the codec's row reader, so a region decode streams
    /// in the same pass. <see cref="LoadOptions.PreferNativeScale"/> (with a scale above 1) cannot stream — the
    /// output size has to be negotiated from the whole header before decoding — so it falls back to the whole-image
    /// path and is reported as <see cref="StreamRefusal.DecodeNeedsWholeInput"/>.
    /// </summary>
    public LoadOptions? Load { get; init; }

    /// <summary>
    /// Whether the source's Exif / XMP / ICC blocks are carried into the output.
    /// <para>On by default. Reading metadata costs an extra pass over the file, but dropping Exif, XMP or ICC
    /// silently is a loss of information, and the extra pass is the price of not doing that. Opting out is
    /// explicit. <see cref="SaveOptions.Metadata"/> still replaces the blocks when only some of them matter.</para>
    /// </summary>
    public bool PreserveMetadata { get; init; } = true;

    /// <summary>Encoder options. <see cref="SaveOptions.Metadata"/> replaces whatever
    /// <see cref="PreserveMetadata"/> would have carried, and works regardless of it.</summary>
    public SaveOptions? Save { get; init; }

    /// <summary>Band height, parallel degree, working-set ceiling and cancellation for the plan.</summary>
    public ExecuteOptions? Execute { get; init; }
}

/// <summary>How a file-side chain produced its output.</summary>
public enum ProcessMode : byte
{
    /// <summary>The plan ran over decoded rows: the source was never held whole.</summary>
    Streamed = 0,

    /// <summary>The result was produced whole: the plan cannot stream, or a region was selected.</summary>
    Materialized,

    /// <summary>The plan ran one rectangle at a time and the encoder consumed rows as bands completed.</summary>
    Tiled,
}

/// <summary>What a file-side chain did, and how much of it was actually streamed.</summary>
/// <remarks>
/// The two <c>IsStreaming</c> flags are separate from <see cref="Mode"/> on purpose. A codec that cannot decode a
/// variant as its input arrives (progressive JPEG, interlaced PNG, a scaled decode) buffers the whole image behind
/// the row API: the plan still streams, the decode did not. Reporting one boolean would make that case
/// indistinguishable from a real stream.
/// </remarks>
/// <param name="Execution">The planner's decision and measured outcome. <see cref="Mode"/> is derived from it.</param>
/// <param name="Refusal">Why the plan was materialised; <see cref="StreamRefusal.None"/> when it streamed. A region
/// run also reports <see cref="StreamRefusal.None"/>: it is materialised because the caller selected a rectangle,
/// not because the plan refused rows. The two are told apart by the entry point that was called.</param>
/// <param name="ReaderIsStreaming">The decoder produced rows as the input arrived.</param>
/// <param name="EncoderIsStreaming">The encoder wrote the file as rows arrived (false for WebP lossless, palette
/// quantisation, or a TIFF writer whose stream cannot seek).</param>
/// <param name="Width">Output width.</param>
/// <param name="Height">Output height.</param>
/// <param name="RowsWritten">Rows written to the encoder.</param>
/// <param name="MetadataCarried">True when metadata blocks reached the encoder — from the source
/// (<see cref="ProcessOptions.PreserveMetadata"/> for a streamed run; a materialised run decodes the file whole and
/// carries what it holds) or from <see cref="ProcessOptions.Save"/>. False is the default for a streamed run and is
/// reported rather than left to be discovered.</param>
public readonly record struct ProcessReport(ExecutionReport Execution, StreamRefusal Refusal,
    bool ReaderIsStreaming, bool EncoderIsStreaming, int Width, int Height, int RowsWritten, bool MetadataCarried)
{
    /// <summary>The compatibility view of <see cref="Execution"/>: the two never hold separate state.</summary>
    public ProcessMode Mode => Execution.SelectedMode switch
    {
        ExecutionMode.Streaming => ProcessMode.Streamed,
        ExecutionMode.Tiled => ProcessMode.Tiled,
        _ => ProcessMode.Materialized,
    };

    internal CodecFootprint Codec { get; init; }

    public long PeakWorkingBytes => Execution.PeakWorkingBytes;
    public long PredictedWorkingBytes => Execution.PredictedWorkingBytes;

    /// <summary>Every layer streamed: the plan, the decoder and the encoder.</summary>
    public bool FullyStreamed => Mode == ProcessMode.Streamed && ReaderIsStreaming && EncoderIsStreaming;
}

/// <summary>One decoded-raster equivalent per buffered codec endpoint. This is an exposure
/// estimate, not a reservation: native planes, metadata and actual codec lifetimes are unknown.</summary>
internal readonly record struct CodecFootprint(long Decode, long Encode)
{
    internal static CodecFootprint Bind(int width, int height, WorkingFormat format, bool readerStreams,
        int outputWidth = 0, int outputHeight = 0, bool encoderStreams = true)
    {
        var bpp = format.BytesPerPixel();
        return new(readerStreams ? 0 : checked((long)width * height * bpp),
            encoderStreams ? 0 : checked((long)outputWidth * outputHeight * bpp));
    }

    internal string Describe(long engine) => FormattableString.Invariant(
        $"codec buffers: decode {Decode} B, encode {Encode} B in buffered raster equivalents, engine plus equivalents {checked(engine + Decode + Encode)} B (native allocations unknown, outside engine budget)");
}

public sealed partial class Image
{
    /// <summary>
    /// Whether the decode options need the whole input before a row can be produced: a codec-negotiated scale is
    /// chosen from the header, and a row reader has to be opened with its size already settled.
    /// </summary>
    internal static bool RequiresWholeInput(LoadOptions load) =>
        load.PreferNativeScale && (load.ScaleDenominator ?? 1) > 1;

    /// <summary>
    /// Decodes a stream into rows and hands them to a consumer without opening an encoder. The two-pass equalize
    /// analysis uses this for its first pass; the consumer reads every row exactly once.
    /// </summary>
    internal static void ScanRows(Stream source, LoadOptions load, Action<IRowSource> consume,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(consume);

        var start = source.CanSeek ? source.Position : 0;
        var (working, rowStream, _) = ResolveFormat(source, start, load, preserveMetadata: false,
            cancellationToken);
        if (working == WorkingFormat.Rgba32F)
            throw new NotSupportedException(
                "Float32 samples have no row reader: a two-pass analysis cannot decode them.");

        var decodeOptions = new DecodeOptions
        {
            Region = MediaContractAdapter.ToCodecRect(load.Region),
            ScaleDenominator = load.ScaleDenominator ?? 1,
            ApplyOrientation = load.ApplyOrientation,
        };

        using var reader = ImageCodecs.OpenRowReader(rowStream, MediaContractAdapter.ToCodecPixelFormat(working), decodeOptions,
            leaveOpen: true, cancellationToken);
        if ((long)reader.Width * reader.Height > load.MaxPixels)
            throw new InvalidOperationException(
                $"The decoded image would be {reader.Width}x{reader.Height} = " +
                $"{(long)reader.Width * reader.Height} pixels, above the {load.MaxPixels} pixel limit.");

        consume(new CodecRowSource(reader, working, cancellationToken));
    }

    /// <summary>
    /// Runs a caller-built stage chain: decode, wrap the rows through each stage, encode. The output size must be
    /// known up front because the encoder is opened before the first row is pulled.
    /// </summary>
    internal static ProcessReport ProcessChain(Stream source, Stream destination, ContainerFormat format,
        Func<int, int, (int Width, int Height)> sizeOf, Func<IRowSource, IRowSource> chain, ProcessOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(sizeOf);
        ArgumentNullException.ThrowIfNull(chain);
        if (format == ContainerFormat.Unknown)
            throw new ArgumentException("Unknown is not an encodable format.", nameof(format));

        options ??= ProcessOptions.Default;
        var load = options.Load ?? LoadOptions.Default;
        var save = options.Save ?? SaveOptions.Default;

        var start = source.CanSeek ? source.Position : 0;

        var (working, rowStream, headerMetadata) = ResolveFormat(source, start, load, options.PreserveMetadata,
            cancellationToken);
        if (working == WorkingFormat.Rgba32F)
            throw new NotSupportedException(
                "Float32 samples have no row reader: a streamed transcode cannot decode them. Load as Rgba32F and "
                + "encode explicitly, or ask for Rgba8 / Rgba16 in LoadOptions.Format.");

        var decodeOptions = new DecodeOptions
        {
            Region = MediaContractAdapter.ToCodecRect(load.Region),
            ScaleDenominator = load.ScaleDenominator ?? 1,
            ApplyOrientation = load.ApplyOrientation,
        };

        var pixelFormat = MediaContractAdapter.ToCodecPixelFormat(working);
        using var reader = ImageCodecs.OpenRowReader(rowStream, pixelFormat, decodeOptions, leaveOpen: true,
            cancellationToken);

        if ((long)reader.Width * reader.Height > load.MaxPixels)
            throw new InvalidOperationException(
                $"The decoded image would be {reader.Width}x{reader.Height} = {(long)reader.Width * reader.Height} "
                + $"pixels, above the {load.MaxPixels} pixel limit.");

        var (outputWidth, outputHeight) = sizeOf(reader.Width, reader.Height);

        // Build and reserve the complete pull chain before opening the encoder. A budget refusal or a failed stage
        // construction must not leave a partial header/frame in the caller's destination stream.
        var sourceRows = new CodecRowSource(reader, working, cancellationToken);
        var chained = chain(sourceRows);
        try
        {
            // Rent the final copy buffer as well as every row stage before the encoder can write its header.
            using var transfer = Pipeline.RentTransferBuffer(chained, options.Execute);

            // The encoder session is opened only after both output geometry and the engine-managed working set have
            // been validated. Codec-owned encoder buffers remain outside WorkspaceManager.
            ImageExporter.GuardEncodingDepth(chained.Format, format, save, "A streamed transcode");
            var encodeOptions = ImageExporter.BuildEncodeOptions(format, save);
            using var session = ImageCodecs.CreateEncoder(MediaContractAdapter.ToCodec(format), destination, encodeOptions, leaveOpen: true);
            // Colour encoding always travels (it is in the header the reader already parsed). Metadata blocks do not,
            // unless the caller asked for them or supplied their own: reading them means walking the whole file.
            var metadata = save.Metadata is { } supplied
                ? MediaContractAdapter.ToCodec(supplied)
                : headerMetadata;
            var frame = session.AddFrame(outputWidth, outputHeight, pixelFormat, reader.Info.ColorEncoding,
                metadata ?? ImageMetadata.Empty, null);
            var sink = new CodecRowSink(frame, cancellationToken);
            var writtenRows = Pipeline.Copy(chained, sink, cancellationToken, transfer);

            var codec = CodecFootprint.Bind(reader.Width, reader.Height, working, reader.IsStreaming,
                outputWidth, outputHeight, session.IsStreaming);
            var execution = new ExecutionReport
            {
                SelectedMode = ExecutionMode.Streaming,
                RequestedPolicy = options.Execute?.Policy ?? ExecutionPolicy.Auto,
                OutputStrategy = OutputStrategy.Banded,
                Passes = 1,
                SourceReads = 1,
            };
            var report = new ProcessReport(execution, StreamRefusal.None, reader.IsStreaming,
                session.IsStreaming, outputWidth, outputHeight, writtenRows, metadata is not null);
            session.Commit(cancellationToken);
            return report with { Codec = codec };
        }
        finally
        {
            (chained as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// The working format to decode into, and the stream the row reader should read.
    /// <para>Header-only: a seekable source is sniffed at its first kilobytes (a TIFF through its directory,
    /// which the codec reads without decoding), a forward-only one replays what was sniffed.
    /// <paramref name="preserveMetadata"/> also reads the file's metadata blocks on a seekable source: one
    /// extra pass over the compressed bytes, without decoding pixels.</para>
    /// </summary>
    internal static (WorkingFormat Format, Stream Rows, ImageMetadata? Metadata) ResolveFormat(Stream source,
        long start, LoadOptions load, bool preserveMetadata, CancellationToken cancellationToken)
    {
        var seekable = source.CanSeek;
        if (load.Format is { } requested)
        {
            if (seekable)
                source.Position = start;
            return (requested, source,
                preserveMetadata && seekable ? ReadMetadata(source, start, cancellationToken) : null);
        }

        var prefix = seekable
            ? ReadPrefix(source, start, 4096, cancellationToken)
            : ReadPrefixForward(source, 4096, cancellationToken);

        WorkingFormat format;
        Stream rows;
        if (TiffRegionSource.LooksLikeTiff(prefix))
        {
            // A TIFF's directory may sit after the pixels, so no prefix can tell its depth; the layout read can, for
            // a handful of seeks. It needs the header at absolute position 0, like every TIFF offset.
            if (!seekable || start != 0)
                throw new NotSupportedException(
                    "A TIFF can only be sniffed from a seekable source whose header is at position 0: its offsets are "
                    + "absolute. Name the working format in LoadOptions.Format to stream it from elsewhere.");

            var layout = TiffReader.ReadLayout(source, 0);
            source.Position = start;
            format = load.Format ?? (layout.BitsPerSample == 16 ? WorkingFormat.Rgba16 : WorkingFormat.Rgba8);
            rows = source;
        }
        else
        {
            if (!ImageCodecs.TryReadInfo(prefix, out var info))
            {
                prefix = seekable
                    ? ReadPrefix(source, start, 1 << 20, cancellationToken)
                    : ReadPrefixForward(source, 1 << 20, cancellationToken, prefix);
                if (!ImageCodecs.TryReadInfo(prefix, out info))
                    throw new NotSupportedException(
                        "The header did not fit in the 1 MiB this path buffers to sniff. Name the working format in "
                        + "LoadOptions.Format to stream it without a sniff.");
            }

            format = MediaContractAdapter.FromCodecSampleFormat(info.SampleFormat);
            rows = seekable ? source : new PrefixedStream(prefix, source);
        }

        return (format, rows,
            preserveMetadata && seekable ? ReadMetadata(source, start, cancellationToken) : null);
    }

    /// <summary>
    /// Reads the source's metadata blocks without decoding pixels. The codec session's <c>Metadata</c> property
    /// allocates a full decoded frame (126 MiB for an 8K PNG), which is exactly what a streamed transcode exists
    /// to avoid; <c>TryReadMetadata</c> over the compressed bytes allocates only the file's size.
    /// </summary>
    private static ImageMetadata ReadMetadata(Stream source, long start, CancellationToken cancellationToken)
    {
        var length = checked((int)(source.Length - start));
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            source.Position = start;
            var filled = 0;
            while (filled < length)
            {
                var read = source.Read(buffer, filled, length - filled);
                if (read <= 0)
                    break;
                filled += read;
                cancellationToken.ThrowIfCancellationRequested();
            }

            source.Position = start;
            return ImageCodecs.TryReadMetadata(buffer.AsSpan(0, filled), out var metadata)
                ? metadata
                : ImageMetadata.Empty;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Reads up to <paramref name="length"/> bytes from a forward-only stream, keeping the bytes of an
    /// earlier read so the caller can grow the sniff without losing them.</summary>
    private static byte[] ReadPrefixForward(Stream source, int length, CancellationToken cancellationToken,
        byte[]? head = null)
    {
        var buffer = new byte[Math.Max(length, head?.Length ?? 0)];
        head?.CopyTo(buffer, 0);
        var filled = head?.Length ?? 0;
        while (filled < length)
        {
            var read = source.Read(buffer, filled, length - filled);
            if (read <= 0)
                break;
            filled += read;
            cancellationToken.ThrowIfCancellationRequested();
        }

        return filled == buffer.Length ? buffer : buffer[..filled];
    }

    /// <summary>Reads up to <paramref name="length"/> bytes from the source's current position and, when it can seek,
    /// puts the position back so the reader that follows sees the image from its first byte.</summary>
    private static byte[] ReadPrefix(Stream source, long start, int length, CancellationToken cancellationToken)
    {
        var available = source.CanSeek && source.Length > start
            ? (int)Math.Min(source.Length - start, length)
            : length;
        var buffer = new byte[Math.Max(4, available)];
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = source.Read(buffer, filled, buffer.Length - filled);
            if (read <= 0)
                break;
            filled += read;
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (source.CanSeek)
            source.Position = start;

        return filled == buffer.Length ? buffer : buffer[..filled];
    }

    /// <summary>The codec's row reader as a <see cref="IRowSource"/>, so the plan can pull bands from it.</summary>
    private sealed class CodecRowSource(IImageRowReader reader, WorkingFormat format,
        CancellationToken cancellationToken) : IRowSource
    {
        public int Width => reader.Width;

        public int Height => reader.Height;

        public WorkingFormat Format => format;

        public int ReadRows(Span<byte> destination, int stride, int maxRows) =>
            reader.ReadRows(destination, maxRows, stride, cancellationToken);
    }

    /// <summary>The encoder session's frame as a <see cref="IRowSink"/>: rows go out as they are finished.</summary>
    private sealed class CodecRowSink(StreamFrameEncoder frame, CancellationToken cancellationToken) : IRowSink
    {
        public void WriteRows(ReadOnlySpan<byte> rows, int stride, int rowCount) =>
            frame.WriteRows(rows, rowCount, stride, cancellationToken);
    }

    /// <summary>
    /// A forward-only stream that serves bytes already read for sniffing, then continues with the real stream.
    /// Needed because <c>OpenRowReader</c> re-reads the header from position 0 and a request body cannot go back.
    /// </summary>
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream inner) : Stream
    {
        private int _consumed;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_consumed < prefix.Length)
            {
                var take = Math.Min(buffer.Length, prefix.Length - _consumed);
                prefix.Span.Slice(_consumed, take).CopyTo(buffer);
                _consumed += take;
                return take;
            }

            return inner.Read(buffer);
        }

        public override int ReadByte()
        {
            Span<byte> one = stackalloc byte[1];
            return Read(one) == 1 ? one[0] : -1;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
