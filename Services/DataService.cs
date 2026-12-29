using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;

namespace NumbersGoUp.Services
{
    public class DataService
    {

        private const int VOLEMA_LENGTH = 8;
        private const int SMA_LENGTH = 40;
        private const int SMA2_LENGTH = 80;
        private const int SMA3_LENGTH = 120;
        private const int RSI_LENGTH = 20;
        private const int ALMA_LENGTH = 10;
        private static readonly int _barLength = new int[] { VOLEMA_LENGTH, ALMA_LENGTH, SMA2_LENGTH, RSI_LENGTH, SMA_LENGTH, SMA3_LENGTH }.Max();
        private const long MILLIS_PER_HOUR = 60 * 60 * 1000;
        private const long MILLIS_PER_DAY = 24 * MILLIS_PER_HOUR;
        /// <summary>How many days of stored prices each collection compares with Schwab's current ones.</summary>
        private const int CHECK_DAYS = 60;
        /// <summary>A stored close further than this from Schwab's current one means Schwab restated the ticker's past prices.</summary>
        private const double CHANGED_PRICE = 0.005;
        /// <summary>The least part of the stored days Schwab must return before its history replaces the stored one.</summary>
        private const double MIN_REPLACED = 0.9;
        /// <summary>A one-day move worth a warning: it may be a split Schwab hasn't applied to the older prices yet.</summary>
        private const double LARGE_MOVE = 0.4;

        private readonly IBrokerService _brokerService;
        private readonly ILogger<DataService> _logger;
        private readonly IAppCancellation _appCancellation;
        private readonly TickerService _tickerService;
        private readonly ITickerBankService _tickerBankService;
        private readonly IStocksContextFactory _contextFactory;

        public int LookbackYears { get; }

        /// <summary>Stocks to compare every stored price of, not just the last CHECK_DAYS, even when their history is up to date (RUN_TYPE=checkprices).</summary>
        public Func<string, bool> CheckAllHistory { get; set; } = _ => false;

        /// <summary>Source of the current time. System clock in production; tests substitute a fixed one.</summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        public DataService(IBrokerService brokerService, ILogger<DataService> logger, IAppCancellation appCancellation, IRuntimeSettings runtimeSettings,
                           TickerService tickerService, ITickerBankService tickerBankService, IStocksContextFactory contextFactory)
        {
            _brokerService = brokerService;
            _logger = logger;
            _appCancellation = appCancellation;
            _tickerService = tickerService;
            _tickerBankService = tickerBankService;
            _contextFactory = contextFactory;
            LookbackYears = runtimeSettings.LookbackYears;
        }
        public async Task Run()
        {
            _logger.LogInformation($"{nameof(DataService)} awaiting broker service");
            await _brokerService.Ready();
            _logger.LogInformation("Running data collection");
            try
            {
                await _tickerService.LoadTickers();
                _logger.LogInformation("Ticker collection complete");
                var tickers = await _tickerService.GetFullTickerList();
                await StartCollection(tickers);
                _logger.LogInformation("Done collecting bar history");
                await GenerateMetrics(tickers);
                _logger.LogInformation($"Completed metrics generation");
                await _tickerService.ApplyAverages();
                _logger.LogInformation($"Completed calculation of averages");
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error during data processing");
                throw;
            }
            finally
            {
                _logger.LogInformation("Data retrieval and processing complete");
            }
        }
        /// <summary>
        /// Collects bar history (LookbackYears back, or from the last stored bar) and generates metrics for the given tickers
        /// only, without refreshing the ticker list. The simulator uses it to fill a database for a fixed set of tickers.
        /// </summary>
        public async Task CollectHistory(IEnumerable<Ticker> tickers)
        {
            await _brokerService.Ready();
            var list = tickers.ToList();
            await StartCollection(list);
            await GenerateMetrics(list);
        }
        public async Task<BarMetric> GetLastMetric(string symbol)
        {
            using (var stocksContext = _contextFactory.CreateDbContext())
            {
                return await stocksContext.BarMetrics.Where(b => b.Symbol == symbol).OrderByDescending(m => m.BarDayMilliseconds).Take(1).Include(m => m.HistoryBar).ThenInclude(h => h.Ticker).FirstOrDefaultAsync(_appCancellation.Token);
            }
        }
        private async Task StartCollection(IEnumerable<Ticker> tickers)
        {
            var length = tickers.Count();
            var batchSize = 10;
            var totalCount = 0;
            for (var i = 0; i < length; i += batchSize)
            {
                var batch = tickers.Skip(i).Take(batchSize);
                var tasks = new List<Task>();
                foreach (var ticker in batch)
                {
                    var tickerLocal = ticker;
                    tasks.Add(Task.Run(async () =>
                    {
                        if (_appCancellation.IsCancellationRequested) return;
                        try
                        {
                            _logger.LogDebug($"StartCollection for {tickerLocal.Symbol}");
                            await StartDayCollection(tickerLocal);
                            _logger.LogDebug($"Completed StartCollection for {tickerLocal.Symbol}");
                        }
                        catch (Exception e)
                        {
                            if(e is TaskCanceledException)
                            {
                                _logger.LogWarning(e, $"Task cancelled while collecting history for {tickerLocal.Symbol}");
                            }
                            else
                            {
                                _logger.LogError(e, $"Error occurred collecting history for {tickerLocal.Symbol}");
                            }
                        }
                    }, _appCancellation.Token));
                    totalCount++;
                }
                await Task.WhenAll(tasks);
            }
            _logger.LogInformation($"Collected history for {totalCount} tickers");
        }
        /// <summary>
        /// Adds the days after the last stored bar. Schwab restates older prices after a split, a spin-off or a special dividend,
        /// sometimes days later, so stored prices are first compared with its current ones; if any differ, the ticker's whole
        /// history is replaced. Otherwise the change would look like a price move to every metric.
        /// </summary>
        private async Task StartDayCollection(Ticker ticker)
        {
            using var stocksContext = _contextFactory.CreateDbContext();
            var symbol = ticker.Symbol;
            var historyStart = Clock.GetLocalNow().DateTime.AddYears(0 - LookbackYears);
            var checkAll = CheckAllHistory(symbol);
            var lastBar = await stocksContext.HistoryBars.Where(t => t.Symbol == symbol).OrderByDescending(t => t.BarDayMilliseconds).Take(1).FirstOrDefaultAsync(_appCancellation.Token);
            var lastDay = await _brokerService.GetLastMarketDay();
            if (lastBar != null && !checkAll && lastBar.BarDay.Date.CompareTo(lastDay.Date) >= 0) { return; }

            _logger.LogDebug($"Collecting bar history for {symbol}");
            var from = lastBar == null || checkAll ? historyStart : lastBar.BarDay.AddDays(-CHECK_DAYS);
            var bars = (await _brokerService.GetBarHistoryDay(symbol, from)).ToList();
            if (lastBar != null && await FindChangedPrice(stocksContext, symbol, bars) is string change)
            {
                // Fetched before anything is removed, and saved together with the removal, so a failure keeps the old history.
                var history = checkAll ? bars : (await _brokerService.GetBarHistoryDay(symbol, historyStart)).ToList();
                var start = new DateTimeOffset(historyStart.Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
                var stored = await stocksContext.HistoryBars.CountAsync(t => t.Symbol == symbol && t.BarDayMilliseconds >= start, _appCancellation.Token);
                var replacements = history.Where(b => b.BarDay.Date.CompareTo(lastBar.BarDay.Date) <= 0).Select(b => b.BarDay.Date).Distinct().Count();
                if (replacements >= stored * MIN_REPLACED)
                {
                    _logger.LogWarning($"Schwab changed the past prices of {symbol} ({change}), e.g. after a split, spin-off or special dividend. Replacing its price history.");
                    stocksContext.HistoryBars.RemoveRange(await stocksContext.HistoryBars.Where(t => t.Symbol == symbol).ToArrayAsync(_appCancellation.Token));
                    bars = history;
                    lastBar = null;
                }
                else
                {
                    _logger.LogError($"Schwab changed the past prices of {symbol} ({change}) but returned only {replacements} of {stored} days. Keeping the stored price history.");
                }
            }

            // Start from the last stored bar so a gap right after it is caught even when the fetch doesn't
            // return that day again (it depends on the machine's time zone).
            var previousBar = lastBar; var gapDetected = false;
            foreach (var bar in bars)
            {
                // Only completed sessions. During market hours Schwab also returns today's unfinished bar; stored,
                // it would count as up to date and never be replaced by the final one. The next run picks it up.
                if (lastDay != null && bar.BarDay.Date.CompareTo(lastDay.Date) > 0) { continue; }
                // One bar a day. Schwab changes the time of a day's bar (05:00 UTC in the evening, 06:00 the next morning), so
                // compare dates: by time, a day collected in the evening was stored again the next morning.
                if (previousBar == null || previousBar.BarDay.Date.CompareTo(bar.BarDay.Date) < 0)
                {
                    // A gap (e.g. a long trading halt) would distort the metrics, so history deliberately stops
                    // before it and the ticker is taken out of trading.
                    if (previousBar != null && bar.BarDay.Subtract(previousBar.BarDay).TotalDays > 10)
                    {
                        _logger.LogError($"Gap of {bar.BarDay.Subtract(previousBar.BarDay).TotalDays:0} days in {symbol} price history ({previousBar.BarDay:yyyy-MM-dd} to {bar.BarDay:yyyy-MM-dd}). " +
                                         $"History is frozen at {previousBar.BarDay:yyyy-MM-dd} and {symbol} is excluded from trading.");
                        gapDetected = true;
                        break;
                    }
                    if (lastBar != null && Math.Abs(bar.Price() / previousBar.Price() - 1) > LARGE_MOVE)
                    {
                        _logger.LogWarning($"{symbol} moved {bar.Price() / previousBar.Price() - 1:P0} on {bar.BarDay:yyyy-MM-dd}. If that is a split or spin-off, its history is replaced once Schwab restates the older prices.");
                    }
                    bar.TickerId = ticker.Id;
                    stocksContext.HistoryBars.Add(bar);
                }
                if (previousBar == null || bar.BarDay.CompareTo(previousBar.BarDay) >= 0) { previousBar = bar; }
            }
            if (gapDetected)
            {
                // A score of 0 keeps the ticker out of the rebalancer's selection, so nothing new is bought.
                var dbTicker = await stocksContext.Tickers.FirstOrDefaultAsync(t => t.Id == ticker.Id, _appCancellation.Token);
                if (dbTicker != null) { dbTicker.PerformanceVector = 0; }
                ticker.PerformanceVector = 0;
            }
            await stocksContext.SaveChangesAsync(_appCancellation.Token);
            _logger.LogDebug($"Completed bar history collection for {symbol}");
        }

        /// <summary>The first stored close that differs from Schwab's current one for the same day, described for the log; null if none does.</summary>
        private async Task<string> FindChangedPrice(StocksContext stocksContext, string symbol, List<HistoryBar> bars)
        {
            if (bars.Count == 0) { return null; }
            var first = new DateTimeOffset(bars.Min(b => b.BarDay).Date, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var stored = await stocksContext.HistoryBars.AsNoTracking().Where(t => t.Symbol == symbol && t.BarDayMilliseconds >= first).OrderBy(t => t.BarDayMilliseconds)
                                            .Select(t => new { t.BarDay, t.ClosePrice }).ToListAsync(_appCancellation.Token);
            var current = bars.GroupBy(b => b.BarDay.Date).ToDictionary(g => g.Key, g => g.Last().ClosePrice);
            foreach (var bar in stored)
            {
                if (current.TryGetValue(bar.BarDay.Date, out var price) && Math.Abs(price / bar.ClosePrice - 1) > CHANGED_PRICE)
                {
                    return $"{bar.BarDay:yyyy-MM-dd} closed at {bar.ClosePrice:0.00##}, now {price:0.00##}";
                }
            }
            return null;
        }

        private async Task GenerateMetrics(IEnumerable<Ticker> tickers)
        {
            var length = tickers.Count();
            var batchSize = 10;
            var totalCount = 0;
            for (var i = 0; i < length; i += batchSize)
            {
                var batch = tickers.Skip(i).Take(batchSize);
                var tasks = new List<Task>();
                foreach (var ticker in batch)
                {
                    var tickerLocal = ticker;
                    tasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            if (_appCancellation.IsCancellationRequested) return;
                            _logger.LogDebug($"Generating day Metrics for {tickerLocal.Symbol}");
                            await GenerateDayMetrics(tickerLocal);
                            _logger.LogDebug($"Finished generating day Metrics for {tickerLocal.Symbol}");
                        }
                        catch (Exception e)
                        {
                            _logger.LogError(e, $"Error occurred generating metrics for {tickerLocal.Symbol}");
                        }
                    }, _appCancellation.Token));
                    totalCount++;
                }
                await Task.WhenAll(tasks);
            }
            _logger.LogInformation($"Generated metrics for {totalCount} tickers");
        }

        private async Task GenerateDayMetrics(Ticker ticker)
        {
            using var stocksContext = _contextFactory.CreateDbContext();
            var symbol = ticker.Symbol;
            var lookback = Clock.GetLocalNow().DateTime.AddYears(0 - LookbackYears);
            var cutoff = new DateTimeOffset(lookback.Year, lookback.Month, lookback.Day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var currentBarMetric = await stocksContext.BarMetrics.Where(t => t.Symbol == symbol).OrderByDescending(t => t.BarDayMilliseconds).Take(1).FirstOrDefaultAsync(_appCancellation.Token);
            cutoff = currentBarMetric != null ? currentBarMetric.BarDayMilliseconds - (_barLength * 2 * MILLIS_PER_DAY) : cutoff; //give buffer to cutoff
            var barsAll = await stocksContext.HistoryBars.Where(t => t.Symbol == symbol && t.BarDayMilliseconds > cutoff).Include(b => b.BarMetric).OrderBy(t => t.BarDayMilliseconds).ToArrayAsync(_appCancellation.Token);
            for (var skip = 0; skip + _barLength <= barsAll.Length; skip++)
            {
                var bars = barsAll.Skip(skip).Take(_barLength).Reverse().ToArray();
                if (bars[0].BarMetric != null)
                {
                    continue;
                }
                var barMetric = new BarMetric
                {
                    Symbol = bars[0].Symbol,
                    BarDay = bars[0].BarDay,
                    BarDayMilliseconds = bars[0].BarDayMilliseconds,
                    HistoryBarId = bars[0].Id,
                };
                var (sma, smaUpper, smaLower) = BollingerBands(bars.Take(SMA_LENGTH).ToArray(), DefaultBarFn);
                var (sma2, sma2Upper, sma2Lower) = BollingerBands(bars.Take(SMA2_LENGTH).ToArray(), DefaultBarFn);
                var (sma3, sma3Upper, sma3Lower) = BollingerBands(bars.Take(SMA3_LENGTH).ToArray(), DefaultBarFn);
                var almaBars = bars.Take(ALMA_LENGTH).ToArray();
                var alma = almaBars.ApplyAlma(DefaultBarFn);
                barMetric.AlmaSMA = GetPerc(alma - sma3, sma3Upper - sma3);
                barMetric.SMASMA = GetPerc(sma - sma3, sma3Upper - sma3);
                barMetric.SMA2SMA = GetPerc(sma2 - sma3, sma3Upper - sma3);
                barMetric.ProfitLossPerc = (bars.First().Price() - bars.Last().Price()) * 100 / bars.Last().Price();
                barMetric.WeekTrend = GetWeekTrend(bars.Take(SMA2_LENGTH).Reverse().ToArray());
                var volAlma = almaBars.ApplyAlma((bar) => Convert.ToDouble(bar.Volume));
                var (volSma, volSmaUpper, volSmaLower) = BollingerBands(bars.Take(SMA_LENGTH).ToArray(), (bar) => Convert.ToDouble(bar.Volume));
                barMetric.VolAlmaSMA = GetPerc(volAlma - volSma, volSmaUpper - volSma);
                (barMetric.Volatility, barMetric.VolatilitySMA) = VolatilitySMA(bars.Take(SMA2_LENGTH).ToArray(), DefaultBarFn);
                stocksContext.BarMetrics.Add(barMetric);
            }
            await stocksContext.SaveChangesAsync(_appCancellation.Token);
        }
        internal static (double curVolatility, double volatilitySMA) VolatilitySMA(HistoryBar[] barsDesc, Func<HistoryBar, double> barFn)
        {
            double volatilityMultiplier = Math.Sqrt(252);
            int size = barsDesc.Length / 2;
            var stdevs = new double[size];
            for(var windex = 0; windex < size; windex++)
            {
                var logreturns = new double[size];
                for (var i = 0; i < size; i++)
                {
                    logreturns[i] = Math.Log(barFn(barsDesc[i + windex]) / barFn(barsDesc[i + windex + 1]));
                }
                var (avg, stdev) = logreturns.CalculateAvgStDev();
                stdevs[windex] = stdev * volatilityMultiplier;
            }
            var (sma, smaUpper, smaLower) = BollingerBands(stdevs, std => std);
            var curVolatility = stdevs[0] * 100;
            var volitilitySMA = GetPerc(stdevs[0] - sma, smaUpper - sma);
            return (curVolatility, volitilitySMA);
        }
        private double GetWeekTrend(HistoryBar[] barsAsc)
        {
            var size = (int)Math.Floor(Convert.ToDouble(barsAsc.Length) / 10);

            var initialPrice = barsAsc[0].Price();
            var currentMin = 0.0;
            var slopes = new List<double>();
            for (var i = 0; i < barsAsc.Length; i += size)
            {
                var min = (barsAsc.Skip(i).Take(size).Min(b => b.LowPrice) - initialPrice) * 100 / initialPrice;
                slopes.Add(min - currentMin);
                currentMin = min;
            }
            return slopes.Reverse<double>().ToArray().ApplyAlma();
        }

        private static double DefaultBarFn(HistoryBar bar) => bar.Price();
        private static (double sma, double smaUpper, double smaLower) BollingerBands<T>(T[] bars, Func<T, double> barFn)
        {
            var sma = bars.Aggregate(0.0, (acc, bar) => acc + barFn(bar)) / bars.Length;
            var stdev = Math.Sqrt(bars.Aggregate(0.0, (acc, bar) => acc + Math.Pow(barFn(bar) - sma, 2)) / bars.Length);
            var smaUpper = sma + (stdev * 2.5);
            var smaLower = sma - (stdev * 2.5);
            return (sma, smaUpper, smaLower);
        }
        private static double GetPerc(double num, double denom)
        {
            if (denom == 0) { return 0.0; }
            var perc = num / denom;
            return perc * 100;
        }
#if DEBUG
        public async Task GenerateMetricsExternal(bool collectHistory = true)
        {
            var tickers = await _tickerService.GetFullTickerList();
            if (collectHistory)
            {
                await StartCollection(tickers);
            }
            await GenerateMetrics(tickers);
        }
        public async Task GenerateMetricsExternal(string symbol, bool collectHistory = true)
        {
            var tickers = await _tickerService.GetTickers(new[] {symbol});
            if (collectHistory)
            {
                await StartCollection(tickers);
            }
            await GenerateMetrics(tickers);
        }
#endif
    }
}
