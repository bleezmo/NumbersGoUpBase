using System;
using System.Collections.Generic;
using System.Linq;

namespace NumbersGoUp.Utils
{
    /// <summary>
    /// How bullish the whole market is, from an equal-weight index of the tickers' daily closes: the index's 40-day average
    /// minus its 120-day average, over 2.5 standard deviations of the 120 days, scaled so the extremes seen in 2014–2026 (about
    /// ±0.5 of a band) read ±1. Positive means the fast average is above the slow one. Same measure as the simulator's SimBullCash.
    /// </summary>
    public static class MarketTrend
    {
        public const int MIN_TICKERS_PER_DAY = 20;
        public const int FAST_DAYS = 40;
        public const int SLOW_DAYS = 120;
        public const double FULL_SCALE = 0.5;

        /// <summary>
        /// Bullishness for every day with at least <see cref="MIN_TICKERS_PER_DAY"/> tickers trading, oldest first, and how many
        /// days in a row it has been above zero. Days before there are <see cref="SLOW_DAYS"/> of history read 0. Days are UTC dates, as
        /// Schwab gives the same day's bar different times for different tickers; each comes back as the latest of those times.
        /// </summary>
        /// <param name="closes">Each ticker's daily (bar day milliseconds, close), in any order.</param>
        public static (long[] Days, double[] Bullish, int[] Streak) Compute(IEnumerable<IEnumerable<(long Millis, double Close)>> closes)
        {
            var returnsByDay = new SortedDictionary<DateTime, (double Sum, int Count, long Millis)>();
            foreach (var series in closes)
            {
                var bars = series.Where(b => b.Close > 0).OrderBy(b => b.Millis).ToArray();
                for (var i = 1; i < bars.Length; i++)
                {
                    var r = Math.Log(bars[i].Close / bars[i - 1].Close);
                    var date = Date(bars[i].Millis);
                    returnsByDay[date] = returnsByDay.TryGetValue(date, out var s) ? (s.Sum + r, s.Count + 1, Math.Max(s.Millis, bars[i].Millis)) : (r, 1, bars[i].Millis);
                }
            }
            var days = returnsByDay.Where(d => d.Value.Count >= MIN_TICKERS_PER_DAY).ToArray();
            var level = new double[days.Length];
            for (var i = 0; i < days.Length; i++) { level[i] = (i > 0 ? level[i - 1] : 0) + days[i].Value.Sum / days[i].Value.Count; }
            var bullish = new double[days.Length];
            var streak = new int[days.Length];
            for (var i = 0; i < days.Length; i++)
            {
                if (i >= SLOW_DAYS - 1)
                {
                    double fast = 0, slow = 0, sq = 0;
                    for (var j = i - SLOW_DAYS + 1; j <= i; j++) { var p = Math.Exp(level[j]); slow += p; if (j > i - FAST_DAYS) { fast += p; } }
                    slow /= SLOW_DAYS; fast /= FAST_DAYS;
                    for (var j = i - SLOW_DAYS + 1; j <= i; j++) { sq += Math.Pow(Math.Exp(level[j]) - slow, 2); }
                    var sd = Math.Sqrt(sq / SLOW_DAYS);
                    bullish[i] = sd > 0 ? Math.Clamp((fast - slow) / (2.5 * sd) / FULL_SCALE, -1, 1) : 0;
                }
                streak[i] = bullish[i] > 0 ? (i > 0 ? streak[i - 1] : 0) + 1 : 0;
            }
            return (days.Select(d => d.Value.Millis).ToArray(), bullish, streak);
        }

        /// <summary>The UTC date of a bar.</summary>
        public static DateTime Date(long millis) => DateTimeOffset.FromUnixTimeMilliseconds(millis).UtcDateTime.Date;

        /// <summary>
        /// Which of the market days (bar day milliseconds, oldest first) an index closed at a record high, given its daily closes in any
        /// order: above every earlier close in them, so they should go back well before the first day.
        /// </summary>
        public static bool[] RecordHighs(IReadOnlyList<long> days, IEnumerable<(long Millis, double Close)> closes)
        {
            var records = new HashSet<DateTime>();
            var high = 0.0;
            foreach (var (millis, close) in closes.OrderBy(c => c.Millis))
            {
                if (close <= high) { continue; }
                if (high > 0) { records.Add(Date(millis)); }
                high = close;
            }
            return days.Select(d => records.Contains(Date(d))).ToArray();
        }
    }
}
