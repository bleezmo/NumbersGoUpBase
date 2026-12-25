using Microsoft.Extensions.Configuration;
using NumbersGoUp.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NumbersGoUpBase.Services
{
    /// <summary>
    /// Settings for the cash reserve (the simulator's "curve + bearish reserve, winners skipped" rule), from the CashReserve
    /// configuration section. Off unless CashReserve:Enabled is true.
    /// </summary>
    public class CashReserveSettings
    {
        public const string SECTION = "CashReserve";
        public bool Enabled { get; init; }
        /// <summary>Share of equity held as cash when the market is fully bullish.</summary>
        public double Max { get; init; } = 0.10;
        /// <summary>Share held when the market is neutral; it falls to 0 as the market turns fully bearish.</summary>
        public double Neutral { get; init; } = 0.05;
        /// <summary>The most of equity trimmed in a day to build the reserve, once the bullish run is <see cref="RampDays"/> long.</summary>
        public double DailyRate { get; init; } = 0.005;
        /// <summary>Days of a bullish run before trims reach <see cref="DailyRate"/>; they grow with the square of the run's length. 0 = no ramp.</summary>
        public int RampDays { get; init; } = 60;
        /// <summary>
        /// Reserve trims shrink linearly with a holding's gain, to none at this gain (1 = +100%): a holding up 50% is trimmed
        /// half as much as one at or below its cost. What isn't trimmed from winners isn't moved to other holdings. 0 = trim
        /// every holding fully.
        /// </summary>
        public double SkipWinnersFullAt { get; init; } = 1.0;
        /// <summary>
        /// The most the target may rise in a market day, as a share of equity (0.001 = a tenth of a point), so buys aren't paused for
        /// long after a jump. Falls still apply at once. 0 = follow the market straight away.
        /// </summary>
        public double DailyTargetRise { get; init; }
        /// <summary>Sell holdings to fill the reserve. When false, buys just pause until dividends and normal sells fill it.</summary>
        public bool SellToFill { get; init; } = true;
        /// <summary>
        /// After a bearish market, keep no reserve until the S&amp;P 500 sets its first record close with the market bullish again. A
        /// reserve kept from before is still spent as the market turns bearish.
        /// </summary>
        public bool WaitForRecordHigh { get; init; }

        public static CashReserveSettings From(IConfiguration configuration)
        {
            var section = configuration.GetSection(SECTION);
            double Number(string key, double fallback) => double.TryParse(section[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;
            var defaults = new CashReserveSettings();
            var neutral = Math.Clamp(Number(nameof(Neutral), defaults.Neutral), 0, 1);
            return new CashReserveSettings
            {
                Enabled = bool.TryParse(section[nameof(Enabled)], out var enabled) && enabled,
                Neutral = neutral,
                Max = Math.Clamp(Math.Max(Number(nameof(Max), defaults.Max), neutral), 0, 1),
                DailyRate = Math.Clamp(Number(nameof(DailyRate), defaults.DailyRate), 0, 1),
                RampDays = int.TryParse(section[nameof(RampDays)], out var ramp) ? Math.Max(ramp, 0) : defaults.RampDays,
                SkipWinnersFullAt = Math.Max(Number(nameof(SkipWinnersFullAt), defaults.SkipWinnersFullAt), 0),
                DailyTargetRise = Math.Clamp(Number(nameof(DailyTargetRise), defaults.DailyTargetRise), 0, 1),
                SellToFill = !bool.TryParse(section[nameof(SellToFill)], out var sell) || sell,
                WaitForRecordHigh = bool.TryParse(section[nameof(WaitForRecordHigh)], out var wait) && wait,
            };
        }
    }

    /// <summary>
    /// The cash reserve: hold more cash as the market gets more bullish (up to <see cref="CashReserveSettings.Max"/>),
    /// <see cref="CashReserveSettings.Neutral"/> at neutral and less as it turns bearish, so the reserve is spent in falls.
    /// Stock targets are left alone; the reserve is built by small pro-rata trims and kept by capping buys.
    /// </summary>
    public static class CashReserve
    {
        /// <summary>Recorded as the order multiplier for reserve trims, so their fills don't start sell or buy cooldowns.</summary>
        public const double TRIM_ORDER_MULTIPLIER = -1;

        /// <summary>The share of equity to hold as cash at a bullishness from -1 to 1.</summary>
        public static double TargetShare(double bullish, CashReserveSettings settings)
        {
            var b = Math.Clamp(bullish, -1, 1);
            return b >= 0 ? settings.Neutral + (settings.Max - settings.Neutral) * b : settings.Neutral * (1 + b);
        }

        /// <summary>
        /// The share of equity to hold as cash today, given the bullishness of each market day up to today (oldest first): as
        /// <see cref="TargetShare(double, CashReserveSettings)"/>, but rising at most <see cref="CashReserveSettings.DailyTargetRise"/> a day.
        /// </summary>
        public static double TargetShare(IReadOnlyList<double> bullishDays, CashReserveSettings settings)
        {
            var share = TargetShare(bullishDays[0], settings);
            foreach (var bullish in bullishDays.Skip(1))
            {
                var target = TargetShare(bullish, settings);
                share = settings.DailyTargetRise > 0 ? Math.Min(target, share + settings.DailyTargetRise) : target;
            }
            return share;
        }

        /// <summary>Market days of history after which the starting point no longer affects a gradual target (at most 1000).</summary>
        public static int TargetHistoryDays(CashReserveSettings settings) =>
            settings.DailyTargetRise > 0 ? (int)Math.Min(Math.Ceiling(settings.Max / settings.DailyTargetRise) + 1, 1000) : 1;

        /// <summary>
        /// The share of equity to hold as cash today with <see cref="CashReserveSettings.WaitForRecordHigh"/>, given each market day up to
        /// today (oldest first) and whether the S&amp;P 500 closed at a record on it, and whether the reserve is still waiting for one. As
        /// <see cref="TargetShare(IReadOnlyList{double}, CashReserveSettings)"/>, except that the target is 0 from the end of a bearish
        /// market until the first record, and in a bearish one it only falls (a gradual target still below it may keep climbing to it). Not
        /// waiting before the first bearish day.
        /// </summary>
        public static (double Share, bool Waiting) TargetShare(IReadOnlyList<(double Bullish, bool RecordHigh)> days, CashReserveSettings settings)
        {
            double share = 0, previous = 0;
            var waiting = false;
            for (var i = 0; i < days.Count; i++)
            {
                var (bullish, recordHigh) = days[i];
                var target = TargetShare(bullish, settings);
                if (bullish < 0)
                {
                    waiting = true;
                    if (i > 0) { target = Math.Min(target, previous); }
                }
                else
                {
                    if (bullish > 0 && recordHigh) { waiting = false; }
                    if (waiting) { target = 0; }
                }
                previous = target;
                share = i > 0 && settings.DailyTargetRise > 0 ? Math.Min(target, share + settings.DailyTargetRise) : target;
            }
            return (share, waiting);
        }

        /// <summary>
        /// Market days of history to work out <see cref="CashReserveSettings.WaitForRecordHigh"/> from: about three years more than a
        /// gradual target needs, to reach back to a bearish market.
        /// </summary>
        public static int RecordHistoryDays(CashReserveSettings settings) => TargetHistoryDays(settings) + 750;

        /// <summary>The most of equity to trim today after <paramref name="streak"/> bullish days in a row.</summary>
        public static double SellRate(int streak, CashReserveSettings settings) =>
            !settings.SellToFill ? 0 : settings.RampDays > 0 ? settings.DailyRate * Math.Min(1, Math.Pow((double)streak / settings.RampDays, 2)) : settings.DailyRate;

        /// <summary>
        /// While cash is under <paramref name="target"/>: drop the buys, then trim holdings pro rata until today's sells reach
        /// the shortfall or <paramref name="rate"/> of equity, whichever is less. Each holding's trim is then scaled by
        /// <see cref="TrimWeight"/>, so winners are trimmed less and the rest isn't made up elsewhere. Trims skip holdings that
        /// already have a sell or have no prediction, and are whole shares: each holding gets its share rounded down, then the
        /// largest remainders get one more share while that keeps the total nearest the scaled amount. Whatever rounds away is
        /// picked up the next day, since the shortfall remains.
        /// At or above the target the rebalancers are returned unchanged; the trader caps buys at the cash above it.
        /// </summary>
        /// <summary>
        /// How much of its pro-rata trim a holding gets: 1 at or below cost, falling linearly to 0 at a gain of
        /// <see cref="CashReserveSettings.SkipWinnersFullAt"/>. Always 1 when that is 0.
        /// </summary>
        public static double TrimWeight(double? gain, CashReserveSettings settings) =>
            settings.SkipWinnersFullAt > 0 ? Math.Clamp(1 - Math.Max(gain ?? 0, 0) / settings.SkipWinnersFullAt, 0, 1) : 1;

        public static List<StockRebalancer> Apply(List<StockRebalancer> rebalancers, IEnumerable<PerformanceTicker> selectedTickers,
                                                  double equity, double cash, double target, double rate, CashReserveSettings settings)
        {
            if (cash >= target) { return rebalancers; }
            var result = rebalancers.Where(r => r.Diff < 0).ToList();
            var needed = Math.Min(target - cash, equity * rate) + result.Sum(r => r.Diff);
            if (needed <= 0) { return result; }
            var candidates = selectedTickers.Where(t => t.Position?.MarketValue > 0 && t.Position.Quantity > 0 && t.TickerPrediction != null
                                                        && !result.Any(r => r.Symbol == t.Ticker.Symbol))
                                            .ToArray();
            var invested = candidates.Sum(t => t.Position.MarketValue!.Value);
            if (invested <= 0) { return result; }
            var share = Math.Min(needed / invested, 1);
            var trims = candidates.Select(t =>
            {
                var position = t.Position;
                var price = position.AssetLastPrice is double last && last > 0 ? last : position.MarketValue!.Value / position.Quantity;
                var exact = position.Quantity * share * TrimWeight(position.UnrealizedProfitLossPercent, settings);
                return (Ticker: t, Price: price, Exact: exact, Qty: Math.Floor(exact), Remainder: exact - Math.Floor(exact));
            }).Where(t => t.Exact > 0).ToList();
            var goal = trims.Sum(t => t.Exact * t.Price);
            var allocated = trims.Sum(t => t.Qty * t.Price);
            foreach (var i in Enumerable.Range(0, trims.Count).OrderByDescending(i => trims[i].Remainder).ToArray())
            {
                var t = trims[i];
                if (t.Qty + 1 > t.Ticker.Position.Quantity || allocated + t.Price / 2 > goal) { continue; }
                trims[i] = t with { Qty = t.Qty + 1 };
                allocated += t.Price;
            }
            foreach (var t in trims.Where(t => t.Qty > 0))
            {
                result.Add(new StockRebalancer(t.Ticker.Ticker, -t.Qty * t.Price, t.Ticker.TickerPrediction)
                {
                    Position = t.Ticker.Position,
                    SellQty = t.Qty,
                    IsReserveTrim = true
                });
            }
            return result;
        }
    }
}
