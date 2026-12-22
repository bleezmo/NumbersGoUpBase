using Microsoft.Extensions.Configuration;
using NumbersGoUpBase.JsonModels;
using System.Text;
using System.Text.Json;

namespace NumbersGoUpBase.Utils
{
    /// <summary>Schwab app credentials. Accepts the local (schwab_*) or the NumbersGoUpFunctions (Schwab*) key names.</summary>
    public record SchwabCredentials(string AppKey, string AppSecret, string KeyIV, string AccountNumber)
    {
        public const string CALLBACK_URL_KEY = "SchwabCallbackUrl";
        // The callback registered with Schwab for local use (https://127.0.0.1/{AuthPath} in the SchwabAuth app).
        public const string DEFAULT_CALLBACK_URL = "https://127.0.0.1/schwabauth";

        public static SchwabCredentials FromConfiguration(IConfiguration configuration) => new(
            configuration["schwab_appkey"] ?? configuration["SchwabAppKey"],
            configuration["schwab_appsecret"] ?? configuration["SchwabAppSecret"],
            configuration["schwab_keyiv"] ?? configuration["SchwabDecryptKeyIV"],
            configuration["SchwabAccountNumber"]);

        public string MissingSettings()
        {
            var missing = new[]
            {
                (Value: AppKey, Name: "schwab_appkey"),
                (Value: AppSecret, Name: "schwab_appsecret"),
                (Value: KeyIV, Name: "schwab_keyiv"),
            }.Where(s => string.IsNullOrWhiteSpace(s.Value)).Select(s => s.Name).ToArray();
            return missing.Length == 0 ? null : string.Join(", ", missing);
        }

        public static string GetCallbackUrl(IConfiguration configuration) =>
            string.IsNullOrWhiteSpace(configuration[CALLBACK_URL_KEY]) ? DEFAULT_CALLBACK_URL : configuration[CALLBACK_URL_KEY];

        public string AuthorizeUrl(string callbackUrl) =>
            $"{SchwabConfig.BaseUrl}/v1/oauth/authorize?client_id={Uri.EscapeDataString(AppKey)}&redirect_uri={Uri.EscapeDataString(callbackUrl)}";
    }

    public static class NumbersGoUpPaths
    {
        /// <summary>
        /// %USERPROFILE%\.numbersgoup: local data shared by NumbersGoUp and SchwabLocalAuth (refresh token, SQLite database).
        /// Deliberately not under AppData: Windows redirects AppData writes from processes started by packaged apps
        /// (e.g. a terminal inside the Claude desktop app) to a private copy, so a scheduled task and a terminal would
        /// otherwise see different files.
        /// </summary>
        public static string DataDirectory() =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".numbersgoup");
    }

    /// <summary>
    /// Location of the encrypted Schwab refresh token. Defaults to %USERPROFILE%\.numbersgoup\refresh_token, outside bin,
    /// because the NumbersGoUp build copies its refresh_token file into bin and would overwrite a newer token.
    /// </summary>
    public static class SchwabTokenStore
    {
        public const string REFRESH_TOKEN_FILE_KEY = "SchwabRefreshTokenFile";
        private const string FILE_NAME = "refresh_token";

        /// <summary>Schwab refresh tokens expire 7 days after they are issued; signing in again is the only way to extend them.</summary>
        public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(7);

        public static string DefaultPath() => Path.Combine(NumbersGoUpPaths.DataDirectory(), FILE_NAME);

        /// <summary>Where a new token is written.</summary>
        public static string WritePath(IConfiguration configuration)
        {
            var configured = configuration[REFRESH_TOKEN_FILE_KEY];
            return string.IsNullOrWhiteSpace(configured)
                ? DefaultPath()
                : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured), AppContext.BaseDirectory);
        }

        /// <summary>Places a token is read from, in order. Falls back to the legacy location next to the executable.</summary>
        public static string[] ReadCandidates(IConfiguration configuration)
        {
            if (!string.IsNullOrWhiteSpace(configuration[REFRESH_TOKEN_FILE_KEY])) { return new[] { WritePath(configuration) }; }
            return new[] { DefaultPath(), Path.Combine(Directory.GetCurrentDirectory(), FILE_NAME), Path.Combine(AppContext.BaseDirectory, FILE_NAME) }
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public static string FindExisting(IConfiguration configuration) => ReadCandidates(configuration).FirstOrDefault(File.Exists);

        /// <summary>Approximate issue time: the file is written when the token is issued.</summary>
        public static DateTime? IssuedUtc(string path) => path != null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

        public static TimeSpan? Remaining(string path) => IssuedUtc(path) is DateTime issued ? issued.Add(RefreshTokenLifetime) - DateTime.UtcNow : null;

        public static void Write(string path, string encryptedBase64)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + ".tmp";
            File.WriteAllText(temp, encryptedBase64);
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>Calls to Schwab's OAuth token endpoint, shared by NumbersGoUp and SchwabLocalAuth.</summary>
    public static class SchwabTokenClient
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

        /// <summary>Schwab compresses some responses (notably error bodies), so decompress automatically.</summary>
        public static HttpClient CreateHttpClient() =>
            new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });

        /// <summary>POSTs to the Schwab token endpoint with HTTP basic app credentials.</summary>
        /// <param name="httpClient">Optional client (for tests); by default a new decompressing client is used.</param>
        public static async Task<(AuthTokens auth, string error)> RequestToken(SchwabCredentials credentials, IEnumerable<KeyValuePair<string, string>> form, CancellationToken cancellationToken, HttpClient httpClient = null)
        {
            var authBasic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credentials.AppKey}:{credentials.AppSecret}"));
            using var requestMessage = new HttpRequestMessage(HttpMethod.Post, $"{SchwabConfig.BaseUrl}{SchwabConfig.TokenRefreshEndpoint}");
            requestMessage.Headers.Add("Authorization", $"Basic {authBasic}");
            requestMessage.Content = new FormUrlEncodedContent(form);
            using var ownedClient = httpClient == null ? CreateHttpClient() : null;
            using var response = await (httpClient ?? ownedClient).SendAsync(requestMessage, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"{(int)response.StatusCode} {response.ReasonPhrase}: {(body.Length <= 300 ? body : body[..300])}");
            }
            var auth = JsonSerializer.Deserialize<AuthTokens>(body);
            return auth?.access_token == null ? (null, "Token response had no access token") : (auth, null);
        }

        /// <summary>Exchanges an OAuth authorization code and saves the encrypted refresh token. Returns the saved path and the access token.</summary>
        public static async Task<(string path, string accessToken, string error)> ExchangeCodeAndSave(IConfiguration configuration, string code, string callbackUrl, CancellationToken cancellationToken, HttpClient httpClient = null)
        {
            var credentials = SchwabCredentials.FromConfiguration(configuration);
            var (auth, error) = await RequestToken(credentials, new[]
            {
                KeyValuePair.Create("grant_type", "authorization_code"),
                KeyValuePair.Create("code", code),
                KeyValuePair.Create("redirect_uri", callbackUrl)
            }, cancellationToken, httpClient);
            if (auth == null || string.IsNullOrEmpty(auth.refresh_token))
            {
                return (null, null, $"Token exchange failed: {error ?? "no refresh token returned"}");
            }
            var path = SchwabTokenStore.WritePath(configuration);
            SchwabTokenStore.Write(path, RefreshTokenCrypto.EncryptToBase64(auth.refresh_token, credentials.KeyIV));
            return (path, auth.access_token, null);
        }

        /// <summary>
        /// Read-only check: lists the account numbers the access token can reach and confirms the configured one is among them,
        /// using the same match as SchwabService.
        /// </summary>
        public static async Task<(bool ok, string message)> VerifyAccount(SchwabCredentials credentials, string accessToken, CancellationToken cancellationToken, HttpClient httpClient = null)
        {
            using var ownedClient = httpClient == null ? CreateHttpClient() : null;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{SchwabConfig.BaseUrl}{SchwabConfig.AccountsEndpoint}");
            request.Headers.Add("Accept", "application/json");
            request.Headers.Add("Authorization", $"Bearer {accessToken}");
            using var response = await (httpClient ?? ownedClient).SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return (false, $"Account lookup failed: {(int)response.StatusCode} {response.ReasonPhrase}");
            }
            var accounts = JsonSerializer.Deserialize<SchwabAccount[]>(await response.Content.ReadAsStringAsync(cancellationToken), JsonOptions) ?? Array.Empty<SchwabAccount>();
            if (string.IsNullOrWhiteSpace(credentials.AccountNumber))
            {
                return (false, $"Token can access {accounts.Length} account(s), but SchwabAccountNumber is not configured.");
            }
            var match = accounts.FirstOrDefault(a => credentials.AccountNumber.Contains(a.AccountNumber));
            return match == null
                ? (false, $"Configured account {Mask(credentials.AccountNumber)} is not among the {accounts.Length} account(s) this token can access.")
                : (true, $"Verified access to account {Mask(match.AccountNumber)}.");
        }

        public static string Mask(string accountNumber) =>
            accountNumber == null || accountNumber.Length <= 4 ? "****" : $"****{accountNumber[^4..]}";

        public static string FormatSpan(TimeSpan span) =>
            span.TotalDays >= 1 ? $"{span.TotalDays:0.0} days" : $"{span.TotalHours:0.0} hours";
    }
}
