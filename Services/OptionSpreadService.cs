using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Models;
using NumbersGoUp.Utils;
using NumbersGoUpBase.JsonModels;

namespace NumbersGoUp.Services
{
    /// <summary>
    /// Saves a daily snapshot of each ticker's option bid/ask spreads: the first expiration at least 6 months after
    /// today, at the 5 strikes below and 5 above the stock price, calls and puts. Needs the OptionSpreads table, which
    /// only the local SQLite database has.
    /// </summary>
    public class OptionSpreadService
    {
        public const int MONTHS_AHEAD = 6;
        /// <summary>Schwab returns this many strikes in total, half below and half above the stock price.</summary>
        public const int STRIKE_COUNT = 10;
        /// <summary>How far past the 6-month date to look for an expiration (monthly options can be weeks apart).</summary>
        public const int SEARCH_DAYS = 92;

        private readonly IBrokerService _brokerService;
        private readonly IStocksContextFactory _contextFactory;
        private readonly IAppCancellation _appCancellation;
        private readonly ILogger<OptionSpreadService> _logger;

        /// <summary>Source of the current time. System clock in production; tests substitute a fixed one.</summary>
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        public OptionSpreadService(IBrokerService brokerService, IStocksContextFactory contextFactory, IAppCancellation appCancellation, ILogger<OptionSpreadService> logger)
        {
            _brokerService = brokerService;
            _contextFactory = contextFactory;
            _appCancellation = appCancellation;
            _logger = logger;
        }

        /// <summary>The first day an expiration may fall on: 6 months after <paramref name="today"/>.</summary>
        public static DateTime TargetDate(DateTime today) => today.Date.AddMonths(MONTHS_AHEAD);

        public async Task Run()
        {
            await _brokerService.Ready();
            string[] symbols;
            using (var context = _contextFactory.CreateDbContext())
            {
                symbols = await context.Tickers.Select(t => t.Symbol).OrderBy(s => s).ToArrayAsync(_appCancellation.Token);
            }
            var today = Clock.GetLocalNow().Date;
            var target = TargetDate(today);
            _logger.LogInformation($"Collecting option spreads for {symbols.Length} tickers, first expiration on or after {target:yyyy-MM-dd}");
            int saved = 0, none = 0, failed = 0;
            foreach (var symbol in symbols)
            {
                _appCancellation.Token.ThrowIfCancellationRequested();
                try
                {
                    if (await Collect(symbol, today, target)) { saved++; } else { none++; }
                }
                catch (Exception e) when (e is not OperationCanceledException || !_appCancellation.IsCancellationRequested)
                {
                    failed++;
                    _logger.LogError(e, $"Error collecting option spreads for {symbol}");
                }
            }
            _logger.LogInformation($"Saved option spreads for {saved} tickers ({none} without options at that date, {failed} failed)");
        }

        /// <summary>Saves today's snapshot for one symbol, replacing an earlier one from today. False when it has no options then.</summary>
        internal async Task<bool> Collect(string symbol, DateTime today, DateTime target)
        {
            var chain = await _brokerService.GetOptionChain(symbol, target, target.AddDays(SEARCH_DAYS), STRIKE_COUNT);
            var usable = chain?.Contracts.Where(c => !c.Contract.NonStandard && !c.Contract.Mini && c.ExpirationDate >= target).ToList();
            if (usable == null || usable.Count == 0)
            {
                _logger.LogDebug($"No options for {symbol} expiring on or after {target:yyyy-MM-dd}");
                return false;
            }
            var expiration = usable.Min(c => c.ExpirationDate);
            var spreads = usable.Where(c => c.ExpirationDate == expiration)
                .Select(c => ToSpread(symbol, today, chain.UnderlyingPrice, c))
                .OrderBy(s => s.PutCall).ThenBy(s => s.StrikePrice)
                .ToList();

            using var context = _contextFactory.CreateDbContext();
            var set = context.Set<OptionSpread>();
            set.RemoveRange(await set.Where(s => s.Symbol == symbol && s.SnapshotDate == today).ToListAsync(_appCancellation.Token));
            set.AddRange(spreads);
            await context.SaveChangesAsync(_appCancellation.Token);
            return true;
        }

        internal static OptionSpread ToSpread(string symbol, DateTime today, double underlyingPrice, OptionChainContract item)
        {
            var c = item.Contract;
            var bid = c.Bid ?? 0;
            var ask = c.Ask ?? 0;
            var mid = (bid + ask) / 2;
            return new OptionSpread
            {
                Symbol = symbol,
                SnapshotDate = today,
                ExpirationDate = item.ExpirationDate,
                DaysToExpiration = c.DaysToExpiration,
                PutCall = c.PutCall,
                StrikePrice = c.StrikePrice,
                OptionSymbol = c.Symbol,
                Bid = bid,
                Ask = ask,
                Spread = Math.Round(ask - bid, 4),
                SpreadPercent = bid > 0 && ask > 0 ? Math.Round((ask - bid) / mid * 100, 4) : null,
                Mark = c.Mark ?? mid,
                BidSize = c.BidSize,
                AskSize = c.AskSize,
                TotalVolume = c.TotalVolume,
                OpenInterest = c.OpenInterest,
                ImpliedVolatility = c.Volatility is double v && !double.IsNaN(v) && v > -999 ? v : null,
                UnderlyingPrice = underlyingPrice,
                QuoteTime = c.QuoteTimeInLong is long t && t > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(t).UtcDateTime : null
            };
        }
    }
}
