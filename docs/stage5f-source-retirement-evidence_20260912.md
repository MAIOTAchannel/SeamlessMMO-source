# Step 6A Zone source-retirement evidence

Independent Sol review approved the Zone primitive. Source commit `23cfa02d` is integrated as `0a89b014`. The implementation was escalated from Terra to Sol after repeated cleanup findings; a separate Sol performed the independent review. Gateway normal-close orchestration, Close/Switch emission, Transfer, Recovery, and final Release promotion are not included in this approval.

## Implemented boundary

The mirrored request, receipt and confirmation bind full C2, RetirementId, RetirementReason (`Close` or `Switch`), final sequence and stable ReceiptId. AdmissionPurpose is independent of the retirement reason. Unconfirmed obligations remain bounded by A; transport success does not acknowledge application completion. Confirmed-cache replay accepts exact repeated confirmation without leaking another retry obligation.

Physical retirement is fenced against later runtime work and executes once. Queued successful retirement survives worker-stop handling. Cleanup resolves permits, sender and lifecycle in order, then uses an opaque local-leave claim. Exceptions retain unfinished work. Sender reconstruction cannot leave an orphan after lifecycle removal. Local leave preserves the exact entity identity, including zero and valid negative composite IDs, and checks entity, join version and peer before mutation. A missing source entity never selects another entity's zero ID. Same-session admission is held until local leave completes; later legitimate admissions remain independent of receipt confirmation storage.

The existing entity-manager monotonic-allocation test now establishes and restores its required empty recycling-pool state. The original consecutive-ID assertion remains, and a separate nonconsecutive recycled-ID case checks uniqueness. Production allocation behavior is unchanged.

## Final verification

Evidence files reside outside the repository under `C:/Users/h2005/AppData/Local/Temp/`:

| Evidence | Result |
| --- | --- |
| `seamlessmmo-editmode-source-retire-sol-final4.xml` | 755 total, 753 passed, zero failed, two opt-in native tests ignored |
| `source-retire-final-p1-sol5.xml` | 17/17, including coordinator and frozen-ID cases |
| `source-retire-confirmed-replay-sol.xml` | 1/1, late confirmed receipt replay/reconfirmation |
| `source-retire-backend-parity-reason-sol/source-retire-backend-parity-reason-sol.trx` | 12/12 packet/parity tests |

The earlier 28/28 file `source-retire-p1-focused-sol4.xml` predates the final ownership and confirmed-replay changes and is not presented as final standalone coverage. The final full EditMode run includes all final cases. Independent review and the integrating agent parsed the final evidence rather than inferring success from a launcher exit. No owned Unity Editor remained at handoff.

After integration, `C:/Temp/persistence-completion/step6a-integrated-contracts.trx` passed 22/22 packet, mirror and Gateway event-runtime tests. The integrated Unity code matches the approved source commit exactly. Diff checks passed. The two preexisting ProjectSettings modifications remain outside the commit; no generated logs, credentials, or Library contents were added.
