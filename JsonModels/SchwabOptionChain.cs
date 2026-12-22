using System.Text.Json;
using System.Text.Json.Nodes;

namespace NumbersGoUpBase.JsonModels
{
    /// <summary>One contract from Schwab's /marketdata/v1/chains response (only the fields used).</summary>
    public class SchwabOptionContract
    {
        public string PutCall { get; set; }
        public string Symbol { get; set; }
        public double? Bid { get; set; }
        public double? Ask { get; set; }
        public double? Mark { get; set; }
        public long BidSize { get; set; }
        public long AskSize { get; set; }
        public long TotalVolume { get; set; }
        public long OpenInterest { get; set; }
        public double? Volatility { get; set; }
        public long? QuoteTimeInLong { get; set; }
        public double StrikePrice { get; set; }
        public int DaysToExpiration { get; set; }
        public bool NonStandard { get; set; }
        public bool Mini { get; set; }
    }

    public record OptionChainContract(DateTime ExpirationDate, SchwabOptionContract Contract);

    public record OptionChain(string Symbol, double UnderlyingPrice, IReadOnlyList<OptionChainContract> Contracts)
    {
        /// <summary>
        /// Reads a chains response. The calls and puts are maps of "yyyy-MM-dd:daysToExpiration" to strike to contracts.
        /// Returns null when Schwab reports no chain (status other than SUCCESS).
        /// </summary>
        public static OptionChain Parse(string json, JsonSerializerOptions options)
        {
            var root = JsonNode.Parse(json);
            if (root?["status"]?.GetValue<string>() != "SUCCESS") { return null; }
            var contracts = new List<OptionChainContract>();
            foreach (var side in new[] { "callExpDateMap", "putExpDateMap" })
            {
                if (root[side] is not JsonObject expirations) { continue; }
                foreach (var (key, strikes) in expirations)
                {
                    if (strikes is not JsonObject strikeMap || !DateTime.TryParseExact(key.Split(':')[0], "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var expiration)) { continue; }
                    foreach (var (_, list) in strikeMap)
                    {
                        foreach (var item in list?.AsArray() ?? new JsonArray())
                        {
                            var contract = item.Deserialize<SchwabOptionContract>(options);
                            if (contract != null) { contracts.Add(new OptionChainContract(expiration, contract)); }
                        }
                    }
                }
            }
            return new OptionChain(root["symbol"]?.GetValue<string>(), root["underlyingPrice"]?.GetValue<double>() ?? 0, contracts);
        }
    }
}
