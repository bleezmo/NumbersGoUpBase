using Microsoft.Extensions.Configuration;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using System;
using System.Linq;

namespace NumbersGoUpBase.Services
{
    /// <summary>
    /// Buy less of a stock the lower its log gap: VolatilitySMA worked out on the logs of its prices, less VolatilitySMA on the prices
    /// themselves. The gap is mostly high after a fall. Off unless LogGapBuys:Enabled is true.
    /// The first buy of a stock is multiplied by <see cref="Size"/>. A top-up of a holding isn't made smaller: it waits until the holding
    /// is further under its target, as with the sell signal. Sells are left alone.
    /// </summary>
    public static class LogGapBuys
    {
        public const string SECTION = "LogGapBuys";
        /// <summary>Bars that VolatilitySMA covers.</summary>
        public const int BARS = 80;
        // The gap's median and half its spread over all stocks in 2013 and 2014, before the simulated years.
        private const double MIDDLE = -0.334;
        private const double SPREAD = 2.993;

        public static bool IsEnabled(IConfiguration configuration) => bool.TryParse(configuration.GetSection(SECTION)["Enabled"], out var enabled) && enabled;

        /// <summary>From 0 (no buy) at a gap of about -4.6 to 1 (the full buy) at about 3.9: 0.539 + 0.117 x gap.</summary>
        public static double Size(double gap) => Math.Clamp(0.5 + 0.35 * (gap - MIDDLE) / SPREAD, 0, 1);

        /// <summary>The gap on the newest of these bars, newest first; null with fewer than <see cref="BARS"/> bars, or prices it can't be worked out on.</summary>
        public static double? Gap(HistoryBar[] barsDesc)
        {
            if (barsDesc.Length < BARS) { return null; }
            var bars = barsDesc.Take(BARS).ToArray();
            var gap = DataService.VolatilitySMA(bars, LogPrice).volatilitySMA - DataService.VolatilitySMA(bars, bar => bar.Price()).volatilitySMA;
            return double.IsFinite(gap) ? gap : null;
        }
        /// <summary>As <see cref="HistoryBarExtensions.Price"/>, on a bar whose four prices are replaced by their logs.</summary>
        private static double LogPrice(HistoryBar bar) => (Math.Log(bar.ClosePrice) + Math.Log(bar.HighPrice) + Math.Log(bar.LowPrice) + Math.Log(bar.OpenPrice)) / 4;
    }
}
