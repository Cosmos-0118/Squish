using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Squish.Core.Shared;

namespace Squish.Core.Imaging;

/// <summary>An encoded candidate together with the quality setting and perceptual score that produced it.</summary>
internal sealed record EncodedCandidate(FilePath File, int Quality, double Score)
{
    /// <summary>Which encoder produced the file, for the result description.</summary>
    public string? Encoder { get; init; }
}

/// <summary>
/// Finds the <em>lowest</em> quality setting whose output still meets a perceptual target. Quality-to-score is
/// (nearly) monotonic for every codec we drive, so a search needs only a handful of evaluations instead of a fixed,
/// content-blind quality number.
/// </summary>
/// <remarks>
/// The search is score-aware rather than a blind bisection: the distortion <c>100 - score</c> follows a power law of
/// the quantiser, so <c>ln(100 - score)</c> is close to linear in quality (measured: ~0.03 per quality step for JPEG
/// between q40 and q95). Each probe is therefore placed where an interpolation of the scores measured so far predicts
/// the target to be crossed (regula falsi in that log-distortion space; extrapolation along the measured slope until
/// the target has been bracketed). A projection step in the spirit of Oliveira &amp; Takahashi's ITP method keeps every
/// probe inside the range from which plain bisection could still finish within the iteration budget, so a badly
/// predicted probe can never make the search worse than bisection would have been. The result is the same lowest
/// passing quality, found in roughly half the evaluations.
/// </remarks>
internal static class LossySearch
{
    // ln-distortion rise per quality step when no slope has been measured yet (see the remarks); clamped when estimated.
    internal const double PriorSlope = 0.03;
    private const double MinSlope = 0.012;
    private const double MaxSlope = 0.12;

    /// <summary>
    /// Evaluates <paramref name="evaluate"/> over [<paramref name="lowest"/>, <paramref name="highest"/>].
    /// The callback encodes at the given quality and returns the score (or null when encoding failed).
    /// <paramref name="maxIterations"/> bounds the evaluations after the first bracket has been established.
    /// </summary>
    /// <param name="startHint">
    /// Where the answer usually lies. The search then starts there instead of at the ceiling, which nearly always passes and
    /// is the most expensive encode of all; the ceiling is only tried when qualities near the hint miss the target.
    /// </param>
    /// <param name="tolerance">
    /// Stop as soon as a passing score is within this many points above the target: the last quality step or two is worth
    /// about a percent of the file, and costs one or two more encodes to pin down. 0 finds the exact lowest passing quality.
    /// </param>
    public static async Task<int?> FindLowestPassingAsync(
        int lowest,
        int highest,
        double targetScore,
        Func<int, CancellationToken, Task<double?>> evaluate,
        int maxIterations,
        CancellationToken token,
        int? startHint = null,
        double tolerance = 0)
    {
        if (lowest > highest)
        {
            return null;
        }

        var targetDistortion = Distortion(targetScore);

        // Invariant: `pass` meets the target, `fail` (when it really was measured) does not, and the answer lies in (fail, pass].
        var fail = lowest - 1;                 // virtual until a probe fails: nothing below `lowest` is ever evaluated
        var failDistortion = double.NaN;       // NaN: unknown (virtual, or the encode failed and gave no score)
        var measured = new List<(int Quality, double Distortion)>();
        var pass = highest + 1;                // no passing quality yet
        var passDistortion = double.NaN;
        var next = startHint is { } hint ? Math.Clamp(hint, lowest, highest) : highest;
        while (pass > highest)
        {
            token.ThrowIfCancellationRequested();
            var first = await evaluate(next, token).ConfigureAwait(false);
            if (first is { } firstScore)
            {
                measured.Add((next, Distortion(firstScore)));
                if (firstScore >= targetScore)
                {
                    if (firstScore - targetScore <= tolerance)
                    {
                        return next;
                    }

                    pass = next;
                    passDistortion = Distortion(firstScore);
                    break;
                }
            }

            // The ceiling must work at all, otherwise nothing in the window will.
            if (next == highest)
            {
                return null;
            }

            // The hint was too low: follow the distortion slope upwards once, then settle it at the ceiling.
            var predicted = first is { } missed && measured.Count == 1
                ? next + (int)Math.Ceiling((Distortion(missed) - targetDistortion) / PriorSlope) + 1
                : highest;
            fail = next;
            failDistortion = first is { } low ? Distortion(low) : double.NaN;
            next = Math.Clamp(predicted, next + 1, highest);
        }

        var budget = Math.Max(1, maxIterations);

        while (pass - fail > 1 && budget > 0)
        {
            token.ThrowIfCancellationRequested();

            next = ChooseNext(fail, failDistortion, pass, passDistortion, targetDistortion, measured, budget);
            budget--;

            var score = await evaluate(next, token).ConfigureAwait(false);
            if (score is { } value)
            {
                measured.Add((next, Distortion(value)));
            }

            if (score is { } passing && passing >= targetScore)
            {
                pass = next;
                passDistortion = Distortion(passing);
                if (passing - targetScore <= tolerance)
                {
                    break;
                }
            }
            else
            {
                fail = next;
                failDistortion = score is { } failing ? Distortion(failing) : double.NaN;
            }
        }

        return pass;
    }

    /// <summary>ln of the remaining distortion; the floor keeps near-perfect scores (and scores above 100) finite.</summary>
    internal static double Distortion(double score) => Math.Log(Math.Max(0.5, 100.0 - score));

    private static int ChooseNext(
        int fail,
        double failDistortion,
        int pass,
        double passDistortion,
        double targetDistortion,
        List<(int Quality, double Distortion)> measured,
        int budget)
    {
        var span = pass - fail;                // >= 2: there is at least one untested quality in between
        var middle = fail + span / 2;

        double estimate;
        if (!double.IsNaN(failDistortion) && failDistortion - passDistortion > 1e-9)
        {
            // Bracketed by real measurements: regula falsi on the (near-linear) log distortion.
            estimate = fail + (failDistortion - targetDistortion) / (failDistortion - passDistortion) * span;
        }
        else if (!double.IsNaN(failDistortion))
        {
            estimate = middle;                 // flat or inconsistent response: no information, fall back to bisection
        }
        else
        {
            // Only passing probes so far: extrapolate downwards along the slope they show (or the prior).
            estimate = pass - Math.Max(0, targetDistortion - passDistortion) / EstimateSlope(measured);
        }

        // The lowest passing quality is the first integer at or above the predicted crossing.
        var next = double.IsFinite(estimate) ? (int)Math.Ceiling(Math.Clamp(estimate, fail, pass) - 1e-6) : middle;

        // Keep the probe inside the window from which bisection could still finish within the budget: after it, the larger
        // side may be at most 2^(budget-1) wide. With budget to spare this leaves room to follow the interpolation; with
        // none it degenerates to the midpoint. A budget too small to bisect at all is left unconstrained.
        if (budget <= 30)
        {
            var reach = 1L << (budget - 1);
            if (span <= 2 * reach)
            {
                next = (int)Math.Clamp(next, Math.Max(fail + 1, pass - reach), Math.Min(pass - 1, fail + reach));
            }
        }

        return Math.Clamp(next, fail + 1, pass - 1);
    }

    /// <summary>Slope of ln-distortion per quality step, measured from the two lowest-quality points seen so far.</summary>
    private static double EstimateSlope(List<(int Quality, double Distortion)> measured)
    {
        if (measured.Count >= 2)
        {
            var ordered = measured.OrderBy(m => m.Quality).Take(2).ToArray();
            var dq = ordered[1].Quality - ordered[0].Quality;
            if (dq >= 2)
            {
                var slope = (ordered[0].Distortion - ordered[1].Distortion) / dq;
                if (double.IsFinite(slope))
                {
                    return Math.Clamp(slope, MinSlope, MaxSlope);
                }
            }
        }

        return PriorSlope;
    }
}

/// <summary>
/// Score and size of one picture against an encoder's quality setting, read off a few probes: ln(100 - score) and ln(size) are
/// close to linear in quality (see <see cref="LossySearch"/>), so two probes describe the range between and just around them.
/// </summary>
internal sealed class QualityCurve
{
    // Plausible fall of ln(100 - score) per quality step. JPEG measures 0.011 to 0.03 between q40 and q70.
    private const double MinSlope = 0.008;
    private const double MaxSlope = 0.06;

    // ln(size) per quality step when only one quality was measured.
    private const double PriorSizeSlope = 0.018;

    private readonly object _gate = new();
    private readonly SortedDictionary<int, (double Distortion, double LogSize)> _probes = new();

    public void Add(int quality, double score, long size)
    {
        lock (_gate)
        {
            _probes[quality] = (LossySearch.Distortion(score), Math.Log(Math.Max(1, size)));
        }
    }

    /// <summary>Quality steps from <paramref name="quality"/> to the nearest probe; 0 when nothing was measured.</summary>
    public int DistanceTo(int quality)
    {
        lock (_gate)
        {
            return _probes.Count == 0 ? 0 : _probes.Keys.Min(known => Math.Abs(known - quality));
        }
    }

    /// <summary>
    /// The lowest quality expected to reach <paramref name="score"/>, rounded towards better quality. Null when no probe
    /// succeeded or the ceiling was measured and falls well short.
    /// </summary>
    public int? QualityFor(double score, int lowest, int highest)
    {
        lock (_gate)
        {
            if (_probes.Count == 0)
            {
                return null;
            }

            var target = LossySearch.Distortion(score);
            var (anchor, slope, _) = Line(q => Math.Abs(_probes[q].Distortion - target));
            var wanted = anchor + (_probes[anchor].Distortion - target) / slope;
            if (wanted > highest && _probes.TryGetValue(highest, out var ceiling) && ceiling.Distortion > target + 0.05)
            {
                return null;
            }

            return (int)Math.Clamp(Math.Ceiling(wanted - 1e-6), lowest, highest);
        }
    }

    /// <summary>
    /// The quality expected to turn <paramref name="score"/> at <paramref name="quality"/> into <paramref name="wanted"/>, for a
    /// score measured on something else than the probes (the full picture): only the slope is taken from them.
    /// </summary>
    public int Shift(int quality, double score, double wanted)
    {
        lock (_gate)
        {
            var slope = _probes.Count == 0 ? LossySearch.PriorSlope : Line(q => Math.Abs(q - quality)).Slope;
            return quality + (int)Math.Ceiling((LossySearch.Distortion(score) - LossySearch.Distortion(wanted)) / slope - 1e-6);
        }
    }

    public double SizeAt(int quality)
    {
        lock (_gate)
        {
            if (_probes.Count == 0)
            {
                return double.MaxValue;
            }

            var (anchor, _, sizeSlope) = Line(q => Math.Abs(q - quality));
            return Math.Exp(_probes[anchor].LogSize + (quality - anchor) * sizeSlope);
        }
    }

    // The probe that matters most, and the slopes from it to the next best one. Close neighbours are skipped: a JPEG quality
    // step changes only some table entries, so the slope over one or two steps is mostly noise.
    private (int Anchor, double Slope, double SizeSlope) Line(Func<int, double> distance)
    {
        var ordered = _probes.Keys.OrderBy(distance).ToList();
        var anchor = ordered[0];
        foreach (var other in ordered.Skip(1).Where(q => Math.Abs(q - anchor) >= 4))
        {
            var steps = (double)(other - anchor);
            var slope = (_probes[anchor].Distortion - _probes[other].Distortion) / steps;
            var sizeSlope = (_probes[other].LogSize - _probes[anchor].LogSize) / steps;
            return (anchor, Math.Clamp(slope, MinSlope, MaxSlope), Math.Max(0, sizeSlope));
        }

        return (anchor, LossySearch.PriorSlope, PriorSizeSlope);
    }
}
