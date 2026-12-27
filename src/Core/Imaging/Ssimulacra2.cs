using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Squish.Core.Shared;

namespace Squish.Core.Imaging;

/// <summary>
/// Managed implementation of the SSIMULACRA2 perceptual image-quality metric (Cloudinary, BSD-3).
/// Scores are "higher is better": 100 = identical, ~90 = visually lossless, ~80 = very high quality,
/// ~70 = high quality, below 50 = obviously degraded. Unlike plain SSIM it works in the XYB opsin colour
/// space, looks at six scales and also penalises ringing/blocking ("artifacts") and lost detail, which makes
/// it far better at ranking JPEG/WebP/AVIF encodes than the luma-only SSIM the app used before.
///
/// The recursive Gaussian of the reference implementation has a finite impulse response, so it is evaluated
/// here as an explicit separable FIR filter (zero padded, like the reference). Validated against the
/// reference C++ scores in <c>Ssimulacra2Tests</c>.
/// </summary>
internal static class Ssimulacra2
{
    private const int NumScales = 6;
    private const int MinDimension = 8;
    private const float C2 = 0.0009f;

    // 9-tap kernel derived from libjxl's RecursiveGaussian(sigma = 1.5): centre tap first, symmetric.
    private static readonly float[] Kernel = BuildKernel();
    private const int KernelRadius = 4;

    // Final-score weights: ((channel * 6 + scale) * 2 + norm) * 3 + {ssim, artifact, detailLost}.
    private static readonly double[] Weights =
    {
        0.0, 0.0007376606707406586, 0.0, 0.0, 0.0007793481682867309, 0.0, 0.0, 0.0004371155730107379, 0.0,
        1.1041726426657346, 0.00066284834129271, 0.00015231632783718752, 0.0, 0.0016406437456599754, 0.0,
        1.8422455520539298, 11.441172603757666, 0.0, 0.0007989109436015163, 0.000176816438078653, 0.0,
        1.8787594979546387, 10.94906990605142, 0.0, 0.0007289346991508072, 0.9677937080626833, 0.0,
        0.00014003424285435884, 0.9981766977854967, 0.00031949755934435053, 0.0004550992113792063, 0.0, 0.0,
        0.0013648766163243398, 0.0, 0.0, 0.0, 0.0, 0.0, 7.466890328078848, 0.0, 17.445833984131262,
        0.0006235601634041466, 0.0, 0.0, 6.683678146179332, 0.00037724407979611296, 1.027889937768264,
        225.20515300849274, 0.0, 0.0, 19.213238186143016, 0.0011401524586618361, 0.001237755635509985,
        176.39317598450694, 0.0, 0.0, 24.43300999870476, 0.28520802612117757, 0.0004485436923833408, 0.0, 0.0,
        0.0, 34.77906344483772, 44.835625328877896, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0,
        0.0008680556573291698, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0005313191874358747, 0.0, 0.00016533814161379112,
        0.0, 0.0, 0.0, 0.0, 0.0, 0.0004179171803251336, 0.0017290828234722833, 0.0, 0.0020827005846636437,
        0.0, 0.0, 8.826982764996862, 23.19243343998926, 0.0, 95.1080498811086, 0.9863978034400682,
        0.9834382792465353, 0.0012286405048278493, 171.2667255897307, 0.9807858872435379, 0.0, 0.0, 0.0,
        0.0005130064588990679, 0.0, 0.00010854057858411537
    };

    private static readonly float[] SrgbToLinear = BuildSrgbLut();

    /// <summary>Smallest edge (px) the metric can score.</summary>
    public static int MinimumEdge => MinDimension;

    /// <summary>
    /// Scores <paramref name="distorted"/> against <paramref name="reference"/>. Both buffers are tightly packed
    /// 8-bit sRGB (<paramref name="channels"/> = 3) or non-premultiplied RGBA (4). Transparent images are scored
    /// against a dark and a light backdrop and the worse result wins, as the reference tool does.
    /// </summary>
    public static double Compute(ReadOnlySpan<byte> reference, ReadOnlySpan<byte> distorted, int width, int height, int channels, CancellationToken cancellationToken = default)
    {
        if (channels is not (3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        var expected = (long)width * height * channels;
        if (width < MinDimension || height < MinDimension || reference.Length < expected || distorted.Length < expected)
        {
            throw new ArgumentException("Images must be at least 8x8 and match the declared dimensions.");
        }

        if (channels == 3)
        {
            return CompareOnce(reference, distorted, width, height, 3, 3, 0f, cancellationToken);
        }

        return Math.Min(
            CompareOnce(reference, distorted, width, height, 4, 4, 0.1f, cancellationToken),
            CompareOnce(reference, distorted, width, height, 4, 4, 0.9f, cancellationToken));
    }

    /// <summary>
    /// Pre-computes everything that depends only on <paramref name="reference"/> (XYB pyramid, blurred mean and
    /// second moment). Quality searches score many candidates against one reference, and this is roughly half of
    /// the work of every comparison. Same input contract as <see cref="Compute"/>. With <paramref name="pooled"/> the planes come
    /// from (and, on dispose, go back to) a scratch pool - for short-lived references; a long-lived one should not borrow.
    /// </summary>
    public static PreparedReference Prepare(ReadOnlySpan<byte> reference, int width, int height, int channels, CancellationToken cancellationToken = default, bool pooled = false)
    {
        if (channels is not (3 or 4))
        {
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        var expected = (long)width * height * channels;
        if (width < MinDimension || height < MinDimension || reference.Length < expected)
        {
            throw new ArgumentException("Images must be at least 8x8 and match the declared dimensions.");
        }

        var backdrops = channels == 3
            ? new[] { PrepareBackdrop(reference, width, height, 3, 3, 0f, pooled, cancellationToken) }
            : new[] { PrepareBackdrop(reference, width, height, 4, 4, 0.1f, pooled, cancellationToken), PrepareBackdrop(reference, width, height, 4, 4, 0.9f, pooled, cancellationToken) };

        return new PreparedReference(width, height, channels, channels, backdrops, pooled);
    }

    /// <summary>
    /// Scores two fully opaque images that are stored as RGBA (alpha ignored), so callers do not have to copy them
    /// into a packed RGB buffer first. Same result as <see cref="Compute"/> on the RGB data.
    /// </summary>
    public static double ComputeOpaqueRgba(ReadOnlySpan<byte> reference, ReadOnlySpan<byte> distorted, int width, int height, CancellationToken cancellationToken = default)
    {
        var expected = (long)width * height * 4;
        if (width < MinDimension || height < MinDimension || reference.Length < expected || distorted.Length < expected)
        {
            throw new ArgumentException("Images must be at least 8x8 and match the declared dimensions.");
        }

        return CompareOnce(reference, distorted, width, height, 3, 4, 0f, cancellationToken);
    }

    /// <summary>
    /// Like <see cref="Prepare"/> for an opaque RGBA reference. The prepared reference expects RGBA candidates
    /// (alpha ignored) in <see cref="PreparedReference.Compare"/>.
    /// </summary>
    public static PreparedReference PrepareOpaqueRgba(ReadOnlySpan<byte> reference, int width, int height, CancellationToken cancellationToken = default, bool pooled = false)
    {
        var expected = (long)width * height * 4;
        if (width < MinDimension || height < MinDimension || reference.Length < expected)
        {
            throw new ArgumentException("Images must be at least 8x8 and match the declared dimensions.");
        }

        return new PreparedReference(width, height, 3, 4, new[] { PrepareBackdrop(reference, width, height, 3, 4, 0f, pooled, cancellationToken) }, pooled);
    }

    /// <summary>
    /// A reference image ready to be compared with any number of candidates. Immutable, so thread-safe. One built with
    /// <c>pooled: true</c> must be disposed (after its last comparison) to give its planes back.
    /// </summary>
    internal sealed class PreparedReference : IDisposable
    {
        private Backdrop[]? _backdrops;
        private readonly bool _pooled;

        // Comparisons run outside any caller lock, so a pooled reference may be disposed while one is still reading its planes.
        // Returning them to the pool then would hand live planes to another thread; the last comparison out does it instead.
        private readonly object _useGate = new();
        private int _activeComparisons;
        private bool _disposed;

        internal PreparedReference(int width, int height, int channels, int stride, Backdrop[] backdrops, bool pooled)
        {
            Width = width;
            Height = height;
            Channels = channels;
            Stride = stride;
            _backdrops = backdrops;
            _pooled = pooled;
        }

        public void Dispose()
        {
            Backdrop[]? release = null;
            lock (_useGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_activeComparisons == 0)
                {
                    release = _backdrops;
                    _backdrops = null;
                }
            }

            ReturnBackdrops(release);
        }

        private void ReturnBackdrops(Backdrop[]? backdrops)
        {
            if (!_pooled || backdrops is null)
            {
                return;
            }

            foreach (var backdrop in backdrops)
            {
                foreach (var scale in backdrop.Scales)
                {
                    ReturnPlanes(scale.Xyb);
                    ReturnPlanes(scale.Mu);
                    ReturnPlanes(scale.Sigma);
                }
            }
        }

        public int Width { get; }

        public int Height { get; }

        public int Channels { get; }

        /// <summary>Bytes per pixel the candidate buffer is expected to use (3, or 4 for RGBA).</summary>
        public int Stride { get; }

        /// <summary>Scores <paramref name="distorted"/> (same size and channel layout as the reference).</summary>
        public double Compare(ReadOnlySpan<byte> distorted, CancellationToken cancellationToken = default)
        {
            if (distorted.Length < (long)Width * Height * Stride)
            {
                throw new ArgumentException("Images must be at least 8x8 and match the declared dimensions.");
            }

            if (!TryEnter())
            {
                throw new ObjectDisposedException(nameof(PreparedReference));
            }

            try
            {
                return CompareEntered(distorted, cancellationToken);
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Registers a comparison about to start. While one is registered, <see cref="Dispose"/> keeps the planes out of the pool.
        /// False once disposed. Pair every success with <see cref="Exit"/>.
        /// </summary>
        internal bool TryEnter()
        {
            lock (_useGate)
            {
                if (_disposed)
                {
                    return false;
                }

                _activeComparisons++;
                return true;
            }
        }

        internal void Exit()
        {
            Backdrop[]? release = null;
            lock (_useGate)
            {
                if (--_activeComparisons == 0 && _disposed)
                {
                    release = _backdrops;
                    _backdrops = null;
                }
            }

            ReturnBackdrops(release);
        }

        /// <summary>Like <see cref="Compare"/> for a caller that already holds a <see cref="TryEnter"/> registration.</summary>
        internal double CompareEntered(ReadOnlySpan<byte> distorted, CancellationToken cancellationToken)
        {
            if (distorted.Length < (long)Width * Height * Stride)
            {
                throw new ArgumentException("Images must be at least 8x8 and match the declared dimensions.");
            }

            var score = double.MaxValue;
            foreach (var backdrop in _backdrops!)
            {
                score = Math.Min(score, CompareBackdrop(backdrop, distorted, Width, Height, Channels, Stride, cancellationToken));
            }

            return score;
        }
    }

    /// <summary>Reference pyramid for one alpha backdrop.</summary>
    internal sealed record Backdrop(float Value, ReferenceScale[] Scales);

    /// <summary>One pyramid level of the reference: XYB planes plus their blurred mean and blurred square.</summary>
    internal sealed record ReferenceScale(int Width, int Height, float[][] Xyb, float[][] Mu, float[][] Sigma);

    private static Backdrop PrepareBackdrop(ReadOnlySpan<byte> reference, int width, int height, int channels, int stride, float backdrop, bool pooled, CancellationToken token)
    {
        var lin = ToLinearPlanes(reference, width, height, channels, stride, backdrop, pooled);
        var scales = new List<ReferenceScale>(NumScales);
        int w = width, h = height, gateW = width, gateH = height;

        // One blur scratch plane serves every channel and every (smaller) scale; it never outlives this call, so it is always pooled.
        var tmp = ScratchPool<float>.Rent(width * height);
        try
        {
            for (var scale = 0; scale < NumScales; scale++)
            {
                token.ThrowIfCancellationRequested();
                if (gateW < MinDimension || gateH < MinDimension)
                {
                    // Nothing is kept for this level, so its planes go straight back.
                    if (pooled)
                    {
                        ReturnPlanes(lin);
                    }

                    break;
                }

                // The last level has no successor, so skip the downsample that would only be thrown away.
                int nextW = 0, nextH = 0;
                var next = scale + 1 < NumScales ? Downsample(lin, w, h, out nextW, out nextH, pooled) : null;

                ToXyb(lin, w * h);

                var pixels = w * h;
                var mu = new float[3][];
                var sigma = new float[3][];
                for (var c = 0; c < 3; c++)
                {
                    mu[c] = Rent(pixels, pooled);
                    sigma[c] = Rent(pixels, pooled);
                    Blur(lin[c], mu[c], tmp, w, h);
                    BlurProduct(lin[c], lin[c], sigma[c], tmp, w, h);
                }

                scales.Add(new ReferenceScale(w, h, lin, mu, sigma));

                if (next is null)
                {
                    break;
                }

                lin = next;
                gateW = w;
                gateH = h;
                w = nextW;
                h = nextH;
            }
        }
        finally
        {
            ScratchPool<float>.Return(tmp);
        }

        return new Backdrop(backdrop, scales.ToArray());
    }

    private static float[] Rent(int length, bool pooled) => pooled ? ScratchPool<float>.Rent(length) : new float[length];

    private static void ReturnPlanes(float[][] planes)
    {
        foreach (var plane in planes)
        {
            ScratchPool<float>.Return(plane);
        }
    }

    private static double CompareBackdrop(Backdrop reference, ReadOnlySpan<byte> distorted, int width, int height, int channels, int stride, CancellationToken token)
    {
        // Every plane here is private to this call, so all of them are borrowed and given back (even when cancelled).
        float[][]? lin2 = ToLinearPlanes(distorted, width, height, channels, stride, reference.Value, pooled: true);
        var scales = new (double[] Ssim, double[] Edge)[NumScales];
        var scaleCount = 0;

        // Four working planes sized for the largest scale; every channel and every smaller scale reuses their prefix.
        var first = reference.Scales[0];
        Workspace? work = null;
        try
        {
            work = new Workspace(first.Width * first.Height);

            foreach (var level in reference.Scales)
            {
                token.ThrowIfCancellationRequested();
                var next2 = scaleCount + 1 < reference.Scales.Length ? Downsample(lin2!, level.Width, level.Height, out _, out _, pooled: true) : null;
                ToXyb(lin2!, level.Width * level.Height);

                scales[scaleCount++] = ComputeScale(level, lin2!, work, token);

                ReturnPlanes(lin2!);
                lin2 = next2;
            }
        }
        finally
        {
            if (lin2 is not null)
            {
                ReturnPlanes(lin2);
            }

            work?.Dispose();
        }

        return FinalScore(scales, scaleCount);
    }

    /// <summary>
    /// Compares two images once, without keeping a reference pyramid: both are walked down the scales in lockstep, so only the
    /// current scale's planes (plus the next, quarter-size one) exist at any time. Building a <see cref="PreparedReference"/>
    /// for a single comparison held every scale's XYB, mean and second-moment planes (~9 planes per scale) while the comparison
    /// rented its own on top; this peaks at about a third less and returns each scale's planes as soon as it is scored.
    /// Produces exactly the score <c>Prepare(...).Compare(...)</c> does.
    /// </summary>
    private static double CompareOnce(ReadOnlySpan<byte> reference, ReadOnlySpan<byte> distorted, int width, int height, int channels, int stride, float backdrop, CancellationToken token)
    {
        float[][]? lin1 = ToLinearPlanes(reference, width, height, channels, stride, backdrop, pooled: true);
        float[][]? lin2 = null;
        var scales = new (double[] Ssim, double[] Edge)[NumScales];
        var scaleCount = 0;
        Workspace? work = null;
        try
        {
            lin2 = ToLinearPlanes(distorted, width, height, channels, stride, backdrop, pooled: true);
            work = new Workspace(width * height, withReference: true);

            int w = width, h = height, gateW = width, gateH = height;
            for (var scale = 0; scale < NumScales; scale++)
            {
                token.ThrowIfCancellationRequested();
                if (gateW < MinDimension || gateH < MinDimension)
                {
                    break;
                }

                // The last level has no successor, so skip the downsample that would only be thrown away.
                int nextW = 0, nextH = 0;
                float[][]? next1 = null, next2 = null;
                if (scale + 1 < NumScales)
                {
                    next1 = Downsample(lin1!, w, h, out nextW, out nextH, pooled: true);
                    next2 = Downsample(lin2!, w, h, out _, out _, pooled: true);
                }

                ToXyb(lin1!, w * h);
                ToXyb(lin2!, w * h);
                scales[scaleCount++] = ComputeScale(w, h, lin1!, lin2!, work, token);

                // Hand over to the next level before returning this one, so a failure never returns the same planes twice.
                var done1 = lin1;
                var done2 = lin2;
                lin1 = next1;
                lin2 = next2;
                ReturnPlanes(done1!);
                ReturnPlanes(done2!);

                if (next1 is null)
                {
                    break;
                }

                gateW = w;
                gateH = h;
                w = nextW;
                h = nextH;
            }
        }
        finally
        {
            if (lin1 is not null)
            {
                ReturnPlanes(lin1);
            }

            if (lin2 is not null)
            {
                ReturnPlanes(lin2);
            }

            work?.Dispose();
        }

        return FinalScore(scales, scaleCount);
    }

    /// <summary>Scratch planes for one scale's comparison. Contents are undefined between uses.</summary>
    private sealed class Workspace : IDisposable
    {
        /// <param name="withReference">Also borrow planes for the reference's own blurred mean and second moment (one-shot comparisons).</param>
        public Workspace(int pixels, bool withReference = false)
        {
            Tmp = ScratchPool<float>.Rent(pixels);
            Mu2 = ScratchPool<float>.Rent(pixels);
            S22 = ScratchPool<float>.Rent(pixels);
            S12 = ScratchPool<float>.Rent(pixels);
            if (withReference)
            {
                Mu1 = ScratchPool<float>.Rent(pixels);
                S11 = ScratchPool<float>.Rent(pixels);
            }
        }

        public float[] Tmp { get; }

        public float[] Mu2 { get; }

        public float[] S22 { get; }

        public float[] S12 { get; }

        public float[]? Mu1 { get; }

        public float[]? S11 { get; }

        public void Dispose()
        {
            ScratchPool<float>.Return(Tmp);
            ScratchPool<float>.Return(Mu2);
            ScratchPool<float>.Return(S22);
            ScratchPool<float>.Return(S12);
            ScratchPool<float>.Return(Mu1);
            ScratchPool<float>.Return(S11);
        }
    }

    private static (double[] Ssim, double[] Edge) ComputeScale(ReferenceScale reference, float[][] xyb2, Workspace work, CancellationToken token)
    {
        var w = reference.Width;
        var h = reference.Height;
        var perChannel = new (double S0, double S1, double[] Edge)[3];

        // Channels run one after another over a single set of scratch planes (peak memory = one channel's worth);
        // the blur itself is parallel across rows for large planes, so cores stay busy.
        for (var c = 0; c < 3; c++)
        {
            token.ThrowIfCancellationRequested();
            var b = xyb2[c];
            Blur(b, work.Mu2, work.Tmp, w, h);
            BlurProduct(b, b, work.S22, work.Tmp, w, h);
            BlurProduct(reference.Xyb[c], b, work.S12, work.Tmp, w, h);
            perChannel[c] = AccumulateChannel(reference.Xyb[c], b, reference.Mu[c], work.Mu2, reference.Sigma[c], work.S22, work.S12, w * h);
        }

        return Summarise(perChannel, w * h);
    }

    /// <summary>
    /// Lockstep version of <see cref="ComputeScale(ReferenceScale, float[][], Workspace, CancellationToken)"/> for a one-shot
    /// comparison: the reference's mean and second moment are blurred here, one channel at a time, instead of coming from a pyramid.
    /// </summary>
    private static (double[] Ssim, double[] Edge) ComputeScale(int w, int h, float[][] xyb1, float[][] xyb2, Workspace work, CancellationToken token)
    {
        var perChannel = new (double S0, double S1, double[] Edge)[3];
        var mu1 = work.Mu1!;
        var s11 = work.S11!;

        for (var c = 0; c < 3; c++)
        {
            token.ThrowIfCancellationRequested();
            var a = xyb1[c];
            var b = xyb2[c];
            Blur(a, mu1, work.Tmp, w, h);
            BlurProduct(a, a, s11, work.Tmp, w, h);
            Blur(b, work.Mu2, work.Tmp, w, h);
            BlurProduct(b, b, work.S22, work.Tmp, w, h);
            BlurProduct(a, b, work.S12, work.Tmp, w, h);
            perChannel[c] = AccumulateChannel(a, b, mu1, work.Mu2, s11, work.S22, work.S12, w * h);
        }

        return Summarise(perChannel, w * h);
    }

    // Sums are accumulated per fixed-size block and added in order, so the result does not depend on thread scheduling.
    private const int BlockPixels = 64 * 1024;

    private static (double S0, double S1, double[] Edge) AccumulateChannel(float[] a, float[] b, float[] mu1, float[] mu2, float[] s11, float[] s22, float[] s12, int pixels)
    {
        var blocks = (pixels + BlockPixels - 1) / BlockPixels;
        var partial = new double[blocks * 6];
        ForBlocks(blocks, block =>
        {
            var start = block * BlockPixels;
            AccumulateBlock(a, b, mu1, mu2, s11, s22, s12, start, Math.Min(pixels, start + BlockPixels), partial.AsSpan(block * 6, 6));
        });

        var total = new double[6];
        for (var i = 0; i < partial.Length; i++)
        {
            total[i % 6] += partial[i];
        }

        return (total[0], total[1], total[2..]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void AccumulateBlock(float[] a, float[] b, float[] mu1, float[] mu2, float[] s11, float[] s22, float[] s12, int start, int end, Span<double> sums)
    {
        var lanes = Vector<float>.Count;
        var i = start;
        double d1 = 0, d4 = 0, artifact1 = 0, artifact4 = 0, lost1 = 0, lost4 = 0;

        if (Vector.IsHardwareAccelerated && end - start >= lanes)
        {
            var one = Vector<float>.One;
            var two = new Vector<float>(2f);
            var c2 = new Vector<float>(C2);
            Vector<double> vd1 = default, vd4 = default, va1 = default, va4 = default, vl1 = default, vl4 = default;
            for (; i <= end - lanes; i += lanes)
            {
                var m1 = new Vector<float>(mu1, i);
                var m2 = new Vector<float>(mu2, i);
                var dm = m1 - m2;
                var numM = one - dm * dm;
                var numS = two * (new Vector<float>(s12, i) - m1 * m2) + c2;
                var denS = (new Vector<float>(s11, i) - m1 * m1) + (new Vector<float>(s22, i) - m2 * m2) + c2;
                AddPowers(Vector.Max(Vector<float>.Zero, one - numM * numS / denS), ref vd1, ref vd4);

                // (|b - m2| - |a - m1|) / (1 + |a - m1|) is num / den - 1 without losing digits to the ones cancelling out.
                var errorB = Vector.Abs(new Vector<float>(b, i) - m2);
                var errorA = Vector.Abs(new Vector<float>(a, i) - m1);
                var ratio = (errorB - errorA) / (one + errorA);
                AddPowers(Vector.Max(ratio, Vector<float>.Zero), ref va1, ref va4);
                AddPowers(Vector.Max(-ratio, Vector<float>.Zero), ref vl1, ref vl4);
            }

            d1 = Vector.Sum(vd1);
            d4 = Vector.Sum(vd4);
            artifact1 = Vector.Sum(va1);
            artifact4 = Vector.Sum(va4);
            lost1 = Vector.Sum(vl1);
            lost4 = Vector.Sum(vl4);
        }

        for (; i < end; i++)
        {
            var m1 = mu1[i];
            var m2 = mu2[i];
            var dm = m1 - m2;
            var numM = 1.0f - dm * dm;
            var numS = 2.0f * (s12[i] - m1 * m2) + C2;
            var denS = (s11[i] - m1 * m1) + (s22[i] - m2 * m2) + C2;
            var d = Math.Max(0.0, 1.0 - (double)(numM * numS / denS));
            d1 += d;
            d4 += Pow4(d);

            var num = 1.0 + Math.Abs(b[i] - m2);
            var den = 1.0 + Math.Abs(a[i] - m1);
            var ratio = num / den - 1.0;
            var artifact = Math.Max(ratio, 0.0);
            var lost = Math.Max(-ratio, 0.0);
            artifact1 += artifact;
            artifact4 += Pow4(artifact);
            lost1 += lost;
            lost4 += Pow4(lost);
        }

        sums[0] = d1;
        sums[1] = d4;
        sums[2] = artifact1;
        sums[3] = artifact4;
        sums[4] = lost1;
        sums[5] = lost4;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AddPowers(Vector<float> value, ref Vector<double> sum, ref Vector<double> sum4)
    {
        Vector.Widen(value, out var low, out var high);
        sum += low + high;
        low *= low;
        high *= high;
        sum4 += low * low + high * high;
    }

    /// <summary>Runs <paramref name="body"/> for every block, on the calling thread when there is only one.</summary>
    private static void ForBlocks(int blocks, Action<int> body)
    {
        if (blocks <= 1)
        {
            if (blocks == 1)
            {
                body(0);
            }

            return;
        }

        Parallel.For(0, blocks, body);
    }

    private static (double[] Ssim, double[] Edge) Summarise((double S0, double S1, double[] Edge)[] perChannel, int pixels)
    {
        var ssim = new double[6];
        var edge = new double[12];
        var inv = 1.0 / pixels;
        for (var c = 0; c < 3; c++)
        {
            var (s0, s1, e) = perChannel[c];
            ssim[c * 2] = inv * s0;
            ssim[c * 2 + 1] = Math.Sqrt(Math.Sqrt(inv * s1));
            edge[c * 4] = inv * e[0];
            edge[c * 4 + 1] = Math.Sqrt(Math.Sqrt(inv * e[1]));
            edge[c * 4 + 2] = inv * e[2];
            edge[c * 4 + 3] = Math.Sqrt(Math.Sqrt(inv * e[3]));
        }

        return (ssim, edge);
    }

    private static double FinalScore((double[] Ssim, double[] Edge)[] scales, int count)
    {
        double ssim = 0;
        var i = 0;
        for (var c = 0; c < 3; c++)
        {
            for (var s = 0; s < count; s++)
            {
                for (var n = 0; n < 2; n++)
                {
                    ssim += Weights[i++] * Math.Abs(scales[s].Ssim[c * 2 + n]);
                    ssim += Weights[i++] * Math.Abs(scales[s].Edge[c * 4 + n]);
                    ssim += Weights[i++] * Math.Abs(scales[s].Edge[c * 4 + n + 2]);
                }
            }

            // Like the reference, a short pyramid keeps consuming weights contiguously (no skipping).
        }

        ssim *= 0.9562382616834844;
        ssim = 2.326765642916932 * ssim - 0.020884521182843837 * ssim * ssim + 6.248496625763138e-05 * ssim * ssim * ssim;
        return ssim > 0 ? 100.0 - 10.0 * Math.Pow(ssim, 0.6276336467831387) : 100.0;
    }

    private static double Pow4(double x)
    {
        x *= x;
        return x * x;
    }

    // ---- colour ------------------------------------------------------------------------------------------

    /// <param name="stride">Bytes per pixel in <paramref name="pixels"/>. With <paramref name="channels"/> = 3 and stride 4 the alpha byte is ignored.</param>
    private static float[][] ToLinearPlanes(ReadOnlySpan<byte> pixels, int width, int height, int channels, int stride, float backdrop, bool pooled)
    {
        var count = width * height;
        var planes = new[] { Rent(count, pooled), Rent(count, pooled), Rent(count, pooled) };

        if (channels == 3)
        {
            OpaqueToLinear(pixels, count, stride, planes[0], planes[1], planes[2]);
            return planes;
        }

        for (var i = 0; i < count; i++)
        {
            var o = i * 4;
            var alpha = pixels[o + 3] / 255f;
            var inverse = (1f - alpha) * backdrop;
            planes[0][i] = EncodedToLinear(alpha * (pixels[o] / 255f) + inverse);
            planes[1][i] = EncodedToLinear(alpha * (pixels[o + 1] / 255f) + inverse);
            planes[2][i] = EncodedToLinear(alpha * (pixels[o + 2] / 255f) + inverse);
        }

        return planes;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void OpaqueToLinear(ReadOnlySpan<byte> pixels, int count, int stride, float[] red, float[] green, float[] blue)
    {
        // The table has one entry per byte value and the slice covers every pixel, so neither lookup needs a range check.
        ref var lut = ref MemoryMarshal.GetArrayDataReference(SrgbToLinear);
        ref var source = ref MemoryMarshal.GetReference(pixels[..(count * stride)]);
        var r = red.AsSpan(0, count);
        var g = green.AsSpan(0, count);
        var b = blue.AsSpan(0, count);
        for (var i = 0; i < r.Length; i++)
        {
            ref var pixel = ref Unsafe.Add(ref source, (nint)i * stride);
            r[i] = Unsafe.Add(ref lut, (nint)pixel);
            g[i] = Unsafe.Add(ref lut, (nint)Unsafe.Add(ref pixel, 1));
            b[i] = Unsafe.Add(ref lut, (nint)Unsafe.Add(ref pixel, 2));
        }
    }

    private static float EncodedToLinear(float v)
    {
        v = Math.Clamp(v, 0f, 1f);
        return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    }

    private static float[] BuildSrgbLut()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            lut[i] = EncodedToLinear(i / 255f);
        }

        return lut;
    }

    private const double M00 = 0.30, M01 = 1.0 - 0.078 - 0.30, M02 = 0.078;
    private const double M10 = 0.23, M11 = 1.0 - 0.078 - 0.23, M12 = 0.078;
    private const double M20 = 0.24342268924547819, M21 = 0.20476744424496821, M22 = 1.0 - M20 - M21;
    private const double OpsinBias = 0.0037930732552754493;

    private static void ToXyb(float[][] planes, int count)
        => ForBlocks((count + BlockPixels - 1) / BlockPixels, block =>
        {
            var start = block * BlockPixels;
            ToXybBlock(planes[0], planes[1], planes[2], start, Math.Min(count, start + BlockPixels));
        });

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ToXybBlock(float[] rP, float[] gP, float[] bP, int start, int end)
    {
        var negCbrtBias = -Math.Cbrt(OpsinBias);
        var lanes = Vector<float>.Count;
        var i = start;

        if (Vector.IsHardwareAccelerated)
        {
            Vector<float> m00 = new((float)M00), m01 = new((float)M01), m02 = new((float)M02);
            Vector<float> m10 = new((float)M10), m11 = new((float)M11), m12 = new((float)M12);
            Vector<float> m20 = new((float)M20), m21 = new((float)M21), m22 = new((float)M22);
            Vector<float> bias = new((float)OpsinBias), offset = new((float)negCbrtBias);
            Vector<float> half = new(0.5f), seven = new(7f), xOffset = new(0.42f), yOffset = new(0.01f), bOffset = new(0.55f);

            for (; i <= end - lanes; i += lanes)
            {
                var r = new Vector<float>(rP, i);
                var g = new Vector<float>(gP, i);
                var b = new Vector<float>(bP, i);
                var l = Cbrt(m00 * r + m01 * g + m02 * b + bias);
                var m = Cbrt(m10 * r + m11 * g + m12 * b + bias);
                var s = Cbrt(m20 * r + m21 * g + m22 * b + bias);
                var y = half * (l + m) + offset;
                (seven * (l - m) + xOffset).CopyTo(rP, i);
                (y + yOffset).CopyTo(gP, i);
                (s + offset - y + bOffset).CopyTo(bP, i);
            }
        }

        for (; i < end; i++)
        {
            double r = rP[i], g = gP[i], b = bP[i];
            var l = Math.Cbrt(Math.Max(M00 * r + M01 * g + M02 * b + OpsinBias, 0.0)) + negCbrtBias;
            var m = Math.Cbrt(Math.Max(M10 * r + M11 * g + M12 * b + OpsinBias, 0.0)) + negCbrtBias;
            var s = Math.Cbrt(Math.Max(M20 * r + M21 * g + M22 * b + OpsinBias, 0.0)) + negCbrtBias;
            var x = 0.5 * (l - m);
            var y = 0.5 * (l + m);
            rP[i] = (float)(x * 14.0 + 0.42);
            gP[i] = (float)(y + 0.01);
            bP[i] = (float)((s - y) + 0.55);
        }
    }

    /// <summary>
    /// Cube root of positive values: dividing the bit pattern by three divides the exponent (within ~5%), then two Halley
    /// steps, each of which triples the number of correct digits, reach single precision.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<float> Cbrt(Vector<float> value)
    {
        var third = Vector.ConvertToInt32(Vector.ConvertToSingle(Vector.AsVectorInt32(value)) * new Vector<float>(1f / 3f));
        var root = Vector.AsVectorSingle(third + new Vector<int>(709_921_077));
        for (var step = 0; step < 2; step++)
        {
            var cube = root * root * root;
            root *= (cube + value + value) / (cube + cube + value);
        }

        return root;
    }

    private static float[][] Downsample(float[][] planes, int width, int height, out int newWidth, out int newHeight, bool pooled)
    {
        newWidth = (width + 1) / 2;
        newHeight = (height + 1) / 2;
        var nw = newWidth;
        var nh = newHeight;
        var result = new[] { Rent(nw * nh, pooled), Rent(nw * nh, pooled), Rent(nw * nh, pooled) };

        for (var c = 0; c < 3; c++)
        {
            var src = planes[c];
            var dst = result[c];
            const int rowsPerBlock = 32;
            ForBlocks((nh + rowsPerBlock - 1) / rowsPerBlock, block =>
                DownsampleRows(src, dst, width, height, nw, block * rowsPerBlock, Math.Min(nh, (block + 1) * rowsPerBlock)));
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void DownsampleRows(float[] src, float[] dst, int width, int height, int nw, int yStart, int yEnd)
    {
        for (var y = yStart; y < yEnd; y++)
        {
            var top = src.AsSpan(Math.Min(2 * y, height - 1) * width, width);
            var bottom = src.AsSpan(Math.Min(2 * y + 1, height - 1) * width, width);
            var row = dst.AsSpan(y * nw, nw);
            var pairs = width / 2;
            for (var x = 0; x < pairs; x++)
            {
                row[x] = (top[2 * x] + top[2 * x + 1] + bottom[2 * x] + bottom[2 * x + 1]) * 0.25f;
            }

            if (pairs < nw)
            {
                // Odd width: the last column is repeated.
                row[pairs] = (top[width - 1] + top[width - 1] + bottom[width - 1] + bottom[width - 1]) * 0.25f;
            }
        }
    }

    // ---- blur --------------------------------------------------------------------------------------------

    private static void BlurProduct(float[] a, float[] b, float[] destination, float[] scratch, int w, int h)
        => BlurCore(a, b, destination, scratch, w, h);

    private static void Blur(float[] source, float[] destination, float[] scratch, int w, int h)
        => BlurCore(source, null, destination, scratch, w, h);

    // Below this the thread hand-off costs more than the blur saves.
    private const int ParallelBlurPixels = 64 * 1024;

    // Blurs `source`, or the product source * factor when a factor is given.
    private static void BlurCore(float[] source, float[]? factor, float[] destination, float[] scratch, int w, int h)
    {
        if ((long)w * h >= ParallelBlurPixels)
        {
            const int rowsPerBlock = 32;
            var blocks = (h + rowsPerBlock - 1) / rowsPerBlock;
            Parallel.For(0, blocks, block => BlurHorizontal(source, factor, scratch, w, block * rowsPerBlock, Math.Min(h, (block + 1) * rowsPerBlock)));
            Parallel.For(0, blocks, block => BlurVertical(scratch, destination, w, h, block * rowsPerBlock, Math.Min(h, (block + 1) * rowsPerBlock)));
            return;
        }

        BlurHorizontal(source, factor, scratch, w, 0, h);
        BlurVertical(scratch, destination, w, h, 0, h);
    }

    // Horizontal pass (zero padded) over rows [yStart, yEnd).
    private static void BlurHorizontal(float[] source, float[]? factor, float[] scratch, int w, int yStart, int yEnd)
    {
        // The row to filter sits between zeros, so every column uses the same nine taps.
        var padded = ArrayPool<float>.Shared.Rent(w + 2 * KernelRadius);
        try
        {
            BlurHorizontalRows(source, factor, scratch, padded, w, yStart, yEnd);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(padded);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlurHorizontalRows(float[] source, float[]? factor, float[] scratch, float[] padded, int w, int yStart, int yEnd)
    {
        const int r = KernelRadius;
        var lanes = Vector<float>.Count;
        // The kernel is symmetric, so equidistant taps share a multiplication.
        float k0 = Kernel[r], k1 = Kernel[r + 1], k2 = Kernel[r + 2], k3 = Kernel[r + 3], k4 = Kernel[r + 4];
        Vector<float> v0 = new(k0), v1 = new(k1), v2 = new(k2), v3 = new(k3), v4 = new(k4);
        Array.Clear(padded, 0, r);
        Array.Clear(padded, r + w, r);

        for (var y = yStart; y < yEnd; y++)
        {
            var row = y * w;
            if (factor is null)
            {
                Array.Copy(source, row, padded, r, w);
            }
            else
            {
                var i = 0;
                for (; i <= w - lanes; i += lanes)
                {
                    (new Vector<float>(source, row + i) * new Vector<float>(factor, row + i)).CopyTo(padded, r + i);
                }

                for (; i < w; i++)
                {
                    padded[r + i] = source[row + i] * factor[row + i];
                }
            }

            var x = 0;
            for (; x <= w - lanes; x += lanes)
            {
                var c = x + r;
                var sum = v0 * new Vector<float>(padded, c)
                    + v1 * (new Vector<float>(padded, c - 1) + new Vector<float>(padded, c + 1))
                    + v2 * (new Vector<float>(padded, c - 2) + new Vector<float>(padded, c + 2))
                    + v3 * (new Vector<float>(padded, c - 3) + new Vector<float>(padded, c + 3))
                    + v4 * (new Vector<float>(padded, c - 4) + new Vector<float>(padded, c + 4));
                sum.CopyTo(scratch, row + x);
            }

            for (; x < w; x++)
            {
                var c = x + r;
                scratch[row + x] = k0 * padded[c]
                    + k1 * (padded[c - 1] + padded[c + 1])
                    + k2 * (padded[c - 2] + padded[c + 2])
                    + k3 * (padded[c - 3] + padded[c + 3])
                    + k4 * (padded[c - 4] + padded[c + 4]);
            }
        }
    }

    // Vertical pass, row-vectorised, writing rows [yStart, yEnd) of the destination. Rows outside the image count as zero.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void BlurVertical(float[] scratch, float[] destination, int w, int h, int yStart, int yEnd)
    {
        var k = Kernel;
        const int r = KernelRadius;
        var lanes = Vector<float>.Count;
        Vector<float> v0 = new(k[r]), v1 = new(k[r + 1]), v2 = new(k[r + 2]), v3 = new(k[r + 3]), v4 = new(k[r + 4]);
        for (var y = yStart; y < yEnd; y++)
        {
            var from = Math.Max(0, y - r);
            var to = Math.Min(h - 1, y + r);
            var interior = y >= r && y < h - r;
            var outRow = y * w;
            var x = 0;
            for (; x <= w - lanes; x += lanes)
            {
                Vector<float> acc;
                var c = outRow + x;
                if (interior)
                {
                    acc = v0 * new Vector<float>(scratch, c)
                        + v1 * (new Vector<float>(scratch, c - w) + new Vector<float>(scratch, c + w))
                        + v2 * (new Vector<float>(scratch, c - 2 * w) + new Vector<float>(scratch, c + 2 * w))
                        + v3 * (new Vector<float>(scratch, c - 3 * w) + new Vector<float>(scratch, c + 3 * w))
                        + v4 * (new Vector<float>(scratch, c - 4 * w) + new Vector<float>(scratch, c + 4 * w));
                }
                else
                {
                    acc = Vector<float>.Zero;
                    for (var yy = from; yy <= to; yy++)
                    {
                        acc += k[yy - y + r] * new Vector<float>(scratch, yy * w + x);
                    }
                }

                acc.CopyTo(destination, c);
            }

            for (; x < w; x++)
            {
                float sum = 0;
                for (var yy = from; yy <= to; yy++)
                {
                    sum += k[yy - y + r] * scratch[yy * w + x];
                }

                destination[outRow + x] = sum;
            }
        }
    }

    /// <summary>Evaluates libjxl's recursive Gaussian (sigma 1.5) on an impulse to recover its FIR kernel.</summary>
    private static float[] BuildKernel()
    {
        const double sigma = 1.5;
        var radius = Math.Round(3.2795 * sigma + 0.2546, MidpointRounding.AwayFromZero);
        var pi2r = Math.PI / (2.0 * radius);
        double[] omega = { pi2r, 3.0 * pi2r, 5.0 * pi2r };

        var p1 = 1.0 / Math.Tan(0.5 * omega[0]);
        var p3 = -1.0 / Math.Tan(0.5 * omega[1]);
        var p5 = 1.0 / Math.Tan(0.5 * omega[2]);
        var r1 = p1 * p1 / Math.Sin(omega[0]);
        var r3 = -p3 * p3 / Math.Sin(omega[1]);
        var r5 = p5 * p5 / Math.Sin(omega[2]);

        var negHalfSigma2 = -0.5 * sigma * sigma;
        var recipRadius = 1.0 / radius;
        var rho = new double[3];
        for (var i = 0; i < 3; i++)
        {
            rho[i] = Math.Exp(negHalfSigma2 * omega[i] * omega[i]) * recipRadius;
        }

        var d13 = p1 * r3 - r1 * p3;
        var d35 = p3 * r5 - r3 * p5;
        var d51 = p5 * r1 - r5 * p1;
        var recipD13 = 1.0 / d13;
        var zeta15 = d35 * recipD13;
        var zeta35 = d51 * recipD13;

        double[] a = { p1, p3, p5, r1, r3, r5, zeta15, zeta35, 1.0 };
        double[] t =
        {
            a[4] * a[8] - a[5] * a[7], a[2] * a[7] - a[1] * a[8], a[1] * a[5] - a[2] * a[4],
            a[5] * a[6] - a[3] * a[8], a[0] * a[8] - a[2] * a[6], a[2] * a[3] - a[0] * a[5],
            a[3] * a[7] - a[4] * a[6], a[1] * a[6] - a[0] * a[7], a[0] * a[4] - a[1] * a[3]
        };
        var det = a[0] * t[0] + a[1] * t[3] + a[2] * t[6];
        var idet = 1.0 / det;
        for (var i = 0; i < 9; i++)
        {
            a[i] = t[i] * idet;
        }

        double[] gamma = { 1.0, radius * radius - sigma * sigma, zeta15 * rho[0] + zeta35 * rho[1] + rho[2] };
        var n2 = new double[3];
        var d1 = new double[3];
        for (var i = 0; i < 3; i++)
        {
            var beta = a[i * 3] * gamma[0] + a[i * 3 + 1] * gamma[1] + a[i * 3 + 2] * gamma[2];
            n2[i] = -beta * Math.Cos(omega[i] * (radius + 1.0));
            d1[i] = -2.0 * Math.Cos(omega[i]);
        }

        const int length = 41;
        var impulse = new double[length];
        impulse[length / 2] = 1.0;
        var response = new double[length];
        var n = (int)radius;
        for (var i = 0; i < 3; i++)
        {
            double y1 = 0, y2 = 0;
            for (var pos = -n + 1; pos < length; pos++)
            {
                var left = pos - n - 1;
                var right = pos + n - 1;
                var sum = (left >= 0 ? impulse[left] : 0.0) + (right < length ? impulse[right] : 0.0);
                var y = n2[i] * sum - d1[i] * y1 - y2;
                y2 = y1;
                y1 = y;
                if (pos >= 0)
                {
                    response[pos] += y;
                }
            }
        }

        // Support is exactly [-(radius-1), radius-1]; keep radius 4 => 9 taps.
        var kernel = new float[2 * KernelRadius + 1];
        var centre = length / 2;
        for (var i = 0; i < kernel.Length; i++)
        {
            kernel[i] = (float)response[centre - KernelRadius + i];
        }

        return kernel;
    }
}
