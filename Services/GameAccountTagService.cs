using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Playnite.SDK;
using Playnite.SDK.Models;
using SteamAccountSwitcher.Steam;

namespace SteamAccountSwitcher.Services
{
    public enum AccountLinkMode
    {
        None,
        SpecificAccount,
        AlwaysAsk,
        AnyAccount
    }

    public enum AccountLinkSource
    {
        None,
        Auto,
        Manual
    }

    public sealed class AccountLink
    {
        public AccountLinkMode Mode { get; set; }
        public string AccountName { get; set; }
        public AccountLinkSource Source { get; set; }

        public bool IsLinked => Mode != AccountLinkMode.None;
    }

    public sealed class GameLinkRecord
    {
        public AccountLinkMode Mode { get; set; }
        public string AccountName { get; set; }
        public AccountLinkSource Source { get; set; }
    }

    public sealed class GameLinkStore
    {
        public Dictionary<string, GameLinkRecord> Links { get; set; } = new Dictionary<string, GameLinkRecord>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class GameAccountTagService
    {
        public const string TagPrefix = "[Steam Account] ";
        public const string AlwaysAskToken = "Always Ask";
        public const string AnyAccountToken = "Any Account";

        private static readonly ILogger Logger = LogManager.GetLogger();
        private readonly IPlayniteAPI api;
        private readonly string storePath;
        private readonly object sync = new object();
        private GameLinkStore store;

        public GameAccountTagService(IPlayniteAPI api, string pluginUserDataPath)
        {
            this.api = api;
            storePath = System.IO.Path.Combine(pluginUserDataPath, "game_links.json");
            LoadStore();
        }

        public AccountLink GetLink(Game game)
        {
            if (game == null)
            {
                return new AccountLink { Mode = AccountLinkMode.None, Source = AccountLinkSource.None };
            }

            // Tag on the game is the source of truth. If the user removes it in Playnite,
            // clear any stale plugin record so the next launch prompts again.
            var tag = FindAccountTag(game);
            if (tag == null)
            {
                ClearRecord(game.Id);
                return new AccountLink { Mode = AccountLinkMode.None, Source = AccountLinkSource.None };
            }

            var fromTag = ParseTagName(tag.Name);
            if (!fromTag.IsLinked)
            {
                ClearRecord(game.Id);
                return fromTag;
            }

            lock (sync)
            {
                if (store.Links.TryGetValue(game.Id.ToString(), out var record) && record != null)
                {
                    // Keep auto/manual metadata from the store when it still matches the tag.
                    var sameAccount =
                        record.Mode == fromTag.Mode &&
                        (record.Mode != AccountLinkMode.SpecificAccount ||
                         string.Equals(record.AccountName, fromTag.AccountName, StringComparison.OrdinalIgnoreCase));

                    return new AccountLink
                    {
                        Mode = fromTag.Mode,
                        AccountName = fromTag.AccountName,
                        Source = sameAccount ? record.Source : AccountLinkSource.Manual
                    };
                }
            }

            fromTag.Source = AccountLinkSource.Manual;
            return fromTag;
        }

        public void SetLink(Game game, AccountLinkMode mode, string accountName, AccountLinkSource source)
        {
            if (game == null)
            {
                return;
            }

            RemoveAccountTags(game);

            if (mode == AccountLinkMode.None)
            {
                ClearRecord(game.Id);
                api.Database.Games.Update(game);
                return;
            }

            var tagName = BuildTagName(mode, accountName);
            var tag = GetOrCreateTag(tagName);
            if (game.TagIds == null)
            {
                game.TagIds = new List<Guid>();
            }

            if (!game.TagIds.Contains(tag.Id))
            {
                game.TagIds.Add(tag.Id);
            }

            SaveRecord(game.Id, new GameLinkRecord
            {
                Mode = mode,
                AccountName = mode == AccountLinkMode.SpecificAccount ? accountName : null,
                Source = source
            });

            api.Database.Games.Update(game);
        }

        public void SetSpecificAccount(Game game, string accountName, AccountLinkSource source)
        {
            SetLink(game, AccountLinkMode.SpecificAccount, accountName, source);
        }

        public void ClearLink(Game game)
        {
            SetLink(game, AccountLinkMode.None, null, AccountLinkSource.None);
        }

        public string BuildTagName(AccountLinkMode mode, string accountName)
        {
            switch (mode)
            {
                case AccountLinkMode.AlwaysAsk:
                    return TagPrefix + AlwaysAskToken;
                case AccountLinkMode.AnyAccount:
                    return TagPrefix + AnyAccountToken;
                case AccountLinkMode.SpecificAccount:
                    return TagPrefix + (accountName ?? string.Empty);
                default:
                    return null;
            }
        }

        public AccountLink ParseTagName(string tagName)
        {
            var link = new AccountLink { Mode = AccountLinkMode.None, Source = AccountLinkSource.None };
            if (string.IsNullOrWhiteSpace(tagName) ||
                !tagName.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return link;
            }

            var token = tagName.Substring(TagPrefix.Length).Trim();
            if (string.Equals(token, AlwaysAskToken, StringComparison.OrdinalIgnoreCase))
            {
                link.Mode = AccountLinkMode.AlwaysAsk;
            }
            else if (string.Equals(token, AnyAccountToken, StringComparison.OrdinalIgnoreCase))
            {
                link.Mode = AccountLinkMode.AnyAccount;
            }
            else if (!string.IsNullOrWhiteSpace(token))
            {
                link.Mode = AccountLinkMode.SpecificAccount;
                link.AccountName = token;
            }

            return link;
        }

        public SteamAccount ResolveSpecificAccount(AccountLink link, IList<SteamAccount> accounts)
        {
            if (link == null || link.Mode != AccountLinkMode.SpecificAccount || accounts == null ||
                string.IsNullOrWhiteSpace(link.AccountName))
            {
                return null;
            }

            var token = link.AccountName.Trim();

            // Prefer exact AccountName (login username)
            var byAccountName = accounts.FirstOrDefault(a =>
                string.Equals(a.AccountName, token, StringComparison.OrdinalIgnoreCase));
            if (byAccountName != null)
            {
                return byAccountName;
            }

            // SteamID64 stored directly
            var bySteamId = accounts.FirstOrDefault(a =>
                string.Equals(a.SteamId64, token, StringComparison.OrdinalIgnoreCase));
            if (bySteamId != null)
            {
                return bySteamId;
            }

            // Tag shaped like "Persona (username)"
            var open = token.LastIndexOf('(');
            var close = token.EndsWith(")") ? token.Length - 1 : -1;
            if (open > 0 && close > open)
            {
                var nestedUser = token.Substring(open + 1, close - open - 1).Trim();
                if (!string.IsNullOrWhiteSpace(nestedUser))
                {
                    var nested = accounts.FirstOrDefault(a =>
                        string.Equals(a.AccountName, nestedUser, StringComparison.OrdinalIgnoreCase));
                    if (nested != null)
                    {
                        return nested;
                    }
                }
            }

            // PersonaName only when unambiguous (avoid mixing two accounts that share a display name)
            var personaMatches = accounts
                .Where(a => string.Equals(a.PersonaName, token, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (personaMatches.Count == 1)
            {
                return personaMatches[0];
            }

            return null;
        }

        private Tag FindAccountTag(Game game)
        {
            if (game?.TagIds == null || game.TagIds.Count == 0)
            {
                return null;
            }

            foreach (var tagId in game.TagIds)
            {
                var tag = api.Database.Tags.Get(tagId);
                if (tag != null && tag.Name != null &&
                    tag.Name.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return tag;
                }
            }

            return null;
        }

        private void RemoveAccountTags(Game game)
        {
            if (game.TagIds == null || game.TagIds.Count == 0)
            {
                return;
            }

            var toRemove = new List<Guid>();
            foreach (var tagId in game.TagIds)
            {
                var tag = api.Database.Tags.Get(tagId);
                if (tag?.Name != null && tag.Name.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(tagId);
                }
            }

            foreach (var id in toRemove)
            {
                game.TagIds.Remove(id);
            }
        }

        private Tag GetOrCreateTag(string name)
        {
            var existing = api.Database.Tags.FirstOrDefault(t =>
                string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                return existing;
            }

            var tag = new Tag(name);
            api.Database.Tags.Add(tag);
            return tag;
        }

        private void SaveRecord(Guid gameId, GameLinkRecord record)
        {
            lock (sync)
            {
                store.Links[gameId.ToString()] = record;
                PersistStore();
            }
        }

        private void ClearRecord(Guid gameId)
        {
            lock (sync)
            {
                store.Links.Remove(gameId.ToString());
                PersistStore();
            }
        }

        private void LoadStore()
        {
            try
            {
                if (System.IO.File.Exists(storePath))
                {
                    var json = System.IO.File.ReadAllText(storePath);
                    store = JsonConvert.DeserializeObject<GameLinkStore>(json) ?? new GameLinkStore();
                    if (store.Links == null)
                    {
                        store.Links = new Dictionary<string, GameLinkRecord>(StringComparer.OrdinalIgnoreCase);
                    }
                }
                else
                {
                    store = new GameLinkStore();
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed loading game link store.");
                store = new GameLinkStore();
            }
        }

        private void PersistStore()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(storePath);
                if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
                {
                    System.IO.Directory.CreateDirectory(dir);
                }

                var json = JsonConvert.SerializeObject(store, Formatting.Indented);
                System.IO.File.WriteAllText(storePath, json);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed saving game link store.");
            }
        }
    }
}
