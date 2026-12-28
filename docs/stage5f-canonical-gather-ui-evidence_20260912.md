# Stage 5F B3 canonical Gather UI evidence

`ClientInventorySystem` is the sole `Client.ProgressCommandCompleted` subscriber for Gather UI. It binds idempotently in `Awake`/`Start`, detaches the prior `Client` on replacement, and detaches on destruction. It forwards only a `Gather` completion that `Client` has already matched and committed.

The canonical view carries `IsCanonicalV2`, `Recorded`, `Outcome`, and `QuantityKnown`; `IsGranted` is true for V2 only when recorded `Ok`. A V2 terminal never supplies material, count, or cooldown; recorded `Ok` displays `採取が完了しました。` and every other accepted canonical outcome displays `採取できませんでした。`. The legacy `GatherResultPacket` path retains its material and `Math.Max(1, count)` presentation.

Validation: Unity 6000.3.16f1 EditMode filters `ClientCanonicalGatherUiTests` passed 7/7, existing `ClientInventorySystemTests` passed 12/12, and existing `ClientProgressCommandStateTests` passed 30/30 on 2026-09-12. The focused test covers Kind 3 full canonical state then terminal, equal-revision replay, wrong/old/duplicate terminals, recorded and non-recorded failure, listener exceptions preserving pending plus recovery, subscription lifetime, and legacy presentation. The existing progress suite retains the V2-peer rejection of legacy `GatherResultPacket`.

The retained XML and launcher logs are under `C:\Temp\canonical-gather-ui\canonical-gather-ui-tests\`; they are outside the worktree and excluded from the commit.

Independent Sol review approved source commit `2c17ce6e`, integrated as `dd61a96d`. The combined integration run of all three filters passed 49/49 with zero failures or skips (`C:/Temp/persistence-completion/b3-integrated.xml`). The owned Unity Editor exited after the run. This verifies the client hookup alongside the accepted source-retirement code; it does not establish actual PostgreSQL or final Release acceptance.
