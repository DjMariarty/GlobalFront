using System;
using System.Collections.Generic;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using GlobalFront.Server.Replication;

namespace GlobalFront.Server
{
    /// <summary>
    /// Reason why the authoritative server refused a client command.
    /// </summary>
    public enum MatchCommandRejection : byte
    {
        None = 0,
        MatchOver = 1,
        HeaderRejected = 2,
        DuplicateSequence = 3,
        UnsupportedCommandType = 4,
        InvalidPayload = 5,
        UnknownEntity = 6,
        NotEntityOwner = 7,
        EntityNotAlive = 8,
        FormationOutOfBounds = 9,

        /// <summary>
        /// Phase 2.4 (ADR-008): the session gate refused the command before
        /// it reached match-level validation (unknown/disconnected session,
        /// identity mismatch, or match not running). The detailed reason is
        /// reported by the session layer as SessionRejection.
        /// </summary>
        SessionRejected = 10,

        /// <summary>
        /// Phase 1.0 sprint 5: the attack target belongs to a player this
        /// relation does not consider an enemy, so the order is refused at the
        /// command path instead of relying on the downstream target-clearing
        /// gates to suppress the damage.
        /// </summary>
        FriendlyTarget = 11,

        /// <summary>
        /// Phase 4 (ADR-014, OD-41): The attack target is hidden in the fog of
        /// war for the commanding player at the time of order submission.
        /// </summary>
        TargetInFogOfWar = 12,

        /// <summary>
        /// Step 5.5.2: the wire command carried a BlueprintId the blueprint
        /// catalog does not know (or BlueprintId.None).
        /// </summary>
        UnknownBlueprint = 13,

        /// <summary>
        /// Step 5.5.2: the factory's production queue is full
        /// (<see cref="ProductionRejection.QueueFull"/>).
        /// </summary>
        ProductionQueueFull = 14,

        /// <summary>
        /// Step 5.5.2: the target building has not finished construction
        /// (<see cref="ProductionRejection.BuildingNotCompleted"/>).
        /// </summary>
        BuildingNotCompleted = 15,

        /// <summary>
        /// Step 5.5.2: construction could not start — geometry, funds, roster
        /// or power refused the placement (<see cref="ConstructionStartRejection"/>
        /// other than None).
        /// </summary>
        ConstructionRejected = 16,

        /// <summary>
        /// Step 5.5.3: the wire Build command names a builder, and the roster
        /// has one for every faction — building from thin air is refused.
        /// </summary>
        BuilderRequired = 17,

        /// <summary>
        /// Step 5.5.3: China's hacker roster is capped at the 4-Internet-Center
        /// ceiling (4 centers x 4 hackers).
        /// </summary>
        HackerCapacityReached = 18,

        /// <summary>
        /// M2 remediation (P1-04): the build/produce cost exceeds the player's
        /// credit balance. The first state mutation on the build/produce paths
        /// is the credit debit, so a rejected order leaves the world, the
        /// entity counter and the wallet untouched.
        /// Append-only: the byte travels the wire inside CommandAck.
        /// </summary>
        InsufficientFunds = 19,

        /// <summary>
        /// M2 remediation (P1-08): the blueprint belongs to another faction
        /// than the commanding player's (neutral <see cref="FactionId.None"/>
        /// rows stay orderable by everyone). Append-only: the byte travels
        /// the wire inside CommandAck.
        /// </summary>
        FactionMismatch = 20
    }

    /// <summary>
    /// Immutable view of a single authoritative unit, used by tests and by
    /// future snapshot serialization.
    /// </summary>
    public readonly struct ServerUnitSnapshot : IEquatable<ServerUnitSnapshot>
    {
        public ServerUnitSnapshot(
            EntityId entity,
            PlayerId owner,
            WorldPointMm position,
            int currentHealth,
            bool hasMoveTarget,
            WorldPointMm moveTarget,
            EntityId attackTarget,
            bool autoAcquireEnemies,
            byte unitKind = UnitKinds.Unknown,
            ushort blueprintId = 0)
        {
            Entity = entity;
            Owner = owner;
            Position = position;
            CurrentHealth = currentHealth;
            HasMoveTarget = hasMoveTarget;
            MoveTarget = moveTarget;
            AttackTarget = attackTarget;
            AutoAcquireEnemies = autoAcquireEnemies;
            UnitKind = unitKind;
            BlueprintId = blueprintId;
        }

        public EntityId Entity { get; }

        public PlayerId Owner { get; }

        public WorldPointMm Position { get; }

        public int CurrentHealth { get; }

        public bool HasMoveTarget { get; }

        public WorldPointMm MoveTarget { get; }

        public EntityId AttackTarget { get; }

        public bool AutoAcquireEnemies { get; }

        /// <summary>
        /// OD-29 archetype id (<see cref="UnitKinds"/>) replicated to clients so
        /// presentation can resolve mesh, ring radius and maximum health. Carried
        /// for replication only: it is not part of the deterministic state and not
        /// mixed into <c>StateChecksum</c>.
        /// </summary>
        public byte UnitKind { get; }

        /// <summary>
        /// Step 5.5.2 blueprint registry identity this entity was produced from,
        /// 0 when the spawn path never resolved a blueprint (initial rosters,
        /// construction frames). Carried for replication only, like
        /// <see cref="UnitKind"/>: not deterministic state, never mixed into
        /// <c>StateChecksum</c>.
        /// </summary>
        public ushort BlueprintId { get; }

        public bool Equals(ServerUnitSnapshot other) =>
            Entity == other.Entity &&
            Owner == other.Owner &&
            Position == other.Position &&
            CurrentHealth == other.CurrentHealth &&
            HasMoveTarget == other.HasMoveTarget &&
            MoveTarget == other.MoveTarget &&
            AttackTarget == other.AttackTarget &&
            AutoAcquireEnemies == other.AutoAcquireEnemies &&
            UnitKind == other.UnitKind &&
            BlueprintId == other.BlueprintId;

        public override bool Equals(object obj) =>
            obj is ServerUnitSnapshot other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Entity, Owner, Position, CurrentHealth);

        public override string ToString() =>
            $"Unit {Entity} owner {Owner} at {Position} hp {CurrentHealth}";
    }

    /// <summary>
    /// Production blueprint for a unit archetype until the full blueprint
    /// registry (Step 5.5) lands: what the server spawns when a queued order
    /// finishes. Integer-only fields.
    /// </summary>
    public readonly struct ProducedUnitBlueprint
    {
        public ProducedUnitBlueprint(CombatStats stats, int speedMmPerTick, byte unitKind, bool autoAcquire = true)
        {
            Stats = stats;
            SpeedMmPerTick = speedMmPerTick;
            UnitKind = unitKind;
            AutoAcquire = autoAcquire;
        }

        public CombatStats Stats { get; }

        public int SpeedMmPerTick { get; }

        public byte UnitKind { get; }

        public bool AutoAcquire { get; }
    }

    /// <summary>
    /// Audit finding 03 (P0), subpackage 1B: the outcome of executing one
    /// deferred command at its scheduled tick. Acceptance (a <c>None</c>
    /// CommandAck) only books the command into the schedule; this result
    /// reports whether the world actually changed at T. Internal observation
    /// only — it never travels the wire. There is no late-rejection protocol:
    /// a client that receives an accepting ack cannot learn a subsequent
    /// dynamic refusal from the server (see the subpackage report for this
    /// client-visible limitation).
    /// </summary>
    public readonly struct CommandExecutionResult
    {
        public CommandExecutionResult(
            ulong tick,
            PlayerId player,
            uint sequence,
            GameCommandType type,
            MatchCommandRejection rejection)
        {
            Tick = tick;
            Player = player;
            Sequence = sequence;
            Type = type;
            Rejection = rejection;
        }

        public ulong Tick { get; }

        public PlayerId Player { get; }

        public uint Sequence { get; }

        public GameCommandType Type { get; }

        public MatchCommandRejection Rejection { get; }
    }

    /// <summary>
    /// Allocation-free observer of deferred-command execution (audit finding
    /// 03). Installed by tests/diagnostics through
    /// <see cref="MatchServer.SetExecutionObserver"/>; the server calls it once
    /// per executed command, passing the result struct by reference (no boxing,
    /// no accumulation). Observation never affects the simulation.
    /// </summary>
    public interface ICommandExecutionObserver
    {
        void OnCommandExecuted(in CommandExecutionResult result);
    }

    /// <summary>
    /// Headless authoritative match simulation. Owns every unit, validates and
    /// schedules client commands per tick, and resolves movement plus combat
    /// deterministically. Real-time pacing is applied by the hosting layer via
    /// <see cref="GlobalFront.Core.Simulation.FixedStepClock"/>; the server
    /// itself only knows whole ticks so results never depend on wall clock.
    /// </summary>
    public sealed class MatchServer
    {
        /// <summary>Commands may reference ticks this far behind the current one.</summary>
        public const ulong AcceptedPastTicks = 20;

        /// <summary>Commands may be scheduled this far ahead of the current tick.</summary>
        public const ulong AcceptedFutureTicks = 60;

        /// <summary>
        /// How many completed ticks a dead record is retained in the roster and
        /// snapshots. A unit that dies on tick T (combat resolution or a live
        /// cancel; the sweep that runs in tick T assigns T) stays addressable
        /// as a zero-health corpse while CurrentTick is in [T, T + R - 1] and is
        /// evicted by the entry sweep of tick T + R (before its commands run).
        /// Deliberately independent from the 120-tick visibility history.
        /// Capacity pressure may evict the oldest fully cleaned corpse earlier
        /// (including a fresh one), so retention is a maximum under no pressure.
        /// </summary>
        public const int CorpseRetentionTicks = 300;

        /// <summary>Largest entity id the delta wire codec can encode (signed 63-bit varint).</summary>
        public const ulong MaxEncodableEntityValue = (ulong)long.MaxValue;

        private struct IdGap
        {
            public ulong Start;
            public ulong End;
        }

        private readonly Dictionary<EntityId, UnitRecord> _units =
            new Dictionary<EntityId, UnitRecord>();

        private readonly List<UnitRecord> _orderedUnits = new List<UnitRecord>();

        private readonly Dictionary<ulong, List<ScheduledCommand>> _scheduledCommands =
            new Dictionary<ulong, List<ScheduledCommand>>();

        /// <summary>
        /// Audit finding 03 (P0), subpackage 1B: pooled command records and
        /// per-tick bucket lists. Accepting a deferred command rents a record
        /// (and a bucket list for a new tick); executing the tick returns both
        /// cleared to the pools. After warmup the accept/execute path allocates
        /// nothing — this is what keeps the Cancel gate allocation-free once it
        /// schedules instead of mutating on receipt. A rented record is never
        /// referenced after its tick executes, so reuse cannot corrupt pending
        /// data.
        /// </summary>
        // Codex 1B review (P1): fixed-capacity array pools, NOT Stack<T>. A
        // Stack.Push grows its backing array when a tick releases more records
        // than the warmed capacity (257 stops → 4120 bytes), allocating on the
        // tick path. These arrays never grow: Release stores into a free slot,
        // and when the pool is full the surplus record is simply dropped (it
        // becomes garbage — no allocation, and the command already executed, so
        // no accepted command is lost). Rent allocates only when the pool is
        // empty, which is the receipt path, never the tick.
        private readonly ScheduledCommand[] _commandPool = new ScheduledCommand[CommandPoolCapacity];
        private int _commandPoolCount;
        private readonly List<ScheduledCommand>[] _tickListPool = new List<ScheduledCommand>[TickListPoolCapacity];
        private int _tickListPoolCount;

        /// <summary>
        /// Reuse budget for the pools. Overflow is dropped, not re-allocated, so
        /// the exact value tunes reuse only — it can never cause a tick-path
        /// allocation (audit finding 03 / Codex 1B zero-GC).
        /// </summary>
        private const int CommandPoolCapacity = 256;
        private const int TickListPoolCapacity = (int)AcceptedFutureTicks + 1;

        /// <summary>
        /// Internal observer of deferred-command execution (audit finding 03);
        /// null disables observation. Called once per executed command with a
        /// struct by reference — no boxing, no history, no simulation effect.
        /// </summary>
        private ICommandExecutionObserver _executionObserver;

        private readonly Dictionary<PlayerId, uint> _lastSequenceByPlayer =
            new Dictionary<PlayerId, uint>();

        private ulong _nextEntityValue = 1;

        /// <summary>
        /// Never-issued id ranges below <see cref="_nextEntityValue"/> created by
        /// explicit high ids (e.g. explicit 900 leaves 1..899 unissued). Auto
        /// allocation never walks these ranges; an explicit id below the counter
        /// is accepted only while it is still in a gap, so a retired id cannot
        /// be recycled without keeping an eternal set of every auto id.
        /// </summary>
        private readonly List<IdGap> _unissuedIdRanges = new List<IdGap>();

        /// <summary>
        /// M2 remediation (P1-10): the largest grid cell whose 500 mm mapping
        /// stays inside the simulation bounds — the wire Build gate rejects
        /// cells beyond it BEFORE the multiplication, so a hostile cell cannot
        /// wrap the 32-bit product back into a plausible position.
        /// </summary>
        private const int MaxGridCellCoordinate =
            (SimulationConstants.MaxWorldCoordinateMm - SnapGrid.DefaultSnapStepMm / 2) /
            SnapGrid.DefaultSnapStepMm;

        private readonly Dictionary<EntityId, WorldPointMm> _startPositionsCache =
            new Dictionary<EntityId, WorldPointMm>(SimulationConstants.MaxUnitsPerMatch);

        private CombatantTickInput[] _combatantInputsCache =
            new CombatantTickInput[SimulationConstants.MaxUnitsPerMatch];

        /// <summary>
        /// Combat scratch owned by this match, never by the process: two servers
        /// ticking on different threads must not interleave into one roster
        /// (Phase 1.0, P1-1). The ~180 KB of capacity-bound buffers is the accepted
        /// cost of that isolation; the tick itself stays allocation-free.
        /// </summary>
        private readonly CombatTickResolver _combatResolver = new CombatTickResolver();

        /// <summary>
        /// Construction foundations wired into the tick (Step 5.2.4): placement
        /// gate, power ledger and the construction registry they back. Pre-
        /// allocated and created per match so two servers on different threads
        /// stay isolated exactly like <see cref="_combatResolver"/>.
        /// </summary>
        private readonly BuildingPlacementRegistry _buildingPlacement;

        private readonly PowerLedger _powerLedger;

        private readonly ConstructionRegistry _construction;

        /// <summary>
        /// Per-tick projection of the roster into <see cref="BuilderTickInput"/>;
        /// pre-allocated once, reused every tick (zero-GC hot path).
        /// </summary>
        private readonly BuilderTickInput[] _builderInputs =
            new BuilderTickInput[SimulationConstants.MaxUnitsPerMatch];

        /// <summary>Scratch for one site's builder ids (cancel / frame-death paths, zero-GC).</summary>
        private readonly ulong[] _builderIdsScratch = new ulong[BuilderFsm.MaxBuilders];

        /// <summary>Pre-tick snapshot of all (site, builder) bindings, so completing sites can release en-route move targets after the registry has already unassigned them (zero-GC).</summary>
        private readonly ulong[] _constructionSnapshotSites = new ulong[ConstructionRegistry.MaxActiveConstructions];
        private readonly ulong[] _constructionSnapshotBuilders = new ulong[BuilderFsm.MaxBuilders];

        /// <summary>
        /// Production subsystem wired into the tick (Step 5.3.2): factories with
        /// their ring queues, created per match for scratch isolation.
        /// </summary>
        private readonly ProductionQueueRegistry _production;

        /// <summary>Per-tick completion buffer; pre-allocated once (zero-GC tick).</summary>
        private readonly ProductionCompletedUnit[] _productionCompletionsScratch =
            new ProductionCompletedUnit[SimulationConstants.MaxProductionBuildings];

        /// <summary>
        /// Blueprint table for produced units until the full blueprint registry
        /// (Step 5.5) lands; allocations only on registration events.
        /// </summary>
        private readonly Dictionary<ushort, ProducedUnitBlueprint> _blueprints =
            new Dictionary<ushort, ProducedUnitBlueprint>();

        /// <summary>
        /// Factories under construction: the exit point they will register with
        /// once their frame completes. Filled at build start, cleaned on
        /// cancel, frame death and completion.
        /// </summary>
        private readonly Dictionary<ulong, WorldPointMm?> _pendingFactoryExitPoints =
            new Dictionary<ulong, WorldPointMm?>();

        /// <summary>
        /// Supply economy wired into the tick (Step 5.4.2): docks with finite
        /// reserves, supply centers and the harvester FSM, created per match
        /// for scratch isolation exactly like <see cref="_production"/>.
        /// </summary>
        private readonly SupplyEconomyRegistry _economy = new SupplyEconomyRegistry();

        /// <summary>
        /// Secondary income sources wired into the tick (Step 5.4.2): neutral
        /// Oil Derricks, Drop Zones, Black Markets and Hackers, created per
        /// match for scratch isolation.
        /// </summary>
        private readonly SecondaryEconomyRegistry _secondaryEconomy = new SecondaryEconomyRegistry();

        /// <summary>
        /// Audit subpackage 3B-2: fixed neutral world docks provisioned from
        /// the match config (1v1 skirmish RTS only). Not roster units — the
        /// ids live outside the 63-bit unit id space.
        /// </summary>
        private SupplyDockSpec[] _supplyDockSpecs = Array.Empty<SupplyDockSpec>();
        private int _supplyDockCount;

        /// <summary>Scratch for the per-tick harvester position sync; pre-allocated once (zero-GC tick).</summary>
        private readonly HarvesterSyncEntry[] _harvesterSyncScratch =
            new HarvesterSyncEntry[SimulationConstants.MaxHarvesters];

        /// <summary>Scratch for the per-tick auto-move requests (audit finding 11); pre-allocated once (zero-GC tick).</summary>
        private readonly HarvesterMoveTargetEntry[] _harvesterMoveTargetScratch =
            new HarvesterMoveTargetEntry[SimulationConstants.MaxHarvesters];

        /// <summary>
        /// Single roster adapter the secondary economy probes through; built in
        /// the constructor (never per tick) so the hot path stays allocation-free.
        /// </summary>
        private readonly SecondaryEconomyUnitSourceAdapter _secondaryUnitSource;

        // Hoisted so scheduling never allocates a delegate for the sort (Phase 1.0, P1-4).
        private static readonly Comparison<ScheduledCommand> ScheduledCommandComparison =
            CompareScheduledCommands;

        /// <summary>
        /// Decides which owners may shoot each other and when the battle ends.
        /// Read-only and allocated once, because the hostility gate runs for
        /// every unit pair on every tick (Phase 1.0, P1-2).
        /// </summary>
        private readonly ICombatRelation _combatRelation;

        /// <summary>
        /// Optional fog-of-war view used as the anti-maphack gate on orders
        /// (Phase 4, OD-41). Null keeps the command path in passthrough mode,
        /// so a server without replication accepts any valid hostile target,
        /// exactly as before the gate existed.
        /// </summary>
        private IReplicationFilter _visibilityFilter;

        /// <summary>
        /// Blueprint registry behind the Step 5.5.2 wire gates. Never null after
        /// the constructor; never mutated by the simulation.
        /// </summary>
        private readonly IBlueprintCatalog _blueprintCatalog;

        /// <summary>
        /// Faction per player indexed by <see cref="PlayerId.Value"/>
        /// (Step 5.5.3); null when the host does not declare factions, which
        /// disables faction-gated rules such as the Horde Bonus. Installed
        /// through <see cref="SetPlayerFactions"/> before the match starts
        /// (audit 8dabda4 finding 05: the lobby's slot-indexed table must be
        /// re-keyed by PlayerId first — lobby departures shift the ids).
        /// </summary>
        private byte[] _playerFactions;

        /// <summary>True while any declared player is China: gates the horde recount walk.</summary>
        private bool _hordeFactionPresent;

        /// <summary>
        /// Audit 8dabda4 finding 05: set once <see cref="InitializeMatch"/> spawns
        /// the roster. The faction map is a pre-start decision — forming-phase
        /// ticks may advance <see cref="CurrentTick"/> while it is still being
        /// configured, but once the match is live the map is frozen.
        /// </summary>
        private bool _matchInitialized;

        /// <param name="combatRelation">
        /// Hostility and termination policy for this match, defaulting to
        /// <see cref="SkirmishCombatRelation.Instance"/> so every existing
        /// caller keeps its current behaviour. A team match must pass
        /// <see cref="Team2v2CombatRelation.Instance"/>; without it allies
        /// acquire each other and a match whose survivors share a team but not
        /// an owner never terminates.
        /// </param>
        /// <param name="blueprintCatalog">
        /// Blueprint registry behind the Step 5.5.2 wire gates (Build/Produce);
        /// defaults to <see cref="DefaultBlueprintCatalog.Create"/>. The catalog
        /// supplies build times, costs, footprints and power deltas the wire
        /// commands do not carry.
        /// </param>
        /// <param name="playerFactionsByPlayerId">
        /// Faction of each player indexed by <see cref="PlayerId.Value"/>
        /// (Step 5.5.3): the simulation does not otherwise know factions. Null
        /// disables faction-gated rules (the Horde Bonus); a slot of
        /// <see cref="FactionId.None"/> means that player has no faction.
        /// </param>
        public MatchServer(
            ICombatRelation combatRelation = null,
            IBlueprintCatalog blueprintCatalog = null,
            byte[] playerFactionsByPlayerId = null)
        {
            _combatRelation = combatRelation ?? SkirmishCombatRelation.Instance;
            _blueprintCatalog = blueprintCatalog ?? DefaultBlueprintCatalog.Create();
            SetPlayerFactions(playerFactionsByPlayerId);

            _buildingPlacement = new BuildingPlacementRegistry();
            _powerLedger = new PowerLedger();
            _construction = new ConstructionRegistry(_buildingPlacement, powerLedger: _powerLedger);
            _production = new ProductionQueueRegistry();
            _secondaryUnitSource = new SecondaryEconomyUnitSourceAdapter(this);
        }

        /// <summary>
        /// Creates a match whose command path is gated by the given fog-of-war
        /// view (Phase 4, OD-41). A null filter keeps passthrough behaviour.
        /// </summary>
        public MatchServer(ICombatRelation combatRelation, IReplicationFilter visibilityFilter)
            : this(combatRelation)
        {
            _visibilityFilter = visibilityFilter;
        }

        /// <summary>
        /// The fog-of-war view used to refuse orders against targets hidden
        /// from the commanding player, or null while the gate is bypassed.
        /// </summary>
        public IReplicationFilter VisibilityFilter => _visibilityFilter;

        /// <summary>
        /// Installs or clears the view used by the OD-41 command gate. The
        /// filter is read at submission time, so a host may swap it between
        /// matches; null disables the gate.
        /// </summary>
        public void SetVisibilityFilter(IReplicationFilter filter) => _visibilityFilter = filter;

        /// <summary>
        /// Installs (or clears with null) the internal deferred-command
        /// execution observer (audit finding 03). Observation only — it never
        /// changes simulation state or the wire protocol.
        /// </summary>
        public void SetExecutionObserver(ICommandExecutionObserver observer) =>
            _executionObserver = observer;

        /// <summary>
        /// Audit 8dabda4 finding 05 (P1): installs the PlayerId-keyed faction
        /// map. The dedicated lobby owns a SLOT-indexed table, but every
        /// simulation gate keys by <see cref="PlayerId.Value"/> — after a
        /// lobby departure the ids shift ([2, 3, ...]) and the raw slot array
        /// misassigns factions (and lets the last player bypass the build
        /// gate past the array's end). The hosting layer re-keys the table
        /// from the actual sorted owners and calls this BEFORE the match
        /// starts; the constructor keeps the same contract for direct hosts.
        ///
        /// Safe to call again before the roster spawns — even while
        /// forming-phase ticks have already advanced <see cref="CurrentTick"/>:
        /// the horde-presence flag is re-derived from the new table on every
        /// call, so a retry of a failed match start never leaves a stale flag.
        /// Once <see cref="InitializeMatch"/> has spawned the roster the map is
        /// frozen and a further call throws. Null clears the map (faction-gated
        /// rules disabled). The array is cloned — the caller's lobby table
        /// stays its own.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the match has already been initialized (the roster is
        /// live); the faction map is a pre-start decision.
        /// </exception>
        public void SetPlayerFactions(byte[] playerFactionsByPlayerId)
        {
            if (_matchInitialized)
            {
                throw new InvalidOperationException(
                    "SetPlayerFactions is a pre-start decision: the match roster is already live.");
            }

            if (playerFactionsByPlayerId == null)
            {
                _playerFactions = null;
                _hordeFactionPresent = false;
            }
            else
            {
                _playerFactions = (byte[])playerFactionsByPlayerId.Clone();
                _hordeFactionPresent = false;
                for (var index = 0; index < _playerFactions.Length; index++)
                {
                    if (_playerFactions[index] == FactionId.China)
                    {
                        _hordeFactionPresent = true;
                    }
                }
            }

            // The per-tick recount skips out entirely while no China is
            // declared, so a table that REMOVES China must drop the stale
            // neighbor counts here — otherwise the last recount's counts
            // would keep granting the horde bonus to a now-faction-less
            // roster. One-time reconfigure cost, never on the tick path.
            if (!_hordeFactionPresent)
            {
                for (var index = 0; index < _orderedUnits.Count; index++)
                {
                    _orderedUnits[index].HordeNeighborCount = 0;
                }
            }
        }

        private sealed class UnitRecord
        {
            public CombatantState Combat;

            public WorldPointMm Position;

            public int SpeedMmPerTick;

            public bool HasMoveTarget;

            public WorldPointMm MoveTarget;

            public bool AutoAcquireEnemies;

            /// <summary>
            /// OD-29 archetype forwarded to clients for presentation. Fixed at
            /// spawn and never read by movement or combat resolution, so it cannot
            /// perturb deterministic simulation state.
            /// </summary>
            public byte UnitKind;

            /// <summary>
            /// Step 5.5.3 blueprint registry identity forwarded to clients, 0 when
            /// the spawn path never resolved a blueprint. Replication-only like
            /// <see cref="UnitKind"/>, never read by the simulation.
            /// </summary>
            public ushort BlueprintId;

            /// <summary>
            /// Step 5.5.3 Horde Bonus: same-owner, same-category, same-faction
            /// neighbors within the horde radius (the unit itself included),
            /// recounted every tick in canonical roster order. 0 for everyone
            /// when no player faction is China.
            /// </summary>
            public int HordeNeighborCount;

            /// <summary>
            /// Audit finding 06 (P1), subpackage 1C: a COMPLETED armed Defense
            /// structure (catalog Category == Defense, Stats.Damage &gt; 0).
            /// Precomputed at the ready transition (construction completion or
            /// InitializeMatch), never derived from id/health/kind on the tick.
            /// Such a structure owns auto-acquire by default and searches only
            /// within its own weapon range (the 18 000 mm global radius can
            /// exceed it). Frames and other categories never carry this flag.
            /// </summary>
            public bool IsCompletedDefense;

            /// <summary>
            /// Audit finding 06: <see cref="IsCompletedDefense"/> with a positive
            /// catalog PowerConsumption — fires only while the owner's ledger
            /// reports the Defense consumer powered. Zero-consumption defense
            /// (e.g. 117/317) ignores the blackout entirely.
            /// </summary>
            public bool IsPowerGatedDefense;

            /// <summary>
            /// Audit finding 06: the current attack target came from a manual
            /// Attack order (not auto-acquire). A valid manual target is kept
            /// even out of weapon range while powered; an auto-acquired target
            /// that leaves weapon range is dropped so a reachable enemy can be
            /// acquired. Reset wherever the target is cleared or re-acquired.
            /// </summary>
            public bool HasManualAttackTarget;

            /// <summary>
            /// Audit finding 04 (P0), subpackage 2A: the idempotent death
            /// cleanup already released this record's registrations (site,
            /// production, power, placement, both economies). Set once by the
            /// unified sweep; later passes skip the corpse in O(1) instead of
            /// re-walking every registry. Corpses stay in the roster with zero
            /// health — the flag never removes the record.
            /// </summary>
            public bool DeathCleanupDone;

            /// <summary>
            /// Completed tick on which the corpse was first processed as dead.
            /// Natural eviction happens at DeathTick + CorpseRetentionTicks.
            /// </summary>
            public ulong DeathTick;

            /// <summary>
            /// Audit finding 11 (P1): true while the current <see cref="MoveTarget"/>
            /// was armed by the supply economy auto-movement. Letting the economy
            /// clear or replace only its own target keeps manual Move/Rally orders
            /// authoritative.
            /// </summary>
            public bool EconomyAutoMoveActive;

            /// <summary>
            /// Audit finding 11 (P1): true while a manual Move/Stop/Attack or a
            /// factory RallyPoint suspended this harvester's economy FSM. Cleared
            /// only when an explicit Move/Rally march finishes near a live
            /// dock/center; a lost Attack target keeps manual control.
            /// </summary>
            public bool HarvesterManualOrder;

            /// <summary>
            /// Audit finding 11 follow-up: true only while the current manual
            /// order is an explicit Move or a factory RallyPoint march. Attack
            /// pursuit reuses <see cref="MoveTarget"/> for the last known point
            /// but must never trigger the Move-completion harvesting resume.
            /// </summary>
            public bool HarvesterManualMove;
        }

        /// <summary>
        /// Bridges the server's private unit records into the Core-side probe
        /// the secondary economy ticks against (Step 5.4.2). One instance per
        /// match; <see cref="TryProbe"/> is a dictionary lookup and never
        /// allocates. Dead units remain in the roster with zero health, so a
        /// corpse probes back with CurrentHealth 0 and is treated as gone.
        /// </summary>
        private sealed class SecondaryEconomyUnitSourceAdapter : ISecondaryEconomyUnitSource
        {
            private readonly MatchServer _server;

            public SecondaryEconomyUnitSourceAdapter(MatchServer server)
            {
                _server = server;
            }

            public bool TryProbe(ulong entityId, out SecondaryEconomyUnitProbe probe)
            {
                if (_server._units.TryGetValue(new EntityId(entityId), out UnitRecord record))
                {
                    probe = new SecondaryEconomyUnitProbe(
                        record.Position,
                        record.Combat.CurrentHealth,
                        record.Combat.HasAttackTarget,
                        record.UnitKind);
                    return true;
                }

                probe = default;
                return false;
            }
        }

        private sealed class ScheduledCommand
        {
            public CommandHeader Header;

            public MoveCommand Move;

            /// <summary>
            /// The slots <see cref="MatchServer.TryEnqueueMove"/> already computed and
            /// bounds-checked for <see cref="Move"/>, kept so the executing tick applies
            /// them without recomputing or allocating (Phase 1.0, P1-3).
            /// Per-command rather than one shared scratch buffer because a move can sit
            /// queued for up to <see cref="AcceptedFutureTicks"/> ticks, where two
            /// pending batches would otherwise clobber each other.
            /// </summary>
            public FormationSlot[] MoveSlots;

            public AttackCommand Attack;

            public EntityId[] StopEntities;

            // Audit finding 03 (P0), subpackage 1B: Build / Produce / SetRally /
            // Cancel join the deferred schedule. Each carries stable VALUE data
            // (ids, blueprint, cell, point, slot) — never a reference to mutable
            // roster/registry state or a network buffer — so the executing tick
            // re-resolves everything against the live world at T. The command
            // type discriminator is Header.Type (one payload set per command).
            public EntityId BuildBuilder;
            public BlueprintId BuildBlueprint;
            public int BuildCellX;
            public int BuildCellZ;

            public EntityId ProduceFactory;
            public BlueprintId ProduceBlueprint;

            public EntityId RallyFactory;
            public WorldPointMm RallyPoint;

            public EntityId CancelTarget;
            public int CancelSlotIndex;

            // Audit finding 09 (2B-1): deferred AssignBuilder. Both ids are stable
            // values re-resolved against the live world at T.
            public EntityId AssignBuilder;
            public EntityId AssignSite;
        }

        /// <summary>Number of fully simulated ticks.</summary>
        public ulong CurrentTick { get; private set; }

        /// <summary>Terminal battle state; remains in progress until one side wins or all die.</summary>
        public BattleOutcome Outcome { get; private set; } = BattleOutcome.InProgress;

        public int UnitCount => _units.Count;

        /// <summary>Number of living records in the roster.</summary>
        public int LivingUnitCount
        {
            get
            {
                var count = 0;
                for (var index = 0; index < _orderedUnits.Count; index++)
                {
                    if (_orderedUnits[index].Combat.IsAlive)
                    {
                        count++;
                    }
                }

                return count;
            }
        }

        /// <summary>Number of retained zero-health corpses in the roster.</summary>
        public int RetainedCorpseCount => _units.Count - LivingUnitCount;

        /// <summary>Next automatically assigned entity id (diagnostic).</summary>
        public ulong NextEntityValue => _nextEntityValue;

        /// <summary>
        /// Read-only observation surface for the construction foundations
        /// (Step 5.2.4). The server methods below are the only writers inside the
        /// simulation; exposing the registries keeps the existing
        /// test-through-public-API convention without reflection.
        /// </summary>
        public BuildingPlacementRegistry Placement => _buildingPlacement;

        public PowerLedger PowerLedger => _powerLedger;

        public ConstructionRegistry Construction => _construction;

        public ProductionQueueRegistry Production => _production;

        /// <summary>
        /// The hostility/termination policy this match runs under (Step 5.5.3
        /// ctor injection): SkirmishCombatRelation by default,
        /// Team2v2CombatRelation for a team match. Read-only observability for
        /// hosts and tests.
        /// </summary>
        public ICombatRelation CombatRelation => _combatRelation;

        /// <summary>
        /// Read-only observation surface for the supply economy (Step 5.4.2):
        /// the registry owns the per-player credit ledger and the harvester
        /// FSM. Exposed for the test-through-public-API convention.
        /// </summary>
        public SupplyEconomyRegistry Economy => _economy;

        /// <summary>Read-only observation surface for the secondary income sources (Step 5.4.2).</summary>
        public SecondaryEconomyRegistry SecondaryEconomy => _secondaryEconomy;

        /// <summary>
        /// Initializes the match from a <see cref="MatchConfig"/>, creating
        /// all units with server-assigned EntityIds. Returns an array of
        /// assigned EntityIds in the same order as <see cref="MatchConfig.Units"/>.
        /// The client uses these EntityIds to create presentation objects.
        /// This is the authoritative source of EntityId assignment; the client
        /// never determines authoritative EntityIds.
        /// </summary>
        /// <param name="config">
        /// Immutable match configuration describing the initial state.
        /// </param>
        /// <returns>
        /// Array of EntityIds assigned by the server, in the same order as
        /// <see cref="MatchConfig.Units"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="config"/> is null.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the match has already been initialized (units exist), or when
        /// <see cref="MatchConfig.UnitCount"/> exceeds
        /// <see cref="SimulationConstants.MaxUnitsPerMatch"/>. The capacity check runs
        /// before the first spawn, so a rejected template cannot leave a half-built
        /// roster behind a match that can never be re-initialized.
        /// </exception>
        public EntityId[] InitializeMatch(MatchConfig config)
        {
            if (config == null)
            {
                throw new ArgumentNullException(nameof(config));
            }

            if (_matchInitialized || _units.Count > 0)
            {
                throw new InvalidOperationException(
                    "Match has already been initialized. InitializeMatch can only be called on an empty server.");
            }

            if (config.UnitCount > SimulationConstants.MaxUnitsPerMatch)
            {
                throw new InvalidOperationException(
                    $"Cannot initialize match: template asks for {config.UnitCount} units " +
                    $"and the match capacity is {SimulationConstants.MaxUnitsPerMatch}.");
            }

            if (config.UnitCount > 0 &&
                (_nextEntityValue == 0 ||
                 _nextEntityValue > MaxEncodableEntityValue - (ulong)config.UnitCount + 1UL))
            {
                throw new InvalidOperationException(
                    "Cannot initialize match: the encodable entity id space is exhausted.");
            }

            // Audit subpackage 3B-2: fixed world docks (1v1 skirmish RTS) are
            // registered once here — economy reserve plus the same blocked
            // footprint the client ghost checks. They are not roster units:
            // no EntityId is consumed and the idle/death sweep never touches
            // them (CleanupDeadUnit only walks roster entities).
            RegisterConfiguredSupplyDocks(config.SupplyDocks);

            var entityIds = new EntityId[config.UnitCount];
            for (var index = 0; index < config.UnitCount; index++)
            {
                var spec = config.Units[index];
                var entity = new EntityId(_nextEntityValue++);

                // N-02: a blueprint-backed spec replaces the shared config
                // stats with the catalog row's own stat line (the RTS
                // starting HQ must come up at its real 4000-health line, not
                // the legacy 100-health prototype default).
                var stats = config.UnitStats;
                BlueprintDefinition definition = default;
                var definitionResolved = false;
                if (spec.BlueprintId != 0 &&
                    _blueprintCatalog.TryGet(spec.BlueprintId, out definition) &&
                    definition.Stats.IsValid)
                {
                    stats = definition.Stats;
                    definitionResolved = true;
                }

                SpawnUnitCore(
                    entity,
                    spec.Owner,
                    stats,
                    spec.Position,
                    spec.SpeedMmPerTick,
                    spec.AutoAcquireEnemies,
                    spec.UnitKind,
                    spec.BlueprintId);
                entityIds[index] = entity;

                // N-02: a completed catalog building starts registered — the
                // footprint blocks construction on top of it and the power
                // grid counts it from tick 0 (isComplete: true). Audit finding
                // 08 (P1), subpackage 2A: the discriminator is the resolved
                // row's positive footprint, not the category or the legacy
                // kind — the starting SupplyCenter (category Supply) occupies
                // its cells exactly like a Building-category row, at its GIVEN
                // world position. Zero-footprint mobile rows never register.
                if (definitionResolved)
                {
                    if (definition.FootprintWidthCells > 0 &&
                        definition.FootprintHeightCells > 0)
                    {
                        var footprint = new BuildingFootprint(
                            definition.FootprintWidthCells * BuildingFootprint.SnapStepMm,
                            definition.FootprintHeightCells * BuildingFootprint.SnapStepMm);
                        _buildingPlacement.TryRegister(
                            entity.Value, spec.Position, footprint, out _);
                    }

                    var powerDelta = definition.PowerProduction - definition.PowerConsumption;
                    if (powerDelta != 0)
                    {
                        _powerLedger.RegisterBuilding(
                            spec.Owner, entity.Value, powerDelta, isComplete: true);
                    }

                    // Audit finding 06 (P1): a starting defense spawned through
                    // InitializeMatch is ready from tick 0 — the same readiness
                    // policy as a construction completion.
                    if (_units.TryGetValue(entity, out var spawnedRecord))
                    {
                        ApplyDefenseReadinessPolicy(spawnedRecord, definition);
                    }

                    // Audit subpackage 3B-2: a starting ready HQ is a
                    // production building from tick 0 — same registration path
                    // the completion tick uses, so the HQ builder menu/queue
                    // and the server gate agree. Other starting buildings keep
                    // their legacy explicit registration contract.
                    if (FactionRosterCompletenessValidator.IsHqBlueprint(definition.Id.Value))
                    {
                        _production.TryRegisterBuilding(
                            entity.Value, spec.Owner, spec.Position, null);
                    }
                }
            }

            // N-02: the RTS starting cash — credited once per unique owner,
            // deduplicated in a stackalloc stamp (Zero-GC: no allocations on
            // the initialization path).
            if (config.StartingCredits > 0)
            {
                Span<bool> credited = stackalloc bool[SimulationConstants.MaxPlayers + 1];
                for (var index = 0; index < config.UnitCount; index++)
                {
                    var owner = config.Units[index].Owner;
                    if (owner.IsValid &&
                        owner.Value <= SimulationConstants.MaxPlayers &&
                        !credited[owner.Value])
                    {
                        credited[owner.Value] = true;
                        _economy.AddCredits(owner, config.StartingCredits);
                    }
                }
            }

            // Audit 8dabda4 finding 05: the roster is live — the faction map is
            // now frozen (SetPlayerFactions refuses further changes).
            _matchInitialized = true;
            return entityIds;
        }

        /// <summary>
        /// Adds a unit before or during the match. Entity identifiers are
        /// assigned sequentially so identical setup orders produce identical ids.
        /// </summary>
        /// <param name="autoAcquire">
        /// When true, the unit will automatically acquire the closest enemy
        /// within <see cref="SimulationConstants.AutoAcquireRangeMm"/> whenever
        /// it has no explicit attack target. Mirrors PrototypeUnit.AutoAcquireEnemies.
        /// </param>
        /// <param name="unitKind">
        /// OD-29 archetype replicated to clients. Presentation-only, so callers that
        /// do not care about archetypes leave the <see cref="UnitKinds.Unknown"/>
        /// default and their clients keep the no-stat-resolved fallback.
        /// </param>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the match already holds <see cref="SimulationConstants.MaxUnitsPerMatch"/>
        /// units. The capacity check runs before the entity id is consumed, so a spawn
        /// refused for being over capacity leaves the identifier counter untouched.
        /// </exception>
        public EntityId SpawnUnit(
            PlayerId owner,
            CombatStats stats,
            WorldPointMm position,
            int speedMmPerTick,
            bool autoAcquire = false,
            byte unitKind = UnitKinds.Unknown,
            ushort blueprintId = 0)
        {
            ValidateUnitSpec(owner, stats, position, speedMmPerTick);
            if (!IsAutoEntityIdAvailable())
            {
                throw new InvalidOperationException(
                    "Cannot spawn unit: the encodable entity id space is exhausted.");
            }

            ValidateCapacity();

            var entityValue = _nextEntityValue;
            var entity = new EntityId(entityValue);
            var spawned = SpawnUnitCore(
                entity, owner, stats, position, speedMmPerTick, autoAcquire, unitKind, blueprintId);
            _nextEntityValue = entityValue + 1;
            return spawned;
        }

        /// <summary>
        /// Adds a unit with a caller-supplied entity identifier. Intended for
        /// shadow/parity integrations where the authoritative id assignment
        /// must match an external source (e.g. client scene ids). The caller is
        /// responsible for ensuring uniqueness and ordering.
        /// </summary>
        /// <exception cref="ArgumentException">
        /// Thrown when <paramref name="entity"/> is invalid or already spawned, or
        /// when <paramref name="owner"/> or <paramref name="stats"/> is unusable.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when <paramref name="position"/> leaves the simulation bounds or
        /// <paramref name="speedMmPerTick"/> is not positive. Every check runs before
        /// the entity-id high-water mark moves, so a rejected spawn leaves the server
        /// exactly as it was.
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the match already holds <see cref="SimulationConstants.MaxUnitsPerMatch"/>
        /// units. The capacity check runs before the high-water mark moves, so a spawn
        /// refused for being over capacity leaves the identifier counter untouched.
        /// </exception>
        public EntityId SpawnUnitWithEntity(
            EntityId entity,
            PlayerId owner,
            CombatStats stats,
            WorldPointMm position,
            int speedMmPerTick,
            bool autoAcquire = false,
            byte unitKind = UnitKinds.Unknown,
            ushort blueprintId = 0)
        {
            if (!entity.IsValid || !IsEntityIdEncodable(entity.Value))
            {
                throw new ArgumentException(
                    "Entity must be valid and fit the 63-bit wire id space.", nameof(entity));
            }

            if (_units.ContainsKey(entity))
            {
                throw new ArgumentException(
                    $"Entity {entity} already exists.", nameof(entity));
            }

            if (!IsExplicitEntityIdAvailable(entity.Value))
            {
                throw new ArgumentException(
                    $"Entity {entity} has already been issued and cannot be reused.", nameof(entity));
            }

            ValidateUnitSpec(owner, stats, position, speedMmPerTick);
            ValidateCapacity();

            var spawned = SpawnUnitCore(
                entity, owner, stats, position, speedMmPerTick, autoAcquire, unitKind, blueprintId);
            CommitExplicitEntityId(entity.Value);
            return spawned;
        }

        /// <summary>
        /// The capacity gate every spawn path shares. Kept separate from
        /// <see cref="ValidateUnitSpec"/> because it is the only check that has to read
        /// the live roster, and callers need it to run before they touch
        /// <c>_nextEntityValue</c>: a spawn refused for being over capacity must leave the
        /// identifier counter exactly as it was.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the match already holds <see cref="SimulationConstants.MaxUnitsPerMatch"/>
        /// units.
        /// </exception>
        private void ValidateCapacity()
        {
            if (_units.Count >= SimulationConstants.MaxUnitsPerMatch &&
                !TryEvictOldestProcessedCorpse())
            {
                throw new InvalidOperationException(
                    $"Cannot spawn unit: match has reached capacity of " +
                    $"{SimulationConstants.MaxUnitsPerMatch} units and holds no evictable corpse.");
            }
        }

        private bool IsAutoEntityIdAvailable() =>
            _nextEntityValue != 0 && _nextEntityValue <= MaxEncodableEntityValue;

        private static bool IsEntityIdEncodable(ulong value) =>
            value != 0 && value <= MaxEncodableEntityValue;

        private bool IsExplicitEntityIdAvailable(ulong value)
        {
            if (!IsEntityIdEncodable(value) || _units.ContainsKey(new EntityId(value)))
            {
                return false;
            }

            if (value >= _nextEntityValue)
            {
                return true;
            }

            return IsInUnissuedIdRange(value);
        }

        private bool IsInUnissuedIdRange(ulong value)
        {
            for (var index = 0; index < _unissuedIdRanges.Count; index++)
            {
                var range = _unissuedIdRanges[index];
                if (value >= range.Start && value <= range.End)
                {
                    return true;
                }
            }

            return false;
        }

        private void CommitExplicitEntityId(ulong value)
        {
            if (value >= _nextEntityValue)
            {
                if (_nextEntityValue < value)
                {
                    _unissuedIdRanges.Add(new IdGap
                    {
                        Start = _nextEntityValue,
                        End = value - 1
                    });
                }

                _nextEntityValue = value + 1;
                return;
            }

            for (var index = 0; index < _unissuedIdRanges.Count; index++)
            {
                var range = _unissuedIdRanges[index];
                if (value < range.Start || value > range.End)
                {
                    continue;
                }

                if (range.Start == range.End)
                {
                    _unissuedIdRanges.RemoveAt(index);
                }
                else if (value == range.Start)
                {
                    range.Start = value + 1;
                    _unissuedIdRanges[index] = range;
                }
                else if (value == range.End)
                {
                    range.End = value - 1;
                    _unissuedIdRanges[index] = range;
                }
                else
                {
                    var tail = new IdGap { Start = value + 1, End = range.End };
                    range.End = value - 1;
                    _unissuedIdRanges[index] = range;
                    _unissuedIdRanges.Insert(index + 1, tail);
                }

                return;
            }
        }

        /// <summary>
        /// Central roster-capacity gate shared by every spawn entrance. When the
        /// roster is full, the oldest fully cleaned corpse is evicted early
        /// (deterministic tie-break by entity id); a fresh corpse is cleaned
        /// first. Returns false only when every slot is a living unit.
        /// </summary>
        private bool TryEnsureRosterCapacity()
        {
            if (_units.Count < SimulationConstants.MaxUnitsPerMatch)
            {
                return true;
            }

            return TryEvictOldestProcessedCorpse();
        }

        /// <summary>True when a spawn can be made room for without mutating anything yet.</summary>
        private bool HasRosterCapacityForOne()
        {
            if (_units.Count < SimulationConstants.MaxUnitsPerMatch)
            {
                return true;
            }

            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                if (!_orderedUnits[index].Combat.IsAlive)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Frees one roster slot by evicting the oldest dead record, tie-breaking
        /// equal death ticks by ascending entity id. Registrations are released
        /// exactly once before the record leaves the dictionaries and the sorted
        /// roster; living records are never evicted.
        /// </summary>
        private bool TryEvictOldestProcessedCorpse()
        {
            var bestIndex = -1;
            var bestDeathTick = ulong.MaxValue;
            var bestId = ulong.MaxValue;
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                if (unit.Combat.IsAlive)
                {
                    continue;
                }

                var deathTick = unit.DeathCleanupDone ? unit.DeathTick : CurrentTick;
                var entityValue = unit.Combat.Entity.Value;
                if (bestIndex < 0 ||
                    deathTick < bestDeathTick ||
                    (deathTick == bestDeathTick && entityValue < bestId))
                {
                    bestIndex = index;
                    bestDeathTick = deathTick;
                    bestId = entityValue;
                }
            }

            if (bestIndex < 0)
            {
                return false;
            }

            var victim = _orderedUnits[bestIndex];
            if (!victim.DeathCleanupDone)
            {
                CleanupDeadUnit(victim);
            }

            if (!victim.DeathCleanupDone)
            {
                return false;
            }

            _units.Remove(victim.Combat.Entity);
            _orderedUnits.RemoveAt(bestIndex);
            return true;
        }

        private EntityId SpawnUnitCore(
            EntityId entity,
            PlayerId owner,
            CombatStats stats,
            WorldPointMm position,
            int speedMmPerTick,
            bool autoAcquire,
            byte unitKind,
            ushort blueprintId = 0)
        {
            // Defence in depth: both public entrances already run this gate before they
            // consume an identifier, so the only way to reach a throw here is a future
            // path that forgot to. The chokepoint stays anyway because InitializeMatch
            // funnels through it without passing through either public method.
            ValidateCapacity();

            var record = new UnitRecord
            {
                Combat = new CombatantState(entity, owner, stats),
                Position = position,
                SpeedMmPerTick = speedMmPerTick,
                // Audit finding 11: harvesters never auto-acquire — a spontaneous
                // pursuit must not interrupt auto-harvesting or move a stopped
                // truck. Manual Attack still arms a target explicitly.
                AutoAcquireEnemies = autoAcquire && unitKind != UnitKinds.Harvester,
                UnitKind = unitKind,
                BlueprintId = blueprintId
            };

            _units.Add(entity, record);
            _orderedUnits.Add(record);
            _orderedUnits.Sort(
                (left, right) =>
                    left.Combat.Entity.Value.CompareTo(right.Combat.Entity.Value));

            return entity;
        }

        /// <summary>
        /// The unit-spec contract shared by <see cref="SpawnUnit"/> and
        /// <see cref="SpawnUnitWithEntity"/> (Phase 1.0 sprint 2, audit P2
        /// "SpawnUnitWithEntity skips all unit validation"). Both entries call it
        /// before touching <c>_nextEntityValue</c> or the rosters, so a rejected spawn
        /// cannot consume an id or half-add a unit. Parameter names are part of the
        /// contract: they are what callers see in <c>ParamName</c>.
        /// </summary>
        private static void ValidateUnitSpec(
            PlayerId owner,
            CombatStats stats,
            WorldPointMm position,
            int speedMmPerTick)
        {
            if (!owner.IsValid)
            {
                throw new ArgumentException("Owner must be valid.", nameof(owner));
            }

            if (!stats.IsValid)
            {
                throw new ArgumentException("Combat stats must be valid.", nameof(stats));
            }

            if (!position.IsWithinSimulationBounds)
            {
                throw new ArgumentOutOfRangeException(nameof(position));
            }

            if (speedMmPerTick <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(speedMmPerTick));
            }
        }

        public MatchCommandRejection TryEnqueueMove(
            CommandHeader header,
            EntityId[] entities,
            WorldPointMm destination,
            FormationSpec formation)
        {
            var rejection = ValidateCommonHeader(header, GameCommandType.Move);
            if (rejection != MatchCommandRejection.None)
            {
                return rejection;
            }

            if (!MoveCommand.TryCreate(
                    header,
                    entities,
                    destination,
                    formation,
                    out var command,
                    out _))
            {
                return MatchCommandRejection.InvalidPayload;
            }

            for (var index = 0; index < command.EntityCount; index++)
            {
                rejection = ValidateControllable(command.GetEntity(index), header.Player);
                if (rejection != MatchCommandRejection.None)
                {
                    return rejection;
                }
            }

            FormationSlot[] slots;
            try
            {
                slots = FormationLayout.CreateSlots(command);
            }
            catch (OverflowException)
            {
                return MatchCommandRejection.FormationOutOfBounds;
            }

            for (var index = 0; index < slots.Length; index++)
            {
                if (!slots[index].Destination.IsWithinSimulationBounds)
                {
                    return MatchCommandRejection.FormationOutOfBounds;
                }
            }

            var scheduled = RentCommand();
            scheduled.Header = header;
            scheduled.Move = command;
            scheduled.MoveSlots = slots;
            Schedule(scheduled, header.RequestedTick);
            CommitSequence(header.Player, header.Sequence);
            return MatchCommandRejection.None;
        }

        public MatchCommandRejection TryEnqueueAttack(
            CommandHeader header,
            EntityId[] attackers,
            EntityId target)
        {
            var rejection = ValidateCommonHeader(header, GameCommandType.Attack);
            if (rejection != MatchCommandRejection.None)
            {
                return rejection;
            }

            if (!AttackCommand.TryCreate(header, attackers, target, out var command, out _))
            {
                return MatchCommandRejection.InvalidPayload;
            }

            for (var index = 0; index < command.AttackerCount; index++)
            {
                rejection = ValidateControllable(command.GetAttacker(index), header.Player);
                if (rejection != MatchCommandRejection.None)
                {
                    return rejection;
                }
            }

            // Phase 4 (OD-41): Anti-maphack gate, and deliberately the FIRST
            // thing that inspects the target (audit P2-09). Existence and
            // liveness are themselves information: answering UnknownEntity or
            // EntityNotAlive for a target the commander cannot see turns the
            // command channel into a status oracle. Every target outside the
            // player's view — missing, dead, or alive — gets the same refusal.
            // A null or disabled filter keeps the historical passthrough
            // behaviour, so pre-replication hosts are unaffected.
            if (_visibilityFilter != null && _visibilityFilter.IsEnabled &&
                !_visibilityFilter.IsVisible(CurrentTick, header.Player, target))
            {
                return MatchCommandRejection.TargetInFogOfWar;
            }

            if (!_units.TryGetValue(target, out var targetRecord))
            {
                return MatchCommandRejection.UnknownEntity;
            }

            if (!targetRecord.Combat.IsAlive)
            {
                return MatchCommandRejection.EntityNotAlive;
            }

            // Hostility is validated here, once, so an order against a teammate
            // never enters the schedule at all. Runs after ValidateControllable,
            // which is what guarantees both ids handed to AreEnemies are valid
            // owners — the 2v2 relation throws on an invalid PlayerId. The
            // target-clearing gates downstream stay as defence in depth.
            if (!_combatRelation.AreEnemies(header.Player, targetRecord.Combat.Owner))
            {
                return MatchCommandRejection.FriendlyTarget;
            }

            var scheduled = RentCommand();
            scheduled.Header = header;
            scheduled.Attack = command;
            Schedule(scheduled, header.RequestedTick);
            CommitSequence(header.Player, header.Sequence);
            return MatchCommandRejection.None;
        }

        public MatchCommandRejection TryEnqueueStop(CommandHeader header, EntityId[] entities)
        {
            var rejection = ValidateCommonHeader(header, GameCommandType.Stop);
            if (rejection != MatchCommandRejection.None)
            {
                return rejection;
            }

            if (entities == null || entities.Length == 0 ||
                entities.Length > SimulationConstants.MaxSelectedEntities)
            {
                return MatchCommandRejection.InvalidPayload;
            }

            var canonical = new EntityId[entities.Length];
            Array.Copy(entities, canonical, entities.Length);
            Array.Sort(canonical, (left, right) => left.Value.CompareTo(right.Value));

            for (var index = 0; index < canonical.Length; index++)
            {
                if (index > 0 && canonical[index] == canonical[index - 1])
                {
                    return MatchCommandRejection.InvalidPayload;
                }

                rejection = ValidateControllable(canonical[index], header.Player);
                if (rejection != MatchCommandRejection.None)
                {
                    return rejection;
                }
            }

            var scheduled = RentCommand();
            scheduled.Header = header;
            scheduled.StopEntities = canonical;
            Schedule(scheduled, header.RequestedTick);
            CommitSequence(header.Player, header.Sequence);
            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Simulates exactly one tick. The hosting layer (the server tick
        /// driver, ADR-007) decides how often this is called (20 Hz
        /// contract). The per-tick pipeline is the authoritative simulation
        /// contract; the client presentation layer no longer runs these
        /// phases locally and instead consumes
        /// <see cref="GetAllSnapshots"/> after each tick:
        ///   1. Apply scheduled commands (player-ordered).
        ///   2. Clear invalid attack targets (dead or friendly).
        ///   3. Auto-acquire closest enemy for units with the flag set.
        ///   4. Move units, with attack-target pursuit overriding move orders.
        ///   5. Advance construction: builders inside a frame's work radius
        ///      grow its progress; completions flow power into the ledger.
        ///   6. Advance production: factory queues tick down; finished units
        ///      spawn at the exit point and move to their rally point.
        ///   7. Resolve combat via Core.CombatTickResolver.
        ///
        /// Audit finding 04 (P0), subpackage 2A: the unified death-cleanup
        /// sweep runs twice — before step 1 (entities already dead at entry
        /// release their registrations so a deferred Build can take the freed
        /// cell and no economy phase services the dead) and right after step 7
        /// (combat deaths release registrations in the death tick itself,
        /// before TickOnce returns, including on a terminal outcome). The
        /// relative order of all phases for living units is unchanged.
        ///
        /// A server without units advances the tick counter but simulates
        /// nothing and must not report a terminal (draw) outcome before the
        /// match is initialized — the server tick lifecycle is independent
        /// of match initialization (local host and future dedicated server).
        /// </summary>
        public void TickOnce()
        {
            CurrentTick++;

            if (Outcome.IsTerminal)
            {
                // Orders scheduled for a future tick can never run once this method
                // stops executing them, so their buckets are released instead of
                // sitting in the dictionary for the rest of the match.
                ReleaseAllScheduledCommands();

                // Even a finished match must retire processed corpses by the
                // ordinary T+R rule as CurrentTick advances; this only compacts
                // the roster and never resumes simulation, commands or combat.
                SweepDeadUnits();
                return;
            }

            if (UnitCount == 0)
            {
                return;
            }

            SweepDeadUnits();
            ExecuteScheduledCommands(CurrentTick);
            ClearInvalidAttackTargets();
            AcquireAutomaticTargets();
            AdvanceEconomy(); // Step 5.4.2 (RND §1.6): accruals and harvester steps run before general movement.
            MoveUnits();
            AdvanceConstruction(); // Step 5.3.2
            AdvanceProduction(); // Step 5.3.2: factory queues tick down between construction and combat.
            ResolveCombat(CurrentTick);
            SweepDeadUnits();
        }

        /// <summary>
        /// Audit finding 04 (P0), subpackage 2A: the single idempotent death
        /// cleanup pass over the existing roster list (no new collections).
        /// A record whose health reached 0 and whose cleanup has not run yet
        /// releases every registration it actually holds; processed corpses
        /// are skipped in O(1) on every later pass. Runs before deferred
        /// commands at tick entry and right after ResolveCombat, so by the end
        /// of the death tick no registration of the dead remains — including
        /// when the outcome turned terminal. Never throws: every registry
        /// removal is a safe no-op when the id is absent.
        /// </summary>
        private void SweepDeadUnits()
        {
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                UnitRecord unit = _orderedUnits[index];
                if (!unit.Combat.IsAlive && !unit.DeathCleanupDone)
                {
                    CleanupDeadUnit(unit);
                }
            }

            // Natural corpse expiry: stable compaction keeps the roster in
            // strictly ascending entity-id order (no swap-and-pop), and only
            // records whose registrations were released above may be removed.
            int count = _orderedUnits.Count;
            int write = 0;
            for (int read = 0; read < count; read++)
            {
                UnitRecord unit = _orderedUnits[read];
                bool expired = !unit.Combat.IsAlive &&
                               unit.DeathCleanupDone &&
                               CurrentTick >= unit.DeathTick &&
                               CurrentTick - unit.DeathTick >= (ulong)CorpseRetentionTicks;
                if (expired)
                {
                    _units.Remove(unit.Combat.Entity);
                    continue;
                }

                if (write != read)
                {
                    _orderedUnits[write] = unit;
                }

                write++;
            }

            if (write < count)
            {
                _orderedUnits.RemoveRange(write, count - write);
            }
        }

        /// <summary>
        /// Releases one dead record's registrations, keyed on what it actually
        /// holds — never on UnitKind, BlueprintId or PowerDelta alone, so
        /// completed and starting buildings, frames, direct registrations and
        /// legacy zero-blueprint buildings all clean up. A destroyed building
        /// refunds nobody: the construction refund and the burned production
        /// queue refund are computed by the registries but never deposited
        /// (the live-cancel path in <see cref="TryCancelBuilding"/> keeps its
        /// single 100% refund). Independent Supply Docks and Oil Derricks are
        /// world objects without roster records and are never visited; a dock
        /// or derrick whose id collides with a roster unit is explicitly
        /// spared (Codex 2A review P1). Harvesters and supply centers are
        /// registered in their own tables, so the dock guard never blocks
        /// their cleanup.
        /// </summary>
        private void CleanupDeadUnit(UnitRecord unit)
        {
            if (unit.DeathCleanupDone)
            {
                return;
            }

            ulong entityId = unit.Combat.Entity.Value;
            unit.DeathTick = CurrentTick;

            // Audit finding 09 (2B-1): a dead builder releases its own site binding
            // in the death tick, so the slot is free for a replacement command at
            // T+1 (commands execute before AdvanceConstruction's RemoveDead). The
            // site's own death path below still unassigns every bound builder;
            // UnassignBuilder is an idempotent no-op for them.
            _construction.UnassignBuilder(entityId);

            // An active frame: capture its builders before TryCancel unassigns
            // them, stop any still en-route move target, and drop the pending
            // factory exit. TryCancel also frees the placement record.
            if (_construction.TryGet(entityId, out _))
            {
                int collapsingBuilders = _construction.CopyBuildersForSite(entityId, _builderIdsScratch);
                if (_construction.TryCancel(entityId, out _))
                {
                    StopEnRouteBuilders(entityId, collapsingBuilders);
                }

                _pendingFactoryExitPoints.Remove(entityId);
            }

            // A completed factory's queue burns without refund; a record that
            // never registered is a no-op.
            _production.UnregisterBuilding(entityId, out _);
            _powerLedger.UnregisterBuilding(unit.Combat.Owner, entityId);
            _buildingPlacement.Unregister(entityId);
            if (!_economy.TryGetDockState(entityId, out _))
            {
                _economy.UnregisterEntity(entityId);
            }
            if (!_secondaryEconomy.TryGetDerrickState(entityId, out _))
            {
                _secondaryEconomy.UnregisterEntity(entityId);
            }

            unit.DeathCleanupDone = true;
        }

        /// <summary>Convenience for tests and batch hosting.</summary>
        public void ExecuteTicks(int count)
        {
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }

            for (var index = 0; index < count; index++)
            {
                TickOnce();
            }
        }

        /// <summary>
        /// Placeholder stats for construction frames until the blueprint
        /// registry (Step 5.5) supplies per-blueprint data.
        /// <see cref="CombatStats.IsValid"/> requires a positive damage; frames
        /// never acquire targets (<c>autoAcquire = false</c>) and nothing orders
        /// them to attack in Step 5.2.4, so the damage value is inert.
        /// </summary>
        private static readonly CombatStats FrameStats =
            new CombatStats(ConstructionRegistry.FrameMaximumHealth, 1, 0, 1);

        /// <summary>
        /// Per-tick construction phase (Step 5.2.4, between movement and
        /// combat). Projects the whole roster into pre-allocated builder inputs
        /// and advances every active site; completions connect power in the
        /// ledger. Sites of frames destroyed by combat never reach this phase:
        /// the unified death-cleanup sweep (audit finding 04) cancels them —
        /// un-placed, builders to Idle, power entry dropped, no refund
        /// (Generals canon: a destroyed construction refunds nobody) — in the
        /// death tick itself. Bails immediately while no site is active, so
        /// matches without construction pay nothing and see no behavior change.
        /// </summary>
        /// <summary>
        /// Per-tick economy phase (Step 5.4.2, RND §1.6): accruals and
        /// harvester FSM states run before general movement. Audit finding 11
        /// (P1): the phase no longer writes harvester positions — the single
        /// owner of <c>UnitRecord.Position</c> is <see cref="MoveUnits"/>.
        /// Instead the roster positions are fed into the registry, the FSM
        /// advances, and its auto-move requests are armed on the records so
        /// MoveUnits performs at most one step per tick. A manual Move/Rally
        /// target is never overwritten. Dead supply entities never reach this
        /// phase: the unified death-cleanup sweep (audit finding 04) already
        /// unregistered them at tick entry, before any economy accrual.
        /// Zero-GC: scratch buffers were pre-allocated in the constructor.
        /// </summary>
        private void AdvanceEconomy()
        {
            _secondaryEconomy.AdvanceTick(_secondaryUnitSource, _economy);

            int harvesterCount = _economy.CopyHarvesterSync(_harvesterSyncScratch);
            for (var index = 0; index < harvesterCount; index++)
            {
                HarvesterSyncEntry entry = _harvesterSyncScratch[index];
                if (_units.TryGetValue(new EntityId(entry.EntityId), out var harvester))
                {
                    _harvesterSyncScratch[index] = new HarvesterSyncEntry(entry.EntityId, harvester.Position);
                }
            }

            _economy.SyncHarvesterPositions(_harvesterSyncScratch.AsSpan(0, harvesterCount));
            _economy.AdvanceTick();

            int moveTargetCount = _economy.CopyHarvesterMoveTargets(_harvesterMoveTargetScratch);
            for (var index = 0; index < moveTargetCount; index++)
            {
                HarvesterMoveTargetEntry entry = _harvesterMoveTargetScratch[index];
                if (!_units.TryGetValue(new EntityId(entry.EntityId), out var harvester) ||
                    !harvester.Combat.IsAlive)
                {
                    continue;
                }

                if (entry.HasAutoMoveTarget)
                {
                    if (harvester.HarvesterManualOrder ||
                        (harvester.HasMoveTarget && !harvester.EconomyAutoMoveActive))
                    {
                        // A manual Move/Stop/Attack/Rally order still owns this
                        // record: the economy must not hijack the route.
                        continue;
                    }

                    harvester.HasMoveTarget = true;
                    harvester.MoveTarget = entry.AutoMoveTarget;
                    harvester.EconomyAutoMoveActive = true;
                }
                else if (harvester.EconomyAutoMoveActive)
                {
                    // The FSM left its moving state (arrived/loading/queued):
                    // drop the residual auto target instead of stepping on.
                    harvester.HasMoveTarget = false;
                    harvester.EconomyAutoMoveActive = false;
                }
            }
        }

        private void AdvanceConstruction()
        {
            if (_construction.Count == 0)
            {
                return;
            }

            // Snapshot every (site, builder) binding before AdvanceTick:
            // completion unassigns inside the registry, so the en-route move
            // targets can only be released from a pre-tick copy.
            int snapshotPairs = 0;
            for (var s = 0; s < _construction.Count; s++)
            {
                ulong siteId = _construction.GetAt(s).BuildingEntityId;
                int copied = _construction.CopyBuildersForSite(siteId, _builderIdsScratch);
                for (var b = 0; b < copied && snapshotPairs < _constructionSnapshotSites.Length; b++)
                {
                    _constructionSnapshotSites[snapshotPairs] = siteId;
                    _constructionSnapshotBuilders[snapshotPairs] = _builderIdsScratch[b];
                    snapshotPairs++;
                }
            }

            var count = 0;
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                _builderInputs[count++] = new BuilderTickInput(
                    unit.Combat.Entity.Value, unit.Position, unit.Combat.IsAlive);
            }

            var result = _construction.AdvanceTick(_builderInputs, count);
            for (var index = 0; index < result.CompletedCount; index++)
            {
                ulong buildingEntityId = _construction.GetCompletedBuildingEntityId(index);
                StopCompletedSiteBuilders(buildingEntityId, snapshotPairs);
                if (_units.TryGetValue(new EntityId(buildingEntityId), out var building))
                {
                    _powerLedger.NotifyBuildingCompleted(building.Combat.Owner, buildingEntityId);

                    // Step 5.5.3: a catalog-built frame completes at its real
                    // blueprint stats (full health — Generals canon). Frames
                    // built outside the catalog keep the legacy FrameStats line.
                    if (building.BlueprintId != 0 &&
                        _blueprintCatalog.TryGet(building.BlueprintId, out var definition))
                    {
                        building.Combat = new CombatantState(
                            building.Combat.Entity, building.Combat.Owner, definition.Stats);

                        // Audit finding 06 (P1): the ready transition arms a
                        // completed Defense structure's auto-acquire and marks
                        // its power dependence from the catalog row.
                        ApplyDefenseReadinessPolicy(building, definition);
                    }

                    // A completed factory frame joins the production registry
                    // with the exit point chosen at build start (Step 5.3.2).
                    if (_pendingFactoryExitPoints.TryGetValue(buildingEntityId, out var pendingExit))
                    {
                        _production.TryRegisterBuilding(
                            buildingEntityId, building.Combat.Owner, building.Position, pendingExit);
                        _pendingFactoryExitPoints.Remove(buildingEntityId);
                    }

                    RegisterCompletedEconomyBuilding(buildingEntityId, building);
                }
            }
        }

        /// <summary>
        /// Auto-registers a completed building in the economy registries by its
        /// archetype (Step 5.4.2). The frame carried its final kind from tick
        /// 0, so the roster record is the single classification source. A full
        /// registry leaves the building standing but economically inert —
        /// completion must never fail because a ledger is full.
        /// </summary>
        private void RegisterCompletedEconomyBuilding(ulong buildingEntityId, UnitRecord building)
        {
            switch (building.UnitKind)
            {
                case UnitKinds.SupplyCenter:
                    _economy.TryRegisterCenter(buildingEntityId, building.Combat.Owner, building.Position, out _);
                    break;
                case UnitKinds.DropZone:
                    _secondaryEconomy.TryRegisterIncomeBuilding(
                        buildingEntityId, building.Combat.Owner, SecondaryIncomeKind.DropZone, out _);
                    break;
                case UnitKinds.BlackMarket:
                    _secondaryEconomy.TryRegisterIncomeBuilding(
                        buildingEntityId, building.Combat.Owner, SecondaryIncomeKind.BlackMarket, out _);
                    break;
                case UnitKinds.OilRig:
                    _secondaryEconomy.TryRegisterIncomeBuilding(
                        buildingEntityId, building.Combat.Owner, SecondaryIncomeKind.OilRig, out _);
                    break;
                case UnitKinds.LogisticsHub:
                    _secondaryEconomy.TryRegisterIncomeBuilding(
                        buildingEntityId, building.Combat.Owner, SecondaryIncomeKind.LogisticsHub, out _);
                    break;
            }
        }

        /// <summary>
        /// Audit finding 06 (P1), subpackage 1C: the defense readiness policy,
        /// applied at the ready transition (construction completion or a
        /// blueprint-backed InitializeMatch spawn). A completed Defense-category
        /// structure with positive Damage owns auto-acquire by default and is
        /// power-gated iff its catalog row consumes power. Classification reads
        /// the catalog row only — never the entity id, health or legacy kind
        /// (frames carry an id and positive damage too). Other categories,
        /// including Superweapon, never gain auto-acquire here.
        /// </summary>
        private static void ApplyDefenseReadinessPolicy(UnitRecord record, BlueprintDefinition definition)
        {
            if (definition.Category == BlueprintCategory.Defense && definition.Stats.Damage > 0)
            {
                record.IsCompletedDefense = true;
                record.IsPowerGatedDefense = definition.PowerConsumption > 0;
                record.AutoAcquireEnemies = true;
            }
        }

        /// <summary>
        /// Placeholder stats for produced units until the blueprint registry
        /// (Step 5.5) provides per-blueprint data (Step 5.3.2 defaults).
        /// </summary>
        private static readonly CombatStats DefaultProducedUnitStats = new CombatStats(100, 25, 7000, 10);

        private const int DefaultProducedUnitSpeed = 500;

        /// <summary>
        /// Per-tick production phase (Step 5.3.2, between construction and
        /// combat). Advances every factory queue within the free roster budget
        /// and spawns finished units; units with a rally point immediately
        /// receive their march order (the direct-record analogue of executing a
        /// Move order). Destroyed factories never reach this phase: the unified
        /// death-cleanup sweep (audit finding 04) unregisters them in the death
        /// tick — Generals canon: a destroyed building refunds nobody, the
        /// queue burns. Bails immediately while no factory is active.
        /// </summary>
        private void AdvanceProduction()
        {
            if (_production.Count == 0)
            {
                return;
            }

            int idSlots = 0;
            if (IsAutoEntityIdAvailable())
            {
                ulong remainingIds = MaxEncodableEntityValue - _nextEntityValue + 1UL;
                idSlots = remainingIds > (ulong)SimulationConstants.MaxUnitsPerMatch
                    ? SimulationConstants.MaxUnitsPerMatch
                    : (int)remainingIds;
            }

            // Under capacity pressure a ready order may evict the oldest fully
            // cleaned corpse early so production is not stalled. Only as many
            // slots are opened as factories could actually complete this tick.
            int potentialCompletions = Math.Min(CountProductionCompletionsThisTick(), idSlots);
            int freeSlots = Math.Max(0, SimulationConstants.MaxUnitsPerMatch - _units.Count);
            int needed = potentialCompletions - freeSlots;
            while (needed > 0 && TryEvictOldestProcessedCorpse())
            {
                needed--;
            }

            int availableSlots = idSlots == 0
                ? 0
                : Math.Min(Math.Max(0, SimulationConstants.MaxUnitsPerMatch - _units.Count), idSlots);
            int completedCount = _production.AdvanceTick(
                _powerLedger, _buildingPlacement, _productionCompletionsScratch, availableSlots);

            for (var index = 0; index < completedCount; index++)
            {
                ProductionCompletedUnit completed = _productionCompletionsScratch[index];
                ProducedUnitBlueprint blueprint = ResolveBlueprint(completed.BlueprintId);

                var entityValue = _nextEntityValue;
                var entity = new EntityId(entityValue);
                SpawnUnitCore(
                    entity,
                    completed.Owner,
                    blueprint.Stats,
                    completed.SpawnPosition,
                    blueprint.SpeedMmPerTick,
                    blueprint.AutoAcquire,
                    blueprint.UnitKind,
                    completed.BlueprintId);
                _nextEntityValue = entityValue + 1;

                RegisterProducedEconomyUnit(entity, completed, blueprint);

                if (completed.HasRally && _units.TryGetValue(entity, out var unitRecord))
                {
                    // Audit finding 11: the RallyPoint march runs under manual
                    // control so the economy cannot intercept the harvester on
                    // its first tick; the shared arrival policy resumes
                    // harvesting only if the rally point ends near a dock/center.
                    if (_economy.TryBeginManualControl(entity.Value))
                    {
                        unitRecord.HarvesterManualOrder = true;
                        unitRecord.HarvesterManualMove = true;
                    }

                    // The authoritative analogue of executing a rally Move
                    // order, straight on the record — no command round-trip.
                    unitRecord.EconomyAutoMoveActive = false;
                    unitRecord.HasMoveTarget = true;
                    unitRecord.MoveTarget = completed.RallyPoint;
                    unitRecord.Combat.ClearTarget();
                    unitRecord.AutoAcquireEnemies = false;
                }
            }
        }

        /// <summary>
        /// Number of factories whose queue head can complete on this tick with
        /// the current power rate (at most one per building). Used only to size
        /// early corpse eviction under capacity pressure; a factory cannot lose
        /// its held order when no evictable corpse exists.
        /// </summary>
        private int CountProductionCompletionsThisTick()
        {
            int possible = 0;
            for (int index = 0; index < _production.Count; index++)
            {
                BuildingProductionState state = _production.GetAt(index);
                if (state.QueueCount == 0 ||
                    !_production.TryGetQueueItem(state.BuildingEntityId, 0, out var head))
                {
                    continue;
                }

                if (head.RemainingTicks == 0)
                {
                    possible++;
                    continue;
                }

                bool isLowPower = _powerLedger != null &&
                                  _powerLedger.GetPowerState(state.Owner).IsLowPower &&
                                  !_powerLedger.IsPowerExempt(state.Owner);
                int rateMilli = isLowPower
                    ? ProductionQueueRegistry.LowPowerProductionRatePermille
                    : ProductionQueueRegistry.NormalProductionRatePermille;
                int accumulator = state.WorkMilliAccumulator + rateMilli;
                int remaining = head.RemainingTicks;
                while (accumulator >= 1000 && remaining > 0)
                {
                    remaining--;
                    accumulator -= 1000;
                }

                if (remaining == 0)
                {
                    possible++;
                }
            }

            return possible;
        }

        /// <summary>
        /// Auto-registers a produced unit in the economy registries by its
        /// archetype (Step 5.4.2): harvesters join the supply FSM with the
        /// canonical capacity, hackers join the secondary income registry. A
        /// full registry leaves the unit combat-effective but economically
        /// inert — the spawn itself must never fail on a full ledger.
        /// </summary>
        private void RegisterProducedEconomyUnit(
            EntityId entity,
            ProductionCompletedUnit completed,
            ProducedUnitBlueprint blueprint)
        {
            if (blueprint.UnitKind == UnitKinds.Harvester)
            {
                _economy.TryRegisterHarvester(
                    entity.Value,
                    completed.Owner,
                    completed.SpawnPosition,
                    blueprint.SpeedMmPerTick,
                    SimulationConstants.DefaultHarvesterCapacityDollars,
                    out _);
            }
            else if (blueprint.UnitKind == UnitKinds.Hacker)
            {
                _secondaryEconomy.TryRegisterHacker(entity.Value, completed.Owner, out _);
            }
        }

        private ProducedUnitBlueprint ResolveBlueprint(ushort blueprintId)
        {
            // An explicit registration is an override: the economy tests (and
            // any future integration) pin custom archetypes on ids the catalog
            // also carries, and the override must win. The catalog is the
            // Step 5.5.3 source of truth for everything not overridden.
            if (_blueprints.TryGetValue(blueprintId, out ProducedUnitBlueprint blueprint))
            {
                return blueprint;
            }

            if (_blueprintCatalog.TryGet(blueprintId, out var definition))
            {
                return new ProducedUnitBlueprint(
                    definition.Stats, definition.SpeedMmPerTick, definition.LegacyKind);
            }

            return new ProducedUnitBlueprint(
                DefaultProducedUnitStats, DefaultProducedUnitSpeed, UnitKinds.Tank);
        }

        /// <summary>
        /// Registers an already-completed building as a production factory
        /// (Step 5.3.2). The building must exist, be alive and leave the
        /// construction registry (a frame under construction cannot produce).
        /// </summary>
        public bool TryRegisterProductionBuilding(ulong buildingEntityId, WorldPointMm? exitPoint = null)
        {
            if (!_units.TryGetValue(new EntityId(buildingEntityId), out var building) ||
                !building.Combat.IsAlive)
            {
                return false;
            }

            if (_construction.TryGet(buildingEntityId, out _))
            {
                return false;
            }

            return _production.TryRegisterBuilding(
                buildingEntityId, building.Combat.Owner, building.Position, exitPoint);
        }

        /// <summary>
        /// Books a neutral supply dock in the economy registry (Step 5.4.2 test
        /// and scenario path). The dock is a world object — no roster unit is
        /// required, so the entity id may point anywhere outside the roster.
        /// The id must not collide with any other economy entity (one global
        /// entity-id space across both registries).
        /// </summary>
        public bool TryRegisterSupplyDock(
            ulong entityId,
            WorldPointMm position,
            int initialDollars,
            out EconomyRegistrationRejection rejection)
        {
            if (_secondaryEconomy.IsKnownEntity(entityId))
            {
                rejection = EconomyRegistrationRejection.DuplicateEntity;
                return false;
            }

            return _economy.TryRegisterDock(entityId, position, initialDollars, out rejection);
        }

        /// <summary>Fixed starting docks provisioned by the current match config.</summary>
        public int SupplyDockCount => _supplyDockCount;

        /// <summary>Descriptor of fixed dock <paramref name="index"/> (0..2).</summary>
        public bool TryGetSupplyDockSpec(int index, out SupplyDockSpec spec)
        {
            for (var slot = 0; slot < _supplyDockCount; slot++)
            {
                if (_supplyDockSpecs[slot].Index == index)
                {
                    spec = _supplyDockSpecs[slot];
                    return true;
                }
            }

            spec = default;
            return false;
        }

        /// <summary>
        /// Authoritative depletion query for fixed dock <paramref name="index"/>.
        /// Returns false when the match has no such configured dock or the
        /// economy ledger cannot resolve it (unknown — never guess depleted).
        /// </summary>
        public bool TryGetSupplyDockDepleted(int index, out bool depleted)
        {
            depleted = false;
            if (!TryGetSupplyDockSpec(index, out var spec))
            {
                return false;
            }

            if (!_economy.TryGetDockState(spec.EntityId, out var snapshot))
            {
                return false;
            }

            depleted = snapshot.RemainingDollars <= 0;
            return true;
        }

        /// <summary>
        /// Authoritative depletion flags for the fixed docks, ready for the
        /// broadcast codec. Stable index i sets bit i; dock count is the
        /// configured count (2 for the 1v1 layout).
        /// </summary>
        public SupplyDockStatePayload BuildSupplyDockStatePayload()
        {
            byte flags = 0;
            for (var slot = 0; slot < _supplyDockCount; slot++)
            {
                var index = _supplyDockSpecs[slot].Index;
                if (TryGetSupplyDockDepleted(index, out var depleted) && depleted)
                {
                    flags |= (byte)(1 << index);
                }
            }

            return new SupplyDockStatePayload(
                SupplyDockStateCodec.Version, (byte)_supplyDockCount, flags);
        }

        private void RegisterConfiguredSupplyDocks(SupplyDockSpec[] docks)
        {
            _supplyDockSpecs = Array.Empty<SupplyDockSpec>();
            _supplyDockCount = 0;
            if (docks == null || docks.Length == 0)
            {
                return;
            }

            var copy = new SupplyDockSpec[docks.Length];
            for (var index = 0; index < docks.Length; index++)
            {
                var spec = docks[index];
                var footprint = new BuildingFootprint(
                    spec.FootprintWidthCells * BuildingFootprint.SnapStepMm,
                    spec.FootprintHeightCells * BuildingFootprint.SnapStepMm);
                if (!_buildingPlacement.TryRegister(
                        spec.EntityId, spec.Position, footprint, out _))
                {
                    throw new InvalidOperationException(
                        $"Cannot initialize match: supply dock {spec.Index} overlaps an existing structure.");
                }

                if (!_economy.TryRegisterDock(
                        spec.EntityId, spec.Position, spec.InitialDollars, out var rejection))
                {
                    throw new InvalidOperationException(
                        $"Cannot initialize match: supply dock {spec.Index} was refused: {rejection}.");
                }

                copy[index] = spec;
                _supplyDockCount = index + 1;
            }

            _supplyDockSpecs = copy;
        }

        /// <summary>
        /// Books a neutral Oil Derrick in the secondary economy (Step 5.4.2
        /// test and scenario path). The derrick is a world object — no roster
        /// unit is required. The id must not collide with any other economy
        /// entity (one global entity-id space across both registries).
        /// </summary>
        public bool TryRegisterOilDerrick(ulong entityId, WorldPointMm position, out EconomyRegistrationRejection rejection)
        {
            if (_economy.IsKnownEntity(entityId))
            {
                rejection = EconomyRegistrationRejection.DuplicateEntity;
                return false;
            }

            return _secondaryEconomy.TryRegisterOilDerrick(entityId, position, out rejection);
        }

        /// <summary>
        /// Authoritative Oil Derrick capture order (Step 5.4.2). Fails closed
        /// on the roster side — the unit must exist, be alive, belong to the
        /// player and be an <see cref="UnitKinds.Infantry"/> kind — then hands
        /// the capture to the secondary registry with the unit's current
        /// health as the damage baseline for the interruption check.
        /// </summary>
        public bool TryOrderCapture(PlayerId player, ulong infantryEntityId, ulong derrickEntityId)
        {
            if (!player.IsValid)
            {
                return false;
            }

            if (!_units.TryGetValue(new EntityId(infantryEntityId), out var infantry) ||
                !infantry.Combat.IsAlive ||
                infantry.Combat.Owner.Value != player.Value ||
                infantry.UnitKind != UnitKinds.Infantry)
            {
                return false;
            }

            return _secondaryEconomy.TryOrderCapture(
                derrickEntityId, player, infantryEntityId, infantry.Combat.CurrentHealth) ==
                DerrickCaptureRejection.None;
        }

        /// <summary>
        /// Registers produced-unit stats for a blueprint id (Step 5.3.2 bridge
        /// until the full blueprint registry lands in Step 5.5). Unknown ids
        /// fall back to the default tank blueprint at spawn time.
        /// </summary>
        public void RegisterBlueprint(ushort blueprintId, CombatStats stats, int speedMmPerTick, byte unitKind, bool autoAcquire = true)
        {
            _blueprints[blueprintId] = new ProducedUnitBlueprint(stats, speedMmPerTick, unitKind, autoAcquire);
        }

        /// <summary>
        /// Authoritative production-order gate (Step 5.3.2). Rejection chain:
        /// invalid player → unknown building → foreign owner (anti-oracle) →
        /// dead building → frame under construction → completed building that
        /// is not a factory → blueprint/queue validation in the registry.
        /// </summary>
        public bool TryEnqueueProduce(
            PlayerId player,
            ulong buildingEntityId,
            ushort blueprintId,
            ushort buildTicks,
            int cost,
            out ProductionRejection rejection)
        {
            if (!player.IsValid)
            {
                rejection = ProductionRejection.InvalidOwner;
                return false;
            }

            if (!_units.TryGetValue(new EntityId(buildingEntityId), out var building))
            {
                rejection = ProductionRejection.BuildingNotFound;
                return false;
            }

            if (building.Combat.Owner.Value != player.Value)
            {
                rejection = ProductionRejection.InvalidOwner;
                return false;
            }

            if (!building.Combat.IsAlive)
            {
                rejection = ProductionRejection.BuildingDead;
                return false;
            }

            if (_construction.TryGet(buildingEntityId, out _))
            {
                rejection = ProductionRejection.BuildingNotCompleted;
                return false;
            }

            if (!_production.TryGetBuildingState(buildingEntityId, out _))
            {
                rejection = ProductionRejection.BuildingNotFound;
                return false;
            }

            rejection = _production.TryEnqueue(buildingEntityId, player, blueprintId, buildTicks, cost);
            return rejection == ProductionRejection.None;
        }

        /// <summary>
        /// Authoritative production-cancel gate (Step 5.3.2): the same fail-closed
        /// chain as <see cref="TryEnqueueProduce"/>, then a full (100%) refund of
        /// the cancelled order.
        /// </summary>
        public bool TryCancelProduce(
            PlayerId player,
            ulong buildingEntityId,
            int slotIndex,
            out int refundCost,
            out ProductionRejection rejection)
        {
            refundCost = 0;
            if (!player.IsValid)
            {
                rejection = ProductionRejection.InvalidOwner;
                return false;
            }

            if (!_units.TryGetValue(new EntityId(buildingEntityId), out var building))
            {
                rejection = ProductionRejection.BuildingNotFound;
                return false;
            }

            if (building.Combat.Owner.Value != player.Value)
            {
                rejection = ProductionRejection.InvalidOwner;
                return false;
            }

            if (!building.Combat.IsAlive)
            {
                rejection = ProductionRejection.BuildingDead;
                return false;
            }

            if (_construction.TryGet(buildingEntityId, out _))
            {
                rejection = ProductionRejection.BuildingNotCompleted;
                return false;
            }

            if (!_production.TryGetBuildingState(buildingEntityId, out _))
            {
                rejection = ProductionRejection.BuildingNotFound;
                return false;
            }

            rejection = _production.TryCancel(buildingEntityId, player, slotIndex, out refundCost);
            if (rejection != ProductionRejection.None)
            {
                return false;
            }

            // M2 remediation (P1-04): the full (100%) refund reaches the
            // wallet here — before this fix a cancelled order evaporated its
            // cost while the refund number was reported but never deposited.
            _economy.AddCredits(player, refundCost);
            return true;
        }

        /// <summary>
        /// Authoritative rally gate (Step 5.3.2). Fail-closed: an unknown, dead
        /// or non-factory building all report <see cref="SetRallyRejection.BuildingNotFound"/>;
        /// the registry then handles bounds and 500 mm snapping.
        /// </summary>
        public bool TrySetRallyPoint(
            PlayerId player,
            ulong buildingEntityId,
            WorldPointMm rallyPoint,
            out SetRallyRejection rejection)
        {
            if (!player.IsValid)
            {
                rejection = SetRallyRejection.InvalidOwner;
                return false;
            }

            if (!_units.TryGetValue(new EntityId(buildingEntityId), out var building) ||
                !building.Combat.IsAlive ||
                !_production.TryGetBuildingState(buildingEntityId, out _))
            {
                rejection = SetRallyRejection.BuildingNotFound;
                return false;
            }

            if (building.Combat.Owner.Value != player.Value)
            {
                rejection = SetRallyRejection.InvalidOwner;
                return false;
            }

            rejection = _production.TrySetRallyPoint(buildingEntityId, player, rallyPoint);
            return rejection == SetRallyRejection.None;
        }

        /// <summary>
        /// Wire-level build gate (Step 5.5.2, CommandWireCodec v2
        /// <c>GameCommandType.Build</c>; Step 5.5.3 tightened; M2 remediation
        /// hardened). Follows the TryEnqueueMove pattern: common header
        /// validation, per-command gates, sequence commit — and on success the
        /// construction frame actually starts through
        /// <see cref="TryStartBuilding"/>. The wire payload names the blueprint
        /// and the origin cell only; every numeric input (footprint, cost,
        /// power delta, work rate, final archetype) is resolved from the
        /// blueprint catalog server-side, so a client cannot understate a cost
        /// or oversize a footprint.
        ///
        /// Step 5.5.3: a builder entity is REQUIRED — every faction fields a
        /// physical builder, and building from thin air is refused
        /// (<see cref="MatchCommandRejection.BuilderRequired"/>); the gate then
        /// validates it as a living owned unit. M2 remediation (P1-08): the
        /// builder must also be a catalog builder row (checked by blueprint id
        /// — builder rows share the mobile-armed legacy kind with combat
        /// vehicles) and the blueprint must belong to the player's faction
        /// (<see cref="MatchCommandRejection.FactionMismatch"/>) or be neutral.
        /// A failed builder assignment rolls the whole order back — the site
        /// is cancelled with its full refund.
        ///
        /// M2 remediation (P1-04): the credit debit is the FIRST state mutation
        /// of an accepted order; every rejection before it leaves the world,
        /// the entity counter and the wallet untouched. If the construction
        /// start itself fails the debit is refunded and the freshly allocated
        /// entity id rewound (no frame was created, so no corpse holds the id).
        ///
        /// M2 remediation (P1-05): the power delta flips to the ledger's
        /// production-positive convention — a reactor raises NetPower, a
        /// factory lowers it. M2 remediation (P1-06): factory/barracks rows
        /// start as production buildings and register in the production
        /// registry on completion. M2 remediation (P1-07), superseded by audit
        /// finding 07 (subpackage 1C): the build duration is the catalog's raw
        /// BuildTimeTicks in the registry's exact mode — no 1000/T rounding.
        ///
        /// The secondary-income classes (DropZone, BlackMarket, OilRig,
        /// InternetCenter, LogisticsHub) are capped at four per player
        /// IN TOTAL (M2 remediation P1-09), counting completed buildings and
        /// in-progress frames alike — frames carry their final kind from tick 0.
        /// M2 remediation (P1-10): the grid cell is range-checked before the mm
        /// multiplication so a hostile cell cannot wrap the 32-bit product back
        /// inside the map bounds; the placement registry still applies its own
        /// snapping, bounds and overlap checks. N-07 remediation (supersedes
        /// the N-01 category gate): only positive-footprint rows pass — a
        /// mobile blueprint's zero footprint would throw below the gate and
        /// the transport would swallow the packet without a CommandAck answer,
        /// while every building category (Building/Supply/Defense/Superweapon)
        /// keeps building through the wire.
        /// </summary>
        public MatchCommandRejection TryOrderBuild(
            CommandHeader header,
            EntityId builder,
            BlueprintId blueprint,
            int gridCellX,
            int gridCellZ)
        {
            var headerRejection = ValidateCommonHeader(header, GameCommandType.Build);
            if (headerRejection != MatchCommandRejection.None)
            {
                return headerRejection;
            }

            // Audit finding 03 (P0), subpackage 1B: receipt validates only the
            // STATIC identity (catalog row, footprint, builder ownership/kind,
            // neutral/faction rules) and the static geometry (cell range, map
            // bounds). Every DYNAMIC condition — credits, cell occupancy left
            // by earlier commands in T, builder busy, roster/registry caps,
            // the secondary-income ceiling — is decided at execution against
            // the live world (ExecuteBuild). Receipt mutates nothing but the
            // schedule and the sequence bookkeeping.
            var identity = ValidateBuildIdentity(header, builder, blueprint, out var definition);
            if (identity != MatchCommandRejection.None)
            {
                return identity;
            }

            var geometry = ValidateBuildGeometry(
                definition, gridCellX, gridCellZ, checkOverlap: false, out _, out _);
            if (geometry != MatchCommandRejection.None)
            {
                return geometry;
            }

            var command = RentCommand();
            command.Header = header;
            command.BuildBuilder = builder;
            command.BuildBlueprint = blueprint;
            command.BuildCellX = gridCellX;
            command.BuildCellZ = gridCellZ;
            Schedule(command, header.RequestedTick);
            CommitSequence(header.Player, header.Sequence);
            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Static identity gate shared by Build receipt and execution (audit
        /// finding 03): catalog row, positive footprint, builder validity /
        /// ownership / liveness / builder-kind, neutral-row and faction rules.
        /// These do not depend on tick state, but execution re-runs them so a
        /// builder that died or changed owner between receipt and T is refused.
        /// </summary>
        private MatchCommandRejection ValidateBuildIdentity(
            CommandHeader header,
            EntityId builder,
            BlueprintId blueprint,
            out BlueprintDefinition definition)
        {
            // N-07 remediation (supersedes the N-01 category gate): only rows
            // with a real footprint are raisable through the Build gate.
            // Structures span FOUR catalog categories (Building, Supply,
            // Defense, Superweapon), so the category is not the discriminator;
            // the zero-footprint mobile rows are. A mobile blueprint below this
            // gate would throw inside the BuildingFootprint constructor.
            if (!_blueprintCatalog.TryGet(blueprint, out definition))
            {
                return MatchCommandRejection.UnknownBlueprint;
            }

            if (definition.FootprintWidthCells <= 0 ||
                definition.FootprintHeightCells <= 0)
            {
                return MatchCommandRejection.InvalidPayload;
            }

            if (!builder.IsValid)
            {
                return MatchCommandRejection.BuilderRequired;
            }

            var builderRejection = ValidateControllable(builder, header.Player);
            if (builderRejection != MatchCommandRejection.None)
            {
                return builderRejection;
            }

            // M2 remediation (P1-08): only catalog builder rows may build. The
            // legacy kind cannot discriminate — builder rows share the
            // mobile-armed Tank kind (Infantry for the GLA Worker) with combat
            // units — so the check runs on the blueprint id the frame was
            // spawned from.
            if (!_units.TryGetValue(builder, out var builderRecord) ||
                !FactionRosterCompletenessValidator.IsBuilderBlueprint(
                    builderRecord.BlueprintId))
            {
                return MatchCommandRejection.BuilderRequired;
            }

            // Audit 8dabda4 finding 05 (P1): neutral map objects (the 1/2/10/11
            // world rows) are scenery, not player construction.
            if (definition.Faction == FactionId.None)
            {
                return MatchCommandRejection.InvalidPayload;
            }

            // M2 remediation (P1-08), re-keyed by audit finding 05: a blueprint
            // authored for another faction is refused. Fail-closed on coverage:
            // a player the faction table does not cover cannot prove its
            // faction. Hosts without a faction table keep the pre-remediation
            // behaviour — there is no faction data to compare.
            if (_playerFactions != null &&
                (header.Player.Value >= _playerFactions.Length ||
                 _playerFactions[header.Player.Value] != definition.Faction))
            {
                return MatchCommandRejection.FactionMismatch;
            }

            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Build geometry gate (audit finding 03). The cell range and map
        /// bounds are static (checked at receipt and again at execution); the
        /// strict AABB overlap is DYNAMIC — it is checked only at execution
        /// (<paramref name="checkOverlap"/>), against the placements left by
        /// every earlier command in the same tick, so a Cancel that frees a
        /// cell before this Build runs is honoured.
        /// </summary>
        private MatchCommandRejection ValidateBuildGeometry(
            BlueprintDefinition definition,
            int gridCellX,
            int gridCellZ,
            bool checkOverlap,
            out WorldPointMm center,
            out BuildingFootprint footprint)
        {
            center = default;
            footprint = default;

            // M2 remediation (P1-10): range-check the cell before the mm
            // multiplication. An unchecked cell could wrap the 32-bit product
            // back inside the map bounds. No Math.Abs — int.MinValue overflows.
            if (gridCellX > MaxGridCellCoordinate ||
                gridCellX < -MaxGridCellCoordinate ||
                gridCellZ > MaxGridCellCoordinate ||
                gridCellZ < -MaxGridCellCoordinate)
            {
                return MatchCommandRejection.ConstructionRejected;
            }

            var stepMm = SnapGrid.DefaultSnapStepMm;
            // Audit finding 08 (P1), subpackage 2A: the shared cell→centre
            // helper resolves the EXACT centre the client ghost draws; the
            // range gate above already refused invalid cells, so the helper's
            // overflow guard can never throw on this path.
            center = SnapGrid.GridCellToCenterPointMm(gridCellX, gridCellZ, stepMm);
            footprint = new BuildingFootprint(
                definition.FootprintWidthCells * stepMm,
                definition.FootprintHeightCells * stepMm);

            if (checkOverlap)
            {
                if (_buildingPlacement.ValidatePlacement(center, footprint) !=
                    PlacementRejection.None)
                {
                    return MatchCommandRejection.ConstructionRejected;
                }
            }
            else if (!_buildingPlacement.IsInsideMapBounds(center, footprint))
            {
                return MatchCommandRejection.ConstructionRejected;
            }

            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Executes a deferred Build at its scheduled tick (audit finding 03).
        /// Re-runs the static identity/geometry gates, then decides every
        /// dynamic condition against the state left by all earlier commands in
        /// this tick, in the original gate order. Atomic: a dynamic refusal
        /// leaves the world exactly as it was before this command (the credit
        /// debit is the first mutation; a refused start refunds and rewinds the
        /// id; the builder-assignment pre-checks exhaust every failure mode so
        /// the defensive rollback below can never strand a dead frame).
        /// </summary>
        private MatchCommandRejection ExecuteBuild(ScheduledCommand command)
        {
            var header = command.Header;
            var builder = command.BuildBuilder;
            var blueprint = command.BuildBlueprint;

            var identity = ValidateBuildIdentity(header, builder, blueprint, out var definition);
            if (identity != MatchCommandRejection.None)
            {
                return identity;
            }

            // M2 remediation (P1-09): the four-building ceiling covers the
            // whole secondary-income class, not one kind at a time. Decided at
            // T so frames started by earlier commands in this tick count.
            if (FactionRosterCompletenessValidator.IsSecondaryIncomeKind(
                    definition.LegacyKind) &&
                CountSecondaryIncomeBuildings(header.Player) >=
                SimulationConstants.MaxSecondaryBuildingsPerPlayer)
            {
                return MatchCommandRejection.ConstructionRejected;
            }

            var geometry = ValidateBuildGeometry(
                definition, command.BuildCellX, command.BuildCellZ,
                checkOverlap: true, out var center, out var footprint);
            if (geometry != MatchCommandRejection.None)
            {
                return geometry;
            }

            // Roster capacity decided at T (a spawn by an earlier command in
            // this tick may have filled it). Eviction of an old corpse happens
            // only after all validation gates pass, inside TryStartBuildingCore.
            if (!HasRosterCapacityForOne() || !IsAutoEntityIdAvailable())
            {
                return MatchCommandRejection.ConstructionRejected;
            }

            // M2 remediation (P1-08): a builder holding an assignment (or a
            // saturated assignment table) fails before the site exists. A Stop
            // earlier in this tick may have freed the builder — that is the
            // point of deciding this at T.
            if (_construction.TryGetBuilderActivity(builder.Value, out _))
            {
                return MatchCommandRejection.BuilderRequired;
            }

            if (_construction.TotalAssignedBuilders >= BuilderFsm.MaxBuilders)
            {
                return MatchCommandRejection.BuilderRequired;
            }

            // M2 remediation (P1-04): the credit debit is the first mutation.
            if (!_economy.TrySpendCredits(header.Player, definition.Cost))
            {
                return MatchCommandRejection.InsufficientFunds;
            }

            var buildingEntityValue = _nextEntityValue;
            // Audit finding 07 (P1), subpackage 1C: the ordinary gameplay Build
            // path uses the registry's EXACT duration mode — the catalog's raw
            // BuildTimeTicks, no 1000/T rounding. The shared transaction core
            // keeps the placement/power/credit/id/builder atomicity intact.
            // Audit finding 08 (P1), subpackage 2A: the geometry gate resolved
            // the EXACT cell centre — snapCenter:false keeps it verbatim through
            // the site, the placement record and the unit position, so the
            // server, the client ghost and replication share one centre.
            var started = TryStartBuildingCore(
                header.Player,
                buildingEntityValue,
                center,
                footprint,
                ConstructionMethod.DozerWorker,
                baseWorkPerTick: 0,
                exactBuildTimeTicks: definition.BuildTimeTicks,
                definition.Cost,
                definition.PowerProduction - definition.PowerConsumption,
                FactionRosterCompletenessValidator.IsProductionBuildingBlueprint(
                    blueprint.Value),
                null,
                definition.LegacyKind,
                blueprint.Value,
                snapCenter: false,
                out _);

            if (!started)
            {
                // M2 remediation (P1-04) state-safety invariant: a refused
                // start refunds the wallet and rewinds the entity counter.
                // TryStartBuilding rolls back everything it touched and, having
                // failed, spawned no frame — no unit holds the id.
                _nextEntityValue = buildingEntityValue;
                _economy.AddCredits(header.Player, definition.Cost);
                return MatchCommandRejection.ConstructionRejected;
            }

            // Step 5.6.1: the validated builder is assigned to the fresh site.
            // GLA fields Worker builders (cap 3 per site), everyone else Dozers
            // (cap 1). The pre-checks above exhaust every assignment failure
            // mode for a fresh site (builder alive/owned/not-assigned, table not
            // full, site just started with zero builders), so this cannot fail.
            var assignment = TryAssignBuilder(
                header.Player,
                builder.Value,
                IsGlaPlayer(header.Player) ? BuilderKind.Worker : BuilderKind.Dozer,
                buildingEntityValue);

            if (assignment != BuilderAssignmentRejection.None)
            {
                // Audit finding 03: unreachable by construction. Defensive FULL
                // rollback (no dead frame, no consumed id) instead of the base's
                // cancel-leaves-corpse path: refund through the regular cancel,
                // then remove the freshly spawned frame and rewind the counter.
                TryCancelBuilding(header.Player, buildingEntityValue, out _);
                RemoveSpawnedFrame(buildingEntityValue);
                _nextEntityValue = buildingEntityValue;
                return MatchCommandRejection.BuilderRequired;
            }

            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Removes a just-spawned frame from the rosters (audit finding 03
        /// defensive rollback only). The frame was the sole consumer of its id
        /// and nothing else references it, so removal is clean and the id can be
        /// handed out again. Never called on the normal execution path.
        /// </summary>
        private void RemoveSpawnedFrame(ulong buildingEntityValue)
        {
            var entity = new EntityId(buildingEntityValue);
            _units.Remove(entity);
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                if (_orderedUnits[index].Combat.Entity.Value == buildingEntityValue)
                {
                    _orderedUnits.RemoveAt(index);
                    break;
                }
            }
        }

        /// <summary>
        /// Wire-level production gate (Step 5.5.2, CommandWireCodec v2
        /// <c>GameCommandType.Produce</c>). Resolves build time and cost from
        /// the blueprint catalog — the wire carries only the blueprint id — and
        /// enqueues through <see cref="TryEnqueueProduce"/>. The sequence commits
        /// even on a rejection: the client saw this sequence number, so a retry
        /// must not be answered as a replay.
        /// </summary>
        public MatchCommandRejection TryScheduleProduction(
            CommandHeader header,
            EntityId factory,
            BlueprintId blueprint)
        {
            var headerRejection = ValidateCommonHeader(header, GameCommandType.Produce);
            if (headerRejection != MatchCommandRejection.None)
            {
                return headerRejection;
            }

            // The sequence commits on every outcome after a valid header (the
            // base policy): a refused produce is a legitimate answer, and a
            // client retry of the same number must not die as a replay.
            CommitSequence(header.Player, header.Sequence);

            // Audit finding 03 (P0): receipt validates the static identity
            // (catalog row, category, build-time range, producer ownership /
            // liveness / completion / registration, faction fail-closed and the
            // 1A production matrix). The dynamic conditions — hacker ceiling,
            // credits and the free queue slot — are decided at execution
            // (ExecuteProduce) against the state left by earlier commands in T.
            var identity = ValidateProduceIdentity(header, factory, blueprint, out var definition);
            if (identity != MatchCommandRejection.None)
            {
                return identity;
            }

            var command = RentCommand();
            command.Header = header;
            command.ProduceFactory = factory;
            command.ProduceBlueprint = blueprint;
            Schedule(command, header.RequestedTick);
            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Static identity gate shared by Produce receipt and execution (audit
        /// finding 03, preserving audit finding 01's default-deny matrix). The
        /// producer must be the player's own living, completed, registered
        /// production building and the product must pass the same matrix the
        /// production menu shows. Execution re-runs it so a producer destroyed
        /// between receipt and T is refused (no debit, no spawn).
        /// </summary>
        private MatchCommandRejection ValidateProduceIdentity(
            CommandHeader header,
            EntityId factory,
            BlueprintId blueprint,
            out BlueprintDefinition definition)
        {
            if (!_blueprintCatalog.TryGet(blueprint, out definition))
            {
                return MatchCommandRejection.UnknownBlueprint;
            }

            // M2 remediation (P1-11): buildings are raised through the Build
            // gate, not queued in a factory — a Building-category blueprint in
            // a Produce order is a malformed payload.
            if (definition.Category == BlueprintCategory.Building)
            {
                return MatchCommandRejection.InvalidPayload;
            }

            if (definition.BuildTimeTicks > ushort.MaxValue)
            {
                return MatchCommandRejection.InvalidPayload;
            }

            // Audit 8dabda4 finding 01 (P0): fail-closed producer chain.
            if (!_units.TryGetValue(factory, out var producer))
            {
                return MatchCommandRejection.UnknownEntity;
            }

            if (producer.Combat.Owner.Value != header.Player.Value)
            {
                return MatchCommandRejection.NotEntityOwner;
            }

            if (!producer.Combat.IsAlive)
            {
                return MatchCommandRejection.EntityNotAlive;
            }

            if (_construction.TryGet(factory.Value, out _))
            {
                return MatchCommandRejection.BuildingNotCompleted;
            }

            if (!_production.TryGetBuildingState(factory.Value, out _))
            {
                return MatchCommandRejection.UnknownEntity;
            }

            if (!_blueprintCatalog.TryGet(
                    new BlueprintId(producer.BlueprintId), out var producerDefinition))
            {
                return MatchCommandRejection.InvalidPayload;
            }

            var playerFaction = FactionId.None;
            if (_playerFactions != null)
            {
                // Fail-closed on coverage AND on a slot that declares no valid
                // faction, exactly like the build gate (the Codex-review defect:
                // a [None, None] map let player 1 queue from a USA barracks).
                // The faction-less host keeps the legacy unconstrained behaviour.
                if (header.Player.Value >= _playerFactions.Length ||
                    !FactionId.IsValid(_playerFactions[header.Player.Value]))
                {
                    return MatchCommandRejection.FactionMismatch;
                }

                playerFaction = _playerFactions[header.Player.Value];
            }

            if (!ProductionRules.CanProduceBlueprint(
                    producerDefinition, definition, playerFaction))
            {
                // A faction disagreement is a FactionMismatch; a wrong building
                // role, product category or stationary product is a malformed
                // payload. The matrix already refused — classify the reason.
                var factionConflict =
                    producerDefinition.Faction == FactionId.None ||
                    definition.Faction == FactionId.None ||
                    producerDefinition.Faction != definition.Faction ||
                    (playerFaction != FactionId.None &&
                     (producerDefinition.Faction != playerFaction ||
                      definition.Faction != playerFaction));
                return factionConflict
                    ? MatchCommandRejection.FactionMismatch
                    : MatchCommandRejection.InvalidPayload;
            }

            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Executes a deferred Produce at its scheduled tick (audit finding
        /// 03). Re-runs the static identity gate, then decides the hacker
        /// ceiling, credits and the free queue slot against the state left by
        /// all earlier commands in this tick. Atomic: the debit is refunded on
        /// a refused enqueue, so a dynamic refusal nets zero against the wallet.
        /// </summary>
        private MatchCommandRejection ExecuteProduce(ScheduledCommand command)
        {
            var header = command.Header;
            var factory = command.ProduceFactory;
            var blueprint = command.ProduceBlueprint;

            var identity = ValidateProduceIdentity(header, factory, blueprint, out var definition);
            if (identity != MatchCommandRejection.None)
            {
                return identity;
            }

            // Step 5.5.3 / M2 remediation (P1-11): the China hacker ceiling
            // counts living hackers plus hackers queued in every factory of the
            // player — decided at T so earlier Produce orders in this tick count.
            if (definition.LegacyKind == UnitKinds.Hacker &&
                CountPlayerUnitsOfKind(header.Player, UnitKinds.Hacker) +
                CountQueuedUnitsOfKind(header.Player, UnitKinds.Hacker) >=
                SimulationConstants.MaxHackersPerPlayer)
            {
                return MatchCommandRejection.HackerCapacityReached;
            }

            // M2 remediation (P1-04): the production cost is debited up front;
            // a refused enqueue refunds it immediately.
            if (!_economy.TrySpendCredits(header.Player, definition.Cost))
            {
                return MatchCommandRejection.InsufficientFunds;
            }

            var produced = TryEnqueueProduce(
                header.Player,
                factory.Value,
                blueprint.Value,
                (ushort)definition.BuildTimeTicks,
                definition.Cost,
                out var rejection);

            if (!produced)
            {
                _economy.AddCredits(header.Player, definition.Cost);
                return MapProductionRejection(rejection);
            }

            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Wire-level rally gate (Step 5.5.2, CommandWireCodec v2
        /// <c>GameCommandType.SetRally</c>). The registry's bounds check and
        /// 500 mm snapping stay authoritative
        /// (<see cref="SetRallyRejection.OutOfBounds"/>).
        /// </summary>
        public MatchCommandRejection TryOrderSetRally(
            CommandHeader header,
            EntityId factory,
            WorldPointMm rallyPoint)
        {
            var headerRejection = ValidateCommonHeader(header, GameCommandType.SetRally);
            if (headerRejection != MatchCommandRejection.None)
            {
                return headerRejection;
            }

            // The sequence commits on every outcome after a valid header (the
            // base policy): a refused rally is a legitimate answer.
            CommitSequence(header.Player, header.Sequence);

            // Audit finding 03 (P0): receipt validates the static target
            // (ownership / liveness / registration) and the rally bounds; the
            // rally point is actually set at execution (ExecuteSetRally), so a
            // factory destroyed between receipt and T refuses without mutating.
            if (!ValidateSetRallyStatic(
                    header.Player, factory.Value, rallyPoint, out var rejection))
            {
                return MapSetRallyRejection(rejection);
            }

            var command = RentCommand();
            command.Header = header;
            command.RallyFactory = factory;
            command.RallyPoint = rallyPoint;
            Schedule(command, header.RequestedTick);
            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Pure static rally validation for receipt (audit finding 03): the
        /// same fail-closed chain as <see cref="TrySetRallyPoint"/> (unknown /
        /// dead / non-factory → BuildingNotFound, foreign → InvalidOwner, bounds
        /// → OutOfBounds) without the mutation. Execution re-runs the full
        /// <see cref="TrySetRallyPoint"/> against the live world.
        /// </summary>
        private bool ValidateSetRallyStatic(
            PlayerId player,
            ulong buildingEntityId,
            WorldPointMm rallyPoint,
            out SetRallyRejection rejection)
        {
            if (!player.IsValid)
            {
                rejection = SetRallyRejection.InvalidOwner;
                return false;
            }

            if (!_units.TryGetValue(new EntityId(buildingEntityId), out var building) ||
                !building.Combat.IsAlive ||
                !_production.TryGetBuildingState(buildingEntityId, out _))
            {
                rejection = SetRallyRejection.BuildingNotFound;
                return false;
            }

            if (building.Combat.Owner.Value != player.Value)
            {
                rejection = SetRallyRejection.InvalidOwner;
                return false;
            }

            if (!SnapGrid.ValidateInBounds(rallyPoint))
            {
                rejection = SetRallyRejection.OutOfBounds;
                return false;
            }

            rejection = SetRallyRejection.None;
            return true;
        }

        /// <summary>
        /// Executes a deferred SetRally at its scheduled tick (audit finding
        /// 03): re-runs the authoritative rally gate against the live world.
        /// </summary>
        private MatchCommandRejection ExecuteSetRally(ScheduledCommand command)
        {
            return TrySetRallyPoint(
                    command.Header.Player,
                    command.RallyFactory.Value,
                    command.RallyPoint,
                    out var rejection)
                ? MatchCommandRejection.None
                : MapSetRallyRejection(rejection);
        }

        /// <summary>
        /// Wire-level cancel gate (N-05, ТЗ 6.0-B,
        /// <c>GameCommandType.Cancel</c>): routes the wire order to the
        /// matching cancel path. SlotIndex &gt;= 0 cancels that production
        /// queue slot of the factory through
        /// <see cref="TryCancelProduce"/> (typed rejection mapped for the
        /// ack); SlotIndex &lt; 0 cancels the construction frame through
        /// <see cref="TryCancelBuilding"/> — that helper answers with a bare
        /// bool, so this gate differentiates unknown / foreign /
        /// non-frame targets itself before calling it. Both paths carry the
        /// full (100%) refund semantics fixed by P1-04.
        ///
        /// The sequence commits on every outcome, accepted or refused
        /// (the TryScheduleProduction policy): a refused cancel is a
        /// legitimate answer ("already completed", "empty slot"), and a
        /// client retry of the same sequence number must reach the server
        /// as fresh business instead of dying as a DuplicateSequence.
        /// </summary>
        public MatchCommandRejection TryOrderCancel(
            CommandHeader header,
            EntityId target,
            int slotIndex)
        {
            var headerRejection = ValidateCommonHeader(header, GameCommandType.Cancel);
            if (headerRejection != MatchCommandRejection.None)
            {
                return headerRejection;
            }

            CommitSequence(header.Player, header.Sequence);

            // Audit finding 03 (P0): receipt validates the static target only.
            // SlotIndex >= 0 checks the producer chain (ownership / liveness /
            // completion / registration); SlotIndex < 0 checks the target is a
            // live owned construction frame. The cancellable slot's existence
            // and the frame's continued presence are decided at execution
            // (ExecuteCancel) against the state left by earlier commands in T —
            // a Cancel may free a slot for a later Produce, and a repeated
            // cancel of an already-emptied slot refuses without a second refund.
            if (slotIndex >= 0)
            {
                if (!ValidateCancelProduceTarget(
                        header.Player, target.Value, out var productionRejection))
                {
                    return MapProductionRejection(productionRejection);
                }
            }
            else
            {
                // Construction-frame cancel: fail-closed differentiation —
                // unknown and foreign targets answer distinctly to the
                // commanding player only (no oracle). Completion is determined
                // by the construction registry, not by full health.
                if (!_units.TryGetValue(target, out var frame))
                {
                    return MatchCommandRejection.UnknownEntity;
                }

                if (frame.Combat.Owner.Value != header.Player.Value)
                {
                    return MatchCommandRejection.NotEntityOwner;
                }

                // Codex 1B review (P1): a destroyed frame is not cancellable —
                // refuse on the corpse's zero health (the corpse stays in the
                // roster; since subpackage 2A the death tick already cancelled
                // the site). No refund for a destroyed building.
                if (!frame.Combat.IsAlive)
                {
                    return MatchCommandRejection.EntityNotAlive;
                }

                if (!_construction.TryGet(target.Value, out _))
                {
                    return MatchCommandRejection.InvalidPayload;
                }
            }

            var command = RentCommand();
            command.Header = header;
            command.CancelTarget = target;
            command.CancelSlotIndex = slotIndex;
            Schedule(command, header.RequestedTick);
            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Pure static producer-chain validation for a production cancel at
        /// receipt (audit finding 03): the same fail-closed chain as
        /// <see cref="TryCancelProduce"/> minus the slot cancel/refund. The
        /// slot's existence is dynamic and decided at execution.
        /// </summary>
        private bool ValidateCancelProduceTarget(
            PlayerId player,
            ulong buildingEntityId,
            out ProductionRejection rejection)
        {
            if (!player.IsValid)
            {
                rejection = ProductionRejection.InvalidOwner;
                return false;
            }

            if (!_units.TryGetValue(new EntityId(buildingEntityId), out var building))
            {
                rejection = ProductionRejection.BuildingNotFound;
                return false;
            }

            if (building.Combat.Owner.Value != player.Value)
            {
                rejection = ProductionRejection.InvalidOwner;
                return false;
            }

            if (!building.Combat.IsAlive)
            {
                rejection = ProductionRejection.BuildingDead;
                return false;
            }

            if (_construction.TryGet(buildingEntityId, out _))
            {
                rejection = ProductionRejection.BuildingNotCompleted;
                return false;
            }

            if (!_production.TryGetBuildingState(buildingEntityId, out _))
            {
                rejection = ProductionRejection.BuildingNotFound;
                return false;
            }

            rejection = ProductionRejection.None;
            return true;
        }

        /// <summary>
        /// Executes a deferred Cancel at its scheduled tick (audit finding 03).
        /// SlotIndex &gt;= 0 cancels the production slot against the queue state
        /// at T (a repeated cancel of an emptied slot refuses with no refund);
        /// SlotIndex &lt; 0 re-checks the frame is still a live owned construction
        /// site before cancelling it. Both keep the full (100%) refund semantics.
        /// </summary>
        private MatchCommandRejection ExecuteCancel(ScheduledCommand command)
        {
            var header = command.Header;
            var target = command.CancelTarget;
            var slotIndex = command.CancelSlotIndex;

            if (slotIndex >= 0)
            {
                var produced = TryCancelProduce(
                    header.Player,
                    target.Value,
                    slotIndex,
                    out _,
                    out var productionRejection);
                return produced
                    ? MatchCommandRejection.None
                    : MapProductionRejection(productionRejection);
            }

            if (!_units.TryGetValue(target, out var frame))
            {
                return MatchCommandRejection.UnknownEntity;
            }

            if (frame.Combat.Owner.Value != header.Player.Value)
            {
                return MatchCommandRejection.NotEntityOwner;
            }

            // Codex 1B review (P1): a cancel booked while the frame was alive can
            // execute after combat destroyed it (ResolveCombat runs last; since
            // subpackage 2A the death tick already cancelled the site). Refuse
            // the dead frame — no refund.
            if (!frame.Combat.IsAlive)
            {
                return MatchCommandRejection.EntityNotAlive;
            }

            if (!_construction.TryGet(target.Value, out _))
            {
                return MatchCommandRejection.InvalidPayload;
            }

            return TryCancelBuilding(header.Player, target.Value, out _)
                ? MatchCommandRejection.None
                : MatchCommandRejection.InvalidPayload;
        }

        /// <summary>
        /// Wire-level AssignBuilder gate (audit finding 09, subpackage 2B-1).
        /// Follows the Cancel policy: after a valid common header the sequence is
        /// committed exactly once (including content refusals), the request is
        /// validated statically at receipt and scheduled for its execute tick;
        /// every dynamic condition — occupancy, current bindings, compatibility,
        /// free slots — is decided at execution. Receipt mutates nothing except
        /// the sequence watermark and the schedule.
        /// </summary>
        public MatchCommandRejection TryOrderAssignBuilder(
            CommandHeader header,
            EntityId builder,
            EntityId site)
        {
            var headerRejection = ValidateCommonHeader(header, GameCommandType.AssignBuilder);
            if (headerRejection != MatchCommandRejection.None)
            {
                return headerRejection;
            }

            CommitSequence(header.Player, header.Sequence);

            var validation = ValidateAssignBuilderRequest(header, builder, site);
            if (validation != MatchCommandRejection.None)
            {
                return validation;
            }

            var command = RentCommand();
            command.Header = header;
            command.AssignBuilder = builder;
            command.AssignSite = site;
            Schedule(command, header.RequestedTick);
            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Static availability gate shared by AssignBuilder receipt and execution
        /// (audit finding 09). Missing and foreign ids answer identically
        /// (UnknownEntity), ownership runs before health (a foreign corpse is not
        /// an oracle), an own corpse is EntityNotAlive, an own living non-builder
        /// is BuilderRequired, and the target must be the player's own living
        /// DozerWorker site in the construction registry. A declared faction map
        /// with a missing or invalid slot fails closed with FactionMismatch; null
        /// keeps the legacy unconstrained behaviour. Dynamic conditions are never
        /// checked here.
        /// </summary>
        private MatchCommandRejection ValidateAssignBuilderRequest(
            CommandHeader header,
            EntityId builderEntity,
            EntityId siteEntity)
        {
            if (!_units.TryGetValue(builderEntity, out var builder) ||
                builder.Combat.Owner != header.Player)
            {
                return MatchCommandRejection.UnknownEntity;
            }

            if (!builder.Combat.IsAlive)
            {
                return MatchCommandRejection.EntityNotAlive;
            }

            if (!FactionRosterCompletenessValidator.IsBuilderBlueprint(
                    builder.BlueprintId))
            {
                return MatchCommandRejection.BuilderRequired;
            }

            if (!_units.TryGetValue(siteEntity, out var site) ||
                site.Combat.Owner != header.Player)
            {
                return MatchCommandRejection.UnknownEntity;
            }

            if (!site.Combat.IsAlive)
            {
                return MatchCommandRejection.EntityNotAlive;
            }

            if (!_construction.TryGet(siteEntity.Value, out var siteState) ||
                siteState.Method != ConstructionMethod.DozerWorker)
            {
                return MatchCommandRejection.ConstructionRejected;
            }

            if (_playerFactions != null &&
                (header.Player.Value >= _playerFactions.Length ||
                 !FactionId.IsValid(_playerFactions[header.Player.Value])))
            {
                return MatchCommandRejection.FactionMismatch;
            }

            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Executes a deferred AssignBuilder at its scheduled tick (audit finding
        /// 09). Re-runs the static availability gate, then resolves occupancy and
        /// bindings against the live world: the builder kind is derived on the
        /// server exactly as in <see cref="ExecuteBuild"/>, the registry's atomic
        /// operation checks the target before changing anything (same-site repeat
        /// succeeds even with a full table; A→B reuses the slot; a refusal keeps
        /// A, activity, movement and attack target), and only an accepted
        /// assignment re-drives the builder toward the site.
        /// </summary>
        private MatchCommandRejection ExecuteAssignBuilder(ScheduledCommand command)
        {
            var header = command.Header;
            var builderEntity = command.AssignBuilder;
            var siteEntity = command.AssignSite;

            var validation = ValidateAssignBuilderRequest(header, builderEntity, siteEntity);
            if (validation != MatchCommandRejection.None)
            {
                return validation;
            }

            _units.TryGetValue(builderEntity, out var builder);
            _construction.TryGet(siteEntity.Value, out var site);

            var kind = IsGlaPlayer(header.Player) ? BuilderKind.Worker : BuilderKind.Dozer;
            var assignment = _construction.ReassignBuilder(
                builderEntity.Value, kind, siteEntity.Value);
            if (assignment != BuilderAssignmentRejection.None)
            {
                return MatchCommandRejection.ConstructionRejected;
            }

            DriveBuilderToSite(builder, site);
            return MatchCommandRejection.None;
        }

        /// <summary>Maps the production registry's typed rejection for the ack path.</summary>
        private static MatchCommandRejection MapProductionRejection(ProductionRejection rejection)
        {
            switch (rejection)
            {
                case ProductionRejection.None:
                    return MatchCommandRejection.None;
                case ProductionRejection.BuildingNotFound:
                    return MatchCommandRejection.UnknownEntity;
                case ProductionRejection.InvalidOwner:
                    return MatchCommandRejection.NotEntityOwner;
                case ProductionRejection.BuildingNotCompleted:
                    return MatchCommandRejection.BuildingNotCompleted;
                case ProductionRejection.BuildingDead:
                    return MatchCommandRejection.EntityNotAlive;
                case ProductionRejection.QueueFull:
                    return MatchCommandRejection.ProductionQueueFull;
                case ProductionRejection.InvalidBlueprint:
                default:
                    return MatchCommandRejection.InvalidPayload;
            }
        }

        /// <summary>Maps the rally registry's typed rejection for the ack path.</summary>
        private static MatchCommandRejection MapSetRallyRejection(SetRallyRejection rejection)
        {
            switch (rejection)
            {
                case SetRallyRejection.None:
                    return MatchCommandRejection.None;
                case SetRallyRejection.BuildingNotFound:
                    return MatchCommandRejection.UnknownEntity;
                case SetRallyRejection.InvalidOwner:
                    return MatchCommandRejection.NotEntityOwner;
                case SetRallyRejection.OutOfBounds:
                default:
                    return MatchCommandRejection.InvalidPayload;
            }
        }

        /// <summary>
        /// Server entry point for starting a construction (Step 5.2.4). The
        /// caller supplies the building's entity id (same convention as
        /// <see cref="SpawnUnitWithEntity"/>; the future Build command layer will
        /// allocate ids from the same source). Atomically registers the pending
        /// power entry, validates geometry through the construction registry and
        /// spawns the frame as a regular roster unit with its final archetype
        /// (RND §2.3: a frame owns its archetype from tick 0). Every failure
        /// path leaves no partial state: the ledger entry is rolled back when
        /// geometry rejects, and the unit spawn happens last — after all
        /// pre-checks it cannot fail.
        /// </summary>
        public bool TryStartBuilding(
            PlayerId player,
            ulong buildingEntityId,
            WorldPointMm center,
            BuildingFootprint footprint,
            ConstructionMethod method,
            int baseWorkPerTick,
            int paidCost,
            int powerDelta,
            out ConstructionStartRejection rejection)
        {
            return TryStartBuilding(
                player, buildingEntityId, center, footprint, method, baseWorkPerTick, paidCost,
                powerDelta, false, null, out rejection);
        }

        /// <summary>
        /// Full Step 5.3.2 overload: <paramref name="isProduction"/> marks the
        /// building as a future factory — on completion it auto-registers in the
        /// production registry with <paramref name="exitPoint"/> (null keeps the
        /// default 3 m south offset).
        /// </summary>
        public bool TryStartBuilding(
            PlayerId player,
            ulong buildingEntityId,
            WorldPointMm center,
            BuildingFootprint footprint,
            ConstructionMethod method,
            int baseWorkPerTick,
            int paidCost,
            int powerDelta,
            bool isProduction,
            WorldPointMm? exitPoint,
            out ConstructionStartRejection rejection)
        {
            return TryStartBuilding(
                player, buildingEntityId, center, footprint, method, baseWorkPerTick, paidCost,
                powerDelta, isProduction, exitPoint, UnitKinds.BaseStructure, 0, out rejection);
        }

        /// <summary>
        /// Full Step 5.4.2 overload: <paramref name="buildingKind"/> is the
        /// frame's final archetype from tick 0, enabling the economic
        /// auto-registration on completion — SupplyCenter, DropZone and
        /// BlackMarket frames classify themselves through the roster record.
        /// Every existing caller defaults to BaseStructure. Builds outside the
        /// blueprint catalog: the completed building keeps the legacy
        /// FrameStats line.
        /// </summary>
        public bool TryStartBuilding(
            PlayerId player,
            ulong buildingEntityId,
            WorldPointMm center,
            BuildingFootprint footprint,
            ConstructionMethod method,
            int baseWorkPerTick,
            int paidCost,
            int powerDelta,
            bool isProduction,
            WorldPointMm? exitPoint,
            byte buildingKind,
            out ConstructionStartRejection rejection)
        {
            return TryStartBuilding(
                player, buildingEntityId, center, footprint, method, baseWorkPerTick, paidCost,
                powerDelta, isProduction, exitPoint, buildingKind, 0, out rejection);
        }

        /// <summary>
        /// Full Step 5.5.3 overload: <paramref name="buildingKind"/> is the
        /// frame's final archetype from tick 0, enabling the economic
        /// auto-registration on completion — SupplyCenter, DropZone and
        /// BlackMarket frames classify themselves through the roster record —
        /// and <paramref name="blueprintId"/> ties the frame to its catalog row
        /// so completion re-arms it with the row's real stats. A zero
        /// blueprint id keeps the legacy FrameStats line (callers that build
        /// outside the catalog).
        /// </summary>
        public bool TryStartBuilding(
            PlayerId player,
            ulong buildingEntityId,
            WorldPointMm center,
            BuildingFootprint footprint,
            ConstructionMethod method,
            int baseWorkPerTick,
            int paidCost,
            int powerDelta,
            bool isProduction,
            WorldPointMm? exitPoint,
            byte buildingKind,
            ushort blueprintId,
            out ConstructionStartRejection rejection)
        {
            return TryStartBuildingCore(
                player, buildingEntityId, center, footprint, method, baseWorkPerTick,
                exactBuildTimeTicks: 0, paidCost, powerDelta, isProduction, exitPoint,
                buildingKind, blueprintId, snapCenter: true, out rejection);
        }

        /// <summary>
        /// Shared frame-creation transaction (audit finding 07, subpackage 1C).
        /// The public <see cref="TryStartBuilding"/> overloads pass
        /// <paramref name="exactBuildTimeTicks"/> = 0 and keep the legacy
        /// explicit-rate semantics for ANY blueprint id; the wire Build path
        /// (<see cref="ExecuteBuild"/>) passes the catalog's raw BuildTimeTicks
        /// and <paramref name="baseWorkPerTick"/> = 0, selecting the registry's
        /// exact duration mode. Mode selection never keys off the blueprint id.
        /// Every failure path leaves no partial state: the ledger entry is rolled
        /// back when geometry rejects, and the unit spawn happens last.
        /// <paramref name="snapCenter"/> is the explicit coordinate contract
        /// (audit finding 08, subpackage 2A), independent of the duration mode:
        /// true snaps arbitrary world coordinates (legacy callers); false keeps
        /// the caller-resolved exact grid-cell centre verbatim through the
        /// registry, the placement record and the spawned unit position (the
        /// wire Build path).
        /// </summary>
        private bool TryStartBuildingCore(
            PlayerId player,
            ulong buildingEntityId,
            WorldPointMm center,
            BuildingFootprint footprint,
            ConstructionMethod method,
            int baseWorkPerTick,
            uint exactBuildTimeTicks,
            int paidCost,
            int powerDelta,
            bool isProduction,
            WorldPointMm? exitPoint,
            byte buildingKind,
            ushort blueprintId,
            bool snapCenter,
            out ConstructionStartRejection rejection)
        {
            if (!player.IsValid)
            {
                rejection = ConstructionStartRejection.InvalidOwner;
                return false;
            }

            if (!IsEntityIdEncodable(buildingEntityId) ||
                _units.ContainsKey(new EntityId(buildingEntityId)) ||
                !IsExplicitEntityIdAvailable(buildingEntityId))
            {
                rejection = ConstructionStartRejection.InvalidEntityId;
                return false;
            }

            if (!HasRosterCapacityForOne())
            {
                rejection = ConstructionStartRejection.RosterFull;
                return false;
            }

            var powerRejection = _powerLedger.RegisterBuilding(player, buildingEntityId, powerDelta, isComplete: false);
            if (powerRejection != PowerLedgerRejection.None)
            {
                rejection = powerRejection == PowerLedgerRejection.TableFull
                    ? ConstructionStartRejection.PowerLedgerFull
                    : ConstructionStartRejection.InvalidEntityId;
                return false;
            }

            var started = exactBuildTimeTicks > 0
                ? _construction.TryStartExactConstruction(
                    buildingEntityId, player, center, footprint, method, exactBuildTimeTicks, paidCost,
                    out rejection, snapCenter)
                : _construction.TryStartConstruction(
                    buildingEntityId, player, center, footprint, method, baseWorkPerTick, paidCost,
                    out rejection, snapCenter);
            if (!started)
            {
                // Rollback: no orphaned power entry may survive a rejected start.
                _powerLedger.UnregisterBuilding(player, buildingEntityId);
                return false;
            }

            if (_units.Count >= SimulationConstants.MaxUnitsPerMatch &&
                !TryEvictOldestProcessedCorpse())
            {
                _construction.TryCancel(buildingEntityId, out _);
                _powerLedger.UnregisterBuilding(player, buildingEntityId);
                rejection = ConstructionStartRejection.RosterFull;
                return false;
            }

            // Claim the explicit id only after every other gate succeeded:
            // auto ids equal to the counter simply advance it, ids below the
            // counter must still be inside an unissued gap and are consumed
            // there.
            CommitExplicitEntityId(buildingEntityId);

            SpawnUnitCore(
                new EntityId(buildingEntityId),
                player,
                FrameStats,
                snapCenter ? SnapGrid.SnapPosition(center) : center,
                0,
                false,
                buildingKind,
                blueprintId);

            if (isProduction)
            {
                _pendingFactoryExitPoints[buildingEntityId] = exitPoint;
            }

            rejection = ConstructionStartRejection.None;
            return true;
        }

        /// <summary>
        /// Server entry point for cancelling a construction (Step 5.2.4): full
        /// (100%) refund of the paid cost, un-placement of the frame, builders
        /// to Idle, power entry dropped and the frame unit dies through the
        /// regular death flow — health reaches 0 and replication removes it via
        /// the existing corpse model. Returns false for unknown entities,
        /// foreign owners and completed buildings.
        /// </summary>
        public bool TryCancelBuilding(PlayerId player, ulong buildingEntityId, out int refundCost)
        {
            refundCost = 0;
            if (!_units.TryGetValue(new EntityId(buildingEntityId), out var frame) ||
                frame.Combat.Owner.Value != player.Value)
            {
                return false;
            }

            // Codex 1B review (P1): defense in depth — a destroyed frame never
            // refunds. The unified death-cleanup sweep (audit finding 04,
            // subpackage 2A) removes dead sites through the registry directly,
            // without this refund path.
            if (!frame.Combat.IsAlive)
            {
                return false;
            }

            // Capture the bindings before TryCancel releases them: a builder
            // still driving to the cancelled site must stop, otherwise it
            // would arrive at an empty pad and keep its stale move target.
            // Every captured builder's move target can only be the
            // construction approach — manual Move/Attack/Stop release the
            // binding first (ExecuteMove/ExecuteAttack/ExecuteStop) — so an
            // unconditional stop is exactly the "target belonged to the
            // site" check, with no stale-tag guessing.
            int cancellingBuilders = _construction.CopyBuildersForSite(
                buildingEntityId, _builderIdsScratch);

            if (!_construction.TryCancel(buildingEntityId, out refundCost))
            {
                return false;
            }

            StopEnRouteBuilders(buildingEntityId, cancellingBuilders);

            _powerLedger.UnregisterBuilding(player, buildingEntityId);
            _pendingFactoryExitPoints.Remove(buildingEntityId);
            frame.Combat.ApplyDamage(frame.Combat.CurrentHealth);

            // M2 remediation (P1-04): the full (100%) refund reaches the
            // wallet here — before this fix a cancelled construction site
            // reported the refund number but never deposited it.
            _economy.AddCredits(player, refundCost);
            return true;
        }

        /// <summary>
        /// Server entry point for assigning a builder to a construction site
        /// (Step 5.2.4): validates builder ownership and liveness plus site
        /// ownership (fail-closed anti-oracle, same convention as
        /// <see cref="ValidateControllable"/>: a missing entity and a foreign
        /// entity are indistinguishable), then delegates to the FSM.
        /// </summary>
        public BuilderAssignmentRejection TryAssignBuilder(
            PlayerId player,
            ulong builderEntityId,
            BuilderKind kind,
            ulong siteEntityId)
        {
            if (!_units.TryGetValue(new EntityId(builderEntityId), out var builder) ||
                builder.Combat.Owner.Value != player.Value)
            {
                return BuilderAssignmentRejection.OwnerMismatch;
            }

            if (!builder.Combat.IsAlive)
            {
                return BuilderAssignmentRejection.BuilderNotAlive;
            }

            if (!_construction.TryGet(siteEntityId, out var site) || site.Owner.Value != player.Value)
            {
                return BuilderAssignmentRejection.SiteUnknown;
            }

            var assignment = _construction.AssignBuilder(builderEntityId, kind, siteEntityId);
            if (assignment == BuilderAssignmentRejection.None)
            {
                DriveBuilderToSite(builder, site);
            }

            return assignment;
        }

        /// <summary>
        /// Hands the freshly assigned builder its approach order (fix for the
        /// stranded-dozer live failure): a builder outside the work radius
        /// drives to the footprint edge on its own side; a builder already
        /// inside stands still and builds. Never throws — the tick must not
        /// be poisoned by an order, and zero-GC: pure integer arithmetic.
        /// </summary>
        private static void DriveBuilderToSite(UnitRecord builder, ConstructionSiteState site)
        {
            // An immobile record must never receive a move target: MoveUnits
            // would ask PlanarMovement for a zero stride (see ExecuteMove).
            if (builder.SpeedMmPerTick <= 0)
            {
                builder.HasMoveTarget = false;
                return;
            }

            // Already at the pad — no zero-step move, the FSM starts
            // contributing on the next tick.
            if (CombatMath.IsWithinRange(
                    builder.Position, site.Center, ConstructionRegistry.DefaultBuildWorkRadiusMm))
            {
                builder.HasMoveTarget = false;
                builder.Combat.ClearTarget();
                builder.HasManualAttackTarget = false;
                builder.AutoAcquireEnemies = false;
                return;
            }

            WorldPointMm approach = ComputeBuilderApproachPoint(site, builder.Position);
            // Defensive: approach == current position would arm a zero-length
            // drive; the radius gate above already filters this case for any
            // realistic footprint, but the check keeps the invariant local.
            if (approach == builder.Position)
            {
                builder.HasMoveTarget = false;
                return;
            }

            builder.HasMoveTarget = true;
            builder.MoveTarget = approach;
            builder.Combat.ClearTarget();
            builder.HasManualAttackTarget = false;
            builder.AutoAcquireEnemies = false;
        }

        /// <summary>
        /// Approach point on the builder's side of the frame, just outside
        /// the footprint, guaranteed strictly inside the work radius. The
        /// ray from the snapped centre through the builder is clipped to
        /// (half-diagonal + margin): the margin keeps the dozer out of the
        /// frame, the clamp keeps the whole point inside 15 000 mm even for
        /// a footprint whose diagonal alone would exceed it. Integer math
        /// only — no float, no allocation.
        /// </summary>
        private static WorldPointMm ComputeBuilderApproachPoint(
            ConstructionSiteState site, WorldPointMm builderPosition)
        {
            WorldPointMm center = site.Center;
            long dx = (long)builderPosition.X - center.X;
            long dz = (long)builderPosition.Z - center.Z;
            if (dx == 0 && dz == 0)
            {
                return center;
            }

            long distance = CombatMath.IntegerSqrt((ulong)(dx * dx + dz * dz));
            if (distance <= 0)
            {
                return center;
            }

            long halfWidth = site.Footprint.WidthMm / 2;
            long halfLength = site.Footprint.LengthMm / 2;
            long halfDiagonal = CombatMath.IntegerSqrt(
                (ulong)(halfWidth * halfWidth + halfLength * halfLength));
            const int EdgeMarginMm = 1500;
            long approachDistance = halfDiagonal + EdgeMarginMm;
            // Strictly inside the 15 000 mm radius with 1 000 mm of slack
            // for integer-truncation rounding on the scaled point.
            const int MaxApproachDistanceMm =
                ConstructionRegistry.DefaultBuildWorkRadiusMm - 1000;
            if (approachDistance > MaxApproachDistanceMm)
            {
                approachDistance = MaxApproachDistanceMm;
            }

            long approachX = center.X + dx * approachDistance / distance;
            long approachZ = center.Z + dz * approachDistance / distance;
            return new WorldPointMm((int)approachX, (int)approachZ);
        }

        /// <summary>
        /// Releases the en-route move targets of the builders captured in
        /// <see cref="_builderIdsScratch" before their site left the registry
        /// (cancel or collapsed frame). Builders already arrived hold
        /// <c>HasMoveTarget == false</c>, so the clear is a no-op for them.
        /// </summary>
        private void StopEnRouteBuilders(ulong siteEntityId, int builderCount)
        {
            for (var i = 0; i < builderCount; i++)
            {
                if (_units.TryGetValue(new EntityId(_builderIdsScratch[i]), out var record))
                {
                    record.HasMoveTarget = false;
                }
            }

            _ = siteEntityId;
        }

        /// <summary>
        /// Releases the en-route move targets of one completing site from
        /// the pre-tick snapshot (see <see cref="AdvanceConstruction"/>).
        /// </summary>
        private void StopCompletedSiteBuilders(ulong completedSiteId, int snapshotPairs)
        {
            for (var p = 0; p < snapshotPairs; p++)
            {
                if (_constructionSnapshotSites[p] == completedSiteId &&
                    _units.TryGetValue(
                        new EntityId(_constructionSnapshotBuilders[p]), out var record))
                {
                    record.HasMoveTarget = false;
                }
            }
        }

        public bool TryGetUnit(EntityId entity, out ServerUnitSnapshot snapshot)
        {
            if (_units.TryGetValue(entity, out var record))
            {
                snapshot = CreateSnapshot(record);
                return true;
            }

            snapshot = default;
            return false;
        }

        /// <summary>
        /// Returns the last accepted command sequence for a player (Phase
        /// 2.4, ADR-008 / OD-8). Additive read-only accessor used for
        /// reconnect receipts: a reconnecting client resumes numbering
        /// strictly above this value and the existing duplicate-sequence
        /// validation keeps replays safe. Returns false when no command from
        /// this player has been accepted yet. Simulation semantics are
        /// unchanged.
        /// </summary>
        public bool TryGetLastAcceptedSequence(PlayerId player, out uint sequence)
        {
            if (_lastSequenceByPlayer.TryGetValue(player, out var lastSequence))
            {
                sequence = lastSequence;
                return true;
            }

            sequence = 0;
            return false;
        }

        /// <summary>
        /// Returns a snapshot of every unit in deterministic entity-id order.
        /// Used by the hosting layer to synchronize client presentation after
        /// each server tick.
        /// </summary>
        [Obsolete("Use CopySnapshots(Span<>) for zero-allocation access")]
        public ServerUnitSnapshot[] GetAllSnapshots()
        {
            var snapshots = new ServerUnitSnapshot[_orderedUnits.Count];
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                snapshots[index] = CreateSnapshot(_orderedUnits[index]);
            }

            return snapshots;
        }

        /// <summary>
        /// Allocation-free variant of <see cref="GetAllSnapshots"/> for the
        /// replication emitter (Phase 2.6, step 2.6.4): copies every unit in
        /// deterministic entity-id order into the caller-owned span. Returns
        /// the number of copied records, or -1 when the span cannot hold the
        /// whole world (nothing is copied then).
        /// </summary>
        public int CopySnapshots(Span<ServerUnitSnapshot> destination)
        {
            if (destination.Length < _orderedUnits.Count)
            {
                return -1;
            }

            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                destination[index] = CreateSnapshot(_orderedUnits[index]);
            }

            return _orderedUnits.Count;
        }

        private static ServerUnitSnapshot CreateSnapshot(UnitRecord record) =>
            new ServerUnitSnapshot(
                record.Combat.Entity,
                record.Combat.Owner,
                record.Position,
                record.Combat.CurrentHealth,
                record.HasMoveTarget,
                record.MoveTarget,
                record.Combat.AttackTarget,
                record.AutoAcquireEnemies,
                record.UnitKind,
                record.BlueprintId);

        private MatchCommandRejection ValidateCommonHeader(
            CommandHeader header,
            GameCommandType expectedType)
        {
            if (Outcome.IsTerminal)
            {
                return MatchCommandRejection.MatchOver;
            }

            if (header.Validate(CurrentTick, AcceptedPastTicks, AcceptedFutureTicks) !=
                CommandValidationResult.Accepted)
            {
                return MatchCommandRejection.HeaderRejected;
            }

            if (header.Type != expectedType)
            {
                return MatchCommandRejection.UnsupportedCommandType;
            }

            if (_lastSequenceByPlayer.TryGetValue(header.Player, out var lastSequence) &&
                header.Sequence <= lastSequence)
            {
                return MatchCommandRejection.DuplicateSequence;
            }

            return MatchCommandRejection.None;
        }

        /// <summary>
        /// Counts the player's living roster units of one legacy kind (Step
        /// 5.5.3): the per-player ceiling check for secondary-income buildings
        /// and the China hacker roster. Frames carry their final kind from
        /// tick 0, so in-progress buildings count against the cap. Command-path
        /// only — a linear walk is fine where a wire command lands.
        /// </summary>
        private int CountPlayerUnitsOfKind(PlayerId player, byte kind)
        {
            var count = 0;
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                if (unit.Combat.Owner == player &&
                    unit.UnitKind == kind &&
                    unit.Combat.IsAlive)
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// M2 remediation (P1-09): counts every secondary-income building the
        /// player owns — completed or in progress, across all five classes —
        /// in one pass. The four-building ceiling applies to the class total,
        /// not to one kind at a time. Command-path only, like
        /// <see cref="CountPlayerUnitsOfKind"/>.
        /// </summary>
        private int CountSecondaryIncomeBuildings(PlayerId player)
        {
            var count = 0;
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                if (unit.Combat.Owner == player &&
                    unit.Combat.IsAlive &&
                    FactionRosterCompletenessValidator.IsSecondaryIncomeKind(
                        unit.UnitKind))
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// M2 remediation (P1-11): counts units of one legacy kind waiting in
        /// the production queues of the player's factories. Queue rows carry
        /// blueprint ids, not kinds — every queued row resolves through the
        /// catalog. Command-path only, like <see cref="CountPlayerUnitsOfKind"/>.
        /// </summary>
        private int CountQueuedUnitsOfKind(PlayerId player, byte kind)
        {
            var count = 0;
            for (var index = 0; index < _production.Count; index++)
            {
                var building = _production.GetAt(index);
                if (building.Owner != player)
                {
                    continue;
                }

                for (var slot = 0; slot < building.QueueCount; slot++)
                {
                    if (_production.TryGetQueueItem(
                            building.BuildingEntityId,
                            slot,
                            out var item) &&
                        _blueprintCatalog.TryGet(
                            new BlueprintId(item.BlueprintId),
                            out var definition) &&
                        definition.LegacyKind == kind)
                    {
                        count++;
                    }
                }
            }

            return count;
        }

        private MatchCommandRejection ValidateControllable(EntityId entity, PlayerId player)
        {
            // Fail-closed (M1.1 P1-1): a foreign id and a nonexistent id must
            // be indistinguishable on the wire. Answering NotEntityOwner for
            // an enemy unit would turn a Stop probe into a roster oracle: a
            // client could enumerate every hidden enemy by comparing the two
            // rejections.
            if (!_units.TryGetValue(entity, out var record) ||
                record.Combat.Owner != player)
            {
                return MatchCommandRejection.UnknownEntity;
            }

            if (!record.Combat.IsAlive)
            {
                return MatchCommandRejection.EntityNotAlive;
            }

            return MatchCommandRejection.None;
        }

        private void CommitSequence(PlayerId player, uint sequence) =>
            _lastSequenceByPlayer[player] = sequence;

        private void Schedule(ScheduledCommand command, ulong requestedTick)
        {
            var executeTick = requestedTick <= CurrentTick ? CurrentTick + 1 : requestedTick;

            if (!_scheduledCommands.TryGetValue(executeTick, out var list))
            {
                list = RentTickList();
                _scheduledCommands[executeTick] = list;
            }

            list.Add(command);
        }

        /// <summary>
        /// Rents a cleared command record from the pool (allocating only when
        /// the pool is empty — i.e. before warmup). Audit finding 03: the
        /// accept path must stay allocation-free for the Cancel gate.
        /// </summary>
        private ScheduledCommand RentCommand()
        {
            if (_commandPoolCount > 0)
            {
                _commandPoolCount--;
                var command = _commandPool[_commandPoolCount];
                _commandPool[_commandPoolCount] = null;
                return command;
            }

            return new ScheduledCommand();
        }

        private List<ScheduledCommand> RentTickList()
        {
            if (_tickListPoolCount > 0)
            {
                _tickListPoolCount--;
                var list = _tickListPool[_tickListPoolCount];
                _tickListPool[_tickListPoolCount] = null;
                return list;
            }

            return new List<ScheduledCommand>();
        }

        /// <summary>
        /// Returns a cleared bucket list to the fixed pool, dropping it when the
        /// pool is full (no tick-path allocation; the bucket already executed).
        /// </summary>
        private void ReleaseTickList(List<ScheduledCommand> list)
        {
            list.Clear();
            if (_tickListPoolCount < _tickListPool.Length)
            {
                _tickListPool[_tickListPoolCount++] = list;
            }
        }

        /// <summary>
        /// Clears every payload reference and returns a executed command to the
        /// pool. Clearing the references is what makes reuse safe: a pooled
        /// record never keeps a stale Move/Attack/Stop array or command object
        /// alive, and the next renter overwrites the value fields it uses.
        /// </summary>
        private void ReleaseCommand(ScheduledCommand command)
        {
            command.Header = default;
            command.Move = null;
            command.MoveSlots = null;
            command.Attack = null;
            command.StopEntities = null;
            command.BuildBuilder = default;
            command.BuildBlueprint = default;
            command.BuildCellX = 0;
            command.BuildCellZ = 0;
            command.ProduceFactory = default;
            command.ProduceBlueprint = default;
            command.RallyFactory = default;
            command.RallyPoint = default;
            command.CancelTarget = default;
            command.CancelSlotIndex = 0;
            command.AssignBuilder = default;
            command.AssignSite = default;
            if (_commandPoolCount < _commandPool.Length)
            {
                _commandPool[_commandPoolCount++] = command;
            }
            // else: pool full — drop the record. It becomes garbage (collected
            // off the tick path); no allocation here, and the command already
            // executed, so no accepted command is lost (Codex 1B P1).
        }

        /// <summary>
        /// Releases every pending bucket (terminal outcome): the commands and
        /// their lists return to the pools instead of being dropped, so a
        /// finished match leaves no pooled buffer stranded for the GC.
        /// </summary>
        private void ReleaseAllScheduledCommands()
        {
            foreach (var pair in _scheduledCommands)
            {
                var list = pair.Value;
                for (var index = 0; index < list.Count; index++)
                {
                    ReleaseCommand(list[index]);
                }

                ReleaseTickList(list);
            }

            _scheduledCommands.Clear();
        }

        private void ExecuteScheduledCommands(ulong tick)
        {
            if (!_scheduledCommands.TryGetValue(tick, out var commands))
            {
                return;
            }

            commands.Sort(ScheduledCommandComparison);

            for (var index = 0; index < commands.Count; index++)
            {
                var command = commands[index];
                ExecuteCommand(command);
                ReleaseCommand(command);
            }

            _scheduledCommands.Remove(tick);
            ReleaseTickList(commands);
        }

        private void ExecuteCommand(ScheduledCommand command)
        {
            // Audit finding 03 (P0): all seven command types execute here, at
            // the scheduled tick — never at receipt. Move/Attack/Stop apply
            // per-entity (skipping invalid units) and report None; the four
            // deferred gates report their dynamic execution result.
            MatchCommandRejection rejection;
            switch (command.Header.Type)
            {
                case GameCommandType.Move:
                    ExecuteMove(command);
                    rejection = MatchCommandRejection.None;
                    break;
                case GameCommandType.Attack:
                    ExecuteAttack(command);
                    rejection = MatchCommandRejection.None;
                    break;
                case GameCommandType.Stop:
                    ExecuteStop(command);
                    rejection = MatchCommandRejection.None;
                    break;
                case GameCommandType.Build:
                    rejection = ExecuteBuild(command);
                    break;
                case GameCommandType.Produce:
                    rejection = ExecuteProduce(command);
                    break;
                case GameCommandType.SetRally:
                    rejection = ExecuteSetRally(command);
                    break;
                case GameCommandType.Cancel:
                    rejection = ExecuteCancel(command);
                    break;
                case GameCommandType.AssignBuilder:
                    rejection = ExecuteAssignBuilder(command);
                    break;
                default:
                    rejection = MatchCommandRejection.UnsupportedCommandType;
                    break;
            }

            if (_executionObserver != null)
            {
                var result = new CommandExecutionResult(
                    CurrentTick,
                    command.Header.Player,
                    command.Header.Sequence,
                    command.Header.Type,
                    rejection);
                // Codex 1B review (P2): the diagnostic observer is isolated from
                // the simulation — a faulty observer must not abort TickOnce or
                // skip later commands/phases. The catch is scoped to the observer
                // invocation only, never around game logic. On a fault the
                // observer is detached so it cannot repeatedly throw (bounded
                // cost); the healthy path stays zero-GC and fully observable.
                try
                {
                    _executionObserver.OnCommandExecuted(in result);
                }
                catch (System.Exception)
                {
                    _executionObserver = null;
                }
            }
        }

        private void ExecuteMove(ScheduledCommand command)
        {
            // Apply the slots TryEnqueueMove already computed and bounds-checked, so this
            // tick allocates nothing (Phase 1.0, P1-3). Recomputing here would also be the
            // unguarded OverflowException path the enqueue try/catch exists to close.
            var slots = command.MoveSlots ?? FormationLayout.CreateSlots(command.Move);

            for (var index = 0; index < slots.Length; index++)
            {
                var slot = slots[index];
                if (!_units.TryGetValue(slot.Entity, out var record) ||
                    record.Combat.Owner != command.Header.Player ||
                    !record.Combat.IsAlive)
                {
                    continue;
                }

                // Buildings are stationary by construction: every catalog row is
                // validated to carry SpeedMmPerTick = 0 unless it is a mobile unit
                // (N-02). A move order must therefore never arm a target on one —
                // the movement phase would ask PlanarMovement.StepTowards for a
                // zero-length stride, which it refuses by throwing. That throw happens
                // every tick, and MoveUnits sits BEFORE construction, production and
                // combat, so it did not merely spam the log: it removed those phases
                // from every tick and froze the match (ТЗ 6.1-D live playtest).
                // Skipping the unit keeps a mixed selection playable: the mobile half
                // marches, the building stays where it is.
                if (record.SpeedMmPerTick <= 0)
                {
                    continue;
                }

                // A manual march away from the pad releases the builder: the
                // site freezes (contract of ConstructionRegistry) and the
                // dozer becomes orderable for a fresh build. A move staying
                // inside the work radius is a continued approach, not a
                // recall — the baseline FullCycle pattern (assign, then steer
                // to the pad) keeps working; only leaving the radius recalls.
                ReleaseBuilderForManualMove(record, slot.Destination);

                if (_economy.TryBeginManualControl(record.Combat.Entity.Value))
                {
                    record.HarvesterManualOrder = true;
                    record.HarvesterManualMove = true;
                }

                record.EconomyAutoMoveActive = false;
                record.HasMoveTarget = true;
                record.MoveTarget = slot.Destination;
                record.Combat.ClearTarget();
                record.HasManualAttackTarget = false;
                record.AutoAcquireEnemies = false;
            }
        }

        /// <summary>
        /// Releases an assigned builder for a manual Move whose destination
        /// leaves the construction work radius. Tick-safe, zero-GC.
        /// </summary>
        private void ReleaseBuilderForManualMove(UnitRecord record, WorldPointMm destination)
        {
            ulong builderId = record.Combat.Entity.Value;
            if (!_construction.TryGetBuilderActivity(builderId, out _))
            {
                return;
            }

            if (_construction.TryGetBuilderSite(builderId, out ulong siteId) &&
                _construction.TryGet(siteId, out var site))
            {
                if (!CombatMath.IsWithinRange(
                        destination, site.Center, ConstructionRegistry.DefaultBuildWorkRadiusMm))
                {
                    _construction.UnassignBuilder(builderId);
                }

                return;
            }

            // Orphaned binding (site already gone): release defensively.
            _construction.UnassignBuilder(builderId);
        }

        private void ExecuteAttack(ScheduledCommand command)
        {
            for (var index = 0; index < command.Attack.AttackerCount; index++)
            {
                if (!_units.TryGetValue(command.Attack.GetAttacker(index), out var record) ||
                    record.Combat.Owner != command.Header.Player ||
                    !record.Combat.IsAlive)
                {
                    continue;
                }

                // Audit finding 06 (P1): an unfinished construction frame is
                // inert — it must never receive a manual target or gain
                // auto-acquire. Skip it here at execution so the remaining
                // eligible attackers of a mixed order still act.
                if (_construction.TryGet(record.Combat.Entity.Value, out _))
                {
                    continue;
                }

                // Combat takes the dozer off the pad: release the site so it
                // freezes and the builder can be ordered to a fresh build.
                if (_construction.TryGetBuilderActivity(record.Combat.Entity.Value, out _))
                {
                    _construction.UnassignBuilder(record.Combat.Entity.Value);
                }

                if (_economy.TryBeginManualControl(record.Combat.Entity.Value))
                {
                    record.HarvesterManualOrder = true;
                    record.HarvesterManualMove = false;
                }

                record.EconomyAutoMoveActive = false;
                record.HasMoveTarget = false;
                if (record.Combat.TryAssignTarget(command.Attack.Target))
                {
                    record.HasManualAttackTarget = true;
                }
                record.AutoAcquireEnemies = true;
            }
        }

        private void ExecuteStop(ScheduledCommand command)
        {
            for (var index = 0; index < command.StopEntities.Length; index++)
            {
                if (!_units.TryGetValue(command.StopEntities[index], out var record) ||
                    record.Combat.Owner != command.Header.Player ||
                    !record.Combat.IsAlive)
                {
                    continue;
                }

                // Stop recalls the builder (same as Attack): the site freezes
                // instead of silently resuming under a stopped dozer.
                if (_construction.TryGetBuilderActivity(record.Combat.Entity.Value, out _))
                {
                    _construction.UnassignBuilder(record.Combat.Entity.Value);
                }

                if (_economy.TryBeginManualControl(record.Combat.Entity.Value))
                {
                    record.HarvesterManualOrder = true;
                    record.HarvesterManualMove = false;
                }

                record.EconomyAutoMoveActive = false;
                record.HasMoveTarget = false;
                record.Combat.ClearTarget();
                record.HasManualAttackTarget = false;

                // A stopped harvester must stay put even with an enemy inside
                // the auto-acquire radius: harvesters never auto-acquire.
                if (record.UnitKind == UnitKinds.Harvester)
                {
                    record.AutoAcquireEnemies = false;
                }
            }
        }

        /// <summary>
        /// Moves every alive unit. Captures start-of-tick positions first so
        /// every unit sees the same snapshot of enemy locations. Units with a
        /// valid attack target pursue it (chase when out of range, stop when in
        /// range), overriding any prior move command.
        ///
        /// A pursuit over a target the owner can no longer see does not write
        /// the target's live position into <c>MoveTarget</c> (audit P1-04):
        /// that field is part of the owner's own replicated record, so it
        /// would hand the player fresh coordinates of a hidden unit every
        /// tick. The chase freezes on the last known position instead, which
        /// is exactly the <c>MoveTarget</c> the previous tick already wrote.
        /// </summary>
        private void MoveUnits()
        {
            RecountHordeNeighbors();

            _startPositionsCache.Clear();
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                _startPositionsCache[unit.Combat.Entity] = unit.Position;
            }

            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                if (!unit.Combat.IsAlive)
                {
                    continue;
                }

                if (unit.Combat.HasAttackTarget &&
                    _units.TryGetValue(unit.Combat.AttackTarget, out var targetRecord) &&
                    targetRecord.Combat.IsAlive &&
                    _startPositionsCache.TryGetValue(
                        targetRecord.Combat.Entity,
                        out var targetStart))
                {
                    if (!IsVisibleToOwner(unit.Combat.Owner, targetRecord.Combat.Entity))
                    {
                        // Hidden target: keep the last known point. With no
                        // pending move target there is nothing to chase, so the
                        // unit simply holds position until the target is seen
                        // again.
                        if (!unit.HasMoveTarget)
                        {
                            continue;
                        }
                    }
                    else if (CombatMath.IsWithinRange(
                            unit.Position,
                            targetStart,
                            unit.Combat.Stats.RangeMm))
                    {
                        unit.HasMoveTarget = false;
                    }
                    else
                    {
                        unit.HasMoveTarget = true;
                        unit.MoveTarget = targetStart;
                    }
                }

                if (!unit.HasMoveTarget)
                {
                    continue;
                }

                var stepSpeed = unit.SpeedMmPerTick;
                if (unit.HordeNeighborCount > 0)
                {
                    // Step 5.5.3 Horde Bonus: a qualifying China horde marches
                    // faster; the calculator keeps the step positive.
                    stepSpeed = HordeBonusCalculator.ApplyToSpeed(
                        unit.SpeedMmPerTick, unit.HordeNeighborCount);
                }

                if (stepSpeed <= 0)
                {
                    // Defence in depth for the invariant above: no record may reach
                    // PlanarMovement with a non-positive stride, whatever armed its
                    // target. The stale target is released instead of thrown, because
                    // one immobile unit must never be able to abort the tick.
                    unit.HasMoveTarget = false;
                    continue;
                }

                unit.Position = PlanarMovement.StepTowards(
                    unit.Position,
                    unit.MoveTarget,
                    stepSpeed);

                if (unit.Position == unit.MoveTarget)
                {
                    unit.HasMoveTarget = false;
                    unit.EconomyAutoMoveActive = false;

                    // Audit finding 11 + follow-up: only a completed explicit
                    // Move or post-Rally march resumes autonomous harvesting
                    // inside the economy interaction radius. An Attack pursuit
                    // finishing on its last known point stays under manual
                    // control until a new Move/Stop/Attack arrives.
                    if (unit.HarvesterManualOrder && unit.HarvesterManualMove)
                    {
                        bool resumed = !unit.Combat.HasAttackTarget &&
                            _economy.TryResumeAfterManualMove(unit.Combat.Entity.Value, unit.Position);
                        unit.HarvesterManualMove = false;
                        if (resumed)
                        {
                            unit.HarvesterManualOrder = false;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Step 5.5.3 Horde Bonus recount (RND: the horde state is re-derived
        /// every tick in canonical roster order). For each living China-owned
        /// infantry or vehicle unit the walk counts same-owner, same-kind,
        /// living units within <see cref="SimulationConstants.HordeRadiusMm"/> —
        /// the unit itself included. O(chinaUnits x roster) squared-distance
        /// checks, zero allocations; everything skips out when no declared
        /// player is China.
        /// </summary>
        private void RecountHordeNeighbors()
        {
            if (!_hordeFactionPresent)
            {
                return;
            }

            var hordeSquaredRadius = (ulong)SimulationConstants.HordeRadiusMm * SimulationConstants.HordeRadiusMm;
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                if (!IsHordeCandidate(unit))
                {
                    unit.HordeNeighborCount = 0;
                    continue;
                }

                var count = 0;
                for (var other = 0; other < _orderedUnits.Count; other++)
                {
                    var candidate = _orderedUnits[other];
                    if (candidate.Combat.Owner != unit.Combat.Owner ||
                        candidate.UnitKind != unit.UnitKind ||
                        !candidate.Combat.IsAlive)
                    {
                        continue;
                    }

                    if (CombatMath.SquaredDistance(unit.Position, candidate.Position) <= hordeSquaredRadius)
                    {
                        count++;
                    }
                }

                unit.HordeNeighborCount = count;
            }
        }

        /// <summary>Living China-owned mobile-combat unit of a horde category.</summary>
        private bool IsHordeCandidate(UnitRecord unit)
        {
            return _hordeFactionPresent &&
                   unit.Combat.IsAlive &&
                   (unit.UnitKind == UnitKinds.Infantry || unit.UnitKind == UnitKinds.Tank) &&
                   IsChinaPlayer(unit.Combat.Owner);
        }

        private bool IsChinaPlayer(PlayerId player)
        {
            if (!player.IsValid || _playerFactions == null || player.Value >= _playerFactions.Length)
            {
                return false;
            }

            return _playerFactions[player.Value] == FactionId.China;
        }

        private bool IsGlaPlayer(PlayerId player)
        {
            if (!player.IsValid || _playerFactions == null || player.Value >= _playerFactions.Length)
            {
                return false;
            }

            return _playerFactions[player.Value] == FactionId.GLA;
        }

        /// <summary>
        /// True when <paramref name="owner"/> may know where
        /// <paramref name="entity"/> is. Without an active filter the match is
        /// in passthrough mode and every position is known.
        ///
        /// Visibility masks are recorded when a tick completes, so while tick
        /// N is being simulated the freshest view of the world is the mask of
        /// tick N-1 — the last position the owner was allowed to learn.
        /// </summary>
        private bool IsVisibleToOwner(PlayerId owner, EntityId entity)
        {
            if (_visibilityFilter == null || !_visibilityFilter.IsEnabled)
            {
                return true;
            }

            var lastCompletedTick = CurrentTick > 0 ? CurrentTick - 1 : 0;
            return _visibilityFilter.IsVisible(lastCompletedTick, owner, entity);
        }

        /// <summary>
        /// Clears attack targets that are dead or that the current relation does
        /// not consider hostile. Run before auto-acquire and before movement on
        /// each authoritative tick.
        /// </summary>
        private void ClearInvalidAttackTargets()
        {
            for (var index = 0; index < _orderedUnits.Count; index++)
            {
                var unit = _orderedUnits[index];
                if (!unit.Combat.IsAlive || !unit.Combat.HasAttackTarget)
                {
                    continue;
                }

                if (!_units.TryGetValue(unit.Combat.AttackTarget, out var target) ||
                    !target.Combat.IsAlive ||
                    !_combatRelation.AreEnemies(unit.Combat.Owner, target.Combat.Owner))
                {
                    unit.Combat.ClearTarget();
                    unit.HasManualAttackTarget = false;
                    continue;
                }

                // Audit finding 06 (P1): a blacked-out power-dependent defense
                // drops its target — including a manual Attack issued earlier
                // this tick (commands execute before this gate). The auto-acquire
                // capability stays armed for the moment power returns.
                if (unit.IsPowerGatedDefense &&
                    !_powerLedger.IsConsumerPowered(unit.Combat.Owner, PowerConsumerKind.Defense))
                {
                    unit.Combat.ClearTarget();
                    unit.HasManualAttackTarget = false;
                }
            }
        }

        /// <summary>
        /// For each alive unit with <see cref="UnitRecord.AutoAcquireEnemies"/>
        /// set and no current attack target, finds the closest unit the match's
        /// <see cref="ICombatRelation"/> treats as an enemy within
        /// <see cref="SimulationConstants.AutoAcquireRangeMm"/> and assigns it.
        /// Ties are broken by the order of iteration (stable first-found-wins).
        /// </summary>
        private void AcquireAutomaticTargets()
        {
            var globalSquared =
                (ulong)SimulationConstants.AutoAcquireRangeMm *
                SimulationConstants.AutoAcquireRangeMm;

            for (var unitIndex = 0; unitIndex < _orderedUnits.Count; unitIndex++)
            {
                var unit = _orderedUnits[unitIndex];
                if (!unit.Combat.IsAlive ||
                    unit.Combat.HasAttackTarget ||
                    !unit.AutoAcquireEnemies ||
                    unit.UnitKind == UnitKinds.Harvester)
                {
                    // Audit finding 11: harvesters never auto-acquire — a
                    // spontaneous pursuit must not interrupt auto-harvesting or
                    // move a stopped harvester. Manual Attack still works.
                    continue;
                }

                // Audit finding 06 (P1): a power-dependent defense never
                // auto-acquires while the owner's Defense consumer is unpowered.
                // The flag stays armed so acquisition resumes when power returns.
                if (unit.IsPowerGatedDefense &&
                    !_powerLedger.IsConsumerPowered(unit.Combat.Owner, PowerConsumerKind.Defense))
                {
                    continue;
                }

                // Audit finding 06: a stationary defense searches only within its
                // own weapon range — the 18 000 mm global radius can exceed it
                // (e.g. the 100 mm stinger site 317), and an auto-acquired target
                // it can never reach must not block a reachable enemy. Mobile
                // units keep the global radius and their pursuit behaviour.
                var maxSquared = globalSquared;
                if (unit.IsCompletedDefense && unit.SpeedMmPerTick <= 0)
                {
                    var weaponRange = unit.Combat.Stats.RangeMm;
                    if (weaponRange < SimulationConstants.AutoAcquireRangeMm)
                    {
                        maxSquared = (ulong)weaponRange * (ulong)weaponRange;
                    }
                }

                var bestDistance = ulong.MaxValue;
                EntityId bestTarget = default;

                for (var targetIndex = 0;
                    targetIndex < _orderedUnits.Count;
                    targetIndex++)
                {
                    var candidate = _orderedUnits[targetIndex];
                    if (!candidate.Combat.IsAlive ||
                        !_combatRelation.AreEnemies(unit.Combat.Owner, candidate.Combat.Owner))
                    {
                        continue;
                    }

                    var distance = CombatMath.SquaredDistance(
                        unit.Position,
                        candidate.Position);

                    if (distance > maxSquared || distance >= bestDistance)
                    {
                        continue;
                    }

                    bestDistance = distance;
                    bestTarget = candidate.Combat.Entity;
                }

                if (bestTarget.IsValid)
                {
                    unit.Combat.TryAssignTarget(bestTarget);
                    unit.HasManualAttackTarget = false;
                }
            }
        }

        private void ResolveCombat(ulong tick)
        {
            var count = _orderedUnits.Count;
            if (_combatantInputsCache.Length < count)
            {
                var newCapacity = Math.Max(count, Math.Max(_combatantInputsCache.Length * 2, 64));
                _combatantInputsCache = new CombatantTickInput[newCapacity];
            }

            for (var index = 0; index < count; index++)
            {
                var unit = _orderedUnits[index];

                // Audit finding 06 (P1): re-read the power grid IMMEDIATELY
                // before combat. AdvanceConstruction / AdvanceProduction run
                // after acquisition and can flip the owner into LowPower inside
                // this very tick; a defense that went dark must not resolve its
                // held (manual or auto) target into a shot. The unit stays in the
                // combatant set — it still takes damage and counts for the outcome.
                if (unit.IsPowerGatedDefense &&
                    unit.Combat.HasAttackTarget &&
                    !_powerLedger.IsConsumerPowered(unit.Combat.Owner, PowerConsumerKind.Defense))
                {
                    unit.Combat.ClearTarget();
                    unit.HasManualAttackTarget = false;
                }
                else if (unit.IsCompletedDefense &&
                    unit.SpeedMmPerTick <= 0 &&
                    unit.Combat.HasAttackTarget &&
                    !unit.HasManualAttackTarget &&
                    _units.TryGetValue(unit.Combat.AttackTarget, out var heldTarget) &&
                    !CombatMath.IsWithinRange(unit.Position, heldTarget.Position, unit.Combat.Stats.RangeMm))
                {
                    // An auto-acquired target that moved out of weapon range must
                    // not block acquiring a reachable enemy next tick. A valid
                    // MANUAL target is kept (it may walk back into range).
                    unit.Combat.ClearTarget();
                }

                _combatantInputsCache[index] = new CombatantTickInput(
                    unit.Combat,
                    unit.Position,
                    HordeBonusCalculator.DamagePermille(unit.HordeNeighborCount));
            }

            var result = _combatResolver.Resolve(
                _combatantInputsCache,
                count,
                tick,
                _combatRelation);

            if (result.Outcome.IsTerminal)
            {
                Outcome = result.Outcome;

                // Flushed here rather than left for the next TickOnce: a host that stops
                // driving ticks the moment a match ends never runs that guard, and orders
                // scheduled for a future tick can no longer execute.
                _scheduledCommands.Clear();
            }
        }

        private static int CompareScheduledCommands(
            ScheduledCommand left,
            ScheduledCommand right)
        {
            var playerComparison = left.Header.Player.Value.CompareTo(right.Header.Player.Value);
            return playerComparison != 0
                ? playerComparison
                : left.Header.Sequence.CompareTo(right.Header.Sequence);
        }
    }
}