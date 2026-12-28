# LiteNetLib bounded-event-network fork

This directory is a version-locked fork of LiteNetLib 2.1.4 from upstream commit `4d3de1e93abaead30199bf572f4a3363f854e14b`.

The fork retains the upstream MIT license in `LICENSE.txt`. `PROVENANCE.json` records the upstream commit, source hashes, package identity, and version. The package is built locally and consumed only as `Seamless.LiteNetLib.Bounded` so a restore cannot fall back to the upstream `LiteNetLib` package.

`2.1.4-bounded-event-network.3` sends `ConnectAccept` only after the accepted peer is registered and its Connect event is queued. Upstream sends it from the peer constructor, so under CPU load a client could reply before registration and be disconnected with `PeerNotFound`. `BoundedForkContractTests.AcceptedPeerIsRegisteredBeforeConnectAcceptIsSent` covers the order.
