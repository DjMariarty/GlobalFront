using System;
using GlobalFront.Core.Model;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Visibility;

namespace GlobalFront.Server.Replication
{
    /// <summary>
    /// Retained per-tick visibility masks (ADR-014, Step 4.3.1).
    ///
    /// A receiver that acknowledges a baseline at tick B and a target at tick T
    /// must be able to rebuild the set of units it is allowed to know at every
    /// tick of <c>(B, T]</c>. Recomputing that set from live positions is not
    /// possible after the fact, so the authoritative server stores one
    /// <see cref="BitMask1024"/> per player per tick for the same 120-tick
    /// window as <see cref="ReplicationHistoryRing"/>.
    ///
    /// Storage: <see cref="Capacity"/> x <see cref="PlayerMaskCapacity"/>
    /// masks (120 x 10 x 128 B = 150 KB), allocated once in the constructor.
    /// Eviction matches the delta ring: recording more than 120 ticks drops
    /// the oldest one, after which <see cref="TryGetVisibility"/> for that
    /// tick returns false and the receiver must be re-based.
    ///
    /// Zero-GC: recording copies masks into a preallocated slot and lookup
    /// copies one mask out; neither call allocates.
    /// </summary>
    public sealed class VisibilityHistoryRing
    {
        /// <summary>Retained ticks, fixed by ADR-010 (6 s at 20 Hz).</summary>
        public const int Capacity = 120;

        /// <summary>Masks stored per tick, one per valid <see cref="PlayerId"/>.</summary>
        public const int PlayerMaskCapacity = SimulationConstants.MaxPlayers;

        /// <summary>
        /// Slot-owner entries stored per tick, one per dense mask slot. Shared
        /// by every player on that tick; 120 x 1024 x 8 B = 960 KiB, allocated
        /// once and independent of the highest entity id used by the match.
        /// </summary>
        public const int SlotOwnerCapacity = SimulationConstants.MaxUnitsPerMatch;

        private readonly BitMask1024[] _masks = new BitMask1024[Capacity * PlayerMaskCapacity];
        private readonly ulong[] _slotOwners = new ulong[Capacity * SlotOwnerCapacity];
        private readonly int[] _slotCounts = new int[Capacity];
        private readonly ulong[] _ticks = new ulong[Capacity];

        private int _head;
        private int _count;
        private ulong _newestTick;
        private ulong _evictedThroughTick;

        /// <summary>Number of ticks currently retained.</summary>
        public int Count => _count;

        /// <summary>Oldest retained tick, or 0 while the ring is empty.</summary>
        public ulong OldestTick => _count == 0 ? 0UL : _ticks[_head];

        /// <summary>Newest recorded tick, or 0 while the ring is empty.</summary>
        public ulong NewestTick => _newestTick;

        /// <summary>Highest tick that has been evicted (0 = nothing evicted).</summary>
        public ulong EvictedThroughTick => _evictedThroughTick;

        public bool HasEvicted => _evictedThroughTick != 0UL;

        /// <summary>Records ignored because their tick was not newer than the last one.</summary>
        public int IgnoredRecordCount { get; private set; }

        /// <summary>
        /// Stores one tick's masks. <paramref name="playerMasks"/> is indexed by
        /// <see cref="PlayerId.Value"/> like the
        /// <see cref="VisibilityEngine"/> output: index 0 is ignored and the
        /// span must hold at least <see cref="SimulationConstants.MaxPlayers"/>
        /// + 1 entries.
        ///
        /// The ring is forward-only: a tick that is not newer than the last
        /// recorded one is ignored (counted in
        /// <see cref="IgnoredRecordCount"/>). Recording more than
        /// <see cref="Capacity"/> ticks evicts the oldest one.
        /// </summary>
        public void RecordTick(ulong tick, ReadOnlySpan<BitMask1024> playerMasks)
        {
            RecordTickCore(tick, playerMasks, ReadOnlySpan<EntityId>.Empty, 0);
        }

        /// <summary>
        /// Stores one tick's masks together with the slot-owner table that maps
        /// dense mask bits 0..<paramref name="slotCount"/>-1 back to real
        /// entity ids. <paramref name="slotOwners"/> must be strictly ascending
        /// by entity id (the visibility source receives the live units in that
        /// order), so lookups can use a bounded binary search. Masks and owners
        /// are recorded or ignored as one atomic history entry.
        /// </summary>
        public void RecordTick(
            ulong tick,
            ReadOnlySpan<BitMask1024> playerMasks,
            ReadOnlySpan<EntityId> slotOwners,
            int slotCount)
        {
            if (slotCount < 0 || slotCount > SlotOwnerCapacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(slotCount), slotCount,
                    "Slot owner count must fit the 1024-slot visibility mask.");
            }

            if (slotOwners.Length < slotCount)
            {
                throw new ArgumentException(
                    "Slot owners must provide an entry for every active slot.",
                    nameof(slotOwners));
            }

            RecordTickCore(tick, playerMasks, slotOwners, slotCount);
        }

        private void RecordTickCore(
            ulong tick,
            ReadOnlySpan<BitMask1024> playerMasks,
            ReadOnlySpan<EntityId> slotOwners,
            int slotCount)
        {
            if (playerMasks.Length < PlayerMaskCapacity + 1)
            {
                throw new ArgumentException(
                    "Visibility masks must be indexed by PlayerId.Value and hold MaxPlayers + 1 entries.",
                    nameof(playerMasks));
            }

            if (_count > 0 && tick <= _newestTick)
            {
                IgnoredRecordCount++;
                return;
            }

            if (_count == Capacity)
            {
                _evictedThroughTick = _ticks[_head];
                _head = (_head + 1) % Capacity;
                _count--;
            }

            var slot = PhysicalIndex(_count);
            var maskBase = slot * PlayerMaskCapacity;
            for (var playerValue = 1; playerValue <= PlayerMaskCapacity; playerValue++)
            {
                _masks[maskBase + playerValue - 1] = playerMasks[playerValue];
            }

            var ownerBase = slot * SlotOwnerCapacity;
            var previousOwnerCount = _slotCounts[slot];
            if (previousOwnerCount > 0)
            {
                Array.Clear(_slotOwners, ownerBase, previousOwnerCount);
            }

            for (var index = 0; index < slotCount; index++)
            {
                _slotOwners[ownerBase + index] = slotOwners[index].Value;
            }

            _slotCounts[slot] = slotCount;
            _ticks[slot] = tick;
            _count++;
            _newestTick = tick;
        }

        /// <summary>
        /// Returns the stored mask of one player at one tick. False when the
        /// tick is not retained (never recorded, evicted) or the player is
        /// invalid.
        /// </summary>
        public bool TryGetVisibility(ulong tick, PlayerId player, out BitMask1024 mask)
        {
            mask = default;
            if (!player.IsValid || !TryFindLogicalIndex(tick, out var logicalIndex))
            {
                return false;
            }

            var slot = PhysicalIndex(logicalIndex);
            mask = _masks[(slot * PlayerMaskCapacity) + player.Value - 1];
            return true;
        }

        /// <summary>
        /// Exact-tick visibility of one real entity id for one player: finds
        /// the entity's dense slot in that tick's sorted owner table and reads
        /// the corresponding mask bit. Missing history, an entity not present
        /// on that tick (unborn or already dead), and absent slot ownership
        /// all return false.
        /// </summary>
        public bool IsVisible(ulong tick, PlayerId player, EntityId entity)
        {
            var entityValue = entity.Value;
            if (entityValue == 0 || !player.IsValid ||
                !TryFindLogicalIndex(tick, out var logicalIndex))
            {
                return false;
            }

            var physical = PhysicalIndex(logicalIndex);
            var ownerCount = _slotCounts[physical];
            var ownerIndex = FindSlotOwner(physical * SlotOwnerCapacity, ownerCount, entityValue);
            if (ownerIndex < 0)
            {
                return false;
            }

            var mask = _masks[(physical * PlayerMaskCapacity) + player.Value - 1];
            return mask.IsSet(ownerIndex);
        }

        /// <summary>
        /// Copies the visible entity ids of one player at one exact tick in
        /// strictly ascending order. Returns false when the tick/player is not
        /// available or the destination cannot hold the result (callers treat
        /// that as a re-base, never as an empty visible set).
        /// </summary>
        public bool TryCopyVisibleEntities(
            ulong tick,
            PlayerId player,
            Span<EntityId> destination,
            out int count)
        {
            count = 0;
            if (!player.IsValid || !TryFindLogicalIndex(tick, out var logicalIndex))
            {
                return false;
            }

            var physical = PhysicalIndex(logicalIndex);
            var ownerCount = _slotCounts[physical];
            var ownerBase = physical * SlotOwnerCapacity;
            var mask = _masks[(physical * PlayerMaskCapacity) + player.Value - 1];
            for (var slot = 0; slot < ownerCount; slot++)
            {
                if (!mask.IsSet(slot))
                {
                    continue;
                }

                if (count >= destination.Length)
                {
                    return false;
                }

                destination[count++] = new EntityId(_slotOwners[ownerBase + slot]);
            }

            return true;
        }

        private int FindSlotOwner(int ownerBase, int ownerCount, ulong entityValue)
        {
            var low = 0;
            var high = ownerCount - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                var owner = _slotOwners[ownerBase + middle];
                if (owner == entityValue)
                {
                    return middle;
                }

                if (owner < entityValue)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return -1;
        }

        public bool ContainsTick(ulong tick) => TryFindLogicalIndex(tick, out _);

        /// <summary>
        /// Drops the retained history and the diagnostics, e.g. between
        /// matches. Storage stays allocated.
        /// </summary>
        public void Clear()
        {
            for (var index = 0; index < _masks.Length; index++)
            {
                _masks[index].ClearAll();
            }

            Array.Clear(_slotOwners, 0, _slotOwners.Length);
            Array.Clear(_slotCounts, 0, _slotCounts.Length);

            for (var index = 0; index < Capacity; index++)
            {
                _ticks[index] = 0UL;
            }

            _head = 0;
            _count = 0;
            _newestTick = 0UL;
            _evictedThroughTick = 0UL;
            IgnoredRecordCount = 0;
        }

        public override string ToString() =>
            $"VisibilityRing(count={_count}/{Capacity}, oldest={OldestTick}, newest={NewestTick}, " +
            $"evictedThrough={_evictedThroughTick}, ignored={IgnoredRecordCount})";

        private int PhysicalIndex(int logicalIndex) => (_head + logicalIndex) % Capacity;

        private bool TryFindLogicalIndex(ulong tick, out int logicalIndex)
        {
            logicalIndex = -1;
            if (_count == 0)
            {
                return false;
            }

            // Retained ticks are strictly ascending in logical order.
            var low = 0;
            var high = _count - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                var middleTick = _ticks[PhysicalIndex(middle)];
                if (middleTick == tick)
                {
                    logicalIndex = middle;
                    return true;
                }

                if (middleTick < tick)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return false;
        }
    }
}
