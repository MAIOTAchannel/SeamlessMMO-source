using System;
using System.Collections.Generic;
using System.Threading;

namespace Seamless.ZoneProgress
{
    /// <summary>One worker can be shared by runtimes. Jobs are FIFO per runtime/identity and fair between keys.</summary>
    public sealed class ZoneProgressPersistenceWorker : IDisposable
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, Queue<Action>> _queues = new Dictionary<string, Queue<Action>>(StringComparer.Ordinal);
        private readonly Queue<string> _ready = new Queue<string>();
        private readonly List<IClient> _clients = new List<IClient>();
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly Thread _thread;
        private readonly int _maximumQueueSlots;
        private readonly Dictionary<long, Reservation> _reservations = new Dictionary<long, Reservation>();
        private int _queuedSlots, _reservedSlots;
        private long _reservationToken;
        private bool _accepting = true;
        private bool _stopRequested;
        private bool _disposed;
        private Exception _fatal;

        internal interface IClient { void WorkerFatal(Exception error); void WorkerStopped(); }
        public event Action<Exception> Fatal;

        internal sealed class Reservation
        {
            internal Reservation(ZoneProgressPersistenceWorker owner, long token, string runtimeId, string identityKey) { Owner = owner; Token = token; RuntimeId = runtimeId; IdentityKey = identityKey; }
            internal readonly ZoneProgressPersistenceWorker Owner; internal readonly long Token; internal readonly string RuntimeId; internal readonly string IdentityKey;
        }

        public ZoneProgressPersistenceWorker(string name = "ZoneProgressPersistence") : this(int.MaxValue, name) { }
        public ZoneProgressPersistenceWorker(int maximumQueueSlots, string name = "ZoneProgressPersistence")
        {
            if (maximumQueueSlots <= 0) throw new ArgumentOutOfRangeException(nameof(maximumQueueSlots));
            _maximumQueueSlots = maximumQueueSlots;
            _thread = new Thread(Run) { IsBackground = true, Name = name };
            _thread.Start();
        }

        internal bool Register(IClient client)
        {
            lock (_gate) { if (!_accepting || _disposed) return false; _clients.Add(client); return true; }
        }
        internal void Unregister(IClient client) { lock (_gate) { _clients.Remove(client); } }
        public bool IsAccepting { get { lock (_gate) return _accepting && !_disposed; } }
        public bool IsStopped { get; private set; }
        public int ThreadId { get; private set; }
        public Exception FatalException { get { lock (_gate) return _fatal; } }
        internal int QueuedSlotCount { get { lock (_gate) return _queuedSlots; } }
        internal int ReservedSlotCount { get { lock (_gate) return _reservedSlots; } }

        public bool TryEnqueue(string runtimeId, string identityKey, Action job)
        {
            if (runtimeId == null || identityKey == null || job == null) throw new ArgumentNullException(runtimeId == null ? nameof(runtimeId) : identityKey == null ? nameof(identityKey) : nameof(job));
            string key = runtimeId + "\u001f" + identityKey;
            lock (_gate)
            {
                if (!_accepting || _disposed || _queuedSlots + _reservedSlots >= _maximumQueueSlots) return false;
                Queue<Action> queue;
                if (!_queues.TryGetValue(key, out queue)) { queue = new Queue<Action>(); _queues.Add(key, queue); _ready.Enqueue(key); }
                queue.Enqueue(job); _queuedSlots++; _wake.Set(); return true;
            }
        }
        internal bool TryReserve(string runtimeId, string identityKey, out Reservation reservation)
        {
            reservation = null; if (runtimeId == null || identityKey == null) throw new ArgumentNullException(runtimeId == null ? nameof(runtimeId) : nameof(identityKey));
            lock (_gate)
            {
                if (!_accepting || _disposed || _queuedSlots + _reservedSlots >= _maximumQueueSlots) return false;
                long token = ++_reservationToken; reservation = new Reservation(this, token, runtimeId, identityKey); _reservations.Add(token, reservation); _reservedSlots++; return true;
            }
        }
        internal bool TryEnqueueReserved(Reservation reservation, Action job)
        {
            if (reservation == null || job == null) throw new ArgumentNullException(reservation == null ? nameof(reservation) : nameof(job));
            lock (_gate)
            {
                if (reservation.Owner != this || !_reservations.Remove(reservation.Token)) return false;
                _reservedSlots--; if (!_accepting || _disposed) return false;
                string key = reservation.RuntimeId + "\u001f" + reservation.IdentityKey; Queue<Action> queue;
                if (!_queues.TryGetValue(key, out queue)) { queue = new Queue<Action>(); _queues.Add(key, queue); _ready.Enqueue(key); }
                queue.Enqueue(job); _queuedSlots++; _wake.Set(); return true;
            }
        }
        internal void InvalidateReservation(Reservation reservation)
        {
            if (reservation == null || reservation.Owner != this) return;
            lock (_gate) { if (_reservations.Remove(reservation.Token)) _reservedSlots--; }
        }
        public bool TryEnqueue(string identityKey, Action job) { return TryEnqueue("direct", identityKey, job); }

        public void RequestStop() { lock (_gate) { _accepting = false; _stopRequested = true; _wake.Set(); } }

        private void Run()
        {
            ThreadId = Thread.CurrentThread.ManagedThreadId;
            try
            {
                while (true)
                {
                    Action job = null;
                    lock (_gate)
                    {
                        if (_ready.Count != 0)
                        {
                            string key = _ready.Dequeue(); Queue<Action> queue = _queues[key]; job = queue.Dequeue(); _queuedSlots--;
                            if (queue.Count == 0) _queues.Remove(key); else _ready.Enqueue(key);
                        }
                        else if (_stopRequested) return;
                    }
                    if (job == null) { _wake.WaitOne(); continue; }
                    try { job(); }
                    catch (Exception error)
                    {
                        List<IClient> clients;
                        lock (_gate)
                        {
                            if (_fatal == null) _fatal = error;
                            _accepting = false; _stopRequested = true; _queues.Clear(); _ready.Clear(); _queuedSlots = 0; clients = new List<IClient>(_clients);
                        }
                        foreach (IClient client in clients) client.WorkerFatal(error);
                        Action<Exception> fatal = Fatal; if (fatal != null) fatal(error);
                    }
                }
            }
            finally
            {
                List<IClient> clients;
                lock (_gate) { IsStopped = true; _accepting = false; clients = new List<IClient>(_clients); }
                foreach (IClient client in clients) client.WorkerStopped();
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            RequestStop(); _thread.Join(); _wake.Dispose(); _disposed = true;
        }
    }
}
