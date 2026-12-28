namespace StarterTown.RemoteLoad;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--self-test" })) return SelfTests.Run();
        if (args.SequenceEqual(new[] { "--wire-fixture" })) return await WireFixture.Run();
        if (args.SequenceEqual(new[] { "--pending-replay-fixture" })) return await WireFixture.RunPendingReplay();
        if (args.SequenceEqual(new[] { "--discovery-fixture" })) return await WireFixture.RunDiscovery();
        if (args.SequenceEqual(new[] { "--retirement-hello-fixture" })) return await WireFixture.RunRetirementHello();
        if (args.Length == 0 || args.SequenceEqual(new[] { "--help" }))
        {
            Console.WriteLine("Stage6 external Remote Canonical observation. --run --manifest <json> --duration-seconds 1800 --input-hz 10 --save-every-seconds 0 --output <newdir>. Explicit comparison only: --closure-focused with duration 30/save 0/input 10 enables same-Hello retirement wait; ordinary run still fails on rejection. Separate preflight: --discover-only --identity-manifest <parent-before.json> --post-identity-manifest <parent-after.json> --output <newdir>. Env: STAGE6_AUTH_URL (HTTPS), STAGE6_GATEWAY_HOST/PORT/CONNECTION_KEY. --self-test / --wire-fixture / --discovery-fixture / --retirement-hello-fixture are local fixtures. Observation or discovery completion is not a performance pass."); return 0;
        }
        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancel.Cancel(); };
        try
        {
            if (args[0] == "--discover-only")
            {
                var discovery = DiscoveryConfiguration.Read(args);
                using var discoveryAuth = new Authentication(discovery.AuthUri);
                var result = await new DiscoveryRunner(discovery, discoveryAuth).Run(cancel.Token);
                Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { result.Status, result.Failure, result.CleanupConfirmed, result.IndependentPidBootAuthentication, result.PerformancePassClaimed, result.Stage6Complete }));
                return result.Status == "boot_discovery_complete" ? 0 : 1;
            }
            Configuration config = Configuration.Read(args);
            using var auth = new Authentication(config.AuthUri);
            Report report = await new Runner(config, auth).Run(cancel.Token);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { report.Status, report.Failure, report.PureObservationSeconds, report.PerformancePassClaimed, report.Stage6Complete }));
            return report.Status == "observation_complete" ? 0 : 1;
        }
        catch (ToolFailure failure) { Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { status = "refused", failure = failure.Code })); return 2; }
        catch { Console.WriteLine("{\"status\":\"refused\",\"failure\":\"InvalidConfigurationOrOutput\"}"); return 2; }
    }
}
