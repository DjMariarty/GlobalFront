using System;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using UnityEngine;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Client.Placement
{
    /// <summary>
    /// The building placement mode (ТЗ 6.1-B): one builder, one blueprint, one grid
    /// cell at a time. The controller owns the whole loop — pointer to ground, ground
    /// to grid cell, cell to legality — and on a confirming click hands the Build to
    /// the command path. A plain class on purpose: it owns no Unity objects (the
    /// ghost is <see cref="BuildingPlacementGhostView"/>'s job) and the runner steps
    /// it manually like every other presentation state, so an EditMode test drives
    /// the same frame loop a match does.
    ///
    /// <b>What validity mirrors.</b> The server is the authority; this client check
    /// exists so the ghost turns red before the player wastes a click. It repeats
    /// exactly the geometry <c>MatchServer.TryOrderBuild</c> enforces — footprint
    /// inside the map extent, AABB overlap with every replicated structure (edges may
    /// touch; construction frames occupy their cells from tick 0) — plus the one thing
    /// the client knows on its own: the synced credit balance against the blueprint's
    /// cost. What it deliberately does not repeat: builder-idle state, roster capacity,
    /// secondary-income ceilings. A green ghost is a strong hint, not a promise; the
    /// CommandAck remains the verdict.
    ///
    /// <b>Zero-GC.</b> A steady placing frame allocates nothing: the world scan reads
    /// into a preallocated buffer, the footprint maths are structs, and the ghost
    /// writes only what changed.
    /// </summary>
    public sealed class BuildingPlacementController
    {
        private readonly ClientReplicationWorld _world;
        private readonly IBlueprintCatalog _catalog;
        private readonly RtsInputManager _input;
        private readonly TacticalHudPointerBlocker _blocker;
        private readonly UnitSelectionController _sequences;
        private readonly ClientUnitState[] _scanBuffer;
        private SupplyDockSpec[] _supplyDocks = Array.Empty<SupplyDockSpec>();

        private IUnitCommandSink _sink;
        private IUnitPointerProjector _projector;
        private BuildingPlacementGhostView _view;

        private bool _isPlacing;
        private BlueprintId _activeBlueprint;
        private EntityId _activeBuilder;
        private BlueprintDefinition _activeDefinition;
        private int _cellX;
        private int _cellZ;
        private bool _hasPointerCell;
        private bool _isValid;
        private PlacementRejection _geometryRejection;

        /// <summary>
        /// Creates the controller over the replicated world, the blueprint catalog,
        /// the input, the HUD pointer blocker, the selection controller whose
        /// per-player command sequence every Build must share, and the sink the
        /// confirmed order is handed to.
        /// </summary>
        public BuildingPlacementController(
            ClientReplicationWorld world,
            IBlueprintCatalog catalog,
            RtsInputManager input,
            TacticalHudPointerBlocker blocker,
            UnitSelectionController sequences,
            IUnitCommandSink sink)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _input = input ?? throw new ArgumentNullException(nameof(input));
            _blocker = blocker;
            _sequences = sequences ?? throw new ArgumentNullException(nameof(sequences));
            _sink = sink;
            _scanBuffer = new ClientUnitState[world.Capacity];
        }

        /// <summary>True while a blueprint waits for its cell.</summary>
        public bool IsPlacing => _isPlacing;

        /// <summary>The blueprint currently being placed.</summary>
        public BlueprintId ActiveBlueprint => _activeBlueprint;

        /// <summary>The builder the order will be issued to.</summary>
        public EntityId ActiveBuilder => _activeBuilder;

        /// <summary>Grid cell the pointer last snapped to. Meaningful only while placing.</summary>
        public int CurrentGridCellX => _cellX;

        /// <summary>Grid cell the pointer last snapped to. Meaningful only while placing.</summary>
        public int CurrentGridCellZ => _cellZ;

        /// <summary>
        /// True when the current cell would pass the server's geometry and the synced
        /// credits cover the cost — the ghost's green. Fail-closed: until a ground
        /// point and a state exist, this is false.
        /// </summary>
        public bool IsPlacementValid => _isValid;

        /// <summary>The geometry rejection behind <see cref="IsPlacementValid"/>, for HUD surfacing.</summary>
        public PlacementRejection GeometryRejection => _geometryRejection;

        /// <summary>True when the pointer rests on a HUD panel this frame — the confirming click is ignored there.</summary>
        public bool PointerOverHud => _pointerOnHud;

        private bool _pointerOnHud;

        /// <summary>Supplies the ground projector; the runner re-pushes the selection
        /// driver's projector every frame, so a test that swaps it is picked up live.</summary>
        public void SetProjector(IUnitPointerProjector projector) => _projector = projector;

        /// <summary>Supplies the sink the confirmed Build is handed to.</summary>
        public void SetSink(IUnitCommandSink sink) => _sink = sink;

        /// <summary>Attaches the ghost this controller keeps informed.</summary>
        public void AttachView(BuildingPlacementGhostView view) => _view = view;

        /// <summary>
        /// Audit subpackage 3B-2: fixed neutral supply docks occupy their
        /// shared footprint in the client placement check exactly like the
        /// server registry. Pass null/empty outside the 1v1 RTS layout.
        /// </summary>
        public void ConfigureSupplyDocks(SupplyDockSpec[] docks)
        {
            if (docks == null || docks.Length == 0)
            {
                _supplyDocks = Array.Empty<SupplyDockSpec>();
                return;
            }

            _supplyDocks = new SupplyDockSpec[docks.Length];
            Array.Copy(docks, _supplyDocks, docks.Length);
        }

        /// <summary>Number of fixed supply docks currently blocking placement.</summary>
        public int SupplyDockCount => _supplyDocks.Length;

        /// <summary>
        /// Enters placement mode for one builder and blueprint. Fails closed — an
        /// invalid builder, an unresolved blueprint or a blueprint without a footprint
        /// (the wire gate's own discriminator) leaves the mode untouched.
        /// </summary>
        public bool StartPlacement(EntityId builder, BlueprintId blueprint, BlueprintDefinition definition)
        {
            if (!builder.IsValid || !blueprint.IsValid ||
                !definition.IsResolved ||
                definition.FootprintWidthCells <= 0 || definition.FootprintHeightCells <= 0)
            {
                return false;
            }

            _activeBuilder = builder;
            _activeBlueprint = blueprint;
            _activeDefinition = definition;
            _cellX = 0;
            _cellZ = 0;
            _hasPointerCell = false;
            _isValid = false;
            _geometryRejection = PlacementRejection.None;
            _isPlacing = true;
            return true;
        }

        /// <summary>Leaves placement mode and takes the ghost with it.</summary>
        public void CancelPlacement()
        {
            if (!_isPlacing)
            {
                return;
            }

            _isPlacing = false;
            _hasPointerCell = false;
            _isValid = false;
            _view?.Hide();
        }

        /// <summary>
        /// One presentation frame of the placement mode, from whoever owns the frame
        /// loop. Outside the mode it is a no-op — the driver owns the pointer then.
        /// </summary>
        public void ManualUpdate(ulong requestedTick, int credits)
        {
            if (!_isPlacing)
            {
                return;
            }

            // The placement belongs to the builder that started it (ТЗ 6.1-D live
            // playtest): the moment the player selects a different unit, the mode
            // ends, so a stray left click cannot confirm a building the player
            // stopped looking at. The ghost follows the mouse, which makes it easy
            // to forget it is armed. An empty selection keeps the mode — a headless
            // fixture (and the slice itself: while placing, a battlefield left click
            // confirms or is ignored, never deselects) has no gesture that empties
            // the selection.
            if (_sequences.SelectedCount > 0 &&
                (!TryGetSingleSelectedBuilder(_sequences, _world, out var currentBuilder, out _) ||
                 currentBuilder != _activeBuilder))
            {
                CancelPlacement();
                return;
            }

            // Re-read the panels before asking whether the pointer is on one — the
            // same contract the selection driver keeps. Refresh is idempotent and the
            // table holds a handful of rects, so a second read per frame is noise.
            var mouse = _input.MousePosition;
            _blocker?.Refresh();
            _pointerOnHud = _blocker != null && _blocker.IsPointerOverHud(mouse);

            if (_projector != null && _projector.TryGetGroundPoint(mouse, out var ground))
            {
                // Metres to millimetres, then floor onto the 500 mm lattice — the
                // exact cell mapping MatchServer.TryOrderBuild applies to the wire
                // value this mode will send.
                var xMm = (int)(ground.x * 1000f);
                var zMm = (int)(ground.z * 1000f);
                _cellX = SnapGrid.WorldMmToGridCell(xMm);
                _cellZ = SnapGrid.WorldMmToGridCell(zMm);
                _hasPointerCell = true;
            }

            _isValid = _hasPointerCell &&
                EvaluateGeometry(_cellX, _cellZ, out _geometryRejection) &&
                credits >= _activeDefinition.Cost;

            var widthCells = _activeDefinition.FootprintWidthCells;
            var heightCells = _activeDefinition.FootprintHeightCells;
            if (_hasPointerCell)
            {
                _view?.Present(true, _cellX, _cellZ, widthCells, heightCells, _isValid);
            }
            else
            {
                _view?.Hide();
            }

            // Cancel edges first: Escape and the right button end the mode wherever
            // the pointer is, HUD or battlefield.
            if (_input.IsCancelPlacementRequested || _input.IsRightMouseButtonUp)
            {
                CancelPlacement();
                return;
            }

            // The confirming click. Over the HUD it belongs to the panel under the
            // cursor; on an invalid cell it is simply ignored — a red ghost stays red
            // until the player moves, finds money or cancels.
            if (_input.IsLeftMouseButtonUp && !_pointerOnHud && _isValid)
            {
                _sequences.TryIssueBuild(
                    _activeBuilder, _activeBlueprint, _cellX, _cellZ, requestedTick, _sink);
                CancelPlacement();
            }
        }

        /// <summary>
        /// True when exactly one living, local, builder-blueprint unit is selected —
        /// the state the build menu exists for. The blueprint is the builder's
        /// discriminator (LegacyKind cannot tell a Dozer from a tank), and the
        /// blueprint doubles as the faction key through <see cref="BlueprintId.DeduceFaction"/>.
        /// </summary>
        public static bool TryGetSingleSelectedBuilder(
            UnitSelectionController selection,
            ClientReplicationWorld world,
            out EntityId builder,
            out BlueprintId blueprint)
        {
            builder = default;
            blueprint = default;
            if (selection == null || world == null || selection.SelectedCount != 1)
            {
                return false;
            }

            var slot = selection.GetSelectedSlot(0);
            if (!world.TryGetSlotState(slot, out var state))
            {
                return false;
            }

            if (state.Owner != selection.LocalPlayerId ||
                state.Health <= 0 ||
                !state.Blueprint.IsValid ||
                !FactionRosterCompletenessValidator.IsBuilderBlueprint(state.Blueprint.Value))
            {
                return false;
            }

            builder = state.Entity;
            blueprint = state.Blueprint;
            return true;
        }

        /// <summary>
        /// The geometry half of validity: footprint AABB inside the map extent, then
        /// AABB overlap against every replicated structure. Structures are found the
        /// way the server registers them (audit finding 08, subpackage 2A): ANY
        /// living record whose resolved blueprint carries a positive footprint —
        /// frames and every economy kind (SupplyCenter, DropZone, BlackMarket,
        /// OilRig, LogisticsHub, InternetCenter), not only
        /// <see cref="UnitKinds.BaseStructure"/> — so in-progress frames block
        /// their cells exactly as <c>ConstructionRegistry</c> does. Records with
        /// Health &lt;= 0 (the normal death replication) and free table slots
        /// (<see cref="ClientUnitState.IsLive"/> is entity validity, not health)
        /// never block; zero footprints and unknown blueprints are skipped.
        /// Edge-touching is legal, the same strict-overlap predicate the
        /// placement registry keeps. The cell centre comes from the shared
        /// <see cref="SnapGrid.GridCellToCenterMm"/> helper — one mapping for
        /// the server gate, this controller and the ghost.
        /// </summary>
        private bool EvaluateGeometry(int cellX, int cellZ, out PlacementRejection rejection)
        {
            rejection = PlacementRejection.None;

            var stepMm = SnapGrid.DefaultSnapStepMm;

            // The same range gate the server applies before any multiplication
            // (M2 remediation P1-10): a hostile cell refuses before the helper.
            const int maxGridCellCoordinate =
                (SimulationConstants.MaxWorldCoordinateMm - SnapGrid.DefaultSnapStepMm / 2) /
                SnapGrid.DefaultSnapStepMm;
            if (cellX > maxGridCellCoordinate || cellX < -maxGridCellCoordinate ||
                cellZ > maxGridCellCoordinate || cellZ < -maxGridCellCoordinate)
            {
                rejection = PlacementRejection.OutOfBounds;
                return false;
            }

            var center = SnapGrid.GridCellToCenterPointMm(cellX, cellZ, stepMm);
            var footprint = new BuildingFootprint(
                _activeDefinition.FootprintWidthCells * stepMm,
                _activeDefinition.FootprintHeightCells * stepMm);
            BuildingPlacementRegistry.CalculateAABB(
                center, footprint, out var minX, out var maxX, out var minZ, out var maxZ);

            var halfExtentMm = BuildingPlacementRegistry.DefaultHalfExtentMm;
            if (minX < -halfExtentMm || maxX > halfExtentMm ||
                minZ < -halfExtentMm || maxZ > halfExtentMm)
            {
                rejection = PlacementRejection.OutOfBounds;
                return false;
            }

            // Audit subpackage 3B-2: fixed starting docks block their shared
            // footprint with the same strict-overlap AABB rule the server
            // registers (edges may touch; one-cell overlap refuses).
            for (var index = 0; index < _supplyDocks.Length; index++)
            {
                var dock = _supplyDocks[index];
                var dockFootprint = new BuildingFootprint(
                    dock.FootprintWidthCells * stepMm,
                    dock.FootprintHeightCells * stepMm);
                BuildingPlacementRegistry.CalculateAABB(
                    dock.Position, dockFootprint,
                    out var dockMinX, out var dockMaxX, out var dockMinZ, out var dockMaxZ);
                if (minX < dockMaxX && maxX > dockMinX && minZ < dockMaxZ && maxZ > dockMinZ)
                {
                    rejection = PlacementRejection.OverlapsExistingBuilding;
                    return false;
                }
            }

            var liveCount = _world.CopyLiveStates(_scanBuffer);
            for (var index = 0; index < liveCount; index++)
            {
                ref readonly var unit = ref _scanBuffer[index];
                if (!unit.IsLive || unit.Health <= 0)
                {
                    continue;
                }

                if (!_catalog.TryGet(unit.Blueprint, out var definition) ||
                    definition.FootprintWidthCells <= 0 || definition.FootprintHeightCells <= 0)
                {
                    continue;
                }

                var otherFootprint = new BuildingFootprint(
                    definition.FootprintWidthCells * stepMm,
                    definition.FootprintHeightCells * stepMm);
                BuildingPlacementRegistry.CalculateAABB(
                    unit.Position, otherFootprint,
                    out var otherMinX, out var otherMaxX, out var otherMinZ, out var otherMaxZ);

                if (minX < otherMaxX && maxX > otherMinX && minZ < otherMaxZ && maxZ > otherMinZ)
                {
                    rejection = PlacementRejection.OverlapsExistingBuilding;
                    return false;
                }
            }

            return true;
        }
    }
}
