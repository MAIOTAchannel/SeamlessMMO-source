using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Seamless.Progression;

/// <summary>
/// Stable idempotency hash for one normal-progress command.
/// The binary domain, field order, UTF-8 length prefixes, and uppercase digest are persisted in
/// normal_command_result and must remain compatible with existing rows.
/// </summary>
internal static class NormalProgressCommandHash
{
    internal static string Compute(NormalProgressCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Int32(int value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            hash.AppendData(bytes);
        }
        void Int64(long value)
        {
            Span<byte> bytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            hash.AppendData(bytes);
        }
        void Text(string? value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            Int32(bytes.Length);
            hash.AppendData(bytes);
        }

        Text("normal-progress-command-v1");
        Text(command.Operation);
        Int64(command.CommandEpoch);
        Int64(command.Sequence);
        Int64(command.ExpectedProgressRevision);
        Int32(command.SlotIndex);
        Int64(command.Count);
        Text(command.ItemId);
        Text(command.RecipeId);
        Int32(command.EquipmentSlot);
        Text(command.QuestId);
        Text(command.SkillId);
        Int32(command.LoadoutSlot);
        Int32(command.CharacterClass);
        Text(command.GatherNodeId);
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
