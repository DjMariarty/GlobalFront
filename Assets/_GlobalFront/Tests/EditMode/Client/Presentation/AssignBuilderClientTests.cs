using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using UnityEngine;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.Presentation
{
    /// <summary>
    /// Audit finding 09 (P1), subpackage 2B-1 — the client's temporary
    /// right-click frame heuristic: an own live building with a positive
    /// footprint on both axes and health in [1, FrameMaximumHealth] receives
    /// one AssignBuilder per own living selected builder in canonical order
    /// with its own sequence, never a Move; the ordinary Move/Attack paths and
    /// the no-builders case stay unchanged. The 317-at-500 and damaged cases
    /// document the heuristic's boundary (the server refuses false positives
    /// without mutating the world).
    /// </summary>
    [TestFixture]
    public sealed class AssignBuilderClientTests
    {
        private const int SlotCapacity = 128;
        private const double TickSeconds = 0.05;
        private const double FrameSeconds = 1.0 / 60.0;

        private const byte Local = 1;
        private const byte Enemy = 2;
        private const byte Scout = UnitKinds.Scout;
        private const byte Tank = UnitKinds.Tank;
        private const byte Infantry = UnitKinds.Infantry;
        private const byte Structure = UnitKinds.BaseStructure;

        private static readonly PlayerId LocalPlayer = new PlayerId(Local);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private Transform _root;
        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitViewTickBuffer _buffer;
        private UnitViewBinder _binder;
        private UnitSelectionController _selection;
        private TestProjector _projector;
        private TestPlayerStateView _stateView;
        private OwnedBuildingStateSource _buildingStates;
        private ulong _tick;

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("AssignBuilderClientTests_Root").transform;
            _pool = new UnitViewPool(_root);
            _world = new ClientReplicationWorld(SlotCapacity);
            _buffer = new UnitViewTickBuffer(SlotCapacity, TickSeconds);
            _binder = new UnitViewBinder(_pool, _world, _buffer);
            _selection = new UnitSelectionController(
                _binder, _world, LocalPlayer, blueprints: Catalog);
            _stateView = new TestPlayerStateView(LocalPlayer);
            _buildingStates = new OwnedBuildingStateSource(
                _stateView, _world, Catalog, LocalPlayer);
            _selection.BuildingStates = _buildingStates;
            _projector = new TestProjector();
            _tick = 10;
        }

        private void SetConstruction(ulong entity, ushort progressMilli = 0, byte presentBuilders = 1)
        {
            _stateView.Constructions[entity] = new PlayerConstructionDigestEntry(
                entity,
                progressMilli,
                presentBuilders,
                (byte)(PlayerConstructionDigestEntry.FlagPowered |
                    (presentBuilders == 0 ? PlayerConstructionDigestEntry.FlagFrozen : 0)));
        }

        private void SetOperational(ulong entity, bool production = false)
        {
            _stateView.Constructions.Remove(entity);
            if (production)
            {
                _stateView.Digests[entity] = new PlayerQueueDigestEntry(entity, 0, 0, 0);
            }
            else
            {
                _stateView.Digests.Remove(entity);
            }
        }

        [TearDown]
        public void TearDown()
        {
            _pool?.Dispose();
            if (_root != null)
            {
                Object.DestroyImmediate(_root.gameObject);
            }
        }

        private int Spawn(
            ulong entity,
            int xMillimetres,
            int zMillimetres,
            byte kind,
            ushort blueprintId,
            int health,
            byte owner = Local)
        {
            Assert.That(
                _world.ApplyAdd(new DeltaAddRecord(
                    new EntityId(entity),
                    new PlayerId(owner),
                    new WorldPointMm(xMillimetres, zMillimetres),
                    health,
                    false,
                    default,
                    default,
                    false,
                    kind,
                    new BlueprintId(blueprintId))),
                Is.EqualTo(ClientWorldApplyResult.Ok));

            _pool.Warmup(kind, _pool.OwnedCount(kind) + 1);
            BindFrame();
            return SlotOf(entity);
        }

        private void BindFrame()
        {
            _tick += 2;
            _buffer.CaptureTick(_tick, _world);
            _binder.Render(FrameSeconds);
        }

        private void KillForTest(ulong entity)
        {
            Assert.That(
                _world.ApplyUpdate(new DeltaUpdateRecord(
                    new EntityId(entity),
                    (byte)UnitDirtyMask.Health,
                    LocalPlayer,
                    new WorldPointMm(0, 0),
                    0,
                    false,
                    default,
                    default,
                    false)),
                Is.EqualTo(ClientWorldApplyResult.Ok));
            BindFrame();
        }

        private int SlotOf(ulong entity)
        {
            for (var slot = 0; slot < _world.Capacity; slot++)
            {
                if (_world.TryGetSlotState(slot, out var state) && state.Entity.Value == entity)
                {
                    return slot;
                }
            }

            Assert.Fail($"entity {entity} is not in the client world");
            return -1;
        }

        private void Select(params ulong[] entities)
        {
            foreach (var entity in entities)
            {
                _selection.AddSelected(new EntityId(entity), SlotOf(entity));
            }
        }

        private static Vector2 ScreenOfWorld(int xMillimetres, int zMillimetres) =>
            TestProjector.ScreenForMetres(xMillimetres * 0.001f, zMillimetres * 0.001f);

        private sealed class CapturedCommand
        {
            public GameCommandType Kind;
            public CommandHeader Header;
            public EntityId Builder;
            public EntityId Target;
            public WorldPointMm Destination;
            public int EntityCount;
        }

        private sealed class CapturingSink : IUnitCommandSink
        {
            public readonly List<CapturedCommand> Commands = new List<CapturedCommand>();

            public void Submit(in IssuedCommand command)
            {
                Commands.Add(new CapturedCommand
                {
                    Kind = command.Kind,
                    Header = command.Header,
                    Builder = command.Builder,
                    Target = command.Target,
                    Destination = command.Destination,
                    EntityCount = command.EntityCount,
                });
            }
        }

        // ------------------------------------------------------------------
        // Base frame targets
        // ------------------------------------------------------------------

        [Test]
        public void Client_WholeFrame_NormalBuildingMaximum_EmitsAssignBuilderOnly()
        {
            // Frame 113: normal maximum 1500, spawned with the 500-HP frame pool.
            Spawn(1, 9_000, 2_000, Structure, 113, ConstructionRegistry.FrameMaximumHealth);
            Spawn(2, 1_000, 2_000, Tank, 174, 100);
            SetConstruction(1);
            Select(2);

            var sink = new CapturingSink();
            var issued = _selection.TryIssueCommandAtPointer(
                ScreenOfWorld(9_000, 2_000), _projector, 42, sink);

            Assert.That(issued, Is.True);
            Assert.That(sink.Commands.Count, Is.EqualTo(1));
            var command = sink.Commands[0];
            Assert.That(command.Kind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(command.Header.Type, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(command.Header.Player, Is.EqualTo(LocalPlayer));
            Assert.That(command.Header.Sequence, Is.EqualTo(1u));
            Assert.That(command.Header.RequestedTick, Is.EqualTo(42UL));
            Assert.That(command.Builder, Is.EqualTo(new EntityId(2)));
            Assert.That(command.Target, Is.EqualTo(new EntityId(1)));
            Assert.That(command.EntityCount, Is.EqualTo(0),
                "the two ids ride Builder and Target without an entity array");
            Assert.That(sink.Commands.Exists(c => c.Kind == GameCommandType.Move), Is.False,
                "no Move is emitted after the assignment attempt");
        }

        [Test]
        public void Client_GlaFrame317At500_DamagedFrame_FalsePositiveRejected_NoMove()
        {
            // 317 also has maximum 500: health alone cannot tell a frame from the
            // completed defence; the heuristic intentionally attempts and lets the
            // server refuse.
            Spawn(1, 9_000, 2_000, Structure, 317, 500);
            Spawn(2, 1_000, 2_000, Infantry, 373, 100);
            SetConstruction(1);
            Select(2);
            var sink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(9_000, 2_000), _projector, 50, sink),
                Is.True);
            Assert.That(sink.Commands.Count, Is.EqualTo(1));
            Assert.That(sink.Commands[0].Kind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(sink.Commands[0].Target, Is.EqualTo(new EntityId(1)));
            Assert.That(sink.Commands[0].Builder, Is.EqualTo(new EntityId(2)));

            // Through the real channel sink: the server rejection is surfaced and
            // the attempt is counted, with no Move fallback.
            var channel = new RecordingChannel { AssignRejection = MatchCommandRejection.ConstructionRejected };
            var channelSink = new UnitCommandChannelSink(channel);
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(9_000, 2_000), _projector, 51, channelSink),
                Is.True);
            Assert.That(channel.AssignCalls, Is.EqualTo(1));
            Assert.That(channel.Moves, Is.EqualTo(0), "a refused attempt does not fall back to Move");
            Assert.That(channel.LastBuilder, Is.EqualTo(new EntityId(2)));
            Assert.That(channel.LastSite, Is.EqualTo(new EntityId(1)));
            Assert.That(channelSink.LastKind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(channelSink.LastRejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            Assert.That(channelSink.AttemptedCount, Is.EqualTo(1));
            Assert.That(channelSink.SubmittedCount, Is.EqualTo(0));
        }

        [Test]
        public void Client_DamagedFrame_Matched_CompletedFallsBackToMove()
        {
            // Damaged frame (200 HP) with an explicit active construction record.
            Spawn(1, 9_000, 2_000, Structure, 113, 200);
            Spawn(2, 1_000, 2_000, Tank, 174, 100);
            SetConstruction(1);
            Select(2);
            var sink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(9_000, 2_000), _projector, 60, sink),
                Is.True);
            Assert.That(sink.Commands.Count, Is.EqualTo(1));
            Assert.That(sink.Commands[0].Kind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(sink.Commands[0].Target, Is.EqualTo(new EntityId(1)));

            // The same blueprint at 500 HP with an operational status is no
            // longer inferred from health: ordinary Move runs unchanged.
            Spawn(3, 9_000, 8_000, Structure, 113, ConstructionRegistry.FrameMaximumHealth);
            SetOperational(3, production: true);
            var moveSink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(9_000, 8_000), _projector, 61, moveSink),
                Is.True);
            Assert.That(moveSink.Commands.Count, Is.EqualTo(1));
            Assert.That(moveSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Move));
            Assert.That(moveSink.Commands.Exists(c => c.Kind == GameCommandType.AssignBuilder), Is.False);
        }

        [Test]
        public void Client_Completed317FalseTarget_RealServerRefusesWithoutMutation()
        {
            var catalog = DefaultBlueprintCatalog.Create();
            Assert.That(catalog.TryGet(new BlueprintId(317), out var defense), Is.True);
            var server = new MatchServer();
            server.Economy.SetCredits(LocalPlayer, 1_000);
            server.Economy.SetCredits(new PlayerId(Enemy), 1_000);
            server.SpawnUnitWithEntity(
                new EntityId(700), new PlayerId(Enemy),
                new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500,
                false, UnitKinds.Tank);
            Assert.That(
                server.TryStartBuilding(
                    LocalPlayer, 1, new WorldPointMm(9_000, 2_000),
                    new BuildingFootprint(
                        defense.FootprintWidthCells * BuildingFootprint.SnapStepMm,
                        defense.FootprintHeightCells * BuildingFootprint.SnapStepMm),
                    ConstructionMethod.Modular, 1000, 0, 0, false, null,
                    defense.LegacyKind, 317, out var rejection),
                Is.True, $"scenario setup: completed 317 must start: {rejection}");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGet(1, out _), Is.False, "the 317 is a completed building");
            Assert.That(server.TryGetUnit(new EntityId(1), out var built) &&
                         built.CurrentHealth == 500, Is.True);
            Assert.That(
                server.SpawnUnitWithEntity(
                    new EntityId(2), LocalPlayer, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(1_000, 2_000), 500, false, UnitKinds.Infantry, 373),
                Is.EqualTo(new EntityId(2)));

            // The client world mirrors the same completed 317 at 500 HP. With
            // the explicit Operational status the client no longer attempts
            // AssignBuilder: the ordinary right-click Move is issued instead.
            Spawn(1, 9_000, 2_000, Structure, 317, 500);
            Spawn(2, 1_000, 2_000, Infantry, 373, 100);
            SetOperational(1);
            Select(2);

            var bridge = new ServerBridgeChannel(server);
            var sink = new UnitCommandChannelSink(bridge);
            var creditsBefore = server.Economy.GetCredits(LocalPlayer);
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(9_000, 2_000), _projector, server.CurrentTick + 1, sink),
                Is.True);

            Assert.That(bridge.AssignCalls, Is.EqualTo(0),
                "a confirmed completed 317 is not a frame");
            Assert.That(bridge.Moves, Is.EqualTo(1),
                "ordinary right-click behaviour is preserved for an operational building");
            Assert.That(server.Construction.TryGetBuilderActivity(2, out _), Is.False);
            Assert.That(server.Economy.GetCredits(LocalPlayer), Is.EqualTo(creditsBefore));

            // Server-side defence stays in place separately: a forced
            // AssignBuilder for the completed 317 is still rejected without
            // mutating the world.
            var forced = server.TryOrderAssignBuilder(
                new CommandHeader(LocalPlayer, 2, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                new EntityId(2), new EntityId(1));
            Assert.That(forced, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "the server refuses a forced AssignBuilder on a completed building");
            Assert.That(server.Construction.TryGetBuilderActivity(2, out _), Is.False);
            Assert.That(server.Economy.GetCredits(LocalPlayer), Is.EqualTo(creditsBefore));
        }

        // ------------------------------------------------------------------
        // Mixed selection, multiple workers, ordering and sequences
        // ------------------------------------------------------------------

        [Test]
        public void Client_MixedGroup_WorkersInOrder_SeparateSequences_DeadBuilderSkipped()
        {
            Spawn(1, 9_000, 2_000, Structure, 113, 500);
            Spawn(2, 1_000, 2_000, Infantry, 373, 100);
            Spawn(4, 3_000, 2_000, Infantry, 373, 100);
            Spawn(6, 5_000, 2_000, Infantry, 373, 100);
            Spawn(7, 1_000, 8_000, Scout, 105, 100); // non-builder in the mixed group
            SetConstruction(1);
            Select(7, 6, 2, 4);
            KillForTest(6); // a selected builder that dies before the click
            // AddSelected enforced ownership/liveness; the dead worker stays in
            // the selection until pruned, and must be skipped by the emission.

            var sink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(9_000, 2_000), _projector, 77, sink),
                Is.True);

            Assert.That(sink.Commands.Count, Is.EqualTo(2),
                "only the two living own builders get orders; the scout and the dead worker do not");
            Assert.That(sink.Commands[0].Kind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(sink.Commands[1].Kind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(sink.Commands[0].Builder, Is.EqualTo(new EntityId(2)),
                "deterministic ascending builder order");
            Assert.That(sink.Commands[1].Builder, Is.EqualTo(new EntityId(4)));
            Assert.That(sink.Commands[0].Target, Is.EqualTo(new EntityId(1)));
            Assert.That(sink.Commands[1].Target, Is.EqualTo(new EntityId(1)));
            Assert.That(sink.Commands[0].Header.Sequence, Is.EqualTo(1u));
            Assert.That(sink.Commands[1].Header.Sequence, Is.EqualTo(2u),
                "each builder consumes its own NextCommandSequence");
            Assert.That(sink.Commands[0].Header.RequestedTick, Is.EqualTo(77UL));
            Assert.That(sink.Commands[1].Header.RequestedTick, Is.EqualTo(77UL));
            Assert.That(sink.Commands[0].EntityCount, Is.EqualTo(0));
            Assert.That(sink.Commands[1].EntityCount, Is.EqualTo(0));
            Assert.That(sink.Commands.Exists(c => c.Kind == GameCommandType.Move), Is.False,
                "the mixed selection gets no extra Move");
        }

        // ------------------------------------------------------------------
        // Preserved Attack, ground Move and no-builder right-click
        // ------------------------------------------------------------------

        [Test]
        public void Client_EnemyStillAttack_GroundStillMove_NoBuildersStillMove()
        {
            Spawn(1, 9_000, 2_000, Structure, 113, 500);
            Spawn(2, 1_000, 2_000, Tank, 174, 100);
            Spawn(3, 5_000, 2_000, Tank, 174, 100, Enemy);
            Spawn(4, 1_000, 8_000, Scout, 105, 100);
            SetConstruction(1);
            Select(2);

            // Enemy right-click stays Attack.
            var attackSink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(5_000, 2_000), _projector, 80, attackSink),
                Is.True);
            Assert.That(attackSink.Commands.Count, Is.EqualTo(1));
            Assert.That(attackSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Attack));
            Assert.That(attackSink.Commands[0].Target, Is.EqualTo(new EntityId(3)));

            // Empty ground stays Move with the millimetre destination.
            var moveSink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(2_000, 6_000), _projector, 81, moveSink),
                Is.True);
            Assert.That(moveSink.Commands.Count, Is.EqualTo(1));
            Assert.That(moveSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Move));
            Assert.That(moveSink.Commands[0].Destination,
                Is.EqualTo(new WorldPointMm(2_000, 6_000)));
            Assert.That(moveSink.Commands.Exists(c => c.Kind == GameCommandType.AssignBuilder), Is.False);

            // A selection without builders right-clicks the own frame as before: Move.
            _selection.ClearSelection();
            Select(4);
            var scoutSink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(9_000, 2_000), _projector, 82, scoutSink),
                Is.True);
            Assert.That(scoutSink.Commands.Count, Is.EqualTo(1));
            Assert.That(scoutSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Move),
                "a plain right-click without builders keeps the old Move behaviour");
            Assert.That(scoutSink.Commands.Exists(c => c.Kind == GameCommandType.AssignBuilder), Is.False);
        }

        // ------------------------------------------------------------------
        // Doubles
        // ------------------------------------------------------------------

        private sealed class TestPlayerStateView : IOwnedPlayerStateView
        {
            public TestPlayerStateView(PlayerId player)
            {
                Player = player;
            }

            public readonly Dictionary<ulong, PlayerConstructionDigestEntry> Constructions =
                new Dictionary<ulong, PlayerConstructionDigestEntry>();
            public readonly Dictionary<ulong, PlayerQueueDigestEntry> Digests =
                new Dictionary<ulong, PlayerQueueDigestEntry>();

            public bool HasState => true;
            public ulong Tick => 100;
            public PlayerId Player { get; }

            public bool IsFreshAt(ulong worldTick) => true;

            public bool TryGetDigest(EntityId entity, out PlayerQueueDigestEntry entry) =>
                Digests.TryGetValue(entity.Value, out entry);

            public bool TryGetConstruction(EntityId entity, out PlayerConstructionDigestEntry entry) =>
                Constructions.TryGetValue(entity.Value, out entry);
        }

        private sealed class TestProjector : IUnitPointerProjector
        {
            private const float PixelsPerMetre = 10f;
            private const float Width = 800f;
            private const float Height = 600f;

            public static Vector2 ScreenForMetres(float xMetres, float zMetres) =>
                new Vector2(Width * 0.5f + xMetres * PixelsPerMetre, Height * 0.5f + zMetres * PixelsPerMetre);

            public Vector3 ProjectToScreen(Vector3 world) => new Vector3(
                Width * 0.5f + world.x * PixelsPerMetre,
                Height * 0.5f + world.z * PixelsPerMetre,
                1f);

            public bool TryGetGroundPoint(Vector2 screenPixels, out Vector3 groundWorld)
            {
                groundWorld = new Vector3(
                    (screenPixels.x - Width * 0.5f) / PixelsPerMetre,
                    0f,
                    (screenPixels.y - Height * 0.5f) / PixelsPerMetre);
                return true;
            }

            public Vector2 ScreenSizePixels => new Vector2(Width, Height);
        }

        private sealed class ServerBridgeChannel : ICommandChannel
        {
            private readonly MatchServer _server;

            public int Moves;
            public int AssignCalls;
            public EntityId LastBuilder;
            public EntityId LastSite;
            public MatchCommandRejection LastRejection;

            public ServerBridgeChannel(MatchServer server)
            {
                _server = server;
            }

            public MatchCommandRejection TrySubmitMove(
                CommandHeader header, EntityId[] entities, WorldPointMm destination, FormationSpec formation)
            {
                Moves++;
                return MatchCommandRejection.None;
            }

            public MatchCommandRejection TrySubmitAttack(
                CommandHeader header, EntityId[] attackers, EntityId target) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitStop(
                CommandHeader header, EntityId[] entities) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitBuild(
                CommandHeader header, EntityId builder, BlueprintId blueprint, int gridCellX, int gridCellZ) =>
                MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitProduce(
                CommandHeader header, EntityId factory, BlueprintId blueprint) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitCancel(
                CommandHeader header, EntityId target, int slotIndex) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitAssignBuilder(
                CommandHeader header, EntityId builder, EntityId site)
            {
                AssignCalls++;
                LastBuilder = builder;
                LastSite = site;
                LastRejection = _server.TryOrderAssignBuilder(header, builder, site);
                return LastRejection;
            }
        }

        private sealed class RecordingChannel : ICommandChannel
        {
            public MatchCommandRejection AssignRejection = MatchCommandRejection.None;
            public int Moves;
            public int AssignCalls;
            public EntityId LastBuilder;
            public EntityId LastSite;

            public MatchCommandRejection TrySubmitMove(
                CommandHeader header, EntityId[] entities, WorldPointMm destination, FormationSpec formation)
            {
                Moves++;
                return MatchCommandRejection.None;
            }

            public MatchCommandRejection TrySubmitAttack(
                CommandHeader header, EntityId[] attackers, EntityId target) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitStop(
                CommandHeader header, EntityId[] entities) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitBuild(
                CommandHeader header, EntityId builder, BlueprintId blueprint, int gridCellX, int gridCellZ) =>
                MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitProduce(
                CommandHeader header, EntityId factory, BlueprintId blueprint) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitCancel(
                CommandHeader header, EntityId target, int slotIndex) => MatchCommandRejection.None;

            public MatchCommandRejection TrySubmitAssignBuilder(
                CommandHeader header, EntityId builder, EntityId site)
            {
                AssignCalls++;
                LastBuilder = builder;
                LastSite = site;
                return AssignRejection;
            }
        }
    }
}
