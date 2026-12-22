using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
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
using UnityEngine.TestTools.Constraints;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.Presentation
{
    /// <summary>
    /// Audit subpackage 3A (item 20) client decision layer: one unified source
    /// of owned-building status keyed by the real EntityId feeds both
    /// <see cref="ProductionMenuPresenter"/> and
    /// <see cref="UnitSelectionController"/>; explicit status replaces the
    /// HP/frame heuristic, unknown states fail closed, stale summaries never
    /// prove readiness, and the local authoritative path supplies credits,
    /// digest and active construction records without a network packet.
    /// </summary>
    [TestFixture]
    public sealed class AuthoritativeConstructionStateTests
    {
        private const byte Local = 1;
        private const byte Enemy = 2;
        private const byte BuilderKind = UnitKinds.Tank;
        private const byte Structure = UnitKinds.BaseStructure;
        private const byte Scout = UnitKinds.Scout;

        private static readonly PlayerId LocalPlayer = new PlayerId(Local);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);
        private static readonly BlueprintId FactoryBlueprint = new BlueprintId(114);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);
        private static readonly BlueprintId DefenseBlueprint = new BlueprintId(317);
        private static readonly BlueprintId HqBlueprint = new BlueprintId(110);
        private static readonly BlueprintId RangerBlueprint = new BlueprintId(100);

        private readonly List<GameObject> _created = new List<GameObject>();
        private Transform _root;
        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitViewTickBuffer _buffer;
        private UnitViewBinder _binder;
        private UnitSelectionController _selection;
        private TestStateView _stateView;
        private OwnedBuildingStateSource _states;
        private ProductionMenuPresenter _menu;
        private RecordingSink _menuSink;

        [SetUp]
        public void SetUp()
        {
            _root = new GameObject("AuthoritativeConstructionStateTests_Root").transform;
            _pool = new UnitViewPool(_root);
            _world = new ClientReplicationWorld(128);
            _buffer = new UnitViewTickBuffer(128, 0.05);
            _binder = new UnitViewBinder(_pool, _world, _buffer);
            _selection = new UnitSelectionController(
                _binder, _world, LocalPlayer, blueprints: Catalog);
            _stateView = new TestStateView(LocalPlayer);
            _states = new OwnedBuildingStateSource(_stateView, _world, Catalog, LocalPlayer);
            _selection.BuildingStates = _states;

            var menuObject = new GameObject("AuthoritativeConstructionStateTests_Menu");
            _created.Add(menuObject);
            _menu = menuObject.AddComponent<ProductionMenuPresenter>();
            Assert.That(_menu.Build(), Is.True);
            _menuSink = new RecordingSink();
            _menu.Configure(Catalog, _selection, _menuSink);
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
        }

        private void Spawn(
            ulong entity,
            byte kind,
            ushort blueprintId,
            int health,
            byte owner = Local,
            ulong observationTick = 0)
        {
            _world.ObservationTick = observationTick;
            Assert.That(
                _world.ApplyAdd(new DeltaAddRecord(
                    new EntityId(entity),
                    new PlayerId(owner),
                    new WorldPointMm((int)(entity % 100) * 1000, 2000),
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
        }

        private void BindFrame()
        {
            _buffer.CaptureTick((ulong)(_stateView.Tick + 2), _world);
            _binder.Render(1.0 / 60.0);
        }

        private void SetConstruction(
            ulong entity,
            ushort progress,
            byte builders = 1,
            bool modular = false,
            bool powered = true)
        {
            var flags = (byte)0;
            if (powered)
            {
                flags |= PlayerConstructionDigestEntry.FlagPowered;
            }

            if (modular)
            {
                flags |= PlayerConstructionDigestEntry.FlagModular;
            }

            if ((modular && !powered) || (!modular && builders == 0))
            {
                flags |= PlayerConstructionDigestEntry.FlagFrozen;
            }

            _stateView.Constructions[entity] = new PlayerConstructionDigestEntry(
                entity, progress, builders, flags);
        }

        private void SetProductionDigest(ulong entity, byte queueCount = 0)
        {
            _stateView.Constructions.Remove(entity);
            _stateView.Digests[entity] = queueCount == 0
                ? new PlayerQueueDigestEntry(entity, 0, 0, 0)
                : new PlayerQueueDigestEntry(entity, queueCount, 100, 12);
        }

        private void Select(params ulong[] entities)
        {
            foreach (var entity in entities)
            {
                Assert.That(_world.TryGetSlot(new EntityId(entity), out var slot), Is.True);
                _selection.AddSelected(new EntityId(entity), slot);
            }
        }

        [Test]
        public void Barracks113_AllHealths_FollowExplicitStatus_NotHealth()
        {
            foreach (var health in new[] { 1499, 300, 1 })
            {
                SetUpFreshWorld();
                Spawn(1130, Structure, BarracksBlueprint.Value, health, observationTick: 5);
                SetProductionDigest(1130);
                _states.WorldTick = 5;
                var info = _states.Resolve(new EntityId(1130));
                Assert.That(info.Status, Is.EqualTo(OwnedBuildingStatus.Operational),
                    $"completed barracks at {health} HP must be Operational");
                Assert.That(info.IsProductionBlueprint, Is.True);

                SetConstruction(1130, 500, builders: 1);
                info = _states.Resolve(new EntityId(1130));
                Assert.That(info.Status, Is.EqualTo(OwnedBuildingStatus.Construction),
                    $"an active record at {health} HP is a Construction frame");
                Assert.That(info.ProgressMilli, Is.EqualTo(500));
            }
        }

        [Test]
        public void ZeroHealth_ForeignOwner_AndAbsent_AreDestroyedOrAbsent_AndBlockActions()
        {
            Spawn(1, Structure, DefenseBlueprint.Value, 0);
            Spawn(2, Structure, DefenseBlueprint.Value, 500, owner: Enemy);
            _states.WorldTick = 5;
            Assert.That(
                _states.Resolve(new EntityId(1)).Status,
                Is.EqualTo(OwnedBuildingStatus.DestroyedOrAbsent),
                "HP ≤ 0 blocks owner actions");
            Assert.That(
                _states.Resolve(new EntityId(2)).Status,
                Is.EqualTo(OwnedBuildingStatus.DestroyedOrAbsent),
                "a foreign owner blocks owner actions");
            Assert.That(
                _states.Resolve(new EntityId(999)).Status,
                Is.EqualTo(OwnedBuildingStatus.DestroyedOrAbsent),
                "absence from the world is destroyed/absent");

            // A 0-HP own building hides the status menu; a dead entity is not
            // selectable/pickable as an own building.
            _stateView.Constructions[1] = new PlayerConstructionDigestEntry(
                1, 100, 1, PlayerConstructionDigestEntry.FlagPowered);
            Assert.That(
                _states.Resolve(new EntityId(1)).Status,
                Is.EqualTo(OwnedBuildingStatus.DestroyedOrAbsent));
            _menu.Sync(true, new EntityId(1), DefenseBlueprint,
                OwnedBuildingStatus.DestroyedOrAbsent, 0, 10_000, hasDigest: false, digest: default);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Hidden));
        }

        [Test]
        public void ActiveAndCompleted317_WithIdentical500Health_TransitionWithoutHealthChange()
        {
            Spawn(317, Structure, DefenseBlueprint.Value, 500, observationTick: 10);
            Spawn(2, BuilderKind, BuilderBlueprint.Value, 100);
            _stateView.Tick = 10;
            _stateView.HasState = true;
            SetConstruction(317, 250, builders: 1);
            _states.WorldTick = 10;

            var active = _states.Resolve(new EntityId(317));
            Assert.That(active.Status, Is.EqualTo(OwnedBuildingStatus.Construction));
            Assert.That(active.ProgressMilli, Is.EqualTo(250));
            Assert.That(active.IsProductionBlueprint, Is.False);

            Select(2);
            var activeSink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(17000, 2000), new FixedProjector(), 20, activeSink),
                Is.True);
            Assert.That(activeSink.Commands.Count, Is.EqualTo(1));
            Assert.That(activeSink.Commands[0].Kind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(activeSink.Commands[0].Target, Is.EqualTo(new EntityId(317)));

            // Completion at the SAME world tick/id/health: only the private
            // snapshot drops the construction record. No HP change whatsoever.
            _stateView.Constructions.Remove(317);
            _stateView.Tick = 11;
            _states.WorldTick = 11;
            var completed = _states.Resolve(new EntityId(317));
            Assert.That(completed.Status, Is.EqualTo(OwnedBuildingStatus.Operational),
                "explicit completion does not depend on HP changing");
            Assert.That(completed.ProgressMilli, Is.EqualTo(0),
                "completed building exposes no stale construction progress");

            _selection.ClearSelection();
            Select(2);
            var completedSink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(17000, 2000), new FixedProjector(), 21, completedSink),
                Is.True);
            Assert.That(completedSink.Commands.Count, Is.EqualTo(1));
            Assert.That(completedSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Move),
                "ordinary right-click returns after completion");
            Assert.That(completedSink.Commands.Exists(c => c.Kind == GameCommandType.AssignBuilder), Is.False);

            // Completed non-production building hides the menu.
            _menu.Sync(true, new EntityId(317), DefenseBlueprint,
                completed.Status, completed.ProgressMilli, 10_000, hasDigest: false, digest: default);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Hidden));
        }

        [Test]
        public void UnknownOwnBuilding_BlocksAssignBuilderAndMove_ForBuilderClick()
        {
            Spawn(317, Structure, DefenseBlueprint.Value, 500, observationTick: 4);
            Spawn(2, BuilderKind, BuilderBlueprint.Value, 100);
            _stateView.HasState = false; // private state not received yet
            _states.WorldTick = 4;
            Assert.That(
                _states.Resolve(new EntityId(317)).Status,
                Is.EqualTo(OwnedBuildingStatus.Unknown));

            Select(2);
            var sink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(17000, 2000), new FixedProjector(), 30, sink),
                Is.False,
                "an unconfirmed own building sends neither AssignBuilder nor a wrong Move");

            // A non-builder selection keeps ordinary Move behaviour.
            _selection.ClearSelection();
            Spawn(9, Scout, 105, 100);
            Select(9);
            var scoutSink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(17000, 2000), new FixedProjector(), 31, scoutSink),
                Is.True);
            Assert.That(scoutSink.Commands.Count, Is.EqualTo(1));
            Assert.That(scoutSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Move));
        }

        [Test]
        public void OldSummary_DoesNotProveReadiness_AndBothArrivalOrdersWork()
        {
            // World snapshot arrives FIRST at tick 40, private snapshot still at
            // tick 39 without the new 317 id.
            Spawn(317, Structure, DefenseBlueprint.Value, 500, observationTick: 40);
            _stateView.Tick = 39;
            _stateView.HasState = true;
            _states.WorldTick = 40;
            Assert.That(
                _states.Resolve(new EntityId(317)).Status,
                Is.EqualTo(OwnedBuildingStatus.Unknown),
                "a summary older than the entity's first world observation cannot prove readiness");

            // Private snapshot arrives at 40 with an active construction record.
            SetConstruction(317, 25, builders: 1);
            _stateView.Tick = 40;
            Assert.That(
                _states.Resolve(new EntityId(317)).Status,
                Is.EqualTo(OwnedBuildingStatus.Construction));

            // Private completion arrives BEFORE the world tick advances: same
            // observed tick, no record, private tick >= observed -> Operational.
            _stateView.Constructions.Remove(317);
            _stateView.Tick = 41;
            Assert.That(
                _states.Resolve(new EntityId(317)).Status,
                Is.EqualTo(OwnedBuildingStatus.Operational));
        }

        [Test]
        public void FreshnessRule_RejectsStaleLag_AndAcceptsZeroTickInsideWindow()
        {
            Spawn(317, Structure, DefenseBlueprint.Value, 500, observationTick: 0);
            _stateView.Tick = 0;
            _stateView.HasState = true;
            _states.WorldTick = 0;
            Assert.That(
                _states.Resolve(new EntityId(317)).Status,
                Is.EqualTo(OwnedBuildingStatus.Operational),
                "zero tick is a valid initial snapshot");

            _states.WorldTick = PlayerStateSource.MaxSnapshotLagTicks;
            Assert.That(
                _states.Resolve(new EntityId(317)).Status,
                Is.EqualTo(OwnedBuildingStatus.Operational),
                "ticks of the two channels do not have to be equal within the lag window");

            _states.WorldTick = PlayerStateSource.MaxSnapshotLagTicks + 1;
            Assert.That(
                _states.Resolve(new EntityId(317)).Status,
                Is.EqualTo(OwnedBuildingStatus.Unknown),
                "a snapshot lagging beyond the periodic window is stale and fails closed");
        }

        [Test]
        public void ProductionBuilding_RequiresDigestEntry_EvenWithQueueCountZero()
        {
            Spawn(10, Structure, BarracksBlueprint.Value, 500, observationTick: 20);
            _stateView.Tick = 20;
            _stateView.HasState = true;
            _states.WorldTick = 20;
            Assert.That(
                _states.Resolve(new EntityId(10)).Status,
                Is.EqualTo(OwnedBuildingStatus.Unknown),
                "absence from the construction list does not prove production readiness");

            SetProductionDigest(10, queueCount: 0);
            Assert.That(
                _states.Resolve(new EntityId(10)).Status,
                Is.EqualTo(OwnedBuildingStatus.Operational),
                "its own digest entry with QueueCount=0 proves a completed producer");

            _menu.Sync(true, new EntityId(10), BarracksBlueprint,
                OwnedBuildingStatus.Operational, 0, 10_000, hasDigest: true,
                digest: new PlayerQueueDigestEntry(10, 0, 0, 0));
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Production));
            Assert.That(_menu.EntryCount, Is.GreaterThan(0));
            _menu.RequestedTick = 7;
            Assert.That(_menu.TryOrderUnitBySlot(0), Is.True);
            Assert.That(_menuSink.Commands.Count, Is.EqualTo(1));
            Assert.That(_menuSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Produce));
            Assert.That(_menuSink.Commands[0].Target, Is.EqualTo(new EntityId(10)));
        }

        [Test]
        public void ConstructionMode_ShowsExactProgress_AndSteadyFramesAllocateNothing()
        {
            _menu.RequestedTick = 5;
            _menu.Sync(true, new EntityId(12), BarracksBlueprint,
                OwnedBuildingStatus.Construction, 429, 10_000, hasDigest: false, digest: default);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Construction));
            Assert.That(_menu.ConstructionProgressMilli, Is.EqualTo(429));
            Assert.That(_menu.ConstructionProgressLabel.text, Is.EqualTo("429/1000"));
            Assert.That(_menu.ConstructionProgressFill.fillAmount, Is.EqualTo(0.429f).Within(0.0001f));

            // Progress changes only when a new private snapshot is presented.
            _menu.Sync(true, new EntityId(12), BarracksBlueprint,
                OwnedBuildingStatus.Construction, 500, 10_000, hasDigest: false, digest: default);
            Assert.That(_menu.ConstructionProgressMilli, Is.EqualTo(500));
            Assert.That(_menu.ConstructionProgressFill.fillAmount, Is.EqualTo(0.5f).Within(0.0001f));

            _menu.Sync(true, new EntityId(12), BarracksBlueprint,
                OwnedBuildingStatus.Construction, 750, 10_000, hasDigest: false, digest: default);
            Assert.That(
                () =>
                {
                    _menu.Sync(true, new EntityId(12), BarracksBlueprint,
                        OwnedBuildingStatus.Construction, 750, 10_000, hasDigest: false, digest: default);
                },
                Is.Not.AllocatingGCMemory(),
                "a steady Construction frame allocates nothing");

            // Cancel button still targets the selected frame.
            _menu.CancelConstructionButton.onClick.Invoke();
            Assert.That(_menuSink.Commands.Count, Is.EqualTo(1));
            Assert.That(_menuSink.Commands[0].Kind, Is.EqualTo(GameCommandType.Cancel));
            Assert.That(_menuSink.Commands[0].Target, Is.EqualTo(new EntityId(12)));
            Assert.That(_menuSink.Commands[0].SlotIndex, Is.EqualTo(-1));
        }

        [Test]
        public void EntityIdAbove1024_UsesTheRealId_ForMenuAndAssignBuilder()
        {
            Spawn(5000, Structure, BarracksBlueprint.Value, 500, observationTick: 30);
            Spawn(6000, BuilderKind, BuilderBlueprint.Value, 100);
            _stateView.Tick = 30;
            _stateView.HasState = true;
            _states.WorldTick = 30;
            SetConstruction(5000, 100, builders: 1);

            Select(6000);
            var sink = new CapturingSink();
            Assert.That(
                _selection.TryIssueCommandAtPointer(
                    ScreenOfWorld(0, 2000), new FixedProjector(), 40, sink),
                Is.True);
            Assert.That(sink.Commands.Count, Is.EqualTo(1));
            Assert.That(sink.Commands[0].Kind, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(sink.Commands[0].Target, Is.EqualTo(new EntityId(5000)));
            Assert.That(sink.Commands[0].Builder, Is.EqualTo(new EntityId(6000)));

            SetProductionDigest(5000, queueCount: 1);
            var digest = _stateView.Digests[5000];
            _menu.Sync(true, new EntityId(5000), BarracksBlueprint,
                _states.Resolve(new EntityId(5000)).Status, 0, 10_000,
                hasDigest: true, digest: digest);
            Assert.That(_menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Production));
            _menu.RequestedTick = 41;
            Assert.That(_menu.TryOrderUnitBySlot(0), Is.True);
            Assert.That(_menuSink.Commands.Count, Is.EqualTo(1));
            Assert.That(_menuSink.Commands[0].Target, Is.EqualTo(new EntityId(5000)));
        }

        [Test]
        public void LocalAuthoritativeSource_SuppliesCreditsDigestAndConstruction_WithoutNetwork()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(LocalPlayer, 12_345);
            Assert.That(
                server.SpawnUnitWithEntity(
                    new EntityId(2000),
                    LocalPlayer,
                    new CombatStats(2000, 1, 0, 1),
                    new WorldPointMm(0, 0),
                    2000,
                    false,
                    Structure,
                    BarracksBlueprint.Value).Value,
                Is.EqualTo(2000UL));
            Assert.That(server.TryRegisterProductionBuilding(2000), Is.True);
            Assert.That(
                server.Construction.TryStartExactConstruction(
                    2001UL,
                    LocalPlayer,
                    new WorldPointMm(10_000, 10_000),
                    new BuildingFootprint(2000, 2000),
                    ConstructionMethod.DozerWorker,
                    100_000,
                    0,
                    out var rejection,
                    snapCenter: false),
                Is.True, rejection.ToString());

            var source = new PlayerStateSource();
            source.ConfigureLocal(server, LocalPlayer);
            Assert.That(source.RefreshLocal(), Is.True);
            Assert.That(source.HasState, Is.True);
            Assert.That(source.IsLocal, Is.True);
            Assert.That(source.Credits, Is.EqualTo(12_345), "LocalCredits never waits for a network packet");
            Assert.That(source.TryGetDigest(new EntityId(2000), out var digest), Is.True);
            Assert.That(digest.BuildingEntityId, Is.EqualTo(2000UL));
            Assert.That(digest.QueueCount, Is.EqualTo(0), "empty registered queue is still a positive record");
            Assert.That(source.TryGetConstruction(new EntityId(2001), out var site), Is.True);
            Assert.That(site.BuildingEntityId, Is.EqualTo(2001UL));
            Assert.That(site.PresentBuilders, Is.EqualTo(0));
            Assert.That(site.IsFrozen, Is.True);
            Assert.That(site.IsPowered, Is.True);

            // RefreshLocal is zero-GC after warmup (credits path used per frame).
            source.RefreshLocal();
            Assert.That(
                () =>
                {
                    source.RefreshLocal();
                },
                Is.Not.AllocatingGCMemory());
        }

        private void SetUpFreshWorld()
        {
            _world.Reset();
            _stateView.Digests.Clear();
            _stateView.Constructions.Clear();
            _stateView.Tick = 5;
            _stateView.HasState = true;
        }

        private static Vector2 ScreenOfWorld(int xMillimetres, int zMillimetres) =>
            FixedProjector.ScreenForMetres(xMillimetres * 0.001f, zMillimetres * 0.001f);

        private sealed class TestStateView : IOwnedPlayerStateView
        {
            public TestStateView(PlayerId player)
            {
                Player = player;
            }

            public readonly Dictionary<ulong, PlayerConstructionDigestEntry> Constructions =
                new Dictionary<ulong, PlayerConstructionDigestEntry>();
            public readonly Dictionary<ulong, PlayerQueueDigestEntry> Digests =
                new Dictionary<ulong, PlayerQueueDigestEntry>();
            public bool HasState { get; set; } = true;
            public ulong Tick { get; set; } = 5;
            public bool Fresh { get; set; } = true;
            public PlayerId Player { get; }

            public bool IsFreshAt(ulong worldTick)
            {
                if (!Fresh || !HasState)
                {
                    return false;
                }

                if (worldTick <= Tick)
                {
                    return true;
                }

                if (Tick == 0)
                {
                    return worldTick <= PlayerStateSource.MaxSnapshotLagTicks;
                }

                return worldTick - Tick <= PlayerStateSource.MaxSnapshotLagTicks;
            }

            public bool TryGetDigest(EntityId entity, out PlayerQueueDigestEntry entry) =>
                Digests.TryGetValue(entity.Value, out entry);

            public bool TryGetConstruction(EntityId entity, out PlayerConstructionDigestEntry entry) =>
                Constructions.TryGetValue(entity.Value, out entry);
        }

        private sealed class FixedProjector : IUnitPointerProjector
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

        private sealed class RecordingSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();
            public void Submit(in IssuedCommand command) => Commands.Add(command);
        }

        private sealed class CapturedCommand
        {
            public GameCommandType Kind;
            public EntityId Builder;
            public EntityId Target;
        }

        private sealed class CapturingSink : IUnitCommandSink
        {
            public readonly List<CapturedCommand> Commands = new List<CapturedCommand>();

            public void Submit(in IssuedCommand command)
            {
                Commands.Add(new CapturedCommand
                {
                    Kind = command.Kind,
                    Builder = command.Builder,
                    Target = command.Target,
                });
            }
        }
    }
}
