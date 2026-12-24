# IPTV Browser for Windows and Xbox

This repository now includes a native C# UWP app in `IptvXbox.App` that:

- loads IPTV content from `channels.json` or directly from the Xtream Codes style API
- searches channels, movies, and series quickly using a flattened in-memory index
- groups results alphabetically
- sorts A-Z or Z-A
- plays live TV, movies, and series episodes inside the app with `MediaPlayerElement`
- targets `Windows.Universal`, which is the practical route for Windows desktop plus Xbox support

## Project notes

- [Build or install the signed x64 package](IptvXbox.App/install.md).
- Open `IptvXbox.sln` in Visual Studio 2022.
- Set `IptvXbox.App` as the startup project.
- For desktop testing, run on `Local Machine`.
- For Xbox, switch the target device to `Remote Machine` and deploy to your Xbox in Developer Mode.

## Login and troubleshooting

Enter the Xtream server address including the scheme and port, then choose **Refresh API**. The app checks the account before downloading each catalog section. Each request gets 90 seconds in total, including retries after connection failures. The app reports rejected credentials immediately. **Cancel** stops the refresh. If the refresh fails, the last successfully loaded catalog and its connection stay available.

After a successful refresh, the app saves `channels.json` under `LocalState\Catalogs\<profile>` in its Windows app data. Each server and username has a separate catalog. On startup the app opens the last account's saved catalog automatically. **Load channels.json** reopens the local copy. Only **Refresh API** downloads a new catalog. Browse and Search work from the saved lists. Playback, artwork and episode details may still need a network connection.

To run the offline provider tests with the .NET 9 SDK, use `dotnet run --project tests/ProviderTests.csproj` from the repository root. The tests use a simulated provider and require no IPTV account.
