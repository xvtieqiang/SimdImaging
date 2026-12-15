using SimdImaging.Abstractions;

namespace SimdImaging.Processing.Fusion;

/// <summary>
/// Packs disjoint worker windows into pooled slabs so power-of-two rounding is paid once per slab.
/// A window still has exactly its original geometry; only its backing allocation is shared.
/// </summary>
internal sealed class FusedWorkspace : IDisposable
{
    private const int SlabBytes = 64 * 1024 * 1024;
    private readonly WorkingBuffer?[] _slabs;
    private readonly int _rows;
    private readonly int _windowsPerSlab;

    internal FusedWorkspace(int width, int rows, WorkingFormat format, int windows, IPixelPool? pool)
    {
        _rows = rows;
        var windowBytes = checked(width * rows * format.BytesPerPixel());
        _windowsPerSlab = Math.Min(windows, Math.Max(1, SlabBytes / windowBytes));
        _slabs = new WorkingBuffer?[(int)(((long)windows + _windowsPerSlab - 1) / _windowsPerSlab)];
        try
        {
            for (var i = 0; i < _slabs.Length; i++)
            {
                var count = Math.Min(_windowsPerSlab, windows - i * _windowsPerSlab);
                _slabs[i] = WorkingBuffer.Rent(width, checked(rows * count), format, pool);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal PixelView Window(int index)
    {
        var slab = _slabs[index / _windowsPerSlab]!.View;
        return slab.Slice(new ImageRect(0, index % _windowsPerSlab * _rows, slab.Width, _rows));
    }

    public void Dispose()
    {
        foreach (var slab in _slabs)
            slab?.Dispose();
    }
}
