using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Seamless.ZoneProgress
{
    /// <summary>Remote authority. Refresh methods are persistence-worker only; IsCurrent is a local monotonic fence.</summary>
    public sealed class ZoneOutboxLeaseClient : IZoneOutboxOwnershipLeaseProvider, IDisposable
    {
        private static readonly TimeSpan RenewFloor = TimeSpan.FromSeconds(5), TransportProofFloor = TimeSpan.FromSeconds(11);
        private const int MaximumReplyBytes = 1024;
        private readonly Uri _baseUri; private readonly string _activeCredential, _recoveryCredential; private readonly TimeSpan _budget; private readonly HttpClient _http; private readonly Func<DateTime> _utcNow; private readonly object _clockGate = new object(); private DateTime _latestUtc;
        public ZoneOutboxLeaseClient(string baseAddress, string activeCredential, string recoveryCredential, TimeSpan budget) : this(baseAddress, activeCredential, recoveryCredential, budget, () => DateTime.UtcNow) { }
        private ZoneOutboxLeaseClient(string baseAddress, string activeCredential, string recoveryCredential, TimeSpan budget, Func<DateTime> utcNow)
        {
            if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out Uri parsed) || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(parsed.UserInfo) || parsed.AbsolutePath != "/" || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment) || activeCredential == null || recoveryCredential == null || activeCredential.Length is < 16 or > 512 || recoveryCredential.Length is < 16 or > 512 || activeCredential == recoveryCredential || budget <= TimeSpan.Zero || budget > TimeSpan.FromSeconds(5) || TransportProofFloor <= RenewFloor + budget || utcNow == null) throw new ArgumentException("Invalid outbox lease client configuration.");
            _baseUri = new Uri(parsed.GetLeftPart(UriPartial.Authority) + "/"); _activeCredential = activeCredential; _recoveryCredential = recoveryCredential; _budget = budget; _utcNow = utcNow;
            _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        }
        public IZoneOutboxOwnershipLease Acquire(ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode)
        {
            if (identity == null) throw new ArgumentNullException(nameof(identity));
            string holder = Guid.NewGuid().ToString("N"), request = Guid.NewGuid().ToString("N"); LeaseReply reply = SendLease("acquire", holder, request, identity, mode, 0, TimeSpan.FromSeconds(30));
            if (reply.Outcome is not ("Acquired" or "Replay") || reply.FencingToken <= 0 || !TryExpiry(reply.ExpiresUnixMilliseconds, out DateTime expiry)) throw new InvalidOperationException("Outbox lease acquisition was rejected or unavailable.");
            return new RemoteLease(this, holder, request, Copy(identity), mode, reply.FencingToken, expiry);
        }
        private LeaseReply SendLease(string op, string holder, string request, ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, long token, TimeSpan ttl)
        {
            LeaseRequest body = new LeaseRequest { HolderId = holder, RequestId = request, ZoneId = identity.ZoneId, RuntimeGeneration = identity.RuntimeGeneration, UserId = identity.UserId, SessionEpoch = identity.SessionEpoch, PlacementId = identity.PlacementId, Mode = mode.ToString(), TtlMilliseconds = checked((long)ttl.TotalMilliseconds) };
            return Send<LeaseRequest, LeaseReply>(op, body, mode, token);
        }
        private LeaseValidationReply SendCheck(string holder, string request, ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, long token, DateTime expiry)
        {
            LeaseValidationRequest body = new LeaseValidationRequest { HolderId = holder, RequestId = request, ZoneId = identity.ZoneId, RuntimeGeneration = identity.RuntimeGeneration, UserId = identity.UserId, SessionEpoch = identity.SessionEpoch, PlacementId = identity.PlacementId, Mode = mode.ToString(), FencingToken = token.ToString(System.Globalization.CultureInfo.InvariantCulture), ExpiresUnixMilliseconds = new DateTimeOffset(expiry).ToUnixTimeMilliseconds() };
            return Send<LeaseValidationRequest, LeaseValidationReply>("check", body, mode, 0);
        }
        private TReply Send<TBody, TReply>(string op, TBody body, ZoneOutboxOwnershipMode mode, long token) where TReply : new()
        {
            using HttpRequestMessage message = new HttpRequestMessage(HttpMethod.Post, new Uri(_baseUri, "internal/zone-outbox-leases/" + op));
            message.Headers.Add("X-Zone-Outbox-Lease-Credential", mode == ZoneOutboxOwnershipMode.Active ? _activeCredential : _recoveryCredential);
            if (token > 0) message.Headers.Add("X-Zone-Outbox-Fencing-Token", token.ToString(System.Globalization.CultureInfo.InvariantCulture)); message.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            long started = Stopwatch.GetTimestamp(); using CancellationTokenSource cancellation = new CancellationTokenSource();
            try
            {
                Task<HttpResponseMessage> sent = _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellation.Token); if (!WaitWithinBudget(sent, started, cancellation)) { DisposeLateResponse(sent); return new TReply(); } using HttpResponseMessage response = sent.GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumReplyBytes) return new TReply(); using Stream stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult(); using MemoryStream bytes = new MemoryStream(); byte[] buffer = new byte[256];
                while (true) { Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length, cancellation.Token); if (!WaitWithinBudget(read, started, cancellation)) return new TReply(); int count = read.GetAwaiter().GetResult(); if (count == 0) break; if (bytes.Length + count > MaximumReplyBytes) return new TReply(); bytes.Write(buffer, 0, count); }
                return JsonSerializer.Deserialize<TReply>(new UTF8Encoding(false, true).GetString(bytes.ToArray())) ?? new TReply();
            }
            catch { cancellation.Cancel(); return new TReply(); }
        }
        private static readonly double TicksPerMillisecond = 1000d / Stopwatch.Frequency;
        private bool WaitWithinBudget(Task task, long started, CancellationTokenSource cancellation)
        {
            double remain = _budget.TotalMilliseconds - (Stopwatch.GetTimestamp() - started) * TicksPerMillisecond;
            if (remain > 0 && task.Wait((int)Math.Ceiling(remain))) return true;
            cancellation.Cancel(); return false;
        }
        private static void DisposeLateResponse(Task<HttpResponseMessage> task)
        {
            task.ContinueWith(completed => { if (completed.Status == TaskStatus.RanToCompletion) completed.Result.Dispose(); }, TaskScheduler.Default);
        }
        private bool TryExpiry(long milliseconds, out DateTime expiry) { expiry = default; try { expiry = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime; DateTime now = UtcNowWithoutRollback(); return expiry > now && expiry - now <= TimeSpan.FromHours(1); } catch { return false; } }
        private DateTime UtcNowWithoutRollback()
        {
            lock (_clockGate)
            {
                DateTime now = _utcNow(); if (now.Kind != DateTimeKind.Utc) now = now.ToUniversalTime();
                if (now > _latestUtc) _latestUtc = now; return _latestUtc;
            }
        }
        private static ZoneOutboxIdentity Copy(ZoneOutboxIdentity value) => new ZoneOutboxIdentity(value.ZoneId, value.RuntimeGeneration, value.UserId, value.SessionEpoch, value.PlacementId);
        public void Dispose() { _http.Dispose(); }

        private sealed class RemoteLease : IZoneOutboxAuthoritativeLease
        {
            private readonly object _ioGate = new object(); private readonly ZoneOutboxLeaseClient _client; private readonly string _holder, _request; private readonly TimeSpan _ttl = TimeSpan.FromSeconds(30); private int _current = 1; private DateTime _expiry; private long _deadline;
            internal RemoteLease(ZoneOutboxLeaseClient client, string holder, string request, ZoneOutboxIdentity identity, ZoneOutboxOwnershipMode mode, long token, DateTime expiry) { _client = client; _holder = holder; _request = request; Identity = identity; Mode = mode; FencingToken = token; SetExpiry(expiry); }
            public ZoneOutboxIdentity Identity { get; } public ZoneOutboxOwnershipMode Mode { get; } public long FencingToken { get; }
            public bool IsCurrent { get { return Volatile.Read(ref _current) != 0 && Stopwatch.GetTimestamp() < Interlocked.Read(ref _deadline); } }
            public bool TryRefreshAndCapture(TimeSpan minimumRemaining, out ZoneOutboxLeaseProof proof)
            {
                proof = null; if (minimumRemaining < TimeSpan.Zero || minimumRemaining > TransportProofFloor) return false;
                lock (_ioGate)
                {
                    if (!IsCurrent) { Interlocked.Exchange(ref _current, 0); return false; }
                    // Capture under the same IO lock as earlier legitimate renewals. A late reply
                    // cannot extend a local lease whose old monotonic deadline already elapsed.
                    long requestDeadline = Interlocked.Read(ref _deadline);
                    if (Remaining() <= (minimumRemaining > RenewFloor ? minimumRemaining : RenewFloor))
                    {
                        LeaseReply renew = _client.SendLease("renew", _holder, _request, Identity, Mode, FencingToken, _ttl);
                        if (renew.Outcome != "Renewed" || renew.FencingToken != FencingToken || !_client.TryExpiry(renew.ExpiresUnixMilliseconds, out DateTime expiry) || Volatile.Read(ref _current) == 0 || Stopwatch.GetTimestamp() >= requestDeadline) { Interlocked.Exchange(ref _current, 0); return false; } SetExpiry(expiry);
                    }
                    else
                    {
                        LeaseValidationReply check = _client.SendCheck(_holder, _request, Identity, Mode, FencingToken, _expiry);
                        if (check.Outcome != "Valid" || check.FencingToken != FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture) || check.ExpiresUnixMilliseconds != new DateTimeOffset(_expiry).ToUnixTimeMilliseconds() || Volatile.Read(ref _current) == 0 || Stopwatch.GetTimestamp() >= requestDeadline) { Interlocked.Exchange(ref _current, 0); return false; }
                    }
                    if (!IsCurrent || Remaining() < minimumRemaining) return false; proof = new ZoneOutboxLeaseProof(Identity, Mode, FencingToken, _holder, _request, _expiry); return true;
                }
            }
            public void Dispose() { if (Interlocked.Exchange(ref _current, 0) == 0) return; lock (_ioGate) _client.SendLease("release", _holder, _request, Identity, Mode, FencingToken, _ttl); }
            private TimeSpan Remaining() { long remaining = Interlocked.Read(ref _deadline) - Stopwatch.GetTimestamp(); return remaining <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency); }
            private void SetExpiry(DateTime expiry) { _expiry = expiry; TimeSpan span = expiry - _client.UtcNowWithoutRollback(); if (span <= TimeSpan.Zero) { Interlocked.Exchange(ref _current, 0); Interlocked.Exchange(ref _deadline, 0); } else Interlocked.Exchange(ref _deadline, Stopwatch.GetTimestamp() + (long)(span.TotalSeconds * Stopwatch.Frequency)); }
        }
        private sealed class LeaseRequest { public string HolderId { get; set; } = ""; public string RequestId { get; set; } = ""; public string ZoneId { get; set; } = ""; public long RuntimeGeneration { get; set; } public string UserId { get; set; } = ""; public long SessionEpoch { get; set; } public string PlacementId { get; set; } = ""; public string Mode { get; set; } = ""; public long TtlMilliseconds { get; set; } }
        private sealed class LeaseValidationRequest { public string HolderId { get; set; } = ""; public string RequestId { get; set; } = ""; public string ZoneId { get; set; } = ""; public long RuntimeGeneration { get; set; } public string UserId { get; set; } = ""; public long SessionEpoch { get; set; } public string PlacementId { get; set; } = ""; public string Mode { get; set; } = ""; public string FencingToken { get; set; } = ""; public long ExpiresUnixMilliseconds { get; set; } }
        private sealed class LeaseReply { public string Outcome { get; set; } = ""; public long FencingToken { get; set; } public long ExpiresUnixMilliseconds { get; set; } }
        private sealed class LeaseValidationReply { public string Outcome { get; set; } = ""; public string FencingToken { get; set; } = ""; public long ExpiresUnixMilliseconds { get; set; } }
    }
}
