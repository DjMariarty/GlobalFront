using System;
using System.Buffers.Binary;
using GlobalFront.Core.Model;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;

namespace GlobalFront.Core.Economy
{
    /// <summary>Why a PlayerStateSync body was refused. Values are protocol-significant — never renumber.</summary>
    public enum PlayerStateSyncError : byte
    {
        None = 0,
        TooShort = 1,
        BadVersion = 2,
        TruncatedPayload = 3,
        TooManyEntries = 4,
        TrailingBytes = 5,
        DestinationTooSmall = 6,
        InvalidEntityId = 7,
        InvalidQueueEntry = 8,
        InvalidConstructionEntry = 9,
        DuplicateEntity = 10,
        ContradictoryEntity = 11
    }

    /// <summary>
    /// Binary wire codec for the private PlayerStateSync channel (opcode 15,
    /// Step 5.4.2, v2 in audit subpackage 3A). Little-endian, byte-aligned,
    /// strictly zero-GC on all Span hot paths; validation happens before the
    /// first write so a failing call leaves the destinations untouched.
    ///
    /// Maximum encoded size is 28 + 128 × 13 + 1 + 128 × 12 = 3229 bytes,
    /// which exceeds the 1200-byte datagram budget and therefore relies on the
    /// transport's reliable message fragmentation. Buffers are sized for the
    /// simultaneous maximum of both sections.
    ///
    /// Layout (little-endian):
    ///   [0]      version (2)
    ///   [1..8]   tick (u64)
    ///   [9]      player (u8)
    ///   [10..13] credits (i32)
    ///   [14..17] totalHarvestedCredits (i32)
    ///   [18..21] powerProduced (i32)
    ///   [22..25] powerConsumed (i32)
    ///   [26]     isLowPower (u8, 0/1)
    ///   [27]     queueDigestCount (u8, 0..128)
    ///   entries: { buildingEntityId u64 | queueCount u8 | headBlueprintId u16 | headRemainingTicks u16 } × queueDigestCount
    ///   [next]   constructionCount (u8, 0..128)
    ///   entries: { buildingEntityId u64 | progressMilli u16 | presentBuilders u8 | flags u8 } × constructionCount
    ///
    /// Version 1 carried no construction section and is refused explicitly: a
    /// v1 packet cannot prove the readiness of a building, so accepting it as
    /// current state would let the client act on an unconfirmed frame.
    /// </summary>
    public static class PlayerStateSyncCodec
    {
        /// <summary>Framed-envelope message type (<c>TransportMessageType.PlayerStateSync</c>).</summary>
        public const byte Opcode = 15;

        public const byte Version = 2;

        public const int HeaderSizeBytes = 28;
        public const int EntrySizeBytes = 13;
        public const int ConstructionEntrySizeBytes = 12;

        /// <summary>Digest cap; one entry per production building (Step 5.3.2 registry bound).</summary>
        public const int MaxQueueDigestEntries = SimulationConstants.MaxProductionBuildings;

        /// <summary>Construction cap; one entry per active site (ConstructionRegistry bound).</summary>
        public const int MaxConstructionEntries = ConstructionRegistry.MaxActiveConstructions;

        /// <summary>Largest progress value an active construction record may carry.</summary>
        public const ushort MaxActiveProgressMilli = 999;

        /// <summary>Wire size of a message carrying the given digest and construction counts.</summary>
        public static int GetEncodedSize(int digestCount, int constructionCount = 0)
        {
            return HeaderSizeBytes +
                digestCount * EntrySizeBytes + 1 +
                constructionCount * ConstructionEntrySizeBytes;
        }

        /// <summary>
        /// Encodes the payload plus its queue digest and active construction
        /// records into destination. Returns the number of bytes written, or
        /// -1 when the destination is too small, the payload version/player is
        /// invalid, a section exceeds its cap, or any entry violates the
        /// contract (invalid/duplicate entity id, contradictory queue or
        /// construction record, progress/builders/flags out of range, or the
        /// same entity id appearing in both sections).
        /// </summary>
        public static int Encode(
            Span<byte> destination,
            in PlayerStateSyncPayload payload,
            ReadOnlySpan<PlayerQueueDigestEntry> digest,
            ReadOnlySpan<PlayerConstructionDigestEntry> constructions = default)
        {
            if (destination.Length < GetEncodedSize(digest.Length, constructions.Length) ||
                digest.Length > MaxQueueDigestEntries ||
                constructions.Length > MaxConstructionEntries ||
                payload.Version != Version ||
                !payload.Player.IsValid)
            {
                return -1;
            }

            if (ValidateQueueEntries(digest, constructions) != PlayerStateSyncError.None)
            {
                return -1;
            }

            destination[0] = payload.Version;
            BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(1, 8), payload.Tick);
            destination[9] = payload.Player.Value;
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(10, 4), payload.Credits);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(14, 4), payload.TotalHarvestedCredits);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(18, 4), payload.PowerProduced);
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(22, 4), payload.PowerConsumed);
            destination[26] = payload.IsLowPower ? (byte)1 : (byte)0;
            destination[27] = (byte)digest.Length;

            var offset = HeaderSizeBytes;
            for (var index = 0; index < digest.Length; index++)
            {
                var entry = digest[index];
                BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(offset, 8), entry.BuildingEntityId);
                destination[offset + 8] = (byte)entry.QueueCount;
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset + 9, 2), entry.HeadBlueprintId);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset + 11, 2), entry.HeadRemainingTicks);
                offset += EntrySizeBytes;
            }

            destination[offset++] = (byte)constructions.Length;
            for (var index = 0; index < constructions.Length; index++)
            {
                var entry = constructions[index];
                BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(offset, 8), entry.BuildingEntityId);
                BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(offset + 8, 2), entry.ProgressMilli);
                destination[offset + 10] = entry.PresentBuilders;
                destination[offset + 11] = entry.Flags;
                offset += ConstructionEntrySizeBytes;
            }

            return offset;
        }

        /// <summary>
        /// Decodes a v2 PlayerStateSync body into queue and construction
        /// destination spans. A destination smaller than its declared section
        /// fails with <see cref="PlayerStateSyncError.DestinationTooSmall"/>.
        /// Trailing bytes are rejected — the message is fixed-layout.
        /// </summary>
        public static bool TryDecode(
            ReadOnlySpan<byte> source,
            Span<PlayerQueueDigestEntry> digest,
            Span<PlayerConstructionDigestEntry> constructions,
            out int digestCount,
            out int constructionCount,
            out PlayerStateSyncPayload payload,
            out PlayerStateSyncError error)
        {
            digestCount = 0;
            constructionCount = 0;
            payload = default;

            if (source.Length < HeaderSizeBytes)
            {
                error = PlayerStateSyncError.TooShort;
                return false;
            }

            var version = source[0];
            if (version != Version)
            {
                error = PlayerStateSyncError.BadVersion;
                return false;
            }

            var queueCount = source[27];
            if (queueCount > MaxQueueDigestEntries)
            {
                error = PlayerStateSyncError.TooManyEntries;
                return false;
            }

            var constructionCountOffset = HeaderSizeBytes + queueCount * EntrySizeBytes;
            if (source.Length < constructionCountOffset + 1)
            {
                error = PlayerStateSyncError.TruncatedPayload;
                return false;
            }

            var siteCount = source[constructionCountOffset];
            if (siteCount > MaxConstructionEntries)
            {
                error = PlayerStateSyncError.TooManyEntries;
                return false;
            }

            var required = GetEncodedSize(queueCount, siteCount);
            if (source.Length < required)
            {
                error = PlayerStateSyncError.TruncatedPayload;
                return false;
            }

            if (source.Length > required)
            {
                error = PlayerStateSyncError.TrailingBytes;
                return false;
            }

            if (digest.Length < queueCount || constructions.Length < siteCount)
            {
                error = PlayerStateSyncError.DestinationTooSmall;
                return false;
            }

            var validation = ValidateWireEntries(
                source, queueCount, constructionCountOffset + 1, siteCount);
            if (validation != PlayerStateSyncError.None)
            {
                error = validation;
                return false;
            }

            var tick = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(1, 8));
            var player = new PlayerId(source[9]);
            var credits = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(10, 4));
            var totalHarvested = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(14, 4));
            var powerProduced = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(18, 4));
            var powerConsumed = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(22, 4));
            var isLowPower = source[26] != 0;

            payload = new PlayerStateSyncPayload(
                version, tick, player, credits, totalHarvested, powerProduced, powerConsumed, isLowPower);

            var offset = HeaderSizeBytes;
            for (var index = 0; index < queueCount; index++)
            {
                digest[index] = new PlayerQueueDigestEntry(
                    BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset, 8)),
                    source[offset + 8],
                    BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset + 9, 2)),
                    BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset + 11, 2)));
                offset += EntrySizeBytes;
            }

            offset = constructionCountOffset + 1;
            for (var index = 0; index < siteCount; index++)
            {
                constructions[index] = new PlayerConstructionDigestEntry(
                    BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset, 8)),
                    BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset + 8, 2)),
                    source[offset + 10],
                    source[offset + 11]);
                offset += ConstructionEntrySizeBytes;
            }

            digestCount = queueCount;
            constructionCount = siteCount;
            error = PlayerStateSyncError.None;
            return true;
        }

        /// <summary>
        /// Convenience overload for callers that carry only the queue digest.
        /// A payload containing construction records fails with
        /// <see cref="PlayerStateSyncError.DestinationTooSmall"/> rather than
        /// silently dropping them.
        /// </summary>
        public static bool TryDecode(
            ReadOnlySpan<byte> source,
            Span<PlayerQueueDigestEntry> digest,
            out int digestCount,
            out PlayerStateSyncPayload payload,
            out PlayerStateSyncError error)
        {
            return TryDecode(
                source,
                digest,
                Span<PlayerConstructionDigestEntry>.Empty,
                out digestCount,
                out _,
                out payload,
                out error);
        }

        /// <summary>
        /// Validates one decoded snapshot's two sections against the same
        /// contract the wire decoder enforces: valid unique entity ids,
        /// queue/construction ranges, consistent flags and no entity present
        /// in both sections. Exposed so client storage can re-check a snapshot
        /// before replacing its previous state atomically.
        /// </summary>
        public static PlayerStateSyncError ValidateSnapshot(
            ReadOnlySpan<PlayerQueueDigestEntry> digest,
            ReadOnlySpan<PlayerConstructionDigestEntry> constructions)
        {
            if (digest.Length > MaxQueueDigestEntries ||
                constructions.Length > MaxConstructionEntries)
            {
                return PlayerStateSyncError.TooManyEntries;
            }

            return ValidateQueueEntries(digest, constructions);
        }

        private static PlayerStateSyncError ValidateQueueEntries(
            ReadOnlySpan<PlayerQueueDigestEntry> digest,
            ReadOnlySpan<PlayerConstructionDigestEntry> constructions)
        {
            for (var index = 0; index < digest.Length; index++)
            {
                var entry = digest[index];
                if (!IsValidEntityId(entry.BuildingEntityId))
                {
                    return PlayerStateSyncError.InvalidEntityId;
                }

                if (entry.QueueCount < 0 ||
                    (uint)entry.QueueCount > SimulationConstants.MaxProductionQueueSlots)
                {
                    return PlayerStateSyncError.InvalidQueueEntry;
                }

                if (entry.QueueCount == 0)
                {
                    if (entry.HeadBlueprintId != 0 || entry.HeadRemainingTicks != 0)
                    {
                        return PlayerStateSyncError.InvalidQueueEntry;
                    }
                }
                else if (entry.HeadBlueprintId == 0)
                {
                    return PlayerStateSyncError.InvalidQueueEntry;
                }

                for (var earlier = 0; earlier < index; earlier++)
                {
                    if (digest[earlier].BuildingEntityId == entry.BuildingEntityId)
                    {
                        return PlayerStateSyncError.DuplicateEntity;
                    }
                }
            }

            for (var index = 0; index < constructions.Length; index++)
            {
                var entry = constructions[index];
                var validation = ValidateConstructionEntry(entry);
                if (validation != PlayerStateSyncError.None)
                {
                    return validation;
                }

                for (var earlier = 0; earlier < index; earlier++)
                {
                    if (constructions[earlier].BuildingEntityId == entry.BuildingEntityId)
                    {
                        return PlayerStateSyncError.DuplicateEntity;
                    }
                }

                for (var queueIndex = 0; queueIndex < digest.Length; queueIndex++)
                {
                    if (digest[queueIndex].BuildingEntityId == entry.BuildingEntityId)
                    {
                        return PlayerStateSyncError.ContradictoryEntity;
                    }
                }
            }

            return PlayerStateSyncError.None;
        }

        private static PlayerStateSyncError ValidateWireEntries(
            ReadOnlySpan<byte> source,
            int queueCount,
            int constructionOffset,
            int siteCount)
        {
            var offset = HeaderSizeBytes;
            for (var index = 0; index < queueCount; index++)
            {
                var id = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset, 8));
                var queueLength = source[offset + 8];
                var headBlueprint = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset + 9, 2));
                var headRemaining = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset + 11, 2));
                var entry = new PlayerQueueDigestEntry(id, queueLength, headBlueprint, headRemaining);
                var single = ValidateQueueEntry(entry);
                if (single != PlayerStateSyncError.None)
                {
                    return single;
                }

                for (var earlier = 0; earlier < index; earlier++)
                {
                    var earlierId = BinaryPrimitives.ReadUInt64LittleEndian(
                        source.Slice(HeaderSizeBytes + earlier * EntrySizeBytes, 8));
                    if (earlierId == id)
                    {
                        return PlayerStateSyncError.DuplicateEntity;
                    }
                }

                offset += EntrySizeBytes;
            }

            offset = constructionOffset;
            for (var index = 0; index < siteCount; index++)
            {
                var entry = new PlayerConstructionDigestEntry(
                    BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(offset, 8)),
                    BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset + 8, 2)),
                    source[offset + 10],
                    source[offset + 11]);
                var single = ValidateConstructionEntry(entry);
                if (single != PlayerStateSyncError.None)
                {
                    return single;
                }

                for (var earlier = 0; earlier < index; earlier++)
                {
                    var earlierId = BinaryPrimitives.ReadUInt64LittleEndian(
                        source.Slice(constructionOffset + earlier * ConstructionEntrySizeBytes, 8));
                    if (earlierId == entry.BuildingEntityId)
                    {
                        return PlayerStateSyncError.DuplicateEntity;
                    }
                }

                for (var queueIndex = 0; queueIndex < queueCount; queueIndex++)
                {
                    var queueId = BinaryPrimitives.ReadUInt64LittleEndian(
                        source.Slice(HeaderSizeBytes + queueIndex * EntrySizeBytes, 8));
                    if (queueId == entry.BuildingEntityId)
                    {
                        return PlayerStateSyncError.ContradictoryEntity;
                    }
                }

                offset += ConstructionEntrySizeBytes;
            }

            return PlayerStateSyncError.None;
        }

        private static PlayerStateSyncError ValidateQueueEntry(in PlayerQueueDigestEntry entry)
        {
            if (!IsValidEntityId(entry.BuildingEntityId))
            {
                return PlayerStateSyncError.InvalidEntityId;
            }

            if (entry.QueueCount < 0 ||
                (uint)entry.QueueCount > SimulationConstants.MaxProductionQueueSlots)
            {
                return PlayerStateSyncError.InvalidQueueEntry;
            }

            if (entry.QueueCount == 0)
            {
                return entry.HeadBlueprintId == 0 && entry.HeadRemainingTicks == 0
                    ? PlayerStateSyncError.None
                    : PlayerStateSyncError.InvalidQueueEntry;
            }

            return entry.HeadBlueprintId != 0
                ? PlayerStateSyncError.None
                : PlayerStateSyncError.InvalidQueueEntry;
        }

        private static PlayerStateSyncError ValidateConstructionEntry(
            in PlayerConstructionDigestEntry entry)
        {
            if (!IsValidEntityId(entry.BuildingEntityId))
            {
                return PlayerStateSyncError.InvalidEntityId;
            }

            if (entry.ProgressMilli > MaxActiveProgressMilli)
            {
                return PlayerStateSyncError.InvalidConstructionEntry;
            }

            if (entry.PresentBuilders > ConstructionRegistry.MaxGlaWorkers)
            {
                return PlayerStateSyncError.InvalidConstructionEntry;
            }

            if ((entry.Flags & ~PlayerConstructionDigestEntry.ValidFlags) != 0)
            {
                return PlayerStateSyncError.InvalidConstructionEntry;
            }

            // DozerWorker sites are autonomous: a player-wide LowPower blackout
            // never freezes them, so the only valid frozen reason for them is an
            // empty work radius. Modular sites are powered or frozen by the grid.
            if (entry.IsModular)
            {
                if (entry.IsFrozen == entry.IsPowered)
                {
                    return PlayerStateSyncError.InvalidConstructionEntry;
                }
            }
            else
            {
                if (!entry.IsPowered)
                {
                    return PlayerStateSyncError.InvalidConstructionEntry;
                }

                if (entry.IsFrozen != (entry.PresentBuilders == 0))
                {
                    return PlayerStateSyncError.InvalidConstructionEntry;
                }
            }

            return PlayerStateSyncError.None;
        }

        private static bool IsValidEntityId(ulong value) => value != 0 && value <= long.MaxValue;
    }
}
