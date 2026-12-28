# Stage 5F Step 8A retained Gather permit recovery evidence

This evidence covers the bounded Step 8A implementation only. It recovers an unresolved Gather permit when the same Zone process still owns the exact active lifecycle and permit. It does not claim Zone process recovery, lifecycle Close/Switch recovery, or a new gameplay admission.

## Implemented boundary

- Progress registration returns only an exact, unambiguous Active placement hint while holding the existing user transaction lock. Prepared, multiple, malformed, or inconsistent placement state fails closed without committing the new consumer claim.
- The recovery query requires the same authentication and session epoch, a strictly newer current consumer, the exact Active placement subset, and the original Gather identity/hash. It reads the recorded result and performs no business mutation or sequence allocation.
- Gateway recovery state is bounded once per source/target pair by per-Zone `A` and global `Z*A`. It keeps original source authority separate from the current consumer and uses opaque, one-shot control and projection leases with source/target version fencing.
- Gateway uses a control-only connection discovered from current topology. It does not create an ordinary join, placement, session index, presence, Accepted packet, or gameplay entity.
- Zone offers are minted only from the live lifecycle, permit ticket, and refreshed Active lease proof. Proof refresh failure is retried without faulting the placement. Disconnect unbinds only the transport claim; a current peer must re-establish the exact Claim before Release or receipt replay.
- A claimed permit whose proof expires stays bound to the same recovery consumer and command. The Zone refreshes the current proof, the Gateway validates it and replays Claim before Release, and pending read-only query completion cannot bypass that validation. Redis owner/token checks fence Claim, query completion, Release and projection.
- Claim and Release controls retain their frozen bytes behind the reliable-queue cap with persistent round-robin retry. A normal permit control follows a reauthenticated current session owner without changing the frozen packet; the connected former owner has no effect.
- Recorded results require a fresh canonical query, invalidation acknowledgement, client publication, and exact projection completion. Historical Player data is never applied directly. NotRecorded produces no success notification.

## Earlier verification

- Gateway focused: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-gateway-focused-freeze4.trx`, 131 passed, 0 failed, SHA-256 `9BE5C61EC6FE37BF91396C2491DDC2284A38AF51013356609E8F19DF262912B9`.
- Gateway coordinator proof/session boundary: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-coordinator-freeze3.trx`, 22 passed, 0 failed, SHA-256 `5FF28295D5243F0C32EBF3802E6196A9652B0BF5A2D847873BD48A7348E9AE7F`.
- Actual host/DB: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-actual-freeze4.trx`, 5 passed, 0 failed, SHA-256 `CF66AA5A369D8D1EAD412FDA9F83393B6F4B6E3FEA720881925453A0CF738FA3`. This uses PostgreSQL, Redis, a child ProgressServer, a real ZoneManager process, a UDP Zone protocol emulator, and an in-process Gateway. It covers normal recorded recovery, process-loss reconstruction, wrong proof/receipt fencing, Redis owner loss, post-Claim proof expiry and refresh, current-consumer replacement, control-only routing, canonical publication, and no ordinary admission.
- Gateway full: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-gateway-full-freeze4.trx`, 1,124 passed, 0 failed, 2 existing native opt-in tests not executed, SHA-256 `195A75419ECB91E0A76238F0F5451AC2FA05FB58E2C6428C311D33EB74CC2939`.
- Progress full: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-progress-full-freeze2.trx`, 375 passed, 0 failed, SHA-256 `56CF8219755B7DEB22AC0903CFAAAE857F146B3150D944E5C3DEE08D25E2C5D0`.
- Unity affected suites: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-unity-affected-final2.xml`, 70 passed, 0 failed, SHA-256 `77FEEAE17E2609F9FC06F313E141B81C7EA5E78AE27BE7C8FCFFB016783AB3B4`.
- Unity packet mirror: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-unity-packet-validation.xml`, 40 passed, 0 failed, SHA-256 `2719241E4466FD3E90870AF301674F1D997189D717F6C638DCE936C48C37B796`.
- Unity current-owner control retry: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-gateway-connector-rebind-final.xml`, 22 passed, 0 failed, SHA-256 `7B5D3E6D0E499D2D2A8A45C9FA8FF16D5B25455A363742E7D70FAFAB4A09C4BE`.
- GatewayServer and ProgressServer production builds completed with 0 warnings and 0 errors.

The Unity full run `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-unity-full-freeze2.xml` produced 787 passed, 1 failed, and 2 native opt-in skips (SHA-256 `53C8A0BE7B6DADABA928A63CD9C02BC2D0DCBD209096E414F93BED04142105C3`). The only failure is the pre-existing asynchronous queue observation in `GatewayZoneEventTransportAdapterDirectTests.NormalCloseReadyRoundRobinsPastAFullControlQueueAndEnqueueDoesNotReleaseCapacity`: the test expected the reliable queue to remain at 64 but observed 9 after the network thread drained it. The same fixture race was independently reproduced outside this change and its synchronization fix is owned by accepted Step 7B. This run is recorded as failed and is not used as green evidence; the combined Unity full suite must pass after Step 7B is integrated.

## Final reviewed candidate

The final candidate additionally rejects an exact RecoveryClaim from a different peer while the existing peer remains connected, including tombstone replay. Disconnect permits a fresh exact peer binding. Duplicate same-peer controls coalesce without resetting their pending retry deadline or exponent. Graceful Gateway shutdown snapshots unindexed recovery targets and disconnects their lifecycle owners before disposing the coordinator, releasing the exact Redis ownership for restart.

Completed permit recovery retains its bounded A/ZA entry because the original Active placement, source lifecycle and pending target remain a live obligation for Step 8B. Permit completion does not authorize ordinary admission or release that lifecycle obligation. A proposed terminal-count exclusion was withdrawn; no unbounded historical cache or unresolved FIFO eviction was introduced.

The following final artifacts supersede the earlier counts above for the affected Gateway and Unity candidate. Root and the independent reviewer parsed their actual result files:

- Backend coordinator and actual shutdown/restart boundaries: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-backend-refreeze-p2.trx`, 28 passed, 0 failed, SHA-256 `257E936609CED501F9568D0FA2C79B17E7F402C4ABC165AB8B3E11E5F7CAFAC2`.
- Gateway full: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-gateway-full-refreeze.trx`, 1,125 passed, 0 failed, 2 native tests not executed, SHA-256 `B476BD53D54E7555F21D9A5C289B7E450911087AC76E2B5EA6EEA4879555F703`.
- Unity peer and retry cadence: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-unity-peer-cadence-refreeze.xml`, 38 passed, 0 failed, SHA-256 `8300AA51E369C0B8011C653A1DA17F1378625F9BE5B94CD43D498FF08338770F`.
- Unity affected: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-unity-affected-refreeze.xml`, 105 passed, 0 failed, SHA-256 `31FBD742F4AFD22821ABD5E763E8E9F2366DEC02AC55A86CA1E75B714F01BEEE`.
- Unity full: `P:/Temp/SeamlessMMO-gather-permit-recovery/8A-unity-full-refreeze.xml`, 789 passed, 0 failed, 2 native skips, SHA-256 `9CDF393205D871628C40B03824599E2733ED569D8A6DA41EF19F1A6D0CDC6B39`.

Two direct Unity invocations with both runTests and quit exited without producing XML; neither is counted as verification. The final runs use the Unity CLI test command with stdout/stderr suppressed and retained XML results. Combined integration with the accepted transfer, ordinary retirement and lifecycle foundation remains a separate required verification.
