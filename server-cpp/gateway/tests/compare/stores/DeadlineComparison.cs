using StackExchange.Redis;
using System.Diagnostics;

internal static class DeadlineComparison
{
    // Use only an isolated Redis: the NOSCRIPT scenarios flush its Lua cache.
    internal static async Task Run(string proxy, string direct, string flag)
    {
        const string script = "return redis.call('INCR',KEYS[1])";
        using var control = ConnectionMultiplexer.Connect(direct + ",allowAdmin=true");
        foreach (string name in new[] { "cold", "noscript", "batch", "coldbatch", "flushedbatch" })
        {
            using var connection = ConnectionMultiplexer.Connect(proxy + ",syncTimeout=1000");
            var database = connection.GetDatabase();
            RedisKey key = $"deadline:{Guid.NewGuid():N}";
            if (name is not ("cold" or "coldbatch")) database.ScriptEvaluate(script, [key]);
            if (name is "noscript" or "flushedbatch") control.GetDatabase().Execute("SCRIPT", "FLUSH", "SYNC");
            if (name.EndsWith("batch", StringComparison.Ordinal)) await Task.Delay(150);
            File.WriteAllText(flag, "");
            try
            {
                var clock = Stopwatch.StartNew();
                if (name.EndsWith("batch", StringComparison.Ordinal))
                {
                    var pending = Enumerable.Range(0, 4).Select(_ => database.ScriptEvaluateAsync(script, [key])).ToArray();
                    var accepted = new List<int>();
                    foreach (var task in pending)
                    {
                        try { accepted.Add((await task).IsNull ? 0 : 1); }
                        catch (RedisTimeoutException) { accepted.Add(0); }
                    }
                    Console.Write($"{name} {string.Concat(accepted)} {clock.ElapsedMilliseconds}ms");
                }
                else
                {
                    try { Console.Write($"{name} result={database.ScriptEvaluate(script, [key])}"); }
                    catch (RedisTimeoutException) { Console.Write($"{name} RedisTimeoutException {clock.ElapsedMilliseconds}ms"); }
                }
                await Task.Delay(name.EndsWith("batch", StringComparison.Ordinal) ? 6500 : 1800);
                Console.WriteLine($" stored={control.GetDatabase().StringGet(key)}");
            }
            finally { File.Delete(flag); }
        }
        using var fragmented = ConnectionMultiplexer.Connect(proxy + ",syncTimeout=1000");
        RedisKey fragmentKey = $"fragment:{Guid.NewGuid():N}";
        var value = new string('x', 256);
        fragmented.GetDatabase().StringSet(fragmentKey, value);
        File.WriteAllText(flag + ".fragments", "");
        try
        {
            var clock = Stopwatch.StartNew();
            try { fragmented.GetDatabase().StringGet(fragmentKey); throw new Exception("Expected timeout"); }
            catch (RedisTimeoutException) { Console.WriteLine($"fragment RedisTimeoutException {clock.ElapsedMilliseconds}ms"); }
        }
        finally { File.Delete(flag + ".fragments"); }
    }
}
