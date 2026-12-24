using System;

namespace NumbersGoUp.Models
{
    /// <summary>
    /// How many market days in a row a holding has been off the selected list and past the rank set in OffListSelling.
    /// Stored only in the local SQLite database (the OffListHoldings table, configured in SqliteStocksContext).
    /// </summary>
    public class OffListHolding
    {
        public long Id { get; set; }
        public string Symbol { get; set; }
        public int Days { get; set; }
        /// <summary>The last day counted, without a time.</summary>
        public DateTime LastDay { get; set; }
    }
}
