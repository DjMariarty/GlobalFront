using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.Presentation
{
    /// <summary>
    /// Audit subpackage 3B-2 — HQ production status and menu transitions,
    /// procedural client dock visual with local authoritative state, dedicated
    /// client dock sync, and server/client balance equality after a fresh
    /// private snapshot.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket3B2RtsClientTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private readonly List<GameObject> _created = new List<GameObject>();
        private readonly List<TacticalVerticalSliceRunner> _runners =
            new List<TacticalVerticalSliceRunner>();

        [TearDown]
        public void TearDown()
        {
            for (var index = 0; index < _runners.Count; index++)
            {
                if (_runners[index] != null)
                {
                    _runners[index].Shutdown();
                    Object.DestroyImmediate(_runners[index].gameObject);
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
        }

        // ------------------------------------------------------------------
        // 1 — HQ status through OwnedBuildingStateSource / ProductionMenuPresenter
        // ------------------------------------------------------------------

        [Test]
        public void HqStatus_OperationalDamagedFrameCancelledDeadStaleAndQueueEmpty()
        {
            var config = DedicatedServerRunner.BuildRtsStartingRoster(
                new[] { PlayerOne, PlayerTwo },
                new[] { FactionId.USA, FactionId.USA },
                MatchTopologyMode.Skirmish1v1,
                DedicatedServerRunner.DefaultStartingCredits);
            var server = new MatchServer();
            var entityIds = server.InitializeMatch(config);
            var hq = entityIds[0];
            var builder = entityIds[1];

            var world = new ClientReplicationWorld(16);
            Assert.That(
                world.ApplyAdd(new DeltaAddRecord(
                    hq, PlayerOne, new WorldPointMm(-60_000, 0), 4_000,
                    false, default, default, false, UnitKinds.BaseStructure, new BlueprintId(110))),
                Is.EqualTo(ClientWorldApplyResult.Ok));

            var catalog = DefaultBlueprintCatalog.Create();
            var stateSource = new PlayerStateSource();
            stateSource.ConfigureLocal(server, PlayerOne);
            Assert.That(stateSource.RefreshLocal(), Is.True);

            var states = new OwnedBuildingStateSource(stateSource, world, catalog, PlayerOne)
            {
                WorldTick = server.CurrentTick,
            };

            var info = states.Resolve(hq);
            Assert.That(info.Status, Is.EqualTo(OwnedBuildingStatus.Operational),
                "a starting HQ is Operational because its digest entry exists");
            Assert.That(info.IsProductionBlueprint, Is.True);
            Assert.That(stateSource.TryGetDigest(hq, out var digest), Is.True);
            Assert.That(digest.QueueCount, Is.EqualTo(0), "empty starting HQ queue is still a digest entry");

            // The production menu raises the HQ builder row.
            var pool = new UnitViewPool(Root().transform);
            var selection = new UnitSelectionController(
                new UnitViewBinder(pool, world, new UnitViewTickBuffer(16, 1, UnitCatalog.Default)),
                world, PlayerOne);
            var sink = new RecordingSink();
            var menuGo = AddComponent<ProductionMenuPresenter>("HQ Production Menu");
            Assert.That(menuGo.Build(), Is.True);
            menuGo.Configure(catalog, selection, sink);
            try
            {
                menuGo.Sync(true, hq, new BlueprintId(110), info.Status, 0, 10_000,
                    hasDigest: true, digest: digest);
                Assert.That(menuGo.IsVisible, Is.True);
                Assert.That(menuGo.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Production));
                Assert.That(menuGo.GetVisibleEntry(0).Id.Value, Is.EqualTo(174),
                    "HQ offers its own builder Dozer");
                Assert.That(menuGo.GetUnitLabel(0).text, Does.StartWith("Dozer"));

                // Damaged but alive HQ keeps the production status/menu.
                Assert.That(
                    world.ApplyUpdate(new DeltaUpdateRecord(
                        hq, (byte)UnitDirtyMask.Health, PlayerOne, new WorldPointMm(-60_000, 0),
                        1_234, false, default, default, false)),
                    Is.EqualTo(ClientWorldApplyResult.Ok));
                Assert.That(stateSource.RefreshLocal(), Is.True);
                states.WorldTick = server.CurrentTick;
                var damaged = states.Resolve(hq);
                Assert.That(damaged.Status, Is.EqualTo(OwnedBuildingStatus.Operational),
                    "a damaged living HQ stays Operational in status and menu");

                // A newly started HQ frame shows Construction and the cancel view.
                Assert.That(
                    server.TryOrderBuild(
                        new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build),
                        builder, new BlueprintId(110), -104, -20),
                    Is.EqualTo(MatchCommandRejection.None));
                server.ExecuteTicks(1);
                Assert.That(server.Construction.Count, Is.EqualTo(1));
                var frameId = server.Construction.GetAt(0).BuildingEntityId;
                Assert.That(
                    world.ApplyAdd(new DeltaAddRecord(
                        new EntityId(frameId), PlayerOne, new WorldPointMm(-51_750, -9_750), 1,
                        false, default, default, false, UnitKinds.BaseStructure,
                        new BlueprintId(110))),
                    Is.EqualTo(ClientWorldApplyResult.Ok));
                Assert.That(stateSource.RefreshLocal(), Is.True);
                states.WorldTick = server.CurrentTick;
                var frame = states.Resolve(new EntityId(frameId));
                Assert.That(frame.Status, Is.EqualTo(OwnedBuildingStatus.Construction));
                Assert.That(frame.IsProductionBlueprint, Is.True);
                menuGo.Sync(true, new EntityId(frameId), new BlueprintId(110), frame.Status, 0, 10_000,
                    hasDigest: false, digest: default);
                Assert.That(menuGo.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Construction));

                // Cancelling the frame removes the construction record: no
                // digest and no construction -> fail-closed Unknown, menu hidden.
                Assert.That(server.TryCancelBuilding(PlayerOne, frameId, out _), Is.True);
                Assert.That(stateSource.RefreshLocal(), Is.True);
                states.WorldTick = server.CurrentTick;
                var cancelled = states.Resolve(new EntityId(frameId));
                Assert.That(cancelled.Status, Is.EqualTo(OwnedBuildingStatus.Unknown),
                    "a cancelled HQ frame has no production digest entry");
                menuGo.Sync(true, new EntityId(frameId), new BlueprintId(110), cancelled.Status, 0, 10_000,
                    hasDigest: false, digest: default);
                Assert.That(menuGo.IsVisible, Is.False, "Unknown status hides the menu");

                // No private summary / stale summary -> Unknown, not Operational.
                var staleView = new FakeStateView
                {
                    HasState = true,
                    Fresh = false,
                    Tick = 1,
                };
                var staleStates = new OwnedBuildingStateSource(staleView, world, catalog, PlayerOne)
                {
                    WorldTick = 100,
                };
                Assert.That(staleStates.Resolve(hq).Status,
                    Is.EqualTo(OwnedBuildingStatus.Unknown),
                    "a stale summary fails closed");
                staleView.HasState = false;
                Assert.That(staleStates.Resolve(hq).Status,
                    Is.EqualTo(OwnedBuildingStatus.Unknown),
                    "absence of a summary fails closed");

                // Death removes operational status.
                Assert.That(
                    world.ApplyUpdate(new DeltaUpdateRecord(
                        hq, (byte)UnitDirtyMask.Health, PlayerOne, new WorldPointMm(-60_000, 0),
                        0, false, default, default, false)),
                    Is.EqualTo(ClientWorldApplyResult.Ok));
                Assert.That(stateSource.RefreshLocal(), Is.True);
                states.WorldTick = server.CurrentTick;
                var dead = states.Resolve(hq);
                Assert.That(dead.Status, Is.EqualTo(OwnedBuildingStatus.DestroyedOrAbsent));
                menuGo.Sync(true, hq, new BlueprintId(110), dead.Status, 0, 10_000,
                    hasDigest: true, digest: digest);
                Assert.That(menuGo.IsVisible, Is.False, "a dead HQ hides the menu");
            }
            finally
            {
                pool.Dispose();
            }
        }

        // ------------------------------------------------------------------
        // 2 — local runner dock visual + authoritative local depletion
        // ------------------------------------------------------------------

        [Test]
        public void LocalRunner_BuildsTwoDockVisuals_AndDimsThemOnDepletion_WithoutPoolGrowth()
        {
            var root = new GameObject("Subpacket3B2_LocalRunner");
            _created.Add(root);
            var runner = root.AddComponent<TacticalVerticalSliceRunner>();
            runner.RosterMode = MatchRosterMode.RtsStartingBase;
            runner.Initialize(4, createVisuals: true, autoStartRealTime: false);
            _runners.Add(runner);

            runner.StepPresentationFrame(0.016f, 0.0);

            Assert.That(runner.SupplyDockVisualCount, Is.EqualTo(2));
            var dock0 = GameObject.Find("Supply Dock 0");
            var dock1 = GameObject.Find("Supply Dock 1");
            Assert.That(dock0, Is.Not.Null, "west dock visual exists");
            Assert.That(dock1, Is.Not.Null, "east dock visual exists");
            Assert.That(dock0.transform.position.x, Is.EqualTo(-68f).Within(0.001f));
            Assert.That(dock1.transform.position.x, Is.EqualTo(68f).Within(0.001f));
            Assert.That(dock0.transform.position.z, Is.EqualTo(0f).Within(0.001f));
            Assert.That(runner.DockState.IsLocal, Is.True);

            Assert.That(runner.DockState.TryGetDepleted(0, out var initial), Is.True);
            Assert.That(initial, Is.False);
            var activeColor = runner.GetSupplyDockVisualColor(0);
            Assert.That(activeColor.g, Is.GreaterThan(0.6f),
                "a known non-depleted dock renders in active gold");

            // Pool baseline: docks are not UnitViews (and RTS warm-up does not
            // reject/grow on them).
            Assert.That(runner.ViewPool.RejectedCount, Is.Zero);
            Assert.That(runner.ViewPool.GrowCount, Is.Zero);

            // Player 2 drains the west dock fully through the real economy.
            var server = runner.Host.Server;
            Assert.That(
                server.TryStartBuilding(
                    PlayerTwo, 950, new WorldPointMm(-50_000, 0),
                    new BuildingFootprint(500, 500), ConstructionMethod.Modular,
                    1000, 0, 0, false, null, UnitKinds.SupplyCenter, out _),
                Is.True);
            var truck = server.SpawnUnit(
                PlayerTwo, new GlobalFront.Core.Combat.CombatStats(500, 1, 0, 1),
                new WorldPointMm(-68_000, 0), 500, false, UnitKinds.Harvester);
            Assert.That(
                server.Economy.TryRegisterHarvester(
                    truck.Value, PlayerTwo, new WorldPointMm(-68_000, 0), 500,
                    30_000, out _),
                Is.True);

            // One full-capacity load drains the reserve so the test stays fast.
            for (var tick = 0; tick < 500; tick++)
            {
                runner.StepSimulationTick();
                if (server.TryGetSupplyDockDepleted(0, out var depleted) && depleted)
                {
                    break;
                }
            }

            Assert.That(server.TryGetSupplyDockDepleted(0, out var nowDepleted), Is.True);
            Assert.That(nowDepleted, Is.True, "the local server dock is depleted");
            runner.StepPresentationFrame(0.016f, 1.0);

            Assert.That(runner.DockState.TryGetDepleted(0, out var shown), Is.True);
            Assert.That(shown, Is.True);
            var depletedColor = runner.GetSupplyDockVisualColor(0);
            Assert.That(depletedColor.g, Is.LessThan(activeColor.g),
                "a depleted dock dims visually (same object stays visible)");
            Assert.That(dock0 != null && dock0.activeInHierarchy, Is.True,
                "depleted dock remains visible and keeps its footprint");
            Assert.That(runner.GetSupplyDockVisualColor(1).g, Is.GreaterThan(0.6f),
                "the mirrored dock stays active");
            Assert.That(runner.ViewPool.RejectedCount, Is.Zero,
                "dock visuals never consume UnitViewPool slots");
        }

        // ------------------------------------------------------------------
        // 3 — dedicated client: dock sync + fresh snapshot balance equality
        // ------------------------------------------------------------------

        [Test]
        public void DedicatedClient_ReceivesDockSync_AndServerClientBalancesMatchAfterSnapshot()
        {
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var serverAddress = pipe.CreateEndpoint();
            var serverCarrier = OwnDatagramCarrier.CreateServer(pipe, serverAddress, clock);

            var serverObject = new GameObject("Subpacket3B2_DedicatedServer");
            _created.Add(serverObject);
            var serverRunner = serverObject.AddComponent<DedicatedServerRunner>();
            serverRunner.RosterMode = MatchRosterMode.RtsStartingBase;
            serverRunner.Initialize(serverCarrier, clock);

            var client = new RemoteSliceSession(
                OwnDatagramCarrier.CreateClient(
                    pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);
            var clientObject = new GameObject("Subpacket3B2_DedicatedClient");
            _created.Add(clientObject);
            var clientRunner = clientObject.AddComponent<TacticalVerticalSliceRunner>();
            try
            {
                client.Connect("virtual", 0);
                clientRunner.InitializeDedicatedClient(
                    client, createVisuals: false, autoStartRealTime: false);
                Assert.That(
                    PumpUntil(serverRunner, pipe, clock, () => client.IsConnected,
                        "client connected", client, client.Bridge), Is.True);

                var host = serverRunner.Host;
                var opponentSession = host.CreateSession(host.CreateConnectionHandle());
                Assert.That(
                    host.TryJoinMatch(opponentSession, serverRunner.Match, out var opponent),
                    Is.EqualTo(JoinResult.Assigned));
                var local = client.Endpoint.Player;
                Assert.That(
                    host.TryStartSessionMatch(
                        serverRunner.Match,
                        DedicatedServerRunner.BuildRtsStartingRoster(
                            new[] { local, opponent }, factions: null,
                            MatchTopologyMode.Skirmish1v1),
                        out _),
                    Is.True);

                Assert.That(
                    PumpUntil(
                        serverRunner, pipe, clock,
                        () => serverRunner.IsMatchActive &&
                              serverRunner.Host.UnitCount == 4 &&
                              client.World.LiveCount == 2 &&
                              clientRunner.CurrentTick > 0 &&
                              clientRunner.DockState.TryGetDepleted(0, out _),
                        "client receives authoritative dock state", client, client.Bridge),
                    Is.True);
                Assert.That(clientRunner.DockState.TryGetDepleted(0, out var depletedInitially), Is.True);
                Assert.That(depletedInitially, Is.False);

                // Fresh private snapshot: change the authoritative balance and
                // wait for the delivered snapshot to agree exactly.
                var server = serverRunner.Host.Server;
                server.Economy.SetCredits(local, 12_345);
                Assert.That(
                    PumpUntil(
                        serverRunner, pipe, clock,
                        () => clientRunner.PlayerState.HasState &&
                              clientRunner.PlayerState.Credits == 12_345,
                        "fresh PlayerStateSync carries the new balance", client, client.Bridge),
                    Is.True);
                Assert.That(clientRunner.PlayerState.Credits,
                    Is.EqualTo(server.Economy.GetCredits(local)),
                    "client and server balances agree after fresh snapshot delivery");

                // Player 2 drains the west dock; the remote P1 client must see it.
                Assert.That(
                    server.TryStartBuilding(
                        opponent, 951, new WorldPointMm(-50_000, 0),
                        new BuildingFootprint(500, 500), ConstructionMethod.Modular,
                        1000, 0, 0, false, null, UnitKinds.SupplyCenter, out _),
                    Is.True);
                var truck = server.SpawnUnit(
                    opponent, new GlobalFront.Core.Combat.CombatStats(500, 1, 0, 1),
                    new WorldPointMm(-68_000, 0), 500, false, UnitKinds.Harvester);
                Assert.That(
                    server.Economy.TryRegisterHarvester(
                        truck.Value, opponent, new WorldPointMm(-68_000, 0), 500,
                        30_000, out _),
                    Is.True);

                Assert.That(
                    PumpUntil(
                        serverRunner, pipe, clock,
                        () =>
                            server.TryGetSupplyDockDepleted(0, out var byServer) &&
                            byServer &&
                            clientRunner.DockState.TryGetDepleted(0, out var byClient) &&
                            byClient,
                        "remote client receives depletion from the other player",
                        client, client.Bridge),
                    Is.True);
                Assert.That(clientRunner.DockState.TryGetDepleted(0, out var shown), Is.True);
                Assert.That(shown, Is.True);
                Assert.That(clientRunner.DockState.TryGetDepleted(1, out var other), Is.True);
                Assert.That(other, Is.False);
                Assert.That(clientRunner.ViewPool.RejectedCount, Is.Zero);
                Assert.That(clientRunner.ViewPool.GrowCount, Is.Zero);
            }
            finally
            {
                client.Dispose();
                serverRunner.Shutdown();
            }
        }

        // ---------------------------------------------------------------- helpers

        private static bool PumpUntil(
            DedicatedServerRunner serverRunner,
            VirtualNetworkPipe pipe,
            VirtualTransportClock clock,
            Func<bool> condition,
            string message,
            RemoteSliceSession session,
            ClientTransportReplicationBridge clientBridge = null)
        {
            for (var elapsed = 0; elapsed < 20_000 && !condition(); elapsed += 10)
            {
                pipe.Advance(10);
                clock.Advance(10);
                serverRunner.Update();
                session?.Pump(clock.NowMs);
                clientBridge?.Pump(clock.NowMs);
            }

            if (!condition())
            {
                Assert.Fail(message);
                return false;
            }

            return true;
        }

        private GameObject Root()
        {
            var root = new GameObject("Subpacket3B2RtsClientTests_Root");
            _created.Add(root);
            return root;
        }

        private T AddComponent<T>(string name) where T : Component
        {
            var go = new GameObject(name);
            go.transform.SetParent(Root().transform, false);
            _created.Add(go);
            return go.AddComponent<T>();
        }

        private sealed class RecordingSink : IUnitCommandSink
        {
            public readonly List<IssuedCommand> Commands = new List<IssuedCommand>();

            public void Submit(in IssuedCommand command) => Commands.Add(command);
        }

        private sealed class FakeStateView : IOwnedPlayerStateView
        {
            public bool HasState { get; set; }
            public ulong Tick { get; set; }
            public PlayerId Player => PlayerOne;
            public bool Fresh { get; set; } = true;

            public bool IsFreshAt(ulong worldTick) => HasState && Fresh;

            public bool TryGetDigest(EntityId entity, out PlayerQueueDigestEntry entry)
            {
                entry = default;
                return false;
            }

            public bool TryGetConstruction(EntityId entity, out PlayerConstructionDigestEntry entry)
            {
                entry = default;
                return false;
            }
        }
    }
}
