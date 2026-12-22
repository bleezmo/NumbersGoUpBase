namespace NumbersGoUp.Models
{
    /// <summary>
    /// One option contract's bid/ask spread, from a daily snapshot of a ticker's option chain at the first expiration at
    /// least 6 months after the snapshot date, for the 5 strikes below and 5 above the stock price (calls and puts).
    /// Stored only in the local SQLite database (configured in SqliteStocksContext).
    /// </summary>
    public class OptionSpread
    {
        public long Id { get; set; }
        /// <summary>The underlying stock, e.g. MSFT.</summary>
        public string Symbol { get; set; }
        /// <summary>The local date the snapshot was taken. One snapshot per symbol per day; a rerun replaces it.</summary>
        public DateTime SnapshotDate { get; set; }
        public DateTime ExpirationDate { get; set; }
        public int DaysToExpiration { get; set; }
        /// <summary>CALL or PUT.</summary>
        public string PutCall { get; set; }
        public double StrikePrice { get; set; }
        /// <summary>The option's own symbol, e.g. "MSFT  270617C00380000".</summary>
        public string OptionSymbol { get; set; }
        public double Bid { get; set; }
        public double Ask { get; set; }
        /// <summary>Ask minus bid.</summary>
        public double Spread { get; set; }
        /// <summary>Spread as a percentage of the midpoint; null when there is no bid or ask.</summary>
        public double? SpreadPercent { get; set; }
        public double Mark { get; set; }
        public long BidSize { get; set; }
        public long AskSize { get; set; }
        public long TotalVolume { get; set; }
        public long OpenInterest { get; set; }
        /// <summary>Implied volatility, in percent.</summary>
        public double? ImpliedVolatility { get; set; }
        public double UnderlyingPrice { get; set; }
        /// <summary>When Schwab last quoted the option (UTC).</summary>
        public DateTime? QuoteTime { get; set; }
    }
}
