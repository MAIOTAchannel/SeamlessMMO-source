# Gateway social port

## Receive registrations

The numbers below are the registration lines in GatewayServer.cs. Each registration uses the channel 1 control processor on both sockets. The peer must identify a client session before a request can affect its state.

| Line | Packet | C++ handler |
|---:|---|---|
|945|PartyInviteRequestPacket|social_party.cpp / invite|
|946|PartyInviteResponsePacket|social_party.cpp / respond|
|947|PartyLeaveRequestPacket|social_party.cpp / remove_member|
|948|PartyKickRequestPacket|social_party.cpp / remove_member|
|949|PartyCandidateRequestPacket|social_party.cpp / candidates|
|950|ChatSendRequestPacket|social_chat.cpp / message|
|975|GuildCreateRequestPacket|social_guild.cpp / reject|
|976|GuildInviteRequestPacket|social_guild.cpp / reject|
|977|GuildInviteResponsePacket|social_guild.cpp / reject|
|978|GuildLeaveRequestPacket|social_guild.cpp / reject|
|979|GuildKickRequestPacket|social_guild.cpp / reject|
|980|GuildCandidateRequestPacket|social_guild.cpp / reject|
|981|GuildCreateRequest2Packet|social_guild_commands.cpp / queue(Create)|
|982|GuildAcceptInviteRequest2Packet|social_guild_commands.cpp / queue(AcceptInvite)|
|983|GuildLeaveRequest2Packet|social_guild_commands.cpp / queue(Leave)|
|984|GuildKickRequest2Packet|social_guild_commands.cpp / queue(Kick)|
|985|GuildInviteRequest2Packet|social_guild_reads.cpp / start_read(eligibility)|
|986|GuildDeclineInviteRequest2Packet|social_guild_reads.cpp / try_remove_exact|
|987|FriendRequestPacket|social_friend.cpp / begin(command)|
|988|FriendSnapshotRequestPacket|social_friend.cpp / begin(read)|
|989|FriendCandidateRequestPacket|social_friend.cpp / send_friend_candidates|

## Source correspondence

| C# unit | Implementation and scope |
|---|---|
| ChatService.cs:1-164 | social_chat.hpp and social_chat.cpp. UTF-16 prefix after trimming and removing control characters, rate-limit store, local deliveries and cross-gateway publish. |
| PartyService.cs:1-584 and PartyRealtime.cs:1-329 | social_party.hpp and social_party.cpp. Store ownership, invite revisions, retries, abandon/disband, leader succession, snapshots, audience revalidation, delivery fingerprints and expiry. Redis adapters belong to stores. |
| GuildService.cs:1-599 and GuildRealtime.cs:1-274 | social_guild.hpp, social_guild_reads.cpp and social_party.cpp. Membership, invite records, disconnect, snapshots, exact delivery checks and Redis messages. |
| GuildRealtimeCoordination.cs:1-127 and GuildCandidatePresenceCache.cs:1-71 | social_guild_refresh.hpp, social_guild.hpp and social_candidates.hpp. |
| GuildProgressClient.cs:1-219, RemoteGuildRuntime.cs:1-49, RemoteGuildCoordinator.cs:1-275, RemoteGuildGatewayBridge.cs:1-741 | social_http.hpp, social_guild_commands.cpp, social_guild_reads.cpp, social_guild_json.hpp and social_guild_wire.hpp. Includes recorded-command replay, own reads, eligibility, post-command read, claim cleanup and fenced publication. |
| FriendProgressClient.cs:1-115 and RemoteFriendRuntime.cs:1-77 | social_http.hpp and social_friend.cpp. Authenticated reads/commands, mandatory post-command snapshot, generation fencing and scoped projection. |
| GatewayServer.cs:400-413,523-543,1103-2404,3845-4209,8568-8606 | Runtime ownership, subscriptions and dispatch in social.cpp, social_chat.cpp, social_party.cpp, social_guild.cpp, social_guild_commands.cpp, social_guild_reads.cpp and social_friend.cpp. |
| GatewayServer.cs:5614-5615 | begin_admitted_guild_reads starts the own snapshot then sends candidates. Recovery owns the call following zone join and poll deadline, before either ready flag. |

## Remote-only scope

Remote rejects guild v1 operations via RejectRemoteUnsupported (GatewayServer.cs:1977-2107). GuildDefaultName.Create has one call at line 1984 after that guard. Remote guild chat is discarded at GatewayServer.cs:1112-1114. Remote returns before legacy guild progress deferral in TryDeferGuildControl and before legacy reconciliation at lines 1268-1273. The pending guild invite/chat and persistence gate (GatewayServer.cs:159-188, GuildProgressGate.cs) therefore acquire no entries in this executable. InviteSweepMaintenance.RunIfDue has no production call. Runtime maintenance uses the independent catch-all at GatewayServer.cs:8568-8605, processing party expiry before guild expiry.

## Cross-unit contracts

The party and guild ID generator shares Ports::boot_utc from startup (GatewayServer.cs:657, GatewayExecutableRun.cs:148, GatewayComposition.cs:154). Local control delivery uses the immediate Remote send and the packet writer's exception contract. Party handlers catch serialization failures at the receiver boundary. Global/Say let the exception reach the control transaction. A truncated later packet does not undo an earlier party delivery. A surrogate split at the UTF-16 limit remains unpaired for packet serialization and maps to a replacement character for Redis JSON.

## Executed checks

Commands below ran from PowerShell in the repository. The build volume is private to this worker's output directories. The CMake source path `/build/gw-social/work/server-cpp` resolved to the isolated copy during candidate validation and to the shared tree during the published link.

```powershell
./server-cpp/tools/dev.ps1 cmake --build /build/gw-social --target seamless-gateway seamless_social_tests -j2
./server-cpp/tools/dev.ps1 /build/gw-social/gateway/seamless_social_tests
```

The first shared link after publication ended with `[1/1] Linking CXX executable seamless-gateway`. The session packet executable also linked with the new social dependency. Its regression suite ended with `[  PASSED  ] 10 tests.`

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-social/seamless-gateway -ArtifactsName e2e-gw-social -Filter 'FullyQualifiedName~Phase6RealtimeE2ETests'
```

```text
Results File: /build/e2e-gw-social/results/_9bf3d1e8de00_2026-11-22_22_27_31_net10.0.trx
Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1, Duration: 13 s - Seamless.E2ETests.dll (net10.0)
```

MultiGatewayTestCluster starts both Gateway instances with the GatewayRemoteServerDll selector; ServerProcess.cs:61 maps that selector to the C++ executable supplied above. The other services remained C#. ClientsOnTwoGateways_ReceiveScopedRealtimeStateAndTargetedPackets checks join and authenticated bindings, Global ordering, Say scope, targeted forwarding, party invite/accept/chat/disband and guild v2 create/invite/accept/leave.

```powershell
./server-cpp/tools/dev.ps1 cmake -S /build/gw-social/work/social-validated -B /build/gw-social/asan -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway' -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug -DCMAKE_CXX_FLAGS_DEBUG=-g0 -DCMAKE_CXX_SCAN_FOR_MODULES=OFF
./server-cpp/tools/dev.ps1 cmake --build /build/gw-social/asan --target seamless_social_tests -j2
./server-cpp/tools/dev.ps1 env ASAN_OPTIONS=detect_leaks=1 UBSAN_OPTIONS=halt_on_error=1 /build/gw-social/asan/gateway/seamless_social_tests
```

```text
[==========] 34 tests from 8 test suites ran. (25 ms total)
[  PASSED  ] 34 tests.
```

Native cases group related C# assertions. They include stale guild revisions, unchanged canonical snapshots, invite replacement during a party sweep, exact response tuple handling, cache invalidation, membership and leadership changes, rate-limit timing, malformed follow-on packets and the 200-code-unit boundary. The independent, unused InviteSweepMaintenanceTests exercise a different exception filter from the executable's sweep. Scope follows the production catch in GatewayServer.cs:8592-8605.

## Reference and final shared results

```powershell
./server-cpp/tools/dev.ps1 dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --artifacts-path /build/gw-social-ref --filter 'FullyQualifiedName~PartyServiceTests|FullyQualifiedName~GuildServiceTests|FullyQualifiedName~ChatServiceTests|FullyQualifiedName~GuildRealtimeCoordinationTests'
```

```text
Passed!  - Failed:     0, Passed:    78, Skipped:     0, Total:    78, Duration: 63 ms - GatewayServer.Tests.dll (net10.0)
```

The final shared executable and tests were linked after concurrent Gateway changes. The final native suite ended with:

```text
[==========] 34 tests from 8 test suites ran. (3 ms total)
[  PASSED  ] 34 tests.
```

The additional native cases after the Phase 6 run changed only tests. The Phase 6 result is from the earlier linked executable described above. The combined E2E exercises party, guild and chat. It has no friend workflow and does not exercise every malformed HTTP response, network ambiguity, or shutdown race. These are limits on the evidence for parity. A byte-by-byte differential of all HTTP/UDP traffic was not performed. The corrected Remote send behavior and isolated-surrogate handling are documented above. No outstanding common API request.

