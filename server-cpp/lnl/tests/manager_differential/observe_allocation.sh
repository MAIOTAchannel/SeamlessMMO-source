#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
cp -a /src/third_party/Seamless.LiteNetLib.Bounded/LiteNetLib "$stage/LiteNetLib"
cat > "$stage/LiteNetLib/AllocationObservation.cs" <<'CS'
namespace LiteNetLib {
    public static class AllocationObservation {
        public static string Site;
        public static void Check(string name) {
            if(Site!=name) return;
            Site=null;
            throw new System.OutOfMemoryException("injected in local comparison");
        }
    }
}
CS
file="$stage/LiteNetLib/LiteNetPeer.cs"
for line in 'incomingFragments = new IncomingFragments' 'fragments[p.FragmentPart] = p;' 'NetPacket resultingPacket = NetManager.PoolGetPacket'; do
    test "$(grep -Fc "$line" "$file")" = 1
done
sed -i '/incomingFragments = new IncomingFragments/i\                    AllocationObservation.Check("new");' "$file"
sed -i '/fragments\[p.FragmentPart\] = p;/i\                AllocationObservation.Check("part");' "$file"
sed -i '/NetPacket resultingPacket = NetManager.PoolGetPacket/i\                AllocationObservation.Check("complete");' "$file"
sed -i "s/net8.0;netstandard2.1/net10.0/" "$stage/LiteNetLib/LiteNetLib.csproj"
out="$stage/artifacts"
if ! dotnet build "$here/ManagerReference.csproj" --artifacts-path "$out" -p:LnlSource="$stage/LiteNetLib/LiteNetLib.csproj" -p:SimulateNetwork=true -p:GeneratePackageOnBuild=false -p:IsTrimmable=false -p:EnableTrimAnalyzer=false >"$stage/build.log" 2>&1; then
    cat "$stage/build.log" >&2
    exit 1
fi
dotnet "$out/bin/ManagerReference/debug/ManagerReference.dll" --allocation-scope
