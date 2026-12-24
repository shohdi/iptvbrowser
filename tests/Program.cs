// Run from the repository root with dotnet run --project tests/ProviderTests.csproj
using IptvXbox.App.Models;
using IptvXbox.App.Services;
using Newtonsoft.Json;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Web;

const string server = "https://provider.invalid:8080/";
const string user = "fake+name & test";
const string password = "dummy?#%=+/&";

foreach (object auth in new object[] { 1, "1" })
{
    var handler = new FakeProvider(JsonConvert.SerializeObject(new { user_info = new { auth, status = "Active" } }));
    using var http = new HttpClient(handler);
    var catalog = await new IptvProviderClient(http).FetchCatalogAsync(server, user, password, default);
    Check(!handler.Requests.First().Query.Contains("action="), "Expected account check first");
    foreach (Uri uri in handler.Requests)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        Check(uri.GetLeftPart(UriPartial.Path) == server + "player_api.php", "Server scheme, port or path changed");
        Check(query["username"] == user && query["password"] == password, "Incorrect query escaping");
    }
    Check(catalog.Live.Single().StreamId == 11 && catalog.Movies.Single().StreamId == 22 &&
          catalog.Series.Single().SeriesId == 33, "Incomplete catalog");
}

await ExpectFailure<InvalidOperationException>(new FakeProvider("""{"user_info":{"auth":0,"message":"dummy"}}"""), "username and password");
await ExpectFailure<InvalidOperationException>(new FakeProvider("""{"user_info":{"auth":"1","status":"Expired"}}"""), "expired");
await ExpectFailure<InvalidOperationException>(new FakeProvider("<html>dummy</html>"), "invalid data");
await ExpectFailure<InvalidOperationException>(new FakeProvider(null)
{
    OnRequest = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
}, "401");
await ExpectFailure<TimeoutException>(new FakeProvider(null), "timed out");
await ExpectFailure<TimeoutException>(new FakeProvider(null, stallBody: true), "timed out");
using (var cancel = new CancellationTokenSource())
{
    await ExpectFailure<OperationCanceledException>(new FakeProvider(null), "", cancel);
}
using (var cancel = new CancellationTokenSource())
{
    await ExpectFailure<OperationCanceledException>(Unreachable(), "", cancel);
}
await Task.WhenAll(RecoverFromDisconnects(), ExpectFailure<TimeoutException>(Unreachable(), "timed out", expectRetries: true));
VerifyCatalogCache();
Console.WriteLine("Provider login, catalog, cache, errors, retries, timeout and cancellation checks passed.");

static void VerifyCatalogCache()
{
    var temp = Directory.CreateTempSubdirectory("IptvCacheTests-");
    try
    {
        string folder = temp.FullName;
        string file = Path.Combine(folder, "channels.json");
        Check(CatalogCache.Load(folder, default) == null, "Missing cache should return null");
        var catalog = new CatalogResponse
        {
            LiveCategories = [new() { CategoryId = "1", CategoryName = "أخبار" }],
            Live = [new() { CategoryId = "1", StreamId = 11, Name = "News" }],
            VodCategories = [new() { CategoryId = "2", CategoryName = "Movies" }],
            Movies = [new() { CategoryId = "2", StreamId = 22, ContainerExtension = "mkv" }],
            SeriesCategories = [new() { CategoryId = "3", CategoryName = "Series" }],
            Series = [new() { CategoryId = "3", SeriesId = 33, Plot = "Episode one" }]
        };
        string expected = JsonConvert.SerializeObject(catalog);
        CatalogCache.Save(folder, catalog, default);
        Check(File.Exists(file) && JsonConvert.SerializeObject(CatalogCache.Load(folder, default)) == expected,
            "Cached categories or items changed during round trip");

        var updated = new CatalogResponse { Live = [new() { StreamId = 44, Name = "Updated" }] };
        CatalogCache.Save(folder, updated, default);
        expected = JsonConvert.SerializeObject(updated);
        Check(JsonConvert.SerializeObject(CatalogCache.Load(folder, default)) == expected, "Cache was not replaced");
        try
        {
            CatalogCache.Save(folder, catalog, new CancellationToken(canceled: true));
            throw new Exception("Expected canceled cache save");
        }
        catch (OperationCanceledException) { }
        Check(JsonConvert.SerializeObject(CatalogCache.Load(folder, default)) == expected, "Canceled save damaged cache");

        File.WriteAllText(file, "{broken");
        try
        {
            CatalogCache.Load(folder, default);
            throw new Exception("Malformed cache was accepted");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
    }
    finally
    {
        temp.Delete(recursive: true);
    }
}

static FakeProvider Unreachable() => new(null)
{
    OnRequest = _ => throw new HttpRequestException("dummy transport error")
};

async Task RecoverFromDisconnects()
{
    var handler = new FakeProvider("""{"user_info":{"auth":1}}""")
    {
        OnRequest = n => n switch
        {
            1 => throw new HttpRequestException("Connection reset"),
            2 => new HttpResponseMessage { Content = new StreamContent(new InterruptedBody()) },
            _ => null
        }
    };
    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    var catalog = await new IptvProviderClient(http).FetchCatalogAsync(server, user, password, default)
        .WaitAsync(TimeSpan.FromSeconds(10));
    Check(handler.Requests.Count == 9 && handler.Requests.Take(3).Distinct().Count() == 1 &&
          catalog.Live.Single().StreamId == 11, "Expected two retries followed by a clean login and catalog");
}

async Task ExpectFailure<T>(FakeProvider handler, string message, CancellationTokenSource cancel = null, bool expectRetries = false) where T : Exception
{
    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(expectRetries ? 2.5 : 1) };
    var elapsed = Stopwatch.StartNew();
    var pending = new IptvProviderClient(http).FetchCatalogAsync(server, user, password, cancel?.Token ?? default);
    if (cancel != null)
    {
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(100); // An immediate transport failure should now be waiting to retry.
        Check(!pending.IsCompleted, "Request finished before cancellation");
        cancel.Cancel();
    }
    Check(await Task.WhenAny(pending, Task.Delay(cancel == null ? 4000 : 700)) == pending, "Provider did not stop promptly");
    try
    {
        await pending;
    }
    catch (T error)
    {
        Check(handler.Requests.All(uri => !uri.Query.Contains("action=")), "Catalog requested despite failed login");
        if (expectRetries)
            Check(handler.Requests.Count >= 2 && elapsed.Elapsed.TotalSeconds >= 2.3, "Retry budget ended too early");
        else
            Check(handler.Requests.Count == 1, "Unexpected retry");
        Check(error.Message.Contains(message), "Unexpected error message");
        Check(!string.IsNullOrWhiteSpace(error.Message) && !error.Message.Contains("dummy") &&
              !error.Message.Contains("fake") && !error.Message.Contains("player_api.php"), "Unsafe or empty error");
        return;
    }
    throw new Exception($"Expected {typeof(T).Name}");
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

sealed class FakeProvider(string accountBody, bool stallBody = false) : HttpMessageHandler
{
    public Func<int, HttpResponseMessage> OnRequest { get; init; }
    public ConcurrentQueue<Uri> Requests { get; } = new();
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests.Enqueue(request.RequestUri);
        Started.TrySetResult();
        if (OnRequest?.Invoke(Requests.Count) is { } reply) return reply;
        if (stallBody) return new HttpResponseMessage { Content = new StreamContent(new StalledBody()) };
        if (accountBody == null) await Task.Delay(Timeout.Infinite, token);
        string body = HttpUtility.ParseQueryString(request.RequestUri.Query)["action"] switch
        {
            null => accountBody,
            "get_live_streams" => """[{"stream_id":11,"name":"Live"}]""",
            "get_vod_streams" => """[{"stream_id":22,"name":"Movie"}]""",
            "get_series" => """[{"series_id":33,"name":"Series"}]""",
            "get_live_categories" or "get_vod_categories" or "get_series_categories" => "[]",
            _ => throw new Exception("Unexpected API action")
        };
        return new HttpResponseMessage { Content = new StringContent(body) };
    }
}

sealed class InterruptedBody : MemoryStream
{
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken token)
    {
        destination.Write(Enumerable.Repeat((byte)'{', 128).ToArray());
        throw new IOException("Connection lost after a partial response");
    }
}

sealed class StalledBody : MemoryStream
{
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken token) =>
        Task.Delay(Timeout.Infinite, token);
}
