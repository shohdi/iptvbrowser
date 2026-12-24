using IptvXbox.App.Models;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Foundation.Collections;
using Windows.Storage;

namespace IptvXbox.App.Services
{
    public sealed class AppSession : INotifyPropertyChanged
    {
        private const string ServerSettingKey = "iptv.server";
        private const string UsernameSettingKey = "iptv.username";
        private const string PasswordSettingKey = "iptv.password";

        private readonly ApplicationDataContainer _localSettings = ApplicationData.Current.LocalSettings;
        private readonly IptvProviderClient _providerClient = new IptvProviderClient();
        private readonly Dictionary<string, SeriesInfoResponse> _seriesCache = new Dictionary<string, SeriesInfoResponse>();
        private ConnectionSettings _connection = new ConnectionSettings();
        private CatalogResponse _catalog = new CatalogResponse();
        private List<CatalogItem> _allItems = new List<CatalogItem>();
        private string _statusMessage = "Choose Refresh API to sign in and save your catalog.";
        private bool _isCatalogLoaded;
        private Task _initialLoad;
        private CancellationTokenSource _loadCancellation;

        public static AppSession Current { get; } = new AppSession();

        public event PropertyChangedEventHandler PropertyChanged;

        public ConnectionSettings Connection
        {
            get => _connection;
            private set
            {
                _connection = value;
                _seriesCache.Clear();
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasCredentials));
            }
        }

        public CatalogResponse Catalog
        {
            get => _catalog;
            private set
            {
                _catalog = value ?? new CatalogResponse();
                OnPropertyChanged();
            }
        }

        public IReadOnlyList<CatalogItem> AllItems => _allItems;

        public string StatusMessage
        {
            get => _statusMessage;
            private set
            {
                _statusMessage = value;
                OnPropertyChanged();
            }
        }

        public bool IsCatalogLoaded
        {
            get => _isCatalogLoaded;
            private set
            {
                _isCatalogLoaded = value;
                OnPropertyChanged();
            }
        }

        public bool HasCredentials => Connection.IsComplete;

        public bool IsLoading => _loadCancellation != null;

        private AppSession()
        {
            LoadSavedConnectionSettings();
        }

        public void LoadSavedConnectionSettings()
        {
            IPropertySet values = _localSettings.Values;
            Connection = new ConnectionSettings
            {
                Server = values.ContainsKey(ServerSettingKey) ? values[ServerSettingKey] as string ?? string.Empty : string.Empty,
                Username = values.ContainsKey(UsernameSettingKey) ? values[UsernameSettingKey] as string ?? string.Empty : string.Empty,
                Password = values.ContainsKey(PasswordSettingKey) ? values[PasswordSettingKey] as string ?? string.Empty : string.Empty
            };
        }

        private void SaveConnection(ConnectionSettings connection)
        {
            _localSettings.Values[ServerSettingKey] = connection.Server;
            _localSettings.Values[UsernameSettingKey] = connection.Username;
            _localSettings.Values[PasswordSettingKey] = connection.Password;
            Connection = connection;
        }

        private static string GetCatalogFolder(ConnectionSettings connection)
        {
            string profile = WatchHistory.GetProfileKey(connection);
            return profile == null ? null : Path.Combine(ApplicationData.Current.LocalFolder.Path, "Catalogs", profile);
        }

        public Task LoadInitialLocalDataAsync()
        {
            if (_initialLoad == null)
            {
                _initialLoad = IsCatalogLoaded || IsLoading
                    ? Task.CompletedTask
                    : LoadCatalogAsync(Connection, fromFile: true);
            }

            return _initialLoad;
        }

        public void CancelLoad()
        {
            if (IsLoading)
            {
                StatusMessage = "Canceling…";
                _loadCancellation.Cancel();
            }
        }

        public async Task LoadCatalogAsync(ConnectionSettings connection, bool fromFile)
        {
            if (IsLoading)
            {
                return;
            }

            if (!fromFile && !connection.IsComplete)
            {
                StatusMessage = "Enter server, username, and password first.";
                return;
            }

            _loadCancellation = new CancellationTokenSource();
            CancellationToken token = _loadCancellation.Token;
            OnPropertyChanged(nameof(IsLoading));
            try
            {
                string folder = GetCatalogFolder(connection);
                CatalogResponse response;
                if (fromFile)
                {
                    StatusMessage = "Loading saved channels.json…";
                    string installedFolder = Package.Current.InstalledLocation.Path;
                    response = await Task.Run(() =>
                    {
                        var saved = folder == null ? null : CatalogCache.Load(folder, token);
                        return saved ?? CatalogCache.Load(installedFolder, token);
                    }, token);
                    if (response == null)
                    {
                        StatusMessage = "No saved catalog yet. Choose Refresh API to download one.";
                        return;
                    }
                }
                else
                {
                    response = await _providerClient.FetchCatalogAsync(
                        connection.Server, connection.Username, connection.Password, token,
                        message => StatusMessage = message);
                }

                StatusMessage = "Preparing the catalog for Browse and Search…";
                var items = await Task.Run(() => CatalogBuilder.Build(response, token), token);
                token.ThrowIfCancellationRequested();

                string summary = $"Loaded {items.Count:N0} items from channels.json on this device.";
                if (!fromFile)
                {
                    StatusMessage = "Saving channels.json for next time…";
                    try
                    {
                        await Task.Run(() => CatalogCache.Save(folder, response, token), token);
                        summary = $"Loaded {items.Count:N0} items and saved channels.json on this device.";
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Newtonsoft.Json.JsonException)
                    {
                        token.ThrowIfCancellationRequested();
                        summary = $"Loaded {items.Count:N0} items, but could not save channels.json. Check available storage and refresh again.";
                    }

                    // Only a completed API refresh can change the active playback credentials.
                    SaveConnection(connection);
                }
                _seriesCache.Clear();
                Catalog = response;
                _allItems = items;
                IsCatalogLoaded = items.Count > 0;
                OnPropertyChanged(nameof(AllItems));
                StatusMessage = summary;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                StatusMessage = "Loading canceled. You can try again.";
            }
            catch (Exception ex) when (ex is ProviderException || ex is TimeoutException)
            {
                StatusMessage = ex.Message;
            }
            catch (Exception)
            {
                StatusMessage = fromFile
                    ? "Unable to load channels.json. Choose Refresh API to download a new catalog."
                    : "Could not load the IPTV catalog. Check your server settings and try again.";
            }
            finally
            {
                _loadCancellation.Dispose();
                _loadCancellation = null;
                OnPropertyChanged(nameof(IsLoading));
            }
        }

        public IReadOnlyList<AlphaGroup> FilterItems(string query, string selectedType, string sortMode)
        {
            IEnumerable<CatalogItem> queryable = _allItems;

            if (!string.Equals(selectedType, "All", StringComparison.OrdinalIgnoreCase))
            {
                queryable = queryable.Where(item => string.Equals(item.StreamKind, selectedType, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(query))
            {
                string normalizedQuery = CatalogBuilder.Normalize(query);
                queryable = queryable.Where(item =>
                    item.NormalizedName.Contains(normalizedQuery) ||
                    item.NormalizedCategory.Contains(normalizedQuery));
            }

            queryable = sortMode == "NameDesc"
                ? queryable.OrderByDescending(item => item.SortName).ThenBy(item => item.CategoryName)
                : queryable.OrderBy(item => item.SortName).ThenBy(item => item.CategoryName);

            return AlphaGroup.Create(queryable);
        }

        public BrowseNode BuildBrowseRoot()
        {
            return CatalogBuilder.BuildBrowseTree(_allItems);
        }

        public string BuildStreamUrl(CatalogItem item)
        {
            return _providerClient.BuildStreamUrl(Connection.Server, Connection.Username, Connection.Password, item);
        }

        public string BuildSeriesEpisodeUrl(SeriesEpisode episode)
        {
            return _providerClient.BuildSeriesEpisodeUrl(Connection.Server, Connection.Username, Connection.Password, episode);
        }

        public WatchHistoryEntry CreateWatchEntry(CatalogItem item, SeriesEpisode episode = null, int? seasonNumber = null)
        {
            if (episode != null)
            {
                string episodeLabel = seasonNumber.HasValue
                    ? $"Season {seasonNumber.Value} · Episode {episode.EpisodeNumber}"
                    : $"Episode {episode.EpisodeNumber}";

                return new WatchHistoryEntry
                {
                    ProfileKey = WatchHistory.GetProfileKey(Connection),
                    Title = string.IsNullOrWhiteSpace(episode.Title) ? item.Name : $"{item.Name} · {episode.Title}",
                    Subtitle = episodeLabel,
                    ImageUrl = item.ImageUrl,
                    StreamKind = "Episode",
                    StreamId = episode.Id ?? string.Empty,
                    SeriesId = item.SeriesId,
                    ContainerExtension = episode.ContainerExtension
                };
            }

            return new WatchHistoryEntry
            {
                ProfileKey = WatchHistory.GetProfileKey(Connection),
                Title = item.Name,
                Subtitle = item.Subtitle,
                ImageUrl = item.ImageUrl,
                StreamKind = item.StreamKind,
                StreamId = item.StreamId.ToString(CultureInfo.InvariantCulture),
                ContainerExtension = item.ContainerExtension
            };
        }

        public IReadOnlyList<WatchHistoryEntry> GetWatchHistory()
        {
            return WatchHistory.Current.GetRecent(WatchHistory.GetProfileKey(Connection));
        }

        public string BuildWatchUrl(WatchHistoryEntry entry)
        {
            if (entry.ProfileKey != WatchHistory.GetProfileKey(Connection))
            {
                throw new InvalidOperationException("This entry belongs to a different IPTV connection.");
            }

            if (entry.StreamKind == "Episode")
            {
                return BuildSeriesEpisodeUrl(new SeriesEpisode
                {
                    Id = entry.StreamId,
                    ContainerExtension = entry.ContainerExtension
                });
            }

            return BuildStreamUrl(new CatalogItem
            {
                StreamKind = entry.StreamKind,
                StreamId = long.Parse(entry.StreamId, CultureInfo.InvariantCulture),
                ContainerExtension = entry.ContainerExtension
            });
        }

        public async Task<SeriesInfoResponse> GetSeriesInfoAsync(CatalogItem item, CancellationToken cancellationToken)
        {
            string cacheKey = item.SeriesId.ToString();
            if (!_seriesCache.TryGetValue(cacheKey, out SeriesInfoResponse response))
            {
                ConnectionSettings connection = Connection;
                response = await _providerClient.FetchSeriesInfoAsync(
                    connection.Server,
                    connection.Username,
                    connection.Password,
                    item.SeriesId,
                    cancellationToken);
                if (ReferenceEquals(Connection, connection))
                {
                    _seriesCache[cacheKey] = response;
                }
            }

            return response;
        }

        private void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
