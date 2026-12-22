using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Tests.EditMode.Client
{
    /// <summary>
    /// The playable slice's closing contracts (ТЗ 6.1-D), stated as tests:
    ///
    /// <list type="number">
    /// <item><description>the loopback runner provisions the real RTS starting
    /// base — faction HQ, builder, $10,000 — the same roster a networked client
    /// is provisioned with;</description></item>
    /// <item><description>the full loop closes through the client's own command
    /// path: select the builder, raise a barracks on the 500 mm grid, wait out the
    /// construction, select the barracks, order an infantry unit, cancel it, order
    /// it again and watch it spawn;</description></item>
    /// <item><description>the live-click infrastructure exists: the event system
    /// is guaranteed and every interactive canvas carries a raycaster;</description></item>
    /// <item><description>the hotkey decision methods start placement and order
    /// units by slot, exactly as digits 1..4 would.</description></item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class PlayableSliceE2ETests
    {
        private static readonly PlayerId LocalPlayerId = new PlayerId(1);
        private static readonly BlueprintId HqBlueprint = new BlueprintId(110);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);
        private static readonly BlueprintId FactoryBlueprint = new BlueprintId(114);
        private static readonly BlueprintId RangerBlueprint = new BlueprintId(100);

        private readonly List<GameObject> _created = new List<GameObject>();
        private readonly List<TacticalVerticalSliceRunner> _runners = new List<TacticalVerticalSliceRunner>();

        private IBlueprintCatalog _catalog;

        [SetUp]
        public void SetUp()
        {
            _catalog = DefaultBlueprintCatalog.Create();
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var runner in _runners)
            {
                if (runner != null)
                {
                    runner.Shutdown();
                }
            }

            _runners.Clear();

            for (var index = 0; index < _created.Count; index++)
            {
                if (_created[index] != null)
                {
                    Object.DestroyImmediate(_created[index]);
                }
            }

            _created.Clear();
            _catalog = null;
        }

        [Test]
        public void PlayableSlice_RtsStartingBaseLoopback_ProvisionsHqBuilderAndTenThousandCredits()
        {
            var runner = CreatePlayableSlice();

            // The client world sees the provisioned roster through the baseline.
            var (hqEntity, _) = FindLocalUnit(runner, HqBlueprint);
            var (builderEntity, _) = FindLocalUnit(runner, BuilderBlueprint);
            Assert.That(hqEntity.IsValid && builderEntity.IsValid, Is.True);

            var hq = GetWorldState(runner, hqEntity);
            Assert.That(hq.UnitKind, Is.EqualTo(UnitKinds.BaseStructure));
            Assert.That(hq.Position, Is.EqualTo(new WorldPointMm(-60_000, 0)),
                "skirmish slot 0 sits on the west base point");
            Assert.That(hq.Health, Is.EqualTo(MaximumHealthOf(hq.Blueprint)),
                "the HQ is provisioned completed");

            var builder = GetWorldState(runner, builderEntity);
            Assert.That(builder.Position, Is.EqualTo(new WorldPointMm(-55_000, 0)),
                "the builder stands one BuilderOffset toward the map centre");

            Assert.That(
                runner.Host.Server.Economy.GetCredits(runner.LocalPlayer),
                Is.EqualTo(DedicatedServerRunner.DefaultStartingCredits));
            Assert.That(
                runner.Host.Server.Placement.IsPointOccupied(new WorldPointMm(-60_000, 0)), Is.True);
        }

        [Test]
        public void PlayableSlice_E2E_BuildProduceCancelReproduce_LoopCloses()
        {
            var runner = CreatePlayableSlice();
            var server = runner.Host.Server;
            var tick = runner.CurrentTick + 1ul;
            Assert.That(_catalog.TryGet(RangerBlueprint.Value, out var ranger), Is.True);
            Assert.That(_catalog.TryGet(BarracksBlueprint.Value, out var barracks), Is.True);

            // Select the builder and raise a barracks next to it.
            var (builderEntity, builderSlot) = FindLocalUnit(runner, BuilderBlueprint);
            runner.Selection.AddSelected(builderEntity, builderSlot);
            Assert.That(
                runner.Selection.TryIssueBuild(
                    builderEntity, BarracksBlueprint, gridCellX: -100, gridCellZ: 0, tick, runner.CommandSink),
                Is.True);

            // Audit finding 03: the build is accepted into the schedule and
            // executes at the requested tick — advance one tick to materialize
            // the frame before reading its effects.
            server.ExecuteTicks(1);
            var siteEntityId = server.Construction.GetAt(0).BuildingEntityId;
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var centre = new WorldPointMm(-100 * 500 + 250, 0 * 500 + 250);
            Assert.That(server.Placement.IsPointOccupied(centre), Is.True);
            var creditsAfterBuild = server.Economy.GetCredits(runner.LocalPlayer);
            Assert.That(creditsAfterBuild, Is.EqualTo(10_000 - barracks.Cost));

            // The builder stands within the work radius, so the frame completes
            // after its blueprint's tick budget. All completion asserts read the
            // SERVER: the client world only refreshes when its replication is
            // pumped, and this test ticks the server directly. The frame's entity
            // id survives completion — it is the completed building's id.
            server.ExecuteTicks((int)barracks.BuildTimeTicks);
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the site completed");
            var barracksEntity = new EntityId(siteEntityId);
            Assert.That(FindServerSnapshot(server, barracksEntity).CurrentHealth,
                Is.EqualTo(MaximumHealthOf(BarracksBlueprint)),
                "completion replaces the frame's health with the full stat block");

            // Order an infantry unit from the completed barracks — explicit args,
            // exactly what the production menu's hotkey path issues.
            tick = runner.CurrentTick + 1ul;
            Assert.That(
                runner.Selection.TryIssueProduce(barracksEntity, RangerBlueprint, tick, runner.CommandSink),
                Is.True);
            // Audit finding 03: the produce executes at the requested tick.
            server.ExecuteTicks(1);
            Assert.That(server.Economy.GetCredits(runner.LocalPlayer),
                Is.EqualTo(10_000 - barracks.Cost - ranger.Cost));
            Assert.That(
                server.Production.TryGetBuildingState(barracksEntity.Value, out var queued), Is.True);
            Assert.That(queued.QueueCount, Is.EqualTo(1), "the order sits in the factory's queue");

            // Cancel the head slot — full refund.
            tick = runner.CurrentTick + 1ul;
            Assert.That(
                runner.Selection.TryIssueCancel(barracksEntity, 0, tick, runner.CommandSink), Is.True);
            // Audit finding 03: the cancel executes at the requested tick.
            server.ExecuteTicks(1);
            Assert.That(server.Economy.GetCredits(runner.LocalPlayer),
                Is.EqualTo(10_000 - barracks.Cost), "the production cancel refunds in full");
            Assert.That(
                server.Production.TryGetBuildingState(barracksEntity.Value, out var cancelled), Is.True);
            Assert.That(cancelled.QueueCount, Is.EqualTo(0));

            // Order the unit again and let the queue run out — the Ranger spawns.
            tick = runner.CurrentTick + 1ul;
            Assert.That(
                runner.Selection.TryIssueProduce(barracksEntity, RangerBlueprint, tick, runner.CommandSink),
                Is.True);
            server.ExecuteTicks((int)ranger.BuildTimeTicks);

            Assert.That(CountServerUnitsOfBlueprint(server, RangerBlueprint, runner.LocalPlayer),
                Is.EqualTo(1), "the produced Ranger stands in the world");
        }

        [Test]
        public void HudCanvases_CarryGraphicRaycasters_AndRunnerGuaranteesAnEventSystem()
        {
            var runner = CreatePlayableSlice();

            // EventSystem.current is not assigned for edit-mode-created systems, so
            // the guarantee is asserted by type; in play mode the module's OnEnable
            // makes it current, which is the path the live click needs.
            Assert.That(Object.FindAnyObjectByType<EventSystem>(), Is.Not.Null,
                "the runner guarantees the uGUI event system its buttons depend on");
            Assert.That(
                Object.FindAnyObjectByType<EventSystem>()
                    .GetComponent<UnityEngine.InputSystem.UI.InputSystemUIInputModule>(),
                Is.Not.Null,
                "the module must be the Input System one — the project has no legacy input");

            Assert.That(runner.PermanentHud.GetComponentInChildren<GraphicRaycaster>(), Is.Not.Null,
                "the permanent canvas hosts the Stop button");
            Assert.That(runner.ResourceHud.GetComponentInChildren<GraphicRaycaster>(), Is.Not.Null);
            Assert.That(runner.BuildMenu.GetComponentInChildren<GraphicRaycaster>(), Is.Not.Null);
            Assert.That(runner.ProductionMenu.GetComponentInChildren<GraphicRaycaster>(), Is.Not.Null);
        }

        [Test]
        public void BuildMenu_TryStartPlacementBySlot_StartsTheGhost()
        {
            var runner = CreatePlayableSlice();
            var (builderEntity, builderSlot) = FindLocalUnit(runner, BuilderBlueprint);
            runner.Selection.AddSelected(builderEntity, builderSlot);

            // One presentation frame syncs the build menu with the selection.
            runner.StepPresentationFrame(0.016f, 1.0);
            Assert.That(runner.BuildMenu.IsVisible, Is.True);
            Assert.That(runner.BuildMenu.EntryCount, Is.GreaterThan(0));

            var expected = runner.BuildMenu.GetEntry(0);
            Assert.That(runner.BuildMenu.TryStartPlacementBySlot(0), Is.True);
            Assert.That(runner.PlacementController.IsPlacing, Is.True);
            Assert.That(runner.PlacementController.ActiveBlueprint, Is.EqualTo(expected.Id));
            Assert.That(runner.PlacementController.ActiveBuilder, Is.EqualTo(builderEntity));
        }

        [Test]
        public void ProductionMenu_TryOrderUnitBySlot_IssuesProduceThroughTheSink()
        {
            // A standalone presenter against a recording sink: the hotkey decision
            // method must issue exactly what the button click would.
            var sink = new RecordingCommandSink();
            var world = new ClientReplicationWorld(16);
            var selection = new UnitSelectionController(
                new UnitViewBinder(new UnitViewPool(Root().transform), world,
                    new UnitViewTickBuffer(16, 1, UnitCatalog.Default)),
                world,
                LocalPlayerId);
            var menu = AddHarnessComponent<ProductionMenuPresenter>("Production Menu");
            Assert.That(menu.Build(), Is.True);
            menu.Configure(_catalog, selection, sink);

            menu.Sync(true, new EntityId(77), FactoryBlueprint,
                OwnedBuildingStatus.Operational, progressMilli: 0, credits: 10_000,
                hasDigest: false, digest: default);
            menu.RequestedTick = 5;

            Assert.That(menu.TryOrderUnitBySlot(0), Is.True);
            Assert.That(sink.Commands.Count, Is.EqualTo(1));
            var command = sink.Commands[0];
            Assert.That(command.Kind, Is.EqualTo(GameCommandType.Produce));
            Assert.That(command.Target, Is.EqualTo(new EntityId(77)));
            Assert.That(command.Blueprint, Is.EqualTo(menu.GetEntry(0).Id));
        }

        [Test]
        public void PlayableSlice_BootstrapDedicatedPath_PhantomOpponentStartsRtsRoster()
        {
            // The live-click path the menu drives: a real dedicated client plus a
            // phantom opponent session. This is the regression that bit the first
            // manual playtest: the server's auto-start keys on transport
            // handshakes, the phantom never rides one, so no match started at all —
            // empty map, zero credits. The bootstrap must start the RTS roster
            // manually, and the roster must reach the client world.
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var serverAddress = pipe.CreateEndpoint();
            var serverCarrier = OwnDatagramCarrier.CreateServer(pipe, serverAddress, clock);

            var serverObject = new GameObject("PlayableSliceE2ETests_Server");
            _created.Add(serverObject);
            var serverRunner = serverObject.AddComponent<DedicatedServerRunner>();
            serverRunner.RosterMode = MatchRosterMode.RtsStartingBase;
            serverRunner.Initialize(serverCarrier, clock);

            var client = new RemoteSliceSession(
                OwnDatagramCarrier.CreateClient(pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);
            try
            {
                client.Connect("virtual", 0);
                Assert.That(
                    PumpUntil(serverRunner, pipe, clock, () => client.IsConnected,
                        "the client must reach the server", client), Is.True);

                var host = serverRunner.Host;
                var opponentSession = host.CreateSession(host.CreateConnectionHandle());
                Assert.That(
                    host.TryJoinMatch(opponentSession, serverRunner.Match, out var opponent),
                    Is.EqualTo(JoinResult.Assigned));

                var local = client.Endpoint.Player;
                Assert.That(local.IsValid, Is.True);
                Assert.That(
                    host.TryStartSessionMatch(
                        serverRunner.Match,
                        DedicatedServerRunner.BuildRtsStartingRoster(
                            new[] { local, opponent }, factions: null, MatchTopologyMode.Skirmish1v1),
                        out _),
                    Is.True);

                Assert.That(
                    PumpUntil(
                        serverRunner, pipe, clock,
                        () => serverRunner.IsMatchActive &&
                              serverRunner.Host.UnitCount == 4 &&
                              client.World.LiveCount == 2,
                        "the RTS roster must provision and replicate own units to the client",
                        client), Is.True);

                var snapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
                serverRunner.Host.CopySnapshots(snapshots);
                Assert.That(
                    FindSnapshot(snapshots, LocalPlayerId, HqBlueprint.Value).Position,
                    Is.EqualTo(new WorldPointMm(-60_000, 0)));
                Assert.That(
                    FindSnapshot(snapshots, LocalPlayerId, BuilderBlueprint.Value).Position,
                    Is.EqualTo(new WorldPointMm(-55_000, 0)));
                Assert.That(
                    serverRunner.Host.Server.Economy.GetCredits(LocalPlayerId),
                    Is.EqualTo(DedicatedServerRunner.DefaultStartingCredits));

                // The player's own HQ must be in the client's world — the thing the
                // empty-map report was about. Two units, not four: Fog of War hides
                // the opponent's base until contact.
                var (hqEntity, _) = FindUnitInWorld(client.World, LocalPlayerId, HqBlueprint);
                Assert.That(hqEntity.IsValid, Is.True);
            }
            finally
            {
                client.Dispose();
                serverRunner.Shutdown();
            }
        }

        [Test]
        public void PlayableSlice_PlacementCancelsWhenTheSelectionChanges()
        {
            // The live-playtest trap: the ghost follows the mouse, and a left click
            // anywhere on open ground CONFIRMS the building. The mode therefore
            // belongs to the builder that started it — selecting something else
            // ends it before a stray click can spend money.
            var runner = CreatePlayableSlice();
            var (builderEntity, builderSlot) = FindLocalUnit(runner, BuilderBlueprint);
            runner.Selection.AddSelected(builderEntity, builderSlot);
            runner.StepPresentationFrame(0.016f, 1.0);

            Assert.That(runner.BuildMenu.TryStartPlacementBySlot(0), Is.True);
            Assert.That(runner.PlacementController.IsPlacing, Is.True);

            var (hqEntity, hqSlot) = FindLocalUnit(runner, HqBlueprint);
            runner.Selection.ClearSelection();
            runner.Selection.AddSelected(hqEntity, hqSlot);
            runner.StepPresentationFrame(0.016f, 2.0);

            Assert.That(runner.PlacementController.IsPlacing, Is.False,
                "selecting a different unit ends the placement mode");
            Assert.That(runner.BuildMenu.IsVisible, Is.False,
                "the HQ is not a builder, so the build menu hides with the mode");
        }

        [Test]
        public void PlayableSlice_DedicatedPath_BuildOrderReplicatesTheSiteToTheClient()
        {
            // The full dedicated-path loop the live playtest drives: the client's
            // own selection issues a Build over the network channel, the server
            // raises the construction frame, and the frame must REPLICATE back —
            // the second live-playtest report said the placed building never
            // appeared, so the site's journey to the client world is asserted here
            // end to end.
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var serverAddress = pipe.CreateEndpoint();
            var serverCarrier = OwnDatagramCarrier.CreateServer(pipe, serverAddress, clock);

            var serverObject = new GameObject("PlayableSliceE2ETests_Server");
            _created.Add(serverObject);
            var serverRunner = serverObject.AddComponent<DedicatedServerRunner>();
            serverRunner.RosterMode = MatchRosterMode.RtsStartingBase;
            serverRunner.Initialize(serverCarrier, clock);

            var client = new RemoteSliceSession(
                OwnDatagramCarrier.CreateClient(pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);
            var clientObject = new GameObject("PlayableSliceE2ETests_Client");
            _created.Add(clientObject);
            var clientRunner = clientObject.AddComponent<TacticalVerticalSliceRunner>();
            try
            {
                client.Connect("virtual", 0);
                clientRunner.InitializeDedicatedClient(client, createVisuals: false, autoStartRealTime: false);

                Assert.That(
                    PumpUntil(serverRunner, pipe, clock, () => client.IsConnected,
                        "the client must reach the server", client, client.Bridge), Is.True);

                var host = serverRunner.Host;
                var opponentSession = host.CreateSession(host.CreateConnectionHandle());
                Assert.That(
                    host.TryJoinMatch(opponentSession, serverRunner.Match, out var opponent),
                    Is.EqualTo(JoinResult.Assigned));
                Assert.That(
                    host.TryStartSessionMatch(
                        serverRunner.Match,
                        DedicatedServerRunner.BuildRtsStartingRoster(
                            new[] { client.Endpoint.Player, opponent }, factions: null,
                            MatchTopologyMode.Skirmish1v1),
                        out _),
                    Is.True);

                Assert.That(
                    PumpUntil(
                        serverRunner, pipe, clock,
                        () => serverRunner.IsMatchActive &&
                              serverRunner.Host.UnitCount == 4 &&
                              client.World.LiveCount == 2 &&
                              clientRunner.CurrentTick > 0,
                        "the RTS roster must provision and replicate own units to the client",
                        client, client.Bridge), Is.True);

                // Select the builder in the CLIENT's world and order the barracks
                // through the client's own sink (NetworkCommandChannel underneath).
                var (builderEntity, builderSlot) = FindUnitInWorld(
                    client.World, client.Endpoint.Player, BuilderBlueprint);
                Assert.That(builderEntity.IsValid, Is.True);
                clientRunner.Selection.AddSelected(builderEntity, builderSlot);

                var buildTick = clientRunner.CurrentTick + 1ul + 20ul;
                Assert.That(
                    clientRunner.Selection.TryIssueBuild(
                        builderEntity, BarracksBlueprint, -100, 0, buildTick, clientRunner.CommandSink),
                    Is.True);

                Assert.That(
                    PumpUntil(
                        serverRunner, pipe, clock,
                        () => serverRunner.Host.Server.Construction.Count == 1 &&
                              FindUnitInWorld(client.World, client.Endpoint.Player, BarracksBlueprint)
                                  .entity.IsValid,
                        "the ordered barracks frame must exist on the server AND replicate to the client",
                        client, client.Bridge), Is.True);

                var siteEntityId = serverRunner.Host.Server.Construction.GetAt(0).BuildingEntityId;
                Assert.That(
                    FindServerSnapshot(serverRunner.Host.Server, new EntityId(siteEntityId)).BlueprintId,
                    Is.EqualTo(BarracksBlueprint.Value));
            }
            finally
            {
                client.Dispose();
                serverRunner.Shutdown();
            }
        }

        [Test]
        public void PlayableSlice_DedicatedClientWarmsBuildableKindsFromTheRosterMode()
        {
            // The live-playtest regression (ТЗ 6.1-D): the bootstrap warmed the
            // client's view pool while the runner still reported PrototypeArmies,
            // so the warm-up floor that covers buildable kinds never ran, the pool
            // owned zero views of unit kind 5 (Supply Center), and the first depot
            // the player placed was refused and stayed un-presented. The roster
            // mode therefore has to reach the runner BEFORE its interface — and
            // the pool warm-up inside it — is built.
            //
            // The default mode is asserted first, because the guard is only worth
            // having if it is load-bearing: a client that plans as a prototype army
            // must NOT own views for a kind its starting roster never carried. That
            // pool logs one refusal; it is the warning this test exists to keep out
            // of an RTS match.
            var prototyping = GlobalFrontRuntimeBootstrap.ActivateDedicatedClient(
                "127.0.0.1", 7777, createVisuals: false);
            _runners.Add(prototyping);
            Assert.That(prototyping.RosterMode, Is.EqualTo(MatchRosterMode.PrototypeArmies),
                "the activation's default must stay the legacy prototype roster");
            Assert.That(
                prototyping.ViewPool.TryAcquire(UnitKinds.SupplyCenter, out _), Is.False,
                "a prototype-army client has no reason to warm RTS building views");

            // Re-arming replaces the previous slice, exactly as the menu path does.
            var runner = GlobalFrontRuntimeBootstrap.ActivateDedicatedClient(
                "127.0.0.1", 7777, createVisuals: false, rosterMode: MatchRosterMode.RtsStartingBase);
            _runners.Add(runner);
            Assert.That(runner.RosterMode, Is.EqualTo(MatchRosterMode.RtsStartingBase),
                "the activation must hand the roster mode to the runner, not only to the server");

            // Supply Center and Harvester are the archetypes the starting base
            // never carries: one is raised from the build menu, the other produced.
            var buildableKinds = new[] { UnitKinds.SupplyCenter, UnitKinds.Harvester };
            for (var index = 0; index < buildableKinds.Length; index++)
            {
                var kind = buildableKinds[index];
                Assert.That(
                    runner.ViewPool.TryAcquire(kind, out var view), Is.True,
                    $"unit kind {kind} must have a warmed view before the first baseline arrives");
                Assert.That(view, Is.Not.Null);
                Assert.That(runner.ViewPool.Release(view), Is.True);
            }
        }

        // ---------------------------------------------------------------- helpers

        private GameObject Root()
        {
            var root = new GameObject("PlayableSliceE2ETests_Root");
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

        private TacticalVerticalSliceRunner CreatePlayableSlice()
        {
            var root = new GameObject("PlayableSliceE2ETests_Slice");
            _created.Add(root);
            var runner = root.AddComponent<TacticalVerticalSliceRunner>();
            runner.RosterMode = MatchRosterMode.RtsStartingBase;
            runner.Initialize(4, createVisuals: false, autoStartRealTime: false);
            _runners.Add(runner);
            return runner;
        }

        private (EntityId entity, int slot) FindLocalUnit(
            TacticalVerticalSliceRunner runner, BlueprintId blueprint) =>
            FindUnitInWorld(runner.World, runner.LocalPlayer, blueprint);

        private (EntityId entity, int slot) FindUnitInWorld(
            ClientReplicationWorld world, PlayerId owner, BlueprintId blueprint)
        {
            for (var slot = 0; slot < world.Capacity; slot++)
            {
                if (!world.TryGetSlotState(slot, out var state) ||
                    state.Owner != owner ||
                    state.Blueprint != blueprint)
                {
                    continue;
                }

                return (state.Entity, slot);
            }

            return (default, -1);
        }

        private static bool PumpUntil(
            DedicatedServerRunner serverRunner,
            VirtualNetworkPipe pipe,
            VirtualTransportClock clock,
            Func<bool> condition,
            string message,
            RemoteSliceSession session,
            ClientTransportReplicationBridge clientBridge = null)
        {
            for (var elapsed = 0; elapsed < 15_000 && !condition(); elapsed += 10)
            {
                pipe.Advance(10);
                clock.Advance(10);
                serverRunner.Update();
                session?.Pump(clock.NowMs);
                clientBridge?.Pump(clock.NowMs);
            }

            if (!condition())
            {
                Assert.Fail(message + $" (state: active={serverRunner.IsMatchActive} " +
                    $"units={serverRunner.Host?.UnitCount.ToString() ?? "n/a"} " +
                    $"clientUnits={session?.World.LiveCount.ToString() ?? "n/a"})");
                return false;
            }

            return true;
        }

        private static ServerUnitSnapshot FindServerSnapshot(MatchServer server, EntityId entity)
        {
            var snapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
            var count = server.CopySnapshots(snapshots);
            for (var index = 0; index < count; index++)
            {
                if (snapshots[index].Entity == entity)
                {
                    return snapshots[index];
                }
            }

            Assert.Fail($"no server snapshot for entity {entity.Value}");
            return default;
        }

        private static ServerUnitSnapshot FindSnapshot(
            ServerUnitSnapshot[] snapshots, PlayerId owner, ushort blueprintId)
        {
            for (var index = 0; index < snapshots.Length; index++)
            {
                if (snapshots[index].Owner == owner &&
                    snapshots[index].BlueprintId == blueprintId)
                {
                    return snapshots[index];
                }
            }

            Assert.Fail($"no unit with blueprint {blueprintId} belongs to player {owner.Value}");
            return default;
        }

        private ClientUnitState GetWorldState(TacticalVerticalSliceRunner runner, EntityId entity)
        {
            Assert.That(runner.World.TryGet(entity, out var state), Is.True,
                $"entity {entity.Value} must be replicated to the client world");
            return state;
        }

        private int MaximumHealthOf(BlueprintId blueprint)
        {
            Assert.That(_catalog.TryGet(blueprint.Value, out var definition), Is.True);
            return definition.Stats.MaximumHealth;
        }

        private static int CountServerUnitsOfBlueprint(
            MatchServer server, BlueprintId blueprint, PlayerId owner)
        {
            var snapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
            var count = server.CopySnapshots(snapshots);
            var matched = 0;
            for (var index = 0; index < count; index++)
            {
                if (snapshots[index].BlueprintId == blueprint.Value && snapshots[index].Owner == owner)
                {
                    matched++;
                }
            }

            return matched;
        }

        private sealed class RecordingCommandSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();

            public void Submit(in IssuedCommand command) => Commands.Add(command);
        }
    }
}
