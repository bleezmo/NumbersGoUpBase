using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NumbersGoUpBase.Services
{
    /// <summary>
    /// When there isn't cash for every buy, shrink them all by the same share so they fit, instead of filling the highest priority ones
    /// in full until the cash runs out. It spreads the account over about twice as many stocks. Off unless SpreadBuys:Enabled is true.
    /// The daily buy limit still applies afterwards, highest priority first, and buys of less than one share are skipped.
    /// </summary>
    public static class SpreadBuys
    {
        public const string SECTION = "SpreadBuys";
        public static bool IsEnabled(IConfiguration configuration) => bool.TryParse(configuration.GetSection(SECTION)["Enabled"], out var enabled) && enabled;

        /// <summary>The rebalancers with buys totalling at most <paramref name="cash"/>, the cash above the minimum and the reserve. Sells are left alone.</summary>
        public static List<StockRebalancer> Apply(List<StockRebalancer> rebalancers, double cash)
        {
            var buys = rebalancers.Sum(r => Math.Max(r.Diff, 0));
            if (buys <= cash) { return rebalancers; }
            if (cash <= 0) { return rebalancers.Where(r => r.Diff <= 0).ToList(); }
            var scale = cash / buys;
            return rebalancers.Select(r => r.Diff > 0 ? new StockRebalancer(r.Ticker, r.Diff * scale, r.Prediction) { Position = r.Position } : r).ToList();
        }
    }
}
