using Microsoft.Extensions.Hosting;
using NumbersGoUp.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace NumbersGoUp.Services
{
    public interface IBrokerService : IDisposable
    {
        Task Ready();

        Task<IEnumerable<HistoryBar>> GetBarHistoryDay(string symbol, DateTime from);

        /// <summary>Bars of 1, 5, 10, 15 or 30 minutes, oldest first. Schwab only keeps recent ones, so this can start later than <paramref name="from"/>.</summary>
        Task<IEnumerable<MinuteBar>> GetMinuteBars(string symbol, int minutes, DateTimeOffset from, DateTimeOffset to);

        Task<Quote> GetLastTrade(string symbol);

        Task<IEnumerable<Position>> GetPositions();

        Task<Position> GetPosition(string symbol);

        Task<BrokerOrder> Sell(string symbol, double qty, double? limit = null);

        Task<BrokerOrder> Buy(string symbol, double qty, double? limit = null);

        Task<IEnumerable<BrokerOrder>> GetOpenOrders();

        Task<IEnumerable<BrokerOrder>> GetClosedOrders(DateTime? from = null);

        Task<BrokerOrder> GetOrder(string brokerOrderId);

        Task<DateTime> GetMarketOpen();

        Task<MarketDay> GetLastMarketDay();

        Task<DateTime> GetMarketClose();

        Task<Account> GetAccount();

        Task<Financials> GetFinancials(string symbol);

        /// <summary>Option contracts expiring between <paramref name="from"/> and <paramref name="to"/>, <paramref name="strikeCount"/> strikes around the stock price. Null when the symbol has no options then.</summary>
        Task<NumbersGoUpBase.JsonModels.OptionChain> GetOptionChain(string symbol, DateTime from, DateTime to, int strikeCount);

        Task<IEnumerable<MarketDay>> GetMarketDays(int year, int? month = null);
        Task<(Dictionary<string, List<AccountHistoryEvent>> trades, double dividends)> GetAccountHistory();
    }
}
