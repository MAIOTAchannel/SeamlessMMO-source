using System.Net;
using System.Text;
using System.Text.Json;
using Seamless.Progression;
using Xunit;

namespace GatewayServer.Tests;

public sealed class ProgressInvalidationClientTests
{
    [Theory]
    [InlineData("valid", "Ok")]
    [InlineData("overflow", "Unavailable")]
    [InlineData("unsorted", "Unavailable")]
    [InlineData("same-revision", "Unavailable")]
    [InlineData("same-id", "Unavailable")]
    [InlineData("invalid-id", "Unavailable")]
    [InlineData("invalid-event-id", "Unavailable")]
    [InlineData("invalid-kind", "Unavailable")]
    [InlineData("remaining-with-short-page", "Unavailable")]
    [InlineData("null-events", "Unavailable")]
    [InlineData("unknown-outcome", "Unavailable")]
    public async Task ReadValidatesTheBoundedNotificationContract(string scenario, string expected)
    {
        ProgressInvalidationResponse payload = new() { Outcome = "Ok", Events = [Entry(1), Entry(2)] };
        switch (scenario)
        {
            case "overflow": payload.Events = Enumerable.Range(1, 65).Select(Entry).ToArray(); break;
            case "unsorted": Array.Reverse(payload.Events); break;
            case "same-revision": payload.Events[1].ProgressRevision = 1; break;
            case "same-id": payload.Events[1].OutboxId = payload.Events[0].OutboxId; break;
            case "invalid-id": payload.Events[0].OutboxId = "bad"; break;
            case "invalid-event-id": payload.Events[0].EventId = "bad"; break;
            case "invalid-kind": payload.Events[0].EventKind = new string('x', 129); break;
            case "remaining-with-short-page": payload.Remaining = true; break;
            case "null-events": payload.Events = null!; break;
            case "unknown-outcome": payload.Outcome = "Unexpected"; break;
        }
        using var client = new NormalProgressClient(new Uri("http://localhost/"), "test", new Handler(async request =>
        {
            Assert.Equal("/api/progress/invalidations/read", request.RequestUri!.AbsolutePath);
            Assert.Equal("test", Assert.Single(request.Headers.GetValues("X-Progress-Secret")));
            ProgressInvalidationRequest sent = JsonSerializer.Deserialize<ProgressInvalidationRequest>(await request.Content!.ReadAsStringAsync())!;
            Assert.Equal("alice", sent.UserId); Assert.Equal(3, sent.SessionEpoch);
            return Response(payload);
        }));
        Assert.Equal(expected, (await client.ReadInvalidationsAsync(new() { UserId = "alice", SessionEpoch = 3 }, default)).Outcome);
    }

    [Theory]
    [InlineData(false, "Ok")]
    [InlineData(true, "Unavailable")]
    public async Task AckAllowsRemainingButNeverReturnsData(bool hasEvents, string expected)
    {
        using var client = new NormalProgressClient(new Uri("http://localhost/"), "test", new Handler(async request =>
        {
            Assert.Equal("/api/progress/invalidations/ack", request.RequestUri!.AbsolutePath);
            ProgressInvalidationRequest sent = JsonSerializer.Deserialize<ProgressInvalidationRequest>(await request.Content!.ReadAsStringAsync())!;
            Assert.Equal(700, sent.AckThroughRevision);
            return Response(new() { Outcome = "Ok", Remaining = true, Events = hasEvents ? [Entry(1)] : [] });
        }));
        Assert.Equal(expected, (await client.AckInvalidationsAsync(new() { UserId = "alice", SessionEpoch = 3, AckThroughRevision = 700 }, default)).Outcome);
    }

    private static ProgressInvalidation Entry(int revision) => new() { OutboxId = Guid.NewGuid().ToString(), ProgressRevision = revision, EventKind = "Buy" };
    private static HttpResponseMessage Response(ProgressInvalidationResponse response) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(response), Encoding.UTF8, "application/json"),
    };
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> action) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => action(request);
    }
}
