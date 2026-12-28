using System.Text.Json;
using Seamless.Progression;
using Seamless.Networking;
using Seamless.ZoneTransfer;
using Seamless.LifecycleRecovery;
using Seamless.Gameplay;
using GatewayServer;

if (args.Length == 2 && args[0] == "--lifecycle-wire-names")
{
    File.WriteAllText(args[1], JsonSerializer.Serialize(AuthorityVectors.WireNames()));
    return;
}
if (args.Length == 2 && args[0] == "--ordinal-case-table")
{
    OrdinalCaseTable.Generate(args[1]);
    return;
}

if (args.Length == 2 && args[0] == "--gateway-control")
{
    File.WriteAllText(args[1], JsonSerializer.Serialize(GatewayControlVectors.Cases()));
    return;
}

if (args.Length == 2 && args[0] == "--dotnet-text")
{
    File.WriteAllText(args[1], JsonSerializer.Serialize(DotnetTextVectors.Cases()));
    return;
}

const string id = "11111111-2222-3333-4444-555555555555";
const string other = "abcdef01-0102-0304-0506-1234567890ab";
var texts = new[] { "", "test", "日本語", "光🌿", "\0", new string('z', 128), new string('z', 129) };
var normal = texts.Select((text, i) => {
    var command = new NormalProgressCommand {
        Operation = text, CommandEpoch = i == 3 ? long.MinValue : i,
        Sequence = i == 4 ? long.MaxValue : i, ExpectedProgressRevision = -i, SlotIndex = int.MinValue,
        Count = long.MaxValue, ItemId = text, RecipeId = text, EquipmentSlot = -i,
        QuestId = text, SkillId = text, LoadoutSlot = i, CharacterClass = -i, GatherNodeId = text
    };
    string hash = NormalProgressCommandHash.Compute(command);
    return new { Text = text, Hash = hash, Hex = CanonicalBytes.Normal(command, hash) };
}).ToArray();

var placement = texts.Select((text, i) => {
    var request = new ZonePlacementSwitchRequest {
        Source = new() { ProtocolVersion = i, UserId = text, SessionEpoch = long.MinValue },
        Destination = new() { ZoneName = text, RoutingOwnerFencingToken = long.MaxValue },
        SourceFinalSequence = -i, TransferId = text, HandoffId = text, HandoffPayloadHash = text
    };
    string hash = ZonePlacementSwitchCanonical.ComputeSha256(request);
    return new { Text = text, Hash = hash, Hex = CanonicalBytes.Placement(request, hash) };
}).ToArray();

var frames = new[] { (1, 1d, 10d, 2f), (1, 1e30, 1e30, 3f), (1, 1e100, 0d, 2f),
    (1, 0d, 0d, float.MaxValue), (2, 0d, 0d, 1f), (1, 0d, 0d, float.Epsilon) }
    .Select(test => {
        var (version, origin, target, source) = test;
        bool created = ZoneCoordinateFrame.TryCreate(version, origin, origin, origin, out var frame);
        float x = 0;
        bool translated = created && frame.TryTranslateTo(new ZoneCoordinateFrame(target, target, target),
            source, source, source, out x, out _, out _);
        return new { Version = version, Origin = origin, Target = target, InputBits = BitConverter.SingleToInt32Bits(source),
            Created = created, Translated = translated, ResultBits = BitConverter.SingleToInt32Bits(x) };
    }).ToArray();

var handoff = texts.Select(text => {
    var source = new ZoneTransferAdmissionTuple(2, "session", "user", id, 1, 2, id, "gateway", 3,
        id, id, "zone", 1, id, "Initial", "");
    var destination = new ZoneTransferAdmissionTuple(2, "session", "user", id, 1, 2, id, "gateway", 3,
        other, id, "zone", 2, other, "Transfer", other);
    var payload = new ZoneTransferSkillHandoffPayload(id, other, source, destination,
        new[] { new ZoneTransferSkillCooldown(text, 123) });
    var ok = payload.IsValid(out string reason);
    var encoded = ok ? payload.EncodeBase64() : null;
    return new { Text = text, Reason = reason, Encoded = encoded, Hash = ok ? payload.PayloadHash() : null,
        Decodes = encoded != null && ZoneTransferSkillHandoffPayload.TryDecodeBase64(encoded, out _) };
}).ToArray();

var life = Enum.GetValues<LifecycleRecoveryWirePacketKind>().SelectMany(kind =>
    new[] { 1, 2, 3, 16384, 32768, 65535 }.Select(maximum =>
        new { Kind = (int)kind, Maximum = maximum,
            Bytes = LifecycleRecoveryWireShape.MaximumSerializedBytes(kind, maximum) })).ToArray();

string gateway = "backend/gateway/GatewayServer/";
if (!ItemCatalog.TryLoad(gateway + "items.json", out var items, out string error)) throw new Exception(error);
if (!QuestCatalog.TryLoad(gateway + "quests.json", out var quests, out error)) throw new Exception(error);
if (!SkillCatalog.TryLoad(gateway + "skills.json", out var skills, out error)) throw new Exception(error);
var catalogs = new {
    Items = items.Items, Recipes = items.Recipes, StartingItems = items.StartingItems, items.Fingerprint,
    Quests = quests.Quests, Skills = skills.Skills, Bundle = ProgressCatalogBundleFingerprint.Create(items, quests, skills),
    StarterZones = StarterTownGameplayCatalog.Zones, StarterGather = StarterTownGameplayCatalog.GatherPoints,
    StarterServices = StarterTownGameplayCatalog.ServicePoints, StarterFingerprint = StarterTownGameplayCatalog.Fingerprint
};

File.WriteAllText(args[0], JsonSerializer.Serialize(new { GatewayControl = GatewayControlVectors.Cases(), TransferLedger = LedgerVectors.Cases(), Authority = AuthorityVectors.Cases(), CatalogErrors = CompatibilityVectors.CatalogErrors(), Surrogates = CompatibilityVectors.Surrogates(), Policy = PolicyVectors.Stateful(), PolicyActivation = PolicyVectors.Activation(), CatalogFiles = CompatibilityVectors.CatalogFiles(), RewardFiles = CompatibilityVectors.RewardFiles(), Fingerprints = CompatibilityVectors.Fingerprints(), NullNormal = NormalProgressCommandHash.Compute(new NormalProgressCommand { Operation = null!, ItemId = null!, RecipeId = null!, SkillId = null!, QuestId = null!, GatherNodeId = null! }), WireSurrogates = CompatibilityVectors.SavedAndPacketSurrogates(), Normal = normal, Placement = placement,
    Frames = frames, Handoff = handoff, HandoffDecode = TransferVectors.HandoffDecode(), HandoffCatalog = TransferVectors.HandoffCatalog(), OrchestrationKinds = TransferVectors.Orchestration(), Life = life, LifecycleHttpLimits = new { LifecycleRecoveryRequestLimits.MaxRequestBytes, LifecycleRecoveryRequestLimits.MaxResponseBytes }, Catalogs = catalogs, CatalogCases = CatalogVectors.Cases(), Starter = CatalogVectors.Starter(), Rewards = CatalogVectors.Rewards(), Events = AdditionalVectors.Events(), Capacity = AdditionalVectors.Capacity(), ChannelFragments = ContractVectors.ChannelFragments(), Contracts = ContractVectors.Defaults(), AdminWorld = ContractVectors.AdminWorld(), Admin = AdditionalVectors.Admin(), Bootstrap = AdditionalVectors.Bootstrap(), LifecycleKinds = LifecycleVectors.AllKinds(), OriginalKeys = LifecycleVectors.OriginalKeys(), Orchestration = AdditionalVectors.Orchestration() }, new JsonSerializerOptions { WriteIndented = true }));
