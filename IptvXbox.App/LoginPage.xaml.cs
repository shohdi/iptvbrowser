using IptvXbox.App.Models;
using IptvXbox.App.Services;
using System.ComponentModel;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace IptvXbox.App
{
    public sealed partial class LoginPage : Page
    {
        private readonly AppSession _session = AppSession.Current;

        public LoginPage()
        {
            InitializeComponent();
            Loaded += LoginPage_Loaded;
            Unloaded += LoginPage_Unloaded;
        }

        private async void LoginPage_Loaded(object sender, RoutedEventArgs e)
        {
            _session.PropertyChanged += Session_PropertyChanged;
            LoadSavedValues();
            UpdateStatus();
            await _session.LoadInitialLocalDataAsync();
        }

        private void LoginPage_Unloaded(object sender, RoutedEventArgs e)
        {
            _session.PropertyChanged -= Session_PropertyChanged;
        }

        private void Session_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AppSession.Connection))
            {
                LoadSavedValues();
            }

            if (e.PropertyName == nameof(AppSession.StatusMessage) ||
                e.PropertyName == nameof(AppSession.IsLoading) ||
                e.PropertyName == nameof(AppSession.AllItems))
            {
                UpdateStatus();
            }
        }

        private void LoadSavedValues()
        {
            ServerTextBox.Text = _session.Connection.Server;
            UsernameTextBox.Text = _session.Connection.Username;
            PasswordTextBox.Password = _session.Connection.Password;
        }

        private ConnectionSettings ReadConnection()
        {
            return new ConnectionSettings
            {
                Server = ServerTextBox.Text.Trim(),
                Username = UsernameTextBox.Text.Trim(),
                Password = PasswordTextBox.Password
            };
        }

        private async void RefreshApiButton_Click(object sender, RoutedEventArgs e)
        {
            if (_session.IsLoading)
            {
                _session.CancelLoad();
                return;
            }

            await _session.LoadCatalogAsync(ReadConnection(), fromFile: false);
        }

        private async void LoadLocalFileButton_Click(object sender, RoutedEventArgs e)
        {
            await _session.LoadCatalogAsync(_session.Connection, fromFile: true);
        }

        private void UpdateStatus()
        {
            bool busy = _session.IsLoading;
            ServerTextBox.IsEnabled = UsernameTextBox.IsEnabled = PasswordTextBox.IsEnabled = !busy;
            LoadLocalFileButton.IsEnabled = !busy;
            RefreshApiButton.Content = busy ? "Cancel" : "Refresh API";
            LoadProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            LoadProgress.IsIndeterminate = busy;
            StatusTextBlock.Text = _session.StatusMessage;
            LoadedSummaryTextBlock.Text = _session.IsCatalogLoaded
                ? $"{_session.AllItems.Count:N0} items are loaded and ready for Browse and Search."
                : "No catalog loaded yet.";
        }
    }
}
