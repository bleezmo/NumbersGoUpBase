using Microsoft.Extensions.Logging;

namespace NumbersGoUp.Utils
{
    /// <summary>One ticker pick, in list order. Sector and Name are empty for tickers added by hand.</summary>
    public sealed record TickerPickEntry(string Symbol, double Score, string Sector = "", string Name = "");

    /// <summary>The ticker picks list (the local database's TickerPicks table).</summary>
    public interface ITickerPickStore
    {
        /// <summary>The picks in list order.</summary>
        Task<List<TickerPickEntry>> Load(CancellationToken cancellationToken = default);
        /// <summary>Replaces the whole list, in the order given.</summary>
        Task Save(IReadOnlyList<TickerPickEntry> picks, CancellationToken cancellationToken = default);
        /// <summary>
        /// Fills in the sector of every stored pick, ticker and bank ticker found in <paramref name="sectors"/> (by symbol), leaving the
        /// others and everything else alone. Returns how many stocks changed.
        /// </summary>
        Task<int> SaveSectors(IReadOnlyDictionary<string, string> sectors, CancellationToken cancellationToken = default);
        /// <summary>When the list was last saved, or null when it's empty.</summary>
        Task<DateTime?> LastUpdatedUtc(CancellationToken cancellationToken = default);
    }

    /// <summary>The trader's ticker picks from the <see cref="ITickerPickStore"/>, read once per run.</summary>
    public class StoreTickerPickProcessor : ITickerPickProcessor
    {
        private readonly ITickerPickStore _store;
        private readonly IAppCancellation _appCancellation;
        private readonly ILogger<StoreTickerPickProcessor> _logger;
        private IEnumerable<TickerPick> _tickers;

        public StoreTickerPickProcessor(ITickerPickStore store, IAppCancellation appCancellation, ILogger<StoreTickerPickProcessor> logger)
        {
            _store = store;
            _appCancellation = appCancellation;
            _logger = logger;
        }

        public async Task<IEnumerable<TickerPick>> GetTickers()
        {
            if (_tickers == null)
            {
                var picks = await _store.Load(_appCancellation.Token);
                if (picks.Count == 0)
                {
                    _logger.LogError("The TickerPicks table is empty: no ticker picks. Refresh them on NGUI's Picks page, or run RUN_TYPE=picks.");
                }
                _tickers = picks.Select(p => new TickerPick { Symbol = p.Symbol, Score = p.Score, Sector = p.Sector }).ToList();
            }
            return _tickers;
        }
    }
}
