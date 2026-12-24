// Run from the repository root with dotnet run --project tests/ProviderTests.csproj
using IptvXbox.App.Services;
using Newtonsoft.Json;
using System.Collections.Concurrent;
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

await ExpectFailure<InvalidOperationException>("""{"user_info":{"auth":0,"message":"dummy"}}""", "username and password");
await ExpectFailure<InvalidOperationException>("""{"user_info":{"auth":"1","status":"Expired"}}""", "expired");
await ExpectFailure<InvalidOperationException>("<html>dummy</html>", "invalid data");
await ExpectFailure<TimeoutException>(null, "timed out");
await ExpectFailure<TimeoutException>(null, "timed out", stallBody: true);
using (var cancel = new CancellationTokenSource())
{
    await ExpectFailure<OperationCanceledException>(null, "", cancel);
}
Console.WriteLine("Provider login, catalog, error, timeout and cancellation checks passed.");

async Task ExpectFailure<T>(string body, string message, CancellationTokenSource cancel = null, bool stallBody = false) where T : Exception
{
    var handler = new FakeProvider(body, stallBody);
    using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(1) };
    var pending = new IptvProviderClient(http).FetchCatalogAsync(server, user, password, cancel?.Token ?? default);
    if (cancel != null)
    {
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancel.Cancel();
    }
    Check(await Task.WhenAny(pending, Task.Delay(5000)) == pending, "Provider did not stop promptly");
    try
    {
        await pending;
    }
    catch (T error)
    {
        Check(handler.Requests.Count == 1, "Catalog requested despite failed login");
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
    public ConcurrentQueue<Uri> Requests { get; } = new();
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests.Enqueue(request.RequestUri);
        Started.TrySetResult();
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

sealed class StalledBody : MemoryStream
{
    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken token) =>
        Task.Delay(Timeout.Infinite, token);
}
