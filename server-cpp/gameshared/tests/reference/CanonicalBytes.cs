using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Seamless.Progression;

// The source hashes expose digests only. Capture the specified input independently and require
// its SHA-256 to match the linked canonical hash before exporting the intermediate bytes.
static class CanonicalBytes
{
    private sealed class Writer
    {
        internal MemoryStream Stream { get; } = new();
        internal void Text(string? value) {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? "");
            Int32(bytes.Length);
            Stream.Write(bytes);
        }
        internal void Int32(int value) {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            Stream.Write(bytes);
        }
        internal void Int64(long value) {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(bytes, value);
            Stream.Write(bytes);
        }
    }

    internal static string Normal(NormalProgressCommand command, string digest) {
        var writer = new Writer();
        writer.Text("normal-progress-command-v1");
        writer.Text(command.Operation);
        writer.Int64(command.CommandEpoch);
        writer.Int64(command.Sequence);
        writer.Int64(command.ExpectedProgressRevision);
        writer.Int32(command.SlotIndex);
        writer.Int64(command.Count);
        writer.Text(command.ItemId);
        writer.Text(command.RecipeId);
        writer.Int32(command.EquipmentSlot);
        writer.Text(command.QuestId);
        writer.Text(command.SkillId);
        writer.Int32(command.LoadoutSlot);
        writer.Int32(command.CharacterClass);
        writer.Text(command.GatherNodeId);
        return Export(writer, digest);
    }

    internal static string Placement(ZonePlacementSwitchRequest request, string digest) {
        var writer = new Writer();
        void WritePlacement(ZonePlacementRequest placement) {
            writer.Int32(placement.ProtocolVersion);
            writer.Text(placement.UserId);
            writer.Int64(placement.SessionEpoch);
            writer.Text(placement.AuthSessionId);
            writer.Int64(placement.ConsumerEpoch);
            writer.Text(placement.ConsumerClaimId);
            writer.Text(placement.GatewayInstanceId);
            writer.Int64(placement.RoutingOwnerFencingToken);
            writer.Text(placement.PlacementId);
            writer.Text(placement.ZoneId);
            writer.Text(placement.ZoneName);
        }
        writer.Text("seamless-zone-placement-switch-v1");
        WritePlacement(request.Source);
        WritePlacement(request.Destination);
        writer.Int64(request.SourceFinalSequence);
        writer.Text(request.TransferId);
        writer.Text(request.HandoffId);
        writer.Text(request.HandoffPayloadHash);
        return Export(writer, digest);
    }

    private static string Export(Writer writer, string digest) {
        byte[] bytes = writer.Stream.ToArray();
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Reference bytes do not hash to the linked source digest.");
        return Convert.ToHexString(bytes);
    }
}
