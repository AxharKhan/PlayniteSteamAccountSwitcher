using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using SteamAccountSwitcher.Services;
using SteamAccountSwitcher.Steam;

namespace SteamAccountSwitcher.Ui
{
    public sealed class AccountChoice : INotifyPropertyChanged
    {
        private bool isSelected;

        public AccountLinkMode Mode { get; set; }
        public string AccountName { get; set; }
        public string Title { get; set; }
        public string Subtitle { get; set; }

        public bool IsSelected
        {
            get => isSelected;
            set
            {
                if (isSelected == value)
                {
                    return;
                }

                isSelected = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public sealed class AccountSelectionResult
    {
        public bool Confirmed { get; set; }
        public AccountLinkMode Mode { get; set; }
        public string AccountName { get; set; }
    }

    public sealed class RelayCommand : ICommand
    {
        private readonly Action<object> execute;
        private readonly Predicate<object> canExecute;

        public RelayCommand(Action execute) : this(_ => execute(), null) { }

        public RelayCommand(Action<object> execute, Predicate<object> canExecute = null)
        {
            this.execute = execute ?? throw new ArgumentNullException(nameof(execute));
            this.canExecute = canExecute;
        }

        public bool CanExecute(object parameter) => canExecute == null || canExecute(parameter);

        public void Execute(object parameter) => execute(parameter);

        public event EventHandler CanExecuteChanged
        {
            add => CommandManager.RequerySuggested += value;
            remove => CommandManager.RequerySuggested -= value;
        }
    }

    public sealed class AccountSelectionViewModel : INotifyPropertyChanged
    {
        private AccountChoice selectedChoice;
        private Window window;

        public string GameName { get; }
        public string PromptText { get; }
        public ObservableCollection<AccountChoice> Choices { get; } = new ObservableCollection<AccountChoice>();
        public AccountSelectionResult Result { get; } = new AccountSelectionResult();

        public AccountChoice SelectedChoice
        {
            get => selectedChoice;
            set
            {
                selectedChoice = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedSummary));
            }
        }

        public string SelectedSummary =>
            SelectedChoice == null ? "Nothing selected" : $"Selected: {SelectedChoice.Title}";

        public ICommand SelectCommand { get; }
        public ICommand ConfirmCommand { get; }
        public ICommand CancelCommand { get; }

        public AccountSelectionViewModel(string gameName, System.Collections.Generic.IList<SteamAccount> accounts, AccountLink current = null)
        {
            GameName = gameName ?? "this game";
            PromptText = $"Which Steam account should launch \"{GameName}\"?";

            foreach (var account in accounts)
            {
                var title = !string.IsNullOrWhiteSpace(account.PersonaName) &&
                            !string.Equals(account.PersonaName, account.AccountName, StringComparison.OrdinalIgnoreCase)
                    ? $"{account.PersonaName} ({account.AccountName})"
                    : account.AccountName;

                Choices.Add(new AccountChoice
                {
                    Mode = AccountLinkMode.SpecificAccount,
                    AccountName = account.AccountName,
                    Title = title,
                    Subtitle = $"Steam username: {account.AccountName}",
                    IsSelected = current?.Mode == AccountLinkMode.SpecificAccount &&
                                 (string.Equals(current.AccountName, account.AccountName, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(current.AccountName, account.SteamId64, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(current.AccountName, title, StringComparison.OrdinalIgnoreCase))
                });
            }

            Choices.Add(new AccountChoice
            {
                Mode = AccountLinkMode.AlwaysAsk,
                Title = "Always ask",
                Subtitle = "Prompt every time this game is launched",
                IsSelected = current?.Mode == AccountLinkMode.AlwaysAsk
            });

            Choices.Add(new AccountChoice
            {
                Mode = AccountLinkMode.AnyAccount,
                Title = "Whichever account is currently logged in",
                Subtitle = "Do not switch accounts for this game",
                IsSelected = current?.Mode == AccountLinkMode.AnyAccount
            });

            SelectedChoice = null;
            foreach (var c in Choices)
            {
                if (c.IsSelected)
                {
                    SelectedChoice = c;
                    break;
                }
            }

            if (SelectedChoice == null && Choices.Count > 0)
            {
                Choices[0].IsSelected = true;
                SelectedChoice = Choices[0];
            }

            SelectCommand = new RelayCommand(p =>
            {
                if (!(p is AccountChoice choice))
                {
                    return;
                }

                foreach (var c in Choices)
                {
                    c.IsSelected = ReferenceEquals(c, choice);
                }

                SelectedChoice = choice;
            });

            ConfirmCommand = new RelayCommand(_ => Confirm(), _ => SelectedChoice != null);
            CancelCommand = new RelayCommand(_ => Cancel());
        }

        public void AttachWindow(Window window)
        {
            this.window = window;
        }

        private void Confirm()
        {
            if (SelectedChoice == null)
            {
                return;
            }

            Result.Confirmed = true;
            Result.Mode = SelectedChoice.Mode;
            Result.AccountName = SelectedChoice.AccountName;
            window?.Close();
        }

        private void Cancel()
        {
            Result.Confirmed = false;
            window?.Close();
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
