using System;

namespace SteamAccountSwitcher.Steam
{
    public sealed class SteamAccount
    {
        public string SteamId64 { get; set; }
        public string AccountName { get; set; }
        public string PersonaName { get; set; }
        public bool MostRecent { get; set; }
        public long Timestamp { get; set; }
        public bool RememberPassword { get; set; }

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(PersonaName) &&
                    !string.Equals(PersonaName, AccountName, StringComparison.OrdinalIgnoreCase))
                {
                    return $"{PersonaName} ({AccountName})";
                }

                return !string.IsNullOrWhiteSpace(PersonaName) ? PersonaName : AccountName;
            }
        }

        public override string ToString() => DisplayName;
    }
}
