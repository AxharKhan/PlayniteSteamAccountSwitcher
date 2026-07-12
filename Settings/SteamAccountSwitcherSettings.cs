using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Playnite.SDK;
using Playnite.SDK.Plugins;

namespace SteamAccountSwitcher.Settings
{
    public sealed class SteamAccountSwitcherSettings : ObservableObject
    {
        private string steamPathOverride = string.Empty;
        private int shutdownTimeoutSeconds = 30;
        private int loginTimeoutSeconds = 60;
        private bool promptOnFirstLaunch = true;
        private bool enableOwnershipAutoTagging = true;
        private string secondaryAccountApiKey = string.Empty;
        private string secondarySteamId64 = string.Empty;
        private bool verboseLogging;
        private bool ownershipHintShown;
        private int postLoginSettleSeconds = 8;

        public string SteamPathOverride
        {
            get => steamPathOverride;
            set => SetValue(ref steamPathOverride, value);
        }

        public int ShutdownTimeoutSeconds
        {
            get => shutdownTimeoutSeconds;
            set => SetValue(ref shutdownTimeoutSeconds, Math.Max(5, value));
        }

        public int LoginTimeoutSeconds
        {
            get => loginTimeoutSeconds;
            set => SetValue(ref loginTimeoutSeconds, Math.Max(5, value));
        }

        /// <summary>
        /// Extra wait after Steam reports the target account active, before StartGame.
        /// </summary>
        public int PostLoginSettleSeconds
        {
            get => postLoginSettleSeconds;
            set => SetValue(ref postLoginSettleSeconds, Math.Max(0, value));
        }

        public bool PromptOnFirstLaunch
        {
            get => promptOnFirstLaunch;
            set => SetValue(ref promptOnFirstLaunch, value);
        }

        public bool EnableOwnershipAutoTagging
        {
            get => enableOwnershipAutoTagging;
            set => SetValue(ref enableOwnershipAutoTagging, value);
        }

        /// <summary>
        /// Optional Steam Web API key. Needed for private libraries.
        /// Public secondary libraries can be read without a key.
        /// </summary>
        public string SecondaryAccountApiKey
        {
            get => secondaryAccountApiKey;
            set => SetValue(ref secondaryAccountApiKey, value);
        }

        /// <summary>
        /// One or more secondary SteamID64 values (newline / comma separated).
        /// Auto-imported from Playnite Steam → Additional accounts when empty.
        /// </summary>
        public string SecondarySteamId64
        {
            get => secondarySteamId64;
            set => SetValue(ref secondarySteamId64, value);
        }

        public bool VerboseLogging
        {
            get => verboseLogging;
            set => SetValue(ref verboseLogging, value);
        }

        public bool OwnershipHintShown
        {
            get => ownershipHintShown;
            set => SetValue(ref ownershipHintShown, value);
        }
    }

    public sealed class SteamAccountSwitcherSettingsViewModel : ObservableObject, ISettings
    {
        private readonly SteamAccountSwitcherPlugin plugin;
        private SteamAccountSwitcherSettings editingClone;
        private volatile bool refreshInProgress;

        public SteamAccountSwitcherSettings Settings { get; set; }

        public RelayCommand BrowseSteamPathCommand { get; }
        public RelayCommand ImportPlayniteAccountsCommand { get; }
        public RelayCommand RefreshOwnershipCommand { get; }

        public string OwnershipStatusText { get; private set; } = "Ownership cache not loaded.";

        public SteamAccountSwitcherSettingsViewModel(SteamAccountSwitcherPlugin plugin)
        {
            this.plugin = plugin;
            var saved = plugin.LoadPluginSettings<SteamAccountSwitcherSettings>();
            Settings = saved ?? new SteamAccountSwitcherSettings();

            BrowseSteamPathCommand = new RelayCommand(() =>
            {
                var path = plugin.PlayniteApi.Dialogs.SelectFolder();
                if (!string.IsNullOrEmpty(path))
                {
                    Settings.SteamPathOverride = path;
                }
            });

            ImportPlayniteAccountsCommand = new RelayCommand(() =>
            {
                var cfg = Services.SteamOwnershipService.TryReadPlayniteSteamAccountsConfig();
                if (cfg.AdditionalAccountIds.Count == 0 && string.IsNullOrWhiteSpace(cfg.MainUserId))
                {
                    plugin.PlayniteApi.Dialogs.ShowMessage(
                        "No Steam accounts were found in Playnite Steam settings.\n\n" +
                        "Add accounts under Add-ons → Extension settings → Steam → Additional accounts.",
                        "Steam Account Switcher");
                    return;
                }

                if (cfg.AdditionalAccountIds.Count > 0)
                {
                    Settings.SecondarySteamId64 = Services.SteamOwnershipService.JoinIdList(cfg.AdditionalAccountIds);
                }

                var apiKey = Services.SteamOwnershipService.TryReadApiKeyFromPlayniteSteamConfig();
                if (!string.IsNullOrWhiteSpace(apiKey))
                {
                    Settings.SecondaryAccountApiKey = apiKey;
                }

                var message =
                    $"Imported {cfg.AdditionalAccountIds.Count} additional account ID(s) from Playnite Steam settings.\n" +
                    (string.IsNullOrWhiteSpace(cfg.MainUserId) ? string.Empty : $"Main UserId: {cfg.MainUserId}\n") +
                    "\nPlaynite stores API keys encrypted in keys.dat, so they cannot be imported automatically.\n" +
                    "Paste each additional account's Steam Web API key below.\n" +
                    "Per-account format (one per line):\n" +
                    "7656119...=YOUR_API_KEY";

                plugin.PlayniteApi.Dialogs.ShowMessage(message, "Steam Account Switcher");
            });

            // Must stay non-blocking: settings is a modal window, so ActivateGlobalProgress /
            // GetResult() on this thread deadlocks / freezes the UI.
            RefreshOwnershipCommand = new RelayCommand(
                () => StartOwnershipRefresh(),
                () => !refreshInProgress);
        }

        private void StartOwnershipRefresh()
        {
            if (refreshInProgress)
            {
                return;
            }

            refreshInProgress = true;

            // Update UI first and return from the click handler immediately.
            // Never call SavePluginSettings / network / ShowMessage synchronously here —
            // the settings window is modal and those calls can freeze Playnite.
            OwnershipStatusText = "Refreshing ownership cache… (v1.0.5)";
            OnPropertyChanged(nameof(OwnershipStatusText));

            var dispatcher = plugin.PlayniteApi.MainView.UIDispatcher;
            var settingsSnapshot = Settings;

            System.Threading.Tasks.Task.Run(async () =>
            {
                var ok = false;
                string error = null;
                try
                {
                    plugin.SavePluginSettings(settingsSnapshot);
                    plugin.OnSettingsSaved(refreshOwnership: false);
                    ok = await plugin.RefreshOwnershipCacheAsync(force: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                var status = error != null
                    ? $"Refresh failed: {error}"
                    : plugin.GetOwnershipStatusMessage();

                // BeginInvoke avoids deadlock with the modal settings window.
                _ = dispatcher.BeginInvoke(new Action(() =>
                {
                    refreshInProgress = false;
                    OwnershipStatusText = status;
                    OnPropertyChanged(nameof(OwnershipStatusText));
                    try
                    {
                        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
                    }
                    catch
                    {
                        // ignored
                    }

                    try
                    {
                        plugin.PlayniteApi.Notifications.Add(
                            "SteamAccountSwitcher_OwnershipRefresh",
                            ok ? status : ("Ownership refresh failed: " + status),
                            ok ? NotificationType.Info : NotificationType.Error);
                    }
                    catch
                    {
                        // ignored — never block settings on dialogs
                    }
                }));
            });
        }

        public void BeginEdit()
        {
            editingClone = SerializationClone(Settings);
        }

        public void CancelEdit()
        {
            Settings = editingClone;
        }

        public void EndEdit()
        {
            plugin.SavePluginSettings(Settings);
            plugin.OnSettingsSaved();
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            if (Settings.ShutdownTimeoutSeconds < 5)
            {
                errors.Add("Shutdown timeout must be at least 5 seconds.");
            }

            if (Settings.LoginTimeoutSeconds < 5)
            {
                errors.Add("Login timeout must be at least 5 seconds.");
            }

            if (!string.IsNullOrWhiteSpace(Settings.SteamPathOverride) &&
                !System.IO.Directory.Exists(Settings.SteamPathOverride))
            {
                errors.Add("Steam path override does not exist.");
            }

            var ids = Services.SteamOwnershipService.ParseIdList(Settings.SecondarySteamId64);
            if (!string.IsNullOrWhiteSpace(Settings.SecondarySteamId64) && ids.Count == 0)
            {
                errors.Add("Secondary SteamID64 list is invalid. Use 17-digit SteamID64 values, one per line.");
            }

            return errors.Count == 0;
        }

        private static SteamAccountSwitcherSettings SerializationClone(SteamAccountSwitcherSettings source)
        {
            var json = JsonConvert.SerializeObject(source);
            return JsonConvert.DeserializeObject<SteamAccountSwitcherSettings>(json);
        }
    }
}
