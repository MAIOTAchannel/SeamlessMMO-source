"""Check that the seven-scene re-export changes only the connector settings in world.json."""
import argparse
import json
from pathlib import Path

ADDITIONS = {
    "playerMaxHealth", "playerRespawnDelaySec", "maximumPlayerVisibilityDistance",
    "maximumVisibleOtherPlayers", "maximumVisibleGhosts", "visibilityHysteresis",
    "interestRefreshIntervalSec", "nearTierMaxDistance", "midTierMaxDistance",
    "nearTierDivisor", "midTierDivisor", "farTierDivisor", "drainWaveIntervalSec",
    "drainWaveMaxIntervalSec", "zoneOutboxMaximumActivePlacements",
    "zoneOutboxMaximumPendingEvents", "zoneOutboxMaximumPendingPayloadBytes",
    "zoneOutboxMaximumOldestAgeSeconds", "zoneOutboxMaximumJournalBytes",
    "zoneOutboxStorageRootConfigured", "zoneOutboxLeaseAddressConfigured",
}


def read_world(pack):
    with (pack / "world.json").open(encoding="utf-8-sig") as stream:
        return json.load(stream)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("baseline", type=Path)
    parser.add_argument("candidate", type=Path)
    args = parser.parse_args()
    old, new = read_world(args.baseline), read_world(args.candidate)
    connectors = 0
    for node in new["nodes"]:
        for script in node["scripts"]:
            if script["type"] != "GatewayConnector":
                continue
            connectors += 1
            fields = script["fields"]
            if not ADDITIONS.issubset(fields):
                raise SystemExit("missing settings on " + node["id"])
            for key in ADDITIONS:
                value = fields.pop(key)
                if key.endswith("Configured") and type(value) is not bool:
                    raise SystemExit("expected boolean for " + key)
    if connectors == 0 or new != old:
        raise SystemExit("world differs outside the expected connector fields")
    print(f"{connectors} connectors, {len(ADDITIONS)} added fields per connector, all other content equal")


if __name__ == "__main__":
    main()
