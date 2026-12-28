using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using NUnit.Framework;
using Seamless.ZoneProgress;
using Zone.ZoneManager.V1;

[TestFixture]
public sealed class ZoneOutboxLeaseClientAndStorageTests
{
    private const string ActiveCredential = "active-credential-1234";
    private const string RecoveryCredential = "recovery-credential-1234";
    private string _directory;

    [SetUp] public void SetUp() { _directory = Path.Combine(Path.GetTempPath(), "SeamlessMMO", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_directory); }
    [TearDown] public void TearDown() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    [Test]
    public void ActualLeaseClient_CopiesIdentity_AndMalformedOrAmbiguousRenewalFailsClosed()
    {
        using (LeaseServer malformed = new LeaseServer(Reply.Acquired(44, DateTimeOffset.UtcNow.AddSeconds(1)), Reply.Raw("{")))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(malformed.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            ZoneOutboxIdentity source = Identity();
            IZoneOutboxOwnershipLease lease = client.Acquire(source, ZoneOutboxOwnershipMode.Active);
            Assert.That(lease.Identity, Is.Not.SameAs(source));
            Assert.That(lease.Identity.ZoneId, Is.EqualTo(source.ZoneId));
            Assert.That(lease.IsCurrent, Is.True);
            Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _), Is.False);
        }
        using (LeaseServer ambiguous = new LeaseServer(Reply.Acquired(45, DateTimeOffset.UtcNow.AddSeconds(1)), Reply.Status(500)))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(ambiguous.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            Assert.That(lease.IsCurrent, Is.True);
            Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _), Is.False);
        }
    }

    [Test]
    public void ActualLeaseClient_IsCurrentIsCachedAndProofRefreshUsesCheck()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddSeconds(30);
        using (LeaseServer server = new LeaseServer(Reply.Acquired(54, expiry), Reply.Raw("{\"Outcome\":\"Valid\",\"FencingToken\":\"54\",\"ExpiresUnixMilliseconds\":" + expiry.ToUnixTimeMilliseconds() + "}")))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(server.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            Assert.That(lease.IsCurrent, Is.True); Assert.That(lease.IsCurrent, Is.True); Assert.That(server.Requests.Count, Is.EqualTo(1));
            Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(11), out ZoneOutboxLeaseProof proof), Is.True);
            Assert.That(server.Requests.Count, Is.EqualTo(2)); Assert.That(proof.FencingToken, Is.EqualTo(54)); Assert.That(new DateTimeOffset(proof.ExpiresUtc).ToUnixTimeMilliseconds(), Is.EqualTo(expiry.ToUnixTimeMilliseconds()));
        }
    }

    [Test]
    public void ProductionLease_ProofCheckKeepsExpiry_AndSuccessfulRenewPreservesTheFullTupleWhileOnlyUpdatingExpiry()
    {
        DateTimeOffset checkedExpiry = DateTimeOffset.UtcNow.AddMinutes(1), oldExpiry = DateTimeOffset.UtcNow.AddSeconds(1), renewedExpiry = DateTimeOffset.UtcNow.AddMinutes(1);
        string checkedValid = "{\"Outcome\":\"Valid\",\"FencingToken\":\"71\",\"ExpiresUnixMilliseconds\":" + checkedExpiry.ToUnixTimeMilliseconds() + "}";
        using (LeaseServer server = new LeaseServer(Reply.Acquired(71, checkedExpiry), Reply.Raw(checkedValid), Reply.Released(), Reply.Acquired(72, oldExpiry), Reply.Renewed(72, renewedExpiry), Reply.Released()))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(server.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            IZoneOutboxAuthoritativeLease checkedLease = (IZoneOutboxAuthoritativeLease)client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            Assert.That(checkedLease.TryRefreshAndCapture(TimeSpan.FromSeconds(11), out ZoneOutboxLeaseProof checkedProof), Is.True);
            Assert.That(new DateTimeOffset(checkedProof.ExpiresUtc).ToUnixTimeMilliseconds(), Is.EqualTo(checkedExpiry.ToUnixTimeMilliseconds())); Assert.That(server.Requests[1].Path, Does.EndWith("/check")); checkedLease.Dispose();
            IZoneOutboxAuthoritativeLease renewedLease = (IZoneOutboxAuthoritativeLease)client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            Assert.That(renewedLease.TryRefreshAndCapture(TimeSpan.FromSeconds(5), out ZoneOutboxLeaseProof renewedProof), Is.True);
            RecordedRequest acquire = server.Requests[3], renew = server.Requests[4];
            Assert.That(renew.Path, Does.EndWith("/renew")); Assert.That(renew.Headers["X-Zone-Outbox-Fencing-Token"], Is.EqualTo("72"));
            Assert.That(renew.Json["HolderId"], Is.EqualTo(acquire.Json["HolderId"])); Assert.That(renew.Json["RequestId"], Is.EqualTo(acquire.Json["RequestId"])); Assert.That(renew.Json["ZoneId"], Is.EqualTo(acquire.Json["ZoneId"])); Assert.That(renew.Json["RuntimeGeneration"], Is.EqualTo(acquire.Json["RuntimeGeneration"])); Assert.That(renew.Json["UserId"], Is.EqualTo(acquire.Json["UserId"])); Assert.That(renew.Json["SessionEpoch"], Is.EqualTo(acquire.Json["SessionEpoch"])); Assert.That(renew.Json["PlacementId"], Is.EqualTo(acquire.Json["PlacementId"])); Assert.That(renew.Json["Mode"], Is.EqualTo(acquire.Json["Mode"]));
            Assert.That(renewedProof.HolderId, Is.EqualTo(acquire.Json["HolderId"])); Assert.That(renewedProof.RequestId, Is.EqualTo(acquire.Json["RequestId"])); Assert.That(renewedProof.Identity.ZoneId, Is.EqualTo(acquire.Json["ZoneId"])); Assert.That(renewedProof.Identity.RuntimeGeneration.ToString(), Is.EqualTo(acquire.Json["RuntimeGeneration"])); Assert.That(renewedProof.Identity.UserId, Is.EqualTo(acquire.Json["UserId"])); Assert.That(renewedProof.Identity.SessionEpoch.ToString(), Is.EqualTo(acquire.Json["SessionEpoch"])); Assert.That(renewedProof.Identity.PlacementId, Is.EqualTo(acquire.Json["PlacementId"])); Assert.That(renewedProof.Mode.ToString(), Is.EqualTo(acquire.Json["Mode"])); Assert.That(renewedProof.FencingToken, Is.EqualTo(72)); Assert.That(new DateTimeOffset(renewedProof.ExpiresUtc).ToUnixTimeMilliseconds(), Is.EqualTo(renewedExpiry.ToUnixTimeMilliseconds())); Assert.That(renewedProof.ExpiresUtc, Is.Not.EqualTo(oldExpiry.UtcDateTime)); renewedLease.Dispose();
        }
    }

    [Test]
    public void LeaseClient_EnforcesFiveSecondBudgetAndElevenSecondProofBounds()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddMinutes(1);
        string valid = "{\"Outcome\":\"Valid\",\"FencingToken\":\"74\",\"ExpiresUnixMilliseconds\":" + expiry.ToUnixTimeMilliseconds() + "}";
        using (LeaseServer server = new LeaseServer(Reply.Acquired(74, expiry), Reply.Raw(valid), Reply.Raw(valid), Reply.Released()))
        {
            Assert.Throws<ArgumentException>(() => new ZoneOutboxLeaseClient(server.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(5) + TimeSpan.FromTicks(1)));
            using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(server.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(5)))
            {
                IZoneOutboxAuthoritativeLease lease = (IZoneOutboxAuthoritativeLease)client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active); int requests = server.Requests.Count;
                Assert.That(lease.TryRefreshAndCapture(TimeSpan.FromSeconds(11) + TimeSpan.FromTicks(1), out _), Is.False); Assert.That(server.Requests.Count, Is.EqualTo(requests));
                Assert.That(lease.TryRefreshAndCapture(TimeSpan.FromSeconds(5), out ZoneOutboxLeaseProof normalProof), Is.True); Assert.That(normalProof, Is.Not.Null);
                Assert.That(lease.TryRefreshAndCapture(TimeSpan.FromSeconds(11), out ZoneOutboxLeaseProof transportProof), Is.True); Assert.That(transportProof, Is.Not.Null); Assert.That(new DateTimeOffset(transportProof.ExpiresUtc).ToUnixTimeMilliseconds(), Is.EqualTo(expiry.ToUnixTimeMilliseconds())); lease.Dispose();
            }
        }
    }

    [Test]
    public void ActualLeaseClient_IsCurrentDoesNotWaitForBlockingAuthorityHttp()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddSeconds(30);
        string valid = "{\"Outcome\":\"Valid\",\"FencingToken\":\"55\",\"ExpiresUnixMilliseconds\":" + expiry.ToUnixTimeMilliseconds() + "}";
        using (LeaseServer server = new LeaseServer(Reply.Acquired(55, expiry), Reply.Delayed(1500, Reply.Raw(valid))))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(server.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(2)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active); IZoneOutboxAuthoritativeLease authority = (IZoneOutboxAuthoritativeLease)lease;
            Thread refresh = new Thread(() => authority.TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _)); refresh.Start();
            DateTime until = DateTime.UtcNow.AddSeconds(2); while (server.Requests.Count < 2 && DateTime.UtcNow < until) Thread.Sleep(5); Assert.That(server.Requests.Count, Is.EqualTo(2));
            Stopwatch watch = Stopwatch.StartNew(); Assert.That(lease.IsCurrent, Is.True); watch.Stop(); Assert.That(watch.ElapsedMilliseconds, Is.LessThan(100));
            Assert.That(refresh.Join(2500), Is.True);
        }
    }

    [Test]
    public void ProductionLease_BlockedWorkerCheckDoesNotBlockRuntimeMainAdmissionOrDrain()
    {
        DateTimeOffset expiry = DateTimeOffset.UtcNow.AddSeconds(30); string valid = "{\"Outcome\":\"Valid\",\"FencingToken\":\"56\",\"ExpiresUnixMilliseconds\":" + expiry.ToUnixTimeMilliseconds() + "}";
        Reply[] replies = new Reply[11]; replies[0] = Reply.Acquired(56, expiry); replies[1] = Reply.Raw(valid); replies[2] = Reply.Raw(valid); replies[3] = Reply.Raw(valid); replies[4] = Reply.Delayed(1500, Reply.Raw(valid)); for (int i = 5; i < replies.Length; i++) replies[i] = Reply.Raw(i == replies.Length - 1 ? "{\"Outcome\":\"Released\"}" : valid);
        using (LeaseServer server = new LeaseServer(replies))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(server.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(2)))
        {
            ZoneOutboxIdentity identity = Identity(); ZoneOutboxLimits limits = new ZoneOutboxLimits(4, 4096, TimeSpan.FromMinutes(1), 32768); string path = Path.Combine(_directory, "production-main-boundary.outbox"); ZonePlacementOutboxRuntime runtime = new ZonePlacementOutboxRuntime(client, 1, 2, 4096);
            List<ZonePlacementOutboxCompletion> opened = new List<ZonePlacementOutboxCompletion>(); Assert.That(runtime.TryOpen(identity, limits, path, ZonePlacementOpenMode.CreateNew, ZoneOutboxOwnershipMode.Active, c => opened.Add(c)), Is.True); DrainRuntime(runtime, () => opened.Count == 1); Assert.That(opened[0].Kind, Is.EqualTo(ZonePlacementOutboxCompletionKind.OpenSucceeded));
            Assert.That(runtime.TryReadOldestPending(identity.PlacementId), Is.True); DateTime until = DateTime.UtcNow.AddSeconds(2); while (server.Requests.Count < 5 && DateTime.UtcNow < until) Thread.Sleep(5); Assert.That(server.Requests.Count, Is.EqualTo(5));
            Stopwatch watch = Stopwatch.StartNew(); Assert.That(runtime.TrySubmitEvent(identity.PlacementId, ZoneEventDraft.EnemyKilled("cached"), DateTime.UtcNow), Is.True); Assert.That(runtime.TryReadOldestPending(identity.PlacementId), Is.False); runtime.DrainCompletions(); watch.Stop(); Assert.That(watch.ElapsedMilliseconds, Is.LessThan(100)); Assert.That(server.Requests.Count, Is.EqualTo(5));
            DrainRuntime(runtime, () => runtime.OutstandingTicketCount == 0); runtime.RequestShutdown(); DrainRuntime(runtime, () => runtime.ShutdownReady); runtime.CompleteShutdown();
        }
    }

    [Test]
    public void ActualLeaseClient_TimedOutRenewalFailsClosed_AndDisposeUsesExactCasTuple()
    {
        using (LeaseServer timeout = new LeaseServer(Reply.Acquired(46, DateTimeOffset.UtcNow.AddSeconds(1)), Reply.Delayed(1500, Reply.Renewed(46, DateTimeOffset.UtcNow.AddMinutes(1)))))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(timeout.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromMilliseconds(100)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            Assert.That(lease.IsCurrent, Is.True);
            Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _), Is.False);
        }

        using (LeaseServer release = new LeaseServer(Reply.Acquired(47, DateTimeOffset.UtcNow.AddMinutes(1)), Reply.Released()))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(release.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Recovery);
            lease.Dispose();
            lease.Dispose();
            Assert.That(release.Requests.Count, Is.EqualTo(2));
            RecordedRequest acquire = release.Requests[0]; RecordedRequest dispose = release.Requests[1];
            Assert.That(dispose.Path, Does.EndWith("/release"));
            Assert.That(dispose.Headers["X-Zone-Outbox-Fencing-Token"], Is.EqualTo("47"));
            Assert.That(dispose.Json["HolderId"], Is.EqualTo(acquire.Json["HolderId"]));
            Assert.That(dispose.Json["RequestId"], Is.EqualTo(acquire.Json["RequestId"]));
            Assert.That(dispose.Json["Mode"], Is.EqualTo("Recovery"));
            Assert.That(dispose.Headers["X-Zone-Outbox-Lease-Credential"], Is.EqualTo(RecoveryCredential));
        }
    }

    [Test]
    public void ActualLeaseClient_ContactsAuthorityAfterImmediateRecoveryFenceAndUtcRollback()
    {
        using (LeaseServer fenced = new LeaseServer(Reply.Acquired(48, DateTimeOffset.UtcNow.AddMinutes(1)), Reply.Json("Fenced", 0, DateTimeOffset.UnixEpoch)))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(fenced.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Recovery);
            Assert.That(lease.IsCurrent, Is.True);
            Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _), Is.False);
            Assert.That(fenced.Requests.Count, Is.EqualTo(2));
        }

        DateTime clock = DateTime.UtcNow;
        using (LeaseServer rollback = new LeaseServer(Reply.Acquired(49, new DateTimeOffset(clock.AddMinutes(1))), Reply.Json("Fenced", 0, DateTimeOffset.UnixEpoch)))
        using (ZoneOutboxLeaseClient client = CreateClient(rollback.Address, () => clock))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            clock = clock.AddHours(-1);
            Assert.That(lease.IsCurrent, Is.True);
            Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _), Is.False);
            Assert.That(rollback.Requests.Count, Is.EqualTo(2));
        }
    }

    [Test]
    public void ActualLeaseClient_RejectsPastAndUnrepresentableExpiryAndRedirectOrOversizedResponses()
    {
        using (LeaseServer past = new LeaseServer(Reply.Acquired(50, DateTimeOffset.UtcNow.AddSeconds(1)), Reply.Json("Renewed", 50, DateTimeOffset.FromUnixTimeMilliseconds(1))))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(past.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            Assert.That(lease.IsCurrent, Is.True);
            Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _), Is.False);
        }
        using (LeaseServer max = new LeaseServer(Reply.Acquired(51, DateTimeOffset.UtcNow.AddSeconds(1)), Reply.Json("Renewed", 51, long.MaxValue)))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(max.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            IZoneOutboxOwnershipLease lease = client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active);
            Assert.DoesNotThrow(() => { Assert.That(lease.IsCurrent, Is.True); Assert.That(((IZoneOutboxAuthoritativeLease)lease).TryRefreshAndCapture(TimeSpan.FromSeconds(5), out _), Is.False); });
        }

        using (LeaseServer redirectTarget = new LeaseServer(Reply.Status(200)))
        using (LeaseServer redirect = new LeaseServer(Reply.Redirect(redirectTarget.Address)))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(redirect.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
        {
            Assert.Throws<InvalidOperationException>(() => client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active));
            Thread.Sleep(100);
            Assert.That(redirectTarget.Requests.Count, Is.EqualTo(0));
        }

        using (LeaseServer allowed = new LeaseServer(Reply.Raw(PaddedReply("Acquired", 52, DateTimeOffset.UtcNow.AddMinutes(1), 1024))))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(allowed.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
            Assert.That(client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active).FencingToken, Is.EqualTo(52));
        using (LeaseServer knownOversize = new LeaseServer(Reply.Raw(PaddedReply("Acquired", 53, DateTimeOffset.UtcNow.AddMinutes(1), 1025))))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(knownOversize.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1)))
            Assert.Throws<InvalidOperationException>(() => client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active));
        using (LeaseServer chunkedOversize = new LeaseServer(Reply.Chunked(new string(' ', 1025), "x", 1200)))
        using (ZoneOutboxLeaseClient client = new ZoneOutboxLeaseClient(chunkedOversize.Address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(2)))
        {
            Assert.Throws<InvalidOperationException>(() => client.Acquire(Identity(), ZoneOutboxOwnershipMode.Active));
        }
    }

    [Test]
    public void StorageLocator_IsExplicitDeterministicDistinctAndLeavesNoFallbackOrLockGap()
    {
        string previous = Environment.GetEnvironmentVariable(ZoneOutboxStorageLocator.StorageRootEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(ZoneOutboxStorageLocator.StorageRootEnvironmentVariable, null);
            Assert.Throws<InvalidOperationException>(() => new ZoneOutboxStorageLocator());
            Assert.Throws<InvalidOperationException>(() => new ZoneOutboxStorageLocator("relative-outbox-root"));

            ZoneOutboxStorageLocator locator = new ZoneOutboxStorageLocator(_directory);
            ZoneOutboxIdentity first = Identity();
            ZoneOutboxIdentity other = new ZoneOutboxIdentity("zone-a", 8, "user-a", 3, first.PlacementId);
            string path = locator.GetPath(first);
            Assert.That(locator.GetPath(first), Is.EqualTo(path));
            Assert.That(locator.GetPath(other), Is.Not.EqualTo(path));
            Assert.That(Path.GetDirectoryName(path), Is.EqualTo(locator.StorageRoot));
            Assert.That(Path.GetFileNameWithoutExtension(path), Does.Match("^[0-9a-f]{64}$"));
            locator.Probe();
            Assert.That(Directory.GetFiles(_directory, ".zone-outbox-probe-*"), Is.Empty);

            string volumeRoot = Path.GetPathRoot(_directory);
            ZoneOutboxStorageLocator rootLocator = new ZoneOutboxStorageLocator(volumeRoot);
            string rootPath = rootLocator.GetPath(first);
            Assert.That(rootLocator.StorageRoot, Is.EqualTo(Path.GetFullPath(volumeRoot)));
            Assert.That(Path.IsPathFullyQualified(rootLocator.StorageRoot), Is.True);
            Assert.That(Path.GetDirectoryName(rootPath), Is.EqualTo(rootLocator.StorageRoot));

            ZoneOutboxLimits limits = new ZoneOutboxLimits(2, 4096, TimeSpan.FromMinutes(1), 16384);
            using (ZoneDurableOutbox durable = ZoneDurableOutbox.CreateNew(path, first, limits, new CurrentLease(first)))
            {
                Assert.That(new FileInfo(path).Length, Is.GreaterThan(0));
                Assert.Throws<IOException>(() => ZoneDurableOutbox.OpenExisting(path, first, limits, new CurrentLease(first)));
            }
            Assert.That(new FileInfo(path).Length, Is.GreaterThan(0));
        }
        finally { Environment.SetEnvironmentVariable(ZoneOutboxStorageLocator.StorageRootEnvironmentVariable, previous); }
    }

    [Test]
    public void Registrar_ClearThenRegister_ReplacesGenerationDirectly()
    {
        UnityEngine.GameObject gameObject = new UnityEngine.GameObject("registrar-lease-test");
        try
        {
            ZoneManagerRegistrar registrar = gameObject.AddComponent<ZoneManagerRegistrar>();
            Invoke(registrar, "ApplyRegistration", new RegisterReply { Success = true, ZoneId = "first", ZoneGeneration = 12 });
            Assert.That(registrar.ZoneId, Is.EqualTo("first")); Assert.That(registrar.ZoneGeneration, Is.EqualTo(12));
            Invoke(registrar, "ClearRegistration");
            Assert.That(registrar.ZoneId, Is.Null); Assert.That(registrar.ZoneGeneration, Is.EqualTo(0));
            Invoke(registrar, "ApplyRegistration", new RegisterReply { Success = true, ZoneId = "second", ZoneGeneration = 13 });
            Assert.That(registrar.ZoneId, Is.EqualTo("second")); Assert.That(registrar.ZoneGeneration, Is.EqualTo(13));
            var status = (UpdateStatusRequest)InvokeResult(registrar, "BuildStatusRequest", 17);
            Assert.That(status.PlayerCount, Is.EqualTo(17));
            Assert.That(status.ZoneGeneration, Is.EqualTo(13));
        }
        finally { UnityEngine.Object.DestroyImmediate(gameObject); }
    }

    private static void Invoke(object target, string name, params object[] args)
    {
        MethodInfo method = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, name + " must be an explicit registrar state transition.");
        method.Invoke(target, args);
    }

    private static object InvokeResult(object target, string name, params object[] args)
    {
        MethodInfo method = target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(method, Is.Not.Null, name + " must be an explicit registrar state transition.");
        return method.Invoke(target, args);
    }

    private static ZoneOutboxIdentity Identity() => new ZoneOutboxIdentity("zone-a", 7, "user-a", 3, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static void DrainRuntime(ZonePlacementOutboxRuntime runtime, Func<bool> done) { DateTime until = DateTime.UtcNow.AddSeconds(5); while (!done() && DateTime.UtcNow < until) { runtime.DrainCompletions(); Thread.Sleep(5); } runtime.DrainCompletions(); Assert.That(done(), Is.True); }
    private static ZoneOutboxLeaseClient CreateClient(string address, Func<DateTime> utcNow)
    {
        ConstructorInfo constructor = typeof(ZoneOutboxLeaseClient).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(string), typeof(string), typeof(string), typeof(TimeSpan), typeof(Func<DateTime>) }, null);
        Assert.That(constructor, Is.Not.Null, "A non-public clock seam is required for the rollback boundary test.");
        return (ZoneOutboxLeaseClient)constructor.Invoke(new object[] { address, ActiveCredential, RecoveryCredential, TimeSpan.FromSeconds(1), utcNow });
    }
    private static string PaddedReply(string outcome, long token, DateTimeOffset expiry, int bytes)
    {
        string json = "{\"Outcome\":\"" + outcome + "\",\"FencingToken\":" + token + ",\"ExpiresUnixMilliseconds\":" + expiry.ToUnixTimeMilliseconds() + "}";
        return json + new string(' ', bytes - Encoding.UTF8.GetByteCount(json));
    }

    private sealed class CurrentLease : IZoneOutboxOwnershipLease
    {
        public CurrentLease(ZoneOutboxIdentity identity) { Identity = identity; }
        public ZoneOutboxIdentity Identity { get; private set; }
        public ZoneOutboxOwnershipMode Mode { get { return ZoneOutboxOwnershipMode.Active; } }
        public long FencingToken { get { return 1; } }
        public bool IsCurrent { get; private set; } = true;
        public void Dispose() { IsCurrent = false; }
    }

    private sealed class LeaseServer : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly Queue<Reply> _replies;
        private readonly Thread _thread;
        internal readonly List<RecordedRequest> Requests = new List<RecordedRequest>();
        internal LeaseServer(params Reply[] replies)
        {
            _replies = new Queue<Reply>(replies);
            TcpListener port = new TcpListener(IPAddress.Loopback, 0);
            try { port.Start(); Address = "http://127.0.0.1:" + ((IPEndPoint)port.LocalEndpoint).Port + "/"; }
            finally { port.Stop(); }
            _listener.Prefixes.Add(Address); _listener.Start(); _thread = new Thread(Run) { IsBackground = true }; _thread.Start();
        }
        internal string Address { get; private set; }
        private void Run()
        {
            try
            {
                while (_replies.Count != 0)
                {
                    HttpListenerContext context = _listener.GetContext();
                    string body; using (StreamReader reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding)) body = reader.ReadToEnd();
                    Dictionary<string, string> json = ParseJson(body);
                    Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string key in context.Request.Headers.AllKeys) headers[key] = context.Request.Headers[key];
                    lock (Requests) Requests.Add(new RecordedRequest(context.Request.RawUrl, headers, json));
                    Reply reply = _replies.Dequeue(); if (reply.DelayMilliseconds > 0) Thread.Sleep(reply.DelayMilliseconds);
                    context.Response.StatusCode = reply.StatusCode;
                    if (reply.RedirectLocation != null) context.Response.RedirectLocation = reply.RedirectLocation;
                    if (reply.ChunkedResponse) { context.Response.SendChunked = true; Write(context.Response.OutputStream, reply.Body); context.Response.OutputStream.Flush(); if (reply.DelayMilliseconds > 0) Thread.Sleep(reply.DelayMilliseconds); Write(context.Response.OutputStream, reply.TrailingBody); }
                    else { byte[] bytes = Encoding.UTF8.GetBytes(reply.Body); context.Response.ContentLength64 = bytes.Length; context.Response.OutputStream.Write(bytes, 0, bytes.Length); }
                    context.Response.Close();
                }
            }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
        }
        private static void Write(Stream stream, string value) { byte[] bytes = Encoding.UTF8.GetBytes(value); stream.Write(bytes, 0, bytes.Length); }
        private static Dictionary<string, string> ParseJson(string json)
        {
            string[] names = { "HolderId", "RequestId", "ZoneId", "RuntimeGeneration", "UserId", "SessionEpoch", "PlacementId", "Mode", "TtlMilliseconds" };
            Dictionary<string, string> values = new Dictionary<string, string>();
            for (int i = 0; i < names.Length; i++)
            {
                string marker = "\"" + names[i] + "\":";
                int start = json.IndexOf(marker, StringComparison.Ordinal);
                if (start < 0) continue;
                start += marker.Length;
                bool quoted = start < json.Length && json[start] == '\"';
                if (quoted) start++;
                int end = quoted ? json.IndexOf('\"', start) : json.IndexOfAny(new[] { ',', '}' }, start);
                if (end < 0) end = json.Length;
                values[names[i]] = json.Substring(start, end - start);
            }
            return values;
        }
        public void Dispose() { _listener.Close(); _thread.Join(2000); }
    }

    private sealed class RecordedRequest
    {
        internal RecordedRequest(string path, Dictionary<string, string> headers, Dictionary<string, string> json) { Path = path; Headers = headers; Json = json; }
        internal string Path; internal Dictionary<string, string> Headers; internal Dictionary<string, string> Json;
    }
    private sealed class Reply
    {
        internal int StatusCode; internal string Body; internal int DelayMilliseconds;
        internal bool ChunkedResponse; internal string TrailingBody; internal string RedirectLocation;
        private Reply(int statusCode, string body, int delayMilliseconds = 0) { StatusCode = statusCode; Body = body; DelayMilliseconds = delayMilliseconds; TrailingBody = string.Empty; }
        internal static Reply Acquired(long token, DateTimeOffset expiry) { return Json("Acquired", token, expiry); }
        internal static Reply Renewed(long token, DateTimeOffset expiry) { return Json("Renewed", token, expiry); }
        internal static Reply Released() { return Json("Released", 0, DateTimeOffset.UnixEpoch); }
        internal static Reply Status(int status) { return new Reply(status, ""); }
        internal static Reply Raw(string body) { return new Reply(200, body); }
        internal static Reply Redirect(string location) { Reply reply = new Reply(302, string.Empty); reply.RedirectLocation = location; return reply; }
        internal static Reply Chunked(string body, string trailing, int delayMilliseconds) { Reply reply = new Reply(200, body, delayMilliseconds); reply.ChunkedResponse = true; reply.TrailingBody = trailing; return reply; }
        internal static Reply Delayed(int milliseconds, Reply reply) { return new Reply(reply.StatusCode, reply.Body, milliseconds); }
        internal static Reply Json(string outcome, long token, DateTimeOffset expiry) { return new Reply(200, "{\"Outcome\":\"" + outcome + "\",\"FencingToken\":" + token + ",\"ExpiresUnixMilliseconds\":" + expiry.ToUnixTimeMilliseconds() + "}"); }
        internal static Reply Json(string outcome, long token, long expiry) { return new Reply(200, "{\"Outcome\":\"" + outcome + "\",\"FencingToken\":" + token + ",\"ExpiresUnixMilliseconds\":" + expiry + "}"); }
    }
}
