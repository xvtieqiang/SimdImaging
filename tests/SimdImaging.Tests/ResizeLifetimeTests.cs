using SimdImaging.Abstractions;
using SimdImaging.Processing;
using SimdImaging.Processing.Geometry;

namespace SimdImaging.Tests;

public class ResizeLifetimeTests
{
    [Theory]
    [InlineData(WorkingFormat.Rgba8, Resampler.Bilinear)]
    [InlineData(WorkingFormat.Rgba8, Resampler.Bicubic)]
    [InlineData(WorkingFormat.Rgba16, Resampler.Bilinear)]
    [InlineData(WorkingFormat.Rgba16, Resampler.Bicubic)]
    [InlineData(WorkingFormat.Rgba32F, Resampler.Bilinear)]
    [InlineData(WorkingFormat.Rgba32F, Resampler.Bicubic)]
    public void Streaming_UsesTheSmallestAcceptedBudgetAndReleasesEveryReservation(WorkingFormat format, Resampler sampler)
    {
        using var image = TestImages.Gradient(129, 97, format);
        var view = image[0].Pixels.View;
        foreach (var degree in new[] { 1, 16 })
        {
            var layout = ResizeLayout.Bind(129, 97, format, 67, 51, sampler);
            var low = 1L;
            var high = 1L << 20;
            while (low < high)
            {
                var middle = (low + high) / 2;
                try
                {
                    layout.Stream(new ExecuteOptions { MaxWorkingBytes = middle, MaxDegreeOfParallelism = degree });
                    high = middle;
                }
                catch (InvalidOperationException) { low = middle + 1; }
            }
            var workspace = new WorkspaceManager();
            var options = new ExecuteOptions { MaxDegreeOfParallelism = degree, MaxWorkingBytes = low, Workspace = workspace };
            using (var rows = new ResizeRowSource(new ForwardSource(view), 67, 51, sampler, options))
            {
                var bytes = new byte[67 * 51 * format.BytesPerPixel()];
                rows.ReadRows(bytes, 0, 51).ShouldBe(51);
                using var expected = Resample.Resize(view, 67, 51, sampler, null);
                bytes.ShouldBe(expected.View.Span.ToArray());
                rows.ResidentBytes.ShouldBeLessThanOrEqualTo(low);
            }
            workspace.OutstandingBytes.ShouldBe(0);
            Should.Throw<InvalidOperationException>(() => new ResizeRowSource(new ForwardSource(view), 67, 51, sampler,
                options with { MaxWorkingBytes = low - 1 }));
            workspace.OutstandingBytes.ShouldBe(0);
        }
    }

    [Theory]
    [InlineData(Resampler.Bilinear, false)]
    [InlineData(Resampler.Bilinear, true)]
    [InlineData(Resampler.Bicubic, false)]
    [InlineData(Resampler.Bicubic, true)]
    public void CancellationAndShortSource_ReleaseTheStreamingWorkspace(Resampler sampler, bool cancel)
    {
        using var image = TestImages.Gradient(129, 97, WorkingFormat.Rgba8);
        using var cancellation = new CancellationTokenSource();
        var workspace = new WorkspaceManager();
        void Run()
        {
            using var rows = new ResizeRowSource(new ForwardSource(image[0].Pixels.View,
                cancel ? cancellation : null, shortSource: !cancel), 67, 51, sampler,
                new ExecuteOptions { Workspace = workspace, CancellationToken = cancellation.Token });
            rows.ReadRows(new byte[67 * 51 * 4], 0, 51);
        }
        if (cancel) Should.Throw<OperationCanceledException>(Run);
        else Should.Throw<InvalidDataException>(Run);
        workspace.OutstandingBytes.ShouldBe(0);
    }

    private sealed class ForwardSource(PixelView view, CancellationTokenSource? cancellation = null,
        bool shortSource = false) : IRowSource
    {
        private int _next;
        public int Width => view.Width;
        public int Height => view.Height;
        public WorkingFormat Format => view.Format;
        public int ReadRows(Span<byte> destination, int stride, int maxRows)
        {
            // Always short-read a batch, including when the caller can accept the whole chunk.
            maxRows.ShouldBeGreaterThan(0);
            destination.Length.ShouldBeGreaterThanOrEqualTo((maxRows - 1) * stride + view.RowBytes);
            if (_next == 3)
            {
                cancellation?.Cancel();
                if (shortSource) return 0;
            }
            if (_next == Height) return 0;
            view.Row(_next++).CopyTo(destination);
            return 1;
        }
    }
}
