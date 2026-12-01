using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// The policy is a set of named permissions, not a quality dial: "allowed" never means "did not happen", so
/// every conversion returns what it gave up even when the caller authorised it.
/// </summary>
public class ConversionPolicyTests
{
    [Fact]
    public void Strict_AuthorisesNothing() => ((int)ConversionPolicy.Strict).ShouldBe(0);

    [Fact]
    public void BestEffort_AuthorisesEveryLossExceptInventingColour()
    {
        static bool Has(ConversionPolicy policy, ConversionPolicy flag) => (policy & flag) == flag;

        Has(ConversionPolicy.BestEffort, ConversionPolicy.AllowBitDepthReduction).ShouldBeTrue();
        Has(ConversionPolicy.BestEffort, ConversionPolicy.AllowChromaResample).ShouldBeTrue();
        Has(ConversionPolicy.BestEffort, ConversionPolicy.AllowAlphaReinterpretation).ShouldBeTrue();
        Has(ConversionPolicy.BestEffort, ConversionPolicy.AllowColorTransform).ShouldBeTrue();
        Has(ConversionPolicy.BestEffort, ConversionPolicy.AllowUnknownColor).ShouldBeFalse();
    }

    [Fact]
    public void EmptyReport_IsLossless()
    {
        ConversionReport.Empty.IsLossless.ShouldBeTrue();
        ConversionReport.Empty.Losses.ShouldBeEmpty();
    }

    [Fact]
    public void Report_KeepsEveryLossInOrder()
    {
        var report = new ConversionReport(
        [
            new ConversionLoss(ConversionLossKind.ChromaResample, 4, 1, "4:2:0 to 4:4:4"),
            new ConversionLoss(ConversionLossKind.BitDepth, 10, 8, "narrowed"),
        ]);

        report.IsLossless.ShouldBeFalse();
        report.Losses.Count.ShouldBe(2);
        report.Losses[0].Kind.ShouldBe(ConversionLossKind.ChromaResample);
        report.Contains(ConversionLossKind.BitDepth).ShouldBeTrue();
        report.Contains(ConversionLossKind.Range).ShouldBeFalse();
    }

    [Fact]
    public void Refusal_NamesTheLossAndThePolicy()
    {
        var loss = new ConversionLoss(ConversionLossKind.BitDepth, 10, 8, "narrowed to 8 bits");
        var exception = new ConversionNotAllowedException(loss, ConversionPolicy.Strict);

        exception.Loss.ShouldBe(loss);
        exception.Policy.ShouldBe(ConversionPolicy.Strict);
        exception.Message.ShouldContain("BitDepth");
        exception.ShouldBeAssignableTo<InvalidOperationException>();
    }
}
