using System;
using GlobalFront.Core.Model;
using GlobalFront.Core.Structures;

namespace GlobalFront.Core.Economy
{
    /// <summary>
    /// Shared zero-GC builder for the private player-state snapshot (v2).
    /// Both the network emitter and the local authoritative client path fill
    /// their preallocated destinations through this type so the two paths
    /// encode the same contract: every registered production building of the
    /// owner (including empty queues) up to 128 entries, and every active
    /// construction site of the owner with the real building entity id,
    /// progress, present builders and power/freeze flags.
    /// </summary>
    public static class PlayerStateSnapshotBuilder
    {
        public static int BuildQueueDigest(
            ProductionQueueRegistry production,
            PlayerId player,
            Span<PlayerQueueDigestEntry> destination)
        {
            if (production == null || destination.Length == 0 || !player.IsValid)
            {
                return 0;
            }

            var count = 0;
            var limit = destination.Length < PlayerStateSyncCodec.MaxQueueDigestEntries
                ? destination.Length
                : PlayerStateSyncCodec.MaxQueueDigestEntries;
            for (var index = 0; index < production.Count && count < limit; index++)
            {
                var building = production.GetAt(index);
                if (building.Owner != player)
                {
                    continue;
                }

                ushort headBlueprintId = 0;
                ushort headRemainingTicks = 0;
                if (building.QueueCount > 0 &&
                    production.TryGetQueueItem(building.BuildingEntityId, 0, out var head))
                {
                    headBlueprintId = head.BlueprintId;
                    headRemainingTicks = head.RemainingTicks;
                }

                destination[count++] = new PlayerQueueDigestEntry(
                    building.BuildingEntityId,
                    building.QueueCount,
                    headBlueprintId,
                    headRemainingTicks);
            }

            return count;
        }

        public static int BuildConstructionDigest(
            ConstructionRegistry construction,
            PlayerId player,
            Span<PlayerConstructionDigestEntry> destination)
        {
            if (construction == null || destination.Length == 0 || !player.IsValid)
            {
                return 0;
            }

            var count = 0;
            var limit = destination.Length < PlayerStateSyncCodec.MaxConstructionEntries
                ? destination.Length
                : PlayerStateSyncCodec.MaxConstructionEntries;
            for (var index = 0; index < construction.Count && count < limit; index++)
            {
                var site = construction.GetAt(index);
                if (site.Owner != player ||
                    site.IsCompleted ||
                    site.BuildProgressMilli >= ConstructionRegistry.CompletedMilli)
                {
                    continue;
                }

                var progress = site.BuildProgressMilli < 0
                    ? (ushort)0
                    : (ushort)site.BuildProgressMilli;
                if (progress > PlayerStateSyncCodec.MaxActiveProgressMilli)
                {
                    progress = PlayerStateSyncCodec.MaxActiveProgressMilli;
                }

                var present = site.PresentBuilders < 0
                    ? (byte)0
                    : (byte)(site.PresentBuilders > byte.MaxValue ? byte.MaxValue : site.PresentBuilders);
                if (present > ConstructionRegistry.MaxGlaWorkers)
                {
                    present = (byte)ConstructionRegistry.MaxGlaWorkers;
                }

                var flags = (byte)0;
                if (site.IsPowered)
                {
                    flags |= PlayerConstructionDigestEntry.FlagPowered;
                }

                if (site.Method == ConstructionMethod.Modular)
                {
                    flags |= PlayerConstructionDigestEntry.FlagModular;
                }

                if (site.IsFrozen)
                {
                    flags |= PlayerConstructionDigestEntry.FlagFrozen;
                }

                destination[count++] = new PlayerConstructionDigestEntry(
                    site.BuildingEntityId,
                    progress,
                    present,
                    flags);
            }

            return count;
        }

        public static PlayerStateSyncPayload BuildPayload(
            ulong tick,
            PlayerId player,
            in PlayerEconomyState economy,
            in PlayerPowerState power)
        {
            return new PlayerStateSyncPayload(
                PlayerStateSyncCodec.Version,
                tick,
                player,
                economy.Credits,
                economy.TotalHarvestedCredits,
                power.Produced,
                power.Consumed,
                power.IsLowPower);
        }
    }
}
