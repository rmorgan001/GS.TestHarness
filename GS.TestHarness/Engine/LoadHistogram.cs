/* Copyright(C) 2026  Rob Morgan (robert.morgan.e@gmail.com)

    This program is free software: you can redistribute it and/or modify
    it under the terms of the GNU General Public License as published
    by the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program.  If not, see <https://www.gnu.org/licenses/>.
 */

namespace GS.TestHarness.Engine;

/// <summary>
/// A time histogram with fixed buckets, so a 12-hour run keeps the same few thousand counters however many calls it times:
/// 0.1 ms steps up to 100 ms, 1 ms steps up to 10 s, 100 ms steps up to 120 s, and one bucket for anything longer. A percentile
/// is the top of the bucket it falls in (never above the largest value seen), so it is right to within one bucket. One
/// thread owns a histogram; <see cref="Add(LoadHistogram)"/> merges them afterwards.
/// </summary>
public sealed class LoadHistogram
{
    private const int FineBuckets = 1000;       // 0 - 100 ms, 0.1 ms each
    private const int MediumBuckets = 9900;     // 100 ms - 10 s, 1 ms each
    private const int CoarseBuckets = 1100;     // 10 s - 120 s, 100 ms each
    private const int Total = FineBuckets + MediumBuckets + CoarseBuckets + 1;

    private readonly long[] _counts = new long[Total];

    public long Count { get; private set; }

    /// <summary>The largest value recorded, in milliseconds (exact, not a bucket).</summary>
    public double MaxMs { get; private set; }

    public double MinMs { get; private set; } = double.MaxValue;

    private double _sumMs;

    public double MeanMs => Count == 0 ? 0 : _sumMs / Count;

    private static int BucketOf(double ms)
    {
        if (ms < 0 || double.IsNaN(ms)) ms = 0;
        if (ms < 100) return (int)(ms * 10);
        if (ms < 10_000) return FineBuckets + (int)(ms - 100);
        if (ms < 120_000) return FineBuckets + MediumBuckets + (int)((ms - 10_000) / 100);
        return Total - 1;
    }

    /// <summary>The top of a bucket, in milliseconds.</summary>
    private static double UpperOf(int bucket)
        => bucket < FineBuckets ? (bucket + 1) / 10.0
         : bucket < FineBuckets + MediumBuckets ? 100 + (bucket - FineBuckets + 1)
         : bucket < Total - 1 ? 10_000 + (bucket - FineBuckets - MediumBuckets + 1) * 100.0
         : double.PositiveInfinity;

    public void Add(double ms)
    {
        _counts[BucketOf(ms)]++;
        Count++;
        _sumMs += ms;
        if (ms > MaxMs) MaxMs = ms;
        if (ms < MinMs) MinMs = ms;
    }

    /// <summary>Adds another histogram's counts to this one.</summary>
    public void Add(LoadHistogram other)
    {
        for (var i = 0; i < Total; i++) _counts[i] += other._counts[i];
        Count += other.Count;
        _sumMs += other._sumMs;
        if (other.MaxMs > MaxMs) MaxMs = other.MaxMs;
        if (other.Count > 0 && other.MinMs < MinMs) MinMs = other.MinMs;
    }

    /// <summary>The value (milliseconds) that <paramref name="percent"/> percent of the samples are at or below, to within one bucket.</summary>
    public double Percentile(double percent)
    {
        if (Count == 0) return 0;
        var rank = Math.Max(1, (long)Math.Ceiling(percent / 100.0 * Count));
        long seen = 0;
        for (var i = 0; i < Total; i++)
        {
            seen += _counts[i];
            if (seen >= rank) return Math.Min(UpperOf(i), MaxMs);
        }
        return MaxMs;
    }

    /// <summary>The width of the bucket a value falls in, in milliseconds: how close a percentile is.</summary>
    public static double BucketWidthMs(double ms) => ms < 100 ? 0.1 : ms < 10_000 ? 1 : ms < 120_000 ? 100 : double.PositiveInfinity;
}
