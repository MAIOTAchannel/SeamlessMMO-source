using Google.Protobuf.WellKnownTypes;
using Grpc.AspNetCore.Web;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Prometheus;
using Seamless.Test;

if (args[0] == "serve")
{
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddGrpc();
    var app = builder.Build();
    app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
    app.MapGrpcService<EchoService>();
    await app.StartAsync();
    var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    await File.WriteAllTextAsync(args[1], url);
    await app.WaitForShutdownAsync();
}
else if (args[0] == "limits")
{
    var limits = new Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerLimits();
    Console.WriteLine($"defaults {limits.RequestHeadersTimeout.TotalSeconds} {limits.KeepAliveTimeout.TotalSeconds} {limits.MaxRequestLineSize} {limits.MaxRequestHeadersTotalSize} {limits.MaxRequestHeaderCount} {limits.MaxConcurrentConnections is null}");
    Console.WriteLine($"rates {limits.MinRequestBodyDataRate!.BytesPerSecond} {limits.MinRequestBodyDataRate.GracePeriod.TotalSeconds} {limits.MinResponseDataRate!.BytesPerSecond} {limits.MinResponseDataRate.GracePeriod.TotalSeconds}");
    Console.WriteLine($"TLS {new Microsoft.AspNetCore.Server.Kestrel.Https.HttpsConnectionAdapterOptions().HandshakeTimeout.TotalSeconds} shutdown {new HostOptions().ShutdownTimeout.TotalSeconds}");
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddGrpc();
    var app = builder.Build();
    app.UseGrpcWeb(new GrpcWebOptions { DefaultEnabled = true });
    app.MapGrpcService<EchoService>();
    app.MapGet("/", () => "ok");
    await app.StartAsync();
    var url = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    static async Task<string> Raw(int port, string request)
    {
        using var socket = new System.Net.Sockets.TcpClient();
        await socket.ConnectAsync("127.0.0.1", port);
        var stream = socket.GetStream();
        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request));
        using var reader = new StreamReader(stream);
        return (await reader.ReadLineAsync())!;
    }
    using var noDeadlineChannel = GrpcChannel.ForAddress(url, new GrpcChannelOptions
    {
        HttpVersion = System.Net.HttpVersion.Version11,
        HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, new HttpClientHandler())
    });
    var noDeadlineClient = new Echo.EchoClient(noDeadlineChannel);
    using var noDeadlineCall = noDeadlineClient.UnaryAsync(new StringValue { Value = "no-deadline" });
    if ((await noDeadlineCall).Value != "grpc-timeout absent")
        throw new Exception("Grpc.Net.Client sent a deadline without a deadline option");
    Console.WriteLine("Grpc.Net.Client: grpc-timeout absent (deadline omitted)");
    const string head = "GET / HTTP/1.1\r\n";
    const string common = "Host: localhost\r\nConnection: close\r\n";
    Console.WriteLine("line " + await Raw(url.Port, "GET /" + new string('x', 8192) + " HTTP/1.1\r\n" + common + "\r\n"));
    Console.WriteLine("bytes " + await Raw(url.Port, head + common + "X-Large: " + new string('x', 32768) + "\r\n\r\n"));
    foreach (var size in new[] { 8192, 8193 })
        Console.WriteLine($"line boundary {size} " + await Raw(url.Port, "GET /" + new string('x', size - 16) +
            " HTTP/1.1\r\n" + common + "\r\n"));
    foreach (var size in new[] { 32768, 32769 })
        Console.WriteLine($"headers boundary {size} " + await Raw(url.Port, head + common + "X-Test: " +
            new string('x', size - common.Length - 10) + "\r\n\r\n"));
    Console.WriteLine("count " + await Raw(url.Port, head + common + string.Concat(Enumerable.Repeat("X-Test: x\r\n", 99)) + "\r\n"));
    using var client = new HttpClient();
    foreach (var text in new[] { false, true })
    {
        foreach (var size in new[] { 4194304, 4194305 })
        {
            // StringValue tag and varint length occupy five bytes at this boundary.
            var data = Google.Protobuf.MessageExtensions.ToByteArray(new StringValue { Value = new string('x', size - 5) });
            if (data.Length != size) throw new Exception("Unexpected protobuf size");
            var frame = new byte[5 + data.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1, 4), data.Length);
            data.CopyTo(frame, 5);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url, "/seamless.test.Echo/Unary"));
            request.Content = new ByteArrayContent(text ? System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(frame)) : frame);
            request.Content.Headers.ContentType = new(text ? "application/grpc-web-text" : "application/grpc-web+proto");
            request.Headers.Accept.ParseAdd(text ? "application/grpc-web-text" : "application/grpc-web+proto");
            request.Headers.Add("test-meta", "request");
            request.Headers.Add("grpc-timeout", "10S");
            using var reply = await client.SendAsync(request);
            string status;
            if (reply.Headers.TryGetValues("grpc-status", out var statuses)) status = statuses.Single();
            else
            {
                var body = await reply.Content.ReadAsByteArrayAsync();
                if (reply.Content.Headers.ContentType?.MediaType?.StartsWith("application/grpc-web-text") == true)
                {
                    // ASP.NET can flush separately padded data and trailer chunks.
                    var wire = System.Text.Encoding.ASCII.GetString(body);
                    using var decoded = new MemoryStream();
                    for (int start = 0; start < wire.Length;)
                    {
                        var pad = wire.IndexOf('=', start);
                        var end = pad < 0 ? wire.Length : start + ((pad - start) / 4 + 1) * 4;
                        decoded.Write(Convert.FromBase64String(wire[start..end]));
                        start = end;
                    }
                    body = decoded.ToArray();
                }
                var trailer = 5 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(body.AsSpan(1, 4));
                if (body[trailer] != 128 || !System.Text.Encoding.ASCII.GetString(body[(trailer + 5)..]).Contains("grpc-status: 0"))
                    throw new Exception("Unexpected response trailer");
                status = "0";
            }
            var message = reply.Headers.TryGetValues("grpc-message", out var messages) ? Uri.UnescapeDataString(messages.Single()) : "";
            Console.WriteLine($"{(text ? "text" : "binary")} {size}: HTTP {(int)reply.StatusCode} grpc-status {status} {message}");
        }
    }
    await app.StopAsync();
}
else if (args[0] == "metrics")
{
    var registry = Metrics.NewCustomRegistry();
    var factory = Metrics.WithCustomRegistry(registry);
    factory.CreateCounter("calls_total", "Calls").Inc(2);
    factory.CreateGauge("connections", "Connections", new GaugeConfiguration { LabelNames = ["zone"] })
        .WithLabels("zone\n\"1").Set(3);
    var duration = factory.CreateHistogram("duration_seconds", "Duration",
        new HistogramConfiguration { Buckets = [0.25, 1] });
    duration.Observe(0.125);
    duration.Observe(2);
    await registry.CollectAndExportAsTextAsync(Console.OpenStandardOutput());
}
else
{
    foreach (var mode in new[] { GrpcWebMode.GrpcWeb, GrpcWebMode.GrpcWebText })
    {
        using var channel = GrpcChannel.ForAddress(args[1], new GrpcChannelOptions
        {
            HttpVersion = System.Net.HttpVersion.Version11,
            HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            HttpHandler = new GrpcWebHandler(mode, new HttpClientHandler())
        });
        var client = new Echo.EchoClient(channel);
        var metadata = new Metadata { { "test-meta", "request" } };
        using var call = client.UnaryAsync(new StringValue { Value = "雪" }, metadata, DateTime.UtcNow.AddSeconds(5));
        if ((await call).Value != "雪" || (await call.ResponseHeadersAsync).GetValue("test-meta") != "response" ||
            call.GetTrailers().GetValue("test-trailer") != "end") throw new Exception("Bad reply or metadata");
        try
        {
            await client.UnaryAsync(new StringValue { Value = "error" }, metadata);
            throw new Exception("Expected PermissionDenied");
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.PermissionDenied && ex.Status.Detail == "拒否 + %") {}
        Console.WriteLine($"C# → C++ {mode}: OK");
    }
}
class EchoService : Echo.EchoBase
{
    public override async Task<StringValue> Unary(StringValue request, ServerCallContext context)
    {
        if (request.Value == "no-deadline")
            return new StringValue { Value = context.GetHttpContext().Request.Headers.ContainsKey("grpc-timeout") ?
                "grpc-timeout present" : "grpc-timeout absent" };
        if (context.RequestHeaders.GetValue("test-meta") != "request" || context.Deadline == DateTime.MaxValue)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Missing metadata or deadline"));
        if (request.Value == "error")
            throw new RpcException(new Status(StatusCode.PermissionDenied, "拒否 + %"));
        await context.WriteResponseHeadersAsync(new Metadata { { "test-meta", "response" } });
        context.ResponseTrailers.Add("test-trailer", "end");
        return request;
    }
}
