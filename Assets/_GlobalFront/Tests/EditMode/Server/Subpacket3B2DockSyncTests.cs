using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Reconnect;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using GlobalFront.Server.Replication;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using GlobalFront.Tests.EditMode;
using GlobalFront.Tests.EditMode.Integration.Replication;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit subpackage 3B-2 — supply-dock depletion transport (opcode 16 v1),
    /// public-broadcast privacy, late synchronization, paused reconnect,
    /// refused-send retry and the local loopback source.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket3B2DockSyncTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly BuildingFootprint ShedFootprint = new BuildingFootprint(500, 500);
        private const int SmallDockDollars = 300;

        private static SupplyDockSpec[] SmallDocks()
        {
            var a = RtsSupplyDockLayout.GetDock(0);
            var b = RtsSupplyDockLayout.GetDock(1);
            return new[]
            {
                new SupplyDockSpec(a.Index, a.EntityId, a.Position,
                    a.FootprintWidthCells, a.FootprintHeightCells, SmallDockDollars),
                new SupplyDockSpec(b.Index, b.EntityId, b.Position,
                    b.FootprintWidthCells, b.FootprintHeightCells, SmallDockDollars),
            };
        }

        private static MatchConfig BuildDockConfig(SupplyDockSpec[] docks)
        {
            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(150_000, 0), 350, false),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(-150_000, 0), 350, false),
            };
            return new MatchConfig(TransportTestSupport.StandardStats, specs, 1_000, docks);
        }

        private static void SetupDepletingHarvester(MatchServer server, PlayerId player, ulong centerId)
        {
            // The target dock sits at (-68 000, 0); the supply centre is close
            // enough for the truck to unload after loading the final dollars.
            Assert.That(
                server.TryStartBuilding(
                    player, centerId, new WorldPointMm(-50_000, 0), ShedFootprint,
                    ConstructionMethod.Modular, 1000, 0, 0, false, null,
                    UnitKinds.SupplyCenter, out var rejection),
                Is.True, $"center setup: {rejection}");

            var harvester = server.SpawnUnit(
                player,
                new CombatStats(500, 1, 0, 1),
                new WorldPointMm(-68_000, 0),
                500,
                false,
                UnitKinds.Harvester);
            Assert.That(
                server.Economy.TryRegisterHarvester(
                    harvester.Value, player, new WorldPointMm(-68_000, 0), 500,
                    SmallDockDollars, out var harvesterRejection),
                Is.True, $"harvester setup: {harvesterRejection}");
        }

        [Test]
        public void Codec_RoundTrip_AndRejectsMalformedBodies()
        {
            var payload = new SupplyDockStatePayload(
                SupplyDockStateCodec.Version, 2, 0b01);
            var buffer = new byte[SupplyDockStateCodec.BodySizeBytes];
            Assert.That(SupplyDockStateCodec.Encode(buffer, 0, payload),
                Is.EqualTo(SupplyDockStateCodec.BodySizeBytes));
            Assert.That(SupplyDockStateCodec.TryDecode(buffer, out var decoded), Is.True);
            Assert.That(decoded.DockCount, Is.EqualTo(2));
            Assert.That(decoded.DepletedFlags, Is.EqualTo(0b01));
            Assert.That(decoded.IsDepleted(0), Is.True);
            Assert.That(decoded.IsDepleted(1), Is.False);

            Span<byte> tooShort = stackalloc byte[2] { 1, 2 };
            Assert.That(SupplyDockStateCodec.TryDecode(tooShort, out _), Is.False);

            var wrongVersion = new byte[] { 2, 2, 0 };
            Assert.That(SupplyDockStateCodec.TryDecode(wrongVersion, out _), Is.False);

            var strayBits = new byte[] { SupplyDockStateCodec.Version, 2, 0b100 };
            Assert.That(SupplyDockStateCodec.TryDecode(strayBits, out _), Is.False,
                "flags beyond DockCount are malformed");

            var tooMany = new byte[] { SupplyDockStateCodec.Version, SupplyDockStateCodec.MaxDocks + 1, 0 };
            Assert.That(SupplyDockStateCodec.TryDecode(tooMany, out _), Is.False);

            Assert.That(
                SupplyDockStateCodec.Encode(
                    buffer, 0, new SupplyDockStatePayload(9, 2, 0)),
                Is.EqualTo(0), "an invalid payload encodes zero bytes");
        }

        [Test]
        public void RemoteClients_ReceiveDepletionDrainedByOtherPlayer_AndPrivateStateStaysPrivate()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile(), capacity: 2);
            var clientA = TransportTestSupport.CreateClient(rig);
            var clientB = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientA), Is.True);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientB), Is.True);

            var server = rig.Host.Server;
            server.InitializeMatch(BuildDockConfig(SmallDocks()));

            var bridgeA = new ClientTransportReplicationBridge(
                new ClientTransportUplink(clientA), new ClientReplicationReceiver(16));
            var bridgeB = new ClientTransportReplicationBridge(
                new ClientTransportUplink(clientB), new ClientReplicationReceiver(16));
            clientA.SupplyDockStateReceived += payload => bridgeA.HandleSupplyDockState(clientA, payload);
            clientB.SupplyDockStateReceived += payload => bridgeB.HandleSupplyDockState(clientB, payload);
            var sourceA = new SupplyDockStateSource();
            sourceA.ConfigureRemote(bridgeA);

            Assert.That(sourceA.TryGetDepleted(0, out _), Is.False,
                "before the first broadcast the state is unknown, never guessed");
            Assert.That(bridgeA.HasPlayerState, Is.False,
                "the public dock channel must not fabricate private owner state");

            var emitter = new SupplyDockStateSyncEmitter(server, rig.ServerTransport);
            try
            {
                emitter.OnTickCompleted(1);
                PumpUntil(rig, () => bridgeA.HasSupplyDockState && bridgeB.HasSupplyDockState,
                    clientA, clientB);
                Assert.That(bridgeA.HasSupplyDockState, Is.True);
                Assert.That(bridgeB.HasSupplyDockState, Is.True);
                Assert.That(sourceA.TryGetDepleted(0, out var depleted0), Is.True);
                Assert.That(depleted0, Is.False);
                Assert.That(sourceA.TryGetDepleted(1, out var depleted1), Is.True);
                Assert.That(depleted1, Is.False);
                Assert.That(bridgeA.HasPlayerState, Is.False,
                    "no owner credit/queue payload is carried by the dock broadcast");

                // Player 2's truck drains the last $300 of the west dock.
                SetupDepletingHarvester(server, PlayerTwo, 910);
                for (var tick = 0; tick < 80; tick++)
                {
                    server.TickOnce();
                }

                Assert.That(server.TryGetSupplyDockDepleted(0, out var serverDepleted), Is.True);
                Assert.That(serverDepleted, Is.True, "Player 2 emptied the shared dock");

                emitter.OnTickCompleted(server.CurrentTick);
                PumpUntil(rig, () =>
                    sourceA.TryGetDepleted(0, out var ready) && ready, clientA, clientB);

                Assert.That(sourceA.TryGetDepleted(0, out var depletedAfter), Is.True);
                Assert.That(depletedAfter, Is.True,
                    "Player 1's remote client sees the depletion caused by Player 2");
                Assert.That(sourceA.TryGetDepleted(1, out var otherDock), Is.True);
                Assert.That(otherDock, Is.False, "the mirrored dock is still full");
                Assert.That(bridgeA.SupplyDockStateRejectedCount, Is.Zero);
                Assert.That(bridgeB.SupplyDockStateRejectedCount, Is.Zero);
            }
            finally
            {
                emitter.Dispose();
            }
        }

        [Test]
        public void LateJoiningClient_ReceivesCurrentDepletionOnAttach()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile(), capacity: 1);

            var server = rig.Host.Server;
            server.InitializeMatch(BuildDockConfig(SmallDocks()));
            SetupDepletingHarvester(server, PlayerTwo, 911);
            for (var tick = 0; tick < 80; tick++)
            {
                server.TickOnce();
            }

            Assert.That(server.TryGetSupplyDockDepleted(0, out var depleted), Is.True);
            Assert.That(depleted, Is.True, "depletion happened before the client connected");

            var emitter = new SupplyDockStateSyncEmitter(server, rig.ServerTransport);
            try
            {
                var client = TransportTestSupport.CreateClient(rig);
                var received = new List<SupplyDockStatePayload>();
                client.SupplyDockStateReceived += payload => received.Add(payload);
                Assert.That(TransportTestSupport.PumpUntilEstablished(rig, client), Is.True);
                PumpUntil(rig, () => received.Count > 0, client);

                Assert.That(received.Count, Is.EqualTo(1),
                    "attach pushes the authoritative state immediately");
                Assert.That(received[0].DockCount, Is.EqualTo(2));
                Assert.That(received[0].IsDepleted(0), Is.True);
                Assert.That(received[0].IsDepleted(1), Is.False);
            }
            finally
            {
                emitter.Dispose();
            }
        }

        [Test]
        public void RefusedSend_IsRetriedThroughPausedRetryPass()
        {
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var host = new LocalMatchHost();
            var serverAddress = pipe.CreateEndpoint();
            var innerCarrier = OwnDatagramCarrier.CreateServer(pipe, serverAddress, clock);
            var carrier = new FailOnceCarrier(innerCarrier);
            var transport = new ServerTransportHost(carrier, host.Sessions, host.Server);
            var match = host.CreateSessionMatch(1);
            transport.AutoJoinMatch = match;
            transport.StartServer();
            var clientAddress = pipe.CreateEndpoint();
            var clientCarrier = OwnDatagramCarrier.CreateClient(pipe, clientAddress, serverAddress, clock);
            var endpoint = new ClientTransportEndpoint(clientCarrier);
            endpoint.Connect("virtual", 0);

            void Pump(long ms)
            {
                pipe.Advance(ms);
                clock.Advance(ms);
                transport.Pump(clock.NowMs);
                endpoint.Pump(clock.NowMs);
            }

            var elapsed = 0L;
            while (endpoint.State != ClientTransportState.Established && elapsed < 5_000)
            {
                Pump(5);
                elapsed += 5;
            }

            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            host.Server.InitializeMatch(BuildDockConfig(SmallDocks()));

            var received = new List<SupplyDockStatePayload>();
            endpoint.SupplyDockStateReceived += payload => received.Add(payload);
            var emitter = new SupplyDockStateSyncEmitter(host.Server, transport);
            try
            {
                carrier.FailNextControlSends = 1;
                emitter.OnTickCompleted(1);
                Pump(20);
                Assert.That(received.Count, Is.EqualTo(0), "the refused send delivered nothing");
                Assert.That(carrier.FailedControlSends, Is.GreaterThan(0));

                // While paused no tick pumps the emitter; the paused retry pass
                // drives the dirty track at its bounded cadence.
                emitter.RetryFailedSends(100);
                Pump(50);
                Assert.That(received.Count, Is.EqualTo(1), "the refused send is retried");
                Assert.That(received[0].DockCount, Is.EqualTo(2));
                Assert.That(received[0].DepletedFlags, Is.EqualTo(0));
            }
            finally
            {
                emitter.Dispose();
                endpoint.GracefulDisconnect();
                transport.Shutdown();
                carrier.Dispose();
            }
        }

        [Test]
        public void ReconnectWhilePaused_ReattachedSessionReceivesAuthoritativeDepletion()
        {
            var world = ReplicationIntegrationWorld.Create(
                new ImpairmentProfile(),
                ServerReplicationEmitterConfig.Default,
                clientCount: 2);
            var clientA = world.Clients[0];
            var clientB = world.Clients[1];
            var playerA = clientA.Endpoint.Player;
            var playerB = clientB.Endpoint.Player;
            Assert.That(playerA.IsValid && playerB.IsValid, Is.True);

            var config = new MatchConfig(
                TransportTestSupport.StandardStats,
                new[]
                {
                    new UnitSpawnSpec(playerA, new WorldPointMm(150_000, 0), 350, false),
                    new UnitSpawnSpec(playerB, new WorldPointMm(-150_000, 0), 350, false),
                },
                1_000,
                SmallDocks());
            Assert.That(world.Rig.Host.TryStartSessionMatch(world.Rig.Match, config, out _),
                Is.True);
            var server = world.Rig.Host.Server;
            Assert.That(server.SupplyDockCount, Is.EqualTo(2), "docks arrive once through the remapped config");

            var emitter = new SupplyDockStateSyncEmitter(server, world.Rig.ServerTransport);
            world.Rig.Host.TickCompleted += emitter.OnTickCompleted;
            try
            {
                SetupDepletingHarvester(server, playerB, 912);
                for (var tick = 0; tick < 80; tick++)
                {
                    world.Rig.Host.TickOnce();
                }

                Assert.That(server.TryGetSupplyDockDepleted(0, out var depleted), Is.True);
                Assert.That(depleted, Is.True, "dock depleted before the pause");

                // Real reconnect setup on client A.
                var coordinator = new ClientReconnectCoordinator(clientA.Receiver);
                world.Rig.Host.BindReconnectCoordinator(coordinator);
                coordinator.CacheSession(
                    clientA.Endpoint.Session,
                    clientA.Endpoint.Match,
                    clientA.Endpoint.Player,
                    clientA.Endpoint.Secret);
                clientA.Endpoint.Lost += reason => coordinator.OnTransportDisconnected(reason);

                Assert.That(
                    world.Rig.ServerTransport.Binder.TryGetTokenBySession(
                        clientA.Endpoint.Session, out var token), Is.True);
                Assert.That(world.Rig.ServerTransport.Binder.TryGetByToken(token, out var binding),
                    Is.True);
                clientA.Endpoint.DropConnection(TransportDisconnectReason.TransportLost);
                world.Rig.ServerCarrier.CloseConnection(
                    binding.ConnectionId, TransportDisconnectReason.TransportLost);
                for (var index = 0; index < 5; index++)
                {
                    world.Pump(5);
                }

                Assert.That(world.Rig.Host.IsPaused, Is.True, "disconnect paused the match");
                var pausedTick = world.Rig.Host.CurrentTick;

                var reconnectAddress = world.Rig.Pipe.CreateEndpoint();
                var reconnectCarrier = OwnDatagramCarrier.CreateClient(
                    world.Rig.Pipe, reconnectAddress,
                    TransportTestSupport.ServerAddressOf(world.Rig), world.Rig.Clock);
                var reconnectConnection = reconnectCarrier.ConnectToServer("virtual", 0);
                for (var index = 0; index < 5; index++)
                {
                    world.Rig.Pump(5);
                    reconnectCarrier.Pump(world.Rig.Clock.NowMs);
                }

                coordinator.LastAppliedTick = clientA.Receiver.LastAppliedTick;
                var request = new byte[ReconnectRequest.SizeBytes];
                Assert.That(coordinator.TryBuildReconnectRequest(request, out var written), Is.True);
                reconnectCarrier.Send(
                    reconnectConnection, TransportChannel.Control, request, 0, written);

                var responseSeen = false;
                var dockStateSeen = false;
                SupplyDockStatePayload dockPayload = default;
                var elapsed = 0L;
                while ((!responseSeen || !dockStateSeen) && elapsed < 5_000)
                {
                    world.Rig.Pump(5);
                    reconnectCarrier.Pump(world.Rig.Clock.NowMs);
                    while (reconnectCarrier.TryDequeueEvent(out var transportEvent))
                    {
                        if (transportEvent.Type != TransportEventType.Message)
                        {
                            continue;
                        }

                        if (transportEvent.Length > 0 &&
                            transportEvent.Data[0] == ReconnectWireCodec.ResponseOpcode)
                        {
                            responseSeen = true;
                            continue;
                        }

                        var error = MessageCodec.TryDecodeHeader(
                            transportEvent.Data, 0, transportEvent.Length, out var header);
                        if (error != MessageError.None)
                        {
                            continue;
                        }

                        if (header.Type == TransportMessageType.SupplyDockState)
                        {
                            var body = new ReadOnlySpan<byte>(
                                transportEvent.Data, header.PayloadOffset, header.PayloadLength);
                            if (SupplyDockStateCodec.TryDecode(body, out dockPayload))
                            {
                                dockStateSeen = true;
                            }
                        }
                    }

                    elapsed += 5;
                }

                Assert.That(world.Rig.Host.IsPaused, Is.True,
                    "the match stays paused while the reconnected client syncs");
                Assert.That(world.Rig.Host.CurrentTick, Is.EqualTo(pausedTick));
                Assert.That(responseSeen, Is.True, "reconnect was accepted");
                Assert.That(dockStateSeen, Is.True,
                    "the reattached session received SupplyDockState during the pause");
                Assert.That(dockPayload.DockCount, Is.EqualTo(2));
                Assert.That(dockPayload.IsDepleted(0), Is.True);
                Assert.That(dockPayload.IsDepleted(1), Is.False);
            }
            finally
            {
                world.Rig.Host.TickCompleted -= emitter.OnTickCompleted;
                emitter.Dispose();
            }
        }

        [Test]
        public void LocalSource_ReadsAuthoritativeServer_AndUnknownBeforeStart()
        {
            var source = new SupplyDockStateSource();
            Assert.That(source.TryGetDepleted(0, out _), Is.False,
                "no configured source means unknown");

            var server = new MatchServer();
            source.ConfigureLocal(server);
            Assert.That(source.TryGetDepleted(0, out _), Is.False,
                "a server without docks has no known state");

            server.InitializeMatch(BuildDockConfig(SmallDocks()));
            Assert.That(source.IsLocal, Is.True);
            Assert.That(source.TryGetDepleted(0, out var depleted0), Is.True);
            Assert.That(depleted0, Is.False);
            Assert.That(source.TryGetDepleted(2, out _), Is.False,
                "an index outside the fixed layout is unknown");

            SetupDepletingHarvester(server, PlayerTwo, 913);
            for (var tick = 0; tick < 80; tick++)
            {
                server.TickOnce();
            }

            Assert.That(source.TryGetDepleted(0, out var depletedAfter), Is.True);
            Assert.That(depletedAfter, Is.True,
                "the local loopback source sees Player 2's depletion with no packet");
            Assert.That(source.TryGetDepleted(1, out var other), Is.True);
            Assert.That(other, Is.False);
        }

        [Test]
        public void SessionStart_OwnerRemap_RegistersDocksExactlyOnce()
        {
            var host = new LocalMatchHost();
            var match = host.CreateSessionMatch(2);
            var sessionA = host.CreateSession(host.CreateConnectionHandle());
            var sessionB = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(sessionA, match, out _), Is.EqualTo(JoinResult.Assigned));
            Assert.That(host.TryJoinMatch(sessionB, match, out _), Is.EqualTo(JoinResult.Assigned));

            // Template owners need not match the assigned ids: SessionManager
            // remaps units through ownerMap but must carry the fixed docks.
            var template = DedicatedServerRunner.BuildRtsStartingRoster(
                new[] { new PlayerId(3), new PlayerId(4) },
                new[] { FactionId.USA, FactionId.China },
                MatchTopologyMode.Skirmish1v1,
                DedicatedServerRunner.DefaultStartingCredits);
            Assert.That(template.SupplyDocks.Length, Is.EqualTo(2));

            Assert.That(host.TryStartSessionMatch(match, template, out var entityIds), Is.True);
            Assert.That(entityIds.Length, Is.EqualTo(4), "units stay the only roster entities");
            Assert.That(host.Server.SupplyDockCount, Is.EqualTo(2));
            Assert.That(host.Server.Economy.DockCount, Is.EqualTo(2));
            var ids = new ulong[8];
            Assert.That(host.Server.Economy.CopyEntityIds(ids), Is.EqualTo(2),
                "InitializeMatch must not register the docks twice");
        }

        [Test]
        public void Bridge_RejectsStaleSessionPayload_AndSessionResetClearsDockState()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile(), capacity: 1);
            var client = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, client), Is.True);
            var bridge = new ClientTransportReplicationBridge(
                new ClientTransportUplink(client), new ClientReplicationReceiver(16));

            var valid = new SupplyDockStatePayload(SupplyDockStateCodec.Version, 2, 1);
            bridge.HandleSupplyDockState(client, valid);
            Assert.That(bridge.TryGetSupplyDockDepleted(0, out var depleted), Is.True);
            Assert.That(depleted, Is.True);

            bridge.ClearPlayerState();
            Assert.That(bridge.HasSupplyDockState, Is.False);
            Assert.That(bridge.TryGetSupplyDockDepleted(0, out _), Is.False,
                "a session reset drops the stale dock state until resynced");

            bridge.HandleSupplyDockState(client, new SupplyDockStatePayload(9, 2, 1));
            Assert.That(bridge.SupplyDockStateRejectedCount, Is.EqualTo(1),
                "invalid payloads are refused and counted");
            Assert.That(bridge.HasSupplyDockState, Is.False);
        }

        private static void PumpUntil(
            TransportTestSupport.Rig rig,
            Func<bool> condition,
            params ClientTransportEndpoint[] clients)
        {
            const long budgetMs = 5_000;
            const long stepMs = 5;
            var elapsed = 0L;
            while (!condition() && elapsed < budgetMs)
            {
                rig.Pump(stepMs);
                var now = rig.Clock.NowMs;
                for (var index = 0; index < clients.Length; index++)
                {
                    clients[index].Pump(now);
                }

                elapsed += stepMs;
            }

            Assert.That(condition(), Is.True, "condition not met before pump budget");
        }

        private sealed class FailOnceCarrier : INetworkCarrier
        {
            private readonly INetworkCarrier _inner;
            public int FailNextControlSends;
            public int FailedControlSends;

            public FailOnceCarrier(INetworkCarrier inner)
            {
                _inner = inner;
            }

            public TransportMetrics Metrics => _inner.Metrics;
            public ITransportClock Clock => _inner.Clock;
            public void StartServer() => _inner.StartServer();
            public int ConnectToServer(string host, int port) => _inner.ConnectToServer(host, port);

            public bool Send(int connectionId, TransportChannel channel, byte[] data, int offset, int length)
            {
                if (channel == TransportChannel.Control && FailNextControlSends > 0)
                {
                    FailNextControlSends--;
                    FailedControlSends++;
                    return false;
                }

                return _inner.Send(connectionId, channel, data, offset, length);
            }

            public void CloseConnection(int connectionId, TransportDisconnectReason reason) =>
                _inner.CloseConnection(connectionId, reason);
            public void AssignSessionToken(int connectionId, ulong token) =>
                _inner.AssignSessionToken(connectionId, token);
            public void Shutdown(TransportDisconnectReason reason) => _inner.Shutdown(reason);
            public void Pump(long nowMs) => _inner.Pump(nowMs);
            public bool TryDequeueEvent(out TransportEvent transportEvent) =>
                _inner.TryDequeueEvent(out transportEvent);
            public void ReturnEventBuffer(byte[] buffer) => _inner.ReturnEventBuffer(buffer);
            public int EventQueueDepth => _inner.EventQueueDepth;
            public void Dispose() { }
        }
    }
}
