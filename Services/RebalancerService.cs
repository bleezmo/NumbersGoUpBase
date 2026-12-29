using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Services;
using NumbersGoUp.Utils;
using MyUtils = NumbersGoUp.Utils.Utils;

namespace NumbersGoUpBase.Services
{
    public class RebalancerService
    {
        /// <summary>
        /// Cash to set aside, in dollars. It counts as neither equity nor cash for everything else: targets, the position cap, the cash
        /// reserve and the daily buy limit are worked out on what is left, so a balance equal to the minimum is no cash at all.
        /// </summary>
        public double CashMinimum { get; }
        /// <summary>The part of the account to work with once the <see cref="CashMinimum"/> is set aside.</summary>
        public Balance WithoutCashMinimum(Balance balance) => new()
        {
            TradeableEquity = balance.TradeableEquity - Math.Max(CashMinimum, 0),
            TradableCash = balance.TradableCash - Math.Max(CashMinimum, 0)
        };
        private readonly int MAX_TICKER_COUNT;
        private readonly ILogger<PredicterService> _logger;
        private readonly TickerService _tickerService;
        private readonly PredicterService _predicterService;
        private readonly double _encouragementMultiplier;
        private readonly CashReserveSettings _cashReserve;
        private readonly FixedCashSettings _fixedCash;
        private readonly PositionCapSettings _positionCap;
        private readonly bool _spreadBuys;
        private readonly bool _logGapBuys;
        private readonly OffListSellingSettings _offListSelling;
        private readonly IOffListHoldingStore _offListHoldings;
        /// <summary>Source of the current time. System clock in production; tests substitute a fixed one.</summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;
        /// <summary>Cash to keep for the reserve or fixed cash as of the last rebalance, in dollars; 0 when both are off. The trader doesn't buy into it.</summary>
        public double CashReserveTarget { get; protected set; }

        public RebalancerService(ILogger<PredicterService> logger, TickerService tickerService, IConfiguration configuration, 
                                 PredicterService predicterService, IOffListHoldingStore offListHoldings = null)
        {
            _logger = logger;
            _tickerService = tickerService;
            _predicterService = predicterService;
            CashMinimum = double.TryParse(configuration[EnvParamKeys.CASH_MIN], out var cashMinimum) ? cashMinimum : 0;
            MAX_TICKER_COUNT = int.TryParse(configuration[EnvParamKeys.MAX_TICKER_COUNT], out var maxTickerCount) ? maxTickerCount : 50;
            _encouragementMultiplier = Math.Min(Math.Max(double.TryParse(configuration[EnvParamKeys.ENCOURAGEMENT_MULTIPLIER], out var encouragementMultiplier) ? encouragementMultiplier : 0, -1), 1);
            _cashReserve = CashReserveSettings.From(configuration);
            _fixedCash = FixedCashSettings.From(configuration);
            _positionCap = PositionCapSettings.From(configuration);
            _spreadBuys = SpreadBuys.IsEnabled(configuration);
            _logGapBuys = LogGapBuys.IsEnabled(configuration);
            _offListSelling = OffListSellingSettings.From(configuration);
            _offListHoldings = offListHoldings;
        }
        // Virtual so TraderService can be tested with fixed rebalance decisions.
        public virtual async Task<IEnumerable<StockRebalancer>> Rebalance(IEnumerable<Position> positions, Balance balance)
        {
            var available = WithoutCashMinimum(balance);
            var equity = available.TradeableEquity;
            var cash = available.TradableCash;
            CashReserveTarget = 0;
            if (equity < 1)
            {
                _logger.LogError($"No equity available{(CashMinimum > 0 ? $" beyond the {CashMinimum:C2} cash minimum" : "")}! Skipping rebalance.");
                return Enumerable.Empty<StockRebalancer>();
            }
            if (balance.TradableCash < CashMinimum && (CashMinimum > 0 || cash < 0))
            {
                if (CashMinimum > 0)
                {
                    _predicterService.EncouragementMultiplier = Math.Min(_encouragementMultiplier, Math.Max(balance.TradableCash / CashMinimum, 0) - 1);
                }
                else if (cash < 0)
                {
                    // The deeper the overdraft, the stronger the push to sell: -1 once it reaches 5% of equity.
                    // (Previously "... - 1", which treated a tiny overdraft as the worst case and a large one as normal.)
                    _predicterService.EncouragementMultiplier = Math.Min(_encouragementMultiplier, -Math.Min(Math.Abs(cash) * 20 / equity, 1));
                }
            }
            else
            {
                _predicterService.EncouragementMultiplier = _encouragementMultiplier;
            }
            var allTickers = await _tickerService.GetFullTickerList();
            foreach(var position in positions)
            {
                if(!allTickers.Any(t => t.Symbol == position.Symbol))
                {
                    _logger.LogError($"Ticker not found for position {position.Symbol}. Manual intervention required");
                }
            }
            var performanceCutoff = allTickers.Count() > MAX_TICKER_COUNT ? allTickers.OrderByDescending(t => t.PerformanceVector).Skip(MAX_TICKER_COUNT).First().PerformanceVector : 0;
            var selectedTickersBuffer = new List<PerformanceTicker>();
            foreach(var ticker in allTickers)
            {
                var meetsConditions = ticker.PerformanceVector > performanceCutoff;
                if (meetsConditions)
                {
                    selectedTickersBuffer.Add(new PerformanceTicker { Ticker = ticker, MeetsRequirements = true });
                }
                else if (positions.Any(p => p.Symbol == ticker.Symbol))
                {
                    //still have to pull in the ones we have positions for
                    selectedTickersBuffer.Add(new PerformanceTicker { Ticker = ticker });
                }
            }
            var selectedTickers = selectedTickersBuffer.OrderByDescending(t => t.Ticker.PerformanceVector).ToArray();
            var offListDays = await CountOffListDays(allTickers, selectedTickers, positions);
            double totalPerformance = 0.0;
            for (var i = 0; i < selectedTickers.Length; i++)
            {
                var performanceTicker = selectedTickers[i];
                var prediction = await _predicterService.Predict(performanceTicker.Ticker);
                if (prediction != null)
                {
                    prediction.SellMultiplier = prediction.SellMultiplier * (performanceTicker.MeetsRequirements ? 0.3 : 1);
                    prediction.BuyMultiplier = prediction.BuyMultiplier * (performanceTicker.MeetsRequirements ? 1 : 0);
                    if (offListDays != null && offListDays.TryGetValue(performanceTicker.Ticker.Symbol, out var days)) { prediction.SellMultiplier = OffListSelling.SellSignal(prediction.SellMultiplier, days, _offListSelling); }
                }
                performanceTicker.TickerPrediction = prediction;
                performanceTicker.Position = positions.FirstOrDefault(p => p.Symbol == performanceTicker.Ticker.Symbol);
                if(performanceTicker.Position != null && performanceTicker.TickerPrediction == null)
                {
                    _logger.LogError($"Position exists for {performanceTicker.Ticker.Symbol} but prediction returned null");
                }
                performanceTicker.FinalPerformance = PerformanceValue(performanceTicker) * MyUtils.AlmaNormalizedMultiplier(i, selectedTickers.Length, 0.4);
                totalPerformance += performanceTicker.FinalPerformance;
            }
            var rebalancers = new List<StockRebalancer>();
            if(totalPerformance == 0)
            {
                _logger.LogError("Total Performance calculation error. Cancelling rebalancer process.");
                return rebalancers;
            }
            var tickerEquity = equity * _predicterService.EncouragementMultiplier.DoubleReduce(0, -1);
            var barMetrics = new List<BarMetric>();
            var buySizes = new List<string>();
            foreach (var performanceTicker in selectedTickers)
            {
                var prediction = performanceTicker.TickerPrediction;
                if (prediction == null)
                {
                    continue;
                }
                if (prediction.RecentBarMetric != null) { barMetrics.Add(prediction.RecentBarMetric); }
                var calculatedPerformance = performanceTicker.FinalPerformance * performanceTicker.PerformanceMultiplier();
                var targetValue = totalPerformance > 0 ? Math.Round(tickerEquity * calculatedPerformance / totalPerformance, MidpointRounding.ToZero) : 0.0;
                var position = performanceTicker.Position;
                if (position == null && targetValue > 0 && performanceTicker.MeetsRequirements && cash > 0)
                {
                    var size = await BuySize(performanceTicker.Ticker.Symbol, prediction, buySizes);
                    if (size > 0) { rebalancers.Add(new StockRebalancer(performanceTicker.Ticker, targetValue * size, prediction)); }
                }
                else if (position != null && position.MarketValue.HasValue && position.MarketValue.Value > 0)
                {
                    var marketValue = position.MarketValue.Value;
                    if (offListDays != null && offListDays.ContainsKey(performanceTicker.Ticker.Symbol) && OffListSelling.SellsOut(marketValue, equity, prediction.SellMultiplier, _offListSelling))
                    {
                        // Exactly the market value, so the trader sells every share.
                        rebalancers.Add(new StockRebalancer(performanceTicker.Ticker, -marketValue, prediction) { Position = position });
                    }
                    else if (marketValue > 0)
                    {
                        var diffPerc = (targetValue - marketValue) * 100.0 / marketValue;
                        var diff = targetValue - marketValue;
                        if (diffPerc > 0)
                        {
                            if (performanceTicker.MeetsRequirements && cash > (position.AssetLastPrice ?? 0))
                            {
                                diffPerc *= (1 - prediction.SellMultiplier) * await BuySize(performanceTicker.Ticker.Symbol, prediction, buySizes);
                            }
                            else { diffPerc = 0; }
                        }
                        else if (targetValue > 0)
                        {
                            double sellModifier = 2;
                            if (position.UnrealizedProfitLossPercent.HasValue)
                            {
                                var plperc = position.UnrealizedProfitLossPercent.Value.DoubleReduce(1.1, -1, 2, -1.9);
                                sellModifier += plperc;
                            }
                            diffPerc *= Math.Max(prediction.SellMultiplier - prediction.BuyMultiplier, 0) / sellModifier;
                        }

                        const double diffCutoff = 10.0;

                        if (Math.Abs(diffPerc) > diffCutoff)
                        {
                            rebalancers.Add(new StockRebalancer(performanceTicker.Ticker, diff, prediction)
                            {
                                Position = position
                            });
                        }
                    }
                    else
                    {
                        _logger.LogError($"Stupid market value not positive, which is impossible. Ticker {position.Symbol}");
                    }
                }
                else if (cash > 0 && targetValue > 0)
                {
                    _logger.LogError($"Unable to rebalance {performanceTicker.Ticker.Symbol}. Position unavailable");
                }
            }
            if (buySizes.Count > 0) { _logger.LogInformation($"Log gap buys: {string.Join(", ", buySizes)}"); }
            if (balance.TradableCash < CashMinimum) { rebalancers = LimitSells(rebalancers, CashMinimum - balance.TradableCash); }
            if (_positionCap.Enabled)
            {
                rebalancers = PositionCap.Apply(rebalancers, selectedTickers, equity, _positionCap);
                foreach (var t in selectedTickers.Where(t => t.Position?.MarketValue > equity * _positionCap.Max))
                {
                    _logger.LogInformation($"Position cap: {t.Ticker.Symbol} is {t.Position.MarketValue / equity:P1} of equity, over the {_positionCap.Max:P0} cap");
                }
            }
            if (_fixedCash.Enabled)
            {
                CashReserveTarget = equity * _fixedCash.Share;
                _logger.LogInformation($"Fixed cash: target {_fixedCash.Share:P1} of equity ({CashReserveTarget:C2}), cash {cash:C2}{(CashMinimum > 0 ? $" besides the {CashMinimum:C2} minimum" : "")}");
                if (_cashReserve.Enabled) { _logger.LogWarning("The cash reserve is ignored while fixed cash is on"); }
                rebalancers = FixedCash.Apply(rebalancers, selectedTickers, equity, cash, CashReserveTarget, _fixedCash);
                var trims = rebalancers.Where(r => r.IsReserveTrim).ToArray();
                if (trims.Length > 0) { _logger.LogInformation($"Fixed cash: trimming {trims.Sum(r => -r.Diff):C2} from {trims.Length} holdings"); }
            }
            var reserveShare = 0.0;
            if (_cashReserve.Enabled && !_fixedCash.Enabled)
            {
                var trend = await _predicterService.GetMarketTrend();
                double rate = 0;
                if (trend is (double bullish, int streak))
                {
                    reserveShare = CashReserve.TargetShare(bullish, _cashReserve);
                    var fullShare = reserveShare;
                    var waiting = false;
                    var recordHistory = _cashReserve.WaitForRecordHigh ? await _predicterService.GetMarketRecordHistory(CashReserve.RecordHistoryDays(_cashReserve)) : null;
                    if (recordHistory is { Length: > 0 })
                    {
                        (reserveShare, waiting) = CashReserve.TargetShare(recordHistory, _cashReserve);
                    }
                    else if (_cashReserve.DailyTargetRise > 0 && await _predicterService.GetMarketBullishHistory(CashReserve.TargetHistoryDays(_cashReserve)) is { Length: > 0 } history)
                    {
                        reserveShare = CashReserve.TargetShare(history, _cashReserve);
                    }
                    rate = CashReserve.SellRate(streak, _cashReserve);
                    if (_cashReserve.WaitForRecordHigh && recordHistory is not { Length: > 0 })
                    {
                        // Today only: keeping cash for a day is easier to undo than spending a reserve that should have been kept.
                        _logger.LogError("Cash reserve: the S&P 500's record closes are unavailable; using the target as if it weren't waiting for one, without trimming");
                        rate = 0;
                    }
                    _logger.LogInformation($"Cash reserve: market bullishness {bullish:0.00}, {streak} bullish days in a row, target {reserveShare:P1} of equity ({equity * reserveShare:C2}){(waiting ? bullish < 0 ? ", waiting for a bullish market and a record S&P 500 close" : ", waiting for a record S&P 500 close" : reserveShare < fullShare ? $" rising gradually to {fullShare:P1}" : "")}, cash {cash:C2}{(CashMinimum > 0 ? $" besides the {CashMinimum:C2} minimum" : "")}");
                }
                else
                {
                    // Without the market measure, keep the neutral reserve but don't trim for it.
                    reserveShare = _cashReserve.Neutral;
                    _logger.LogError($"Cash reserve: market bullishness unavailable; holding the neutral reserve {reserveShare:P1} ({equity * reserveShare:C2}) without trimming");
                }
                CashReserveTarget = equity * reserveShare;
                if (reserveShare > 0)
                {
                    rebalancers = CashReserve.Apply(rebalancers, selectedTickers, equity, cash, CashReserveTarget, rate, _cashReserve);
                    var trims = rebalancers.Where(r => r.IsReserveTrim).ToArray();
                    if (trims.Length > 0) { _logger.LogInformation($"Cash reserve: trimming {trims.Sum(r => -r.Diff):C2} from {trims.Length} holdings"); }
                }
            }
            if (_spreadBuys)
            {
                var wanted = rebalancers.Sum(r => Math.Max(r.Diff, 0));
                rebalancers = SpreadBuys.Apply(rebalancers, cash - CashReserveTarget);
                var spread = rebalancers.Sum(r => Math.Max(r.Diff, 0));
                if (spread < wanted) { _logger.LogInformation($"Spread buys: {wanted:C2} of buys shrunk to {spread:C2} over {rebalancers.Count(r => r.Diff > 0)} stocks"); }
            }
            return rebalancers;
        }
        /// <summary>What <see cref="LogGapBuys"/> multiplies a buy by: 1 when it's off, or when the stock's gap isn't known.</summary>
        private async Task<double> BuySize(string symbol, Prediction prediction, List<string> sizes)
        {
            if (!_logGapBuys || prediction.RecentBarMetric == null) { return 1; }
            var gap = await _predicterService.GetLogGap(symbol, prediction.RecentBarMetric.BarDayMilliseconds);
            var size = gap.HasValue ? LogGapBuys.Size(gap.Value) : 1;
            sizes.Add($"{symbol} {size:0.00} ({(gap.HasValue ? $"gap {gap:0.0}" : "no gap")})");
            return size;
        }
        /// <summary>
        /// Market days in a row that each holding has been off the list and past the rank of <see cref="OffListSelling"/>, counting today.
        /// If the counts can't be read or saved, the rebalance goes on without the rule.
        /// </summary>
        private async Task<Dictionary<string, int>> CountOffListDays(IEnumerable<Ticker> allTickers, IEnumerable<PerformanceTicker> selectedTickers, IEnumerable<Position> positions)
        {
            if (_offListHoldings == null)
            {
                _logger.LogError("Off-list selling: nowhere to keep the day counts; rebalancing without it");
                return null;
            }
            try
            {
                var pastRank = allTickers.OrderByDescending(t => t.PerformanceVector).Skip(_offListSelling.PastRank).Select(t => t.Symbol).ToHashSet();
                var held = positions.Where(p => p.MarketValue > 0).Select(p => p.Symbol).ToHashSet();
                var due = selectedTickers.Where(t => !t.MeetsRequirements && held.Contains(t.Ticker.Symbol) && pastRank.Contains(t.Ticker.Symbol)).Select(t => t.Ticker.Symbol);
                var counts = OffListSelling.Count(await _offListHoldings.Load(), due, Clock.GetLocalNow().Date);
                await _offListHoldings.Save(counts);
                _logger.LogInformation($"Off-list selling: {counts.Count} holdings past rank {_offListSelling.PastRank}{(counts.Count > 0 ? $", up to {counts.Max(c => c.Days)} market days in a row" : "")}");
                return counts.ToDictionary(c => c.Symbol, c => c.Days);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Off-list selling: the day counts could not be read or saved; rebalancing without it");
                return null;
            }
        }
        /// <summary>
        /// Under the cash minimum (or overdrawn) every target shrinks, to nothing at worst, so nearly every holding asks to be sold. Keep
        /// only the sells needed to cover what's missing, lowest <see cref="SellValue"/> first, and make no buys.
        /// </summary>
        private static List<StockRebalancer> LimitSells(List<StockRebalancer> rebalancers, double missing)
        {
            var sells = rebalancers.Where(r => r.Diff < 0).OrderBy(SellValue).ToList();
            if (sells.Count == 0) { return rebalancers; }
            var result = new List<StockRebalancer>();
            foreach (var sell in sells)
            {
                if (missing <= 0) { break; }
                result.Add(sell);
                missing += sell.Diff;
            }
            return result;
        }

        private static double SellValue(StockRebalancer rebalancer)
        {
            var sellValue = rebalancer.Ticker.PerformanceVector;
            sellValue *= 1 + (rebalancer.Position.UnrealizedProfitLossPercent ?? 0);
            sellValue *= 1 - rebalancer.Prediction.RecentBarMetric.SMASMA.DoubleReduce(100, 0);
            return sellValue;
        }
        private static double PerformanceValue(PerformanceTicker performanceTicker)
        {
            double predictMultiplier = 0;
            if (performanceTicker.TickerPrediction != null)
            {
                predictMultiplier = Math.Max(performanceTicker.TickerPrediction.BuyMultiplier - performanceTicker.TickerPrediction.SellMultiplier, 0) * performanceTicker.Ticker.PerformanceVector.DoubleReduce(100, 0, 2, 0);
            }
            return performanceTicker.Ticker.PerformanceVector.DoubleReduce(100, 0, 8, 0) + predictMultiplier;
        }
    }
    public class PerformanceTicker
    {
        public Ticker Ticker { get; set; }
        public Prediction TickerPrediction { get; set; }
        public Position Position { get; set; }
        public bool MeetsRequirements { get; set; }
        public double FinalPerformance { get; set; }
        public virtual double PerformanceMultiplier()
        {
            return MeetsRequirements ? 1.0 : 0.9;
        }
    }

    public class StockRebalancer
    {
        public StockRebalancer(Ticker ticker, double diff, Prediction prediction)
        {
            Ticker = ticker;
            Diff = diff;
            Prediction = prediction;
        }
        public Ticker Ticker { get; }
        public string Symbol => Ticker.Symbol;
        public double Diff { get; }
        public Prediction Prediction { get; }
        public Position Position { get; set; }
        /// <summary>Shares to sell, when the sell was worked out in whole shares; otherwise the trader divides the diff by the price.</summary>
        public double? SellQty { get; init; }
        /// <summary>A trim to build the cash reserve (<see cref="CashReserve"/>) or <see cref="FixedCash"/>: it skips the sell cooldown and doesn't start one.</summary>
        public bool IsReserveTrim { get; init; }
    }
}
