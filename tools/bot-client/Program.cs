#nullable enable
using System.Text.Json;
using System.Collections.Concurrent;

namespace Seamless.BotClient;
internal static class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "list-scenarios")
            {
                foreach (var p in Config.Presets)
                    Console.WriteLine(p);
                return 0;
            }

            if (args.Length == 1 && args[0] == "self-test")
                return SelfTest.Run();
            if (args.Length == 0 || args[0] != "run")
                throw new ArgumentException("Usage: run --scenario <name|path> [--bots N] [--duration seconds] [--profile path] [--output directory] [--allow-remote] [--max-bots N]");
            var opts = new Dictionary<string, string>();
            bool allowRemote = false;
            for (int i = 1; i < args.Length; i++)
            {
                var option = args[i];
                if (option == "--allow-remote")
                {
                    allowRemote = true;
                    continue;
                }

                if (!new[]
                {
                    "--scenario",
                    "--bots",
                    "--duration",
                    "--profile",
                    "--output",
                    "--max-bots"
                }.Contains(option) || i + 1 >= args.Length || !opts.TryAdd(option, args[++i]))
                    throw new ArgumentException("Invalid CLI option");
            }

            if (!opts.TryGetValue("--scenario", out var source))
                throw new ArgumentException("--scenario required");
            var scenario = Config.LoadScenario(source);
            int max = opts.TryGetValue("--max-bots", out var ms) ? int.Parse(ms) : 50;
            if (opts.TryGetValue("--bots", out var ns))
            {
                int n = int.Parse(ns);
                if (n < 1)
                    throw new ArgumentException("Invalid bot count");
                for (int i = 0; i < scenario.Groups.Count; i++)
                    scenario.Groups[i].Count = n / scenario.Groups.Count + (i < n % scenario.Groups.Count ? 1 : 0);
            }

            Config.ValidateGroupLimit(scenario.Groups, max);
            double duration = opts.TryGetValue("--duration", out var ds) ? double.Parse(ds, System.Globalization.CultureInfo.InvariantCulture) : 0;
            if (!double.IsFinite(duration) || duration < 0)
                throw new ArgumentException("Invalid duration");
            Profile profile = opts.TryGetValue("--profile", out var ps) && ps != "local" ? JsonSerializer.Deserialize<Profile>(File.ReadAllText(ps), Config.Json) ?? throw new ArgumentException("Invalid profile") : new();
            Config.ValidateProfile(profile, allowRemote);
            var key = Environment.GetEnvironmentVariable("BOT_CONNECTION_KEY");
            if (string.IsNullOrEmpty(key))
            {
                if (!Config.IsLoopback(new Uri(profile.AuthUrl).Host) || !Config.IsLoopback(profile.GatewayHost))
                    throw new ArgumentException("BOT_CONNECTION_KEY required for remote endpoints");
                key = "SomeConnectionKey";
            }

            return await BotRunner.Run(scenario, profile, key, max, duration, opts.GetValueOrDefault("--output"));
        }
        catch (Exception e)when (e is ArgumentException or FormatException or OverflowException or IOException or UnauthorizedAccessException or JsonException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
