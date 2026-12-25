using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;
using NumbersGoUpBase.Services;

namespace NumbersGoUp.Services
{
    public class TraderService
    {
        public const double MAX_COOLDOWN_DAYS = 35;
        private const string DISABLE_SELLS = "DisableSells";
        private const string DISABLE_BUYS = "DisableBuys";

        private readonly IAppCancellation _appCancellation;
        private readonly ILogger<TraderService> _logger;
        private readonly IBrokerService _brokerService;
        private readonly RebalancerService _rebalancerService;
        private readonly DataService _dataService;
        private readonly IStocksContextFactory _contextFactory;
        private readonly bool _disableBuys;
        private readonly bool _disableSells;
        private Account _account;

        /// <summary>Source of the current time. System clock in production; tests substitute a fixed one.</summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        public TraderService(IConfiguration configuration, IAppCancellation appCancellation, IHostEnvironment environment, ILogger<TraderService> logger, 
                             IBrokerService brokerService, RebalancerService rebalancerService, DataService dataService, IStocksContextFactory contextFactory)
        {
            _appCancellation = appCancellation;
            _logger = logger;
            _brokerService = brokerService;
            _rebalancerService = rebalancerService;
            _dataService = dataService;
            _contextFactory = contextFactory;
            _disableBuys = bool.TryParse(configuration[DISABLE_BUYS], out var disableBuys) ? disableBuys : false;
            _disableSells = bool.TryParse(configuration[DISABLE_SELLS], out var disableSells) ? disableSells : false;
        }
        public async Task Run()
        {
            _logger.LogInformation($"{nameof(TraderService)} awaiting broker service");
            await _brokerService.Ready();
            _logger.LogInformation("Running Trader");
            try
            {
                var marketOpen = await _brokerService.GetMarketOpen();
                if (Clock.GetLocalNow().DateTime.CompareTo(marketOpen.AddHours(-4)) > 0)
                {
                    _account = await _brokerService.GetAccount();
                    if (_account.Balance.LastEquity == 0)
                    {
                        _logger.LogError("Error retrieving equity value! Shutting down");
                        return;
                    }
                    var equity = _account.Balance.TradeableEquity;
                    var cash = _account.Balance.TradableCash;
                    var positions = await _brokerService.GetPositions();
                    var currentBarMetrics = new List<BarMetric>();
                    using (var stocksContext = _contextFactory.CreateDbContext())
                    {
                        foreach(var position in positions)
                        {
                            var barMetric = await stocksContext.BarMetrics.Where(b => b.Symbol == position.Symbol).OrderByDescending(m => m.BarDayMilliseconds).Take(1).FirstOrDefaultAsync(_appCancellation.Token);
                            if (barMetric != null) { currentBarMetrics.Add(barMetric); }
                            else { _logger.LogError($"Bar metric not found for position {position.Symbol}"); }
                        }
                    }

                    _logger.LogInformation("Running previous-day metrics");
                    await PreviousDayTradeMetrics();
                    if (cash < 0)
                    {
                        _logger.LogError("Negative cash balance!");
                    }
                    _logger.LogInformation("Running rebalancer");
                    var rebalancers = await _rebalancerService.Rebalance(positions, new Balance
                    {
                        TradeableEquity = equity,
                        TradableCash = cash
                    });
                    _logger.LogInformation("Running order executions");
                    await ExecuteOrders(rebalancers);
                    _logger.LogInformation("Cleaning up");
                    await CleanUp();
                    //await AccountPerformancePrint(positions);
                }
                else
                {
                    _logger.LogInformation("To early for trading.");
                }
            }
            catch (Exception e)
            {
                _logger.LogError(e, "error running trades");
                throw;
            }
            finally
            {
                _logger.LogInformation("Trades Completed");
            }
        }

        private async Task PreviousDayTradeMetrics()
        {
            var orders = await GetPreviousTradingDayFilledOrders();
            using var stocksContext = _contextFactory.CreateDbContext();
            foreach (var (order, brokerOrder) in orders)
            {
                var dayOfWeek = brokerOrder.FilledAt.Value.DayOfWeek;
                var daysToNextBuy = brokerOrder.OrderSide == OrderSide.Buy ? 7 : MAX_COOLDOWN_DAYS; 
                var daysToNextSell = brokerOrder.OrderSide == OrderSide.Sell ? 7 : MAX_COOLDOWN_DAYS;
                var lastBuyOrder = await stocksContext.OrderHistories.Where(o => o.Account == _account.AccountId && o.Symbol == order.Symbol && o.NextBuy != null).OrderByDescending(o => o.TimeLocalMilliseconds).Take(1).FirstOrDefaultAsync(_appCancellation.Token);
                var lastSellOrder = await stocksContext.OrderHistories.Where(o => o.Account == _account.AccountId && o.Symbol == order.Symbol && o.NextSell != null).OrderByDescending(o => o.TimeLocalMilliseconds).Take(1).FirstOrDefaultAsync(_appCancellation.Token);
                if(lastBuyOrder != null && brokerOrder.FilledAt.Value.CompareTo(lastBuyOrder.NextBuy.Value) < 0)
                {
                    daysToNextBuy = Math.Max((int)Math.Ceiling(lastBuyOrder.NextBuy.Value.Subtract(brokerOrder.FilledAt.Value).TotalDays), daysToNextBuy);
                }
                if (lastSellOrder != null && brokerOrder.FilledAt.Value.CompareTo(lastSellOrder.NextSell.Value) < 0)
                {
                    daysToNextSell = Math.Max((int)Math.Ceiling(lastSellOrder.NextSell.Value.Subtract(brokerOrder.FilledAt.Value).TotalDays), daysToNextSell);
                }
                // Cash reserve trims don't start cooldowns: no NextBuy/NextSell, so the previous ones still apply.
                var reserveTrim = order.Side == OrderSide.Sell && order.Multiplier == CashReserve.TRIM_ORDER_MULTIPLIER;
                var historyOrder = new DbOrderHistory
                {
                    Symbol = brokerOrder.Symbol,
                    Side = brokerOrder.OrderSide,
                    AvgFillPrice = brokerOrder.AverageFillPrice.Value,
                    FillQty = brokerOrder.FilledQuantity,
                    TimeLocal = brokerOrder.FilledAt.Value.ToUniversalTime(),
                    TimeLocalMilliseconds = new DateTimeOffset(brokerOrder.FilledAt.Value).ToUnixTimeMilliseconds(),
                    NextBuy = reserveTrim ? null : brokerOrder.FilledAt.Value.AddDays(daysToNextBuy).ToUniversalTime(),
                    NextSell = reserveTrim ? null : brokerOrder.FilledAt.Value.AddDays(daysToNextSell).ToUniversalTime(),
                    // Fill price relative to the position's average entry. A first buy has no entry price, so no gain or loss.
                    ProfitLossPerc = order.AvgEntryPrice > 0 ? ((brokerOrder.AverageFillPrice.Value / order.AvgEntryPrice) - 1) : 0,
                    Account = order.Account,
                    BrokerOrderId = order.BrokerOrderId
                };
                stocksContext.OrderHistories.Add(historyOrder);
            }
            await stocksContext.SaveChangesAsync(_appCancellation.Token);
        }
        private async Task<IEnumerable<(DbOrder dbOrder, BrokerOrder brokerOrder)>> GetPreviousTradingDayFilledOrders()
        {
            var lastMarketDay = await _brokerService.GetLastMarketDay();
            var lastMarketDayMillis = new DateTimeOffset(lastMarketDay.Date).ToUnixTimeMilliseconds();
            DbOrder[] orders;
            using (var stocksContext = _contextFactory.CreateDbContext())
            {
                orders = await stocksContext.Orders.Where(o => o.TimeLocalMilliseconds > lastMarketDayMillis && o.Account == _account.AccountId).Include(o => o.Ticker).ToArrayAsync(_appCancellation.Token);
                // A second run on the same day would otherwise record the same fills again.
                foreach (var order in orders.Where(o => o.BrokerOrderId == null)) { _logger.LogError($"The {order.Side} order for {order.Symbol} has no Schwab order id, so its fill can't be looked up"); }
                orders = orders.Where(o => o.BrokerOrderId != null).ToArray();
                var brokerOrderIds = orders.Select(o => o.BrokerOrderId).ToArray();
                var recorded = (await stocksContext.OrderHistories
                    .Where(h => h.Account == _account.AccountId && brokerOrderIds.Contains(h.BrokerOrderId))
                    .Select(h => h.BrokerOrderId)
                    .ToListAsync(_appCancellation.Token)).ToHashSet();
                if (recorded.Count > 0)
                {
                    _logger.LogInformation($"Skipping {recorded.Count} order(s) already recorded in order history");
                    orders = orders.Where(o => !recorded.Contains(o.BrokerOrderId)).ToArray();
                }
            }
            var brokerOrders = await Task.WhenAll(orders.Select<DbOrder, Task<(DbOrder dbOrder, BrokerOrder brokerOrder)>>(async o => (o, await _brokerService.GetOrder(o.BrokerOrderId))));
            return brokerOrders.Where(o => o.brokerOrder != null && o.brokerOrder.AverageFillPrice.HasValue && o.brokerOrder.FilledAt.HasValue);
        }
        private async Task CleanUp()
        {
            var now = Clock.GetLocalNow();
            if (now.DayOfWeek == DayOfWeek.Wednesday)
            {
                var cutoff = now.AddYears(-1).ToUnixTimeMilliseconds();
                using (var stocksContext = _contextFactory.CreateDbContext())
                {
                    var orderHistories = await stocksContext.OrderHistories.Where(oh => oh.TimeLocalMilliseconds < cutoff).ToArrayAsync(_appCancellation.Token);
                    if (orderHistories.Any())
                    {
                        stocksContext.OrderHistories.RemoveRange(orderHistories);
                        await stocksContext.SaveChangesAsync(_appCancellation.Token);
                    }
                    var orders = await stocksContext.Orders.Where(oh => oh.TimeLocalMilliseconds < cutoff).ToArrayAsync(_appCancellation.Token);
                    if (orders.Any())
                    {
                        stocksContext.Orders.RemoveRange(orders);
                        await stocksContext.SaveChangesAsync(_appCancellation.Token);
                    }
                }
            }
        }
        private async Task ExecuteOrders(IEnumerable<StockRebalancer> rebalancers)
        {
            var now = Clock.GetLocalNow().DateTime;
            var dayStart = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            List<DbOrder> currentOrders;
            using (var stocksContext = _contextFactory.CreateDbContext())
            {
                currentOrders = await stocksContext.Orders.Where(o => o.Account == _account.AccountId && o.TimeLocalMilliseconds > dayStart).Include(o => o.Ticker).ToListAsync(_appCancellation.Token);
            }
            var remainingOrders = await _brokerService.GetOpenOrders();
            rebalancers = rebalancers.Where(r => !currentOrders.Any(o => o.Symbol == r.Symbol)).Where(r => !remainingOrders.Any(o => o.Symbol == r.Symbol));
            // The cash minimum is set aside first; the cash reserve (when on) is then kept from what is left.
            var available = _rebalancerService.WithoutCashMinimum(_account.Balance);
            var remainingBuyAmount = available.TradableCash - _rebalancerService.CashReserveTarget;
            var maxDailyBuy = available.TradeableEquity * 0.02;
            if (maxDailyBuy < remainingBuyAmount)
            {
                maxDailyBuy = Math.Max(rebalancers.Where(r => r.Diff > 0).Select(r => r.Position?.AssetLastPrice ?? 0.0).Max(0.0), maxDailyBuy);
                remainingBuyAmount = Math.Min(maxDailyBuy, remainingBuyAmount);
            }

            remainingBuyAmount -= currentOrders.Select(o => o.Side == OrderSide.Buy ? o.AppliedAmt : 0).Sum();
            _logger.LogInformation($"Starting balance {_account.Balance.TradableCash:C2} and remaining buy amount {remainingBuyAmount:C2}");

            _logger.LogInformation("Executing sells");
            await ExecuteSells(rebalancers.Where(r => r.Diff < 0).ToArray());
            if (remainingBuyAmount > 0)
            {
                _logger.LogInformation("Executing buys");
                await ExecuteBuys(rebalancers.Where(r => r.Diff > 0).ToArray(), remainingBuyAmount);
            }
            if(now.DayOfWeek == DayOfWeek.Friday)
            {
                PrintRebalancers(rebalancers);
            }
        }
        private void PrintRebalancers(IEnumerable<StockRebalancer> rebalancers)
        {
            foreach(var rebalancer in rebalancers)
            {
                _logger.LogInformation($"Rebalancer {rebalancer.Symbol}: {rebalancer.Diff:C2} Buy/Sell: {rebalancer.Prediction.BuyMultiplier}/{rebalancer.Prediction.SellMultiplier}");
            }
        }
        private async Task ExecuteSells(StockRebalancer[] rebalancers)
        {
            if (_disableSells) 
            {
                _logger.LogInformation("Sells disabled.");
                return; 
            }
            var now = Clock.GetUtcNow().UtcDateTime;
            var equity = _account.Balance.TradeableEquity;
            foreach (var rebalancer in rebalancers)
            {
                // Cash reserve trims are small daily sells, so they skip the sell cooldown.
                if (!rebalancer.IsReserveTrim)
                {
                    using var stocksContext = _contextFactory.CreateDbContext();
                    var lastSellOrder = await stocksContext.OrderHistories.Where(o => o.Account == _account.AccountId && o.Symbol == rebalancer.Symbol && o.NextSell != null).OrderByDescending(o => o.TimeLocalMilliseconds).Take(1).FirstOrDefaultAsync(_appCancellation.Token);
                    if (lastSellOrder != null && lastSellOrder.NextSell.Value.Date.CompareTo(now) > 0) continue;
                }
                var position = rebalancer.Position;
                if (position == null)
                {
                    _logger.LogError($"No position found for {rebalancer.Symbol}!!! Can't Sell!!!");
                    continue;
                }
                var lastBarMetric = await _dataService.GetLastMetric(rebalancer.Symbol);
                var targetPrice = lastBarMetric.HistoryBar.ClosePrice;
                if(targetPrice == 0)
                {
                    _logger.LogError($"Target price zero when selling. Ticker {position.Symbol}");
                    continue;
                }
                var sellAmt = Math.Abs(rebalancer.Diff);
                var currentQty = position.Quantity;
                var qty = rebalancer.SellQty ?? (sellAmt == position.MarketValue ? currentQty : Math.Floor(sellAmt / targetPrice));
                if (qty > currentQty)
                {
                    qty = currentQty;
                }
                if(qty > 0)
                {
                    _logger.LogInformation($"Selling {qty} shares of {rebalancer.Symbol} with buy/sell multiplier {rebalancer.Prediction.BuyMultiplier}/{rebalancer.Prediction.SellMultiplier}");
                    var (brokerOrder, _) = await PlaceOrder("sell", rebalancer.Symbol, () => _brokerService.Sell(rebalancer.Symbol, qty, targetPrice));
                    if (brokerOrder != null)
                    {
                        using (var stocksContext = _contextFactory.CreateDbContext())
                        {
                            // The order is live now, so it's recorded even if the run is being stopped.
                            var lastBuyOrder = await stocksContext.OrderHistories.Where(o => o.Account == _account.AccountId && o.Symbol == rebalancer.Symbol && o.Side == OrderSide.Buy).OrderByDescending(o => o.TimeLocalMilliseconds).Take(1).FirstOrDefaultAsync(CancellationToken.None);

                            stocksContext.Orders.Add(new DbOrder
                            {
                                TimeLocal = now,
                                TimeLocalMilliseconds = new DateTimeOffset(now).ToUnixTimeMilliseconds(),
                                DaysFromLastBuy = Convert.ToInt32(Math.Floor(now.Subtract(lastBuyOrder?.TimeLocal ?? now).TotalDays)),
                                TickerId = rebalancer.Ticker.Id,
                                Symbol = rebalancer.Symbol,
                                TargetPrice = targetPrice,
                                Side = OrderSide.Sell,
                                Multiplier = rebalancer.IsReserveTrim ? CashReserve.TRIM_ORDER_MULTIPLIER : rebalancer.Prediction.SellMultiplier,
                                Account = _account.AccountId,
                                Qty = qty,
                                AppliedAmt = qty * targetPrice,
                                AvgEntryPrice = position.AverageEntryPrice ?? 0.0,
                                BrokerOrderId = brokerOrder.BrokerOrderId
                            });
                            await stocksContext.SaveChangesAsync(CancellationToken.None);
                        }
                        _logger.LogInformation($"Submitted sell order for {rebalancer.Symbol} at price {targetPrice:C2}");
                    }
                    else
                    {
                        _logger.LogError($"Failed to execute sell order for {rebalancer.Symbol}");
                    }
                }
            }
        }

        /// <summary>
        /// Places one order. If it fails, the error is logged and the order is null, so the remaining orders still go out.
        /// MayBePlaced: there was no clear refusal (e.g. a timeout), so Schwab may have taken the order.
        /// </summary>
        private async Task<(BrokerOrder Order, bool MayBePlaced)> PlaceOrder(string side, string symbol, Func<Task<BrokerOrder>> place)
        {
            try
            {
                return (await place(), false);
            }
            catch (Exception e) when (!_appCancellation.IsCancellationRequested)
            {
                var refused = e is HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError };
                _logger.LogError(e, refused ? $"Schwab refused the {side} order for {symbol}" : $"No clear answer to the {side} order for {symbol}. It may have been placed: check it at Schwab");
                return (null, !refused);
            }
        }

        private async Task<double> GetCurrentPrice(StockRebalancer sr) => sr.Position?.AssetLastPrice != null ? sr.Position.AssetLastPrice.Value : (await _brokerService.GetLastTrade(sr.Symbol)).Price;
        private double priorityOrdering(BuyState bss) => bss.Rebalancer.Diff * bss.Rebalancer.Ticker.PerformanceVector;
        private async Task ExecuteBuys(StockRebalancer[] rebalancers, double remainingBuyAmount)
        {
            if (_disableBuys) 
            {
                _logger.LogInformation("Buys disabled.");
                return; 
            }
            var now = Clock.GetUtcNow().UtcDateTime;
            var equity = _account.Balance.TradeableEquity;
            var buys = new List<BuyState>();
            foreach(var rebalancer in rebalancers)
            {
                double percProfit = 0.0;
                if(rebalancer.Position != null) 
                {
                    var position = rebalancer.Position;
                    if (position.UnrealizedProfitLossPercent.HasValue)
                    {
                        percProfit = position.UnrealizedProfitLossPercent.Value * 100;
                    }
                    else
                    {
                        if(position.CostBasis > 0 && position.AssetLastPrice.HasValue)
                        {
                            percProfit = (position.AssetLastPrice.Value - position.CostBasis) * 100 / position.CostBasis;
                        }
                        else if(position.CostBasis > 0)
                        {
                            _logger.LogError($"Could not retrieve current price. Ticker {position.Symbol}");
                        }
                        else if (position.AssetLastPrice.HasValue)
                        {
                            _logger.LogError($"Cost basis somehow zero. Ticker {position.Symbol}");
                        }
                    }
                }
                buys.Add(new BuyState
                {
                    ProfitLossPerc = percProfit,
                    Rebalancer = rebalancer
                });
            }
            foreach (var buy in buys.OrderByDescending(priorityOrdering))
            {
                var rebalancer = buy.Rebalancer;
                using (var stocksContext = _contextFactory.CreateDbContext())
                {
                    var lastBuyOrder = await stocksContext.OrderHistories.Where(o => o.Account == _account.AccountId && o.Symbol == rebalancer.Symbol && o.NextBuy != null).OrderByDescending(o => o.TimeLocalMilliseconds).Take(1).FirstOrDefaultAsync(_appCancellation.Token);
                    if (lastBuyOrder != null && lastBuyOrder.NextBuy.Value.Date.CompareTo(now) > 0) continue;
                }
                var buyAmt = rebalancer.Diff;
                if (remainingBuyAmount < buyAmt) { buyAmt = remainingBuyAmount; }
                var lastBarMetric = await _dataService.GetLastMetric(rebalancer.Symbol);
                var targetPrice = Math.Min(lastBarMetric.HistoryBar.Price(), lastBarMetric.HistoryBar.ClosePrice);
                Quote quote = null;
                try
                {
                    quote = await _brokerService.GetLastTrade(rebalancer.Symbol);
                    if (quote != null)
                    {
                        var percChange = Math.Abs(quote.Price - targetPrice) * 100 / targetPrice;
                        if(percChange > 5)
                        {
                            _logger.LogInformation($"Volatile price detected for {quote.Symbol}. Cancelling buy");
                            continue;
                        }
                    }
                }
                catch (Exception ex) 
                {
                    _logger.LogError(ex, $"Error getting quote from {rebalancer.Symbol}");
                }
                targetPrice = quote != null ? Math.Min(targetPrice, quote.Price) : targetPrice;
                if (targetPrice == 0)
                {
                    _logger.LogError($"Target price zero when buying. Ticker {rebalancer.Symbol}");
                    continue;
                }
                var qty = Math.Floor(buyAmt / targetPrice);
                if(qty > 0)
                {
                    buyAmt = qty * targetPrice;
                    _logger.LogInformation($"Buying {qty} shares of {rebalancer.Symbol} with buy/sell multiplier {rebalancer.Prediction.BuyMultiplier}/{rebalancer.Prediction.SellMultiplier}");
                    var (brokerOrder, mayBePlaced) = await PlaceOrder("buy", rebalancer.Symbol, () => _brokerService.Buy(rebalancer.Symbol, qty, targetPrice));
                    if (brokerOrder != null)
                    {
                        //just approximate here. it's probably fine
                        remainingBuyAmount -= buyAmt;
                        using (var stocksContext = _contextFactory.CreateDbContext())
                        {
                            stocksContext.Orders.Add(new DbOrder
                            {
                                TimeLocal = now,
                                TimeLocalMilliseconds = new DateTimeOffset(now).ToUnixTimeMilliseconds(),
                                DaysFromLastBuy = 0,
                                TickerId = rebalancer.Ticker.Id,
                                Symbol = rebalancer.Symbol,
                                TargetPrice = targetPrice,
                                Side = OrderSide.Buy,
                                Multiplier = rebalancer.Prediction.BuyMultiplier,
                                Account = _account.AccountId,
                                Qty = qty,
                                AppliedAmt = qty * targetPrice,
                                AvgEntryPrice = rebalancer.Position?.AverageEntryPrice ?? 0,
                                BrokerOrderId = brokerOrder.BrokerOrderId
                            });
                            await stocksContext.SaveChangesAsync(CancellationToken.None);
                        }
                        _logger.LogInformation($"Submitted buy order for {rebalancer.Symbol} at price {targetPrice:C2}. Remaining amount for buys {remainingBuyAmount:C2}");
                    }
                    else
                    {
                        // Without a clear answer the money may be spent, so the other buys mustn't use it.
                        if (mayBePlaced) { remainingBuyAmount -= buyAmt; }
                        _logger.LogError($"Failed to execute buy order for {rebalancer.Symbol}");
                    }
                }
            }
        }
        private async Task AccountPerformancePrint(IEnumerable<Position> positions)
        {
            var (historyEvents, dividends) = await _brokerService.GetAccountHistory();
            var totalRealizedProfits = new List<(double cost, double profit, double profitPerc)>();
            var totalUnRealizedStocks = new List<(double cost, double profit, double profitPerc)>();
            var totalUnRealizedBonds = new List<(double cost, double profit, double profitPerc)>();
            foreach (var historyEvent in historyEvents)
            {
                var events = historyEvent.Value.OrderBy(e => e.Date).ToArray();
                var eventQueue = new Queue<double>();
                var profits = new List<(double cost, double profit, double profitPerc)>();
                for (var i = 0; i < events.Length; i++)
                {
                    if (events[i].Amount < 0)
                    {
                        if (i == 0 || events[i - 1].Date.CompareTo(events[i].Date) != 0 || events[i - 1].Amount < 0)
                        {
                            eventQueue.EnqueueEventDetails(events[i]);
                        }
                    }
                    else if (events[i].Amount > 0)
                    {
                        var sellPrice = events[i].Price;
                        for (var qtySold = Math.Abs(events[i].Qty); qtySold > 0; qtySold--)
                        {
                            if (eventQueue.Any())
                            {
                                var cost = eventQueue.Dequeue();
                                profits.Add((cost, sellPrice, (sellPrice / cost) - 1));
                            }
                        }
                    }
                }
                totalRealizedProfits.Add(TotalProfit(profits));
            }
            var (totalRealizedCost, totalRealized, totalRealizedProfitPerc) = TotalProfit(totalRealizedProfits);
            _logger.LogInformation($"Total Realized Cost: {totalRealizedCost:C2} Total Realized: {totalRealized:C2} Total Realized Profit: {totalRealizedProfitPerc * 100}%");
            foreach (var position in positions)
            {
                if (position.UnrealizedProfitLossPercent.HasValue)
                {
                    totalUnRealizedStocks.Add((position.CostBasis, position.MarketValue ?? 0.0, position.UnrealizedProfitLossPercent.Value));
                }
            }
            var (totalUnrealizedStocksCost, totalUnrealizedStocksCurrent, totalUnrealizedStocksProfitPerc) = TotalProfit(totalUnRealizedStocks);
            _logger.LogInformation($"Total Unrealized Stocks Cost: {totalUnrealizedStocksCost:C2} Total Unrealized Stocks: {totalUnrealizedStocksCurrent:C2} Total Profit: {totalUnrealizedStocksProfitPerc * 100}%");
            var (totalUnrealizedBondsCost, totalUnrealizedBondsCurrent, totalUnrealizedBondsProfitPerc) = TotalProfit(totalUnRealizedBonds);
            _logger.LogInformation($"Total Unrealized Bonds Cost: {totalUnrealizedBondsCost:C2} Total Unrealized Bonds: {totalUnrealizedBondsCurrent:C2} Total Profit: {totalUnrealizedBondsProfitPerc * 100}%");
            var (totalCost, total, totalProfit) = TotalProfit(new List<(double cost, double profit, double profitPerc)>(new[]
            {
                (totalRealizedCost, totalRealized, totalRealizedProfitPerc),
                (totalUnrealizedStocksCost, totalUnrealizedStocksCurrent, totalUnrealizedStocksProfitPerc),
                (totalUnrealizedBondsCost, totalUnrealizedBondsCurrent, totalUnrealizedBondsProfitPerc)
            }));
            _logger.LogInformation($"Total Account Equity: {_account.Balance.LastEquity:C2} Total Cost: {totalCost:C2} Total: {total:C2} Total Profit: {totalProfit * 100:0.0000}% Dividends: {dividends:C2}");
        }
        private static (double cost, double profit, double profitPerc) TotalProfit(List<(double cost, double profit, double profitPerc)> profits)
        {
            if (!profits.Any()) { return (0, 0, 0); }
            var totalCost = 0.0;
            var totalProfit = 0.0;
            var numerator = 0.0;
            foreach (var profit in profits)
            {
                totalCost += profit.cost;
                totalProfit += profit.profit;
                numerator += profit.cost * profit.profitPerc;
            }
            return (totalCost, totalProfit, numerator / totalCost);
        }
    }
    public class BuyState
    {
        public StockRebalancer Rebalancer { get; set; }
        public double ProfitLossPerc { get; set; }
    }
}
