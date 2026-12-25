using Microsoft.Extensions.Configuration;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NumbersGoUpBase.Utils
{
    /// <summary>
    /// Settings saved from NGUInterface, in %USERPROFILE%\.numbersgoup\live_settings.json. The live runner and NGUInterface both
    /// read it over their own appsettings.json, so a saved value applies to the next run without a rebuild. The simulator doesn't read it.
    /// </summary>
    public static class LiveSettings
    {
        /// <summary>Setting that moves the file elsewhere, for tests and trial copies.</summary>
        public const string FILE_KEY = "LiveSettingsFile";
        private const string FILE_NAME = "live_settings.json";
        private static readonly object _saving = new();

        public static string FilePath(IConfiguration configuration)
        {
            var configured = configuration[FILE_KEY];
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(NumbersGoUpPaths.DataDirectory(), FILE_NAME)
                : Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured), AppContext.BaseDirectory);
        }

        /// <summary>
        /// Adds the saved settings over everything added so far. A missing file is fine, but an unreadable one stops the app: trading on
        /// without the saved cash percentage could spend cash that was meant to be held.
        /// </summary>
        public static IConfigurationBuilder AddLiveSettings(this IConfigurationBuilder builder, IConfiguration configuration) =>
            builder.AddJsonFile(FilePath(configuration), optional: true, reloadOnChange: false);

        /// <summary>Saves the share of equity to hold as cash (0.2 = 20%); 0 turns fixed cash off. Returns the file written.</summary>
        public static string SaveFixedCash(IConfiguration configuration, double share)
            => Save(configuration, "FixedCash", new JsonObject { ["Enabled"] = share > 0, ["Share"] = share });

        /// <summary>Saves whether the scheduled run downloads minute bars. Returns the file written.</summary>
        public static string SaveDailyMinuteBars(IConfiguration configuration, bool on)
            => Save(configuration, MinuteBarSettings.SECTION, new JsonObject { [nameof(MinuteBarSettings.DailyDownload)] = on });

        /// <summary>Replaces one section and keeps the others. An unreadable file is left alone, as it may hold a cash percentage.</summary>
        private static string Save(IConfiguration configuration, string section, JsonObject values)
        {
            lock (_saving)
            {
                var path = FilePath(configuration);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                var settings = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)).AsObject() : new JsonObject();
                settings["//"] = "Written by NGUInterface. These values are used instead of the ones in appsettings.json, by live runs and by runs started from NGUInterface.";
                settings[section] = values;
                // Written aside and moved into place, so that a run never reads half a file.
                var temp = path + ".tmp";
                File.WriteAllText(temp, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                File.Move(temp, path, overwrite: true);
                return path;
            }
        }
    }
}
