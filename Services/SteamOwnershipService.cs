using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Playnite.SDK;
using SteamAccountSwitcher.Steam;

namespace SteamAccountSwitcher.Services
{
    public enum OwnershipStatus
    {
        Unknown,
        OwnedBySecondary,
        NotOwnedBySecondary
    }

    public enum OwnershipDecisionKind
    {
        /// <summary>Not enough data — prompt.</summary>
        Unknown,
        /// <summary>Positively owned only by main — auto-link main.</summary>
        MainOnly,
        /// <summary>Positively owned only by one secondary — auto-link that account.</summary>
        SecondaryOnly,
        /// <summary>Owned by main and at least one secondary — prompt.</summary>
        Shared,
        /// <summary>In Playnite but not in any fetched owned list (family share / borrow) — prompt.</summary>
        Unowned
    }

    public sealed class OwnershipDecision
    {
        public OwnershipDecisionKind Kind { get; set; } = OwnershipDecisionKind.Unknown;
        public string SuggestedAccountName { get; set; }
        public string SuggestedSteamId64 { get; set; }
    }

    public sealed class PlayniteSteamAccountsConfig
    {
        public string MainUserId { get; set; }
        public List<string> AdditionalAccountIds { get; set; } = new List<string>();
        public string ConfigPath { get; set; }
    }

    public sealed class SteamOwnershipService
    {
        public static readonly Guid SteamLibraryPluginId = Guid.Parse("CB91DFC9-B977-43BF-8E70-55F46E410FAB");

        private static readonly ILogger Logger = LogManager.GetLogger();
        private readonly SteamClientManager steam;
        private readonly Func<string> apiKeyProvider;
        private readonly Func<string> secondarySteamIdsProvider;
        private readonly object sync = new object();

        private HashSet<string> mainOwnedAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool mainLibraryLoaded;
        private Dictionary<string, HashSet<string>> secondaryOwnedByAccount =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> secondaryOwnedAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private List<string> resolvedSecondaryIds = new List<string>();
        private string resolvedMainUserId;
        private bool cacheValid;
        private DateTime lastRefreshUtc = DateTime.MinValue;
        private string lastStatusMessage = "Ownership cache not loaded.";

        public SteamOwnershipService(
            SteamClientManager steam,
            Func<string> apiKeyProvider,
            Func<string> secondarySteamIdsProvider = null)
        {
            this.steam = steam;
            this.apiKeyProvider = apiKeyProvider ?? (() => null);
            this.secondarySteamIdsProvider = secondarySteamIdsProvider ?? (() => null);

            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch
            {
                // ignored
            }
        }

        public bool HasCache => cacheValid;
        public string LastStatusMessage => lastStatusMessage;

        public IReadOnlyList<string> ResolvedSecondaryIds
        {
            get
            {
                lock (sync)
                {
                    return resolvedSecondaryIds.ToList();
                }
            }
        }

        public string ResolveApiKey()
        {
            return ResolveApiKeyForSteamId(null);
        }

        public string ResolveApiKeyForSteamId(string steamId64)
        {
            var raw = apiKeyProvider()?.Trim();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return TryReadApiKeyFromPlayniteSteamConfig();
            }

            var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith("#"))
                .ToList();

            if (!string.IsNullOrWhiteSpace(steamId64))
            {
                foreach (var line in lines)
                {
                    var idx = line.IndexOf('=');
                    if (idx <= 0)
                    {
                        continue;
                    }

                    var id = line.Substring(0, idx).Trim();
                    var key = line.Substring(idx + 1).Trim();
                    if (string.Equals(id, steamId64, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(key))
                    {
                        return key;
                    }
                }
            }

            foreach (var line in lines)
            {
                if (!line.Contains("="))
                {
                    return line.Trim();
                }
            }

            foreach (var line in lines)
            {
                var idx = line.IndexOf('=');
                if (idx > 0)
                {
                    var key = line.Substring(idx + 1).Trim();
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        return key;
                    }
                }
            }

            return TryReadApiKeyFromPlayniteSteamConfig();
        }

        public List<string> ResolveSecondarySteamIds()
        {
            var configured = ParseIdList(secondarySteamIdsProvider());
            if (configured.Count > 0)
            {
                return configured;
            }

            var fromPlaynite = TryReadPlayniteSteamAccountsConfig();
            if (fromPlaynite.AdditionalAccountIds.Count > 0)
            {
                return fromPlaynite.AdditionalAccountIds;
            }

            var accounts = steam.GetAccounts();
            if (accounts.Count < 2)
            {
                return new List<string>();
            }

            var current = steam.GetCurrentAutoLoginUser();
            var main = accounts.FirstOrDefault(a =>
                string.Equals(a.AccountName, current, StringComparison.OrdinalIgnoreCase))
                ?? steam.GetMostRecentAccount();

            return accounts
                .Where(a => main == null ||
                            !string.Equals(a.SteamId64, main.SteamId64, StringComparison.OrdinalIgnoreCase))
                .Select(a => a.SteamId64)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public string ResolveMainSteamId64()
        {
            var playnite = TryReadPlayniteSteamAccountsConfig();
            if (!string.IsNullOrWhiteSpace(playnite.MainUserId))
            {
                return playnite.MainUserId;
            }

            var secondaries = new HashSet<string>(ResolveSecondarySteamIds(), StringComparer.OrdinalIgnoreCase);
            var accounts = steam.GetAccounts();
            var main = accounts.FirstOrDefault(a => !secondaries.Contains(a.SteamId64 ?? string.Empty));
            return main?.SteamId64 ?? steam.GetMostRecentAccount()?.SteamId64;
        }

        public SteamAccount ResolveMainAccount()
        {
            var accounts = steam.GetAccounts();
            if (accounts.Count == 0)
            {
                return null;
            }

            var mainId = ResolveMainSteamId64();
            if (!string.IsNullOrWhiteSpace(mainId))
            {
                var byId = accounts.FirstOrDefault(a =>
                    string.Equals(a.SteamId64, mainId, StringComparison.OrdinalIgnoreCase));
                if (byId != null)
                {
                    return byId;
                }
            }

            var secondaries = new HashSet<string>(ResolveSecondarySteamIds(), StringComparer.OrdinalIgnoreCase);
            var notSecondary = accounts.FirstOrDefault(a => !secondaries.Contains(a.SteamId64 ?? string.Empty));
            return notSecondary ?? steam.GetMostRecentAccount() ?? accounts.First();
        }

        public SteamAccount ResolveAccountBySteamId(string steamId64)
        {
            if (string.IsNullOrWhiteSpace(steamId64))
            {
                return null;
            }

            return steam.GetAccounts().FirstOrDefault(a =>
                string.Equals(a.SteamId64, steamId64, StringComparison.OrdinalIgnoreCase));
        }

        [Obsolete("Use GetDecision for proper main/secondary ownership.")]
        public OwnershipStatus GetOwnershipStatus(string appId)
        {
            var decision = GetDecision(appId);
            switch (decision.Kind)
            {
                case OwnershipDecisionKind.SecondaryOnly:
                case OwnershipDecisionKind.Shared:
                    return OwnershipStatus.OwnedBySecondary;
                case OwnershipDecisionKind.MainOnly:
                    return OwnershipStatus.NotOwnedBySecondary;
                default:
                    return OwnershipStatus.Unknown;
            }
        }

        /// <summary>
        /// Positive ownership only. Never treats "missing from secondary list" as main-owned
        /// unless the main library was loaded and contains the app.
        /// </summary>
        public OwnershipDecision GetDecision(string appId)
        {
            var decision = new OwnershipDecision { Kind = OwnershipDecisionKind.Unknown };
            if (string.IsNullOrWhiteSpace(appId) || !cacheValid)
            {
                return decision;
            }

            lock (sync)
            {
                var secondaryOwners = secondaryOwnedByAccount
                    .Where(kv => kv.Value.Contains(appId))
                    .Select(kv => kv.Key)
                    .ToList();
                var inSecondary = secondaryOwners.Count > 0;
                var inMain = mainLibraryLoaded && mainOwnedAppIds.Contains(appId);

                if (mainLibraryLoaded)
                {
                    if (inMain && inSecondary)
                    {
                        decision.Kind = OwnershipDecisionKind.Shared;
                        return decision;
                    }

                    if (inMain)
                    {
                        decision.Kind = OwnershipDecisionKind.MainOnly;
                        var main = ResolveMainAccount();
                        decision.SuggestedAccountName = main?.AccountName;
                        decision.SuggestedSteamId64 = resolvedMainUserId;
                        return decision;
                    }

                    if (secondaryOwners.Count == 1)
                    {
                        decision.Kind = OwnershipDecisionKind.SecondaryOnly;
                        decision.SuggestedSteamId64 = secondaryOwners[0];
                        decision.SuggestedAccountName = ResolveAccountBySteamId(secondaryOwners[0])?.AccountName;
                        return decision;
                    }

                    if (secondaryOwners.Count > 1)
                    {
                        decision.Kind = OwnershipDecisionKind.Shared;
                        return decision;
                    }

                    // In Playnite library but neither account's GetOwnedGames lists it
                    // (family share / borrow / free weekend, etc.)
                    decision.Kind = OwnershipDecisionKind.Unowned;
                    return decision;
                }

                // Main library unavailable — never assume main-only from absence in S.
                if (secondaryOwners.Count == 1)
                {
                    decision.Kind = OwnershipDecisionKind.SecondaryOnly;
                    decision.SuggestedSteamId64 = secondaryOwners[0];
                    decision.SuggestedAccountName = ResolveAccountBySteamId(secondaryOwners[0])?.AccountName;
                    return decision;
                }

                if (secondaryOwners.Count > 1)
                {
                    decision.Kind = OwnershipDecisionKind.Shared;
                }

                return decision;
            }
        }

        public async Task<bool> RefreshAsync(bool force = false)
        {
            if (!force && cacheValid && (DateTime.UtcNow - lastRefreshUtc).TotalMinutes < 30)
            {
                return true;
            }

            var secondaryIds = ResolveSecondarySteamIds();
            var mainId = ResolveMainSteamId64();
            if (secondaryIds.Count == 0 && string.IsNullOrWhiteSpace(mainId))
            {
                lastStatusMessage =
                    "No Steam account IDs found. Import from Playnite Steam settings or paste SteamID64 values.";
                Logger.Info(lastStatusMessage);
                lock (sync)
                {
                    cacheValid = false;
                    resolvedSecondaryIds = new List<string>();
                    mainLibraryLoaded = false;
                }

                return false;
            }

            var errors = new List<string>();
            var perSecondary = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var union = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loadedSecondaries = 0;

            foreach (var steamId in secondaryIds)
            {
                try
                {
                    var apiKey = ResolveApiKeyForSteamId(steamId);
                    if (string.IsNullOrWhiteSpace(apiKey))
                    {
                        errors.Add($"secondary {steamId}: needs API key");
                        continue;
                    }

                    var owned = await FetchOwnedAppIdsViaApiAsync(apiKey, steamId).ConfigureAwait(false);
                    if (owned == null || owned.Count == 0)
                    {
                        errors.Add($"secondary {steamId}: empty / private / key mismatch");
                        continue;
                    }

                    perSecondary[steamId] = owned;
                    foreach (var appId in owned)
                    {
                        union.Add(appId);
                    }

                    loadedSecondaries++;
                    Logger.Info($"Loaded {owned.Count} owned apps for secondary {steamId}.");
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"Failed loading ownership for secondary {steamId}");
                    errors.Add($"secondary {steamId}: {ex.Message}");
                }
            }

            var mainOwned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mainLoaded = false;
            if (!string.IsNullOrWhiteSpace(mainId))
            {
                try
                {
                    var apiKey = ResolveApiKeyForSteamId(mainId);
                    if (string.IsNullOrWhiteSpace(apiKey))
                    {
                        errors.Add($"main {mainId}: no API key (main-only auto-tag disabled until provided)");
                    }
                    else
                    {
                        mainOwned = await FetchOwnedAppIdsViaApiAsync(apiKey, mainId).ConfigureAwait(false)
                                    ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (mainOwned.Count == 0)
                        {
                            errors.Add($"main {mainId}: empty / private / key mismatch");
                        }
                        else
                        {
                            mainLoaded = true;
                            Logger.Info($"Loaded {mainOwned.Count} owned apps for main {mainId}.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"Failed loading ownership for main {mainId}");
                    errors.Add($"main {mainId}: {ex.Message}");
                }
            }

            if (loadedSecondaries == 0 && !mainLoaded)
            {
                lastStatusMessage =
                    "Could not load ownership for any account.\n\n" +
                    "Paste API key(s) as SteamID64=APIKEY (include main + each secondary).\n\n" +
                    (errors.Count > 0 ? string.Join("\n", errors) : string.Empty);
                lock (sync)
                {
                    cacheValid = false;
                    mainLibraryLoaded = false;
                }

                return false;
            }

            lock (sync)
            {
                secondaryOwnedByAccount = perSecondary;
                secondaryOwnedAppIds = union;
                resolvedSecondaryIds = secondaryIds;
                resolvedMainUserId = mainId;
                mainOwnedAppIds = mainOwned;
                mainLibraryLoaded = mainLoaded;
                cacheValid = true;
                lastRefreshUtc = DateTime.UtcNow;
            }

            lastStatusMessage =
                $"Ownership cache OK: main={(mainLoaded ? mainOwned.Count + " apps" : "not loaded")}, " +
                $"secondary={union.Count} apps across {loadedSecondaries}/{Math.Max(secondaryIds.Count, 1)} account(s).";
            if (errors.Count > 0)
            {
                lastStatusMessage += " Notes: " + string.Join("; ", errors);
            }

            Logger.Info(lastStatusMessage);
            return true;
        }

        public HashSet<string> GetSecondaryOwnedAppIdsSnapshot()
        {
            lock (sync)
            {
                return new HashSet<string>(secondaryOwnedAppIds, StringComparer.OrdinalIgnoreCase);
            }
        }

        public static List<string> ParseIdList(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return new List<string>();
            }

            return Regex.Split(text.Trim(), @"[\s,;]+")
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s) && s.All(char.IsDigit) && s.Length >= 15)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static string JoinIdList(IEnumerable<string> ids)
        {
            return string.Join(Environment.NewLine, ids ?? Enumerable.Empty<string>());
        }

        public static PlayniteSteamAccountsConfig TryReadPlayniteSteamAccountsConfig()
        {
            var result = new PlayniteSteamAccountsConfig();
            try
            {
                foreach (var path in EnumerateSteamConfigPaths())
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var root = JObject.Parse(File.ReadAllText(path));
                    result.ConfigPath = path;

                    var main =
                        root.Value<string>("UserId")
                        ?? root.SelectToken("Settings.UserId")?.ToString();
                    if (!string.IsNullOrWhiteSpace(main))
                    {
                        result.MainUserId = main.Trim();
                    }

                    var accounts = root.SelectToken("AdditionalAccounts") as JArray
                                   ?? root.SelectToken("Settings.AdditionalAccounts") as JArray;
                    if (accounts == null)
                    {
                        continue;
                    }

                    foreach (var account in accounts)
                    {
                        var id = account["AccountId"]?.ToString()
                                 ?? account["SteamId"]?.ToString()
                                 ?? account["SteamId64"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            result.AdditionalAccountIds.Add(id.Trim());
                        }
                    }

                    result.AdditionalAccountIds = result.AdditionalAccountIds
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (!string.IsNullOrWhiteSpace(result.MainUserId) || result.AdditionalAccountIds.Count > 0)
                    {
                        return result;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed reading Playnite Steam accounts config.");
            }

            return result;
        }

        public static IEnumerable<string> TryReadAdditionalAccountSteamIds()
        {
            return TryReadPlayniteSteamAccountsConfig().AdditionalAccountIds;
        }

        public static string TryReadApiKeyFromPlayniteSteamConfig()
        {
            try
            {
                foreach (var path in EnumerateSteamConfigPaths())
                {
                    if (!File.Exists(path))
                    {
                        continue;
                    }

                    var root = JObject.Parse(File.ReadAllText(path));
                    var key =
                        root.SelectToken("ApiKey")?.ToString()
                        ?? root.SelectToken("APIKey")?.ToString()
                        ?? root.SelectToken("Settings.ApiKey")?.ToString();

                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        return key.Trim();
                    }

                    foreach (var token in root.SelectTokens("$..ApiKey").Concat(root.SelectTokens("$..APIKey")))
                    {
                        var value = token?.ToString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            return value.Trim();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed reading API key from Playnite Steam config.");
            }

            return null;
        }

        private async Task<HashSet<string>> FetchOwnedAppIdsViaApiAsync(string apiKey, string steamId64)
        {
            var url =
                "https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/" +
                $"?key={Uri.EscapeDataString(apiKey)}" +
                $"&steamid={Uri.EscapeDataString(steamId64)}" +
                "&include_appinfo=0&include_played_free_games=1&include_free_sub=1&skip_unvetted_apps=0";

            var json = await DownloadStringAsync(url, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            var root = JObject.Parse(json);
            var games = root["response"]?["games"] as JArray;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (games == null)
            {
                Logger.Warn($"GetOwnedGames returned empty for {steamId64} (private profile or key mismatch).");
                return set;
            }

            foreach (var game in games)
            {
                var appId = game["appid"]?.ToString();
                if (!string.IsNullOrWhiteSpace(appId))
                {
                    set.Add(appId);
                }
            }

            return set;
        }

        private static Task<string> DownloadStringAsync(string url, TimeSpan timeout)
        {
            return Task.Run(() =>
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.UserAgent = "SteamAccountSwitcher-Playnite/1.0";
                request.Timeout = (int)timeout.TotalMilliseconds;
                request.ReadWriteTimeout = (int)timeout.TotalMilliseconds;
                request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

                using (var response = (HttpWebResponse)request.GetResponse())
                using (var stream = response.GetResponseStream())
                using (var reader = new StreamReader(stream ?? Stream.Null))
                {
                    return reader.ReadToEnd();
                }
            });
        }

        private static IEnumerable<string> EnumerateSteamConfigPaths()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var id = SteamLibraryPluginId.ToString();
            var idLower = id.ToLowerInvariant();

            yield return Path.Combine(appData, "Playnite", "ExtensionsData", id, "config.json");
            yield return Path.Combine(appData, "Playnite", "ExtensionsData", idLower, "config.json");
            yield return Path.Combine(localAppData, "Playnite", "ExtensionsData", id, "config.json");
            yield return Path.Combine(localAppData, "Playnite", "User Data", "ExtensionsData", id, "config.json");
        }
    }
}
