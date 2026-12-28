# Stage 5F placement HTTP slice

The canonical Progress API exposes `prepare`, `activate`, `close`, `switch`, and prepared-placement cancellation beneath `/api/progress/placements`.

Each request carries the complete current consumer tuple. A request first locks the user and current consumer row in the same database transaction; a stale owner therefore receives `ConsumerSuperseded` before any placement mutation. Switch requires byte-for-byte equality for the shared consumer tuple and changes the source seal and destination activation atomically.

The Gateway attaches its registry assertion as `X-Progress-Zone-Id`. Switch also attaches `X-Progress-Destination-Zone-Id`. The Progress API requires the headers to exactly match the corresponding request zones before invoking the service. These headers are Gateway assertions, not Zone credentials.

The Gateway client freezes placement DTOs before queueing, applies the existing bounded HTTP transport, and never retries. A timeout remains unknown to the caller; retrying the same frozen idempotency key converges through the server's placement replay behavior.
