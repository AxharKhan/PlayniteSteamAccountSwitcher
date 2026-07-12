using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Playnite.SDK;

namespace SteamAccountSwitcher.Steam
{
    public sealed class SteamSwitchResult
    {
        public bool Success { get; set; }
        public string ErrorMessage { get; set; }
        public bool LoginTimedOut { get; set; }

        public static SteamSwitchResult Ok() => new SteamSwitchResult { Success = true };

        public static SteamSwitchResult Fail(string message) =>
            new SteamSwitchResult { Success = false, ErrorMessage = message };
    }

    public sealed class SteamClientManager
    {
        private static readonly ILogger Logger = LogManager.GetLogger();
        private readonly Func<string> steamPathOverride;
        private readonly Func<int> shutdownTimeoutSeconds;
        private readonly Func<int> loginTimeoutSeconds;

        public SteamClientManager(
            Func<string> steamPathOverride = null,
            Func<int> shutdownTimeoutSeconds = null,
            Func<int> loginTimeoutSeconds = null)
        {
            this.steamPathOverride = steamPathOverride ?? (() => null);
            this.shutdownTimeoutSeconds = shutdownTimeoutSeconds ?? (() => 30);
            this.loginTimeoutSeconds = loginTimeoutSeconds ?? (() => 60);
        }

        public string GetSteamPath()
        {
            var overridePath = steamPathOverride();
            if (!string.IsNullOrWhiteSpace(overridePath) && Directory.Exists(overridePath))
            {
                return overridePath.TrimEnd('\\', '/');
            }

            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    var path = key?.GetValue("SteamPath") as string;
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        path = path.Replace('/', '\\');
                        if (Directory.Exists(path))
                        {
                            return path.TrimEnd('\\');
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed reading SteamPath from HKCU.");
            }

            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam")
                               ?? Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Valve\Steam"))
                {
                    var path = key?.GetValue("InstallPath") as string;
                    if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    {
                        return path.TrimEnd('\\');
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed reading InstallPath from HKLM.");
            }

            var defaultPath = @"C:\Program Files (x86)\Steam";
            return Directory.Exists(defaultPath) ? defaultPath : null;
        }

        public string GetLoginUsersPath()
        {
            var steamPath = GetSteamPath();
            if (string.IsNullOrEmpty(steamPath))
            {
                return null;
            }

            return Path.Combine(steamPath, "config", "loginusers.vdf");
        }

        public string GetSteamExePath()
        {
            var steamPath = GetSteamPath();
            if (string.IsNullOrEmpty(steamPath))
            {
                return null;
            }

            var exe = Path.Combine(steamPath, "steam.exe");
            return File.Exists(exe) ? exe : null;
        }

        public bool IsSteamInstalled()
        {
            return !string.IsNullOrEmpty(GetSteamExePath());
        }

        public bool IsSteamRunning()
        {
            try
            {
                return Process.GetProcessesByName("steam").Length > 0
                       || Process.GetProcessesByName("steamwebhelper").Length > 0;
            }
            catch
            {
                return false;
            }
        }

        public string GetCurrentAutoLoginUser()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    return key?.GetValue("AutoLoginUser") as string;
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed reading AutoLoginUser.");
                return null;
            }
        }

        /// <summary>
        /// Account Steam is actually using right now (running client), not just AutoLoginUser.
        /// </summary>
        public SteamAccount GetActiveAccount()
        {
            var accounts = GetAccounts();
            if (accounts.Count == 0)
            {
                return null;
            }

            // Prefer live ActiveUser while Steam is running
            var activeId3 = GetActiveUserSteamId3();
            if (activeId3 > 0)
            {
                var steamId64 = SteamId3ToSteamId64(activeId3);
                var byId = accounts.FirstOrDefault(a =>
                    string.Equals(a.SteamId64, steamId64, StringComparison.OrdinalIgnoreCase));
                if (byId != null)
                {
                    return byId;
                }
            }

            // Fall back to MostRecent in loginusers.vdf
            var mostRecent = accounts.FirstOrDefault(a => a.MostRecent);
            if (mostRecent != null)
            {
                return mostRecent;
            }

            // Last resort: AutoLoginUser registry
            var autoLogin = GetCurrentAutoLoginUser();
            if (!string.IsNullOrWhiteSpace(autoLogin))
            {
                var byName = accounts.FirstOrDefault(a =>
                    string.Equals(a.AccountName, autoLogin, StringComparison.OrdinalIgnoreCase));
                if (byName != null)
                {
                    return byName;
                }
            }

            return accounts.OrderByDescending(a => a.Timestamp).FirstOrDefault();
        }

        public bool IsAccountActive(SteamAccount account)
        {
            if (account == null)
            {
                return false;
            }

            var active = GetActiveAccount();
            if (active == null)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(account.SteamId64) &&
                string.Equals(active.SteamId64, account.SteamId64, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(active.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase);
        }

        public static string SteamId3ToSteamId64(int steamId3)
        {
            if (steamId3 <= 0)
            {
                return null;
            }

            return (steamId3 + 76561197960265728L).ToString();
        }

        public static int SteamId64ToSteamId3(string steamId64)
        {
            if (string.IsNullOrWhiteSpace(steamId64) || !long.TryParse(steamId64, out var id64))
            {
                return 0;
            }

            var id3 = id64 - 76561197960265728L;
            return id3 > 0 && id3 <= int.MaxValue ? (int)id3 : 0;
        }

        public IList<SteamAccount> GetAccounts()
        {
            var path = GetLoginUsersPath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return new List<SteamAccount>();
            }

            try
            {
                var root = VdfKeyValues.ParseFile(path);
                return ParseAccounts(root);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"Failed parsing loginusers.vdf at {path}");
                return new List<SteamAccount>();
            }
        }

        public SteamAccount GetMostRecentAccount()
        {
            var accounts = GetAccounts();
            return accounts.FirstOrDefault(a => a.MostRecent)
                   ?? accounts.OrderByDescending(a => a.Timestamp).FirstOrDefault();
        }

        public SteamAccount FindAccountByName(string accountName)
        {
            if (string.IsNullOrWhiteSpace(accountName))
            {
                return null;
            }

            return GetAccounts().FirstOrDefault(a =>
                string.Equals(a.AccountName, accountName, StringComparison.OrdinalIgnoreCase));
        }

        public SteamAccount FindAccountBySteamId(string steamId64)
        {
            if (string.IsNullOrWhiteSpace(steamId64))
            {
                return null;
            }

            return GetAccounts().FirstOrDefault(a =>
                string.Equals(a.SteamId64, steamId64, StringComparison.OrdinalIgnoreCase));
        }

        public async Task<SteamSwitchResult> SwitchAccountAsync(
            SteamAccount target,
            Action<string> progress = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (target == null || string.IsNullOrWhiteSpace(target.AccountName))
            {
                return SteamSwitchResult.Fail("No target Steam account specified.");
            }

            var steamExe = GetSteamExePath();
            var loginUsersPath = GetLoginUsersPath();
            if (string.IsNullOrEmpty(steamExe) || string.IsNullOrEmpty(loginUsersPath))
            {
                return SteamSwitchResult.Fail("Steam installation was not found. Set the Steam path in extension settings.");
            }

            if (!File.Exists(loginUsersPath))
            {
                return SteamSwitchResult.Fail("Steam loginusers.vdf was not found. Sign into each account once with \"Remember password\" enabled.");
            }

            try
            {
                progress?.Invoke($"Closing Steam to switch to {target.DisplayName}...");
                var shutdownOk = await ShutdownSteamAsync(steamExe, cancellationToken).ConfigureAwait(false);
                if (!shutdownOk)
                {
                    return SteamSwitchResult.Fail(
                        "Steam did not shut down in time. Close Steam manually and try again.");
                }

                cancellationToken.ThrowIfCancellationRequested();

                progress?.Invoke($"Updating Steam login for {target.DisplayName}...");
                UpdateLoginUsers(loginUsersPath, target);
                SetAutoLoginUser(target.AccountName);

                progress?.Invoke("Starting Steam...");
                StartSteam(steamExe);

                progress?.Invoke($"Waiting for {target.DisplayName} to sign in...");
                var loggedIn = await WaitForLoginAsync(target, cancellationToken).ConfigureAwait(false);
                if (!loggedIn)
                {
                    return new SteamSwitchResult
                    {
                        Success = true,
                        LoginTimedOut = true,
                        ErrorMessage = "Steam started but login was not confirmed in time. The game will still try to launch."
                    };
                }

                return SteamSwitchResult.Ok();
            }
            catch (OperationCanceledException)
            {
                return SteamSwitchResult.Fail("Account switch was cancelled.");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Steam account switch failed.");
                return SteamSwitchResult.Fail($"Failed to switch Steam account: {ex.Message}");
            }
        }

        private async Task<bool> ShutdownSteamAsync(string steamExe, CancellationToken cancellationToken)
        {
            if (!IsSteamRunning())
            {
                return true;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = steamExe,
                    Arguments = "-shutdown",
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                Process.Start(psi)?.Dispose();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed sending steam -shutdown; will wait for exit anyway.");
            }

            var timeoutMs = Math.Max(5, shutdownTimeoutSeconds()) * 1000;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsSteamRunning())
                {
                    // Brief settle so Steam finishes rewriting loginusers.vdf
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    return true;
                }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }

            return !IsSteamRunning();
        }

        private void UpdateLoginUsers(string loginUsersPath, SteamAccount target)
        {
            var backupPath = loginUsersPath + $".bak.{DateTime.UtcNow:yyyyMMddHHmmss}";
            File.Copy(loginUsersPath, backupPath, overwrite: true);
            Logger.Info($"Backed up loginusers.vdf to {backupPath}");

            var root = VdfKeyValues.ParseFile(loginUsersPath);
            if (root == null)
            {
                throw new InvalidDataException("loginusers.vdf could not be parsed.");
            }

            // loginusers.vdf structure: "users" { "<steamid>" { ... } }
            var users = FindUsersNode(root);
            if (users == null || users.Children == null || users.Children.Count == 0)
            {
                throw new InvalidDataException("loginusers.vdf contains no users.");
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var matched = false;
            foreach (var userNode in users.Children.Where(c => c.IsObject))
            {
                var accountName = userNode.GetValue("AccountName");
                var isTarget =
                    string.Equals(userNode.Key, target.SteamId64, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(accountName, target.AccountName, StringComparison.OrdinalIgnoreCase);

                if (isTarget)
                {
                    userNode.SetValue("MostRecent", "1");
                    userNode.SetValue("RememberPassword", "1");
                    userNode.SetValue("Timestamp", now);
                    matched = true;
                }
                else
                {
                    userNode.SetValue("MostRecent", "0");
                }
            }

            if (!matched)
            {
                throw new InvalidOperationException(
                    $"Account '{target.AccountName}' was not found in loginusers.vdf. Sign in once with Remember password enabled.");
            }

            VdfKeyValues.WriteFileAtomic(loginUsersPath, root);
        }

        private static VdfNode FindUsersNode(VdfNode root)
        {
            if (root == null)
            {
                return null;
            }

            if (string.Equals(root.Key, "users", StringComparison.OrdinalIgnoreCase) && root.IsObject)
            {
                return root;
            }

            var direct = root.GetChild("users");
            if (direct != null && direct.IsObject)
            {
                return direct;
            }

            // Sometimes wrapped under an anonymous root
            foreach (var child in root.Children ?? Enumerable.Empty<VdfNode>())
            {
                if (string.Equals(child.Key, "users", StringComparison.OrdinalIgnoreCase) && child.IsObject)
                {
                    return child;
                }

                var nested = child.GetChild("users");
                if (nested != null && nested.IsObject)
                {
                    return nested;
                }
            }

            return null;
        }

        private void SetAutoLoginUser(string accountName)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Valve\Steam"))
            {
                if (key == null)
                {
                    throw new InvalidOperationException("Could not open HKCU\\Software\\Valve\\Steam.");
                }

                key.SetValue("AutoLoginUser", accountName);
                key.SetValue("RememberPassword", 1, RegistryValueKind.DWord);
            }
        }

        private void StartSteam(string steamExe)
        {
            var psi = new ProcessStartInfo
            {
                FileName = steamExe,
                UseShellExecute = true
            };
            Process.Start(psi)?.Dispose();
        }

        private async Task<bool> WaitForLoginAsync(SteamAccount target, CancellationToken cancellationToken)
        {
            var timeoutMs = Math.Max(5, loginTimeoutSeconds()) * 1000;
            var expectedId3 = SteamId64ToSteamId3(target?.SteamId64);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var activeId3 = GetActiveUserSteamId3();
                if (activeId3 != 0)
                {
                    if (expectedId3 == 0 || activeId3 == expectedId3)
                    {
                        return true;
                    }
                }

                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            }

            var finalId3 = GetActiveUserSteamId3();
            return finalId3 != 0 && (expectedId3 == 0 || finalId3 == expectedId3);
        }

        private int GetActiveUserSteamId3()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess"))
                {
                    var value = key?.GetValue("ActiveUser");
                    if (value is int i)
                    {
                        return i;
                    }

                    if (value != null && int.TryParse(value.ToString(), out var parsed))
                    {
                        return parsed;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "Failed reading ActiveProcess\\ActiveUser.");
            }

            return 0;
        }

        private static List<SteamAccount> ParseAccounts(VdfNode root)
        {
            var result = new List<SteamAccount>();
            var users = FindUsersNode(root);
            if (users?.Children == null)
            {
                return result;
            }

            foreach (var userNode in users.Children.Where(c => c.IsObject))
            {
                var accountName = userNode.GetValue("AccountName");
                if (string.IsNullOrWhiteSpace(accountName))
                {
                    continue;
                }

                result.Add(new SteamAccount
                {
                    SteamId64 = userNode.Key,
                    AccountName = accountName,
                    PersonaName = userNode.GetValue("PersonaName") ?? accountName,
                    MostRecent = VdfKeyValues.TryParseBool(userNode.GetValue("MostRecent")),
                    Timestamp = VdfKeyValues.TryParseLong(userNode.GetValue("Timestamp")),
                    RememberPassword = VdfKeyValues.TryParseBool(userNode.GetValue("RememberPassword"))
                });
            }

            return result
                .OrderByDescending(a => a.MostRecent)
                .ThenByDescending(a => a.Timestamp)
                .ToList();
        }
    }
}
