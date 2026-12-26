using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Invokyr.Twitch
{
    internal delegate void ChatMessageHandler(string login, string message, int channelIndex, ChatRole roles,
        int bits, Guid messageId);

    // Callbacks run on a worker thread. Only IRC setup and keepalives are sent.
    internal sealed class TwitchClient : IDisposable
    {
        private const int MaxChannels = 100;
        private static readonly Uri Endpoint = new Uri("wss://irc-ws.chat.twitch.tv:443");
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly string[] _channels;
        private readonly ChatMessageHandler _onMessage;
        private readonly Action<int, string, Guid> _onClear;
        private readonly Action<string, int> _onSubscription;
        private readonly Action<string> _log;
        private readonly bool _readTags;
        private readonly HashSet<Guid> _cheerIds;
        private Task _worker;
        private bool _disposed;

        internal static string[] ParseChannels(string value, Action<string> warn = null)
        {
            if (string.IsNullOrWhiteSpace(value)) return Array.Empty<string>();
            var channels = new List<string>();
            foreach (var part in value.Split(','))
            {
                var name = part.Trim().ToLowerInvariant();
                if (name.Length == 0) continue;
                if (name[0] == '#') name = name.Substring(1);
                if (!TwitchProtocol.IsLogin(name))
                {
                    warn?.Invoke("Ignored an invalid channel. Use a Twitch login like #example.");
                    continue;
                }
                if (channels.Contains(name)) continue;
                if (channels.Count == MaxChannels)
                {
                    warn?.Invoke($"Only the first {MaxChannels} distinct Twitch channels will be joined.");
                    break;
                }
                channels.Add(name);
            }
            return channels.ToArray();
        }

        internal TwitchClient(string[] channels, ChatMessageHandler onMessage, Action<string> log = null,
            bool readRoles = false, bool trackCheers = false, Action<string, int> onSubscription = null,
            Action<int, string, Guid> onClear = null)
        {
            if (channels == null) throw new ArgumentNullException(nameof(channels));
            if (channels.Length > MaxChannels) throw new ArgumentOutOfRangeException(nameof(channels));
            _channels = (string[])channels.Clone();
            for (int i = 0; i < _channels.Length; i++)
                if (!TwitchProtocol.IsLogin(_channels[i]) || Array.IndexOf(_channels, _channels[i]) != i)
                    throw new ArgumentException("Expected unique Twitch logins from ParseChannels.", nameof(channels));
            _onMessage = onMessage ?? throw new ArgumentNullException(nameof(onMessage));
            _onSubscription = onSubscription;
            _onClear = onClear;
            _log = log;
            _readTags = readRoles || trackCheers || onSubscription != null || onClear != null;
            if (trackCheers) _cheerIds = new HashSet<Guid>();
        }

        internal void Start()
        {
            lock (_stop)
                if (!_disposed && _channels.Length > 0) _worker ??= Task.Run(() => MonitorAsync(_stop.Token));
        }

        public void Dispose()
        {
            lock (_stop)
            {
                if (_disposed) return;
                _disposed = true;
                _stop.Cancel();
                if (_worker == null) _stop.Dispose();
                else _ = _worker.ContinueWith(Release, TaskScheduler.Default);
            }
        }

        private void Release(Task completed) => _stop.Dispose();

        private async Task MonitorAsync(CancellationToken stop)
        {
            int delay = 2;
            while (!stop.IsCancellationRequested)
            {
                long started = Environment.TickCount64;
                string reason;
                try { reason = await ListenAsync(stop); }
                catch (OperationCanceledException) { reason = "connection timed out"; }
                catch (Exception error) { reason = error.GetType().Name; }
                if (stop.IsCancellationRequested) return;
                if (Environment.TickCount64 - started >= 120000) delay = 2;
                _log?.Invoke($"Twitch disconnected ({reason}). Retrying in {delay}s.");
                await Task.Delay(delay * 1000 + Random.Shared.Next(1000), stop);
                delay = Math.Min(60, delay * 2);
            }
        }

        private async Task<string> ListenAsync(CancellationToken stop)
        {
            using var socket = new ClientWebSocket();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var token = timeout.Token;
            timeout.CancelAfter(20000);
            await socket.ConnectAsync(Endpoint, token);

            var nick = "justinfan" + Random.Shared.Next(10000, 100000);
            var protocol = new TwitchProtocol(_channels, nick, _onMessage, _cheerIds, _onSubscription, _onClear);
            await Send(socket, _readTags ? "CAP REQ :twitch.tv/commands twitch.tv/tags" : "CAP REQ :twitch.tv/commands", token);
            await Send(socket, "PASS SCHMOOPIIE", token); // Anonymous IRC placeholder.
            await Send(socket, "NICK " + nick, token);

            int requested = 0;
            Task joinTimer = null;
            var buffer = new byte[8192];
            while (true)
            {
                // Keep one receive pending while pacing JOINs below 20 per 10s. The same
                // loop handles PING, so two sends never overlap on the socket.
                var receive = socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                while (joinTimer != null && (joinTimer.IsCompleted || await Task.WhenAny(receive, joinTimer) == joinTimer))
                {
                    token.ThrowIfCancellationRequested();
                    if (requested == _channels.Length)
                    {
                        if (protocol.JoinedCount == 0)
                        {
                            timeout.Cancel();
                            try { await receive; }
                            catch (OperationCanceledException) { }
                            return "no channel joins confirmed";
                        }
                        _log?.Invoke($"Twitch confirmed {protocol.JoinedCount}/{requested} channels. Check channel names.");
                        joinTimer = null;
                        break;
                    }
                    await Send(socket, "JOIN #" + _channels[requested++], token);
                    joinTimer = Task.Delay(requested == _channels.Length ? 15000 : 600, token);
                }

                var result = await receive;
                if (result.MessageType != WebSocketMessageType.Text) return "socket closed";
                int offset = 0;
                while (offset < result.Count)
                {
                    token.ThrowIfCancellationRequested();
                    switch (protocol.Read(buffer, result.Count, ref offset, out var value))
                    {
                        case TwitchEvent.Welcome:
                            if (requested == 0) joinTimer = Task.CompletedTask;
                            break;
                        case TwitchEvent.Joined:
                            _log?.Invoke($"Twitch joined #{value}.");
                            if (protocol.JoinedCount == _channels.Length) joinTimer = null;
                            break;
                        case TwitchEvent.Ping:
                            await Send(socket, "PONG " + value, token);
                            break;
                        case TwitchEvent.Reconnect: return "server requested reconnect";
                        case TwitchEvent.Rejected: return "anonymous login rejected";
                    }
                }
                // Twitch sends periodic PINGs even for a silent channel.
                if (requested > 0 || joinTimer != null) timeout.CancelAfter(360000);
            }
        }

        private static Task Send(ClientWebSocket socket, string command, CancellationToken token)
        {
            var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
            return socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token);
        }
    }
}
