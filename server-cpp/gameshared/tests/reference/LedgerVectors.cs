using Seamless.ZoneTransfer;

static class LedgerVectors
{
    internal static object Cases()
    {
        const string id = AdditionalVectors.Id, other = AdditionalVectors.Other;
        const string third = "bafca111-2222-3333-4444-555555555555";
        var source = new ZoneTransferAdmissionTuple(2, "session", "user", id, 1, 2, id, "gateway", 3,
            id, id, "zone", 1, id, "Initial", "");
        var destination = new ZoneTransferAdmissionTuple(2, "session", "user", id, 1, 2, id, "gateway", 3,
            other, id, "zone", 2, other, "Transfer", other);
        var wrong = new ZoneTransferAdmissionTuple(2, "session", "user", id, 1, 2, id, "gateway", 3,
            other, id, "zone", 2, third, "Transfer", other);
        var catalog = new TransferSkillCatalogSnapshot(new[] { new TransferSkillCatalogEntry("skill", 500) });
        ZoneTransferSkillHandoffPayload Make(string handoff, ZoneTransferAdmissionTuple dest, long cd) =>
            new(handoff, other, source, dest, new[] { new ZoneTransferSkillCooldown("skill", cd) });
        var payloads = new[] { Make(id, destination, 500), Make(id, destination, 499),
            Make(other, wrong, 500), Make(third, destination, 500), Make(id, destination, 501) };

        object Run(int capacity, Action<Action<string, int, string, long>> script)
        {
            var ledger = new ZoneTransferSkillHandoffImportLedger(capacity, catalog);
            var rows = new List<object>();
            script((operation, index, variant, now) => {
                var payload = payloads[index];
                string hash = payload.PayloadHash();
                if (variant == "hash") hash = hash.ToUpperInvariant();
                var dest = variant == "destination" ? (index == 2 ? destination : wrong) : payload.Destination;
                string gateway = variant == "gateway" ? "Gateway" : "gateway";
                string handoff = variant == "handoff" ? third : payload.HandoffId;
                string ack = "";
                IReadOnlyList<ZoneTransferSkillCooldown> cooldowns = Array.Empty<ZoneTransferSkillCooldown>();
                long imported = 0;
                bool ok = operation switch {
                    "import" => ledger.TryImport(payload.Copy(), hash, gateway, dest.Copy(), now, out ack),
                    "activate" => ledger.TryGetForActivation(handoff, hash, dest, now, out cooldowns, out imported),
                    "abort" => ledger.TryAbort(handoff, hash, dest),
                    "retire" => ledger.TryReleaseRetiredDestination(dest),
                    _ => throw new InvalidOperationException(operation)
                };
                rows.Add(new { Operation = operation, Index = index, Variant = variant, Now = now, Ok = ok,
                    Ack = ack, Imported = imported, Cooldowns = cooldowns, ledger.Count });
            });
            return new { Capacity = capacity, Rows = rows };
        }
        object single = Run(1, step => {
            step("activate", 0, "", 0);
            step("import", 0, "hash", 100);
            step("import", 0, "gateway", 100);
            step("import", 0, "destination", 100);
            step("import", 0, "", -1);
            step("import", 4, "", 100);
            step("import", 0, "", 100);
            step("import", 0, "", 0);
            step("import", 0, "", 999);
            step("import", 0, "gateway", 999);
            step("import", 1, "", 101);
            step("import", 2, "", long.MaxValue);
            step("activate", 0, "", 99);
            step("activate", 0, "hash", 100);
            step("activate", 0, "destination", 100);
            step("activate", 0, "", 100);
            step("activate", 0, "", long.MaxValue);
            step("abort", 0, "hash", 0);
            step("abort", 0, "destination", 0);
            step("abort", 0, "handoff", 0);
            step("abort", 0, "", 0);
            step("abort", 0, "", 0);
            for (int i = 0; i < 6; ++i) {
                int visit = i % 2 == 0 ? 0 : 2;
                step("import", visit, "", 100);
                step("import", visit, "", 101);
                step("retire", visit, "destination", 0);
                step("retire", visit, "", 0);
                step("activate", visit, "", 101);
            }
        });
        object ambiguous = Run(2, step => {
            step("import", 0, "", 100);
            step("import", 3, "", 200);
            step("retire", 0, "", 0);
            step("abort", 0, "", 0);
            step("activate", 0, "", 200);
            step("activate", 3, "", 200);
            step("retire", 0, "", 0);
            step("retire", 0, "", 0);
        });
        string constructorError;
        try { _ = new ZoneTransferSkillHandoffImportLedger(0, catalog); constructorError = ""; }
        catch (ArgumentOutOfRangeException error) { constructorError = error.ParamName!; }
        return new { Payloads = payloads.Select(p => p.EncodeBase64()), ConstructorError = constructorError,
            Sequences = new[] { single, ambiguous } };
    }
}
