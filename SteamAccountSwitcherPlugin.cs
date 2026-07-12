using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using SteamAccountSwitcher.Services;
using SteamAccountSwitcher.Settings;
using SteamAccountSwitcher.Steam;
using SteamAccountSwitcher.Ui;

namespace SteamAccountSwitcher
{
    [LoadPlugin]
    public class SteamAccountSwitcherPlugin : GenericPlugin
    {
        public static readonly Guid SteamLibraryId = Guid.Parse("CB91DFC9-B977-43BF-8E70-55F46E410FAB");

        private static readonly ILogger Logger = LogManager.GetLogger();

        private readonly SteamAccountSwitcherSettingsViewModel settingsViewModel;
        private readonly HashSet<Guid> relaunchGuard = new HashSet<Guid>();
        private readonly object guardSync = new object();

        private SteamClientManager steamManager;
        private GameAccountTagService tagService;
        private SteamOwnershipService ownershipService;
        private bool ownershipHintPending;

        public SteamAccountSwitcherSettings Settings => settingsViewModel.Settings;

        public override Guid Id { get; } = Guid.Parse("DE8D2C6F-BF9B-467E-97E2-FB91CCF2DAC3");

        public SteamAccountSwitcherPlugin(IPlayniteAPI api) : base(api)
        {
            settingsViewModel = new SteamAccountSwitcherSettingsViewModel(this);
            Properties = new GenericPluginProperties
            {
                HasSettings = true
            };

            InitializeServices();
        }

        private void InitializeServices()
        {
            steamManager = new SteamClientManager(
                () => Settings.SteamPathOverride,
                () => Settings.ShutdownTimeoutSeconds,
                () => Settings.LoginTimeoutSeconds);

            tagService = new GameAccountTagService(PlayniteApi, GetPluginUserDataPath());

            ownershipService = new SteamOwnershipService(
                steamManager,
                () => Settings.SecondaryAccountApiKey,
                () => Settings.SecondarySteamId64);
        }

        public string GetOwnershipStatusMessage()
        {
            return ownershipService?.LastStatusMessage ?? "Ownership cache not loaded.";
        }

        public void OnSettingsSaved(bool refreshOwnership = true)
        {
            InitializeServices();
            if (refreshOwnership)
            {
                _ = RefreshOwnershipCacheAsync(force: true);
            }
        }

        public Task<bool> RefreshOwnershipCacheAsync(bool force = false)
        {
            if (!Settings.EnableOwnershipAutoTagging)
            {
                return Task.FromResult(false);
            }

            return ownershipService.RefreshAsync(force);
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            try
            {
                EnsureSecondaryAccountsImported();

                if (Settings.EnableOwnershipAutoTagging)
                {
                    Task.Run(async () =>
                    {
                        var ok = await ownershipService.RefreshAsync(force: true).ConfigureAwait(false);
                        if (!ok && !Settings.OwnershipHintShown)
                        {
                            ownershipHintPending = true;
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "OnApplicationStarted failed.");
            }
        }

        private void EnsureSecondaryAccountsImported()
        {
            if (!string.IsNullOrWhiteSpace(Settings.SecondarySteamId64))
            {
                return;
            }

            var cfg = SteamOwnershipService.TryReadPlayniteSteamAccountsConfig();
            if (cfg.AdditionalAccountIds.Count == 0)
            {
                return;
            }

            Settings.SecondarySteamId64 = SteamOwnershipService.JoinIdList(cfg.AdditionalAccountIds);
            SavePluginSettings(Settings);
            Logger.Info($"Auto-imported {cfg.AdditionalAccountIds.Count} secondary SteamID(s) from Playnite Steam settings.");
        }

        public override void OnLibraryUpdated(OnLibraryUpdatedEventArgs args)
        {
            try
            {
                Task.Run(async () =>
                {
                    if (!Settings.EnableOwnershipAutoTagging)
                    {
                        return;
                    }

                    var ok = await ownershipService.RefreshAsync(force: true).ConfigureAwait(false);
                    if (ok)
                    {
                        PlayniteApi.MainView.UIDispatcher.Invoke(ReevaluateOwnershipLinks);
                    }
                });
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "OnLibraryUpdated ownership re-evaluation failed.");
            }
        }

        public override void OnGameStarting(OnGameStartingEventArgs args)
        {
            try
            {
                MaybeShowOwnershipHint();

                var game = args.Game;
                if (game == null || !IsSteamGame(game))
                {
                    return;
                }

                if (IsGuarded(game.Id))
                {
                    LogVerbose($"Relaunch guard hit for {game.Name}; allowing start.");
                    return;
                }

                var accounts = steamManager.GetAccounts();
                if (accounts.Count == 0)
                {
                    if (!steamManager.IsSteamInstalled())
                    {
                        PlayniteApi.Dialogs.ShowErrorMessage(
                            "Steam was not found on this system. Install Steam or set the Steam path in Steam Account Switcher settings.",
                            "Steam Account Switcher");
                    }
                    else
                    {
                        PlayniteApi.Dialogs.ShowErrorMessage(
                            "No Steam accounts were found in loginusers.vdf.\n\nSign into each account once with \"Remember password\" enabled.",
                            "Steam Account Switcher");
                    }

                    return;
                }

                if (accounts.Count == 1)
                {
                    LogVerbose("Only one Steam account detected; skipping prompt/switch.");
                    return;
                }

                var link = tagService.GetLink(game);

                if (!link.IsLinked)
                {
                    link = TryAutoLinkOrPrompt(game, accounts);
                    if (link == null || !link.IsLinked)
                    {
                        // User cancelled or prompting disabled
                        if (link == null)
                        {
                            args.CancelStartup = true;
                        }

                        return;
                    }
                }

                // Always Ask: re-prompt every launch
                if (link.Mode == AccountLinkMode.AlwaysAsk)
                {
                    var prompted = ShowAccountSelection(game, accounts, link);
                    if (prompted == null || !prompted.Confirmed)
                    {
                        args.CancelStartup = true;
                        return;
                    }

                    tagService.SetLink(game, prompted.Mode, prompted.AccountName, AccountLinkSource.Manual);
                    link = tagService.GetLink(game);
                }

                if (link.Mode == AccountLinkMode.AnyAccount)
                {
                    return;
                }

                if (link.Mode != AccountLinkMode.SpecificAccount)
                {
                    return;
                }

                var target = tagService.ResolveSpecificAccount(link, accounts);
                if (target == null)
                {
                    var choice = PlayniteApi.Dialogs.ShowMessage(
                        $"Linked Steam account \"{link.AccountName}\" was not found on this PC.\n\n" +
                        "Sign into that account once with \"Remember password\" enabled, or clear/change the link.\n\n" +
                        "Continue launching with the currently logged-in account?",
                        "Steam Account Switcher",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (choice != MessageBoxResult.Yes)
                    {
                        args.CancelStartup = true;
                    }

                    return;
                }

                // Compare against the account Steam is actually using (ActiveUser),
                // not only AutoLoginUser — otherwise switches are skipped incorrectly.
                if (steamManager.IsAccountActive(target))
                {
                    LogVerbose($"Already on {target.AccountName}; launching {game.Name}.");
                    return;
                }

                var active = steamManager.GetActiveAccount();
                args.CancelStartup = true;
                var gameId = game.Id;
                var targetAccount = target;
                LogVerbose(
                    $"Switch required for {game.Name}: active={active?.AccountName ?? "(none)"} -> target={target.AccountName}");

                // Must return from OnGameStarting before StartGame — calling StartGame
                // while still inside this handler is ignored by Playnite.
                System.Threading.Tasks.Task.Run(() => SwitchAndRelaunchDeferred(gameId, targetAccount));
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "OnGameStarting failed; allowing launch.");
            }
        }

        public override void OnGameStopped(OnGameStoppedEventArgs args)
        {
            ClearGuard(args.Game?.Id);
        }

        public override void OnGameStartupCancelled(OnGameStartupCancelledEventArgs args)
        {
            // Keep guard if we cancelled intentionally for switching; clear otherwise after short delay handled by relaunch path.
            // If relaunch never happens, clear so next attempt works.
            var id = args.Game?.Id;
            if (id == null)
            {
                return;
            }

            Task.Delay(120000).ContinueWith(_ => ClearGuard(id.Value));
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            var steamGames = args.Games?.Where(IsSteamGame).ToList() ?? new List<Game>();
            if (steamGames.Count == 0)
            {
                yield break;
            }

            yield return new GameMenuItem
            {
                Description = "Set Steam account for launch...",
                MenuSection = "Steam Account Switcher",
                Action = a => AssignAccountManual(steamGames)
            };

            yield return new GameMenuItem
            {
                Description = "Clear account link",
                MenuSection = "Steam Account Switcher",
                Action = a =>
                {
                    foreach (var game in steamGames)
                    {
                        tagService.ClearLink(game);
                    }

                    PlayniteApi.Dialogs.ShowMessage(
                        $"Cleared Steam account link for {steamGames.Count} game(s).",
                        "Steam Account Switcher");
                }
            };
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return settingsViewModel;
        }

        public override System.Windows.Controls.UserControl GetSettingsView(bool firstRunSettings)
        {
            return new SteamAccountSwitcherSettingsView();
        }

        private AccountLink TryAutoLinkOrPrompt(Game game, IList<SteamAccount> accounts)
        {
            if (Settings.EnableOwnershipAutoTagging && ownershipService.HasCache)
            {
                var decision = ownershipService.GetDecision(game.GameId);
                if ((decision.Kind == OwnershipDecisionKind.MainOnly ||
                     decision.Kind == OwnershipDecisionKind.SecondaryOnly) &&
                    !string.IsNullOrWhiteSpace(decision.SuggestedAccountName))
                {
                    tagService.SetSpecificAccount(game, decision.SuggestedAccountName, AccountLinkSource.Auto);
                    LogVerbose($"Auto-linked {game.Name} to {decision.SuggestedAccountName} ({decision.Kind}).");
                    return tagService.GetLink(game);
                }

                // Shared / Unowned / Unknown → fall through to prompt
                LogVerbose($"Ownership for {game.Name}: {decision.Kind} — prompting.");
            }

            if (!Settings.PromptOnFirstLaunch)
            {
                return new AccountLink { Mode = AccountLinkMode.AnyAccount, Source = AccountLinkSource.Auto };
            }

            var result = ShowAccountSelection(game, accounts, null);
            if (result == null || !result.Confirmed)
            {
                return null;
            }

            tagService.SetLink(game, result.Mode, result.AccountName, AccountLinkSource.Manual);
            return tagService.GetLink(game);
        }

        private AccountSelectionResult ShowAccountSelection(Game game, IList<SteamAccount> accounts, AccountLink current)
        {
            AccountSelectionResult result = null;
            PlayniteApi.MainView.UIDispatcher.Invoke(() =>
            {
                var vm = new AccountSelectionViewModel(game.Name, accounts, current);
                var view = new AccountSelectionView { DataContext = vm };
                var window = PlayniteApi.Dialogs.CreateWindow(new WindowCreationOptions
                {
                    ShowCloseButton = true,
                    ShowMaximizeButton = false,
                    ShowMinimizeButton = false
                });

                window.Title = "Steam Account Switcher";
                window.Width = 560;
                window.Height = 520;
                window.Content = view;
                window.DataContext = vm;
                window.Owner = PlayniteApi.Dialogs.GetCurrentAppWindow();
                window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                vm.AttachWindow(window);
                window.ShowDialog();
                result = vm.Result;
            });

            return result;
        }

        private void SwitchAndRelaunchDeferred(Guid gameId, SteamAccount target)
        {
            try
            {
                SteamSwitchResult switchResult;
                try
                {
                    switchResult = steamManager
                        .SwitchAccountAsync(target, progress => LogVerbose(progress))
                        .GetAwaiter()
                        .GetResult();
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Account switch failed.");
                    ShowErrorOnUi(
                        $"Failed to switch Steam account to {target.AccountName}:\n{ex.Message}");
                    return;
                }

                if (switchResult == null || !switchResult.Success)
                {
                    ShowErrorOnUi(switchResult?.ErrorMessage ?? "Failed to switch Steam account.");
                    return;
                }

                if (switchResult.LoginTimedOut)
                {
                    Logger.Warn(switchResult.ErrorMessage ?? "Steam login wait timed out after switch.");
                }

                if (!steamManager.IsAccountActive(target))
                {
                    var active = steamManager.GetActiveAccount();
                    ShowErrorOnUi(
                        $"Steam did not finish switching to {target.AccountName}.\n" +
                        $"Currently active: {active?.AccountName ?? "(unknown)"}.\n\n" +
                        "Close Steam fully, confirm Remember password is enabled for that account, and try again.");
                    return;
                }

                // Give Steam a moment after ActiveUser is set before accepting launches.
                var settleSeconds = Math.Max(0, Settings.PostLoginSettleSeconds);
                if (settleSeconds > 0)
                {
                    LogVerbose($"Waiting {settleSeconds}s for Steam to finish signing in...");
                    System.Threading.Thread.Sleep(settleSeconds * 1000);
                }

                if (!steamManager.IsAccountActive(target))
                {
                    var active = steamManager.GetActiveAccount();
                    ShowErrorOnUi(
                        $"Steam signed out of {target.AccountName} during settle wait.\n" +
                        $"Currently active: {active?.AccountName ?? "(unknown)"}.");
                    return;
                }

                var dispatcher = PlayniteApi.MainView.UIDispatcher;
                _ = dispatcher.BeginInvoke(new Action(() =>
                {
                    AddGuard(gameId);
                    try
                    {
                        LogVerbose($"Issuing StartGame for {gameId} after switch to {target.AccountName}.");
                        PlayniteApi.StartGame(gameId);
                    }
                    catch (Exception ex)
                    {
                        ClearGuard(gameId);
                        Logger.Error(ex, "Failed to relaunch game after account switch.");
                        PlayniteApi.Dialogs.ShowErrorMessage(
                            $"Steam account was switched to {target.AccountName}, but starting the game failed:\n{ex.Message}\n\nClick Play again.",
                            "Steam Account Switcher");
                    }
                }));
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "SwitchAndRelaunchDeferred failed.");
                ShowErrorOnUi($"Account switch/relaunch failed:\n{ex.Message}");
            }
        }

        private void ShowErrorOnUi(string message)
        {
            try
            {
                _ = PlayniteApi.MainView.UIDispatcher.BeginInvoke(new Action(() =>
                {
                    PlayniteApi.Dialogs.ShowErrorMessage(message, "Steam Account Switcher");
                }));
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed showing error on UI thread: " + message);
            }
        }

        private void AssignAccountManual(List<Game> games)
        {
            var accounts = steamManager.GetAccounts();
            if (accounts.Count == 0)
            {
                PlayniteApi.Dialogs.ShowErrorMessage(
                    "No Steam accounts found. Sign into each account once with \"Remember password\" enabled.",
                    "Steam Account Switcher");
                return;
            }

            var first = games[0];
            var current = games.Count == 1 ? tagService.GetLink(first) : null;
            var result = ShowAccountSelection(first, accounts, current);
            if (result == null || !result.Confirmed)
            {
                return;
            }

            foreach (var game in games)
            {
                tagService.SetLink(game, result.Mode, result.AccountName, AccountLinkSource.Manual);
            }

            PlayniteApi.Dialogs.ShowMessage(
                $"Updated Steam account link for {games.Count} game(s).",
                "Steam Account Switcher");
        }

        private void ReevaluateOwnershipLinks()
        {
            try
            {
                if (!Settings.EnableOwnershipAutoTagging || !ownershipService.HasCache)
                {
                    return;
                }

                var cleared = 0;
                var autoLinked = 0;

                foreach (var game in PlayniteApi.Database.Games.Where(IsSteamGame))
                {
                    var link = tagService.GetLink(game);
                    var decision = ownershipService.GetDecision(game.GameId);

                    if (link.IsLinked && link.Source == AccountLinkSource.Auto)
                    {
                        var stillValid =
                            (decision.Kind == OwnershipDecisionKind.MainOnly ||
                             decision.Kind == OwnershipDecisionKind.SecondaryOnly) &&
                            string.Equals(link.AccountName, decision.SuggestedAccountName, StringComparison.OrdinalIgnoreCase);

                        if (!stillValid)
                        {
                            // Became shared, unowned, unknown, or owner changed — re-prompt next launch
                            tagService.ClearLink(game);
                            cleared++;
                            link = tagService.GetLink(game);
                        }
                    }

                    if (!link.IsLinked &&
                        (decision.Kind == OwnershipDecisionKind.MainOnly ||
                         decision.Kind == OwnershipDecisionKind.SecondaryOnly) &&
                        !string.IsNullOrWhiteSpace(decision.SuggestedAccountName))
                    {
                        tagService.SetSpecificAccount(game, decision.SuggestedAccountName, AccountLinkSource.Auto);
                        autoLinked++;
                    }
                }

                LogVerbose($"Ownership re-eval: cleared {cleared} auto-links, auto-linked {autoLinked} games.");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "ReevaluateOwnershipLinks failed.");
            }
        }

        private void MaybeShowOwnershipHint()
        {
            if (!ownershipHintPending || Settings.OwnershipHintShown)
            {
                return;
            }

            ownershipHintPending = false;
            Settings.OwnershipHintShown = true;
            SavePluginSettings(Settings);

            PlayniteApi.Dialogs.ShowMessage(
                "Ownership auto-tagging needs API key(s) for main and secondary Steam accounts.\n\n" +
                "1. Import from Playnite Steam settings (loads SteamID64s)\n" +
                "2. Paste keys as SteamID64=APIKEY (one line per account, including main)\n" +
                "3. Refresh ownership cache\n\n" +
                "Secondary-only games are linked to the secondary account; main-only to main; " +
                "shared / family-shared games will prompt.",
                "Steam Account Switcher");
        }

        private static bool IsSteamGame(Game game)
        {
            return game != null && game.PluginId == SteamLibraryId;
        }

        private bool IsGuarded(Guid gameId)
        {
            lock (guardSync)
            {
                return relaunchGuard.Contains(gameId);
            }
        }

        private void AddGuard(Guid gameId)
        {
            lock (guardSync)
            {
                relaunchGuard.Add(gameId);
            }
        }

        private void ClearGuard(Guid? gameId)
        {
            if (gameId == null)
            {
                return;
            }

            lock (guardSync)
            {
                relaunchGuard.Remove(gameId.Value);
            }
        }

        private void LogVerbose(string message)
        {
            if (Settings.VerboseLogging)
            {
                Logger.Info(message);
            }
            else
            {
                Logger.Debug(message);
            }
        }
    }
}
