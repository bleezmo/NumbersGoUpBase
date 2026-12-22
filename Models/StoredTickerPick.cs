namespace NumbersGoUp.Models
{
    /// <summary>
    /// One ticker pick (what ticker_picks.csv used to hold): a symbol the trader may hold, with the score that weights it.
    /// Stored only in the local SQLite database (the TickerPicks table, configured in SqliteStocksContext). Kept in list
    /// order by <see cref="SortOrder"/>.
    /// </summary>
    public class StoredTickerPick
    {
        public long Id { get; set; }
        public string Symbol { get; set; }
        public double Score { get; set; }
        /// <summary>From the fund download; empty for tickers added by hand.</summary>
        public string Sector { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        /// <summary>Position in the list, from 0.</summary>
        public int SortOrder { get; set; }
        /// <summary>When the list was last saved (UTC).</summary>
        public DateTime UpdatedUtc { get; set; }
    }
}
