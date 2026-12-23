using GlobalFront.Client.Catalog;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;

namespace GlobalFront.Client.Presentation
{
    /// <summary>Client-side status of an owned building, keyed by the real EntityId.</summary>
    public enum OwnedBuildingStatus : byte
    {
        /// <summary>Not confirmed yet (no fresh private snapshot or no positive proof).</summary>
        Unknown = 0,

        /// <summary>An active construction record exists for this building id.</summary>
        Construction = 1,

        /// <summary>Confirmed completed: production digest entry or fresh non-production rule.</summary>
        Operational = 2,

        /// <summary>Dead (HP ≤ 0), absent from the world, or owned by someone else.</summary>
        DestroyedOrAbsent = 3
    }

    /// <summary>Resolved status plus the exact construction fields when active.</summary>
    public readonly struct OwnedBuildingInfo
    {
        public OwnedBuildingInfo(
            OwnedBuildingStatus status,
            EntityId entity,
            bool isOwnLiveBuilding,
            bool isProductionBlueprint,
            ushort progressMilli,
            byte presentBuilders,
            byte flags,
            ulong snapshotTick)
        {
            Status = status;
            Entity = entity;
            IsOwnLiveBuilding = isOwnLiveBuilding;
            IsProductionBlueprint = isProductionBlueprint;
            ProgressMilli = progressMilli;
            PresentBuilders = presentBuilders;
            Flags = flags;
            SnapshotTick = snapshotTick;
        }

        public OwnedBuildingStatus Status { get; }

        public EntityId Entity { get; }

        public bool IsOwnLiveBuilding { get; }

        public bool IsProductionBlueprint { get; }

        public ushort ProgressMilli { get; }

        public byte PresentBuilders { get; }

        public byte Flags { get; }

        public ulong SnapshotTick { get; }

        public bool IsConstruction => Status == OwnedBuildingStatus.Construction;

        public bool IsOperational => Status == OwnedBuildingStatus.Operational;

        public bool IsUnknown => Status == OwnedBuildingStatus.Unknown;

        public bool IsPowered =>
            (Flags & PlayerConstructionDigestEntry.FlagPowered) != 0;

        public bool IsModular =>
            (Flags & PlayerConstructionDigestEntry.FlagModular) != 0;

        public bool IsFrozen =>
            (Flags & PlayerConstructionDigestEntry.FlagFrozen) != 0;
    }

    /// <summary>
    /// Unified client source of owned-building status (audit subpackage 3A)
    /// shared by <see cref="GlobalFront.Client.UI.ProductionMenuPresenter"/>
    /// and <see cref="UnitSelectionController"/>. Everything is keyed by the
    /// real owner EntityId — never by a reused replication slot and never by
    /// an HP threshold.
    ///
    /// Rules, stated so they can be tested:
    /// <list type="bullet">
    /// <item><description>Dead (HP ≤ 0), absent, or foreign-owned entities are
    /// <see cref="OwnedBuildingStatus.DestroyedOrAbsent"/> and authorize no
    /// owner action.</description></item>
    /// <item><description>An own live building with an active construction
    /// record is <see cref="OwnedBuildingStatus.Construction"/>.</description></item>
    /// <item><description>A production building (factory/barracks) is
    /// <see cref="OwnedBuildingStatus.Operational"/> only when its own entry
    /// exists in the full queue digest (even with QueueCount 0); absence from
    /// the construction list proves nothing.</description></item>
    /// <item><description>A non-production building is Operational only when
    /// the private snapshot is fresh at the current world tick (lag no more
    /// than <see cref="PlayerStateSource.MaxSnapshotLagTicks"/>), has no
    /// construction record and its tick is not older than the world tick at
    /// which the entity was first observed. That rejects an old summary that
    /// never contained a newly placed frame while never requiring the two
    /// channels' ticks to be equal on every frame.</description></item>
    /// <item><description>Everything else is
    /// <see cref="OwnedBuildingStatus.Unknown"/> — fail-closed.</description></item>
    /// </list>
    /// </summary>
    public sealed class OwnedBuildingStateSource
    {
        private readonly IOwnedPlayerStateView _states;
        private readonly ClientReplicationWorld _world;
        private readonly bool[] _positiveFootprintByBlueprint;

        public OwnedBuildingStateSource(
            IOwnedPlayerStateView states,
            ClientReplicationWorld world,
            IBlueprintCatalog blueprints,
            PlayerId localPlayer)
        {
            _states = states;
            _world = world;
            BlueprintFootprintTable.Resolve(blueprints, out _positiveFootprintByBlueprint);
            LocalPlayerId = localPlayer;
        }

        public PlayerId LocalPlayerId { get; set; }

        /// <summary>Authoritative client world tick at the time of resolution.</summary>
        public ulong WorldTick { get; set; }

        public IOwnedPlayerStateView States => _states;

        public OwnedBuildingInfo Resolve(EntityId entity)
        {
            if (entity.IsValid && _world.TryGet(entity, out var state))
            {
                var ownLive = state.IsLive &&
                    state.Health > 0 &&
                    state.Owner == LocalPlayerId;
                var blueprint = state.Blueprint.Value;
                var isBuilding = blueprint < _positiveFootprintByBlueprint.Length &&
                    _positiveFootprintByBlueprint[blueprint];
                var isProduction =
                    FactionRosterCompletenessValidator.IsProductionBuildingBlueprint(blueprint);

                if (!ownLive || !isBuilding)
                {
                    return Result(
                        OwnedBuildingStatus.DestroyedOrAbsent, entity, ownLive, isProduction, default, 0);
                }

                if (_states == null || !_states.HasState || !_states.IsFreshAt(WorldTick))
                {
                    return Result(
                        OwnedBuildingStatus.Unknown, entity, true, isProduction, default, 0);
                }

                if (_states.TryGetConstruction(entity, out var construction))
                {
                    return new OwnedBuildingInfo(
                        OwnedBuildingStatus.Construction,
                        entity,
                        isOwnLiveBuilding: true,
                        isProductionBlueprint: isProduction,
                        construction.ProgressMilli,
                        construction.PresentBuilders,
                        construction.Flags,
                        _states.Tick);
                }

                if (isProduction)
                {
                    if (_states.TryGetDigest(entity, out _))
                    {
                        return Result(
                            OwnedBuildingStatus.Operational, entity, true, true, default, _states.Tick);
                    }

                    return Result(
                        OwnedBuildingStatus.Unknown, entity, true, true, default, _states.Tick);
                }

                // Non-production completed building: no queue digest entry may
                // exist either (a contradictory snapshot is not proof).
                if (_states.TryGetDigest(entity, out _))
                {
                    return Result(
                        OwnedBuildingStatus.Unknown, entity, true, false, default, _states.Tick);
                }

                if (!_world.TryGetObservedTick(entity, out var observedTick))
                {
                    observedTick = 0;
                }

                if (_states.Tick < observedTick)
                {
                    return Result(
                        OwnedBuildingStatus.Unknown, entity, true, false, default, _states.Tick);
                }

                return Result(
                    OwnedBuildingStatus.Operational, entity, true, false, default, _states.Tick);
            }

            return Result(
                OwnedBuildingStatus.DestroyedOrAbsent, entity, false, false, default, 0);
        }

        public bool TryResolve(EntityId entity, out OwnedBuildingInfo info)
        {
            info = Resolve(entity);
            return info.Status != OwnedBuildingStatus.DestroyedOrAbsent;
        }

        public bool IsOwnLiveBuilding(EntityId entity)
        {
            return Resolve(entity).IsOwnLiveBuilding;
        }

        private static OwnedBuildingInfo Result(
            OwnedBuildingStatus status,
            EntityId entity,
            bool ownLive,
            bool production,
            in PlayerConstructionDigestEntry construction,
            ulong tick)
        {
            return new OwnedBuildingInfo(
                status,
                entity,
                ownLive,
                production,
                construction.ProgressMilli,
                construction.PresentBuilders,
                construction.Flags,
                tick);
        }
    }
}
