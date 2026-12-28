using Seamless.Progression;
using System;
using System.Collections.Generic;
using System.Linq;

namespace GatewayServer
{
    /// <summary>VS-00 の read-only 進行観測値を Client と同じ安定形式で作ります。</summary>
    internal static class DevelopmentProgressProbe
    {
        internal static DevelopmentProgressProbePacket Build(InventoryService inventories, QuestService quests, string userId)
        {
            IReadOnlyList<InventorySlotSnapshot> slots = inventories.GetSlotSnapshots(userId);
            IReadOnlyList<QuestSnapshot> snapshots = quests.GetAllSnapshots(userId);
            return new DevelopmentProgressProbePacket
            {
                InventoryDigest = string.Join("|", slots.OrderBy(slot => slot.SlotIndex)
                    .Select(slot => $"{slot.SlotIndex}:{slot.ItemId}:{slot.Count}")),
                QuestDigest = string.Join("|", snapshots.OrderBy(snapshot => snapshot.QuestId, StringComparer.Ordinal)
                    .Select(snapshot => $"{snapshot.QuestId}:{(int)snapshot.Status}:{string.Join(",", snapshot.Objectives.OrderBy(objective => objective.Index).Select(objective => $"{objective.Progress}:{objective.Required}"))}")),
                HasNonEmptyInventory = slots.Any(slot => !string.IsNullOrEmpty(slot.ItemId) && slot.Count > 0),
                HasQuestProgress = snapshots.Any(snapshot => snapshot.Status != QuestStatus.Available || snapshot.Objectives.Any(objective => objective.Progress > 0)),
            };
        }

        /// <summary>
        /// remote-progress の canonical snapshot を、Client が state bundle から組み立てる形式と同じ
        /// VS-00 digest に投影します。snapshot は admission/command projection 済みの cache ですが、
        /// probe は currently installed/projected canonical snapshot を live DB の再読込みなしに catalog と照合し、完全な投影だけを応答に使います。
        /// </summary>
        internal static bool TryBuildRemote(PlayerSnapshot? snapshot, QuestCatalog catalog, out DevelopmentProgressProbePacket probe)
        {
            probe = new DevelopmentProgressProbePacket();
            if (snapshot is null || catalog is null || snapshot.Inventory is null || snapshot.Quests is null)
                return false;

            try
            {
                Dictionary<int, ProgressInventoryStack> inventory = new();
                foreach (ProgressInventoryStack stack in snapshot.Inventory)
                {
                    if (stack is null || stack.Slot < 0 || stack.Slot >= 24 || !inventory.TryAdd(stack.Slot, stack))
                        return false;
                }

                Dictionary<string, ProgressQuestSnapshot> accepted = new(StringComparer.Ordinal);
                foreach (ProgressQuestSnapshot quest in snapshot.Quests)
                {
                    if (quest is null || quest.ObjectiveCounts is null || !catalog.TryGet(quest.QuestId, out QuestDefinition definition) ||
                        quest.ObjectiveCounts.Length > definition.Objectives.Count ||
                        !accepted.TryAdd(quest.QuestId, quest))
                        return false;
                }

                var inventoryRows = new List<string>(24);
                bool nonEmptyInventory = false;
                for (int slot = 0; slot < 24; slot++)
                {
                    inventory.TryGetValue(slot, out ProgressInventoryStack? stack);
                    string itemId = stack?.ItemId ?? string.Empty;
                    long quantity = stack?.Quantity ?? 0L;
                    inventoryRows.Add($"{slot}:{itemId}:{quantity}");
                    nonEmptyInventory |= !string.IsNullOrEmpty(itemId) && quantity > 0;
                }

                var questRows = new List<string>(catalog.Quests.Count);
                bool hasQuestProgress = false;
                foreach (QuestDefinition definition in catalog.Quests.OrderBy(quest => quest.Id, StringComparer.Ordinal))
                {
                    accepted.TryGetValue(definition.Id, out ProgressQuestSnapshot? quest);
                    int status = quest?.Status ?? (int)QuestStatus.Available;
                    long[] counts = quest?.ObjectiveCounts ?? new long[definition.Objectives.Count];
                    questRows.Add($"{definition.Id}:{status}:{string.Join(",", counts.Select((progress, index) => $"{progress}:{definition.Objectives[index].RequiredCount}"))}");
                    hasQuestProgress |= status != (int)QuestStatus.Available || counts.Any(progress => progress > 0);
                }

                probe = new DevelopmentProgressProbePacket
                {
                    InventoryDigest = string.Join("|", inventoryRows),
                    QuestDigest = string.Join("|", questRows),
                    HasNonEmptyInventory = nonEmptyInventory,
                    HasQuestProgress = hasQuestProgress,
                };
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }
}
