using Microsoft.Extensions.Configuration;

namespace NumbersGoUpBase.Utils
{
    /// <summary>Settings for collecting minute bars, from the MinuteBars configuration section.</summary>
    public class MinuteBarSettings
    {
        public const string SECTION = "MinuteBars";
        /// <summary>Whether the scheduled run adds the latest minute bars to minute_bars.db, after trading. Off unless it is set to true.</summary>
        public bool DailyDownload { get; init; }

        public static MinuteBarSettings From(IConfiguration configuration) => new()
        {
            DailyDownload = bool.TryParse(configuration.GetSection(SECTION)[nameof(DailyDownload)], out var on) && on,
        };
    }
}
