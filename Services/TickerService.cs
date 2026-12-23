using Microsoft.Extensions.Configuration;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace NumbersGoUp.Services
{
    public class TickerService
    {
        public const int PERFORMANCE_AVGS_LOOKBACK = 375;


        private const double DEFAULT_PICK_WEIGHT = 0.1;

        private readonly IAppCancellation _appCancellation;
        private readonly ILogger<TickerService> _logger;
        private readonly IBrokerService _brokerService;
        private readonly IStocksContextFactory _contextFactory;
        private readonly IRuntimeSettings _runtimeSettings;
        private readonly ITickerPickProcessor _tickerPickProcessor;
        private readonly double _pickWeight;

        /// <summary>Source of the current time. System clock in production; tests substitute a fixed one.</summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        public TickerService(IStocksContextFactory contextFactory, IRuntimeSettings runtimeSettings, IAppCancellation appCancellation, 
                                ILogger<TickerService> logger, IBrokerService brokerService, ITickerPickProcessor tickerPickProcessor, IConfiguration configuration)
        {
            _appCancellation = appCancellation;
            _logger = logger;
            _brokerService = brokerService;
            _contextFactory = contextFactory;
            _runtimeSettings = runtimeSettings;
            _tickerPickProcessor = tickerPickProcessor;
            var scoreSettings = TickerScoreSettings.From(configuration);
            _pickWeight = scoreSettings.Enabled ? scoreSettings.PickWeight
                        : double.TryParse(configuration[EnvParamKeys.PICK_WEIGHT], out var pickWeight) ? pickWeight : DEFAULT_PICK_WEIGHT;
        }
        public async Task<IEnumerable<Ticker>> GetTickers()
        {
            using (var stocksContext = _contextFactory.CreateDbContext())
            {
                var tickers = await stocksContext.Tickers.Where(t => t.PerformanceVector > 0)
                                                  .OrderByDescending(t => t.PerformanceVector).ToListAsync(_appCancellation.Token);
                return tickers;
            }
        }
        public async Task<IEnumerable<Ticker>> GetTickers(string[] symbols)
        {
            using (var stocksContext = _contextFactory.CreateDbContext())
            {
                var tickers = await stocksContext.Tickers.Where(t => symbols.Contains(t.Symbol)).ToListAsync(_appCancellation.Token);
                return tickers;
            }
        }
        public async Task<IEnumerable<Ticker>> GetFullTickerList()
        {
            using(var stocksContext = _contextFactory.CreateDbContext())
            {
                var tickers = await stocksContext.Tickers.ToListAsync(_appCancellation.Token);
                return tickers;
            }
        }
        public async Task LoadTickers()
        {
            try
            {
                await Load();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "error occurred when loading ticker data");
                throw;
            }
        }

        public async Task ApplyAverages()
        {
            var now = Clock.GetUtcNow();
            // Runs every day. (It used to run only on Thursdays to keep Azure Functions runs short.)
            {
                using (var stocksContext = _contextFactory.CreateDbContext())
                {
                    var nowMillis = now.ToUnixTimeMilliseconds();
                    var tickers = await stocksContext.Tickers.ToListAsync(_appCancellation.Token);
                    foreach (var ticker in tickers)
                    {
                        var bars = await stocksContext.BarMetrics.Where(b => b.Symbol == ticker.Symbol).OrderByDescending(b => b.BarDayMilliseconds).Take(PERFORMANCE_AVGS_LOOKBACK).ToArrayAsync(_appCancellation.Token);
                        if (!bars.Any())
                        {
                            _logger.LogError($"No bar metric history found for {ticker.Symbol}");
                            continue;
                        }
                        if (bars.Length < PERFORMANCE_AVGS_LOOKBACK)
                        {
                            _logger.LogError($"Insufficient bar metric history for {ticker.Symbol}");
                            continue;
                        }
                        ticker.SMASMAAvg = bars.Average(b => b.SMASMA);
                        ticker.SMASMAStDev = Math.Sqrt(bars.Sum(b => Math.Pow(b.SMASMA - ticker.SMASMAAvg, 2)) / bars.Length);

                        ticker.SMA2SMAAvg = bars.Average(b => b.SMA2SMA);
                        ticker.SMA2SMAStDev = Math.Sqrt(bars.Sum(b => Math.Pow(b.SMA2SMA - ticker.SMA2SMAAvg, 2)) / bars.Length);

                        ticker.AlmaSmaAvg = bars.Average(b => b.AlmaSMA);
                        ticker.AlmaSmaStDev = Math.Sqrt(bars.Sum(b => Math.Pow(b.AlmaSMA - ticker.AlmaSmaAvg, 2)) / bars.Length);

                        ticker.ProfitLossAvg = bars.Average(b => b.ProfitLossPerc);
                        ticker.ProfitLossStDev = Math.Sqrt(bars.Sum(b => Math.Pow(b.ProfitLossPerc - ticker.ProfitLossAvg, 2)) / bars.Length);

                        ticker.AlmaVelStDev = bars.CalculateVelocityStDev(b => b.AlmaSMA);
                        ticker.SMAVelStDev = bars.CalculateVelocityStDev(b => b.SMASMA);

                        (ticker.WeekTrendAvg, ticker.WeekTrendStDev) = bars.CalculateAvgStDev(b => b.WeekTrend);
                        ticker.WeekTrendVelStDev = bars.CalculateVelocityStDev(b => b.WeekTrend);

                        ticker.LastCalculatedAvgs = now.UtcDateTime;
                        ticker.LastCalculatedAvgsMillis = nowMillis;
                        stocksContext.Tickers.Update(ticker);
                    }
                    await stocksContext.SaveChangesAsync(_appCancellation.Token);
                }
            }
        }
        public async Task Load()
        {
            var now = Clock.GetUtcNow();
            // Runs every day. (It used to run only on Wednesdays to keep Azure Functions runs short.)
            {
                _logger.LogInformation($"Running ticker performance check using PickWeight: {_pickWeight}");
                await _brokerService.Ready();
                var nowMillis = now.ToUnixTimeMilliseconds();
                var positions = await _brokerService.GetPositions();
                var tickerPicks = await _tickerPickProcessor.GetTickers();
                using (var stocksContext = _contextFactory.CreateDbContext())
                {
                    var tickers = await stocksContext.Tickers.ToArrayAsync(_appCancellation.Token);
                    var bankTickers = await stocksContext.TickerBank.ToArrayAsync(_appCancellation.Token);
                    var count = tickers.Length;
                    foreach (var tickerPick in tickerPicks)
                    {
                        var bankTicker = bankTickers.FirstOrDefault(t => t.Symbol == tickerPick.Symbol);
                        var ticker = tickers.FirstOrDefault(t => t.Symbol == tickerPick.Symbol);
                        if(ticker != null && bankTicker != null)
                        {
                            TickerCopy(ticker, bankTicker);
                            ticker.PerformanceVector = (_pickWeight * tickerPick.Score) + ((1 - _pickWeight) * bankTicker.PerformanceVector);
                            ticker.LastCalculated = now.UtcDateTime;
                            ticker.LastCalculatedMillis = nowMillis;
                            ticker.LastCalculatedPerformance = now.UtcDateTime;
                            ticker.LastCalculatedPerformanceMillis = nowMillis;
                            stocksContext.Tickers.Update(ticker);
                        }
                        else if(ticker == null && bankTicker != null)
                        {
                            if(tickerPick.Score > 0)
                            {
                                ticker = new Ticker
                                {
                                    Symbol = bankTicker.Symbol,
                                    LastCalculated = now.UtcDateTime,
                                    LastCalculatedMillis = nowMillis,
                                    LastCalculatedPerformance = now.UtcDateTime,
                                    LastCalculatedPerformanceMillis = nowMillis
                                };
                                TickerCopy(ticker, bankTicker);
                                ticker.PerformanceVector = (_pickWeight * tickerPick.Score) + ((1 - _pickWeight) * bankTicker.PerformanceVector);
                                stocksContext.Tickers.Add(ticker);
                            }
                        }
                        else if(ticker != null && bankTicker == null)
                        {
                            ticker.PerformanceVector = Math.Max(_pickWeight * tickerPick.Score, ticker.PerformanceVector - ScoreDecay(ticker, now));
                            ticker.LastCalculated = now.UtcDateTime;
                            ticker.LastCalculatedMillis = nowMillis;
                            ticker.LastCalculatedPerformance = now.UtcDateTime;
                            ticker.LastCalculatedPerformanceMillis = nowMillis;
                            stocksContext.Tickers.Update(ticker);
                        }
                        else if (positions.Any(p => p.Symbol == tickerPick.Symbol))
                        {
                            _logger.LogError($"Invalid state for ticker pick {tickerPick.Symbol}");
                        }
                    }
                    await stocksContext.SaveChangesAsync(_appCancellation.Token);
                    foreach(var ticker in tickers)
                    {
                        var tickerPick = tickerPicks.FirstOrDefault(t => t.Symbol == ticker.Symbol && t.Score > 0);
                        if(tickerPick == null)
                        {
                            var hasPosition = positions.Any(p => p.Symbol == ticker.Symbol);
                            var bankTicker = bankTickers.FirstOrDefault(t => t.Symbol == ticker.Symbol);
                            if(bankTicker == null && hasPosition)
                            {
                                ticker.PerformanceVector = Math.Max(ticker.PerformanceVector - ScoreDecay(ticker, now), 0);
                                ticker.LastCalculated = now.UtcDateTime;
                                ticker.LastCalculatedMillis = nowMillis;
                                ticker.LastCalculatedPerformance = now.UtcDateTime;
                                ticker.LastCalculatedPerformanceMillis = nowMillis;
                                stocksContext.Tickers.Update(ticker);
                            }
                            else if (bankTicker != null && hasPosition)
                            {
                                var pv = ticker.PerformanceVector;
                                TickerCopy(ticker, bankTicker);
                                ticker.PerformanceVector = Math.Max(pv - ScoreDecay(ticker, now), 0);
                                ticker.LastCalculated = now.UtcDateTime;
                                ticker.LastCalculatedMillis = nowMillis;
                                ticker.LastCalculatedPerformance = now.UtcDateTime;
                                ticker.LastCalculatedPerformanceMillis = nowMillis;
                                stocksContext.Tickers.Update(ticker);
                            }
                            else if (!hasPosition)
                            {
                                stocksContext.Tickers.Remove(ticker);
                            }
                        }
                    }
                    foreach(var position in positions)
                    {
                        var hasTicker = tickers.Any(t => t.Symbol == position.Symbol);
                        var bankTicker = bankTickers.FirstOrDefault(t => t.Symbol == position.Symbol);
                        var hasTickerPick = tickerPicks.Any(t => t.Symbol == position.Symbol && t.Score > 0);
                        if(bankTicker != null && !hasTickerPick && !hasTicker)
                        {
                            //a position was unknowingly added. this can happen when ticker symbols change or spinoffs occur
                            var ticker = new Ticker
                            {
                                Symbol = bankTicker.Symbol,
                                LastCalculated = now.UtcDateTime,
                                LastCalculatedMillis = nowMillis,
                                LastCalculatedPerformance = now.UtcDateTime,
                                LastCalculatedPerformanceMillis = nowMillis
                            };
                            TickerCopy(ticker, bankTicker);
                            ticker.PerformanceVector = bankTicker.PerformanceVector;
                            stocksContext.Tickers.Add(ticker);
                        }
                    }
                    await stocksContext.SaveChangesAsync(_appCancellation.Token);
                }
            }
        }
        /// <summary>Score lost per week by a ticker that is held but no longer picked, or picked but not in the bank.</summary>
        public const double WEEKLY_SCORE_DECAY = 5;

        /// <summary>
        /// Decay in proportion to the time since the ticker's score was last updated, so the pace is 5 points a week
        /// however often the refresh runs (it used to run once a week and subtract 5).
        /// </summary>
        internal static double ScoreDecay(Ticker ticker, DateTimeOffset now)
        {
            var last = ticker.LastCalculatedPerformance.HasValue ? DateTime.SpecifyKind(ticker.LastCalculatedPerformance.Value, DateTimeKind.Utc) : now.UtcDateTime.AddDays(-1);
            return WEEKLY_SCORE_DECAY * Math.Max(now.UtcDateTime.Subtract(last).TotalDays, 0) / 7;
        }
        private static void TickerCopy(Ticker ticker, BankTicker bankTicker)
        {
            ticker.Sector = bankTicker.Sector;
            ticker.DividendYield = bankTicker.DividendYield;
            ticker.Earnings = bankTicker.Earnings;
            ticker.PerformanceVector = 0;
        }
    }
}
