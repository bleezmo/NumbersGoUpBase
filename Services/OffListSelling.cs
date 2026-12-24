using Microsoft.Extensions.Configuration;
using NumbersGoUp.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NumbersGoUpBase.Services
{
    /// <summary>Settings for selling low-ranked holdings, from the OffListSelling configuration section. Off unless OffListSelling:Enabled is true.</summary>
    public class OffListSellingSettings
    {
        public const string SECTION = "OffListSelling";
        public bool Enabled { get; init; }
        /// <summary>Only holdings off the selected list and ranked past this by score, among all tickers, are pushed to sell.</summary>
        public int PastRank { get; init; } = 100;
        /// <summary>Added to the sell signal (0 to 1) for each market day in a row.</summary>
        public double DailyIncrease { get; init; } = 0.01;
        /// <summary>A holding smaller than this share of equity (0.0025 = 0.25%) is sold out, not just down to its target, once its signal reaches <see cref="SellOutSignal"/>. 0 = never.</summary>
        public double SellOutBelow { get; init; } = 0.0025;
        /// <summary>The sell signal from which a holding under <see cref="SellOutBelow"/> is sold out.</summary>
        public double SellOutSignal { get; init; } = 0.5;
        /// <summary>The most <see cref="SellOutBelow"/> can be, so a slip like 0.25 for 0.25% can't sell out real holdings.</summary>
        public const double MAX_SELL_OUT_BELOW = 0.01;

        public static OffListSellingSettings From(IConfiguration configuration)
        {
            var section = configuration.GetSection(SECTION);
            var defaults = new OffListSellingSettings();
            // A missing, unreadable or non-positive value falls back to the default, so a typo can't sell everything at once.
            return new OffListSellingSettings
            {
                Enabled = bool.TryParse(section[nameof(Enabled)], out var enabled) && enabled,
                PastRank = int.TryParse(section[nameof(PastRank)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rank) && rank > 0 ? rank : defaults.PastRank,
                DailyIncrease = double.TryParse(section[nameof(DailyIncrease)], NumberStyles.Float, CultureInfo.InvariantCulture, out var increase) && increase > 0 && increase <= 1 ? increase : defaults.DailyIncrease,
                SellOutBelow = double.TryParse(section[nameof(SellOutBelow)], NumberStyles.Float, CultureInfo.InvariantCulture, out var below) && below >= 0 && below <= MAX_SELL_OUT_BELOW ? below : defaults.SellOutBelow,
                SellOutSignal = double.TryParse(section[nameof(SellOutSignal)], NumberStyles.Float, CultureInfo.InvariantCulture, out var signal) && signal > 0 && signal <= 1 ? signal : defaults.SellOutSignal
            };
        }
    }

    /// <summary>Keeps the day counts of <see cref="OffListSelling"/> between runs.</summary>
    public interface IOffListHoldingStore
    {
        Task<List<OffListHolding>> Load(CancellationToken cancellationToken = default);
        /// <summary>Replaces every stored count.</summary>
        Task Save(IReadOnlyList<OffListHolding> holdings, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Steadily raises the sell signal of holdings that have dropped far down the ranking. Without it they are only sold on a sell
    /// signal, which most never get, so they linger well over their target. The normal rebalance still decides when the signal is high
    /// enough (sooner for a loser than for a winner), sells down to the target and keeps to the sell cooldown. The targets this far down
    /// are tiny, so once the signal is high what is left is sold out (<see cref="SellsOut"/>).
    /// </summary>
    public static class OffListSelling
    {
        /// <summary>After a gap this long (the rule was off, or the app didn't run) a count starts over.</summary>
        public const int MAX_GAP_DAYS = 10;

        /// <summary>
        /// The counts as of <paramref name="today"/> for the holdings now past the rank. A second run on the same day doesn't count
        /// again, and a holding that is no longer past the rank loses its count.
        /// </summary>
        public static List<OffListHolding> Count(IEnumerable<OffListHolding> previous, IEnumerable<string> pastRank, DateTime today)
        {
            var before = previous.GroupBy(h => h.Symbol).ToDictionary(g => g.Key, g => g.First());
            return pastRank.Distinct().Select(symbol =>
            {
                if (!before.TryGetValue(symbol, out var last) || (today.Date - last.LastDay.Date).TotalDays > MAX_GAP_DAYS) { return new OffListHolding { Symbol = symbol, Days = 1, LastDay = today.Date }; }
                return today.Date > last.LastDay.Date ? new OffListHolding { Symbol = symbol, Days = last.Days + 1, LastDay = today.Date }
                                                      : new OffListHolding { Symbol = symbol, Days = last.Days, LastDay = last.LastDay.Date };
            }).ToList();
        }

        /// <summary>Whether to sell all of a holding past the rank: it is tiny and its sell signal is high, whatever its target.</summary>
        public static bool SellsOut(double marketValue, double equity, double signal, OffListSellingSettings settings) =>
            marketValue < equity * settings.SellOutBelow && signal >= settings.SellOutSignal;

        public static double SellSignal(double signal, int days, OffListSellingSettings settings) => Math.Max(signal, Math.Min(signal + settings.DailyIncrease * days, 1));
    }
}
