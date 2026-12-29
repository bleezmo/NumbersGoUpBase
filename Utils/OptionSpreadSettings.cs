using Microsoft.Extensions.Configuration;

namespace NumbersGoUpBase.Utils
{
    /// <summary>Settings for collecting option bid/ask spreads, from the OptionSpreads configuration section.</summary>
    public class OptionSpreadSettings
    {
        public const string SECTION = "OptionSpreads";
        /// <summary>Whether runs that collect data also save option spreads, after any trading. On unless it is set to false.</summary>
        public bool DailyDownload { get; init; } = true;

        public static OptionSpreadSettings From(IConfiguration configuration) => new()
        {
            DailyDownload = !bool.TryParse(configuration.GetSection(SECTION)[nameof(DailyDownload)], out var on) || on,
        };
    }
}
