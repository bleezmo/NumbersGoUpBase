using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NumbersGoUpBase.Services
{
    /// <summary>Settings for holding a fixed share of the account in cash, from the FixedCash configuration section. Off unless FixedCash:Enabled is true.</summary>
    public class FixedCashSettings
    {
        public const string SECTION = "FixedCash";
        /// <summary>The most <see cref="Share"/> can be. Anything over it is taken for a typo.</summary>
        public const double MAX_SHARE = 0.95;
        public bool Enabled { get; init; }
        /// <summary>The share of equity to hold as cash, whatever the market does (0.2 = 20%).</summary>
        public double Share { get; init; } = 0.20;
        /// <summary>Holdings are only sold for it once cash is short by more than this share of equity; buys pause as soon as it is short at all.</summary>
        public double SellWhenShortBy { get; init; } = 0.05;
        /// <summary>The most of equity to sell for it in a day.</summary>
        public double DailyRate { get; init; } = 0.10;

        public static FixedCashSettings From(IConfiguration configuration)
        {
            var section = configuration.GetSection(SECTION);
            var defaults = new FixedCashSettings();
            // A missing or unusable value falls back to the default, so that 20 written for 0.20 can't sell nearly everything.
            double Number(string key, double fallback, double least, double most) =>
                double.TryParse(section[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= least && v <= most ? v : fallback;
            return new FixedCashSettings
            {
                Enabled = bool.TryParse(section[nameof(Enabled)], out var enabled) && enabled,
                Share = Number(nameof(Share), defaults.Share, 0, MAX_SHARE),
                SellWhenShortBy = Number(nameof(SellWhenShortBy), defaults.SellWhenShortBy, 0, 1),
                DailyRate = Number(nameof(DailyRate), defaults.DailyRate, 0, 1),
            };
        }
    }

    /// <summary>
    /// Fixed cash: always hold the same share of equity as cash, for smaller swings and less growth. Stock targets are left alone; buys
    /// are capped at the cash above it, and when cash is well short every holding is trimmed by the same share, winners included.
    /// </summary>
    public static class FixedCash
    {
        /// <summary>The trims are the cash reserve's (<see cref="CashReserve.Apply"/>), without sparing winners.</summary>
        private static readonly CashReserveSettings TrimAll = new() { SkipWinnersFullAt = 0 };

        /// <summary>
        /// The rebalancers while keeping <paramref name="target"/> dollars of cash: unchanged when there is that much. Otherwise without
        /// buys, and with trims once cash is short by more than <see cref="FixedCashSettings.SellWhenShortBy"/>.
        /// </summary>
        public static List<StockRebalancer> Apply(List<StockRebalancer> rebalancers, IEnumerable<PerformanceTicker> selectedTickers,
                                                  double equity, double cash, double target, FixedCashSettings settings)
        {
            var rate = target - cash > equity * settings.SellWhenShortBy ? settings.DailyRate : 0;
            return CashReserve.Apply(rebalancers, selectedTickers, equity, cash, target, rate, TrimAll);
        }
    }
}
