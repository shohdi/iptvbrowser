using IptvXbox.App.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace IptvXbox.App.Services
{
    // Only display messages we constructed ourselves. Provider bodies and URLs can contain credentials.
    internal sealed class ProviderException : InvalidOperationException
    {
        public ProviderException(string message) : base(message) { }
    }

    public sealed class IptvProviderClient
    {
        private static readonly Lazy<HttpClient> SharedClient = new Lazy<HttpClient>(CreateClient);
        private readonly HttpClient _client;

        public IptvProviderClient() : this(SharedClient.Value) { }

        internal IptvProviderClient(HttpClient client)
        {
            _client = client;
        }

        private static HttpClient CreateClient()
        {
            // UWP's default HTTP filter can abandon a slow TCP connection after only a few seconds.
            var timeout = TimeSpan.FromSeconds(90);
            var handler = new WinHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                SendTimeout = timeout,
                ReceiveHeadersTimeout = timeout,
                ReceiveDataTimeout = timeout
            };
            var client = new HttpClient(handler) { Timeout = timeout };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json,text/html,*/*");
            return client;
        }

        public async Task<CatalogResponse> FetchCatalogAsync(
            string server, string username, string password, CancellationToken cancellationToken,
            Action<string> reportStatus = null)
        {
            string api = BuildApiUrl(server, username, password);
            reportStatus?.Invoke("Checking account…");
            JObject account = await GetJsonAsync<JObject>(api, "Login", cancellationToken, reportStatus);
            ValidateAccount(account);

            // Reuse the connection and release each response before downloading the next large section.
            async Task<List<T>> LoadAsync<T>(string action, string section)
            {
                reportStatus?.Invoke($"Signed in. Loading {section}…");
                return await GetJsonAsync<List<T>>($"{api}&action={action}", $"Loading {section}", cancellationToken, reportStatus);
            }

            var catalog = new CatalogResponse
            {
                LiveCategories = await LoadAsync<CategoryItem>("get_live_categories", "live TV categories"),
                Live = await LoadAsync<LiveStreamItem>("get_live_streams", "live channels"),
                VodCategories = await LoadAsync<CategoryItem>("get_vod_categories", "movie categories"),
                Movies = await LoadAsync<MovieItem>("get_vod_streams", "movies"),
                SeriesCategories = await LoadAsync<CategoryItem>("get_series_categories", "series categories"),
                Series = await LoadAsync<SeriesItem>("get_series", "series")
            };

            if (catalog.Live.Count == 0 && catalog.Movies.Count == 0 && catalog.Series.Count == 0)
            {
                throw new ProviderException("Signed in, but the server returned no channels, movies, or series.");
            }

            return catalog;
        }

        private static void ValidateAccount(JObject account)
        {
            var info = account["user_info"] as JObject;
            string status = info?["status"]?.ToString().Trim().ToLowerInvariant();
            string auth = info?["auth"]?.ToString();
            if (status == "expired" || status == "disabled" || status == "banned")
            {
                throw new ProviderException($"Login failed. This account is {status}. Contact your IPTV provider.");
            }

            if (auth == "0" || string.Equals(auth, "false", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderException("Login failed. Check your username and password.");
            }

            if (auth != "1" && !string.Equals(auth, "true", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderException("The server did not return a valid login response. Check the Xtream server address.");
            }

            if (!string.IsNullOrEmpty(status) && status != "active")
            {
                throw new ProviderException("Login failed. The account is not active. Contact your IPTV provider.");
            }
        }

        public Task<SeriesInfoResponse> FetchSeriesInfoAsync(string server, string username, string password, long seriesId, CancellationToken cancellationToken)
        {
            string url = $"{BuildApiUrl(server, username, password)}&action=get_series_info&series_id={seriesId}";
            return GetJsonAsync<SeriesInfoResponse>(url, "Loading episodes", cancellationToken);
        }

        public string BuildStreamUrl(string server, string username, string password, CatalogItem item)
        {
            string baseUrl = NormalizeServer(server);

            if (item.StreamKind == "Live")
            {
                return $"{baseUrl}/live/{username}/{password}/{item.StreamId}.ts";
            }

            if (item.StreamKind == "Movie")
            {
                return $"{baseUrl}/movie/{username}/{password}/{item.StreamId}.{item.ContainerExtension}";
            }

            return $"{baseUrl}/series/{username}/{password}/{item.StreamId}.{item.ContainerExtension}";
        }

        public string BuildSeriesEpisodeUrl(string server, string username, string password, SeriesEpisode episode)
        {
            string baseUrl = NormalizeServer(server);
            string extension = string.IsNullOrWhiteSpace(episode.ContainerExtension) ? "mp4" : episode.ContainerExtension;
            return $"{baseUrl}/series/{username}/{password}/{episode.Id}.{extension}";
        }

        private async Task<T> GetJsonAsync<T>(string url, string operation, CancellationToken token,
            Action<string> reportStatus = null) where T : class
        {
            using (var data = new MemoryStream())
            {
                await DownloadAsync(url, operation, data, token, reportStatus).ConfigureAwait(false);
                return await Task.Run(() =>
                {
                    data.Position = 0;
                    try
                    {
                        using (var reader = new JsonTextReader(new StreamReader(data)))
                        {
                            var serializer = new JsonSerializer { CheckAdditionalContent = true };
                            T result = serializer.Deserialize<T>(reader);
                            token.ThrowIfCancellationRequested();
                            return result ?? throw new JsonException();
                        }
                    }
                    catch (JsonException)
                    {
                        throw new ProviderException($"{operation} failed. The server returned invalid data. Check the Xtream server address.");
                    }
                }, token).ConfigureAwait(false);
            }
        }

        private async Task DownloadAsync(string url, string operation, Stream destination, CancellationToken token,
            Action<string> reportStatus)
        {
            // One deadline covers connection attempts, backoff and all response bytes.
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(_client.Timeout);
                int retrySeconds = 1;
                try
                {
                    while (true)
                    {
                        deadline.Token.ThrowIfCancellationRequested();
                        try
                        {
                            // Never append a retry to a partially downloaded JSON document.
                            destination.SetLength(0);
                            await DownloadOnceAsync(url, operation, destination, deadline.Token);
                            return;
                        }
                        catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is OperationCanceledException)
                        {
                            deadline.Token.ThrowIfCancellationRequested();
                            reportStatus?.Invoke($"{operation} interrupted. Retrying in {retrySeconds} s…");
                            await Task.Delay(TimeSpan.FromSeconds(retrySeconds), deadline.Token);
                            retrySeconds = Math.Min(retrySeconds * 2, 8);
                            reportStatus?.Invoke($"{operation} — reconnecting…");
                        }
                    }
                }
                catch (Exception) when (deadline.IsCancellationRequested)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException($"{operation} timed out after {_client.Timeout.TotalSeconds:0} seconds. Check the server and try again.");
                }
            }
        }

        private async Task DownloadOnceAsync(string url, string operation, Stream destination, CancellationToken token)
        {
            using (HttpResponseMessage response = await _client.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
            using (token.Register(response.Dispose))
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
                {
                    throw new ProviderException($"{operation} failed. The server denied access (HTTP {(int)response.StatusCode}). Check your credentials and account status.");
                }

                if (response.StatusCode == HttpStatusCode.RequestTimeout || response.StatusCode == HttpStatusCode.GatewayTimeout)
                {
                    throw new TimeoutException($"{operation} timed out on the server (HTTP {(int)response.StatusCode}). Please try again.");
                }

                if (!response.IsSuccessStatusCode)
                {
                    throw new ProviderException($"{operation} failed. The server returned HTTP {(int)response.StatusCode}.");
                }

                using (Stream body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    await body.CopyToAsync(destination, 81920, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
            }
        }

        private static string BuildApiUrl(string server, string username, string password)
        {
            string baseUrl = NormalizeServer(server);
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new ProviderException("Enter a server address such as http://server:8080 or https://server.");
            }

            return $"{baseUrl}/player_api.php?username={Uri.EscapeDataString(username)}&password={Uri.EscapeDataString(password)}";
        }

        internal static string NormalizeServer(string server)
        {
            return (server ?? string.Empty).Trim().TrimEnd('/');
        }
    }
}
