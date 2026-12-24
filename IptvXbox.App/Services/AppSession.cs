using IptvXbox.App.Models;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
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
        private string _statusMessage = "Ready. Load a local file or refresh from the API.";
        private bool _isCatalogLoaded;
        private bool _initialLoadAttempted;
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

        public Task LoadInitialLocalDataAsync()
        {
            if (_initialLoadAttempted || IsCatalogLoaded || IsLoading)
            {
                return Task.CompletedTask;
            }

            _initialLoadAttempted = true;
            return LoadCatalogAsync(Connection, fromFile: true, initial: true);
        }

        public void CancelLoad()
        {
            if (IsLoading)
            {
                StatusMessage = "Canceling…";
                _loadCancellation.Cancel();
            }
        }

        public async Task LoadCatalogAsync(ConnectionSettings connection, bool fromFile, bool initial = false)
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
                CatalogResponse response;
                if (fromFile)
                {
                    var file = await Package.Current.InstalledLocation.TryGetItemAsync("channels.json") as StorageFile;
                    if (file == null)
                    {
                        if (!initial)
                        {
                            StatusMessage = "This installation does not include channels.json. Use Refresh API instead.";
                        }
                        return;
                    }

                    StatusMessage = "Loading channels.json…";
                    string json = await FileIO.ReadTextAsync(file);
                    response = await Task.Run(() => JsonConvert.DeserializeObject<CatalogResponse>(json), token);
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

                // A failed refresh must leave the previous catalog and its playback credentials together.
                if (!initial)
                {
                    SaveConnection(connection);
                }
                _seriesCache.Clear();
                Catalog = response;
                _allItems = items;
                IsCatalogLoaded = items.Count > 0;
                OnPropertyChanged(nameof(AllItems));
                StatusMessage = $"Loaded {items.Count:N0} items from {(fromFile ? "channels.json" : "the API")}.";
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
                    ? "Unable to load channels.json. Check that the file contains a valid catalog."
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
