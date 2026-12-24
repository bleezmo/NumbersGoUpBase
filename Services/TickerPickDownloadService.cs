using CsvHelper;
using CsvHelper.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NumbersGoUp.Utils;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace NumbersGoUpBase.Services
{
    /// <summary>
    /// Settings for building ticker_picks.csv from an iShares fund's holdings, from the TickerPicks configuration section.
    /// </summary>
    public class TickerPickSettings
    {
        public const string SECTION = "TickerPicks";
        public const string FILE_NAME = "ticker_picks.csv";
        /// <summary>iShares Core S&amp;P Total U.S. Stock Market ETF (ITOT) holdings; without asOfDate it returns the latest.</summary>
        public const string DEFAULT_URL = "https://www.blackrock.com/varnish-api/blk-one01-product-data/product-data/api/v1/get-fund-document?appType=PRODUCT_PAGE&appSubType=ISHARES&targetSite=us-ishares&locale=en_US&portfolioId=239724&userType=individual&component=holdings";

        /// <summary>Refresh the picks automatically before each collect run. RUN_TYPE=picks refreshes them regardless.</summary>
        public bool Enabled { get; init; }
        public string Url { get; init; } = DEFAULT_URL;
        /// <summary>Days before the picks file is downloaded again.</summary>
        public int RefreshDays { get; init; } = 7;
        /// <summary>The largest holdings taken by weight alone.</summary>
        public int TopCount { get; init; } = 300;
        /// <summary>Spread evenly over the sectors: each sector's largest SectorTotal / (number of sectors) holdings are added too.</summary>
        public int SectorTotal { get; init; } = 200;

        public static TickerPickSettings From(IConfiguration configuration)
        {
            var section = configuration.GetSection(SECTION);
            var defaults = new TickerPickSettings();
            int Count(string key, int fallback) => int.TryParse(section[key], out var v) ? Math.Max(v, 0) : fallback;
            return new TickerPickSettings
            {
                Enabled = bool.TryParse(section[nameof(Enabled)], out var enabled) && enabled,
                Url = string.IsNullOrWhiteSpace(section[nameof(Url)]) ? defaults.Url : section[nameof(Url)],
                RefreshDays = Count(nameof(RefreshDays), defaults.RefreshDays),
                TopCount = Count(nameof(TopCount), defaults.TopCount),
                SectorTotal = Count(nameof(SectorTotal), defaults.SectorTotal),
            };
        }

        /// <summary>
        /// The old picks file, ticker_picks.csv in NUMBERS_GO_UP_EXTERNAL: still read by the simulator, and the default for
        /// RUN_TYPE=importpicks. The local runner and NGUI use the TickerPicks table instead.
        /// </summary>
        public static string LegacyFilePath(IConfiguration configuration) =>
            Path.GetFullPath(Path.Combine(configuration["NUMBERS_GO_UP_EXTERNAL"] ?? string.Empty, FILE_NAME));

        /// <summary>Where a refresh or import saves the list it replaces: ticker_picks.previous.csv next to the database.</summary>
        public static string BackupPath() => Path.Combine(NumbersGoUpBase.Utils.NumbersGoUpPaths.DataDirectory(), "ticker_picks.previous.csv");
    }

    public record FundHolding(string Symbol, string Name, string Sector, string AssetClass, string Location, string Exchange, double MarketValue);
    public record SelectedPick(FundHolding Holding, double Score);

    /// <summary>Reading an iShares holdings CSV, choosing the picks from it and writing ticker_picks.csv.</summary>
    public static class TickerPickSelection
    {
        private static readonly Regex PLAIN_SYMBOL = new("^[A-Z]{1,5}$", RegexOptions.Compiled);

        /// <summary>
        /// The holdings table of an iShares holdings CSV: the rows after the "Ticker,..." header, up to the first blank line.
        /// Returns the fund's "as of" date line too, when present.
        /// </summary>
        public static (List<FundHolding> Holdings, string AsOf) Parse(TextReader reader)
        {
            string line, asOf = null;
            while ((line = reader.ReadLine()) != null && !line.StartsWith("Ticker,"))
            {
                if (line.StartsWith("Fund Holdings as of,")) { asOf = line.Substring("Fund Holdings as of,".Length).Trim('"'); }
            }
            if (line == null) { throw new InvalidDataException("No holdings table (a \"Ticker,...\" header) in the download"); }
            var table = new StringBuilder(line).Append('\n');
            while ((line = reader.ReadLine()) != null && !string.IsNullOrWhiteSpace(line)) { table.Append(line).Append('\n'); }

            using var csv = new CsvReader(new StringReader(table.ToString()), new CsvConfiguration(CultureInfo.InvariantCulture) { MissingFieldFound = null, BadDataFound = null });
            csv.Read();
            csv.ReadHeader();
            foreach (var column in new[] { "Ticker", "Name", "Sector", "Asset Class", "Market Value", "Location", "Exchange" })
            {
                if (!csv.HeaderRecord.Contains(column)) { throw new InvalidDataException($"The holdings table has no \"{column}\" column"); }
            }
            var holdings = new List<FundHolding>();
            while (csv.Read())
            {
                holdings.Add(new FundHolding(csv["Ticker"]?.Trim(), csv["Name"]?.Trim(), csv["Sector"]?.Trim(), csv["Asset Class"]?.Trim(), csv["Location"]?.Trim(), csv["Exchange"]?.Trim(),
                                             double.TryParse(csv["Market Value"], NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0));
            }
            return (holdings, asOf);
        }

        /// <summary>
        /// US-listed equities only, with plain symbols (letters only: class shares such as "BRK B", placeholders such as "-"
        /// and unlisted holdings are left out, since the broker's symbol for them isn't known) and a market value. A symbol
        /// held twice keeps its larger holding.
        /// </summary>
        public static List<FundHolding> Eligible(IEnumerable<FundHolding> holdings) =>
            holdings.Where(h => h.AssetClass == "Equity" && h.Location == "United States" && h.MarketValue > 0
                                && PLAIN_SYMBOL.IsMatch(h.Symbol ?? string.Empty) && !string.IsNullOrWhiteSpace(h.Sector)
                                && !(h.Exchange ?? string.Empty).Contains("NO MARKET", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(h => h.Symbol).Select(g => g.MaxBy(h => h.MarketValue))
                    .OrderByDescending(h => h.MarketValue).ThenBy(h => h.Symbol, StringComparer.Ordinal)
                    .ToList();

        /// <summary>
        /// The largest <paramref name="topCount"/> eligible holdings by weight, plus each sector's largest
        /// <paramref name="sectorTotal"/> / (number of sectors) holdings, without duplicates: between
        /// <paramref name="topCount"/> and <paramref name="topCount"/> + <paramref name="sectorTotal"/> picks. Each is scored by
        /// its weight on a 0–100 scale (100 × weight / the largest weight), so every pick scores above 0.
        /// </summary>
        public static List<SelectedPick> Select(IEnumerable<FundHolding> holdings, int topCount, int sectorTotal)
        {
            var eligible = Eligible(holdings);
            var sectors = eligible.Select(h => h.Sector).Distinct().ToArray();
            var perSector = sectors.Length > 0 ? sectorTotal / sectors.Length : 0;
            var chosen = eligible.Take(topCount)
                                 .Concat(eligible.GroupBy(h => h.Sector).SelectMany(g => g.Take(perSector)))
                                 .DistinctBy(h => h.Symbol)
                                 .OrderByDescending(h => h.MarketValue).ThenBy(h => h.Symbol, StringComparer.Ordinal)
                                 .ToList();
            var top = chosen.Count > 0 ? chosen[0].MarketValue : 0;
            return chosen.Select(h => new SelectedPick(h, Math.Round(100 * h.MarketValue / top, 4))).ToList();
        }

        /// <summary>The sector of every equity in the fund, by symbol, whether or not it can be a pick. A symbol held twice keeps its larger holding's.</summary>
        public static Dictionary<string, string> Sectors(IEnumerable<FundHolding> holdings) =>
            holdings.Where(h => h.AssetClass == "Equity" && !string.IsNullOrWhiteSpace(h.Symbol) && h.Symbol != "-" && !string.IsNullOrWhiteSpace(h.Sector) && h.Sector != "-")
                    .GroupBy(h => h.Symbol).ToDictionary(g => g.Key, g => g.MaxBy(h => h.MarketValue).Sector);

        /// <summary>The picks as list entries, in order.</summary>
        public static List<TickerPickEntry> ToEntries(IEnumerable<SelectedPick> picks) =>
            picks.Select(p => new TickerPickEntry(p.Holding.Symbol, p.Score, p.Holding.Sector ?? string.Empty, p.Holding.Name ?? string.Empty)).ToList();

        /// <summary>The ticker_picks.csv format: Ticker and Score, with Sector and Name for reference.</summary>
        public static void WriteCsv(TextWriter writer, IEnumerable<TickerPickEntry> picks)
        {
            using var csv = new CsvWriter(writer, CultureInfo.InvariantCulture, leaveOpen: true);
            csv.WriteField("Ticker"); csv.WriteField("Score"); csv.WriteField("Sector"); csv.WriteField("Name");
            csv.NextRecord();
            foreach (var pick in picks)
            {
                csv.WriteField(pick.Symbol);
                csv.WriteField(pick.Score.ToString("0.####", CultureInfo.InvariantCulture));
                csv.WriteField(pick.Sector);
                csv.WriteField(pick.Name);
                csv.NextRecord();
            }
        }

        /// <summary>
        /// Reads a ticker_picks.csv (a Ticker column; Score, Sector and Name when present), in file order. Blank tickers are
        /// skipped, and a repeated ticker keeps its first line.
        /// </summary>
        public static List<TickerPickEntry> ReadCsv(TextReader reader)
        {
            static string Header(string h) => (h ?? string.Empty).Trim().TrimStart('\uFEFF');
            using var csv = new CsvReader(reader, new CsvConfiguration(CultureInfo.InvariantCulture) { MissingFieldFound = null, BadDataFound = null, HeaderValidated = null, PrepareHeaderForMatch = args => Header(args.Header) });
            if (!csv.Read()) { return new List<TickerPickEntry>(); }
            csv.ReadHeader();
            var headers = (csv.HeaderRecord ?? Array.Empty<string>()).Select(Header).ToArray();
            if (!headers.Contains("Ticker")) { throw new InvalidDataException("The picks file has no Ticker column"); }
            string Field(string name) => headers.Contains(name) ? (csv.GetField(name) ?? string.Empty).Trim() : string.Empty;
            var picks = new List<TickerPickEntry>();
            while (csv.Read())
            {
                var symbol = Field("Ticker").ToUpperInvariant();
                if (symbol.Length == 0 || picks.Any(p => p.Symbol == symbol)) { continue; }
                picks.Add(new TickerPickEntry(symbol, double.TryParse(Field("Score"), NumberStyles.Float, CultureInfo.InvariantCulture, out var score) ? score : 0, Field("Sector"), Field("Name")));
            }
            return picks;
        }
    }

    /// <summary>
    /// Fills the TickerPicks table (<see cref="ITickerPickStore"/>) from the fund's latest holdings (see
    /// <see cref="TickerPickSelection"/>), or from a picks CSV. The list it replaces is saved as a CSV first
    /// (TickerPicks:BackupFile, default ticker_picks.previous.csv next to the database); a failed download or one with fewer
    /// than TopCount picks leaves the list alone.
    /// </summary>
    public class TickerPickDownloadService
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ITickerPickStore _store;
        private readonly IAppCancellation _appCancellation;
        private readonly ILogger<TickerPickDownloadService> _logger;
        internal TimeProvider Clock { get; set; } = TimeProvider.System;

        public TickerPickSettings Settings { get; }
        public string BackupPath { get; }
        /// <summary>The sector of every stock in the last download, by symbol; empty until <see cref="Refresh"/> downloads one.</summary>
        public IReadOnlyDictionary<string, string> FundSectors { get; private set; } = new Dictionary<string, string>();

        public TickerPickDownloadService(IConfiguration configuration, IHttpClientFactory httpClientFactory, ITickerPickStore store, IAppCancellation appCancellation, ILogger<TickerPickDownloadService> logger)
        {
            _httpClientFactory = httpClientFactory;
            _store = store;
            _appCancellation = appCancellation;
            _logger = logger;
            Settings = TickerPickSettings.From(configuration);
            var backup = configuration.GetSection(TickerPickSettings.SECTION)["BackupFile"];
            BackupPath = string.IsNullOrWhiteSpace(backup) ? TickerPickSettings.BackupPath() : Path.GetFullPath(Environment.ExpandEnvironmentVariables(backup));
        }

        /// <summary>
        /// Downloads and saves new picks when <paramref name="force"/> is set, or when the refresh is enabled and the list is
        /// empty or was last saved at least RefreshDays ago. Returns the new picks, or null when nothing was downloaded.
        /// </summary>
        public async Task<List<TickerPickEntry>> Refresh(bool force = false)
        {
            if (!force)
            {
                if (!Settings.Enabled) { return null; }
                var updated = await _store.LastUpdatedUtc(_appCancellation.Token);
                if (updated.HasValue && Clock.GetUtcNow().UtcDateTime - updated.Value < TimeSpan.FromDays(Settings.RefreshDays))
                {
                    _logger.LogInformation($"Ticker picks are up to date (saved {updated.Value.ToLocalTime():yyyy-MM-dd}); next download after {Settings.RefreshDays} days");
                    return null;
                }
            }
            _logger.LogInformation($"Downloading fund holdings for ticker picks from {new Uri(Settings.Url).Host}");
            var client = _httpClientFactory.CreateClient("retry");
            using var request = new HttpRequestMessage(HttpMethod.Get, Settings.Url);
            request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
            using var response = await client.SendAsync(request, _appCancellation.Token);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(_appCancellation.Token);
            var (holdings, asOf) = TickerPickSelection.Parse(new StringReader(body));
            var picks = TickerPickSelection.Select(holdings, Settings.TopCount, Settings.SectorTotal);
            if (picks.Count < Settings.TopCount)
            {
                throw new InvalidDataException($"Only {picks.Count} ticker picks from {holdings.Count} holdings (at least {Settings.TopCount} expected); keeping the existing picks");
            }
            var skipped = holdings.Where(h => h.AssetClass == "Equity" && h.Location == "United States" && h.MarketValue > 0 && (h.Symbol ?? "").Contains(' '))
                                  .OrderByDescending(h => h.MarketValue).Take(10).Select(h => h.Symbol).ToArray();
            if (skipped.Length > 0)
            {
                _logger.LogWarning($"Left out class-share symbols (broker symbol unknown), largest first: {string.Join(", ", skipped)}");
            }
            var entries = TickerPickSelection.ToEntries(picks);
            await Replace(entries);
            // Held stocks and tickers that aren't picks get their sector here; new picks get theirs with the next ticker bank load.
            FundSectors = TickerPickSelection.Sectors(holdings);
            try
            {
                var filled = await _store.SaveSectors(FundSectors, _appCancellation.Token);
                _logger.LogInformation($"Updated the sector of {filled} stored tickers from the fund");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogWarning(e, "The new picks are saved, but the sectors of the other stored tickers couldn't be updated");
            }
            var bySector = string.Join(", ", picks.GroupBy(p => p.Holding.Sector).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"));
            _logger.LogInformation($"Saved {picks.Count} ticker picks (holdings as of {asOf ?? "unknown"}): {bySector}");
            return entries;
        }

        /// <summary>Replaces the list with the picks in a ticker_picks.csv. Refuses a file with no picks.</summary>
        public async Task<List<TickerPickEntry>> Import(string path)
        {
            List<TickerPickEntry> picks;
            using (var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true))
            {
                picks = TickerPickSelection.ReadCsv(reader);
            }
            if (picks.Count == 0) { throw new InvalidDataException($"No ticker picks in {path}; keeping the existing picks"); }
            await Replace(picks);
            _logger.LogInformation($"Imported {picks.Count} ticker picks from {path}");
            return picks;
        }

        /// <summary>Saves the current list to <see cref="BackupPath"/> (when it has any picks), then replaces it.</summary>
        private async Task Replace(List<TickerPickEntry> picks)
        {
            var current = await _store.Load(_appCancellation.Token);
            if (current.Count > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(BackupPath));
                using var writer = new StreamWriter(BackupPath, false, new UTF8Encoding(false));
                TickerPickSelection.WriteCsv(writer, current);
            }
            await _store.Save(picks, _appCancellation.Token);
        }
    }
}
