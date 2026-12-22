using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NumbersGoUpBase.Services
{
    /// <summary>Settings for the single-stock cap, from the PositionCap configuration section. Off unless PositionCap:Enabled is true.</summary>
    public class PositionCapSettings
    {
        public const string SECTION = "PositionCap";
        public bool Enabled { get; init; }
        /// <summary>The most of equity one stock may be (0.2 = 20%). Two share classes of one company count as two stocks.</summary>
        public double Max { get; init; } = 0.20;

        public static PositionCapSettings From(IConfiguration configuration)
        {
            var section = configuration.GetSection(SECTION);
            var defaults = new PositionCapSettings();
            // A missing, unreadable or non-positive maximum falls back to the default, so a typo can't sell everything.
            var max = double.TryParse(section[nameof(Max)], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? Math.Min(v, 1) : defaults.Max;
            return new PositionCapSettings { Enabled = bool.TryParse(section[nameof(Enabled)], out var enabled) && enabled, Max = max };
        }
    }

    /// <summary>
    /// The single-stock cap: no buy may take a stock over <see cref="PositionCapSettings.Max"/> of equity, and one that has grown
    /// over it is sold back down to it. The normal rebalance can't do that for a big winner: its sell signal is scaled down with
    /// its gain until it never reaches the cutoff. The sell cooldown still applies, so a stock is trimmed at most weekly.
    /// </summary>
    public static class PositionCap
    {
        /// <summary>The rebalancers with the cap applied. Holdings without a prediction or market value are left alone.</summary>
        public static List<StockRebalancer> Apply(List<StockRebalancer> rebalancers, IEnumerable<PerformanceTicker> selectedTickers, double equity, PositionCapSettings settings)
        {
            var cap = equity * settings.Max;
            var result = new List<StockRebalancer>();
            foreach (var rebalancer in rebalancers)
            {
                var room = cap - (rebalancer.Position?.MarketValue ?? 0);
                if (rebalancer.Diff <= 0 || rebalancer.Diff <= room) { result.Add(rebalancer); }
                else if (room > 0) { result.Add(new StockRebalancer(rebalancer.Ticker, room, rebalancer.Prediction) { Position = rebalancer.Position }); }
            }
            foreach (var performanceTicker in selectedTickers)
            {
                var over = (performanceTicker.Position?.MarketValue ?? 0) - cap;
                if (over <= 0 || performanceTicker.TickerPrediction == null) { continue; }
                var existing = result.FirstOrDefault(r => r.Symbol == performanceTicker.Ticker.Symbol);
                if (existing != null && -existing.Diff >= over) { continue; }
                if (existing != null) { result.Remove(existing); }
                result.Add(new StockRebalancer(performanceTicker.Ticker, -over, performanceTicker.TickerPrediction) { Position = performanceTicker.Position });
            }
            return result;
        }
    }
}
