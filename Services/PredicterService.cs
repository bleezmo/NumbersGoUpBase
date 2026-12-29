using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace NumbersGoUp.Services
{
    public class PredicterService
    {
        public const int FEATURE_HISTORY_DAY = 7;
        /// <summary>Schwab's symbol for the S&amp;P 500, whose record closes the cash reserve can wait for.</summary>
        public const string RECORD_INDEX = "$SPX";
        /// <summary>Where the index's history starts, so that its records are all-time ones. Schwab has it from 1990.</summary>
        private static readonly DateTime RECORD_INDEX_FROM = new(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private readonly ILogger<PredicterService> _logger;
        private readonly IAppCancellation _appCancellation;
        private readonly IBrokerService _brokerService;
        private readonly IStocksContextFactory _contextFactory;

        public double EncouragementMultiplier { get; set; }

        public PredicterService(IAppCancellation appCancellation, ILogger<PredicterService> logger, IBrokerService brokerService, 
                                IStocksContextFactory contextFactory, IConfiguration configuration)
        {
            _logger = logger;
            _appCancellation = appCancellation;
            _brokerService = brokerService;
            _contextFactory = contextFactory;
        }
        internal TimeProvider Clock { get; set; } = TimeProvider.System;
        /// <summary>
        /// Today's market bullishness and bullish run length (<see cref="MarketTrend"/>), from the last 400 days of daily closes;
        /// null when there aren't enough days with <see cref="MarketTrend.MIN_TICKERS_PER_DAY"/> tickers or the latest is over a week old.
        /// Virtual so RebalancerService can be tested with a fixed market.
        /// </summary>
        public virtual async Task<(double Bullish, int Streak)?> GetMarketTrend() =>
            await LoadMarketTrend(400) is (_, double[] bullish, int[] streak) ? (bullish[^1], streak[^1]) : null;
        /// <summary>
        /// The market bullishness of the last marketDays days up to today, oldest first (fewer if there isn't that much history);
        /// null when <see cref="GetMarketTrend"/> is.
        /// </summary>
        public virtual async Task<double[]> GetMarketBullishHistory(int marketDays) =>
            await LoadMarketTrend(CalendarDays(marketDays)) is (_, double[] bullish, _) ? bullish.Skip(MarketTrend.SLOW_DAYS - 1).TakeLast(marketDays).ToArray() : null;
        /// <summary>
        /// As <see cref="GetMarketBullishHistory"/>, with whether the S&amp;P 500 (<see cref="RECORD_INDEX"/>) closed at an all-time high on
        /// each day. Null when either is unavailable, or the index's prices don't cover those days.
        /// </summary>
        public virtual async Task<(double Bullish, bool RecordHigh)[]> GetMarketRecordHistory(int marketDays)
        {
            if (await LoadMarketTrend(CalendarDays(marketDays)) is not (long[] allDays, double[] bullish, _)) { return null; }
            var days = allDays.Skip(MarketTrend.SLOW_DAYS - 1).TakeLast(marketDays).ToArray();
            (long Millis, double Close)[] closes;
            try
            {
                closes = (await _brokerService.GetBarHistoryDay(RECORD_INDEX, RECORD_INDEX_FROM)).Select(b => (b.BarDayMilliseconds, b.ClosePrice)).OrderBy(c => c.BarDayMilliseconds).ToArray();
            }
            catch (Exception e) when (!_appCancellation.IsCancellationRequested)
            {
                _logger.LogError(e, $"Unable to retrieve the price history of {RECORD_INDEX}");
                return null;
            }
            if (closes.Length == 0 || MarketTrend.Date(closes[0].Millis) >= MarketTrend.Date(days[0]) || MarketTrend.Date(closes[^1].Millis) < MarketTrend.Date(days[^1]))
            {
                _logger.LogError($"The price history of {RECORD_INDEX} {(closes.Length == 0 ? "is empty" : $"({MarketTrend.Date(closes[0].Millis):yyyy-MM-dd} to {MarketTrend.Date(closes[^1].Millis):yyyy-MM-dd}) doesn't cover {MarketTrend.Date(days[0]):yyyy-MM-dd} to {MarketTrend.Date(days[^1]):yyyy-MM-dd}")}");
                return null;
            }
            var records = MarketTrend.RecordHighs(days, closes);
            return bullish.TakeLast(days.Length).Zip(records).ToArray();
        }
        /// <summary>Calendar days that hold this many market days plus the slow average's warm-up, with room for holidays.</summary>
        private static int CalendarDays(int marketDays) => Math.Max(400, (int)((marketDays + MarketTrend.SLOW_DAYS) * 1.5) + 14);
        private async Task<(long[] Days, double[] Bullish, int[] Streak)?> LoadMarketTrend(int calendarDays)
        {
            var since = Clock.GetUtcNow().AddDays(-calendarDays).ToUnixTimeMilliseconds();
            List<(string Symbol, long Millis, double Close)> rows;
            using (var stocksContext = _contextFactory.CreateDbContext())
            {
                rows = (await stocksContext.HistoryBars.Where(b => b.BarDayMilliseconds > since)
                                                     .Select(b => new { b.Symbol, b.BarDayMilliseconds, b.ClosePrice })
                                                     .ToListAsync(_appCancellation.Token))
                       .Select(b => (b.Symbol, b.BarDayMilliseconds, b.ClosePrice)).ToList();
            }
            var trend = MarketTrend.Compute(rows.GroupBy(r => r.Symbol).Select(g => g.Select(r => (r.Millis, r.Close))));
            var last = trend.Days.Length - 1;
            if (last < MarketTrend.SLOW_DAYS - 1)
            {
                _logger.LogWarning($"Market trend needs {MarketTrend.SLOW_DAYS} days of history; found {trend.Days.Length}");
                return null;
            }
            if (Clock.GetUtcNow().ToUnixTimeMilliseconds() - trend.Days[last] > 7L * 24 * 60 * 60 * 1000)
            {
                _logger.LogWarning($"Market trend is out of date: latest day {DateTimeOffset.FromUnixTimeMilliseconds(trend.Days[last]):yyyy-MM-dd}");
                return null;
            }
            return trend;
        }
        // Virtual so RebalancerService can be tested with fixed predictions.
        public virtual async Task<Prediction> Predict(Ticker ticker)
        {
            var symbol = ticker.Symbol;
            BarMetric[] barMetrics;
            try
            {
                if (!IsValidTicker(ticker))
                {
                    // Averages are recalculated every run, so this means too little history (e.g. a newly added ticker).
                    _logger.LogWarning($"Ticker {ticker.Symbol} has invalid metric averages");
                    return null;
                }
                using (var stocksContext = _contextFactory.CreateDbContext())
                {
                    barMetrics = await stocksContext.BarMetrics.Where(p => p.Symbol == symbol).OrderByDescending(b => b.BarDayMilliseconds).Take(FEATURE_HISTORY_DAY)
                                                     .Include(b => b.HistoryBar).ToArrayAsync(_appCancellation.Token);
                }
                if (barMetrics.Length != FEATURE_HISTORY_DAY)
                {
                    _logger.LogError($"BarMetrics for {symbol} did not return the required history (retrieved {barMetrics.Length} results). returning default prediction");
                    if (barMetrics.Length == 0)
                    {
                        _logger.LogError($"BarMetrics for {symbol} did not return any history. Assume ticker is no longer valid.");
                        return null;
                    }
                    return null;
                }
                DateTime checkDay = (await _brokerService.GetLastMarketDay()).Date.AddDays(-1);
                if (barMetrics[0].BarDay.CompareTo(checkDay) < 0)
                {
                    _logger.LogError($"BarMetrics data for {symbol} isn't up to date! Returning default prediction.");
                    return null;
                }
                return new Prediction
                {
                    BuyMultiplier = Math.Round(Predict(ticker, barMetrics, true), 3, MidpointRounding.AwayFromZero),
                    SellMultiplier = Math.Round(Predict(ticker, barMetrics, false), 3, MidpointRounding.AwayFromZero),
                    RecentBarMetric = barMetrics[0]
                };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"Error retrieving metrics for {symbol}");
            }
            return null;
        }
        /// <summary>
        /// The stock's log gap (<see cref="LogGapBuys"/>) on the day of this metric; null when it can't be worked out.
        /// Virtual so RebalancerService can be tested with fixed gaps.
        /// </summary>
        public virtual async Task<double?> GetLogGap(string symbol, long barDayMilliseconds)
        {
            try
            {
                using var stocksContext = _contextFactory.CreateDbContext();
                var bars = await stocksContext.HistoryBars.Where(b => b.Symbol == symbol && b.BarDayMilliseconds <= barDayMilliseconds)
                                              .OrderByDescending(b => b.BarDayMilliseconds).Take(LogGapBuys.BARS).AsNoTracking().ToArrayAsync(_appCancellation.Token);
                return LogGapBuys.Gap(bars);
            }
            catch (Exception ex) when (!_appCancellation.IsCancellationRequested)
            {
                _logger.LogError(ex, $"Error retrieving prices for the log gap of {symbol}");
                return null;
            }
        }
        public double Predict(Ticker ticker, BarMetric[] barMetrics, bool buy)
        {
            if (barMetrics.Length == FEATURE_HISTORY_DAY)
            {
                double pricePrediction;

                if (buy)
                {
                    pricePrediction = barMetrics[0].SMASMA.ZeroReduce(ticker.SMASMAAvg + ticker.SMASMAStDev, ticker.SMASMAAvg - ticker.SMASMAStDev) *
                                        (1 - barMetrics[0].SMA2SMA.DoubleReduce(ticker.SMA2SMAAvg, ticker.SMA2SMAAvg - ticker.SMA2SMAStDev)) *
                                        barMetrics.CalculateVelocity(b => b.AlmaSMA).ZeroReduce(ticker.AlmaVelStDev, -ticker.AlmaVelStDev) *
                                     barMetrics.CalculateAcceleration(b => b.AlmaSMA).DoubleReduce(0, -ticker.AlmaVelStDev) *
                                        (1 - barMetrics[0].AlmaSMA.DoubleReduce(ticker.AlmaSmaAvg, ticker.AlmaSmaAvg - ticker.AlmaSmaStDev));
                    pricePrediction += (1 - pricePrediction) * pricePrediction * (1 - barMetrics[0].SMA2SMA.DoubleReduce(100, -100));
                    if (pricePrediction > 0.25)
                    {
                        _logger.LogInformation($"Buy {pricePrediction:G4} for {ticker.Symbol}: AlmaSMA3:{barMetrics[0].AlmaSMA:G4} VolatilitySMA: {barMetrics[0].VolatilitySMA} Velocity:{barMetrics.CalculateAvgVelocity(b => b.VolatilitySMA)}");
                    }
                }
                else
                {
                    pricePrediction = barMetrics[0].SMASMA.ZeroReduce(ticker.SMASMAAvg + ticker.SMASMAStDev, ticker.SMASMAAvg - ticker.SMASMAStDev) *
                                     barMetrics[0].SMA2SMA.DoubleReduce(ticker.SMA2SMAStDev + ticker.SMA2SMAAvg, ticker.SMA2SMAAvg) *
                                     barMetrics.CalculateVelocity(b => b.AlmaSMA).ZeroReduce(ticker.AlmaVelStDev, -ticker.AlmaVelStDev) *
                                        (1 - barMetrics.CalculateAcceleration(b => b.AlmaSMA).DoubleReduce(ticker.AlmaVelStDev, 0)) *
                                     barMetrics[0].AlmaSMA.DoubleReduce(ticker.AlmaSmaAvg + ticker.AlmaSmaStDev, ticker.AlmaSmaAvg);
                    pricePrediction += (1 - pricePrediction) * pricePrediction * barMetrics[0].SMA2SMA.DoubleReduce(100, -100);
                    if (pricePrediction > 0.25)
                    {
                        _logger.LogInformation($"Sell {pricePrediction:G4} for {ticker.Symbol}: AlmaSMA3:{barMetrics[0].AlmaSMA:G4} VolatilitySMA: {barMetrics[0].VolatilitySMA} Velocity:{barMetrics.CalculateAvgVelocity(b => b.VolatilitySMA)}");
                    }
                }

                if (buy)
                {
                    pricePrediction *= EncouragementMultiplier.DoubleReduce(0, -1);
                    pricePrediction += (1 - pricePrediction) * EncouragementMultiplier.DoubleReduce(1, 0);
                }
                else
                {
                    pricePrediction *= 1 - EncouragementMultiplier.DoubleReduce(1, 0);
                    pricePrediction += (1 - pricePrediction) * (1 - EncouragementMultiplier.DoubleReduce(0, -1));
                }

                return pricePrediction;
            }
            return 0.0;
        }
        private bool IsValidTicker(Ticker ticker) => ticker.AlmaSmaStDev > 0 && ticker.AlmaVelStDev > 0 && ticker.SMASMAStDev > 0 && ticker.SMAVelStDev > 0;

    }
    public class Prediction
    {
        public double SellMultiplier { get; set; }
        public double BuyMultiplier { get; set; }
        public BarMetric RecentBarMetric { get; set; }
    }
}