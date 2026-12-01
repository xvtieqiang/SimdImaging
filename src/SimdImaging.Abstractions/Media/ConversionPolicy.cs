namespace SimdImaging.Abstractions;

/// <summary>
/// What a conversion is allowed to lose. The default, <see cref="Strict"/>, loses nothing: every loss has to
/// be authorised by name, so a caller cannot discover after the fact that a 10-bit source came back at 8.
/// </summary>
[Flags]
public enum ConversionPolicy
{
    /// <summary>No loss is authorised. A conversion that would lose anything is refused.</summary>
    Strict = 0,

    /// <summary>Narrower samples are allowed: 10 or 12 bits into 8, float into integer.</summary>
    AllowBitDepthReduction = 1,

    /// <summary>Chroma may be resampled, which is not reversible: 4:2:0 to 4:4:4 and back is a loss.</summary>
    AllowChromaResample = 2,

    /// <summary>Straight and premultiplied alpha may be reinterpreted.</summary>
    AllowAlphaReinterpretation = 4,

    /// <summary>Colour may be transformed between primaries or transfer functions.</summary>
    AllowColorTransform = 8,

    /// <summary>An unstated colour may be assumed to be sRGB instead of refused.</summary>
    AllowUnknownColor = 16,

    /// <summary>Everything except inventing colour out of nothing: the common "just get pixels" policy.</summary>
    BestEffort = AllowBitDepthReduction | AllowChromaResample | AllowAlphaReinterpretation | AllowColorTransform,
}

/// <summary>What kind of information a conversion gave up.</summary>
public enum ConversionLossKind : byte
{
    /// <summary>Fewer bits per sample than the source had.</summary>
    BitDepth = 0,

    /// <summary>Chroma was resampled, so the original chroma samples cannot be recovered.</summary>
    ChromaResample = 1,

    /// <summary>Alpha was reinterpreted between straight and premultiplied.</summary>
    AlphaSemantics = 2,

    /// <summary>Colour was transformed between primaries, transfer functions or matrices.</summary>
    ColorTransform = 3,

    /// <summary>An unstated colour was assumed, rather than read from the source.</summary>
    ColorAssumption = 4,

    /// <summary>The numeric range changed: limited video range expanded to full, or the reverse.</summary>
    Range = 5,
}

/// <summary>One thing a conversion gave up, in enough detail to be reported without guessing.</summary>
/// <param name="Kind">What was lost.</param>
/// <param name="From">The source quantity: bits, subsampling factor, or 0 when not a number.</param>
/// <param name="To">The destination quantity, on the same scale as <paramref name="From"/>.</param>
/// <param name="Detail">A short human-readable note naming the exact change.</param>
public readonly record struct ConversionLoss(ConversionLossKind Kind, int From, int To, string Detail)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Kind} {From}->{To}: {Detail}";
}

/// <summary>
/// What a conversion actually gave up. It is returned rather than thrown so a caller can decide, and it is
/// produced even when the policy allowed the loss: "allowed" is not the same as "did not happen".
/// </summary>
public sealed class ConversionReport
{
    /// <summary>A conversion that lost nothing.</summary>
    public static ConversionReport Empty { get; } = new([]);

    /// <summary>Creates a report from the losses a conversion recorded.</summary>
    /// <param name="losses">Every loss, in the order it happened.</param>
    /// <exception cref="ArgumentNullException"><paramref name="losses"/> is null.</exception>
    public ConversionReport(IReadOnlyList<ConversionLoss> losses)
    {
        ArgumentNullException.ThrowIfNull(losses);
        Losses = [.. losses];
    }

    /// <summary>Every loss, in the order it happened.</summary>
    public IReadOnlyList<ConversionLoss> Losses { get; }

    /// <summary>True when the conversion preserved everything the contract describes.</summary>
    public bool IsLossless => Losses.Count == 0;

    /// <summary>True when a loss of the given kind was recorded.</summary>
    public bool Contains(ConversionLossKind kind) => Losses.Any(l => l.Kind == kind);

    /// <inheritdoc/>
    public override string ToString() =>
        IsLossless ? "lossless" : string.Join("; ", Losses.Select(l => l.ToString()));
}

/// <summary>
/// A conversion was refused because it would lose something the caller did not authorise.
/// <para>
/// The alternative — converting anyway and hoping the caller reads a report — is exactly the silent
/// information loss the contract exists to prevent, so the refusal is an exception and not a flag.
/// </para>
/// </summary>
public sealed class ConversionNotAllowedException : InvalidOperationException
{
    /// <summary>Creates the exception for a refused loss.</summary>
    /// <param name="loss">The loss that would have happened.</param>
    /// <param name="policy">The policy that did not authorise it.</param>
    public ConversionNotAllowedException(ConversionLoss loss, ConversionPolicy policy)
        : base($"The conversion would lose {loss.Kind} ({loss.Detail}), which {policy} does not authorise.")
    {
        Loss = loss;
        Policy = policy;
    }

    /// <summary>The loss that was refused.</summary>
    public ConversionLoss Loss { get; }

    /// <summary>The policy in force.</summary>
    public ConversionPolicy Policy { get; }
}
