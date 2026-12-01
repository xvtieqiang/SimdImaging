namespace SimdImaging.Tests;

/// <summary>
/// Colour semantics are part of the data contract, and "nobody said" is a different fact from "the caller
/// accepted the default". The contract keeps them distinguishable so a strict policy can refuse the first
/// while proceeding on the second.
/// </summary>
public class MediaColorInfoTests
{
    [Fact]
    public void Unknown_IsNeitherSignalledNorAssumed()
    {
        var unknown = MediaColorInfo.Unknown;
        unknown.IsUnknown.ShouldBeTrue();
        unknown.IsSignalled.ShouldBeFalse();
        unknown.Signalling.ShouldBe(ColorSignalling.Unknown);
    }

    [Fact]
    public void AssumedSrgb_SaysItIsAnAssumption()
    {
        var assumed = MediaColorInfo.AssumedSrgb;
        assumed.IsUnknown.ShouldBeFalse();
        assumed.IsSignalled.ShouldBeFalse();
        assumed.Signalling.ShouldBe(ColorSignalling.Assumed);
        assumed.Primaries.ShouldBe(MediaColorPrimaries.Bt709);
        assumed.Matrix.ShouldBe(MediaMatrixCoefficients.Identity);
        assumed.FullRange.ShouldBeTrue();
    }

    [Fact]
    public void UnknownAndAssumed_AreDifferentValues()
    {
        // The distinction is the point: an assumption that nobody authorised must not look like a fact.
        MediaColorInfo.Unknown.ShouldNotBe(MediaColorInfo.AssumedSrgb);
        MediaColorInfo.AssumedSrgb.ShouldNotBe(MediaColorInfo.Srgb);
    }

    [Fact]
    public void Srgb_IsSignalled()
    {
        MediaColorInfo.Srgb.IsSignalled.ShouldBeTrue();
        MediaColorInfo.Srgb.Signalling.ShouldBe(ColorSignalling.Signalled);
    }

    [Fact]
    public void IccProfile_IsCarriedAndComparedByContent()
    {
        var profile = new byte[] { 0, 0, 2, 12, 65, 68, 66, 69 };
        var withProfile = new MediaColorInfo(ColorSignalling.Signalled, icc: profile);

        withProfile.HasIcc.ShouldBeTrue();
        withProfile.ShouldBe(new MediaColorInfo(ColorSignalling.Signalled, icc: profile));
        withProfile.ShouldNotBe(new MediaColorInfo(ColorSignalling.Signalled));
    }

    [Fact]
    public void VideoColour_CarriesMatrixRangeAndSiting()
    {
        var video = new MediaColorInfo(
            ColorSignalling.Signalled, MediaColorPrimaries.Bt2020, SampleTransferCurve.Pq,
            MediaMatrixCoefficients.Bt2020Ncl, fullRange: false, chroma: MediaChromaLocation.Left);

        video.FullRange.ShouldBeFalse();
        video.Chroma.ShouldBe(MediaChromaLocation.Left);
        video.Transfer.ShouldBe(SampleTransferCurve.Pq);
    }
}
