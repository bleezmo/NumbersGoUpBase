using System;

namespace NumbersGoUp.Models
{
    /// <summary>
    /// One 1-minute or 5-minute price bar. Stored in its own SQLite file (see MinuteBarStore), because there are millions of
    /// them. Schwab keeps 1-minute bars for about 6 weeks and 5-minute bars for about 8 months, so both are collected.
    /// </summary>
    public class MinuteBar
    {
        public string Symbol { get; set; }
        /// <summary>Length of the bar: 1 or 5.</summary>
        public int Minutes { get; set; }
        /// <summary>When the bar starts, as Unix milliseconds (UTC).</summary>
        public long BarTimeMilliseconds { get; set; }
        public double OpenPrice { get; set; }
        public double HighPrice { get; set; }
        public double LowPrice { get; set; }
        public double ClosePrice { get; set; }
        public long Volume { get; set; }
    }
}
