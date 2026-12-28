using System.Text;
using System.Text.Json;
using GatewayServer;
using Seamless.Admin;
using Seamless.Progress;
using Seamless.Progression;
using Seamless.ZoneProgress;
using Seamless.ZoneTransfer;

static class CompatibilityVectors
{
    internal static object CatalogErrors()
    {
        (string Kind, string Json)[] cases = {
            ("Item", """{"startingItems":[{"itemId":"x","count":"1"}],"items":[{"id":"","category":"?","maxStack":0}]}"""),
            ("Item", """{"items":[{"id":"","category":"?","maxStack":0}],"catalogVersion":"bad"}"""),
            ("Item", """{"catalogVersion":0,"items":[{"id":"x","category":"equipment","equipSlot":"?","maxStack":0}]}"""),
            ("Item", """{"items":[{"id":"x","category":"equipment","equipSlot":"?","maxStack":0}]}"""),
            ("Item", """{"items":[null],"startingItems":[null]}"""),
            ("Item", """{"items":[{"id":"x","category":"藍","maxStack":1,"maxStack":"bad"}]}"""),
            ("Item", """{"items":[],"startingGold":1-2}"""),
            ("Item", """{"items":[],"startingGold":01}"""),
            ("Item", """{"items":[],"startingGold":1.}"""),
            ("Item", """{"items":[],"startingGold":1e+}"""),
            ("Item", """{"items":[],"startingGold":2147483648}"""),
            ("Item", """{"items":[],"startingGold":1e0}"""),
            ("Item", """{"items":[],"startingGold":1e999}"""),
            ("Item", """{"items":[],"startingGold":tru}"""),
            ("Item", """{"items":[],"startingGold":null}"""),
            ("Item", """{"items" []}"""),
            ("Item", """{"items":[]},2"""),
            ("Item", " "),
            ("Item", "["),
            ("Skill", """{"skills":[{"id":"s","requiredLevel":1,"cooldownSeconds":1e999,"effectKind":"Dash","distance":1}]}"""),
            ("Skill", """{"skills":[{"id":"s","requiredLevel":1,"effectKind":"none"},{"id":"t","requiredLevel":0}]}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[],"unused":{"ä":0,"Ä":1}}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[],"unused":{"𐐀":0,"𐐨":1}}"""),
            ("Item", """{"items":[],"startingItems":[null]}"""),
            ("Item", """{"items":[],"recipes":[null]}"""),
            ("Item", """{"items":[{"id":"x","category":"Material","maxStack":1}],"items":null}"""),
            ("Item", """{"items":false,"items":[]}"""),
            ("Item", """{"items":[{"id":"x\uD800y","category":"Material","maxStack":1}]}"""),
            ("Item", """{"ignored":"\uD800","items":[]}"""),
            ("Item", """{"\uD800":0,"items":[]}"""),
            ("Item", "{\"items\":[{\"id\":\"x" + '\ud800' + "y\",\"category\":\"Material\",\"maxStack\":1}]}"),
            ("Item", "{\"items\":[],\n \"startingGold\":false, \"catalogVersion\":}"),
            ("Quest", """{"quests":[{"id":"q","requesterNodeId":"absent","rewardExperience":-1,"objectives":[]}]}"""),
            ("Quest", """{"quests":[{"id":"q","rewardExperience":-1,"objectives":[]}]}"""),
            ("Quest", """{"quests":[{"id":"q","prerequisiteQuestId":"q","objectives":[{"kind":"VisitZone","targetId":"x"}]},{"id":"q2","prerequisiteQuestId":"other","objectives":[{"kind":"VisitZone","targetId":"x"}]}]}"""),
            ("Skill", """{"skills":[{"id":"s","requiredLevel":0,"cooldownSeconds":-1,"effectKind":"nope","pointCost":-1}]}"""),
            ("Skill", """{"skills":[{"id":"s","requiredLevel":1,"cooldownSeconds":-1,"effectKind":"nope","pointCost":-1}]}"""),
            ("Skill", """{"skills":[{"id":"s","requiredLevel":1,"effectKind":"PowerStrike","powerMultiplier":0,"range":0}]}"""),
            ("ProgressItem", "null"),
            ("ProgressItem", "[]"),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[null],"startingItems":[]}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[null]}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[],"unused":{"Σ":0,"σ":1}}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[],"unused":{"\uD800":0}}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[],"unused":{"\uDC00":0}}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[],"unused":{"\uD800a":0}}"""),
            ("ProgressItem", """{"catalogVersion":1,"startingGold":0,"items":[],"startingItems":[],"unused":{"\uD800\u0041":0}}"""),
            ("ProgressItem", """{"items":]"""),
            ("Reward", "null"),
            ("Reward", """{"rewards":null}"""),
            ("Reward", """{"rewards":[null]}"""),
            ("Reward", """{"rewards":[{"enemyId":1}]}"""),
            ("Reward", """{"rewards":[{"enemyId":"x","experience":-1}]}"""),
            ("Reward", """{"rewards":[]}"""),
        };
        return cases.Select(row => {
            string json = row.Json;
            string message = "";
            string type = "";
            bool valid = false;
            try {
                valid = row.Kind switch {
                    "Item" => ItemCatalog.TryParse(json, out _, out message),
                    "Quest" => QuestCatalog.TryParse(json, out _, out message),
                    "Skill" => SkillCatalog.TryParse(json, out _, out message),
                    "ProgressItem" => ProgressItemCatalog.Parse(json) is not null,
                    "Reward" => ProbeReward(json),
                    _ => throw new InvalidOperationException()
                };
            } catch (Exception e) { type = e.GetType().Name; message = e.Message; }
            return new { row.Kind, Hex = Utf16InputHex(json), Valid = valid, Type = type, Message = message };
        }).ToArray();
    }

    private static bool ProbeReward(string json)
    {
        string path = Path.GetTempFileName();
        try {
            File.WriteAllText(path, json);
            return RewardCatalog.Load(path) is not null;
        } finally { File.Delete(path); }
    }

    internal static object Surrogates()
    {
        var source = new ZoneTransferAdmissionTuple(2, "session", "user", AdditionalVectors.Id, 1, 2, AdditionalVectors.Id,
            "gateway", 3, AdditionalVectors.Id, AdditionalVectors.Id, "zone", 1, AdditionalVectors.Id, "Initial", "");
        var destination = new ZoneTransferAdmissionTuple(2, "session", "user", AdditionalVectors.Id, 1, 2,
            AdditionalVectors.Id, "gateway", 3, AdditionalVectors.Other, AdditionalVectors.Id, "zone", 2,
            AdditionalVectors.Other, "Transfer", AdditionalVectors.Other);
        return new[] { "\ud800", "a\udcffb", "a\ud800\ud800b", "a🌿b", "a\ufffdb" }.Select(value => {
            var command = new NormalProgressCommand { Operation = value };
            var placement = new ZonePlacementSwitchRequest { Source = new() { ZoneName = value } };
            string? placementError = null;
            try { _ = ZonePlacementSwitchCanonical.ComputeSha256(placement); }
            catch (Exception e) { placementError = e.GetType().Name; }
            var handoff = new ZoneTransferSkillHandoffPayload(AdditionalVectors.Id, AdditionalVectors.Other, source, destination,
                new[] { new ZoneTransferSkillCooldown(value, 123) });
            bool handoffValid = handoff.IsValid(out string handoffReason);
            string? eventError = null;
            byte[]? eventBytes = null;
            try { eventBytes = ZoneProgressEventCodec.Encode(new ZoneProgressEvent(AdditionalVectors.Id,
                ZoneProgressEventKind.EnemyKilled, value, 1, AdditionalVectors.Other, 1, "zone", "", "enemy")); }
            catch (Exception e) { eventError = e.GetType().Name; }
            var orchestration = new ZoneTransferCommit2Packet { FinalEventSequence = 1, SwitchInputHash = new string('b', 64) };
            string hash = new string('a', 64);
            ZoneTransferOrchestrationCanonical.Populate(orchestration,
                new(AdditionalVectors.Id, AdditionalVectors.Other, hash, source, destination));
            orchestration.SourceZoneName = value;
            bool admission = ZoneTransferOrchestrationCanonical.TryReadTuple(orchestration, true, out _);
            byte[] key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
            string? mac = null;
            string? orchestrationError = null;
            try { mac = ZoneTransferOrchestrationCanonical.Sign(orchestration, key); }
            catch (Exception e) { orchestrationError = e.GetType().Name; }
            return new {
                Lifecycle = LifecycleVectors.Surrogate(value), Admission = admission,
                OrchestrationMac = mac, OrchestrationError = orchestrationError,
                Input = Utf16InputHex(value), Replacement = Convert.ToHexString(Encoding.UTF8.GetBytes(value)),
                Normal = NormalProgressCommandHash.Compute(command),
                Placement = ZonePlacementSwitchCanonical.TryComputeSha256(placement, out string placementHash) ? placementHash : null,
                PlacementError = placementError, Handoff = handoffValid, HandoffReason = handoffReason,
                EventError = eventError, EventHex = eventBytes is null ? null : Convert.ToHexString(eventBytes),
                CatalogKey = AdminContractValidation.IsCatalogKey(value), AdminRequest = AdminContractValidation.IsRequestId(value),
                AdminPayload = AdminContractValidation.IsPayloadJson(value)
            };
        }).ToArray();
    }



    internal static object Fingerprints()
    {
        string[] ids = { "x\ue000", "x🌿", "x\u00e4", "x\u00c4" };
        string[] numbers = { "0.33333333333333331", "0.10000000000000002", "0.00000000000000000001", "-0.0" };
        return new[] { ids, ids.Reverse().ToArray() }.Select(order => {
            string items = "{\"items\":[" + string.Join(",", order.Select(id => JsonSerializer.Serialize(new {
                id, category = "material", maxStack = 1
            }))) + "]}";
            string quests = "{\"quests\":[" + string.Join(",", order.Select(id => JsonSerializer.Serialize(new {
                id, objectives = new[] { new { kind = "VisitZone", targetId = id } }
            }))) + "]}";
            string skills = "{\"skills\":[" + string.Join(",", order.Select(id =>
                "{\"id\":" + JsonSerializer.Serialize(id) + ",\"requiredLevel\":1,\"effectKind\":\"Dash\",\"distance\":1,\"cooldownSeconds\":" +
                numbers[Array.IndexOf(ids, id)] + "}")) + "]}";
            if (!ItemCatalog.TryParse(items, out var itemCatalog, out var error) ||
                !QuestCatalog.TryParse(quests, out var questCatalog, out error) ||
                !SkillCatalog.TryParse(skills, out var skillCatalog, out error)) throw new InvalidOperationException(error);
            return new { Items = items, Quests = quests, Skills = skills, Item = itemCatalog.Fingerprint,
                Bundle = ProgressCatalogBundleFingerprint.Create(itemCatalog, questCatalog, skillCatalog) };
        }).ToArray();
    }

    internal static object CatalogFiles()
    {
        const string prefix = "{\"items\":[{\"id\":\"x";
        const string suffix = "y\",\"category\":\"Material\",\"maxStack\":1}]}";
        var fileCases = new List<(string Label, byte[] Bytes)> {
            ("raw surrogate bytes", Encoding.UTF8.GetBytes(prefix).Concat(new byte[] { 0xed, 0xa0, 0x80 })
                .Concat(Encoding.UTF8.GetBytes(suffix)).ToArray()),
            ("truncated UTF-8 bytes", Encoding.UTF8.GetBytes(prefix).Concat(new byte[] { 0xf0, 0x9f })
                .Concat(Encoding.UTF8.GetBytes(suffix)).ToArray()),
            ("escaped surrogate", Encoding.UTF8.GetBytes(prefix + @"\uD800" + suffix)),
            ("utf16 unpaired", new byte[] {0xff, 0xfe}.Concat(Encoding.Unicode.GetBytes(prefix))
                .Concat(new byte[] {0x00, 0xd8}).Concat(Encoding.Unicode.GetBytes(suffix)).ToArray()),
        };
        foreach (Encoding encoding in new Encoding[] { new UTF8Encoding(true), new UnicodeEncoding(false, true),
            new UnicodeEncoding(true, true), new UTF32Encoding(false, true), new UTF32Encoding(true, true) }) {
            fileCases.Add((encoding.EncodingName, encoding.GetPreamble().Concat(encoding.GetBytes(prefix + "🌿" + suffix)).ToArray()));
        }
        return fileCases.Select(row => {
            string path = Path.GetTempFileName();
            try {
                File.WriteAllBytes(path, row.Bytes);
                bool valid = ItemCatalog.TryLoad(path, out var catalog, out string message);
                return new { row.Label, Bytes = Convert.ToHexString(row.Bytes), Valid = valid, Message = message,
                    Item = catalog.Items.FirstOrDefault()?.Id, Fingerprint = valid ? catalog.Fingerprint : null };
            } finally { File.Delete(path); }
        }).ToArray();
    }


    internal static object RewardFiles()
    {
        const string head = "{\"rewards\":[{\"enemyId\":\"";
        const string tail = "\",\"experience\":1}]}";
        byte[] Malformed(string prefix, string suffix) => Encoding.UTF8.GetBytes(prefix)
            .Concat(new byte[] { 0xed, 0xa0, 0x80 }).Concat(Encoding.UTF8.GetBytes(suffix)).ToArray();
        byte[] encoded = Encoding.UTF8.GetBytes(head + "weed" + tail);
        (string Label, byte[] Bytes)[] cases = {
            ("UTF-8 BOM", new UTF8Encoding(true).GetPreamble().Concat(encoded).ToArray()),
            ("UTF-16 BOM", new UnicodeEncoding(false, true).GetPreamble()
                .Concat(Encoding.Unicode.GetBytes(head + "weed" + tail)).ToArray()),
            ("malformed known text", Malformed(head, tail)),
            ("malformed ignored text", Malformed("{\"ignored\":\"", "\"," + Encoding.UTF8.GetString(encoded)[1..])),
            ("escaped known high surrogate", Encoding.UTF8.GetBytes(head + @"\uD800" + tail)),
            ("escaped known low surrogate", Encoding.UTF8.GetBytes(head + @"\uDC00" + tail)),
        };
        return cases.Select(row => {
            string path = Path.GetTempFileName();
            try {
                File.WriteAllBytes(path, row.Bytes);
                var catalog = RewardCatalog.Load(path);
                return new { row.Label, Bytes = Convert.ToHexString(row.Bytes), Valid = true, Type = "", Message = "",
                    EnemyId = catalog.Definitions.Single().EnemyId };
            } catch (Exception e) {
                return new { row.Label, Bytes = Convert.ToHexString(row.Bytes), Valid = false, Type = e.GetType().Name,
                    Message = e.Message, EnemyId = "" };
            } finally { File.Delete(path); }
        }).ToArray();
    }

    internal static object SavedAndPacketSurrogates()
    {
        var saved = ZoneProgressEventCodec.Encode(new ZoneProgressEvent(AdditionalVectors.Id, ZoneProgressEventKind.EnemyKilled,
            "abc", 1, AdditionalVectors.Other, 1, "zone", "", "enemy"));
        byte[] malformed = { 0xed, 0xa0, 0x80 };
        malformed.CopyTo(saved, 54);
        string? zone = null;
        try { _ = ZoneProgressEventCodec.Decode(saved); }
        catch (Exception e) { zone = e.GetType().Name; }
        var packet = new byte[] {4, 0, 0xed, 0xa0, 0x80};
        string? packetError = null;
        try { _ = new LiteNetLib.Utils.NetDataReader(packet).GetString(); }
        catch (Exception e) { packetError = e.GetType().Name; }
        return new { Saved = Convert.ToHexString(saved), Gateway = ZoneProgressEventSavedBytesCodec.TryDecode(saved, out _),
            Zone = zone, Packet = Convert.ToHexString(packet), PacketError = packetError };
    }

    // Preserve UTF-16 code units in a byte-oriented JSON fixture instead of serializing a lossy .NET string.
    private static string Utf16InputHex(string value)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < value.Length; ++i) {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) {
                bytes.AddRange(Encoding.UTF8.GetBytes(value.Substring(i++, 2)));
            } else if (char.IsSurrogate(value[i])) {
                int point = value[i];
                bytes.Add((byte)(0xe0 | (point >> 12)));
                bytes.Add((byte)(0x80 | ((point >> 6) & 0x3f)));
                bytes.Add((byte)(0x80 | (point & 0x3f)));
            } else {
                bytes.AddRange(Encoding.UTF8.GetBytes(value.AsSpan(i, 1).ToString()));
            }
        }
        return Convert.ToHexString(bytes.ToArray());
    }
}
