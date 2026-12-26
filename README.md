# Invokyr Twitch Tools

Read Twitch chat in a C# mod without adding another plugin. The two files in [Source](Source) use the .NET standard libraries and compile directly into your mod. There are no game, Unity or BepInEx dependencies.

The client connects anonymously over a secure WebSocket. It sends setup commands and keepalives only. It never posts to chat and needs no account token. It handles multiple channels, UTF-8 messages split across frames, reconnects, roles, Cheers, subscription notices and chat moderation.

## Use it in a mod

Compile `Source/TwitchClient.cs` and `Source/TwitchProtocol.cs` in the same assembly as your mod. The types are internal so two mods can bundle different snapshots without sharing types. Use C# 9 or later and .NET 6 or later. When passing references to Roslyn manually, include `System.Private.Uri`, `System.Net.WebSockets` and `System.Net.WebSockets.Client` alongside your usual runtime references.

This example counts messages per channel. Keep the instance alive for the duration of a session, then dispose it on disconnect or unload.

```csharp
using System;
using System.Threading;
using Invokyr.Twitch;

internal sealed class ChatCounter : IDisposable
{
    private readonly TwitchClient _client;
    private readonly int[] _counts;
    internal readonly string[] Channels;

    internal ChatCounter(string channelList)
    {
        Channels = TwitchClient.ParseChannels(channelList);
        _counts = new int[Channels.Length];
        _client = new TwitchClient(Channels, OnMessage);
        _client.Start();
    }

    private void OnMessage(string login, string message, int channelIndex,
        ChatRole roles, int bits, Guid messageId)
    {
        Interlocked.Increment(ref _counts[channelIndex]);
    }

    internal int Count(int channelIndex) => Volatile.Read(ref _counts[channelIndex]);
    public void Dispose() => _client.Dispose();
}
```

**Threading.** Callbacks run on the connection worker. Keep them short. Pass data to the main thread before touching Unity objects or game state. Treat viewer text as untrusted input. Escape markup before displaying it.

**Lifetime.** Each `TwitchClient` owns its connection. Multiple features in a mod can handle the same callback. Other mods can dispose their clients independently. Starting twice is safe. Disposal requests cancellation without blocking the main thread. Create a fresh client to restart or change channels.

## Channels and events

`TwitchClient.ParseChannels(" #One, two, one ", warn)` returns `["one", "two"]`. The optional warning callback reports invalid entries and the 100-channel limit. An empty list opens no connection. Keep the returned order to look up channel names by index.

| Argument | Behavior |
| --- | --- |
| `onMessage` | Receives the lowercase login, message text, zero-based channel index, role flags, Bits and message ID. |
| `log` | Optional connection status callback. |
| `readRoles: true` | Requests Twitch tags. Test the `Subscriber`, `Moderator` and `Vip` flags independently. The broadcaster's login matches the channel name. |
| `trackCheers: true` | Reads Bits from the message tags. Repeated Cheer IDs are counted once per client, including across reconnects. Shared Chat relays receive zero Bits. |
| `onSubscription` | Receives `(login, channelIndex)` for original subscription and resubscription announcements. Gift notices are excluded. |
| `onClear` | Receives `(channelIndex, login, messageId)`. A deletion has a message ID. A user clear has a login and an empty ID. A room clear has a null login and an empty ID. |

Cheers, subscription notices and moderation each enable tags automatically. Supply `onClear` to receive IDs on ordinary chat messages. Missing IDs use `Guid.Empty`. The client only sees events Twitch delivers during the connection. It cannot list all followers or subscribers.

## Test and update

Run `./Test.ps1` in PowerShell 7 on Windows. The script uses the compiler and .NET runtime bundled with Unity 6000.3.14f1. Use `-UnityData` to select another `Editor\Data` folder, or `-RuntimeFolder` to supply a .NET 6 runtime directory for compilation. Tests use recorded-style IRC inputs and an empty channel list. They require no network connection or game installation.

To update one or more local mod repositories, run the following from the root of this repository.

```powershell
.\Sync.ps1 -Destination 'C:\Mods\MyMod', 'C:\Mods\AnotherMod'
```

The script copies the two source files into `TwitchTools/Source/` and the reusable protocol checks into `TwitchTools/Tests/`. Include only the source folder in your plugin. Compile the tests separately and call `Invokyr.Twitch.ProtocolTests.Run()` from your test runner. The script overwrites matching files and leaves unrelated files alone.

With no arguments, `Sync.ps1` updates [Gamemaster's Toybox](https://github.com/loukaiii/invokyr-gamemasters-toybox) in a sibling folder. Commit the copied files with each mod so players can rebuild release ZIPs offline.

## Related Invokyr projects

[Gamemaster's Toybox](https://github.com/loukaiii/invokyr-gamemasters-toybox) uses this client for polls and mimics. [Toybox Utilities](https://github.com/loukaiii/invokyr-toybox-utilities) supplies its shortcut reminders and language support. [Henry's Toybox](https://github.com/loukaiii/invokyr-henrys-toybox) uses the language helper for lobby settings and runs independently of Twitch.

## License

[BSD Zero Clause](LICENSE)
