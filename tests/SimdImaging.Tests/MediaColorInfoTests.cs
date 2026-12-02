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

    [Fact]
    public void HdrMetadata_IsCarriedAndComparedByValue()
    {
        var hdr = new HdrMetadata(
            redX: 0.708, redY: 0.292, greenX: 0.170, greenY: 0.797, blueX: 0.131, blueY: 0.046,
            whiteX: 0.3127, whiteY: 0.3290, minLuminance: 0.005, maxLuminance: 1000,
            maxContentLightLevel: 1000, maxFrameAverageLightLevel: 400);
        var withHdr = new MediaColorInfo(
            ColorSignalling.Signalled, transfer: SampleTransferCurve.Pq, hdr: hdr);

        withHdr.HasHdr.ShouldBeTrue();
        withHdr.Hdr.ShouldBe(hdr);
        hdr.HasMasteringDisplay.ShouldBeTrue();
        hdr.HasContentLightLevel.ShouldBeTrue();
        withHdr.ShouldBe(new MediaColorInfo(
            ColorSignalling.Signalled, transfer: SampleTransferCurve.Pq, hdr: hdr));
        withHdr.ShouldNotBe(new MediaColorInfo(ColorSignalling.Signalled, transfer: SampleTransferCurve.Pq));
        withHdr.ToString().ShouldContain("HDR");
    }

    [Fact]
    public void HdrMetadata_RejectsAnImpossibleLuminanceRange()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new HdrMetadata(
                redX: 0.708, redY: 0.292, greenX: 0.170, greenY: 0.797, blueX: 0.131, blueY: 0.046,
                whiteX: 0.3127, whiteY: 0.3290, minLuminance: 1000, maxLuminance: 0.005));
    }

    [Fact]
    public void HdrMetadata_RejectsAChromaticityOutsideTheUnitSquare()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new HdrMetadata(
                redX: 1.5, redY: 0.292, greenX: 0.170, greenY: 0.797, blueX: 0.131, blueY: 0.046,
                whiteX: 0.3127, whiteY: 0.3290, minLuminance: 0.005, maxLuminance: 1000));
    }
}
