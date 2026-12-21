using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Placement;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using UnityEngine;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit finding 08 (P1), subpackage 2A: one cell, one center, one geometry.
    /// The wire Build path resolves cell (x, z) to the EXACT center
    /// (x*500+250, z*500+250) mm and keeps it without a second snap through
    /// Placement.OriginCenter, ConstructionSiteState.Center, the unit position
    /// and replication; the client ghost and EvaluateGeometry agree with the
    /// server for every replicated building kind (frames and all economy
    /// kinds, not only BaseStructure), ignore HP&lt;=0 records, and let
    /// edge-touching pass. Legacy TryStartBuilding/TryStartConstruction keep
    /// snapping arbitrary world coordinates. InitializeMatch registers the
    /// starting SupplyCenter's footprint at its given world position.
    ///
    /// Categories: DEFECT tests fail on the unmodified base 84a3177 (the base
    /// re-snaps 250→500 and hides Supply/economy kinds from the client);
    /// PROTECTIVE tests pass on both (1B deferred execution, overlap refusal,
    /// legacy snap, map-edge range gate, ghost values). Expectations for the
    /// edge cells are computed independently of the helper under test.
    /// </summary>
    [TestFixture]
    public sealed class ExactCellCenterRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();
        private const int StepMm = 500;

        private static BlueprintDefinition Def(ushort blueprintId)
        {
            Assert.That(Catalog.TryGet(new BlueprintId(blueprintId), out var definition), Is.True);
            return definition;
        }

        private static CommandHeader Header(PlayerId p, uint seq, ulong tick, GameCommandType type) =>
            new CommandHeader(p, seq, tick, type);

        private static MatchServer CreateUsaServer(int credits = 10_000)
        {
            var factions = new byte[11];
            factions[1] = FactionId.USA;
            var server = new MatchServer(null, null, factions);
            server.SpawnUnit(PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.SpawnUnit(PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, credits);
            server.Economy.SetCredits(PlayerTwo, credits);
            return server;
        }

        private static EntityId SpawnDozer(MatchServer server, ulong idValue, WorldPointMm position)
        {
            var entity = new EntityId(idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity, PlayerOne, new CombatStats(100, 1, 0, 1), position, 500,
                    false, UnitKinds.Tank, blueprintId: 174),
                Is.EqualTo(entity));
            return entity;
        }

        /// <summary>Independent expectation: cell center per axis, long math.</summary>
        private static int ExpectedCenterMm(int cell) => (int)((long)cell * StepMm + StepMm / 2);

        private static EntityId StartWireBuild(
            MatchServer server, EntityId dozer, ushort blueprintId, int cellX, int cellZ, uint seq)
        {
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, seq, server.CurrentTick + 1, GameCommandType.Build),
                    dozer, new BlueprintId(blueprintId), cellX, cellZ),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.GreaterThan(0));
            return new EntityId(
                server.Construction.GetAt(server.Construction.Count - 1).BuildingEntityId);
        }

        // ------------------------------------------------------------------
        // DEFECT — the exact center on every server surface
        // ------------------------------------------------------------------

        [Test]
        public void WireBuild_Cell00_CenterExactAcrossAllSurfaces()
        {
            var server = CreateUsaServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var frame = StartWireBuild(server, dozer, 113, 0, 0, seq: 1);

            var expected = new WorldPointMm(250, 250);
            Assert.That(server.Construction.TryGet(frame.Value, out var site), Is.True);
            Assert.That(site.Center, Is.EqualTo(expected),
                "the construction registry keeps the exact cell center");
            Assert.That(server.Placement.Count, Is.EqualTo(1));
            Assert.That(server.Placement.GetAt(0).OriginCenter, Is.EqualTo(expected),
                "the placement record shares the exact center");
            Assert.That(server.TryGetUnit(frame, out var unit), Is.True);
            Assert.That(unit.Position, Is.EqualTo(expected),
                "the frame unit stands at the exact center");

            // The replication source carries the same position.
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            int copied = server.CopySnapshots(snapshots);
            bool found = false;
            for (int i = 0; i < copied; i++)
            {
                if (snapshots[i].Entity == frame)
                {
                    Assert.That(snapshots[i].Position, Is.EqualTo(expected),
                        "the replicated state carries the exact center");
                    found = true;
                }
            }
            Assert.That(found, Is.True);

            // Completion must not shift the building.
            server.ExecuteTicks((int)Def(113).BuildTimeTicks - 1);
            Assert.That(server.Construction.TryGet(frame.Value, out _), Is.False, "the frame completed");
            Assert.That(server.TryGetUnit(frame, out var done), Is.True);
            Assert.That(done.Position, Is.EqualTo(expected), "no offset after completion");
            Assert.That(server.Placement.GetAt(0).OriginCenter, Is.EqualTo(expected));
        }

        [Test]
        public void WireBuild_TwoCellsSameTick_00And40_BothExecuteExactCenters()
        {
            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(2_250, 250));
            ulong tick = server.CurrentTick + 1;
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 1, tick, GameCommandType.Build),
                    dozerA, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 2, tick, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 4, 0),
                Is.EqualTo(MatchCommandRejection.None));

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks(1);
            server.SetExecutionObserver(null);

            Assert.That(observer.TryFind(1, out var a), Is.True);
            Assert.That(a.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(observer.TryFind(2, out var b), Is.True);
            Assert.That(b.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "the 4-cell-apart frames only touch edges — both execute");
            Assert.That(server.Construction.Count, Is.EqualTo(2));
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(250, 250)));
            Assert.That(server.Construction.GetAt(1).Center, Is.EqualTo(new WorldPointMm(2_250, 250)));
        }

        [Test]
        public void WireBuild_NegativeCell_Minus1Minus1_CenterMinus250()
        {
            var server = CreateUsaServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(-250, -250));
            var frame = StartWireBuild(server, dozer, 113, -1, -1, seq: 1);
            Assert.That(server.Construction.TryGet(frame.Value, out var site), Is.True);
            Assert.That(site.Center, Is.EqualTo(new WorldPointMm(-250, -250)));
            Assert.That(server.TryGetUnit(frame, out var unit), Is.True);
            Assert.That(unit.Position, Is.EqualTo(new WorldPointMm(-250, -250)));
        }

        [Test]
        public void WireBuild_NegativeCell_Minus5Minus1_CenterMinus2250()
        {
            var server = CreateUsaServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(-2_250, -250));
            var frame = StartWireBuild(server, dozer, 113, -5, -1, seq: 1);
            Assert.That(server.Construction.TryGet(frame.Value, out var site), Is.True);
            Assert.That(site.Center, Is.EqualTo(new WorldPointMm(-2_250, -250)));
            Assert.That(server.Placement.GetAt(0).OriginCenter, Is.EqualTo(new WorldPointMm(-2_250, -250)));
        }

        [Test]
        public void WireBuild_TouchingAcrossZero_BothExecute()
        {
            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(-1_750, 250));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(250, 250));
            ulong tick = server.CurrentTick + 1;
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 1, tick, GameCommandType.Build),
                    dozerA, new BlueprintId(113), -4, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 2, tick, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            Assert.That(server.Construction.Count, Is.EqualTo(2),
                "AABBs [-2750..-750] and [-750..1250] touch at -750 — legal");
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(-1_750, 250)));
            Assert.That(server.Construction.GetAt(1).Center, Is.EqualTo(new WorldPointMm(250, 250)));
        }

        [Test]
        public void WireBuild_ZAxis_ExactCenters()
        {
            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(250, 2_250));
            ulong tick = server.CurrentTick + 1;
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 1, tick, GameCommandType.Build),
                    dozerA, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 2, tick, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 0, 4),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            Assert.That(server.Construction.Count, Is.EqualTo(2));
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(250, 250)));
            Assert.That(server.Construction.GetAt(1).Center, Is.EqualTo(new WorldPointMm(250, 2_250)));
        }

        [Test]
        public void CancelEarlierInQueue_ThenBuildSameCell_SameTick()
        {
            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(250, -5_000));
            var frameA = StartWireBuild(server, dozerA, 113, 0, 0, seq: 1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));

            // At T: Cancel (earlier sequence) frees the cell, then Build takes it.
            ulong tick = server.CurrentTick + 1;
            Assert.That(
                server.TryOrderCancel(Header(PlayerOne, 2, tick, GameCommandType.Cancel), frameA, -1),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 3, tick, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            Assert.That(server.Construction.Count, Is.EqualTo(1));
            ulong frameB = server.Construction.GetAt(0).BuildingEntityId;
            Assert.That(frameB, Is.Not.EqualTo(frameA.Value));
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(250, 250)));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500),
                "cancel refunds 500, the replacement debits 500");
            Assert.That(server.TryGetUnit(frameA, out var corpse) && corpse.CurrentHealth == 0, Is.True);
        }

        [Test]
        public void BuilderApproach_AndCompletion_AtExactCenter()
        {
            var server = CreateUsaServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(20_250, 250));
            var frame = StartWireBuild(server, dozer, 113, 0, 0, seq: 1);
            Assert.That(server.TryGetUnit(dozer, out var enRoute) && enRoute.HasMoveTarget, Is.True);

            int ticks = 0;
            while (server.Construction.Count > 0 && ticks < 600)
            {
                server.TickOnce();
                ticks++;
            }
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the far dozer drives in and completes");
            Assert.That(server.TryGetUnit(frame, out var done), Is.True);
            Assert.That(done.Position, Is.EqualTo(new WorldPointMm(250, 250)),
                "the completed building sits at the exact cell center");
            Assert.That(server.TryGetUnit(dozer, out var builder), Is.True);
            Assert.That(builder.HasMoveTarget, Is.False);
            Assert.That(
                CombatMath.IsWithinRange(builder.Position, new WorldPointMm(250, 250),
                    ConstructionRegistry.DefaultBuildWorkRadiusMm),
                Is.True, "the builder stands inside the work radius of the exact center");
        }

        // ------------------------------------------------------------------
        // DEFECT — InitializeMatch registers the starting SupplyCenter
        // ------------------------------------------------------------------

        [Test]
        public void InitializeMatch_StartingSupplyCenter_OccupiesExactPosition()
        {
            var server = new MatchServer();
            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(10_000, 10_000), 0, false,
                    UnitKinds.SupplyCenter, blueprintId: 112),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(-40_000, -40_000), 500, false,
                    UnitKinds.Tank, blueprintId: 174),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(150_000, 0), 500, false, UnitKinds.Tank),
            };
            var entities = server.InitializeMatch(new MatchConfig(new CombatStats(100, 1, 0, 1), specs));

            Assert.That(server.Placement.Count, Is.EqualTo(1),
                "the starting SupplyCenter (category Supply) occupies its footprint; the mobile dozer does not");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(10_000, 10_000)), Is.True);
            Assert.That(server.Placement.GetAt(0).OriginCenter, Is.EqualTo(new WorldPointMm(10_000, 10_000)),
                "the given world position is preserved, not snapped");
            Assert.That(server.TryGetUnit(entities[0], out var center), Is.True);
            Assert.That(center.Position, Is.EqualTo(new WorldPointMm(10_000, 10_000)));

            // A wire Build overlapping the starting center refuses at execution.
            server.Economy.SetCredits(PlayerOne, 10_000);
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build),
                    entities[1], new BlueprintId(113), 20, 20),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt checks static geometry only");
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks(1);
            server.SetExecutionObserver(null);
            Assert.That(observer.TryFind(1, out var result), Is.True);
            Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "cell (20,20) overlaps the starting SupplyCenter footprint");
            Assert.That(server.Construction.Count, Is.EqualTo(0));

            // A distant cell still builds.
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Build),
                    entities[1], new BlueprintId(113), 60, 60),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
        }

        // ------------------------------------------------------------------
        // DEFECT — map edge: exact centers at the last valid cells
        // ------------------------------------------------------------------

        [Test]
        public void MapEdge_XAxis_LastValid397AndMinus398_NeighborsRejected()
        {
            // Independent expectation: 113 is 4x4 cells = 2000 mm, half 1000.
            // The AABB fits [-200000..200000] iff cell*500+250+1000 <= 200000
            // and cell*500+250-1000 >= -200000 → last valid 397 and -398.
            const int halfExtent = 200_000;
            const int halfFootprint = 1_000;
            Assert.That(ExpectedCenterMm(397) + halfFootprint, Is.LessThanOrEqualTo(halfExtent));
            Assert.That(ExpectedCenterMm(398) + halfFootprint, Is.GreaterThan(halfExtent));
            Assert.That(ExpectedCenterMm(-398) - halfFootprint, Is.GreaterThanOrEqualTo(-halfExtent));
            Assert.That(ExpectedCenterMm(-399) - halfFootprint, Is.LessThan(-halfExtent));

            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(198_750, 250));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(-198_750, 250));

            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 1, 1, GameCommandType.Build),
                    dozerA, new BlueprintId(113), 397, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 2, 1, GameCommandType.Build),
                    dozerB, new BlueprintId(113), -398, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 3, 1, GameCommandType.Build),
                    dozerA, new BlueprintId(113), 398, 0),
                Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "398 crosses the map edge — refused at receipt, before any mutation");
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 4, 1, GameCommandType.Build),
                    dozerB, new BlueprintId(113), -399, 0),
                Is.EqualTo(MatchCommandRejection.ConstructionRejected));

            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(2));
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(198_750, 250)));
            Assert.That(server.Construction.GetAt(1).Center, Is.EqualTo(new WorldPointMm(-198_750, 250)));
        }

        [Test]
        public void MapEdge_ZAxis_SameBounds()
        {
            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(250, 198_750));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(250, -198_750));

            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 1, 1, GameCommandType.Build),
                    dozerA, new BlueprintId(113), 0, 397),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 2, 1, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 0, -398),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 3, 1, GameCommandType.Build),
                    dozerA, new BlueprintId(113), 0, 398),
                Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 4, 1, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 0, -399),
                Is.EqualTo(MatchCommandRejection.ConstructionRejected));

            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(2));
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(250, 198_750)));
            Assert.That(server.Construction.GetAt(1).Center, Is.EqualTo(new WorldPointMm(250, -198_750)));
        }

        // ------------------------------------------------------------------
        // PROTECTIVE — 1B deferred semantics, range gate, legacy snap
        // ------------------------------------------------------------------

        [Test]
        public void WireBuild_Overlap00And30_SecondRejectedAtExecution_NoSecondDebit()
        {
            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(1_750, 250));
            ulong tick = server.CurrentTick + 1;
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 1, tick, GameCommandType.Build),
                    dozerA, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None),
                "statically admissible at receipt (checkOverlap=false)");
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 2, tick, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 3, 0),
                Is.EqualTo(MatchCommandRejection.None),
                "the overlap is dynamic — decided at execution");

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks(1);
            server.SetExecutionObserver(null);

            Assert.That(observer.TryFind(1, out var first), Is.True);
            Assert.That(first.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(observer.TryFind(2, out var second), Is.True);
            Assert.That(second.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "the second Build refuses at execution — no early refusal, no second ACK");
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500),
                "the refused Build debits nothing");
            Assert.That(server.Construction.TryGetBuilderActivity(dozerB.Value, out _), Is.False,
                "the refused Build binds no builder");
        }

        [TestCase(int.MaxValue)]
        [TestCase(int.MinValue)]
        [TestCase(2_000_000)]
        [TestCase(-2_000_000)]
        public void ExtremeIntCells_RejectedAtReceipt_NoThrowNoMutation(int cell)
        {
            var server = CreateUsaServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            int unitsBefore = server.UnitCount;

            Assert.That(
                () => server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    dozer, new BlueprintId(113), cell, 0),
                Throws.Nothing, "the range gate rejects before any multiplication");
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, 1, GameCommandType.Build),
                    dozer, new BlueprintId(113), 0, cell),
                Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(10_000));
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore));
        }

        [Test]
        public void LegacyTryStartBuilding_KeepsSnappingArbitraryWorldCoords()
        {
            var server = CreateUsaServer();
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(123, 456), new BuildingFootprint(2_000, 2_000),
                    ConstructionMethod.Modular, 1000, 100, 0, out _),
                Is.True);
            Assert.That(server.Construction.TryGet(900, out var site), Is.True);
            Assert.That(site.Center, Is.EqualTo(new WorldPointMm(0, 500)),
                "legacy arbitrary world coordinates keep the half-away-from-zero snap");
            Assert.That(server.TryGetUnit(new EntityId(900), out var unit), Is.True);
            Assert.That(unit.Position, Is.EqualTo(new WorldPointMm(0, 500)));
            Assert.That(server.Placement.GetAt(0).OriginCenter, Is.EqualTo(new WorldPointMm(0, 500)));
        }

        // ------------------------------------------------------------------
        // Client geometry — harness mirrors BuildingPlacementTests
        // ------------------------------------------------------------------

        private const float ProjectorCentrePixels = 400f;
        private static readonly PlayerId LocalPlayer = new PlayerId(1);
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);

        private readonly List<GameObject> _created = new List<GameObject>();
        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitSelectionController _selection;
        private RtsInputManager _input;
        private TestGroundProjector _projector;
        private RecordingBuildSink _sink;
        private BuildingPlacementController _controller;
        private BuildingPlacementGhostView _ghost;

        [SetUp]
        public void SetUp()
        {
            var root = new GameObject("ExactCellCenterTests_Root");
            _created.Add(root);
            _pool = new UnitViewPool(root.transform);
            _world = new ClientReplicationWorld(64);
            _selection = new UnitSelectionController(
                new UnitViewBinder(_pool, _world, new UnitViewTickBuffer(64, 1, UnitCatalog.Default)),
                _world, LocalPlayer);
            _input = AddComponent<RtsInputManager>("Input");
            _input.SetMockMode(true);
            _projector = new TestGroundProjector();
            _sink = new RecordingBuildSink();
            _controller = new BuildingPlacementController(
                _world, Catalog, _input, new TacticalHudPointerBlocker(), _selection, _sink);
            _controller.SetProjector(_projector);
            _ghost = AddComponent<BuildingPlacementGhostView>("Ghost");
            Assert.That(_ghost.Build(), Is.True);
            _controller.AttachView(_ghost);
        }

        [TearDown]
        public void TearDown()
        {
            _pool?.Dispose();
            for (int i = 0; i < _created.Count; i++)
            {
                if (_created[i] != null)
                {
                    Object.DestroyImmediate(_created[i]);
                }
            }
            _created.Clear();
        }

        private T AddComponent<T>(string name) where T : Component
        {
            var go = new GameObject(name);
            go.transform.SetParent(_created[0].transform, false);
            _created.Add(go);
            return go.AddComponent<T>();
        }

        private bool StartPlacingBarracks()
        {
            Assert.That(Catalog.TryGet(BarracksBlueprint.Value, out var definition), Is.True);
            return _controller.StartPlacement(new EntityId(777), BarracksBlueprint, definition);
        }

        private void PlacePointerAtCell(int cellX, int cellZ)
        {
            // Point inside the cell: its center in metres.
            float x = ExpectedCenterMm(cellX) / 1000f;
            float z = ExpectedCenterMm(cellZ) / 1000f;
            _input.SetMockMousePosition(_projector.ScreenForWorld(new Vector3(x, 0f, z)));
        }

        private void Frame(ulong requestedTick = 1, int credits = 10_000) =>
            _controller.ManualUpdate(requestedTick, credits);

        private ClientWorldApplyResult AddBuilding(
            ulong id, byte unitKind, ushort blueprintId, WorldPointMm position, int health)
        {
            return _world.ApplyAdd(new DeltaAddRecord(
                new EntityId(id), LocalPlayer, position, health,
                false, default, default, false, unitKind, new BlueprintId(blueprintId)));
        }

        // DEFECT — the client blocks every economy kind, not only BaseStructure.

        [Test]
        public void ClientGeometry_ReplicatedSupplyCenter_BlocksOverlappingCell()
        {
            Assert.That(
                AddBuilding(1, UnitKinds.SupplyCenter, 112, new WorldPointMm(4_000, 4_000), 2_000),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);

            // Cell (8,8) centers 2000 mm at (4250,4250): AABB [3250..5250]^2
            // crosses the 6x6 supply center's [2500..5500]^2.
            PlacePointerAtCell(8, 8);
            Frame();

            Assert.That(_controller.IsPlacementValid, Is.False,
                "a replicated SupplyCenter blocks its footprint regardless of UnitKind");
            Assert.That(_controller.GeometryRejection, Is.EqualTo(PlacementRejection.OverlapsExistingBuilding));
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.InvalidColor));
        }

        [TestCase(UnitKinds.DropZone, (ushort)160)]
        [TestCase(UnitKinds.BlackMarket, (ushort)358)]
        [TestCase(UnitKinds.OilRig, (ushort)415)]
        [TestCase(UnitKinds.LogisticsHub, (ushort)515)]
        [TestCase(UnitKinds.InternetCenter, (ushort)215)]
        public void ClientGeometry_EconomyKinds_BlockOverlappingCell(byte unitKind, ushort blueprintId)
        {
            Assert.That(
                AddBuilding(1, unitKind, blueprintId, new WorldPointMm(4_000, 4_000), 1_500),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);
            PlacePointerAtCell(8, 8);
            Frame();

            Assert.That(_controller.IsPlacementValid, Is.False,
                $"kind {unitKind} (blueprint {blueprintId}) must block its footprint");
            Assert.That(_controller.GeometryRejection, Is.EqualTo(PlacementRejection.OverlapsExistingBuilding));
        }

        [Test]
        public void ClientGeometry_DeadRecord_DoesNotBlock()
        {
            Assert.That(
                AddBuilding(1, UnitKinds.BaseStructure, 110, new WorldPointMm(4_000, 4_000), 4_000),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);
            PlacePointerAtCell(8, 8);
            Frame();
            Assert.That(_controller.IsPlacementValid, Is.False, "the living HQ blocks");

            // The normal death replication: UPDATE with health 0.
            Assert.That(
                _world.ApplyUpdate(new DeltaUpdateRecord(
                    new EntityId(1), (byte)UnitDirtyMask.Health, LocalPlayer,
                    new WorldPointMm(4_000, 4_000), 0, false, default, default, false)),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Frame(requestedTick: 2);

            Assert.That(_controller.IsPlacementValid, Is.True,
                "an HP<=0 record frees its cell for the client");
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.ValidColor));
        }

        // PROTECTIVE — frames block, removed/unknown/zero-footprint records do not.

        [Test]
        public void ClientGeometry_LivingFrame_Blocks()
        {
            Assert.That(
                AddBuilding(1, UnitKinds.BaseStructure, 113, new WorldPointMm(4_000, 4_000), 500),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);
            PlacePointerAtCell(8, 8);
            Frame();
            Assert.That(_controller.IsPlacementValid, Is.False, "an in-progress frame occupies its cell");
        }

        [Test]
        public void ClientGeometry_RemovedRecord_DoesNotBlock()
        {
            Assert.That(
                AddBuilding(1, UnitKinds.BaseStructure, 110, new WorldPointMm(4_000, 4_000), 4_000),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(_world.ApplyRemove(new DeltaRemoveRecord(new EntityId(1), DeltaRemoveCause.Destroyed)),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);
            PlacePointerAtCell(8, 8);
            Frame();
            Assert.That(_controller.IsPlacementValid, Is.True, "a removed record frees its cell");
        }

        [Test]
        public void ClientGeometry_UnknownBlueprintOrZeroFootprint_DoesNotBlock()
        {
            Assert.That(
                AddBuilding(1, UnitKinds.BaseStructure, 0, new WorldPointMm(4_000, 4_000), 1_000),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(
                AddBuilding(2, UnitKinds.Tank, 100, new WorldPointMm(4_000, 4_000), 100),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);
            PlacePointerAtCell(8, 8);
            Frame();
            Assert.That(_controller.IsPlacementValid, Is.True,
                "zero footprint and unknown blueprints never block a cell");
        }

        [Test]
        public void ClientGhost_CellCentresMatchServerMillimetres()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            PlacePointerAtCell(0, 0);
            Frame();
            Assert.That(_ghost.QuadTransform.localPosition.x, Is.EqualTo(0.25f).Within(0.0001f));
            Assert.That(_ghost.QuadTransform.localPosition.z, Is.EqualTo(0.25f).Within(0.0001f));
            Assert.That(_ghost.QuadTransform.localScale.x, Is.EqualTo(2f).Within(0.0001f));
            Assert.That(_ghost.QuadTransform.localScale.z, Is.EqualTo(2f).Within(0.0001f));

            PlacePointerAtCell(397, -398);
            Frame(requestedTick: 2);
            Assert.That(_ghost.QuadTransform.localPosition.x, Is.EqualTo(198.75f).Within(0.0001f));
            Assert.That(_ghost.QuadTransform.localPosition.z, Is.EqualTo(-198.75f).Within(0.0001f));
        }

        // ------------------------------------------------------------------
        // DEFECT — combined 04+08: death replication frees the client cell,
        // the server rebuilds on it
        // ------------------------------------------------------------------

        [Test]
        public void ClientServerParity_DeathReplicationFreesCell_RebuildSucceeds()
        {
            var server = CreateUsaServer();
            var dozerA = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dozerB = SpawnDozer(server, 950, new WorldPointMm(250, -5_000));
            var frameA = StartWireBuild(server, dozerA, 113, 0, 0, seq: 1);

            // The client receives the living frame through the normal ADD.
            Assert.That(server.TryGetUnit(frameA, out var frameSnapshot), Is.True);
            Assert.That(
                _world.ApplyAdd(new DeltaAddRecord(
                    frameSnapshot.Entity, frameSnapshot.Owner, frameSnapshot.Position,
                    frameSnapshot.CurrentHealth, false, default, default, false,
                    frameSnapshot.UnitKind, new BlueprintId(frameSnapshot.BlueprintId))),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);
            PlacePointerAtCell(0, 0);
            Frame();
            Assert.That(_controller.IsPlacementValid, Is.False, "the living frame blocks cell (0,0)");
            Assert.That(_ghost.QuadTransform.localPosition.x, Is.EqualTo(0.25f).Within(0.0001f),
                "the ghost and the server frame share the exact center");

            // Real combat death, then the normal health-0 replication. The
            // shooter stands 19 000 mm east: the shot lands, but after the kill
            // no living unit sits inside its 18 000 mm auto-acquire radius.
            var attacker = server.SpawnUnit(
                PlayerTwo, new CombatStats(1_000_000, 100_000, 20_000, 1),
                new WorldPointMm(19_250, 250), 500, autoAcquire: false);
            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, 9000, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, frameA),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(frameA, out var dead) && dead.CurrentHealth == 0, Is.True);

            Assert.That(
                _world.ApplyUpdate(new DeltaUpdateRecord(
                    frameA, (byte)UnitDirtyMask.Health, PlayerOne, dead.Position, 0,
                    false, default, default, false)),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            Frame(requestedTick: 2);
            Assert.That(_controller.IsPlacementValid, Is.True,
                "after the death replication the client cell is free again");

            // The server rebuilds on the freed cell at the next tick.
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Build),
                    dozerB, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(250, 250)));
            Assert.That(server.Construction.GetAt(0).BuildingEntityId, Is.Not.EqualTo(frameA.Value));
        }

        // ------------------------------------------------------------------
        // NEW API — SnapGrid.GridCellToCenterMm (subpackage 2A helper)
        // ------------------------------------------------------------------

        [Test]
        public void GridCellToCenterMm_MatchesIndependentFormula()
        {
            for (int cell = -500; cell <= 500; cell++)
            {
                long expected = (long)cell * 500 + 250;
                Assert.That(SnapGrid.GridCellToCenterMm(cell), Is.EqualTo((int)expected),
                    $"cell {cell} at the default 500 mm step");
                long expected1000 = (long)cell * 1000 + 500;
                Assert.That(SnapGrid.GridCellToCenterMm(cell, 1000), Is.EqualTo((int)expected1000),
                    $"cell {cell} at an explicit 1000 mm step");
            }
        }

        [Test]
        public void GridCellToCenterPointMm_BothAxes()
        {
            Assert.That(
                SnapGrid.GridCellToCenterPointMm(0, 0),
                Is.EqualTo(new WorldPointMm(250, 250)));
            Assert.That(
                SnapGrid.GridCellToCenterPointMm(-1, -5),
                Is.EqualTo(new WorldPointMm(-250, -2_250)));
            Assert.That(
                SnapGrid.GridCellToCenterPointMm(397, -398),
                Is.EqualTo(new WorldPointMm(198_750, -198_750)));
            Assert.That(
                SnapGrid.GridCellToCenterPointMm(2, 3, 1000),
                Is.EqualTo(new WorldPointMm(2_500, 3_500)));
        }

        [Test]
        public void GridCellCenter_FloorsBackToSameCell()
        {
            for (int cell = -400; cell <= 400; cell++)
            {
                Assert.That(
                    SnapGrid.WorldMmToGridCell(SnapGrid.GridCellToCenterMm(cell)),
                    Is.EqualTo(cell),
                    $"the centre of cell {cell} must floor back onto cell {cell}");
            }
        }

        [TestCase(int.MaxValue)]
        [TestCase(int.MinValue)]
        [TestCase(4_294_967)]
        [TestCase(-4_294_968)]
        public void GridCellToCenterMm_Overflow_Throws(int cell)
        {
            // Independent boundary: the largest fitting cell at step 500 is
            // floor((int.MaxValue - 250) / 500) = 4 294 966.
            Assert.That(
                () => SnapGrid.GridCellToCenterMm(cell),
                Throws.TypeOf<ArgumentOutOfRangeException>(),
                "the long intermediate detects the overflow instead of wrapping");
        }

        [Test]
        public void GridCellToCenterMm_LastFittingCell_DoesNotThrow()
        {
            const int lastFitting = (int.MaxValue - 250) / 500;
            Assert.That(SnapGrid.GridCellToCenterMm(lastFitting), Is.EqualTo(lastFitting * 500 + 250));
            Assert.That(SnapGrid.GridCellToCenterMm(-lastFitting - 1), Is.EqualTo((-lastFitting - 1) * 500 + 250));
        }

        [TestCase(0)]
        [TestCase(-1)]
        public void GridCellToCenterMm_InvalidStep_Throws(int step)
        {
            Assert.That(
                () => SnapGrid.GridCellToCenterMm(0, step),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        }

        [Test]
        public void SnapPosition_RoundingRuleUnchanged()
        {
            // Protective: the legacy half-away-from-zero snap keeps its rule.
            Assert.That(SnapGrid.SnapCoordinate(250), Is.EqualTo(500));
            Assert.That(SnapGrid.SnapCoordinate(-250), Is.EqualTo(-500));
            Assert.That(SnapGrid.SnapCoordinate(249), Is.EqualTo(0));
            Assert.That(SnapGrid.SnapCoordinate(-249), Is.EqualTo(0));
            Assert.That(SnapGrid.SnapCoordinate(750), Is.EqualTo(1000));
            Assert.That(SnapGrid.SnapPosition(new WorldPointMm(250, -250)),
                Is.EqualTo(new WorldPointMm(500, -500)));
        }

        // ------------------------------------------------------------------
        // harness helpers
        // ------------------------------------------------------------------

        private sealed class TestGroundProjector : IUnitPointerProjector
        {
            public Vector2 ScreenSizePixels => new Vector2(800f, 800f);

            public bool TryGetGroundPoint(Vector2 screenPixels, out Vector3 groundWorld)
            {
                groundWorld = new Vector3(
                    screenPixels.x - ProjectorCentrePixels, 0f, screenPixels.y - ProjectorCentrePixels);
                return true;
            }

            public Vector3 ProjectToScreen(Vector3 world) =>
                new Vector3(world.x + ProjectorCentrePixels, 0f, world.z + ProjectorCentrePixels);

            public Vector2 ScreenForWorld(Vector3 world) =>
                new Vector2(world.x + ProjectorCentrePixels, world.z + ProjectorCentrePixels);
        }

        private sealed class RecordingBuildSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();

            public void Submit(in IssuedCommand command) => Commands.Add(command);
        }
    }
}