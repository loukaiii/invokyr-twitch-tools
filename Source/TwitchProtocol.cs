using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Invokyr.Twitch
{
    internal enum TwitchEvent { None, Welcome, Joined, Ping, Reconnect, Rejected }

    [Flags]
    internal enum ChatRole : byte { None = 0, Subscriber = 1, Moderator = 2, Vip = 4 }

    // One instance per connection. IRC lines and WebSocket frames can end at different bytes.
    internal sealed class TwitchProtocol
    {
        private const int MaxLineBytes = 8192;
        private readonly byte[] _line = new byte[MaxLineBytes];
        private readonly char[] _text = new char[MaxLineBytes];
        private readonly string[] _channels;
        private readonly bool[] _joined;
        private readonly string _nick;
        private readonly ChatMessageHandler _onMessage;
        private readonly Action<int, string, Guid> _onClear;
        private readonly HashSet<Guid> _cheerIds;
        private readonly Action<string, int> _onSubscription;
        private int _length;

        internal int JoinedCount { get; private set; }

        internal TwitchProtocol(string[] channels, string nick, ChatMessageHandler onMessage,
            HashSet<Guid> cheerIds = null, Action<string, int> onSubscription = null, Action<int, string, Guid> onClear = null)
        {
            _channels = channels;
            _joined = new bool[channels.Length];
            _nick = nick;
            _onMessage = onMessage;
            _cheerIds = cheerIds;
            _onSubscription = onSubscription;
            _onClear = onClear;
        }

        internal static bool IsLogin(ReadOnlySpan<char> name)
        {
            if (name.Length is < 1 or > 25) return false;
            foreach (var c in name)
                if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')) return false;
            return true;
        }

        internal TwitchEvent Read(byte[] bytes, int count, ref int offset, out string value)
        {
            value = null;
            while (offset < count)
            {
                var b = bytes[offset++];
                if (b != '\n')
                {
                    if (_length < _line.Length) _line[_length] = b;
                    if (_length <= _line.Length) _length++; // Drop an oversized line through its newline.
                    continue;
                }

                int size = _length;
                _length = 0;
                if (size > _line.Length) continue;
                if (size > 0 && _line[size - 1] == '\r') size--;
                if (size == 0) continue;
                int chars = Encoding.UTF8.GetChars(_line, 0, size, _text, 0);
                var line = new ReadOnlySpan<char>(_text, 0, chars);
                if (line.IndexOfAny('\r', '\0') >= 0) continue;
                return Parse(line, out value);
            }
            return TwitchEvent.None;
        }

        private TwitchEvent Parse(ReadOnlySpan<char> line, out string value)
        {
            value = null;
            var command = Take(ref line);
            ReadOnlySpan<char> tags = default;
            if (command.StartsWith("@"))
            {
                tags = command[1..];
                command = Take(ref line);
            }
            ReadOnlySpan<char> sender = default;
            if (command.StartsWith(":"))
            {
                sender = command[1..];
                int separator = sender.IndexOf('!');
                if (separator >= 0) sender = sender[..separator];
                command = Take(ref line);
            }

            if (command.SequenceEqual("PING"))
            {
                value = line.ToString();
                return TwitchEvent.Ping;
            }
            if (command.SequenceEqual("RECONNECT")) return TwitchEvent.Reconnect;
            if (command.SequenceEqual("NOTICE") && line.StartsWith("* ")) return TwitchEvent.Rejected;
            if (command.SequenceEqual("001") && Take(ref line).SequenceEqual(_nick)) return TwitchEvent.Welcome;

            bool chat = command.SequenceEqual("PRIVMSG");
            bool notice = _onSubscription != null && command.SequenceEqual("USERNOTICE");
            bool clear = _onClear != null && (command.SequenceEqual("CLEARMSG") || command.SequenceEqual("CLEARCHAT"));
            if (!chat && !notice && !clear && !command.SequenceEqual("ROOMSTATE") &&
                !(command.SequenceEqual("JOIN") && sender.SequenceEqual(_nick)) &&
                !(command.SequenceEqual("366") && Take(ref line).SequenceEqual(_nick)))
                return TwitchEvent.None;

            var target = Take(ref line);
            if (!target.StartsWith("#")) return TwitchEvent.None;
            for (int i = 0; i < _channels.Length; i++)
            {
                if (!target[1..].SequenceEqual(_channels[i])) continue;
                if (clear)
                {
                    if (command.SequenceEqual("CLEARMSG")) ReadDeletion(tags, i);
                    else if (line.IsEmpty) _onClear(i, null, Guid.Empty);
                    else if (line[0] == ':' && IsLogin(line[1..])) _onClear(i, line[1..].ToString(), Guid.Empty);
                    return TwitchEvent.None;
                }
                if (notice)
                {
                    ReadSubscription(tags, i);
                    return TwitchEvent.None;
                }
                if (chat)
                {
                    // Login from the IRC prefix stays stable even when display-name is localized.
                    if (!IsLogin(sender) || line.Length < 2 || line[0] != ':') return TwitchEvent.None;
                    var roles = ParseTags(tags, sender, out int bits, out var messageId);
                    _onMessage(sender.ToString(), line[1..].ToString(), i, roles, bits, messageId);
                }
                if (_joined[i]) return TwitchEvent.None;
                _joined[i] = true;
                JoinedCount++;
                value = _channels[i];
                return TwitchEvent.Joined;
            }
            return TwitchEvent.None;
        }

        private void ReadDeletion(ReadOnlySpan<char> tags, int channel)
        {
            ReadOnlySpan<char> login = default, id = default;
            while (!tags.IsEmpty)
            {
                int end = tags.IndexOf(';');
                var tag = end < 0 ? tags : tags[..end];
                if (tag.StartsWith("login=") && !SetOnce(ref login, tag["login=".Length..])) return;
                if (tag.StartsWith("target-msg-id=") && !SetOnce(ref id, tag["target-msg-id=".Length..])) return;
                if (end < 0) break;
                tags = tags[(end + 1)..];
            }
            if (IsLogin(login) && Guid.TryParseExact(id, "D", out var guid) && guid != Guid.Empty)
                _onClear(channel, login.ToString(), guid);
        }

        // A USERNOTICE can include text. Deliver only the subscription event.
        private void ReadSubscription(ReadOnlySpan<char> tags, int channel)
        {
            ReadOnlySpan<char> kind = default, login = default;
            var source = new MessageSource();
            while (!tags.IsEmpty)
            {
                int end = tags.IndexOf(';');
                var tag = end < 0 ? tags : tags[..end];
                if (tag.StartsWith("msg-id="))
                {
                    if (!SetOnce(ref kind, tag["msg-id=".Length..])) return;
                }
                else if (tag.StartsWith("login="))
                {
                    if (!SetOnce(ref login, tag["login=".Length..])) return;
                }
                else if (!source.Read(tag)) return;
                if (end < 0) break;
                tags = tags[(end + 1)..];
            }
            if (source.IsOriginal && IsLogin(login) && (kind.SequenceEqual("sub") || kind.SequenceEqual("resub")))
                _onSubscription(login.ToString(), channel);
        }

        // Only the destination channel's PRIVMSG flags count. Shared Chat can also
        // include badges for the source channel, which may have different roles.
        private ChatRole ParseTags(ReadOnlySpan<char> tags, ReadOnlySpan<char> sender, out int bits, out Guid messageId)
        {
            var roles = ChatRole.None;
            bits = 0;
            bool readCheer = _cheerIds != null && !sender.SequenceEqual("ananonymouscheerer");
            ReadOnlySpan<char> cheer = default;
            var source = new MessageSource();
            while (!tags.IsEmpty)
            {
                int end = tags.IndexOf(';');
                var tag = end < 0 ? tags : tags[..end];
                if (tag.SequenceEqual("subscriber=1")) roles |= ChatRole.Subscriber;
                else if (tag.SequenceEqual("mod=1")) roles |= ChatRole.Moderator;
                else if (tag.SequenceEqual("vip") || (tag.StartsWith("vip=") && !tag.SequenceEqual("vip=0")))
                    roles |= ChatRole.Vip;
                else if (readCheer && tag.StartsWith("bits=")) readCheer = SetOnce(ref cheer, tag["bits=".Length..]);
                else if ((readCheer || _onClear != null) && !source.Read(tag)) readCheer = false;
                if (end < 0) break;
                tags = tags[(end + 1)..];
            }

            // A Shared Chat relay may arrive before the original. Only record the
            // original ID, after validating the amount and both source tags.
            messageId = default;
            bool hasId = (_onClear != null || !cheer.IsEmpty) && Guid.TryParseExact(source.Id, "D", out messageId);
            if (readCheer && !cheer.IsEmpty && source.IsOriginal &&
                int.TryParse(cheer, NumberStyles.None, CultureInfo.InvariantCulture, out int amount) &&
                amount > 0 &&
                (source.Id.IsEmpty || (hasId && _cheerIds.Add(messageId))))
                bits = amount;
            return roles;
        }

        // Shared Chat copies must never grant cheers or subscriptions in the destination channel.
        private ref struct MessageSource
        {
            internal ReadOnlySpan<char> Id;
            private ReadOnlySpan<char> _room, _sourceId, _sourceRoom;

            internal bool IsOriginal => (_sourceRoom.IsEmpty || _sourceRoom.SequenceEqual(_room)) &&
                                        (_sourceId.IsEmpty || _sourceId.SequenceEqual(Id));

            internal bool Read(ReadOnlySpan<char> tag)
            {
                if (tag.StartsWith("id=")) return SetOnce(ref Id, tag["id=".Length..]);
                if (tag.StartsWith("room-id=")) return SetOnce(ref _room, tag["room-id=".Length..]);
                if (tag.StartsWith("source-id=")) return SetOnce(ref _sourceId, tag["source-id=".Length..]);
                if (tag.StartsWith("source-room-id=")) return SetOnce(ref _sourceRoom, tag["source-room-id=".Length..]);
                return true;
            }
        }

        // Empty or duplicate metadata makes the event ambiguous.
        private static bool SetOnce(ref ReadOnlySpan<char> slot, ReadOnlySpan<char> value)
        {
            if (!slot.IsEmpty || value.IsEmpty) return false;
            slot = value;
            return true;
        }

        private static ReadOnlySpan<char> Take(ref ReadOnlySpan<char> line)
        {
            int space = line.IndexOf(' ');
            if (space < 0)
            {
                var last = line;
                line = default;
                return last;
            }
            var word = line[..space];
            line = line[(space + 1)..].TrimStart(' ');
            return word;
        }
    }
}
