using Microsoft.Extensions.Configuration;
using NumbersGoUp.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NumbersGoUp.Services
{
    /// <summary>
    /// Settings for <see cref="TickerScore"/>, from the "TickerScore" configuration section. Off by default: the ticker bank is then
    /// scored as before and "PickWeight" applies.
    /// </summary>
    public class TickerScoreSettings
    {
        public const string SECTION = "TickerScore";
        public bool Enabled { get; init; }
        /// <summary>The fund pick score's share of a ticker's final score, instead of "PickWeight". The two were tested together: at 0.1 and 0.25 this score did worse than the old one.</summary>
        public double PickWeight { get; init; } = 0.5;
        public double PriceTrend { get; init; } = 2;
        public double Earnings { get; init; } = 1;
        public double CurrentRatio { get; init; } = 1;
        public double LowDebt { get; init; } = 1;
        public double ReturnOnEquity { get; init; } = 1;

        public static TickerScoreSettings From(IConfiguration configuration)
        {
            var section = configuration.GetSection(SECTION);
            var defaults = new TickerScoreSettings();
            // A missing, unreadable or negative number falls back to its default.
            double Read(string key, double fallback, double max) =>
                double.TryParse(section[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v >= 0 && double.IsFinite(v) ? Math.Min(v, max) : fallback;
            var settings = new TickerScoreSettings
            {
                Enabled = bool.TryParse(section[nameof(Enabled)], out var enabled) && enabled,
                PickWeight = Read(nameof(PickWeight), defaults.PickWeight, 1),
                PriceTrend = Read(nameof(PriceTrend), defaults.PriceTrend, 1000),
                Earnings = Read(nameof(Earnings), defaults.Earnings, 1000),
                CurrentRatio = Read(nameof(CurrentRatio), defaults.CurrentRatio, 1000),
                LowDebt = Read(nameof(LowDebt), defaults.LowDebt, 1000),
                ReturnOnEquity = Read(nameof(ReturnOnEquity), defaults.ReturnOnEquity, 1000)
            };
            // Without any weight every ticker would score the same.
            return settings.PriceTrend + settings.Earnings + settings.CurrentRatio + settings.LowDebt + settings.ReturnOnEquity > 0
                ? settings : new TickerScoreSettings { Enabled = settings.Enabled, PickWeight = settings.PickWeight };
        }
    }

    /// <summary>
    /// The ticker bank score (0-100) as a weighted sum of five figures, all from Schwab: price trend, earnings, current ratio, low debt
    /// and return on equity. Each figure counts by the ticker's rank among the eligible ones, not by its value, so one giant doesn't
    /// squash the others. A figure a company doesn't report counts as average.
    /// </summary>
    public static class TickerScore
    {
        /// <param name="returnOnEquity">Schwab's returnOnEquity (percent) for a symbol, or null if it wasn't loaded.</param>
        /// <returns>The scores in the order of the tickers.</returns>
        public static double[] Calculate(IReadOnlyList<BankTicker> eligible, Func<string, double?> returnOnEquity, TickerScoreSettings settings)
        {
            var totals = new double[eligible.Count];
            void Add(double weight, Func<BankTicker, double?> figure)
            {
                if (weight <= 0) { return; }
                var shares = RankShares(eligible.Select(figure).ToArray());
                for (var i = 0; i < totals.Length; i++) { totals[i] += weight * shares[i]; }
            }
            Add(settings.PriceTrend, t => t.PriceChangeAvg);
            Add(settings.Earnings, t => t.Earnings);
            Add(settings.CurrentRatio, t => t.CurrentRatio > 0 ? t.CurrentRatio : null);
            Add(settings.LowDebt, LowDebt);
            // With earnings above 0, a return of 0 or less means negative equity, which makes the figure meaningless.
            Add(settings.ReturnOnEquity, t => returnOnEquity(t.Symbol) is double r && r > 0 ? r : null);
            if (totals.Length == 0) { return totals; }
            double low = totals.Min(), high = totals.Max();
            return totals.Select(t => high > low ? (t - low) / (high - low) * 100 : 100).ToArray();
        }

        /// <summary>
        /// Higher is better. A negative ratio means negative equity: more debt than the assets cover, so the worst. Schwab reports 0
        /// for banks, which is unknown rather than no debt; they are the ones without a current ratio.
        /// </summary>
        private static double? LowDebt(BankTicker ticker) =>
            ticker.DebtEquityRatio < 0 ? double.MinValue : ticker.DebtEquityRatio == 0 && ticker.CurrentRatio <= 0 ? null : -ticker.DebtEquityRatio;

        /// <summary>Each value's place in the group from 0 (lowest) to 1 (highest); equal values share a place, and missing ones get 0.5.</summary>
        public static double[] RankShares(double?[] values)
        {
            var known = values.Where(v => v.HasValue).Select(v => v.Value).ToArray();
            return values.Select(v =>
            {
                if (!v.HasValue || known.Length < 2) { return 0.5; }
                int below = known.Count(k => k < v.Value), same = known.Count(k => k == v.Value);
                return (below + (same - 1) / 2.0) / (known.Length - 1);
            }).ToArray();
        }
    }
}
