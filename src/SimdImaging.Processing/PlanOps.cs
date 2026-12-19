using SimdImaging.Processing.Internal;
using SimdImaging.Processing.Contracts;
using SimdImaging.Abstractions;

namespace SimdImaging.Processing;

/// <summary>
/// The operators a <see cref="ProcessingPlan"/> can run, each carrying its own support radius.
/// </summary>
/// <remarks>
/// <para>
/// Every factory here knows how far its operator reads, because that follows from the operator's own parameters:
/// a Gaussian's support is <c>ceil(3σ)</c>, a box blur's is its radius, a point operator reads one pixel. None of
/// that is the caller's business, and none of it can be got wrong.
/// </para>
/// <para>
/// Coverage is explicit rather than reflective: an operator appears here once its support has been measured.
/// <c>HaloDeclarationTests</c> derives the smallest halo that reproduces the whole-image result and compares it
/// with what this class claims. Operators not listed here cannot be planned yet, which is honest — nobody has
/// established what they read.
/// </para>
/// </remarks>
public static class PlanOps
{
    private static ImageOp Create(string name, OpCategory category, IInputFootprint footprint,
        WorkspaceModel workspace, KernelImplementations kernels,
        WorkingFormatMask formats = WorkingFormatMask.All, ExecutionRequirements? requirements = null,
        PassModel pass = PassModel.Single, PixelSemantics? semantics = null,
        int? haloX = null, int? haloY = null, InputPort? input = null, InputPort? input2 = null,
        WorkingFormat? outputFormat = null, Func<PixelView, ImageRect>? injectedRect = null,
        OperatorWork? work = null) =>
        new(OperatorContract.Create(name, category, formats, footprint, workspace, requirements, pass, semantics,
                input: input, input2: input2, outputFormat: outputFormat, haloX: haloX, haloY: haloY, work: work),
            kernels, injectedRect);

    /// <summary>
    /// A step that changes the working format. Its plan kernel throws: a same-format plan cannot carry it, and the
    /// compiler executes the whole-image form as a format section. The throw is a guard against a caller who
    /// reaches the kernel by bypassing <see cref="ProcessingPlan.Add(ImageOp)"/>.
    /// </summary>
    private static ImageOp FormatStep(string name, Func<PixelView, IPixelPool?, WorkingBuffer> op,
        Func<int, int, int, WorkingFormat, long> scratch, IInputFootprint footprint, WorkingFormat outputFormat,
        PassModel pass, PixelSemantics semantics, InputPort? second = null,
        WorkspaceScope scratchScope = WorkspaceScope.PerWorker)
    {
        return Create(name, second is null ? OpCategory.Global : OpCategory.Composite, footprint,
            WorkspaceModel.Of(scratch, scratchScope),
            new KernelImplementations(
                (_, _, _, _) => throw new NotSupportedException(
                    $"'{name}' changes the working format; run it through a compiled recipe."),
                wholeImage: op),
            WorkingFormatMask.All, ExecutionRequirements.WholeImage, pass, semantics,
            input: new InputPort("source", PortRole.Source, WorkingFormatMask.All, Required: true),
            input2: second,
            outputFormat: outputFormat);
    }

    /// <summary>
    /// A point step writes directly into the executor's destination: the row transform or table reads the
    /// source band and fills the owned columns, so no materialised band buffer or copy exists.
    /// </summary>
    private static ImageOp Point(string name, Func<PixelView, IPixelPool?, WorkingBuffer> op, IntoColumnsKernel intoColumns,
        WorkspaceModel workspace, WorkingFormatMask formats = WorkingFormatMask.All, PixelSemantics? semantics = null)
    {
        IntoKernel into = (source, destination, destinationY, rows, offset) =>
            intoColumns(source, destination, destinationY, rows, offset, 0, source.Width, 0);
        return Create(name, OpCategory.Point, IdentityFootprint.Instance, workspace,
            new KernelImplementations(PlanSteps.Neighborhood(v => op(v, null), 0, 0, into), wholeImage: op, into, inPlace: true,
                intoColumns: intoColumns), formats, semantics: semantics);
    }

    private static ImageOp LutPoint(string name, PointOps.RowTransform transform, Func<PixelView, IPixelPool?, WorkingBuffer> op,
        WorkingFormatMask formats = WorkingFormatMask.All, PixelSemantics? semantics = null,
        Func<int, int, WorkingFormat, long>? wholeImage = null)
    {
        var shortTable = new Lazy<ushort[]>(() => PointLut.BuildRgba16Table(transform),
            LazyThreadSafetyMode.ExecutionAndPublication);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            PointOps.ApplyLutInto(source, destination, destinationY, rows, offset, transform, firstOutput,
                outputColumns, destinationX, shortTable);
        var perWorker = (int width, int _, int rows, WorkingFormat format) => format switch
        {
            WorkingFormat.Rgba8 => 4L * 256,
            WorkingFormat.Rgba16 when (long)width * rows >= PointOps.Lut16PixelFloor => 4L * 65536 * sizeof(ushort),
            _ => (long)width * 4 * sizeof(float),
        };
        var workspace = wholeImage is null
            ? WorkspaceModel.Of(perWorker)
            : WorkspaceModel.OfMixed(perWorker, (width, height, _, format) => wholeImage(width, height, format));
        return Point(name, op, intoColumns, workspace, formats, semantics);
    }

    private static ImageOp FloatPoint(string name, PointOps.RowTransform transform, Func<PixelView, IPixelPool?, WorkingBuffer> op,
        WorkingFormatMask formats = WorkingFormatMask.All, PixelSemantics? semantics = null,
        Func<int, int, WorkingFormat, long>? wholeImage = null)
    {
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            PointOps.ApplyInto(source, destination, destinationY, rows, offset, transform, firstOutput,
                outputColumns, destinationX);
        var perWorker = (int width, int _, int _, WorkingFormat _) => (long)width * 4 * sizeof(float);
        var workspace = wholeImage is null
            ? WorkspaceModel.Of(perWorker)
            : WorkspaceModel.OfMixed(perWorker, (width, height, _, format) => wholeImage(width, height, format));
        return Point(name, op, intoColumns, workspace, formats, semantics);
    }

    /// <summary>
    /// A point step that writes its destination directly on Rgba8: the transform runs once over a 256-value ramp to
    /// build a byte table, and the table is what the kernel applies. The table is built from the same row transform
    /// the operator uses, so it cannot drift from the arithmetic it replaces.
    /// </summary>
    private static ImageOp PointTable(string name, PointOps.RowTransform transform, Func<PixelView, IPixelPool?, WorkingBuffer> op,
        WorkingFormatMask formats = WorkingFormatMask.All, PixelSemantics? semantics = null)
    {
        if (ForceAdapterPoint)
            return LutPoint(name, transform, op, formats, semantics);

        var table = new Lazy<byte[]>(() => PointLut.BuildByteTable(transform), LazyThreadSafetyMode.ExecutionAndPublication);
        var shortTable = new Lazy<ushort[]>(() => PointLut.BuildRgba16Table(transform),
            LazyThreadSafetyMode.ExecutionAndPublication);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
        {
            if (source.Format == WorkingFormat.Rgba8)
                PlanSteps.ApplyTable(source, destination, firstOutput, destinationX, outputColumns, offset,
                    destinationY, rows, table.Value);
            else
                PointOps.ApplyLutInto(source, destination, destinationY, rows, offset, transform, firstOutput,
                    outputColumns, destinationX, shortTable);
        };
        var perWorker = (int width, int _, int rows, WorkingFormat format) =>
            format == WorkingFormat.Rgba8 ? 0L
            : format == WorkingFormat.Rgba16 && (long)width * rows >= PointOps.Lut16PixelFloor
                ? 4L * 65536 * sizeof(ushort)
                : (long)width * 4 * sizeof(float);
        var workspace = WorkspaceModel.OfMixed(perWorker,
            (_, _, _, format) => format == WorkingFormat.Rgba8 ? 4L * 256 : 0L);
        IntoKernel into = (source, destination, destinationY, rows, offset) =>
            intoColumns(source, destination, destinationY, rows, offset, 0, source.Width, 0);
        return Create(name, OpCategory.Point, IdentityFootprint.Instance, workspace,
            new KernelImplementations(PlanSteps.Neighborhood(v => op(v, null), 0, 0, into), wholeImage: op, into,
                prepare: (_, _, format) => { if (format == WorkingFormat.Rgba8) _ = table.Value; },
                byteTable: table, tablePreparationBytes: ByteTablePreparationBytes, inPlace: true,
                intoColumns: intoColumns), formats, semantics: semantics);
    }

    // The cached byte table is the only preparation allocation: the ramp and probe rows live on the stack.
    private const long ByteTablePreparationBytes = 4L * 256;

    /// <summary>
    /// Routes table-backed point steps through the general row-transform path instead. A measurement switch with the
    /// same job as <c>PointOps.ForceScalarPoint</c>: without it the old path disappears with the change that removed it,
    /// and the only number anyone can quote afterwards is the one from before the change.
    /// </summary>
    internal static bool ForceAdapterPoint;

    private static WorkingFormatMask FormatMask(WorkingFormat format) => format switch
    {
        WorkingFormat.Rgba8 => WorkingFormatMask.Rgba8,
        WorkingFormat.Rgba16 => WorkingFormatMask.Rgba16,
        WorkingFormat.Rgba32F => WorkingFormatMask.Rgba32F,
        _ => WorkingFormatMask.None,
    };

    /// <summary>
    /// A neighbourhood step that keeps a number of float planes proportional to its halo: the separable blurs
    /// and the 3x3 family both do, at sixteen bytes per pixel per row. The estimator's <c>rows</c> argument
    /// already includes the halo.
    /// </summary>
    private static ImageOp Neighborhood(string name, int halo, Func<PixelView, IPixelPool?, WorkingBuffer> op,
        Func<int, int, int, WorkingFormat, long>? scratch = null, IntoKernel? into = null,
        PassModel pass = PassModel.Single, PixelSemantics? semantics = null, bool scratchIncludesResult = false,
        int minBandRows = 0, Lazy<float[]>? separableKernel = null, OperatorWork? work = null,
        IntoKernel? rowInto = null, Action<int, int, WorkingFormat>? prepare = null,
        IntoColumnsKernel? intoColumns = null, Func<int, int, WorkingFormat, long>? wholeImageScratch = null)
    {
        var footprint = halo == 0
            ? (IInputFootprint)IdentityFootprint.Instance
            : new HaloFootprint(halo, halo);
        var estimate = scratch ?? ((width, _, rows, _) => (long)rows * width * 16);
        Func<int, int, int, WorkingFormat, long> perWorker = (width, height, rows, format) =>
        {
            var bytes = estimate(width, height, rows, format);
            return into is not null || scratchIncludesResult
                ? bytes
                : checked(bytes + ((long)width * rows * format.BytesPerPixel()));
        };
        var workspace = wholeImageScratch is null
            ? WorkspaceModel.Of(perWorker)
            : WorkspaceModel.OfMixed(perWorker, (width, height, _, format) => wholeImageScratch(width, height, format));
        return Create(name, OpCategory.Neighborhood, footprint, workspace,
            new KernelImplementations(PlanSteps.Neighborhood(v => op(v, null), halo, halo, rowInto ?? into), wholeImage: op, into,
                prepare: prepare, separableKernel: separableKernel, rowInto: rowInto,
                intoColumns: intoColumns),
            requirements: ExecutionRequirements.RowBands with { MinBandRows = minBandRows },
            pass: pass, semantics: semantics, work: work);
    }

    /// <summary>
    /// Whole-image steps run once on the calling thread. A step that has not declared its workspace is reported as
    /// undeclared rather than as zero — the budget refuses to pretend it can enforce a ceiling it cannot see.
    /// </summary>
    private static ImageOp Global(string name, Func<PixelView, IPixelPool?, WorkingBuffer> op,
        Func<int, int, int, WorkingFormat, long>? scratch = null, IInputFootprint? footprint = null,
        PassModel pass = PassModel.Single, StateScope state = StateScope.None,
        ExecutionOrder order = ExecutionOrder.Any, Determinism determinism = Determinism.CoordinateDeterministic,
        PixelSemantics? semantics = null, WorkingFormat? outputFormat = null, bool scratchIncludesResult = false,
        WorkspaceScope scratchScope = WorkspaceScope.PerWorker,
        Func<int, int, int, WorkingFormat, long>? wholeImageScratch = null)
    {
        var requirements = ExecutionRequirements.WholeImage with
        {
            State = state,
            Order = order,
            Determinism = determinism,
        };

        WorkspaceModel workspace;
        if (scratchIncludesResult && scratch is not null)
        {
            var withResult = scratch;
            scratch = (width, height, rows, format) => checked(withResult(width, height, rows, format)
                - (long)width * height * format.BytesPerPixel());
        }

        if (scratch is null && wholeImageScratch is null)
        {
            workspace = WorkspaceModel.Undeclared;
        }
        else if (wholeImageScratch is not null)
        {
            if (scratchScope != WorkspaceScope.PerWorker)
                throw new ArgumentException("A mixed global workspace requires per-worker scratch.", nameof(scratchScope));

            workspace = WorkspaceModel.OfMixed(scratch, wholeImageScratch);
        }
        else if (scratch is not null && scratchScope == WorkspaceScope.WholeImage)
        {
            workspace = WorkspaceModel.Of(scratch, WorkspaceScope.WholeImage);
        }
        else if (scratchScope == WorkspaceScope.PerCall)
        {
            workspace = WorkspaceModel.Of(scratch!, WorkspaceScope.PerCall);
        }
        else
        {
            workspace = WorkspaceModel.Of(scratch!);
        }

        return Create(name, OpCategory.Global, footprint ?? WholeSourceFootprint.Instance,
            workspace,
            new KernelImplementations(PlanSteps.Global(v => op(v, null)), wholeImage: op),
            requirements: requirements, pass: pass, semantics: semantics, outputFormat: outputFormat);
    }

    /// <summary>Matrix point steps write the caller's destination instead of materialising a band result.</summary>
    private static ImageOp MatrixPoint(string name, Func<PixelView, IPixelPool?, WorkingBuffer> owned, Func<float[]> matrix)
    {
        var coefficients = new Lazy<float[]>(matrix);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            PointOps.ColorMatrixInto(source, coefficients.Value, destination, destinationY, rows, offset,
                firstOutput, outputColumns, destinationX);
        var workspace = WorkspaceModel.OfMixed(
            (width, _, _, format) => format == WorkingFormat.Rgba8
                ? 3L * 256 * 4 * sizeof(float)
                : (long)width * 4 * sizeof(float),
            (_, _, _, _) => 12L * sizeof(float));
        return Point(name, owned, intoColumns, workspace);
    }

    /// <summary>Brightness by <paramref name="amount"/>.</summary>
    public static ImageOp Brightness(float amount)
    {
        if (!float.IsFinite(amount))
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "Brightness must be finite.");
        return PointTable(nameof(PointOps.Brightness), PointOps.BrightnessRow(amount),
            (v, pool) => PointOps.Brightness(v, amount, pool));
    }

    /// <summary>Contrast about the mid-point.</summary>
    public static ImageOp Contrast(float amount) =>
        PointTable(nameof(PointOps.Contrast), PointOps.ContrastRow(amount), (v, pool) => PointOps.Contrast(v, amount, pool));

    /// <summary>Gamma correction; above one darkens.</summary>
    public static ImageOp Gamma(float gamma) =>
        PointTable(nameof(PointOps.Gamma), PointOps.GammaRow(gamma), (v, pool) => PointOps.Gamma(v, gamma, pool));

    /// <summary>Inverts the colour channels, leaving alpha.</summary>
    public static ImageOp Invert() =>
        PointTable(nameof(PointOps.Invert), PointOps.InvertRow(), (v, pool) => PointOps.Invert(v, pool));

    /// <summary>BT.601 luma, alpha untouched.</summary>
    public static ImageOp Grayscale(bool bt709 = false) =>
        MatrixPoint(nameof(PointOps.Grayscale), (v, pool) => PointOps.Grayscale(v, bt709, pool),
            () => PointOps.GrayscaleCoefficients(bt709));

    /// <summary>Blends towards a sepia tone; zero is identity.</summary>
    public static ImageOp Sepia(float amount = 1f) =>
        MatrixPoint(nameof(PointOps.Sepia), (v, pool) => PointOps.Sepia(v, amount, pool),
            () => PointOps.SepiaCoefficients(amount));

    /// <summary>Scales saturation about luma.</summary>
    public static ImageOp Saturation(float amount, bool bt709 = false) =>
        MatrixPoint(nameof(PointOps.Saturation), (v, pool) => PointOps.Saturation(v, amount, bt709, pool),
            () => PointOps.SaturationCoefficients(amount, bt709));

    /// <summary>Quantizes each channel to <paramref name="levels"/> steps.</summary>
    public static ImageOp Posterize(int levels) =>
        PointTable(nameof(PointOps.Posterize), PointOps.PosterizeRow(levels), (v, pool) => PointOps.Posterize(v, levels, pool));

    /// <summary>Remaps the tone curve between a black and a white point.</summary>
    public static ImageOp Levels(float inputBlack, float inputWhite, float gamma = 1f,
        float outputBlack = 0f, float outputWhite = 1f) =>
        LutPoint(nameof(PointOps.Levels),
            PointOps.LevelsRow(inputBlack, inputWhite, gamma, outputBlack, outputWhite),
            (v, pool) => PointOps.Levels(v, inputBlack, inputWhite, gamma, outputBlack, outputWhite, pool),
            wholeImage: (_, _, _) => 1024L * sizeof(float));

    /// <summary>Gaussian blur; support is <c>ceil(3σ)</c>, which is where the halo comes from.</summary>
    public static ImageOp GaussianBlur(float sigma)
    {
        var kernel = new Lazy<float[]>(() => FilterOps.GaussianKernel(sigma));
        return Neighborhood(nameof(FilterOps.GaussianBlur), Math.Max(1, (int)MathF.Ceiling(sigma * 3f)),
            (v, pool) => FilterOps.GaussianBlur(v, sigma, pool),
            (width, _, rows, format) => FilterOps.SeparablePlanWorkerScratchBytes(width, rows,
                Math.Max(1, (int)MathF.Ceiling(sigma * 3f)), format),
            into: (source, destination, destinationY, rows, offset) =>
                FilterOps.SeparableInto(source, kernel.Value, destination, destinationY, rows, offset),
            pass: PassModel.SeparableRows, semantics: PixelSemantics.EncodedPremultiplied, separableKernel: kernel);
    }

    /// <summary>Box blur of the given radius; support is the radius.</summary>
    public static ImageOp BoxBlur(int radius)
    {
        var kernel = new Lazy<float[]>(() => FilterOps.BoxKernel(radius));
        return Neighborhood(nameof(FilterOps.BoxBlur), radius, (v, pool) => FilterOps.BoxBlur(v, radius, pool),
            (width, _, rows, format) => FilterOps.SeparablePlanWorkerScratchBytes(width, rows, radius, format),
            into: (source, destination, destinationY, rows, offset) =>
                FilterOps.SeparableInto(source, kernel.Value, destination, destinationY, rows, offset),
            pass: PassModel.SeparableRows, semantics: radius == 0 ? PixelSemantics.EncodedFloat
                : PixelSemantics.EncodedPremultiplied, separableKernel: kernel);
    }

    /// <summary>
    /// Unsharp mask. It blurs internally, so its support follows the Gaussian (<c>ceil(3σ)</c>), not the single
    /// row a 3x3 kernel would need — the mistake this type exists to prevent.
    /// </summary>
    /// <remarks>
    /// The combine table is created here, outside the kernel delegate, so the band executor shares one table across
    /// every band of this step. Building it inside would allocate 64 KiB per band: on a 17-band 1080p sharpen that
    /// measured 1554 KiB allocated per call against 66 KiB for a single band.
    /// <para>
    /// The band floor is 64 rows because this step runs a whole Gaussian blur per band, and that blur's setup is
    /// constant. Cutting finer stops helping: measured at 640x360, 64-row bands took 1.35 ms against 1.88 ms at 16
    /// rows; at 1280x720, 64 rows took 3.95 ms against 9.46 ms at 16; at 4K, 64 rows took 41.97 ms against 45.94.
    /// 128 rows is faster still on the two largest (3.85 / 34.89) but leaves 1080p with 9 bands on a 16-core machine,
    /// so 64 is the height that wins everywhere without costing parallelism.
    /// </para>
    /// </remarks>
    public static ImageOp Sharpen(float amount = 0.5f, float sigma = 1f)
    {
        var table = TwoInputLut.SharpenTable(amount);
        var kernel = new Lazy<float[]>(() => FilterOps.GaussianKernel(sigma));
        var radius = Math.Max(1, (int)MathF.Ceiling(sigma * 3f));
        IntoKernel into = (source, destination, destinationY, rows, offset) =>
            FilterOps.SharpenInto(source, destination, destinationY, rows, offset, amount, table, kernel.Value);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            FilterOps.SharpenInto(source, destination, destinationY, rows, offset, amount, table, kernel.Value,
                firstOutput, outputColumns, destinationX);
        return Neighborhood(nameof(FilterOps.Sharpen), radius,
            (v, pool) => FilterOps.SharpenWithTable(v, amount, sigma, table, pool),
            (width, height, rows, format) =>
                FilterOps.SharpenPlanWorkerScratchBytes(width, height, rows, radius, format),
            pass: PassModel.SeparableRows, scratchIncludesResult: true, minBandRows: 64,
            work: new OperatorWork(WorkKind.Separable, 4.0 * radius + 3),
            rowInto: into,
            intoColumns: intoColumns,
            wholeImageScratch: (_, _, format) => FilterOps.SharpenPlanSharedScratchBytes(format),
            prepare: (width, height, format) =>
            {
                if (format == WorkingFormat.Rgba8 && (long)width * height >= TwoInputLut.PixelFloor)
                    _ = table.Value;
            });
    }

    /// <summary>3x3 emboss; one row and one column.</summary>
    public static ImageOp Emboss(float strength = 1f) =>
        Neighborhood(nameof(FilterOps.Emboss), 1, (v, pool) => FilterOps.Emboss(v, strength, pool),
            (width, _, _, _) => FilterOps.Convolve3x3PlanScratchBytes(width),
            into: (window, destination, destinationY, rows, offset) =>
                FilterOps.EmbossInto(window, destination, destinationY, rows, offset, strength),
            intoColumns: (window, destination, destinationY, rows, offset, firstOutput, outputColumns, destinationX) =>
                FilterOps.EmbossInto(window, destination, destinationY, rows, offset, strength, firstOutput,
                    outputColumns, destinationX));

    /// <summary>3x3 Sobel magnitude; one row and one column.</summary>
    public static ImageOp Sobel() => Neighborhood(nameof(FilterOps.Sobel), 1, (v, pool) => FilterOps.Sobel(v, pool: pool),
        (width, _, _, _) => FilterOps.GradientPlanScratchBytes(width),
        into: (window, destination, destinationY, rows, offset) =>
            FilterOps.SobelInto(window, destination, destinationY, rows, offset),
        intoColumns: (window, destination, destinationY, rows, offset, firstOutput, outputColumns, destinationX) =>
            FilterOps.SobelInto(window, destination, destinationY, rows, offset, bt709: false, firstOutput,
                outputColumns, destinationX));

    /// <summary>3x3 median; one row and one column of context. Alpha is filtered like the colour channels.</summary>
    public static ImageOp Median3x3() => Neighborhood(nameof(FilterOps.Median3x3), 1, (v, pool) => FilterOps.Median3x3(v, pool),
        (width, _, _, format) => FilterOps.Median3x3PlanScratchBytes(width, format),
        into: (window, destination, destinationY, rows, offset) =>
            FilterOps.Median3x3Into(window, destination, destinationY, rows, offset),
        intoColumns: (window, destination, destinationY, rows, offset, firstOutput, outputColumns, destinationX) =>
            FilterOps.Median3x3Into(window, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX),
        semantics: PixelSemantics.EncodedFloatAlphaComputed);

    /// <summary>
    /// Median with radius <paramref name="radius"/>; the support is the window, so the halo is the radius.
    /// </summary>
    /// <remarks>
    /// Band-safe for the same reason <see cref="Median3x3"/> is: every read is clamped to the view it was handed, and
    /// the executor widens that view by the halo, so an interior pixel sees its real neighbours and a pixel on the
    /// image edge sees the edge. The 8-bit path's histogram is per call, not shared between bands.
    /// </remarks>
    /// <param name="radius">Window radius; 1 is 3×3, up to 8.</param>
    public static ImageOp Median(int radius) =>
        Neighborhood(nameof(FilterOps.Median), radius, (v, pool) => FilterOps.Median(v, radius, pool),
            (width, _, _, format) => FilterOps.MedianPlanScratchBytes(width, format, radius),
            semantics: PixelSemantics.EncodedFloatAlphaComputed);

    /// <summary>
    /// Convolution with an arbitrary odd kernel and any border mode.
    /// </summary>
    /// <remarks>
    /// The kernel is copied, because the step outlives the call that built it. Band-safe through
    /// <see cref="BandContext"/>: the operator maps taps in image coordinates, so Mirror and Wrap reflect about the
    /// image edge rather than the band edge.
    /// </remarks>
    /// <param name="kernel">Weights, row-major, <c>(2r+1)²</c> of them.</param>
    /// <param name="radius">Kernel radius; the side is <c>2×radius+1</c>.</param>
    /// <param name="border">How to read outside the image.</param>
    /// <param name="bias">Added after the sum, in sample units.</param>
    /// <param name="constantValue">Value used by <see cref="BorderMode.Constant"/>.</param>
    /// <exception cref="ArgumentException">The kernel length is not <c>(2r+1)²</c>.</exception>
    public static ImageOp Convolve(ReadOnlySpan<float> kernel, int radius,
        BorderMode border = BorderMode.Clamp, float bias = 0f, float constantValue = 0f)
    {
        var side = (radius * 2) + 1;
        if (kernel.Length != side * side)
            throw new ArgumentException($"A {side}×{side} kernel needs {side * side} weights.", nameof(kernel));

        var weights = kernel.ToArray();
        var active = weights.Count(static weight => weight != 0f);
        return Create("convolve", OpCategory.Neighborhood, WholeSourceFootprint.Instance,
            // One float RGBA copy of the window, which is a band plus the halo on both sides.
            WorkspaceModel.Of((width, _, rows, format) =>
                FilterOps.ConvolveBandedPlanScratchBytes(width, rows, weights.Length)
                    + ((long)width * rows * format.BytesPerPixel())),
            new KernelImplementations(PlanSteps.Neighborhood(
                (window, context, full) =>
                    FilterOps.ConvolveBanded(window, context, full, weights, radius, border, bias, constantValue),
                radius, radius)),
            // Mirror and Wrap map taps in image coordinates; the kernel is handed the full source for that. A
            // streaming executor has only a band, so it must refuse this step rather than seam at the band edge.
            // The band window is still widened by the radius: the taps it reads locally need their neighbours.
            requirements: ExecutionRequirements.RowBands,
            haloX: radius,
            haloY: radius,
            semantics: PixelSemantics.EncodedFloat with { Border = border },
            work: new OperatorWork(active == weights.Length ? WorkKind.Dense : WorkKind.Sparse, active));
    }

    /// <summary>A pre-built point chain table.</summary>
    public static ImageOp PointChain(PointChainTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            FilterOps.ApplyInto(source, destination, destinationY, rows, offset, table, firstOutput, outputColumns,
                destinationX);
        return Point(nameof(FilterOps.Apply), (v, pool) => FilterOps.Apply(v, table, pool), intoColumns, WorkspaceModel.None,
            WorkingFormatMask.Rgba8, PixelSemantics.EncodedInteger);
    }

    /// <summary>
    /// Several per-channel point transforms collapsed into one table and one pass (8-bit).
    /// </summary>
    /// <param name="transforms">The transforms, applied in order.</param>
    /// <exception cref="ArgumentException">No transforms were given.</exception>
    public static ImageOp PointChain(params PointOps.RowTransform[] transforms)
    {
        if (transforms.Length == 0)
            throw new ArgumentException("A chain needs at least one transform.", nameof(transforms));

        var chain = transforms.ToArray();
        var table = PointChainTable.Create(chain);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            FilterOps.ApplyInto(source, destination, destinationY, rows, offset, table, firstOutput, outputColumns,
                destinationX);
        return Point("point-chain", (v, pool) => FilterOps.Apply(v, table, pool), intoColumns,
            WorkspaceModel.Of((_, _, _, _) => 4L * 256, WorkspaceScope.WholeImage),
            WorkingFormatMask.Rgba8, PixelSemantics.EncodedInteger);
    }

    /// <summary>
    /// Erosion or dilation with a square window of odd side <c>2r+1</c>.
    /// </summary>
    /// <param name="radius">Window radius; 1 is 3×3.</param>
    /// <param name="kind">Erode or dilate.</param>
    public static ImageOp Morph(int radius, Abstractions.Morphology kind = Abstractions.Morphology.Erode)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        var combination = kind is Abstractions.Morphology.Open or Abstractions.Morphology.Close
            or Abstractions.Morphology.TopHat or Abstractions.Morphology.BlackHat;
        return combination
            ? Neighborhood(nameof(FilterOps.MorphCombine), radius, (v, pool) => FilterOps.MorphCombine(v, radius, kind, pool),
                (width, _, rows, format) =>
                    FilterOps.MorphPlanWorkspaceBytes(width, rows, format, radius, kind),
                scratchIncludesResult: true)
            : Neighborhood(nameof(FilterOps.Morph), radius,
                (v, pool) => FilterOps.Morph(v, radius, kind == Abstractions.Morphology.Erode, pool),
                (width, _, rows, format) =>
                    FilterOps.MorphPlanWorkspaceBytes(width, rows, format, radius, kind),
                scratchIncludesResult: true);
    }

    /// <summary>
    /// Porter-Duff composition whose overlay is supplied to <see cref="ProcessingPlan.Add(ImageOp, PixelView)"/>
    /// instead of captured here. Its second port reports the whole overlay as its read region: the exact size is not
    /// known until the plan records the view, and over-reading the port is the safe direction.
    /// </summary>
    public static ImageOp Composite(int x, int y, PorterDuff mode = PorterDuff.SourceOver) =>
        Create(nameof(AlphaOps.Composite), OpCategory.Composite, WholeSourceFootprint.Instance,
            WorkspaceModel.Of((width, _, _, _) => 2L * width * 4 * sizeof(float), WorkspaceScope.WholeImage),
            new KernelImplementations(
                (_, _, _, _) => throw new InvalidOperationException(
                    $"'{nameof(AlphaOps.Composite)}' needs its overlay injected; add it with " +
                    "ProcessingPlan.Add(operator, second)."),
                secondKernel: PlanSteps.CompositeInto(x, y, mode)),
            WorkingFormatMask.All, ExecutionRequirements.WholeImage,
            semantics: PixelSemantics.EncodedFloatAlphaComputed,
            input: new InputPort("source", PortRole.Source, WorkingFormatMask.All, Required: true),
            input2: new InputPort("overlay", PortRole.Overlay, WorkingFormatMask.All, Required: true,
                WholeSourceFootprint.Instance),
            injectedRect: view => new ImageRect(x, y, view.Width, view.Height));

    /// <summary>W3C blend whose overlay is supplied at <c>Add</c> time; same port rule as the injected composite.</summary>
    public static ImageOp Blend(int x, int y, BlendMode mode) =>
        Create(nameof(Processing.Blend), OpCategory.Composite, WholeSourceFootprint.Instance,
            WorkspaceModel.Of((width, _, _, _) => 2L * width * 4 * sizeof(float), WorkspaceScope.WholeImage),
            new KernelImplementations(
                (_, _, _, _) => throw new InvalidOperationException(
                    $"'{nameof(Processing.Blend)}' needs its overlay injected; add it with " +
                    "ProcessingPlan.Add(operator, second)."),
                secondKernel: PlanSteps.BlendInto(x, y, mode)),
            WorkingFormatMask.All, ExecutionRequirements.WholeImage,
            semantics: PixelSemantics.EncodedFloatAlphaComputed,
            input: new InputPort("source", PortRole.Source, WorkingFormatMask.All, Required: true),
            input2: new InputPort("overlay", PortRole.Overlay, WorkingFormatMask.All, Required: true,
                WholeSourceFootprint.Instance),
            injectedRect: view => new ImageRect(x, y, view.Width, view.Height));

    /// <summary>
    /// Richardson-Lucy deconvolution of a Gaussian blur. The band halo is <c>2 × ceil(3σ) × iterations</c>: each
    /// iteration convolves forward and back, then the next widens the dependency by the same amount.
    /// </summary>
    public static ImageOp RichardsonLucy(float sigma, int iterations = 10) =>
        Neighborhood(nameof(RichardsonLucyOps.RichardsonLucy),
            RichardsonLucyOps.RequiredHalo(sigma, iterations),
            (v, pool) => RichardsonLucyOps.RichardsonLucy(v, sigma, iterations, pool),
            (width, _, rows, format) => RichardsonLucyOps.ScratchBytes(width, rows, format),
            pass: PassModel.MultiPass, work: OperatorWork.Deconvolution(iterations,
                2.0 * (2.0 * RichardsonLucyOps.RadiusOf(sigma) + 1)));

    /// <summary>Richardson-Lucy for a motion trail; the halo follows the trail radius per iteration.</summary>
    public static ImageOp RichardsonLucyMotion(int length, float angleDegrees, int iterations = 10) =>
        Neighborhood(nameof(RichardsonLucyOps.RichardsonLucyMotion),
            RichardsonLucyOps.RequiredHaloMotion(length, iterations),
            (v, pool) => RichardsonLucyOps.RichardsonLucyMotion(v, length, angleDegrees, iterations, pool),
            (width, _, rows, format) => RichardsonLucyOps.ScratchBytes(width, rows, format),
            pass: PassModel.MultiPass, work: OperatorWork.Deconvolution(iterations, length, upperBound: true));

    /// <summary>Draws an injected image at <paramref name="destination"/>; the overlay arrives through
    /// <see cref="ProcessingPlan.Add(ImageOp, PixelView)"/>.</summary>
    public static ImageOp DrawImage(ImageRect destination, float opacity = 1f) =>
        Create("draw-image", OpCategory.Composite, WholeSourceFootprint.Instance,
            WorkspaceModel.Of(
                (_, _, _, format) => (long)destination.Width * destination.Height * format.BytesPerPixel()
                    * (opacity < 1f ? 2 : 1),
                WorkspaceScope.WholeImage),
            new KernelImplementations(
                (_, _, _, _) => throw new InvalidOperationException(
                    "'draw-image' needs its overlay injected; add it with ProcessingPlan.Add(operator, second)."),
                secondKernel: PlanSteps.DrawImageInto(destination, opacity)),
            WorkingFormatMask.All, ExecutionRequirements.WholeImage,
            semantics: PixelSemantics.EncodedFloatAlphaComputed,
            input: new InputPort("source", PortRole.Source, WorkingFormatMask.All, Required: true),
            input2: new InputPort("overlay", PortRole.Overlay, WorkingFormatMask.All, Required: true,
                WholeSourceFootprint.Instance),
            injectedRect: view => new ImageRect(0, 0, view.Width, view.Height));

    /// <summary>
    /// Applies an injected gain map and returns linear light in <see cref="WorkingFormat.Rgba32F"/>. The gain map
    /// travels through <see cref="ProcessingPlan.Add(ImageOp, PixelView)"/> like every other second input; the step
    /// is a format boundary, so only the compiled executor runs it.
    /// </summary>
    public static ImageOp ApplyGainMap(float headroom = 4f, float weight = 1f) =>
        Create("apply-gain-map", OpCategory.Composite, WholeSourceFootprint.Instance,
            WorkspaceModel.Of((width, _, _, _) => 32L * width, WorkspaceScope.WholeImage),
            new KernelImplementations(
                (_, _, _, _) => throw new NotSupportedException(
                    "'apply-gain-map' changes the working format; run it through a compiled recipe."),
                wholeImageSecond: (v, gain) => HdrOps.ApplyGainMap(v, gain, headroom, weight)),
            WorkingFormatMask.All, ExecutionRequirements.WholeImage, PassModel.Single,
            PixelSemantics.EncodedFloat with { Domain = PixelDomain.Unbounded },
            input: new InputPort("source", PortRole.Source, WorkingFormatMask.All, Required: true),
            input2: new InputPort("gain-map", PortRole.Overlay, WorkingFormatMask.All, Required: true,
                WholeSourceFootprint.Instance),
            outputFormat: WorkingFormat.Rgba32F,
            injectedRect: view => new ImageRect(0, 0, view.Width, view.Height));

    /// <summary>Thresholded bloom. The highlights and blurred copy are full frames, so the step runs as a
    /// whole-image operation; its returned output buffer becomes the executor's destination.</summary>
    public static ImageOp Glow(float threshold = 0.7f, float sigma = 8f, float amount = 0.6f) =>
        Global(nameof(FilterOps.Glow), (v, pool) => FilterOps.Glow(v, threshold, sigma, amount, pool),
            (width, height, _, format) =>
                FilterOps.GlowPlanWorkerScratchBytes(width, height, format, sigma),
            wholeImageScratch: (width, height, _, format) =>
                FilterOps.GlowPlanWholeImageScratchBytes(width, height, format));

    /// <summary>Warm or cool shift.</summary>
    /// <param name="amount">Positive warms, negative cools.</param>
    public static ImageOp Temperature(float amount) =>
        LutPoint(nameof(PointOps.Temperature), PointOps.TemperatureRow(amount),
            (v, pool) => PointOps.Temperature(v, amount, pool));

    /// <summary>Tone curve through the given points.</summary>
    /// <param name="points">Control points, at least two.</param>
    public static ImageOp Curves(ReadOnlySpan<CurvePoint> points)
    {
        var copy = points.ToArray();
        return LutPoint(nameof(PointOps.Curves), PointOps.CurvesRow(copy), (v, pool) => PointOps.Curves(v, copy, pool),
            wholeImage: (_, _, _) => 1024L * sizeof(float));
    }

    /// <summary>Saturation weighted towards the colours that are already saturated.</summary>
    /// <param name="amount">0 is greyscale, 1 is identity.</param>
    /// <param name="bt709">Use BT.709 luma instead of BT.601.</param>
    public static ImageOp Vibrance(float amount, bool bt709 = false) =>
        FloatPoint(nameof(PointOps.Vibrance), PointOps.VibranceRow(amount, bt709),
            (v, pool) => PointOps.Vibrance(v, amount, bt709, pool));

    /// <summary>Multiplies colour by alpha, leaving alpha itself unchanged.</summary>
    public static ImageOp Premultiply() =>
        FloatPoint(nameof(AlphaOps.Premultiply), AlphaOps.PremultiplyRow(), (v, pool) => AlphaOps.Premultiply(v, pool));

    /// <summary>Divides colour by alpha, leaving alpha itself unchanged.</summary>
    public static ImageOp Unpremultiply() =>
        FloatPoint(nameof(AlphaOps.Unpremultiply), AlphaOps.UnpremultiplyRow(), (v, pool) => AlphaOps.Unpremultiply(v, pool));

    /// <summary>A 4x4 (or 4x5) colour matrix, copied so the step outlives the call.</summary>
    public static ImageOp ColorMatrix(ReadOnlySpan<float> matrix)
    {
        var copy = matrix.ToArray();
        PointOps.ValidateMatrix(copy);
        return MatrixPoint(nameof(PointOps.ColorMatrix), (v, pool) => PointOps.ColorMatrix(v, copy, pool), () => copy);
    }

    /// <summary>Rotates hue by <paramref name="degrees"/>, preserving alpha.</summary>
    public static ImageOp HueRotate(float degrees)
    {
        var coefficients = PointOps.HueRotateCoefficients(degrees);
        return MatrixPoint(nameof(PointOps.HueRotate), (v, pool) => PointOps.HueRotate(v, degrees, pool), () => coefficients);
    }

    /// <summary>Thresholds alpha at <paramref name="threshold"/>, leaving colour unchanged.</summary>
    public static ImageOp AlphaThreshold(float threshold = 0.5f) =>
        LutPoint(nameof(PointOps.AlphaThreshold), PointOps.AlphaThresholdRow(threshold),
            (v, pool) => PointOps.AlphaThreshold(v, threshold, pool),
            semantics: PixelSemantics.EncodedFloat with { Alpha = AlphaPolicy.Recomputes });

    /// <summary>Tints towards <paramref name="tint"/> by <paramref name="amount"/>.</summary>
    public static ImageOp Tint(RgbaColor tint, float amount = 0.5f) =>
        LutPoint(nameof(PointOps.Tint), PointOps.TintRow(tint, amount), (v, pool) => PointOps.Tint(v, tint, amount, pool));

    /// <summary>Per-tonal-range colour shifts.</summary>
    public static ImageOp ColorBalance(ColorBalanceShifts shadows, ColorBalanceShifts midtones,
        ColorBalanceShifts highlights, bool bt709 = false) =>
        FloatPoint(nameof(PointOps.ColorBalance),
            PointOps.ColorBalanceRow(shadows, midtones, highlights, bt709),
            (v, pool) => PointOps.ColorBalance(v, shadows, midtones, highlights, bt709, pool));

    /// <summary>Swaps colour channels by index.</summary>
    public static ImageOp ChannelSwap(int redSource, int greenSource, int blueSource) =>
        FloatPoint(nameof(PointOps.ChannelSwap),
            PointOps.ChannelSwapRow(redSource, greenSource, blueSource),
            (v, pool) => PointOps.ChannelSwap(v, redSource, greenSource, blueSource, pool));

    /// <summary>Replaces pixels near <paramref name="background"/> with <paramref name="replacement"/>.</summary>
    public static ImageOp ReplaceBackground(RgbaColor background, RgbaColor replacement, float tolerance = 0.1f,
        float feather = 0.05f) =>
        FloatPoint(nameof(BackgroundOps.ReplaceBackground),
            BackgroundOps.ReplaceBackgroundRow(background, replacement, tolerance, feather),
            (v, pool) => BackgroundOps.ReplaceBackground(v, background, replacement, tolerance, feather, pool));

    /// <summary>Luma threshold to black and white.</summary>
    public static ImageOp BlackWhite(float threshold = 0.5f, bool bt709 = false) =>
        FloatPoint(nameof(PointOps.BlackWhite), PointOps.BlackWhiteRow(threshold, bt709),
            (v, pool) => PointOps.BlackWhite(v, threshold, bt709, pool));

    /// <summary>Clamps every channel to <c>[low, high]</c>.</summary>
    public static ImageOp Clamp(float low, float high) =>
        LutPoint(nameof(PointOps.Clamp), PointOps.ClampRow(low, high), (v, pool) => PointOps.Clamp(v, low, high, pool));

    /// <summary>Scales alpha by <paramref name="opacity"/>.</summary>
    public static ImageOp Opacity(float opacity) =>
        LutPoint(nameof(PointOps.Opacity), PointOps.OpacityRow(opacity), (v, pool) => PointOps.Opacity(v, opacity, pool));

    /// <summary>Multiplies lightness by <paramref name="factor"/>.</summary>
    public static ImageOp Lightness(float factor) =>
        LutPoint(nameof(PointOps.Lightness), PointOps.LightnessRow(factor), (v, pool) => PointOps.Lightness(v, factor, pool));

    /// <summary>Luma threshold at <paramref name="threshold"/>.</summary>
    public static ImageOp Threshold(float threshold, bool bt709 = false) =>
        FloatPoint(nameof(PointOps.Threshold), PointOps.ThresholdRow(threshold, bt709),
            (v, pool) => PointOps.Threshold(v, threshold, bt709, pool));

    /// <summary>Encoded samples to linear light under <paramref name="curve"/>.</summary>
    public static ImageOp Linearize(TransferCurve curve = TransferCurve.Srgb) =>
        TransferPoint(nameof(TransferOps.Linearize), curve, toLinear: true,
            semantics: PixelSemantics.EncodedFloat with { Domain = PixelDomain.Linear });

    /// <summary>Linear light back to encoded samples under <paramref name="curve"/>.</summary>
    public static ImageOp Delinearize(TransferCurve curve = TransferCurve.Srgb) =>
        TransferPoint(nameof(TransferOps.Delinearize), curve, toLinear: false);

    /// <summary>Simulates (or corrects) a colour-vision deficiency.</summary>
    public static ImageOp ColorBlindness(ColorVisionDeficiency kind = ColorVisionDeficiency.Protanopia,
        float severity = 1f, bool correct = false) =>
        FloatPoint(nameof(ColorBlindnessOps.ColorBlindness),
            ColorBlindnessOps.ColorBlindnessRow(kind, severity, correct),
            (v, pool) => ColorBlindnessOps.ColorBlindness(v, kind, severity, correct, pool),
            wholeImage: (_, _, _) => 9L * sizeof(float));

    /// <summary>Maps every pixel to the nearest colour in <paramref name="palette"/>.</summary>
    public static ImageOp MapToPalette(ColorPalette palette)
    {
        ArgumentNullException.ThrowIfNull(palette);
        var lookup = PaletteQuantizer.BuildLookup(palette);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            PaletteQuantizer.ApplyInto(source, destination, destinationY, rows, offset, palette, lookup, firstOutput,
                outputColumns, destinationX);
        var workspace = WorkspaceModel.OfMixed(
            (width, _, _, format) => format == WorkingFormat.Rgba8 ? 0L : (long)width * 4 * sizeof(float),
            (_, _, _, _) => 32768L);
        return Point("map-to-palette", (v, pool) => PaletteQuantizer.Apply(v, palette, pool), intoColumns, workspace);
    }

    private static ImageOp TransferPoint(string name, TransferCurve curve, bool toLinear,
        PixelSemantics? semantics = null)
    {
        var table = TransferOps.CreateTable(curve, toLinear);
        IntoColumnsKernel intoColumns = (source, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX) =>
            TransferOps.ApplyInto(source, destination, destinationY, rows, offset, table, firstOutput, outputColumns,
                destinationX);
        var workspace = WorkspaceModel.OfMixed(
            (width, _, _, _) => table is null ? 0L : (long)width * 4 * sizeof(float),
            (_, _, _, _) => table is null ? 0L : (long)table.Length * sizeof(float));
        Func<PixelView, IPixelPool?, WorkingBuffer> op = toLinear
            ? (v, pool) => TransferOps.Linearize(v, curve, pool)
            : (v, pool) => TransferOps.Delinearize(v, curve, pool);
        return Point(name, op, intoColumns, workspace, semantics: semantics);
    }

    /// <summary>Maps to the 216-colour web-safe palette.</summary>
    public static ImageOp QuantizeWebSafe() => MapToPalette(PaletteQuantizer.WebSafe);

    /// <summary>Prewitt gradient magnitude; one row and one column.</summary>
    public static ImageOp Prewitt(bool bt709 = false) =>
        Neighborhood(nameof(FilterOps.Prewitt), 1, (v, pool) => FilterOps.Prewitt(v, bt709, pool),
            (width, _, _, _) => FilterOps.GradientPlanScratchBytes(width));

    /// <summary>Scharr gradient magnitude; one row and one column.</summary>
    public static ImageOp Scharr(bool bt709 = false) =>
        Neighborhood(nameof(FilterOps.Scharr), 1, (v, pool) => FilterOps.Scharr(v, bt709, pool),
            (width, _, _, _) => FilterOps.GradientPlanScratchBytes(width));

    /// <summary>Laplacian; one row and one column.</summary>
    public static ImageOp Laplacian(bool bt709 = false) =>
        Neighborhood(nameof(FilterOps.Laplacian), 1, (v, pool) => FilterOps.Laplacian(v, bt709, pool),
            (width, _, _, _) => FilterOps.LaplacianPlanScratchBytes(width));

    /// <summary>A 3x3 convolution; one row and one column.</summary>
    public static ImageOp Convolve3x3(ReadOnlySpan<float> kernel, float bias = 0f)
    {
        if (kernel.Length != 9)
            throw new ArgumentException("A 3x3 kernel needs 9 weights.", nameof(kernel));
        var weights = kernel.ToArray();
        return Neighborhood(nameof(FilterOps.Convolve3x3), 1, (v, pool) => FilterOps.Convolve3x3(v, weights, bias, pool),
            (width, _, _, _) => FilterOps.Convolve3x3PlanScratchBytes(width), work: new OperatorWork(WorkKind.Dense, 9));
    }

    /// <summary>
    /// Squared Euclidean distance transform of the alpha channel, in Rgba32F. The output format differs from the
    /// input, so this step can only run in a compiled recipe, never in a same-format <c>ProcessingPlan</c>.
    /// </summary>
    public static ImageOp DistanceTransform(float threshold = 0.5f) =>
        FormatStep("distance-transform", (v, pool) => DistanceTransformOps.SquaredEuclidean(v, threshold, pool),
            (width, height, _, _) =>
                (4L * width * height) + (256L * height) + (16L * Math.Max(width, height)) + (32L * width),
            WholeSourceFootprint.Instance, WorkingFormat.Rgba32F, PassModel.GatherThenApply,
            PixelSemantics.EncodedFloat with { Domain = PixelDomain.Unbounded },
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>
    /// Converts to a colour model (XYZ, Lab, YCbCr, ...) in Rgba32F. The output format differs from the input, so
    /// this step is a recipe-level format boundary.
    /// </summary>
    public static ImageOp ConvertColorSpace(ColorSpace target, YCbCrStandard ycbcr = YCbCrStandard.Bt709,
        bool limitedRange = false, WhitePoint white = WhitePoint.D65,
        ChromaticAdaptation adaptation = ChromaticAdaptation.Bradford) =>
        FormatStep("convert-color-space",
            (v, pool) => ColorConversionOps.Convert(v, target, ycbcr, limitedRange, white, adaptation, pool),
            (width, _, _, _) => 16L * width, IdentityFootprint.Instance, WorkingFormat.Rgba32F, PassModel.Single,
            PixelSemantics.EncodedFloat with { Domain = PixelDomain.Unbounded },
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>
    /// ICC profile conversion. The profiles are parsed once for the whole image, so this is a Global step; its
    /// scratch is the parser's tables, declared conservatively as eight mebibytes plus a float row.
    /// </summary>
    public static ImageOp IccTransform(ReadOnlySpan<byte> sourceProfile, ReadOnlySpan<byte> destinationProfile = default)
    {
        var from = sourceProfile.IsEmpty ? null : IccProfile.Parse(sourceProfile);
        var to = destinationProfile.IsEmpty ? null : IccProfile.Parse(destinationProfile);
        return Global("icc-transform", (v, pool) => IccTransformOps.TransformPrepared(v, from, to, pool),
            (width, _, _, _) => 16L * width,
            footprint: IdentityFootprint.Instance,
            wholeImageScratch: (_, _, _, _) => 8L << 20);
    }

    /// <summary>
    /// Chroma subsampling (4:2:2 / 4:2:0). The operator bands internally and needs rows from the next chroma cell,
    /// so the plan step runs it whole rather than feeding it a band whose edges would clamp.
    /// </summary>
    public static ImageOp ChromaResample(ChromaSubsampling mode, YCbCrStandard ycbcr = YCbCrStandard.Bt601,
        bool limitedRange = false, int bandRows = 128)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bandRows);
        return Global("chroma-resample",
            (v, pool) => ColorConversionOps.ChromaResample(v, mode, ycbcr, limitedRange, bandRows, pool),
            (width, _, _, _) =>
            {
                var chromaWidth = (width + 1) / 2;
                var capacity = ((bandRows / 2) + 2) * chromaWidth;
                return (2L * capacity * sizeof(float)) + (2L * chromaWidth * sizeof(double))
                    + (chromaWidth * sizeof(int)) + (16L * width);
            }, scratchScope: WorkspaceScope.WholeImage);
    }

    /// <summary>HDR tone mapping. Auto-exposure needs the whole image's geometric mean first.</summary>
    public static ImageOp ToneMap(ToneMapCurve curve = ToneMapCurve.Aces, float exposure = 0f,
        float whitePoint = 1f, bool autoExposure = false, float targetLuminance = 0.18f) =>
        Global(nameof(HdrOps.ToneMap),
            (v, pool) => HdrOps.ToneMap(v, curve, exposure, whitePoint, autoExposure, targetLuminance, pool),
            (width, _, _, _) => (long)width * 16,
            pass: autoExposure ? PassModel.GatherThenApply : PassModel.Single,
            state: autoExposure ? StateScope.PerImage : StateScope.None,
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>Error-diffusion or ordered dithering to <paramref name="bits"/> per channel; order matters.</summary>
    public static ImageOp Dither(int bits, DitherKernel kernel = DitherKernel.FloydSteinberg) =>
        Global(nameof(DitherOps.Dither), (v, pool) => DitherOps.Dither(v, bits, kernel, pool),
            (width, _, _, _) => 64L * width,
            state: StateScope.PerCall,
            order: ExecutionOrder.SourceOrder,
            scratchScope: WorkspaceScope.PerCall);

    /// <summary>Builds a palette from the whole image and maps every pixel to it.</summary>
    public static ImageOp Quantize(int maxColors, Quantizer quantizer = Quantizer.MedianCut) =>
        Global("quantize",
            (v, pool) => PaletteQuantizer.Apply(v, PaletteQuantizer.BuildWith(v, maxColors, quantizer), pool),
            (width, _, _, _) => (2L << 20) + (32L * width),
            pass: PassModel.GatherThenApply,
            state: StateScope.PerImage,
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>Builds a palette from the whole image, then dithers to it.</summary>
    public static ImageOp ReduceColors(int maxColors, Quantizer quantizer = Quantizer.MedianCut,
        DitherKernel kernel = DitherKernel.FloydSteinberg, float maxError = 16f / 255f) =>
        Global("reduce-colors",
            (v, pool) => PaletteQuantizer.Dither(v, PaletteQuantizer.BuildWith(v, maxColors, quantizer), kernel, maxError, pool),
            (width, _, _, _) => (2L << 20) + (80L * width),
            pass: PassModel.GatherThenApply,
            state: StateScope.PerImage,
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>Dithers to a caller-supplied palette; order matters.</summary>
    public static ImageOp DitherToPalette(ColorPalette palette,
        DitherKernel kernel = DitherKernel.FloydSteinberg, float maxError = 16f / 255f)
    {
        ArgumentNullException.ThrowIfNull(palette);
        return Global("dither-to-palette", (v, pool) => PaletteQuantizer.Dither(v, palette, kernel, maxError, pool),
            (width, _, _, _) => 32768L + (64L * width),
            state: StateScope.PerCall,
            order: ExecutionOrder.SourceOrder,
            scratchScope: WorkspaceScope.PerCall);
    }

    /// <summary>
    /// Seeded grain. Global: the generator advances once per pixel across the whole image, so a band would replay
    /// the same sequence and the grain would turn into stripes.
    /// </summary>
    /// <param name="amount">Amplitude in normalised units.</param>
    /// <param name="kind">Uniform or Gaussian.</param>
    /// <param name="seed">Sequence seed; the same seed always yields the same image.</param>
    public static ImageOp Noise(float amount = 0.05f, NoiseKind kind = NoiseKind.Gaussian, uint seed = 1) =>
        Global("noise", (v, pool) => NoiseOps.Noise(v, amount, kind, seed, pool), (_, _, _, _) => 0L,
            footprint: IdentityFootprint.Instance,
            state: StateScope.PerCall,
            order: ExecutionOrder.SourceOrder,
            determinism: Determinism.SeededSequence);

    /// <summary>Unsharp mask built from a negative Gaussian.</summary>
    /// <param name="amount">Strength.</param>
    /// <param name="sigma">Gaussian sigma; the halo follows it.</param>
    public static ImageOp GaussianSharpen(float amount = 0.5f, float sigma = 1f) =>
        Neighborhood(nameof(FilterOps.GaussianSharpen), (int)Math.Ceiling(3 * sigma),
            (v, pool) => FilterOps.GaussianSharpen(v, amount, sigma, pool),
            (width, _, rows, _) =>
                FilterOps.GaussianSharpenPlanScratchBytes(width, rows, (int)Math.Ceiling(3 * sigma)),
            pass: PassModel.SeparableRows);

    /// <summary>3x3 erosion; one row and one column.</summary>
    public static ImageOp Erode3x3() => Neighborhood(nameof(FilterOps.Erode3x3), 1, (v, pool) => FilterOps.Erode3x3(v, pool),
        (width, _, _, _) => FilterOps.Morph3x3PlanScratchBytes(width),
        into: (window, destination, destinationY, rows, offset) =>
            FilterOps.Erode3x3Into(window, destination, destinationY, rows, offset),
        intoColumns: (window, destination, destinationY, rows, offset, firstOutput, outputColumns, destinationX) =>
            FilterOps.Erode3x3Into(window, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX));

    /// <summary>3x3 dilation; one row and one column.</summary>
    public static ImageOp Dilate3x3() => Neighborhood(nameof(FilterOps.Dilate3x3), 1, (v, pool) => FilterOps.Dilate3x3(v, pool),
        (width, _, _, _) => FilterOps.Morph3x3PlanScratchBytes(width),
        into: (window, destination, destinationY, rows, offset) =>
            FilterOps.Dilate3x3Into(window, destination, destinationY, rows, offset),
        intoColumns: (window, destination, destinationY, rows, offset, firstOutput, outputColumns, destinationX) =>
            FilterOps.Dilate3x3Into(window, destination, destinationY, rows, offset, firstOutput, outputColumns,
                destinationX));

    /// <summary>Erosion then dilation, so two rows and two columns.</summary>
    public static ImageOp Open3x3() => Neighborhood(nameof(FilterOps.Open3x3), 2, (v, pool) => FilterOps.Open3x3(v, pool),
        (width, _, rows, format) =>
            FilterOps.MorphPlanWorkspaceBytes(width, rows, format, 1, Morphology.Open),
        scratchIncludesResult: true);

    /// <summary>Dilation then erosion, so two rows and two columns.</summary>
    public static ImageOp Close3x3() => Neighborhood(nameof(FilterOps.Close3x3), 2, (v, pool) => FilterOps.Close3x3(v, pool),
        (width, _, rows, format) =>
            FilterOps.MorphPlanWorkspaceBytes(width, rows, format, 1, Morphology.Close),
        scratchIncludesResult: true);

    /// <summary>Edge-preserving bilateral filter; its window is the radius.</summary>
    public static ImageOp Bilateral(int radius, float sigmaRange = 0.1f) =>
        Bilateral(radius, 0f, sigmaRange);

    /// <summary>Bilateral with an explicit spatial sigma; the support is still the radius.</summary>
    public static ImageOp Bilateral(int radius, float sigmaSpace, float sigmaRange) =>
        Neighborhood(nameof(FilterOps.Bilateral), radius,
            (v, pool) => FilterOps.Bilateral(v, radius, sigmaSpace, sigmaRange, pool),
            (width, _, _, _) => FilterOps.BilateralPlanScratchBytes(width, radius));

    /// <summary>Directional blur; its taps span half the length either side.</summary>
    // The trail spans floor(length/2) rows on each side, and (length + 1) / 2 rounds that up by one at even
    // lengths. One row more than needed is the safe direction: it costs a row of arithmetic, where one row less
    // would be a wrong pixel at every band boundary.
    public static ImageOp MotionBlur(int length, float angleDegrees = 0f) =>
        Neighborhood(nameof(FilterOps.MotionBlur), Math.Max(1, (length + 1) / 2),
            (v, pool) => FilterOps.MotionBlur(v, length, angleDegrees, pool),
            (width, _, _, _) => FilterOps.AverageOffsetsPlanScratchBytes(width, length / 2, length),
            work: new OperatorWork(WorkKind.Sparse, Math.Max(1, length)));

    /// <summary>Disc-shaped bokeh; its offsets stay inside the radius.</summary>
    public static ImageOp BokehBlur(int radius)
    {
        var offsets = 0;
        for (var y = -radius; y <= radius; y++)
        for (var x = -radius; x <= radius; x++)
            if ((x * x) + (y * y) <= radius * radius)
                offsets++;

        return Neighborhood(nameof(FilterOps.BokehBlur), radius, (v, pool) => FilterOps.BokehBlur(v, radius, pool),
            (width, _, _, _) => FilterOps.AverageOffsetsPlanScratchBytes(width, radius, offsets));
    }

    /// <summary>
    /// Guided filter with the image as its own guide.
    /// </summary>
    /// <remarks>
    /// The halo is <c>2 × radius - 1</c>, not <c>radius</c>. The filter is two stages — mean and variance inside
    /// the window, then the output average inside the same window — and each stage reaches <c>radius</c> rows, so
    /// a band's output depends on input nearly <c>2 × radius</c> rows away. The plan declared <c>radius</c>, half
    /// of it, which is the same factor-of-two mistake the deconvolution halo had.
    /// </remarks>
    /// <para>
    /// The <c>- 1</c> is measured, not derived. Two symmetric windows of radius <c>r</c> compose to <c>2r</c> in
    /// principle, but on a 64x200 ramp with 9-row bands the smallest halo that reproduced the whole-image result
    /// was <c>2r - 1</c> at radius 2, 4 and 6; the outermost row of the composed window never changes the output.
    /// The declaration takes the measured value because a halo that is one row short is a wrong pixel, while one
    /// row too many only costs a row of arithmetic.
    /// </para>
    public static ImageOp GuidedFilter(int radius, float epsilon = 1e-4f, int bandRows = 128)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bandRows);
        return Neighborhood("guided", (radius * 2) - 1,
            (v, pool) => GuidedFilterOps.GuidedFilter(v, radius, epsilon, bandRows, pool),
            (width, _, rows, _) => GuidedFilterOps.GuidedFilterPlanScratchBytes(width, rows, radius, bandRows));
    }

    /// <summary>Guided filter whose guide is supplied at <c>Add</c> time. The port reports the whole guide until the
    /// view is known, which is the safe direction.</summary>
    public static ImageOp GuidedBy(int radius = 4, float epsilon = 1e-4f, int bandRows = 128)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(radius);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bandRows);
        return Create("guided-by", OpCategory.Composite, new HaloFootprint(radius, radius),
            WorkspaceModel.Of(
                (width, height, _, format) =>
                    GuidedFilterOps.CrossGuidedPlanWorkspaceBytes(width, height, format, radius, bandRows),
                WorkspaceScope.WholeImage),
            new KernelImplementations(
                (_, _, _, _) => throw new InvalidOperationException(
                    "'guided-by' needs its guide injected; add it with ProcessingPlan.Add(operator, second)."),
                secondKernel: PlanSteps.GuidedBy(radius, epsilon, bandRows)),
            WorkingFormatMask.All, ExecutionRequirements.WholeImage with { Threading = ThreadSafety.SingleThread },
            input: new InputPort("source", PortRole.Source, WorkingFormatMask.All, Required: true),
            input2: new InputPort("guide", PortRole.Guide, WorkingFormatMask.All, Required: true,
                WholeSourceFootprint.Instance),
            injectedRect: view => new ImageRect(0, 0, view.Width, view.Height));
    }

    /// <summary>
    /// Non-local means. Each output compares patches of radius <paramref name="patchRadius"/> inside a search
    /// window of <paramref name="searchRadius"/>, so it reads the sum of the two — not either one alone.
    /// </summary>
    public static ImageOp NonLocalMeans(int searchRadius, int patchRadius = 1, float h = 0.1f) =>
        Neighborhood(nameof(NonLocalMeansOps.NonLocalMeans), searchRadius + patchRadius,
            (v, pool) => NonLocalMeansOps.NonLocalMeans(v, searchRadius, patchRadius, h, pool: pool),
            // Per worker: the decoded ring (rows × one pixel per row) plus the output row of four floats.
            // Integer formats also use a rolling SSD path with one long[] and five double[] accumulators;
            // Rgba32F deliberately uses the exact per-tap path and does not allocate those six arrays.
            // ArrayPool may hand back longer arrays; the declaration describes requested lengths.
            (width, _, rows, format) =>
                ((long)rows * width * format.BytesPerPixel()) +
                ((long)width * (format == WorkingFormat.Rgba32F ? 16 : 8 + 40 + 16)));

    /// <summary>Oil paint; its histogram window is the radius.</summary>
    public static ImageOp OilPaint(int radius, int levels = 20) =>
        Neighborhood(nameof(OilPaintOps.OilPaint), radius, (v, pool) => OilPaintOps.OilPaint(v, radius, levels, pool),
            (width, _, _, _) => FilterOps.OilPaintPlanScratchBytes(width, radius, levels));

    /// <summary>
    /// Vignette. It darkens by distance from the image centre, so a band would see its own centre instead — the
    /// whole picture is the only correct context. It costs one intermediate image, like calling it directly.
    /// </summary>
    public static ImageOp Vignette(float radius = 0.75f, float strength = 1f) =>
        Global(nameof(FilterOps.Vignette), (v, pool) => FilterOps.Vignette(v, radius, strength, pool), (_, _, _, _) => 0L,
            footprint: IdentityFootprint.Instance);

    /// <summary>CLAHE: it builds per-tile histograms, so it reads the whole picture.</summary>
    public static ImageOp Clahe(int tilesX = 8, int tilesY = 8, float clipLimit = 3f) =>
        // One int histogram per tile per channel, plus the destination row.
        Global(nameof(ClaheOps.Clahe), (v, pool) => ClaheOps.Clahe(v, tilesX, tilesY, clipLimit, pool),
            (width, _, _, _) => 16L * width,
            pass: PassModel.GatherThenApply, state: StateScope.PerImage,
            wholeImageScratch: (_, _, _, _) =>
                2L * tilesX * tilesY * 3 * 256 * sizeof(float));

    /// <summary>Local Laplacian: a pyramid, so every band would need the whole image anyway.</summary>
    public static ImageOp LocalLaplacian(int levels = 5, int samples = 32, float alpha = 0.25f, float beta = 1f,
        float sigmaR = 0.15f) =>
        Global(nameof(LocalLaplacianOps.LocalLaplacian),
            (v, pool) => LocalLaplacianOps.LocalLaplacian(v, levels, samples, alpha, beta, sigmaR, pool),
            (width, height, _, format) =>
                LocalLaplacianOps.ScratchBytes(width, height, format, levels, samples),
            pass: PassModel.GatherThenApply, state: StateScope.PerImage, scratchIncludesResult: true,
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>Per-channel histogram stretch; whole-image statistics.</summary>
    public static ImageOp Normalize() =>
        Global(nameof(PointOps.Normalize), (v, pool) => PointOps.Normalize(v, pool),
            (width, _, _, _) => (long)width * 16,
            pass: PassModel.GatherThenApply, state: StateScope.PerImage,
            wholeImageScratch: (width, _, _, _) => (16L * width) + (6L * sizeof(float)));

    /// <summary>Adaptive threshold: a local mean, but its window is wider than any band worth carrying.</summary>
    public static ImageOp AdaptiveThreshold(int radius = 8, float offset = 0.05f) =>
        // A (2r+1)-row float window of the full width, plus the working row.
        Global(nameof(ThresholdOps.AdaptiveThreshold), (v, pool) => ThresholdOps.AdaptiveThreshold(v, radius, offset, pool),
            (width, _, _, _) =>
                ((long)((radius * 2) + 1) * width * sizeof(float))
                + (52L * width) + (2L * sizeof(double)),
            pass: PassModel.GatherThenApply, state: StateScope.PerImage,
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>
    /// Block-aligned mosaic. A block spans rows that a band boundary can cut anywhere, so no halo is correct —
    /// whole-image is the only category that reproduces the single-image result.
    /// </summary>
    public static ImageOp Pixelate(int blockSize) =>
        // Writes blocks straight into the destination; no plane of its own. The footprint is the block grid,
        // not a constant halo: the radius a band needs depends on where the band starts.
        Global(nameof(FilterOps.Pixelate), (v, pool) => FilterOps.Pixelate(v, blockSize, pool), (_, _, _, _) => 0L,
            footprint: new BlockAlignedFootprint(blockSize),
            semantics: PixelSemantics.EncodedFloatAlphaComputed);

    /// <summary>Dehaze: the dark channel and the atmospheric light both need the whole picture.</summary>
    public static ImageOp Dehaze(int patchRadius = 7, float omega = 0.95f, float tMin = 0.1f, int refineRadius = 20) =>
        Global(nameof(DehazeOps.Dehaze), (v, pool) => DehazeOps.Dehaze(v, patchRadius, omega, tMin, refineRadius, pool),
            // Counted from DehazeOps' rentals, not from the algorithm's description: dark + transmission, then —
            // when the transmission is refined — the luma guide, the guided filter's six planes and the box
            // mean's temporary, all alive at once. Ten planes, not three: the earlier declaration charged the
            // whole refinement as "one more plane" and under-reported the 1080p peak by 58 MiB.
            (width, height, rows, format) =>
            {
                var planes = refineRadius > 0 ? 10 : 2;
                var ringRows = Math.Min(rows, (2 * patchRadius) + 1);
                // The helper's complete footprint includes its returned frame; Global subtracts that output
                // once, because the executor adopts it rather than allocating a second destination.
                return (planes * (long)width * rows * sizeof(float))
                    + ((long)ringRows * width * sizeof(float))
                    + ((long)width * sizeof(float))
                    + (2L * width * 4 * sizeof(float))
                    + ((long)width * height * format.BytesPerPixel());
            },
            pass: PassModel.GatherThenApply, state: StateScope.PerImage, scratchIncludesResult: true,
            scratchScope: WorkspaceScope.WholeImage);

    /// <summary>Histogram equalisation needs the whole image to build its transfer curve.</summary>
    public static ImageOp Equalize() =>
        Global(nameof(HistogramOps.Equalize), (v, pool) => HistogramOps.Equalize(v, pool),
            // The Rgba8 histogram pass allocates one 3×256 int histogram per worker. The merged histograms,
            // three LUTs and BuildLut CDF are shared; non-Rgba8 uses one serial float row while gathering.
            (width, _, _, format) => format == WorkingFormat.Rgba8 ? 3L * 256 * sizeof(int) : 0L,
            pass: PassModel.GatherThenApply, state: StateScope.PerImage,
            wholeImageScratch: (width, _, _, format) =>
                8192L + (format == WorkingFormat.Rgba8 ? 0L : (16L * width)));
}
