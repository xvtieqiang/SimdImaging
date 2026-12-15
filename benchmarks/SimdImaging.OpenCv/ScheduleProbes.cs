using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using SimdImaging.Processing.Fusion;
using SimdImaging.Processing.Internal;

/// <summary>Machine probes use no rasters, filter kernels, requests, or timings from the comparison suite.</summary>
internal static class ScheduleProbes
{
    internal static void Run(string file, bool locality)
    {
        if (File.Exists(file)) throw new IOException($"Refusing to overwrite {file}.");
        const int bytes = 32 << 20, iterations = 1 << 19, samples = 9;
        var degree = Environment.ProcessorCount;
        var src = new byte[bytes];
        var dest = new byte[bytes];
        new Random(1).NextBytes(src);
        Array.Fill(dest, (byte)0xA5);
        var results = new float[degree * 16];
        var raw = new List<object>();
        // Fixed linear-algebra data, independent of requests, samplers and image dimensions.
        var data = new float[8192];
        for (var i = 0; i < data.Length; i++) data[i] = (float)(i % 97 + 1) / 97;

        var teams = new List<int> { 1 };
        while (teams[^1] < degree) teams.Add(Math.Min(degree, teams[^1] * 2));
        var probes = new List<Action<int>>();
        foreach (var p in teams)
        {
            void Dispatch() => RowParallel.ForBands(p, static (_, _) => { }, p, default);
            void Arithmetic() => RowParallel.ForBands(p, (a, b) =>
            {
                for (var i = a; i < b; i++) results[16 * i] = Taps(iterations / p, 1f + i);
            }, p, default);
            var size = bytes;
            void Copy() => RowParallel.ForBands(p, (a, b) =>
            {
                var start = (int)((long)a * size / p);
                src.AsSpan(start, (int)((long)b * size / p) - start).CopyTo(dest.AsSpan(start));
            }, p, default);
            if (locality)
            {
                // An independent sensitivity check. Alternate sweep direction to avoid assigning
                // slow drift to the largest buffers. Preserve raw times even below dispatch noise.
                var sizes = new List<int>();
                for (var n = 1 << 20; n <= bytes; n *= 2) sizes.Add(n);
                Dispatch();
                for (var round = 0; round < samples; round++)
                {
                    foreach (var length in sizes)
                    {
                        size = length;
                        dest.AsSpan(0, size).Clear();
                        Copy();
                        if (!src.AsSpan(0, size).SequenceEqual(dest.AsSpan(0, size)))
                            throw new InvalidOperationException("Copy probe failed validation.");
                        var launchNs = Time(Dispatch);
                        var copyNs = Time(Copy);
                        raw.Add(new { workers = p, round, size, launchNs, copyNs });
                    }
                    sizes.Reverse();
                }
                continue;
            }
            var launches = new double[samples];
            var taps = new double[samples];
            var words = new double[samples];
            var contiguous = new double[samples];
            var uniform = new double[samples];
            var indexed = new double[samples];
            var single = new double[samples];
            var paired = new double[samples];
            var copies = Enumerable.Range(0, 5).Select(_ => new double[samples]).ToArray();
            var count = (long)(iterations / p) * p;
            Action Product(Func<float[], int, float> dot) => () => RowParallel.ForBands(p, (a, b) =>
            {
                for (var i = a; i < b; i++) results[16 * i] = dot(data, iterations / p);
            }, p, default);
            var kernels = new[] { Product(Contiguous), Product(Uniform), Product(Indexed), Product(Paired), Product(Single) };
            Dispatch(); Arithmetic(); Copy();
            foreach (var kernel in kernels)
            {
                kernel();
                if (!float.IsFinite(results[(p - 1) * 16]) || results[(p - 1) * 16] <= 0)
                    throw new InvalidOperationException("Invalid dot product measurement.");
            }
            if (!src.AsSpan().SequenceEqual(dest)) throw new InvalidOperationException("Invalid copy result.");
            // Store gross durations. Subtract the best dispatch for this team only after the
            // sweep, so a descheduled no-op cannot masquerade as higher kernel throughput.
            probes.Add(round =>
            {
                launches[round] = Time(Dispatch);
                taps[round] = Time(Arithmetic);
                words[round] = Time(Copy);
                contiguous[round] = Time(kernels[0]);
                uniform[round] = Time(kernels[1]);
                indexed[round] = Time(kernels[2]);
                paired[round] = Time(kernels[3]);
                single[round] = Time(kernels[4]);
                for (var i = 0; i < copies.Length; i++)
                {
                    size = 1 << (20 + i);
                    copies[i][round] = Time(Copy);
                }
                size = bytes;
            });
            raw.Add(new { workers = p, launchNs = launches, arithmeticNs = taps, copyNs = words,
                contiguous, uniform, indexed, single, paired, copies, count });
        }
        for (var round = 0; round < samples; round++)
            for (var j = 0; j < probes.Count; j++) probes[(round + j) % probes.Count](round);
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
        var protocol = locality ? "schedule-locality-v1" : "schedule-probes-v4";
        JsonSerializer.Serialize(output, new { protocol, machine = ScheduleMachine.Identity, degree,
            bytes, iterations, lanes = Vector<float>.Count, raw }, new JsonSerializerOptions { WriteIndented = true });
        Console.WriteLine(file);
    }

    // One visit is four ordered multiply/add pairs. The independent streams represent the
    // layout of a matrix-vector product, with either a shared or a separate coefficient array.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float Contiguous(float[] data, int count)
    {
        var a = Vector<float>.Zero; var b = a; var c = a; var d = a;
        var n = Vector<float>.Count;
        for (var i = 0; i < count; i++)
        {
            var offset = (i & 63) * n;
            var weight = new Vector<float>(data[4096 + (i & 63)]);
            a += new Vector<float>(data, offset) * weight;
            b += new Vector<float>(data, offset + 1024) * weight;
            c += new Vector<float>(data, offset + 2048) * weight;
            d += new Vector<float>(data, offset + 3072) * weight;
        }
        return (a + b + c + d)[0];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float Single(float[] data, int count)
    {
        var sum = Vector128<float>.Zero;
        for (var i = 0; i < count; i++)
        {
            var j = i & 255;
            sum += Vector128.LoadUnsafe(ref data[4 * j]) * Vector128.Create(data[4096 + j]);
        }
        return sum[0];
    }

    private static float Uniform(float[] data, int count) => Dot(data, count, 0);
    private static float Indexed(float[] data, int count) => Dot(data, count, 256);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Dot(float[] data, int count, int stride)
    {
        var a = Vector128<float>.Zero; var b = a; var c = a; var d = a;
        for (var i = 0; i < count; i++)
        {
            var j = i & 255;
            a += Vector128.LoadUnsafe(ref data[4 * j]) * Vector128.Create(data[4096 + j]);
            b += Vector128.LoadUnsafe(ref data[1024 + 4 * j]) * Vector128.Create(data[4096 + stride + j]);
            c += Vector128.LoadUnsafe(ref data[2048 + 4 * j]) * Vector128.Create(data[4096 + 2 * stride + j]);
            d += Vector128.LoadUnsafe(ref data[3072 + 4 * j]) * Vector128.Create(data[4096 + 3 * stride + j]);
        }
        return (a + b + c + d).GetElement(0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float Paired(float[] data, int count)
    {
        var a = Vector256<float>.Zero; var b = a; var c = a; var d = a;
        for (var i = 0; i < count; i++)
        {
            var j = i & 63;
            ref var w = ref data[4096 + j * 32];
            a += Vector256.Create(Vector128.LoadUnsafe(ref data[4 * j]),
                Vector128.LoadUnsafe(ref data[512 + 4 * j])) * Vector256.LoadUnsafe(ref w);
            b += Vector256.Create(Vector128.LoadUnsafe(ref data[1024 + 4 * j]),
                Vector128.LoadUnsafe(ref data[1536 + 4 * j])) * Vector256.LoadUnsafe(ref w, 8);
            c += Vector256.Create(Vector128.LoadUnsafe(ref data[2048 + 4 * j]),
                Vector128.LoadUnsafe(ref data[2560 + 4 * j])) * Vector256.LoadUnsafe(ref w, 16);
            d += Vector256.Create(Vector128.LoadUnsafe(ref data[3072 + 4 * j]),
                Vector128.LoadUnsafe(ref data[3584 + 4 * j])) * Vector256.LoadUnsafe(ref w, 24);
        }
        return (a + b + c + d).GetElement(0);
    }

    private static double Time(Action body)
    {
        var start = Stopwatch.GetTimestamp();
        long ticks;
        var count = 0;
        do { body(); count++; ticks = Stopwatch.GetTimestamp() - start; } while (ticks < Stopwatch.Frequency / 30);
        return ticks * 1e9 / Stopwatch.Frequency / count;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float Taps(int count, float seed)
    {
        var k = new Vector<float>(0.99999f);
        var x = new Vector<float>(seed);
        var a = x; var b = x + k; var c = b + k; var d = c + k;
        var e = d + k; var f = e + k; var g = f + k; var h = g + k;
        for (var i = 0; i < count; i++)
        {
            a = Vector.MultiplyAddEstimate(a, k, x); b = Vector.MultiplyAddEstimate(b, k, x);
            c = Vector.MultiplyAddEstimate(c, k, x); d = Vector.MultiplyAddEstimate(d, k, x);
            e = Vector.MultiplyAddEstimate(e, k, x); f = Vector.MultiplyAddEstimate(f, k, x);
            g = Vector.MultiplyAddEstimate(g, k, x); h = Vector.MultiplyAddEstimate(h, k, x);
        }
        return (a + b + c + d + e + f + g + h)[0];
    }
}
