# Stage 5F runtime reservation ticket

This slice adds the runtime and persistence-worker admission primitive only. It does not wire gameplay, lifecycle, sender, host, coordinator, packets, or backend code.

`TryReserveEvent` freezes the immutable draft, UTC instant, exact placement, and the placeholder-derived payload, enqueue, and acknowledgement sizes. It atomically holds one runtime data budget and one worker queue slot while the outbox holds its existing reservation. UUID allocation, event sequence allocation, final encoding, and append stay exclusively in `ZoneDurableOutbox.CommitReserved`.

Tickets have no public constructor or mutable data. Their issuing runtime alone may commit or cancel them once. Commit and cancel convert the held worker slot into a worker job without a second capacity check. Cancellation releases the outbox, runtime, and worker reservations without consuming a UUID or sequence.

Runtime-owned workers use `D + 2A + 1` slots: data work `D`, control/open work `A`, one fault cleanup per placement `A`, and one shutdown marker. The legacy worker constructor remains explicitly unbounded for compatibility; shared workers may select a finite capacity explicitly.

Shutdown fences new reservations. A ticket obtained before the fence can still commit or cancel. Frame-driven completion pumping uses a monotonic five-second boundary and faults only tickets that have never transferred to a worker job; jobs already transferred for commit or cancel retain their existing durable or fatal completion path. A worker fatal or stop faults unresolved reservations rather than treating them as successful cancellation.
