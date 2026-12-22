using System;
using GlobalFront.Core.Model;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Visibility;

namespace GlobalFront.Server.Replication
{
    /// <summary>
    /// Fog-of-war implementation of <see cref="IReplicationFilter"/>
    /// (ADR-014, OD-39): wraps <see cref="VisibilityEngine"/> and
    /// <see cref="VisibilityHistoryRing"/> and exposes the per-tick visibility
    /// sets of every player.
    ///
    /// <see cref="UpdateTick"/> copies the authoritative capture into one
    /// preallocated <see cref="VisibilityUnitSnapshot"/> buffer, runs the
    /// engine into a preallocated mask array and records the masks for the
    /// target tick. Neither the copy nor the query allocates.
    ///
    /// Mask bits are dense live-unit slots 0..1023, not real entity ids: each
    /// tick the live snapshots (supplied in ascending entity-id order) receive
    /// slots 0..count-1 and the same record stores the slot owner table in
    /// <see cref="VisibilityHistoryRing"/>. Valid high ids such as 1025 or
    /// 2048 are therefore replicated normally and never counted in
    /// <see cref="IgnoredUnitCount"/>; only an invalid id 0 or a live count
    /// beyond the 1024-slot capacity is ignored (fail-closed).
    ///
    /// Units with <c>CurrentHealth &lt;= 0</c> are excluded from the vision
    /// world entirely: a dead unit is neither a sight source nor part of any
    /// player's view. The authoritative roster keeps the corpse record, but a
    /// corpse that kept opening the fog around its own position was a free
    /// reconnaissance source (audit P1-03, OD-39). The defined policy is that
    /// destroyed units leave the replicated view on the tick they die.
    ///
    /// Disabling the filter stops both the visibility computation and mask
    /// recording; the emitter then streams the global world. Re-enabling it
    /// mid-match leaves older mask ticks missing, which simply routes affected
    /// receivers through a fresh keyframe.
    /// </summary>
    public sealed class FogOfWarReplicationFilter : IReplicationFilter, IVisibilityEntitySetFilter
    {
        private readonly VisibilityEngine _engine;
        private readonly VisibilityHistoryRing _history;
        private readonly VisibilityUnitSnapshot[] _units =
            new VisibilityUnitSnapshot[VisibilityEngine.MaxTrackedUnits];
        private readonly EntityId[] _slotOwners =
            new EntityId[VisibilityHistoryRing.SlotOwnerCapacity];
        private readonly BitMask1024[] _masks = new BitMask1024[VisibilityEngine.MaxPlayers + 1];
        private readonly int _sightRadiusMm;

        /// <summary>
        /// Creates a filter. <paramref name="sightRadiusMm"/> must match the
        /// radius the game rules use; the default is the simulation contract.
        /// </summary>
        public FogOfWarReplicationFilter(
            bool enabled = true,
            int sightRadiusMm = SimulationConstants.DefaultSightRadiusMm)
        {
            if (sightRadiusMm < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sightRadiusMm));
            }

            IsEnabled = enabled;
            _sightRadiusMm = sightRadiusMm;
            _engine = new VisibilityEngine();
            _history = new VisibilityHistoryRing();
        }

        /// <inheritdoc />
        public bool IsEnabled { get; set; }

        /// <summary>The underlying visibility math (diagnostics/configuration).</summary>
        public VisibilityEngine Engine => _engine;

        /// <summary>The retained per-tick masks (diagnostics).</summary>
        public VisibilityHistoryRing History => _history;

        /// <summary>Units skipped because of an invalid id 0 or a live count beyond 1024 slots.</summary>
        public int IgnoredUnitCount { get; private set; }

        /// <summary>Marks a player as a team member; allies become mutually visible.</summary>
        public void SetPlayerTeam(PlayerId player, TeamId team) => _engine.SetPlayerTeam(player, team);

        /// <summary>Drops every team mapping: only a player's own units are visible.</summary>
        public void ClearPlayerTeams() => _engine.ClearPlayerTeams();

        /// <inheritdoc />
        public void UpdateTick(ulong tick, ReadOnlySpan<ServerUnitSnapshot> world, int unitCount)
        {
            if (!IsEnabled)
            {
                return;
            }

            if (unitCount < 0 || unitCount > world.Length)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(unitCount), unitCount, "Unit count must fit the input span.");
            }

            var count = 0;
            for (var index = 0; index < unitCount; index++)
            {
                var unit = world[index];
                var entityValue = unit.Entity.Value;
                if (entityValue == 0 || count >= _units.Length)
                {
                    IgnoredUnitCount++;
                    continue;
                }

                if (unit.CurrentHealth <= 0)
                {
                    // A corpse must not grant vision (audit P1-03): skipping it
                    // here removes it as a sight source in every rule of the
                    // engine, including the own-visible rule.
                    continue;
                }

                // The source supplies live snapshots in ascending entity-id
                // order; dense slots follow that order so the owner table stays
                // sorted and binary search stays bounded.
                _slotOwners[count] = unit.Entity;
                _units[count++] = new VisibilityUnitSnapshot(
                    unit.Entity, unit.Owner, unit.Position);
            }

            _engine.CalculateVisibilityForSlots(
                new ReadOnlySpan<VisibilityUnitSnapshot>(_units, 0, count),
                count,
                _masks,
                _sightRadiusMm);
            _history.RecordTick(tick, _masks, _slotOwners, count);
        }

        /// <inheritdoc />
        public bool TryGetVisibilityMask(ulong tick, PlayerId player, out BitMask1024 mask)
        {
            if (!IsEnabled)
            {
                mask = default;
                return false;
            }

            return _history.TryGetVisibility(tick, player, out mask);
        }

        /// <inheritdoc />
        public bool IsVisible(ulong tick, PlayerId player, EntityId entity) =>
            IsEnabled && _history.IsVisible(tick, player, entity);

        /// <inheritdoc />
        public bool TryCopyVisibleEntities(
            ulong tick,
            PlayerId player,
            Span<EntityId> destination,
            out int count)
        {
            if (!IsEnabled)
            {
                count = 0;
                return false;
            }

            return _history.TryCopyVisibleEntities(tick, player, destination, out count);
        }
    }
}
