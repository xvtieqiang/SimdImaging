using SimdImaging.Abstractions;

namespace SimdImaging.Tests;

/// <summary>
/// A batch must be a compiled-once run over many images, not a loop that rebuilds the pipeline per image.
/// These tests hold the observable promises: same bytes as the single-image path, one plan for one geometry,
/// per-image error isolation, and a working-set bound that the batch — not each image — enforces.
/// </summary>
public class ImageBatchTests
{
    private static Image Gradient(int width, int height, int seed)
    {
        var image = Image.Create(width, height, WorkingFormat.Rgba8);
        var span = image.WritablePixels;
        for (var i = 0; i < span.Length; i++)
            span[i] = (byte)((i * 31 + seed * 17) & 0xFF);
        return image;
    }

    [Fact]
    public void Run_MatchesTheSingleImagePipeline_ByteForByte()
    {
        using var a = Gradient(23, 17, 1);
        using var b = Gradient(23, 17, 2);
        using var c = Gradient(23, 17, 3);
        var sources = new[] { a, b, c };

        using var batch = ImageBatch.Create(sources);
        batch.Contrast(1.3f).Brightness(0.1f).GaussianBlur(1f);
        var result = batch.Run();

        result.Failures.ShouldBeEmpty();
        result.Images.Count.ShouldBe(3);

        for (var i = 0; i < sources.Length; i++)
        {
            using var expected = sources[i].Pipe().Contrast(1.3f).Brightness(0.1f).GaussianBlur(1f).ToImage();
            result.Images[i].WritablePixels.ToArray().ShouldBe(expected.WritablePixels.ToArray());
        }
    }

    [Fact]
    public void EmptyChain_ClonesEachSource_AndDoesNotAliasIt()
    {
        using var source = Gradient(8, 8, 4);
        using var batch = ImageBatch.Create(source);
        var result = batch.Run();

        result.Images.Count.ShouldBe(1);
        result.Images[0].ShouldNotBeSameAs(source);
        result.Images[0].WritablePixels.ToArray().ShouldBe(source.WritablePixels.ToArray());
    }

    [Fact]
    public void MismatchedGeometry_IsRefusedAtTheBoundary()
    {
        using var a = Gradient(10, 10, 1);
        using var b = Gradient(11, 10, 2);
        Should.Throw<ArgumentException>(() => ImageBatch.Create([a, b]));
    }

    [Fact]
    public void ResultsKeepInputOrder_EvenWithParallelism()
    {
        var sources = new Image[16];
        try
        {
            for (var i = 0; i < sources.Length; i++)
                sources[i] = Gradient(16, 16, i + 1);

            using var batch = ImageBatch.Create(sources);
            batch.Invert();
            var result = batch.Run(new BatchOptions { MaxDegreeOfParallelism = 8 });

            result.Images.Count.ShouldBe(16);
            for (var i = 0; i < sources.Length; i++)
            {
                using var expected = sources[i].Pipe().Invert().ToImage();
                result.Images[i].WritablePixels.ToArray().ShouldBe(expected.WritablePixels.ToArray());
            }
        }
        finally
        {
            foreach (var image in sources)
                image?.Dispose();
        }
    }

    [Fact]
    public void BudgetTooSmallForThePlan_IsRefusedAtCompile()
    {
        // The estimate is checked once when the plan is compiled, before any image runs: a ceiling the plan
        // cannot meet is a boundary error, not N per-image failures discovered one at a time.
        using var a = Gradient(64, 64, 1);
        using var b = Gradient(64, 64, 2);

        using var batch = ImageBatch.Create([a, b]);
        batch.GaussianBlur(2f);

        Should.Throw<InvalidOperationException>(() =>
            batch.Run(new BatchOptions { MaxWorkingBytes = 1, Workspace = new WorkspaceManager(1) }));
    }

    [Fact]
    public void OneImageFailing_IsIsolated_AndTheRestSucceed()
    {
        // A disposed source throws on first access; the batch records that as one failure by index and still
        // runs the other images through the same plan.
        var a = Gradient(16, 16, 1);
        var broken = Gradient(16, 16, 2);
        var c = Gradient(16, 16, 3);
        broken.Dispose();

        try
        {
            using var batch = ImageBatch.Create([a, broken, c]);
            batch.Invert();
            var result = batch.Run();

            result.Images.Count.ShouldBe(2);
            result.Failures.Count.ShouldBe(1);
            result.Failures[0].Index.ShouldBe(1);
            result.Failures[0].Error.ShouldBeOfType<ObjectDisposedException>();
        }
        finally
        {
            a.Dispose();
            c.Dispose();
        }
    }

    [Fact]
    public void WorkingMemory_IsBoundedByDegree_NotByImageCount()
    {
        // A batch is not a loop whose workspace grows with the input list: at the same concurrency limit, six
        // times as many images must not reserve six times the memory, and the workspace returns to zero afterwards.
        var small = Measure(8);
        var large = Measure(48);

        small.Peak.ShouldBeGreaterThan(0);

        // The peak is what the two workers hold at once, so it is one image's reservation or two depending on
        // whether their windows overlap in that run — the same 2× that moves between runs (AGENTS.md). What must
        // not happen is growth with the list: 48 images at degree 2 is still at most two reservations, never 24.
        large.Peak.ShouldBeLessThanOrEqualTo(small.Peak * 2);
        large.Outstanding.ShouldBe(0);

        static (long Peak, long Outstanding) Measure(int count)
        {
            var images = new Image[count];
            try
            {
                for (var i = 0; i < count; i++)
                    images[i] = Gradient(96, 96, i + 1);

                var workspace = new WorkspaceManager();
                using var batch = ImageBatch.Create(images);
                batch.GaussianBlur(1.5f);
                var result = batch.Run(new BatchOptions { MaxDegreeOfParallelism = 2, Workspace = workspace });

                result.Failures.ShouldBeEmpty();
                foreach (var image in result.Images)
                    image.Dispose();

                return (result.PeakWorkingBytes, workspace.OutstandingBytes);
            }
            finally
            {
                foreach (var image in images)
                    image?.Dispose();
            }
        }
    }

    [Fact]
    public void Cancellation_StopsTheRun()
    {
        var sources = new Image[8];
        try
        {
            for (var i = 0; i < sources.Length; i++)
                sources[i] = Gradient(64, 64, i + 1);

            using var batch = ImageBatch.Create(sources);
            batch.GaussianBlur(2f);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            Should.Throw<OperationCanceledException>(() =>
                batch.Run(new BatchOptions { CancellationToken = cts.Token }));
        }
        finally
        {
            foreach (var image in sources)
                image?.Dispose();
        }
    }
}
