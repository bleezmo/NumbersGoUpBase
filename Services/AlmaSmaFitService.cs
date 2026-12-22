using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;

namespace NumbersGoUp.Services
{
    /// <summary>
    /// Stores an <see cref="AlmaSmaFit"/> for every bar with 120 AlmaSMA values up to it: the first run backfills the
    /// history, later runs add only the new bars. Needs the AlmaSmaFits table, which only the local SQLite database has.
    /// </summary>
    public class AlmaSmaFitService
    {
        private readonly IStocksContextFactory _contextFactory;
        private readonly IAppCancellation _appCancellation;
        private readonly ILogger<AlmaSmaFitService> _logger;

        public AlmaSmaFitService(IStocksContextFactory contextFactory, IAppCancellation appCancellation, ILogger<AlmaSmaFitService> logger)
        {
            _contextFactory = contextFactory;
            _appCancellation = appCancellation;
            _logger = logger;
        }

        public async Task Run()
        {
            string[] symbols;
            using (var context = _contextFactory.CreateDbContext())
            {
                symbols = await context.Tickers.Select(t => t.Symbol).OrderBy(s => s).ToArrayAsync(_appCancellation.Token);
            }
            int added = 0, failed = 0;
            foreach (var symbol in symbols)
            {
                _appCancellation.Token.ThrowIfCancellationRequested();
                try
                {
                    added += await Fit(symbol);
                }
                catch (Exception e) when (e is not OperationCanceledException || !_appCancellation.IsCancellationRequested)
                {
                    failed++;
                    _logger.LogError(e, $"Error fitting AlmaSMA for {symbol}");
                }
            }
            _logger.LogInformation($"Saved {added} AlmaSMA fits for {symbols.Length - failed} tickers ({failed} failed)");
        }

        /// <summary>Adds fits for the symbol's bars that have a full window and no fit yet. Returns how many.</summary>
        internal async Task<int> Fit(string symbol)
        {
            using var context = _contextFactory.CreateDbContext();
            var metrics = await context.BarMetrics.AsNoTracking().Where(m => m.Symbol == symbol).OrderBy(m => m.BarDayMilliseconds)
                .Select(m => new { m.Id, m.BarDay, m.BarDayMilliseconds, m.AlmaSMA }).ToListAsync(_appCancellation.Token);
            if (metrics.Count < AlmaSmaAnalysis.WINDOW) { return 0; }
            var fits = context.Set<AlmaSmaFit>();
            var done = (await fits.Where(f => f.Symbol == symbol).Select(f => f.BarMetricId).ToListAsync(_appCancellation.Token)).ToHashSet();
            var values = metrics.Select(m => m.AlmaSMA).ToArray();
            var added = 0;
            for (var end = AlmaSmaAnalysis.WINDOW - 1; end < metrics.Count; end++)
            {
                var metric = metrics[end];
                if (done.Contains(metric.Id)) { continue; }
                var window = new ArraySegment<double>(values, end - AlmaSmaAnalysis.WINDOW + 1, AlmaSmaAnalysis.WINDOW);
                fits.Add(Create(symbol, metric.Id, metric.BarDay, metric.BarDayMilliseconds, window));
                added++;
            }
            if (added > 0) { await context.SaveChangesAsync(_appCancellation.Token); }
            return added;
        }

        internal static AlmaSmaFit Create(string symbol, long barMetricId, DateTime barDay, long barDayMilliseconds, IReadOnlyList<double> windowAsc)
        {
            var fit = AlmaSmaAnalysis.Fit(windowAsc);
            var cycles = AlmaSmaAnalysis.Cycles(fit.Residuals);
            Cycle C(int i) => i < cycles.Count ? cycles[i] : null;
            var c = fit.Coefficients;
            return new AlmaSmaFit
            {
                BarMetricId = barMetricId,
                Symbol = symbol,
                BarDay = barDay,
                BarDayMilliseconds = barDayMilliseconds,
                L0 = c[0], L1 = c[1], L2 = c[2], L3 = c[3], L4 = c[4],
                Fitted = fit.Fitted,
                RSquared = fit.RSquared,
                Cycle1Period = C(0)?.PeriodDays, Cycle1Amplitude = C(0)?.Amplitude, Cycle1Position = C(0)?.Position,
                Cycle2Period = C(1)?.PeriodDays, Cycle2Amplitude = C(1)?.Amplitude, Cycle2Position = C(1)?.Position,
                Cycle3Period = C(2)?.PeriodDays, Cycle3Amplitude = C(2)?.Amplitude, Cycle3Position = C(2)?.Position,
            };
        }
    }
}
