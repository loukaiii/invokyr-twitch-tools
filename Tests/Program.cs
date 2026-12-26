using System;
using System.Collections.Generic;

namespace Invokyr.Twitch
{
    internal static class Program
    {
        private static void Main()
        {
            ProtocolTests.Run();
            var warnings = new List<string>();
            var channels = TwitchClient.ParseChannels(" #One, one, X_1,  ,garbage!, bad\r\nJOIN #other, #X_1", warnings.Add);
            Check(string.Join(",", channels) == "one,x_1" && warnings.Count == 2, "channel normalization");
            Check(TwitchClient.ParseChannels(" , ").Length == 0, "blank configuration");
            Check(TwitchClient.ParseChannels(null).Length == 0, "missing configuration");
            Check(TwitchClient.ParseChannels("https://twitch.tv/test,#,a-b").Length == 0, "optional warning callback");

            var names = new List<string>();
            for (int i = 0; i <= 100; i++) names.Add("channel" + i);
            names.Insert(80, "#CHANNEL15");
            warnings.Clear();
            channels = TwitchClient.ParseChannels(string.Join(",", names), warnings.Add);
            Check(channels.Length == 100 && warnings.Count == 1, "100 distinct channels");
            for (int i = 0; i < channels.Length; i++)
                Check(channels[i] == "channel" + i, "stable channel index " + i);

            foreach (var invalid in new[] { new[] { "one", "one" }, new[] { "bad\r\nJOIN #other" }, names.ToArray() })
            {
                try { using var unused = new TwitchClient(invalid, (_, _, _, _, _, _) => { }); }
                catch (ArgumentException) { continue; }
                throw new InvalidOperationException("Accepted invalid channel list.");
            }

            // An empty channel list must never start a connection.
            int callbacks = 0;
            var client = new TwitchClient(Array.Empty<string>(), (_, _, _, _, _, _) => callbacks++, _ => callbacks++);
            client.Start();
            client.Start();
            client.Dispose();
            client.Dispose();
            client.Start();
            Check(callbacks == 0, "idle client lifecycle");
            Console.WriteLine("PASS offline Twitch IRC, roles, cheers, subscriptions, moderation, channels and idle client.");
        }

        private static void Check(bool success, string scenario)
        {
            if (!success) throw new InvalidOperationException("Twitch client failed at " + scenario);
        }
    }
}
