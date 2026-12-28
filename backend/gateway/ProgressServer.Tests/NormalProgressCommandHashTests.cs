using System.Security.Cryptography;
using Seamless.Progression;
using Xunit;

namespace ProgressServer.Tests;

public sealed class NormalProgressCommandHashTests
{
    // This is an independently authored canonical byte vector. It includes non-ASCII text, a null
    // field normalized to empty, signed values, and the length prefixes which separate every text field.
    private const string CanonicalBytes = "0000001A6E6F726D616C2D70726F67726573732D636F6D6D616E642D763100000006476174686572010203040506070811223344556677880000000000000000FFFFFFFFFFFFFFFFFFFFFFFE00000003E78CAB00000000FFFFFFFE0000000361006200000002C3A9FFFFFFFDFFFFFFFC00000003E69CA8";
    private const string CanonicalHash = "DFB41D14CA937199284252E77FF35954D44C57C1FA91EF80F62B6DD5423BADF7";

    [Fact]
    public void Compute_MatchesTheFrozenLengthPrefixedUtf8Vector()
    {
        byte[] expectedBytes = Convert.FromHexString(CanonicalBytes);
        Assert.Equal(CanonicalHash, Convert.ToHexString(SHA256.HashData(expectedBytes)));
        Assert.Equal(CanonicalHash, NormalProgressCommandHash.Compute(Vector()));
    }

    [Fact]
    public void Compute_IncludesEveryCommandField()
    {
        string baseline = NormalProgressCommandHash.Compute(Vector());
        Action<NormalProgressCommand>[] changes =
        [
            command => command.Operation = "Gather2", command => command.CommandEpoch++, command => command.Sequence++,
            command => command.ExpectedProgressRevision++, command => command.SlotIndex++, command => command.Count++,
            command => command.ItemId = "犬", command => command.RecipeId = "recipe", command => command.EquipmentSlot++,
            command => command.QuestId = "quest", command => command.SkillId = "skill", command => command.LoadoutSlot++,
            command => command.CharacterClass++, command => command.GatherNodeId = "node",
        ];

        foreach (Action<NormalProgressCommand> change in changes)
        {
            NormalProgressCommand changed = Vector();
            change(changed);
            Assert.NotEqual(baseline, NormalProgressCommandHash.Compute(changed));
        }
    }

    private static NormalProgressCommand Vector() => new()
    {
        Operation = "Gather", CommandEpoch = 0x0102030405060708L, Sequence = 0x1122334455667788L,
        ExpectedProgressRevision = 0, SlotIndex = -1, Count = -2, ItemId = "猫", RecipeId = null!,
        EquipmentSlot = -2, QuestId = "a\0b", SkillId = "é", LoadoutSlot = -3, CharacterClass = -4, GatherNodeId = "木",
    };
}
