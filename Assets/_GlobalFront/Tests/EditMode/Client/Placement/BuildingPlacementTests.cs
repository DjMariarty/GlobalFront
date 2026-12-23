using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Placement;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Reconnect;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;
using ReconnectResult = GlobalFront.Core.Reconnect.ReconnectResult;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Tests.EditMode.Client.Placement
{
    /// <summary>
    /// The building placement slice's contracts (ТЗ 6.1-B), stated as tests:
    ///
    /// <list type="number">
    /// <item><description>the grid maths the client and the server must agree on —
    /// the floor onto the 500 mm lattice and the cell centre the wire value
    /// resolves to;</description></item>
    /// <item><description>the Build submission end to end — the network channel's
    /// pre-flight gate and wire bytes, and the loopback channel reaching
    /// <c>MatchServer.TryOrderBuild</c> through the session gate;</description></item>
    /// <item><description>the placement mode — ghost snapping, validity green/red
    /// against a replicated HQ, funds and the map edge, confirming left click,
    /// right click and Escape cancels, and the HUD owning its clicks;</description></item>
    /// <item><description>the build menu — the faction's buildable rows, greyed by
    /// credits, hidden unless exactly one builder is selected.</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class BuildingPlacementTests
    {
        private const int TickSecondsFrame = 1;
        private const float ProjectorCentrePixels = 400f;

        private static readonly PlayerId LocalPlayer = new PlayerId(1);
        private static readonly SessionId TestSession =
            new SessionId(new Guid("11111111-2222-3333-4444-555555555555"));
        private static readonly MatchId TestMatch = new MatchId(98765432101234UL);
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);

        private readonly List<GameObject> _created = new List<GameObject>();

        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitSelectionController _selection;
        private RtsInputManager _input;
        private FixedGroundProjector _projector;
        private RecordingBuildSink _sink;
        private IBlueprintCatalog _catalog;
        private BuildingPlacementController _controller;
        private BuildingPlacementGhostView _ghost;
        private BuildMenuPresenter _buildMenu;
        private TacticalHudPointerBlocker _blocker;

        [SetUp]
        public void SetUp()
        {
            _pool = new UnitViewPool(Root().transform);
            _world = new ClientReplicationWorld(64);
            _selection = new UnitSelectionController(
                new UnitViewBinder(_pool, _world,
                    new UnitViewTickBuffer(64, TickSecondsFrame, UnitCatalog.Default)),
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

            var ghost = AddHarnessComponent<BuildingPlacementGhostView>("Placement Ghost");
            Assert.That(ghost.Build(), Is.True);
            _ghost = ghost;
            _controller.AttachView(_ghost);

            var menu = AddHarnessComponent<BuildMenuPresenter>("Build Menu");
            Assert.That(menu.Build(), Is.True);
            menu.Configure(_catalog, _controller);
            _buildMenu = menu;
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
            _world = null;
            _selection = null;
            _input = null;
            _projector = null;
            _sink = null;
            _catalog = null;
            _controller = null;
            _ghost = null;
            _buildMenu = null;
            _blocker = null;
        }

        // ------------------------------------------------------------ grid maths

        [TestCase(0, 0)]
        [TestCase(499, 0)]
        [TestCase(500, 1)]
        [TestCase(-1, -1)]
        [TestCase(-500, -1)]
        [TestCase(-501, -2)]
        public void SnapGrid_WorldMmToGridCell_FloorsBothSigns(int coordMm, int expectedCell)
        {
            Assert.That(SnapGrid.WorldMmToGridCell(coordMm), Is.EqualTo(expectedCell));
        }

        [Test]
        public void SnapGrid_WorldMmToGridCell_CentreMatchesServerMath()
        {
            // The centre the server resolves the wire cell to must sit inside the
            // cell the client floored the pointer into, for both signs.
            for (var cell = -3; cell <= 3; cell++)
            {
                var centreMm = cell * SnapGrid.DefaultSnapStepMm + SnapGrid.DefaultSnapStepMm / 2;
                Assert.That(SnapGrid.WorldMmToGridCell(centreMm), Is.EqualTo(cell),
                    $"centre of cell {cell} must floor back onto cell {cell}");
            }
        }

        // -------------------------------------------------------- command path

        [Test]
        public void NetworkChannel_TrySubmitBuild_RejectsWhenNotEstablished()
        {
            // A fresh endpoint on purpose: the pre-flight gate must refuse before
            // any wire byte exists.
            var channel = new NetworkCommandChannel(new ClientTransportEndpoint(new CaptureCarrier()));

            var rejection = channel.TrySubmitBuild(
                BuildHeader(LocalPlayer), new EntityId(900), BarracksBlueprint, 4, 4);

            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.SessionRejected));
        }

        [Test]
        public void NetworkChannel_TrySubmitBuild_RejectsInvalidBuilderAndBlueprint()
        {
            var endpoint = EstablishedEndpoint();
            var channel = new NetworkCommandChannel(endpoint);

            Assert.That(
                channel.TrySubmitBuild(BuildHeader(LocalPlayer), default, BarracksBlueprint, 4, 4),
                Is.EqualTo(MatchCommandRejection.InvalidPayload),
                "a build without a builder has nobody to walk to the site");
            Assert.That(
                channel.TrySubmitBuild(
                    BuildHeader(LocalPlayer), new EntityId(900), BlueprintId.None, 4, 4),
                Is.EqualTo(MatchCommandRejection.InvalidPayload),
                "a build without a blueprint places nothing");
        }

        [Test]
        public void NetworkChannel_TrySubmitBuild_EncodesAndSendsThroughEstablishedEndpoint()
        {
            var carrier = new CaptureCarrier();
            var endpoint = EstablishedEndpoint(carrier);
            var channel = new NetworkCommandChannel(endpoint);

            var rejection = channel.TrySubmitBuild(
                BuildHeader(LocalPlayer), new EntityId(900), BarracksBlueprint, 4, 5);

            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(carrier.Sent.Count, Is.EqualTo(1), "exactly one transport message");

            // The endpoint frames the command inside a transport message; the
            // command wire bytes start after the 13-byte message header.
            var decoded = CommandWireCodec.TryDecode(
                carrier.Sent[0],
                TransportProtocol.MessageHeaderSize,
                carrier.Sent[0].Length - TransportProtocol.MessageHeaderSize,
                out var command,
                out var error);
            Assert.That(decoded, Is.True, $"the sent bytes must decode: {error}");
            Assert.That(command.Header.Type, Is.EqualTo(GameCommandType.Build));
            Assert.That(command.Blueprint, Is.EqualTo(BarracksBlueprint));
            Assert.That(command.GridCellX, Is.EqualTo(4));
            Assert.That(command.GridCellZ, Is.EqualTo(5));
            Assert.That(command.SubjectEntity, Is.EqualTo(new EntityId(900)));
        }

        [Test]
        public void LocalChannel_TrySubmitBuild_ReachesTheMatchServer()
        {
            var server = new MatchServer();
            var host = new LocalMatchHost(server);
            var match = host.CreateSessionMatch(2);
            var session = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(session, match, out var player), Is.EqualTo(JoinResult.Assigned));
            Assert.That(player.IsValid, Is.True);

            // The builder comes in with the starting roster as a blueprint spec;
            // the command gate only answers once the match phase is Running.
            Assert.That(_catalog.TryGet(BuilderBlueprint.Value, out var builderDefinition), Is.True);
            var specs = new[]
            {
                new UnitSpawnSpec(
                    player, new WorldPointMm(-40_000, -40_000),
                    builderDefinition.SpeedMmPerTick,
                    autoAcquireEnemies: false,
                    unitKind: builderDefinition.LegacyKind,
                    blueprintId: BuilderBlueprint.Value),
            };
            Assert.That(
                host.TryStartSessionMatch(match, new MatchConfig(builderDefinition.Stats, specs), out var entityIds),
                Is.True);
            Assert.That(entityIds.Length, Is.EqualTo(1));
            var builder = entityIds[0];

            server.Economy.SetCredits(player, 10_000);
            var channel = new LocalCommandChannel(host, session);
            var header = new CommandHeader(
                player, sequence: 1, requestedTick: server.CurrentTick + 1, GameCommandType.Build);

            var rejection = channel.TrySubmitBuild(header, builder, BarracksBlueprint, 4, 4);

            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.None));
            // Audit finding 03: acceptance books the build; the frame starts at
            // the requested tick, not at receipt.
            Assert.That(server.Construction.Count, Is.EqualTo(0), "no frame at receipt");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "the loopback channel must land the build on the authoritative server");
        }

        // ------------------------------------------------------ placement mode

        [Test]
        public void Placement_StartAndCancel_RoundTripState()
        {
            Assert.That(_controller.IsPlacing, Is.False);

            Assert.That(StartPlacingBarracks(), Is.True);
            Assert.That(_controller.IsPlacing, Is.True);
            Assert.That(_controller.ActiveBlueprint, Is.EqualTo(BarracksBlueprint));
            Assert.That(_controller.ActiveBuilder, Is.EqualTo(new EntityId(777)));

            _controller.CancelPlacement();
            Assert.That(_controller.IsPlacing, Is.False);
            Assert.That(_ghost.IsVisible, Is.False, "the ghost leaves with the mode");
        }

        [Test]
        public void Placement_GhostFollowsPointerAndSnapsToCells()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            // 4x4 cells = 2000 mm; cell (2, 3) covers [1000..1500) x [1500..2000),
            // its centre at (1250, 1750) mm — the exact quad the server will build.
            PlacePointerAtMetres(1.2f, 1.8f);
            Frame(requestedTick: 1, credits: 10_000);

            Assert.That(_controller.CurrentGridCellX, Is.EqualTo(2));
            Assert.That(_controller.CurrentGridCellZ, Is.EqualTo(3));
            Assert.That(_ghost.IsVisible, Is.True);
            Assert.That(_ghost.QuadTransform.localPosition.x,
                Is.EqualTo(2 * 0.5f + 0.25f).Within(0.0001f));
            Assert.That(_ghost.QuadTransform.localPosition.z,
                Is.EqualTo(3 * 0.5f + 0.25f).Within(0.0001f));
            Assert.That(_ghost.QuadTransform.localScale.x,
                Is.EqualTo(4 * 0.5f).Within(0.0001f));
            Assert.That(_ghost.QuadTransform.localScale.z,
                Is.EqualTo(4 * 0.5f).Within(0.0001f));
        }

        [Test]
        public void Placement_FreeGround_IsValidAndGreen()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            PlacePointerAtMetres(-20f, -20f);
            Frame(requestedTick: 1, credits: 10_000);

            Assert.That(_controller.IsPlacementValid, Is.True);
            Assert.That(_controller.GeometryRejection, Is.EqualTo(PlacementRejection.None));
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.ValidColor));
        }

        [Test]
        public void Placement_OverlappingExistingHq_IsInvalidAndRed()
        {
            Assert.That(AddLocalHq(), Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);

            // The HQ sits at (4000, 4000) mm with a 4000 mm footprint, so its AABB
            // is [2000..6000]^2 — and cell (4, 4) centres a 2000 mm building at
            // (2250, 2250), whose AABB [1250..3250]^2 crosses it.
            PlacePointerAtMetres(2.25f, 2.25f);
            Frame(requestedTick: 1, credits: 10_000);

            Assert.That(_controller.IsPlacementValid, Is.False);
            Assert.That(
                _controller.GeometryRejection,
                Is.EqualTo(PlacementRejection.OverlapsExistingBuilding));
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.InvalidColor));
        }

        [Test]
        public void Placement_InsufficientCredits_IsInvalidAndRed()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            PlacePointerAtMetres(-20f, -20f);
            Frame(requestedTick: 1, credits: 499);

            Assert.That(_controller.IsPlacementValid, Is.False,
                "the barracks costs 500; 499 cannot build it");
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.InvalidColor));
        }

        [Test]
        public void Placement_OutOfMap_IsInvalidAndRed()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            // 210 m off origin: the footprint's far edge crosses the 200 m extent
            // the placement registry guards.
            PlacePointerAtMetres(210f, 0f);
            Frame(requestedTick: 1, credits: 10_000);

            Assert.That(_controller.IsPlacementValid, Is.False);
            Assert.That(
                _controller.GeometryRejection, Is.EqualTo(PlacementRejection.OutOfBounds));
            Assert.That(_ghost.CurrentColor, Is.EqualTo(BuildingPlacementGhostView.InvalidColor));
        }

        [Test]
        public void Placement_LeftClickConfirm_SubmitsBuildAndExitsMode()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            PlacePointerAtMetres(-20f, -20f);
            Frame(requestedTick: 1, credits: 10_000);
            ClickLeft();

            Assert.That(_sink.Commands.Count, Is.EqualTo(1), "one click, one order");
            var command = _sink.Commands[0];
            Assert.That(command.Kind, Is.EqualTo(GameCommandType.Build));
            Assert.That(command.Header.Player, Is.EqualTo(LocalPlayer));
            Assert.That(command.Header.Sequence, Is.Not.Zero);
            Assert.That(command.Blueprint, Is.EqualTo(BarracksBlueprint));
            Assert.That(command.Builder, Is.EqualTo(new EntityId(777)));
            Assert.That(command.GridCellX, Is.EqualTo(SnapGrid.WorldMmToGridCell(-20_000)));
            Assert.That(command.GridCellZ, Is.EqualTo(SnapGrid.WorldMmToGridCell(-20_000)));
            Assert.That(_controller.IsPlacing, Is.False, "the mode ends on the confirm");
            Assert.That(_ghost.IsVisible, Is.False);
        }

        [Test]
        public void Placement_ClickOverHud_IsIgnored()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            PlacePointerAtMetres(-20f, -20f);
            Frame(requestedTick: 1, credits: 10_000);

            // A panel over the pointer: the battlefield click belongs to it.
            var pointer = _input.MousePosition;
            _blocker.AddScreenRect(new Rect(pointer.x - 50f, pointer.y - 50f, 100f, 100f));
            ClickLeft();

            Assert.That(_sink.Commands, Is.Empty, "the HUD owns the click");
            Assert.That(_controller.IsPlacing, Is.True, "the mode survives a HUD click");
        }

        [Test]
        public void Placement_RightClickCancels()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            _input.SetMockMouseButton(1, down: false, pressed: false, up: true);
            Frame(requestedTick: 1, credits: 10_000);
            _input.ResetMockInputs();

            Assert.That(_controller.IsPlacing, Is.False);
            Assert.That(_sink.Commands, Is.Empty, "a cancel places nothing");
        }

        [Test]
        public void Placement_EscapeCancels()
        {
            Assert.That(StartPlacingBarracks(), Is.True);

            _input.SetMockCancelRequested(true);
            Frame(requestedTick: 1, credits: 10_000);
            _input.ResetMockInputs();

            Assert.That(_controller.IsPlacing, Is.False);
        }

        [Test]
        public void Placement_PlacingFrames_AreZeroGC()
        {
            Assert.That(AddLocalHq(), Is.EqualTo(ClientWorldApplyResult.Ok));
            Assert.That(StartPlacingBarracks(), Is.True);
            PlacePointerAtMetres(-20f, -20f);
            Frame(requestedTick: 1, credits: 10_000);

            // Statement-bodied lambda on purpose: a value-returning one binds the
            // generic Assert.That<T> overload and NUnit throws at runtime.
            Assert.That(
                () => { Frame(requestedTick: 2, credits: 10_000); },
                Is.Not.AllocatingGCMemory(),
                "OD-24: a steady placing frame — pointer snap, validity scan, ghost — allocates nothing");
        }

        // ------------------------------------------------------------ build menu

        [Test]
        public void BuildMenu_ShowsFactionBuildablesForSingleBuilder()
        {
            Assert.That(AddLocalBuilder(), Is.EqualTo(ClientWorldApplyResult.Ok));
            _selection.AddSelected(new EntityId(2), 0);

            var blueprint = BlueprintForBuilderInWorld();
            _buildMenu.Sync(true, new EntityId(2), blueprint.DeduceFaction(), credits: 10_000);

            Assert.That(_buildMenu.IsVisible, Is.True);
            Assert.That(_buildMenu.EntryCount, Is.GreaterThan(0));
            // Supply first, then buildings ascending: the USA row starts with the
            // supply centre, then command center, power plant, barracks...
            Assert.That(_buildMenu.GetEntry(0).Id.Value, Is.EqualTo(112));
            Assert.That(_buildMenu.GetSlotLabel(0).text, Does.Contain("$1500"));
            Assert.That(_buildMenu.GetSlotButton(0).interactable, Is.True);

            // The cheapest buildable is 400 (GLA barracks); for the USA row the
            // cheapest is the barracks at 500, so 200 credits grey everything out.
            _buildMenu.Sync(true, new EntityId(2), blueprint.DeduceFaction(), credits: 200);
            Assert.That(_buildMenu.GetSlotButton(0).interactable, Is.False,
                "credits below the cost grey the button out");

            // Review follow-up 3B-2 P2: a greyed button must not start
            // unavailable placement; restoring credits re-enables the click.
            _buildMenu.GetSlotButton(0).onClick.Invoke();
            Assert.That(_controller.IsPlacing, Is.False,
                "insufficient credits must not start placement through the click path");

            _buildMenu.Sync(true, new EntityId(2), blueprint.DeduceFaction(), credits: 10_000);
            Assert.That(_buildMenu.GetSlotButton(0).interactable, Is.True);
            _buildMenu.GetSlotButton(0).onClick.Invoke();
            Assert.That(_controller.IsPlacing, Is.True);
            Assert.That(_controller.ActiveBlueprint.Value, Is.EqualTo(112));
        }

        [Test]
        public void BuildMenu_HidesWithoutSingleBuilderSelection()
        {
            _buildMenu.Sync(false, default, FactionId.USA, credits: 10_000);
            Assert.That(_buildMenu.IsVisible, Is.False);

            Assert.That(AddLocalBuilder(), Is.EqualTo(ClientWorldApplyResult.Ok));
            _selection.AddSelected(new EntityId(2), 0);
            var blueprint = BlueprintForBuilderInWorld();
            _buildMenu.Sync(true, new EntityId(2), blueprint.DeduceFaction(), credits: 10_000);
            Assert.That(_buildMenu.IsVisible, Is.True);

            // Placement started through any path hides the row: the pointer belongs
            // to the ghost now. A building blueprint — the mode fail-closes on the
            // builder's own zero footprint.
            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var definition), Is.True);
            _controller.StartPlacement(new EntityId(2), BarracksBlueprint, definition);
            _buildMenu.Sync(true, new EntityId(2), blueprint.DeduceFaction(), credits: 10_000);
            Assert.That(_buildMenu.IsVisible, Is.False);
        }

        // ---------------------------------------------------------------- helpers

        private GameObject Root()
        {
            var root = new GameObject("BuildingPlacementTests_Root");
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

        private static CommandHeader BuildHeader(PlayerId player) =>
            new CommandHeader(player, sequence: 1, requestedTick: 1, GameCommandType.Build);

        private bool StartPlacingBarracks()
        {
            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var definition), Is.True);
            return _controller.StartPlacement(new EntityId(777), BarracksBlueprint, definition);
        }

        private ClientWorldApplyResult AddLocalHq()
        {
            return _world.ApplyAdd(new DeltaAddRecord(
                new EntityId(1), LocalPlayer, new WorldPointMm(4000, 4000), 4000,
                false, default, default, false,
                UnitKinds.BaseStructure, new BlueprintId(110)));
        }

        private ClientWorldApplyResult AddLocalBuilder()
        {
            return _world.ApplyAdd(new DeltaAddRecord(
                new EntityId(2), LocalPlayer, new WorldPointMm(-40_000, -40_000), 600,
                false, default, default, false,
                UnitKinds.Tank, BuilderBlueprint));
        }

        private BlueprintId BlueprintForBuilderInWorld()
        {
            Assert.That(_world.TryGet(new EntityId(2), out var state), Is.True);
            return state.Blueprint;
        }

        private void PlacePointerAtMetres(float xMetres, float zMetres) =>
            _input.SetMockMousePosition(_projector.ScreenForWorld(new Vector3(xMetres, 0f, zMetres)));

        private void Frame(ulong requestedTick, int credits) =>
            _controller.ManualUpdate(requestedTick, credits);

        private void ClickLeft()
        {
            _input.SetMockMouseButton(0, down: false, pressed: false, up: true);
            Frame(requestedTick: 1, credits: 10_000);
            _input.ResetMockInputs();
        }

        private ClientTransportEndpoint EstablishedEndpoint(CaptureCarrier carrier = null)
        {
            carrier ??= new CaptureCarrier();
            var endpoint = new ClientTransportEndpoint(carrier);
            var assignedPlayer = new PlayerId(2);
            var response = new ReconnectResponse(
                ReconnectResult.Accepted,
                assignedPlayer,
                TestMatch,
                serverTick: 700UL,
                activeKeyframeSeq: 3);
            var buffer = new byte[ReconnectWireCodec.ResponseSizeBytes];
            Assert.That(
                ReconnectWireCodec.TryEncodeResponse(in response, buffer, out var written), Is.True);
            carrier.EnqueueRaw(buffer);
            endpoint.Pump(0);
            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            return endpoint;
        }

        /// <summary>
        /// A screen-to-ground mapping the tests control: one pixel per metre around
        /// a fixed centre, always hitting Y = 0. The same shape the benchmark
        /// suite's SliceProjector keeps, small enough to assert exact cells with.
        /// </summary>
        private sealed class FixedGroundProjector : IUnitPointerProjector
        {
            public Vector2 ScreenSizePixels => new Vector2(800f, 800f);

            public bool TryGetGroundPoint(Vector2 screenPixels, out Vector3 groundWorld)
            {
                groundWorld = new Vector3(
                    screenPixels.x - ProjectorCentrePixels,
                    UnitPickMath.GroundHeightMetres,
                    screenPixels.y - ProjectorCentrePixels);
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

        /// <summary>
        /// A carrier that delivers what the test enqueues and captures what the
        /// endpoint sends. <see cref="NetworkCommandChannel"/> tests reach
        /// Established through the reconnect response — the one wire path a bare
        /// endpoint accepts without a full handshake — exactly as the reconnect
        /// wiring suite does.
        /// </summary>
        private sealed class CaptureCarrier : INetworkCarrier
        {
            private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();

            public readonly List<byte[]> Sent = new List<byte[]>();

            public TransportMetrics Metrics { get; } = new TransportMetrics();

            public ITransportClock Clock { get; } = new SystemTransportClock();

            public int EventQueueDepth => _events.Count;

            public void StartServer()
            {
            }

            public int ConnectToServer(string host, int port) => 1;

            public bool Send(
                int connectionId,
                TransportChannel channel,
                byte[] data,
                int offset,
                int length)
            {
                var copy = new byte[length];
                Array.Copy(data, offset, copy, 0, length);
                Sent.Add(copy);
                return true;
            }

            public void CloseConnection(int connectionId, TransportDisconnectReason reason)
            {
            }

            public void AssignSessionToken(int connectionId, ulong token)
            {
            }

            public void Shutdown(TransportDisconnectReason reason)
            {
            }

            public void Pump(long nowMs)
            {
            }

            public bool TryDequeueEvent(out TransportEvent transportEvent)
            {
                if (_events.Count == 0)
                {
                    transportEvent = default;
                    return false;
                }

                transportEvent = _events.Dequeue();
                return true;
            }

            public void ReturnEventBuffer(byte[] buffer)
            {
            }

            public void Dispose()
            {
            }

            public void EnqueueRaw(byte[] data)
            {
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Message,
                    ConnectionId = 1,
                    Channel = TransportChannel.Control,
                    Data = data,
                    Length = data.Length,
                });
            }
        }
    }
}
