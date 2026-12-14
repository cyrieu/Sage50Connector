using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Globalization;
using System.IO;

namespace Sage50Connector.Helpers
{
    /// <summary>
    /// Remembers when the last full refresh cycle finished, per Rutter connection.
    ///
    /// The file sits next to sage50Config.json and holds no credentials. A restart
    /// or an MSI upgrade can show the same time again; switching company files
    /// loads that company's time instead of the one that was just syncing.
    /// </summary>
    internal static class SyncCompletionStore
    {
        internal static readonly string FilePath = Path.Combine(
            ConnectorConfig.ConfigDirectory, "sync-completion.json");

        private static readonly object gate = new object();

        public static DateTime? TryLoad(string connectionId, string companyGuid)
        {
            lock (gate)
            {
                try
                {
                    JObject match = Find(LoadRoot(), connectionId, companyGuid);
                    if (match == null) return null;
                    return ParseCompletedAt(match.Value<string>("completedAt"));
                }
                catch (Exception ex)
                {
                    global::Sage50Connector.Program.WriteToFile(
                        "Could not read last sync completed time: " + ex.GetType().Name + ": " + ex.Message);
                    return null;
                }
            }
        }

        /// <summary>
        /// The company sage50Config.json currently names. Used when the in-memory
        /// connection id has already been cleared for a switch.
        /// </summary>
        public static DateTime? TryLoadActive()
        {
            try
            {
                ConnectorConfig config = ConnectorConfig.Load();
                return TryLoad(config.ConnectionId, config.CompanyGuid);
            }
            catch (Exception ex)
            {
                global::Sage50Connector.Program.WriteToFile(
                    "Could not read last sync completed time: " + ex.GetType().Name + ": " + ex.Message);
                return null;
            }
        }

        public static void Save(
            string connectionId,
            string companyGuid,
            string companyName,
            DateTime completedLocal)
        {
            if (string.IsNullOrWhiteSpace(connectionId) && string.IsNullOrWhiteSpace(companyGuid))
                return;

            lock (gate)
            {
                JObject root = LoadRoot();
                JArray companies = root["companies"] as JArray;
                var kept = new JArray();
                if (companies != null)
                {
                    foreach (JToken token in companies)
                    {
                        JObject entry = token as JObject;
                        if (entry == null) continue;
                        if (Matches(entry, connectionId, companyGuid)) continue;
                        kept.Add(entry);
                    }
                }

                kept.Add(new JObject
                {
                    ["connectionId"] = connectionId,
                    ["companyGuid"] = companyGuid,
                    ["companyName"] = companyName,
                    ["completedAt"] = completedLocal.ToUniversalTime()
                        .ToString("o", CultureInfo.InvariantCulture),
                });
                AtomicFile.WriteAllText(
                    FilePath,
                    new JObject { ["companies"] = kept }.ToString(Formatting.Indented));
            }
        }

        private static JObject LoadRoot()
        {
            try
            {
                if (!File.Exists(FilePath))
                    return new JObject { ["companies"] = new JArray() };
                JObject root = JObject.Parse(File.ReadAllText(FilePath));
                if (!(root["companies"] is JArray))
                    root["companies"] = new JArray();
                return root;
            }
            catch
            {
                return new JObject { ["companies"] = new JArray() };
            }
        }

        private static JObject Find(JObject root, string connectionId, string companyGuid)
        {
            JArray companies = root["companies"] as JArray;
            if (companies == null) return null;
            foreach (JToken token in companies)
            {
                JObject entry = token as JObject;
                if (entry != null && Matches(entry, connectionId, companyGuid))
                    return entry;
            }
            return null;
        }

        private static bool Matches(JObject entry, string connectionId, string companyGuid)
        {
            if (!string.IsNullOrWhiteSpace(connectionId))
            {
                return string.Equals(
                    entry.Value<string>("connectionId"),
                    connectionId,
                    StringComparison.OrdinalIgnoreCase);
            }
            if (!string.IsNullOrWhiteSpace(companyGuid))
            {
                return string.Equals(
                    entry.Value<string>("companyGuid"),
                    companyGuid,
                    StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }

        private static DateTime? ParseCompletedAt(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            DateTime parsed;
            if (!DateTime.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out parsed))
            {
                return null;
            }
            if (parsed.Kind == DateTimeKind.Unspecified)
                parsed = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            return parsed.ToLocalTime();
        }
    }
}
