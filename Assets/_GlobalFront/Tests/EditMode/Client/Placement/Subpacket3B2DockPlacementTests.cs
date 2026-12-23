using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Placement;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using NUnit.Framework;
using UnityEngine;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.Placement
{
    /// <summary>
    /// Audit subpackage 3B-2 — starting supply docks share one footprint and
    /// one strict-overlap rule on server and client: red ghost over a dock,
    /// edge gap allowed on both sides, 250 mm overlap rejected on both sides,
    /// no frame/debit on the server, and the depleted dock still blocks.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket3B2DockPlacementTests
    {
        private static readonly PlayerId LocalPlayer = new PlayerId(1);
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);

        private readonly List<GameObject> _created = new List<GameObject>();

        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitSelectionController _selection;
        private RtsInputManager _input;
        private FixedGroundProjector _projector;
        private RecordingBuildSink _sink;
        private IBlueprintCatalog _catalog;
        private TacticalHudPointerBlocker _blocker;
        private BuildingPlacementController _controller;
        private BuildingPlacementGhostView _ghost;

        [SetUp]
        public void SetUp()
        {
            _pool = new UnitViewPool(Root().transform);
            _world = new ClientReplicationWorld(64);
            _selection = new UnitSelectionController(
                new UnitViewBinder(_pool, _world,
                    new UnitViewTickBuffer(64, 1, UnitCatalog.Default)),
                _world,
                LocalPlayer);
            _input = AddHarnessComponent<RtsInputManager>("Input");
            _input.SetMockMode(true);
            _blocker = new TacticalHudPointerBlocker();
            _projector = new FixedGroundProjector();
            _sink = new RecordingBuildSink();
            _catalog = DefaultBlueprintCatalog.Create();
            _controller = new BuildingPlacementController(
                _world, _catalog, _input, _blocker, _selection, _sink);
            _controller.SetProjector(_projector);
            _controller.ConfigureSupplyDocks(RtsSupplyDockLayout.CreateSpecs());

            var ghost = AddHarnessComponent<BuildingPlacementGhostView>("Placement Ghost");
            Assert.That(ghost.Build(), Is.True);
            _ghost = ghost;
            _controller.AttachView(_ghost);
        }

        [TearDown]
        public void TearDown()
        {
            _pool?.Dispose();
            for (var index = 0; index < _created.Count; index++)
            {
                if (_created[index] != null)
                {
                    Object.DestroyImmediate(_created[index]);
                }
            }

            _created.Clear();
            _pool = null;
            _world = null;
            _selection = null;
            _input = null;
            _projector = null;
            _sink = null;
            _catalog = null;
            _controller = null;
            _ghost = null;
            _blocker = null;
        }

        [Test]
        public void ClientGhost_IsRedOverDock_AndMatchesServerFootprintBoundaries()
        {
            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var definition), Is.True);
            Assert.That(
                _controller.StartPlacement(new EntityId(777), BarracksBlueprint, definition),
                Is.True);
            Assert.That(_controller.SupplyDockCount, Is.EqualTo(2));

            // Directly over the west dock centre (-68 000, 0).
            PlacePointerAtMetres(-67.8f, 0.25f);
            Frame(credits: 10_000);
            Assert.That(_controller.IsPlacementValid, Is.False);
            Assert.That(
                _controller.GeometryRejection,
                Is.EqualTo(PlacementRejection.OverlapsExistingBuilding));
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.InvalidColor),
                "the ghost turns red over a dock");

            // 250 mm Z overlap: cell z=3 centres a 2 000 mm building at
            // z=1 750 → [750..2 750], dock occupies [-1 000..1 000].
            PlacePointerAtMetres(-67.8f, 1.75f);
            Frame(credits: 10_000);
            Assert.That(_controller.IsPlacementValid, Is.False,
                "a 250 mm overlap is refused by the strict AABB rule");

            // 250 mm gap: cell z=4 centres at 2 250 → [1 250..3 250] vs dock max
            // 1 000; touching/clear boundaries are valid on the client.
            PlacePointerAtMetres(-67.8f, 2.25f);
            Frame(credits: 10_000);
            Assert.That(_controller.IsPlacementValid, Is.True,
                "a clear 250 mm gap is allowed");
            Assert.That(_controller.GeometryRejection, Is.EqualTo(PlacementRejection.None));
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.ValidColor));

            // Positive control: free ground is valid too.
            PlacePointerAtMetres(-20f, -20f);
            Frame(credits: 10_000);
            Assert.That(_controller.IsPlacementValid, Is.True);
        }

        [Test]
        public void ServerAndClient_AgreeOnDockOverlapBoundary_AndRejectedBuildLeavesNoTrace()
        {
            var config = DedicatedServerRunner.BuildRtsStartingRoster(
                new[] { LocalPlayer, new PlayerId(2) }, factions: null,
                MatchTopologyMode.Skirmish1v1,
                DedicatedServerRunner.DefaultStartingCredits);
            var server = new MatchServer();
            var entityIds = server.InitializeMatch(config);
            var builder = new EntityId(entityIds[1].Value);
            Assert.That(server.Economy.DockCount, Is.EqualTo(2));
            var creditsBefore = server.Economy.GetCredits(LocalPlayer);
            var unitsBefore = server.UnitCount;

            // Server: 250 mm overlap at cell (-136, 3) is refused.
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(LocalPlayer, 1, server.CurrentTick + 1, GameCommandType.Build),
                    builder, BarracksBlueprint, -136, 3),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt accepts; execution validates geometry");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore));
            Assert.That(server.Economy.GetCredits(LocalPlayer), Is.EqualTo(creditsBefore),
                "no frame and no debit on a dock-overlapping build");

            // Server: 250 mm gap at cell (-136, 4) is allowed.
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(LocalPlayer, 2, server.CurrentTick + 1, GameCommandType.Build),
                    builder, BarracksBlueprint, -136, 4),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "the same gap cell is accepted by the server as by the client");

            // Client parity: same cells map to valid true/false as asserted above.
            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var definition), Is.True);
            Assert.That(
                _controller.StartPlacement(new EntityId(777), BarracksBlueprint, definition),
                Is.True);
            PlacePointerAtMetres(-67.8f, 1.75f);
            Frame(credits: 10_000);
            var clientOverlapRejected = !_controller.IsPlacementValid;
            PlacePointerAtMetres(-67.8f, 2.25f);
            Frame(credits: 10_000);
            var clientGapAccepted = _controller.IsPlacementValid;
            Assert.That(clientOverlapRejected, Is.True);
            Assert.That(clientGapAccepted, Is.True);
        }

        [Test]
        public void DepletedDock_StaysBlockingItsFootprint()
        {
            var a = RtsSupplyDockLayout.GetDock(0);
            var b = RtsSupplyDockLayout.GetDock(1);
            var docks = new[]
            {
                new SupplyDockSpec(a.Index, a.EntityId, a.Position,
                    a.FootprintWidthCells, a.FootprintHeightCells, 1),
                new SupplyDockSpec(b.Index, b.EntityId, b.Position,
                    b.FootprintWidthCells, b.FootprintHeightCells, 1),
            };
            var server = new MatchServer();
            server.InitializeMatch(new MatchConfig(
                new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new[]
                {
                    new UnitSpawnSpec(LocalPlayer, new WorldPointMm(150_000, 0), 350, false),
                    new UnitSpawnSpec(new PlayerId(2), new WorldPointMm(-150_000, 0), 350, false),
                },
                1_000,
                docks));

            // Drain the last dollar with a Player 2 truck next to the west dock.
            Assert.That(
                server.TryStartBuilding(
                    new PlayerId(2), 940, new WorldPointMm(-50_000, 0),
                    new BuildingFootprint(500, 500), ConstructionMethod.Modular,
                    1000, 0, 0, false, null, UnitKinds.SupplyCenter, out _),
                Is.True);
            var truck = server.SpawnUnit(
                new PlayerId(2), new GlobalFront.Core.Combat.CombatStats(500, 1, 0, 1),
                new WorldPointMm(-68_000, 0), 500, false, UnitKinds.Harvester);
            Assert.That(
                server.Economy.TryRegisterHarvester(
                    truck.Value, new PlayerId(2), new WorldPointMm(-68_000, 0), 500, 1, out _),
                Is.True);
            server.ExecuteTicks(120);
            Assert.That(server.TryGetSupplyDockDepleted(0, out var depleted), Is.True);
            Assert.That(depleted, Is.True);

            // Footprint still blocks the build after depletion.
            var builder = server.SpawnUnit(
                LocalPlayer, new GlobalFront.Core.Combat.CombatStats(500, 1, 0, 1),
                new WorldPointMm(-55_000, 0), 500, false, UnitKinds.Tank, 174);
            var creditsBefore = server.Economy.GetCredits(LocalPlayer);
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(LocalPlayer, 1, server.CurrentTick + 1, GameCommandType.Build),
                    builder, BarracksBlueprint, -136, 3),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(0),
                "a depleted dock still occupies its footprint");
            Assert.That(server.Economy.GetCredits(LocalPlayer), Is.EqualTo(creditsBefore));
        }

        private void PlacePointerAtMetres(float xMetres, float zMetres) =>
            _input.SetMockMousePosition(_projector.ScreenForWorld(new Vector3(xMetres, 0f, zMetres)));

        private void Frame(int credits) => _controller.ManualUpdate(1UL, credits);

        private GameObject Root()
        {
            var root = new GameObject("Subpacket3B2DockPlacementTests_Root");
            _created.Add(root);
            return root;
        }

        private T AddHarnessComponent<T>(string name) where T : Component
        {
            var go = new GameObject(name);
            go.transform.SetParent(Root().transform, false);
            _created.Add(go);
            return go.AddComponent<T>();
        }

        private sealed class RecordingBuildSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();

            public void Submit(in IssuedCommand command) => Commands.Add(command);
        }

        private sealed class FixedGroundProjector : IUnitPointerProjector
        {
            public Vector2 ScreenSizePixels => new Vector2(800f, 800f);

            public bool TryGetGroundPoint(Vector2 screenPixels, out Vector3 groundWorld)
            {
                groundWorld = new Vector3(
                    screenPixels.x - 400f, UnitPickMath.GroundHeightMetres, screenPixels.y - 400f);
                return true;
            }

            public Vector3 ProjectToScreen(Vector3 world) =>
                new Vector3(world.x + 400f, 0f, world.z + 400f);

            public Vector2 ScreenForWorld(Vector3 world) =>
                new Vector2(world.x + 400f, world.z + 400f);
        }
    }
}
