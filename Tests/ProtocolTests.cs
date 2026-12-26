using System;
using System.Collections.Generic;
using System.Text;

namespace Invokyr.Twitch
{
    internal static class ProtocolTests
    {
        internal static void Run()
        {
            string[] channels = { "first", "second", "third", "fourth" };
            var chat = new List<(string Login, string Body, int Channel, ChatRole Roles, int Bits)>();
            var controls = new List<string>();
            void OnMessage(string name, string body, int channel, ChatRole roles, int bits, Guid messageId) =>
                chat.Add((name, body, channel, roles, bits));
            var protocol = new TwitchProtocol(channels, "justinfan12345", OnMessage);

            void Feed(string packet, int chunk = 8192)
            {
                var bytes = Encoding.UTF8.GetBytes(packet);
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int end = Math.Min(bytes.Length, offset + chunk);
                    while (offset < end)
                    {
                        int before = offset;
                        var result = protocol.Read(bytes, end, ref offset, out var value);
                        Check(offset > before && offset <= end, "frame boundaries");
                        if (result != TwitchEvent.None) controls.Add(result + ":" + value);
                    }
                }
            }

            Feed(":tmi.twitch.tv 001 justinfan12345 :Welcome\r\nPING :tmi.twitch.tv\r\n");
            Check(string.Join(",", controls) == "Welcome:,Ping::tmi.twitch.tv", "welcome and ping");
            controls.Clear();
            Feed(":other!other@other.tmi.twitch.tv JOIN #first\r\n:tmi.twitch.tv ROOMSTATE #elsewhere\r\n");
            Check(protocol.JoinedCount == 0, "ignore unrelated joins");
            Feed(":justinfan12345!x@y JOIN #first\r\n:tmi.twitch.tv 366 justinfan12345 #first :End\r\n");
            Feed("@room-id=1 :tmi.twitch.tv ROOMSTATE #second\r\n:tmi.twitch.tv 366 justinfan12345 #third :End\r\n", 7);
            Feed("@mod=1;display-name=Test;subscriber=1 :user_42!user_42@user_42.tmi.twitch.tv PRIVMSG #fourth :Salut 🌍 : hello\r", 1);
            Check(chat.Count == 0, "partial line");
            Feed("\n:mary!x@y PRIVMSG #first :PING :RECONNECT\r\n");
            Check(protocol.JoinedCount == 4 && string.Join(",", controls) ==
                "Joined:first,Joined:second,Joined:third,Joined:fourth", "confirm joins exactly once");
            Check(chat.Count == 2 &&
                  chat[0] == ("user_42", "Salut 🌍 : hello", 3, ChatRole.Moderator | ChatRole.Subscriber, 0) &&
                  chat[1] == ("mary", "PING :RECONNECT", 0, ChatRole.None, 0), "fragmented role tags and untagged message");

            controls.Clear();
            Feed(":a!x@y PRIVMSG #elsewhere :hello\n:a!x@y USERNOTICE #first :hello\n:bad-name!x@y PRIVMSG #first :hello\n");
            Feed("PRIVMSG #first :hello\n:a!x@y PRIVMSG #first no-colon\nPING :bad\rJOIN #other\n", 3);
            Feed(new string('x', 9000) + ":a!x@y PRIVMSG #first :hello\r\n", 499);
            Check(chat.Count == 2 && controls.Count == 0, "drop malformed or oversized lines");
            Feed(":bob!x@y PRIVMSG #second :next\r\n:tmi.twitch.tv RECONNECT\r\n:tmi.twitch.tv NOTICE * :Denied\r\n");
            Check(chat.Count == 3 && chat[2] == ("bob", "next", 1, ChatRole.None, 0), "recover on next line");
            Check(string.Join(",", controls) == "Reconnect:,Rejected:", "server controls");
            controls.Clear();

            void ExpectRoles(string tags, ChatRole expected, string body = "hello")
            {
                chat.Clear();
                Feed($"@{tags} :bob!x@y PRIVMSG #third :{body}\r\n", 3);
                Check(chat.Count == 1 && chat[0] == ("bob", body, 2, expected, 0), "roles for " + tags);
            }

            ExpectRoles("subscriber=1;mod=0", ChatRole.Subscriber);
            ExpectRoles("subscriber=0;mod=1", ChatRole.Moderator);
            ExpectRoles("vip=1;mod=0;subscriber=0", ChatRole.Vip);
            ExpectRoles("vip;subscriber=1", ChatRole.Vip | ChatRole.Subscriber);
            ExpectRoles("mod=1;vip=;subscriber=1", ChatRole.Vip | ChatRole.Moderator | ChatRole.Subscriber);
            ExpectRoles("mod=0;subscriber=0;vip=0", ChatRole.None, "subscriber=1;mod=1;vip=1");
            ExpectRoles("source-badges=vip/1,subscriber/6,moderator/1;source-room-id=5;mod=0;subscriber=0", ChatRole.None);
            ExpectRoles("display-name=vip=1;source-mod=1;source-subscriber=1;subscriber=10;mod=11;vips=1", ChatRole.None);
            ExpectRoles("bits=50;mod=1", ChatRole.Moderator, "Cheer50");
            Check(controls.Count == 0, "tagged chat does not duplicate join acknowledgements");
            Check(!TwitchProtocol.IsLogin("abc\r\nJOIN #other") && !TwitchProtocol.IsLogin(new string('a', 26)) &&
                TwitchProtocol.IsLogin("abc_42"), "login validation");

            var cheerIds = new HashSet<Guid>();
            protocol = new TwitchProtocol(channels, "justinfan12345", OnMessage, cheerIds);
            const string id = "696168fe-80f3-4845-9d06-696be65e1b14";
            const string other = "20fae516-3162-4c24-92d7-39ecc50b2489";
            void ExpectBits(string tags, int expected, string sender = "bob")
            {
                chat.Clear();
                const string body = "Cheer999 🌍 bits=123";
                Feed($"@subscriber=1;{tags};vip=1 :{sender}!x@y PRIVMSG #second :{body}\r\n", 1);
                Check(chat.Count == 1 && chat[0] == (sender, body, 1, ChatRole.Subscriber | ChatRole.Vip, expected),
                    "Bits for " + tags);
            }

            ExpectBits("badges=bits/5000;display-name=bits=30;source-bits=10;bits-total=50;Bits=1", 0);
            foreach (string invalid in new[] { "", "0", "-1", "+1", "1.5", "1e2", "1x", "2147483648", "1;bits=2" })
                ExpectBits($"id={id};bits={invalid}", 0);
            ExpectBits("bits=1;id=", 0);
            ExpectBits("id=malformed;bits=1", 0);
            ExpectBits($"id={id};bits=1;id={other}", 0);
            ExpectBits($"room-id=;source-room-id=;bits=2;id={id}", 0);
            ExpectBits($"room-id=2;source-room-id=7;source-room-id=2;bits=3;id={id}", 0);
            ExpectBits($"id={id};bits=50", 0, "ananonymouscheerer");
            ExpectBits($"source-room-id=5;bits=50;room-id=6;id={id}", 0);
            ExpectBits($"source-id={other};id={id};room-id=5;bits=50;source-room-id=5", 0);
            ExpectBits($"source-id={id};bits=50", 0);
            ExpectBits($"source-room-id=5;bits=50;id={id}", 0);
            Check(cheerIds.Count == 0, "ignored cheers do not consume IDs");

            ExpectBits($"source-room-id=5;bits=50;source-id={id};id={id};room-id=5", 50);
            ExpectBits($"bits=50;id={id}", 0);
            protocol = new TwitchProtocol(channels, "justinfan12345", OnMessage, cheerIds);
            ExpectBits($"id={id.ToUpperInvariant()};bits=50", 0);
            ExpectBits($"bits=2147483647;id={other}", int.MaxValue);
            ExpectBits("bits=1", 1);
            Check(cheerIds.SetEquals(new[] { Guid.Parse(id), Guid.Parse(other) }), "unique cheers across reconnects");

            chat.Clear();
            controls.Clear();
            const string sub = "@msg-id=sub;display-name=Test;login=user_42 :tmi.twitch.tv USERNOTICE #fourth\r\n";
            Feed(sub, 1);
            Check(chat.Count == 0 && controls.Count == 0 && protocol.JoinedCount == 1, "subscription notices disabled");

            var subscriptions = new List<(string Login, int Channel)>();
            protocol = new TwitchProtocol(channels, "justinfan12345", OnMessage,
                onSubscription: (login, channel) => subscriptions.Add((login, channel)));
            void Notice(string tags, string channel = "first") =>
                Feed($"@{tags} :tmi.twitch.tv USERNOTICE #{channel} :hello\r\n", 2);

            Notice("msg-id=sub;login=bob", "elsewhere");
            Notice("msg-id=sub;display-name=Bob");
            Notice("login=bad-name;msg-id=resub");
            Notice("login=bob;login=mary;msg-id=sub");
            Notice("login=bob;msg-id=sub;msg-id=subgift");
            Notice("login=bob;subscriber=1;system-msg=msg-id=sub");
            foreach (string kind in new[] { "subgift", "anonsubgift", "submysterygift", "giftpaidupgrade", "raid", "sharedchatnotice" })
                Notice($"msg-id={kind};login=bob;msg-param-recipient-user-name=mary;source-msg-id=sub");
            Notice($"login=bob;msg-id=resub;room-id=1;source-room-id=2;id={id}");
            Notice($"login=bob;msg-id=resub;id={other};source-id={id};room-id=1;source-room-id=1");
            Notice("login=bob;msg-id=resub;source-room-id=2");
            Notice($"login=bob;msg-id=resub;source-id={id}");
            Check(subscriptions.Count == 0, "ignore gifts, malformed notices, relays and unmonitored channels");

            Feed(sub, 1);
            Notice($"room-id=2;login=bob;source-id={id};msg-id=resub;id={id};source-room-id=2", "second");
            Check(subscriptions.Count == 2 && subscriptions[0] == ("user_42", 3) && subscriptions[1] == ("bob", 1),
                "fragmented bodyless subscription and original resubscription");
            Check(chat.Count == 0 && controls.Count == 0 && protocol.JoinedCount == 0, "notices never become chat or joins");

            var cleared = new List<(int Channel, string Login, Guid Id)>();
            Guid received = Guid.Empty;
            protocol = new TwitchProtocol(channels, "justinfan12345", (_, _, _, _, _, key) => received = key,
                onClear: (channel, login, key) => cleared.Add((channel, login, key)));
            Feed($"@id={id} :bob!x@y PRIVMSG #first :hello\r\n", 2);
            Check(received == Guid.Parse(id), "message ID for moderation");
            Feed($"@login=bob;target-msg-id={id} :tmi.twitch.tv CLEARMSG #first :hello\r\n", 1);
            Feed(":tmi.twitch.tv CLEARCHAT #second :bob\r\n:tmi.twitch.tv CLEARCHAT #third\r\n");
            Feed("@login=bob;target-msg-id=bad :tmi.twitch.tv CLEARMSG #first :hello\r\n");
            Feed(":tmi.twitch.tv CLEARCHAT #elsewhere\r\n");
            Check(cleared.Count == 3 && cleared[0] == (0, "bob", received) &&
                cleared[1] == (1, "bob", Guid.Empty) && cleared[2] == (2, null, Guid.Empty),
                "delete a message, clear a user and clear a channel");
        }

        private static void Check(bool ok, string step)
        {
            if (!ok) throw new InvalidOperationException("Twitch protocol failed at " + step);
        }
    }
}
