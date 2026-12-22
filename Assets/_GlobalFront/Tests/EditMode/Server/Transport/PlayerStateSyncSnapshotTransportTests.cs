using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using GlobalFront.Server.Replication;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server.Transport
{
    /// <summary>
    /// Audit subpackage 3A (item 20) transport/emitter suite: complete
    /// fragmentation delivery of the v2 private snapshot at the simultaneous
    /// 128-queue + 128-construction maximum (3229 bytes, above the 1200-byte
    /// datagram budget), owner isolation, initial attach, composition change
    /// detection at equal counts (Cancel(A) → Build(B) in one tick), empty-list
    /// replacement, freeze/builder presence changes, smooth-progress quietness,
    /// periodic 20-tick cadence and retry after a refused send.
    /// </summary>
    [TestFixture]
    public sealed class PlayerStateSyncSnapshotTransportTests
    {
        private const ulong ProductionBase = 2000;
        private const ulong SiteBase = 60_000;

        private static readonly BuildingFootprint SiteFootprint = new BuildingFootprint(1000, 1000);

        private static void SpawnProductionBuildings(
            MatchServer server, PlayerId player, int count, ulong firstId, int rowOffset = 0)
        {
            for (var index = 0; index < count; index++)
            {
                var id = firstId + (ulong)index;
                var cellX = (index % 16) * 12_000 - 90_000;
                var cellZ = (index / 16 + rowOffset) * 12_000 - 90_000;
                var spawned = server.SpawnUnitWithEntity(
                    new EntityId(id),
                    player,
                    new CombatStats(5000, 1, 0, 1),
                    new WorldPointMm(cellX, cellZ),
                    5000,
                    false,
                    UnitKinds.BaseStructure,
                    113);
                Assert.That(spawned.Value, Is.EqualTo(id), "test setup must spawn the production building");
                Assert.That(
                    server.TryRegisterProductionBuilding(id),
                    Is.True,
                    $"building {id} must register in the production registry");
            }
        }

        private static void StartSites(
            MatchServer server, PlayerId player, int count, ulong firstId, int rowOffset = 0)
        {
            for (var index = 0; index < count; index++)
            {
                var id = firstId + (ulong)index;
                var center = new WorldPointMm(
                    (index % 16) * 4_000 - 180_000,
                    (index / 16 + rowOffset) * 4_000 - 180_000);
                Assert.That(
                    server.Construction.TryStartExactConstruction(
                        id,
                        player,
                        center,
                        SiteFootprint,
                        ConstructionMethod.DozerWorker,
                        100_000,
                        0,
                        out var rejection,
                        snapCenter: false),
                    Is.True,
                    $"site {id} must start: {rejection}");
            }
        }

        private static void PumpUntil(
            TransportTestSupport.Rig rig,
            ClientTransportEndpoint client,
            System.Func<bool> condition,
            long budgetMs = 5_000,
            long stepMs = 5)
        {
            var elapsed = 0L;
            while (!condition() && elapsed < budgetMs)
            {
                rig.Pump(stepMs);
                client.Pump(rig.Clock.NowMs);
                elapsed += stepMs;
            }
        }

        private static void PumpTwo(
            TransportTestSupport.Rig rig,
            ClientTransportEndpoint clientA,
            ClientTransportEndpoint clientB,
            System.Func<bool> condition,
            long budgetMs = 8_000,
            long stepMs = 5)
        {
            var elapsed = 0L;
            while (!condition() && elapsed < budgetMs)
            {
                rig.Pump(stepMs);
                clientA.Pump(rig.Clock.NowMs);
                clientB.Pump(rig.Clock.NowMs);
                elapsed += stepMs;
            }
        }

        [Test]
        public void MaximumBothSections_FragmentsReliably()
        {
            var profile = new ImpairmentProfile { Seed = 3, LatencyMs = 5 };
            var rig = TransportTestSupport.CreateRig(profile, capacity: 1);
            var client = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, client), Is.True);
            Assert.That(rig.ServerTransport.TryGetPlayerForSession(client.Session, out var player), Is.True);

            var server = rig.Host.Server;
            SpawnProductionBuildings(server, player, 128, ProductionBase);
            StartSites(server, player, 128, SiteBase);
            server.Economy.SetCredits(player, 7777);

            var received = new List<PlayerStateSyncPayload>();
            var digestCount = -1;
            var constructionCount = -1;
            var firstDigest = default(PlayerQueueDigestEntry);
            var lastDigest = default(PlayerQueueDigestEntry);
            var firstSite = default(PlayerConstructionDigestEntry);
            var lastSite = default(PlayerConstructionDigestEntry);
            client.PlayerStateSyncReceived += (payload, queues, sites) =>
            {
                received.Add(payload);
                digestCount = queues;
                constructionCount = sites;
                firstDigest = client.GetPlayerStateSyncDigest(0);
                lastDigest = client.GetPlayerStateSyncDigest(queues - 1);
                firstSite = client.GetPlayerStateSyncConstruction(0);
                lastSite = client.GetPlayerStateSyncConstruction(sites - 1);
            };

            Assert.That(PlayerStateSyncCodec.GetEncodedSize(128, 128), Is.EqualTo(3229));
            Assert.That(TransportProtocol.MaxMessageBytes, Is.GreaterThan(3229 + 32),
                "both transport host and client endpoint preallocate MaxMessageBytes");

            var emitter = new PlayerStateSyncEmitter(server, rig.ServerTransport);
            try
            {
                emitter.OnTickCompleted(PlayerStateSyncEmitter.PeriodTicks);
                PumpUntil(rig, client, () => received.Count > 0);

                Assert.That(received.Count, Is.EqualTo(1), "fragmented maximum snapshot must arrive whole");
                Assert.That(digestCount, Is.EqualTo(128));
                Assert.That(constructionCount, Is.EqualTo(128));
                Assert.That(received[0].Player, Is.EqualTo(player));
                Assert.That(received[0].Credits, Is.EqualTo(7777));
                Assert.That(firstDigest.BuildingEntityId, Is.EqualTo(ProductionBase));
                Assert.That(lastDigest.BuildingEntityId, Is.EqualTo(ProductionBase + 127));
                Assert.That(firstSite.BuildingEntityId, Is.EqualTo(SiteBase));
                Assert.That(lastSite.BuildingEntityId, Is.EqualTo(SiteBase + 127));
                Assert.That(
                    firstSite.IsFrozen,
                    Is.True,
                    "an empty DozerWorker site carries the frozen flag without confusing it with low power");
            }
            finally
            {
                emitter.Dispose();
            }
        }

        [Test]
        public void TwoOwners_ReceiveIndependentFullSnapshots()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile(), capacity: 2);
            var clientA = TransportTestSupport.CreateClient(rig);
            var clientB = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientA), Is.True);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientB), Is.True);
            Assert.That(rig.ServerTransport.TryGetPlayerForSession(clientA.Session, out var playerA), Is.True);
            Assert.That(rig.ServerTransport.TryGetPlayerForSession(clientB.Session, out var playerB), Is.True);
            Assert.That(playerA, Is.Not.EqualTo(playerB));

            var server = rig.Host.Server;
            SpawnProductionBuildings(server, playerA, 2, ProductionBase);
            SpawnProductionBuildings(server, playerB, 1, ProductionBase + 500, rowOffset: 12);
            StartSites(server, playerA, 2, SiteBase);
            StartSites(server, playerB, 1, SiteBase + 500, rowOffset: 16);
            server.Economy.SetCredits(playerA, 7777);
            server.Economy.SetCredits(playerB, 8888);

            var receivedA = new List<PlayerStateSyncPayload>();
            var digestA = new List<PlayerQueueDigestEntry>();
            var sitesA = new List<PlayerConstructionDigestEntry>();
            clientA.PlayerStateSyncReceived += (payload, queues, sites) =>
            {
                receivedA.Add(payload);
                digestA.Clear();
                sitesA.Clear();
                for (var index = 0; index < queues; index++)
                {
                    digestA.Add(clientA.GetPlayerStateSyncDigest(index));
                }

                for (var index = 0; index < sites; index++)
                {
                    sitesA.Add(clientA.GetPlayerStateSyncConstruction(index));
                }
            };

            var receivedB = new List<PlayerStateSyncPayload>();
            var digestB = new List<PlayerQueueDigestEntry>();
            var sitesB = new List<PlayerConstructionDigestEntry>();
            clientB.PlayerStateSyncReceived += (payload, queues, sites) =>
            {
                receivedB.Add(payload);
                digestB.Clear();
                sitesB.Clear();
                for (var index = 0; index < queues; index++)
                {
                    digestB.Add(clientB.GetPlayerStateSyncDigest(index));
                }

                for (var index = 0; index < sites; index++)
                {
                    sitesB.Add(clientB.GetPlayerStateSyncConstruction(index));
                }
            };

            var emitter = new PlayerStateSyncEmitter(server, rig.ServerTransport);
            try
            {
                emitter.OnTickCompleted(PlayerStateSyncEmitter.PeriodTicks);
                PumpTwo(rig, clientA, clientB, () => receivedA.Count > 0 && receivedB.Count > 0);
                Assert.That(receivedA.Count, Is.EqualTo(1));
                Assert.That(receivedB.Count, Is.EqualTo(1));
                Assert.That(receivedA[0].Player, Is.EqualTo(playerA));
                Assert.That(receivedA[0].Credits, Is.EqualTo(7777));
                Assert.That(digestA.Count, Is.EqualTo(2));
                Assert.That(sitesA.Count, Is.EqualTo(2));
                Assert.That(digestA[0].BuildingEntityId, Is.EqualTo(ProductionBase));
                Assert.That(sitesA[0].BuildingEntityId, Is.EqualTo(SiteBase));
                Assert.That(receivedB[0].Player, Is.EqualTo(playerB));
                Assert.That(receivedB[0].Credits, Is.EqualTo(8888));
                Assert.That(digestB.Count, Is.EqualTo(1));
                Assert.That(sitesB.Count, Is.EqualTo(1));
                Assert.That(digestB[0].BuildingEntityId, Is.EqualTo(ProductionBase + 500));
                Assert.That(sitesB[0].BuildingEntityId, Is.EqualTo(SiteBase + 500));
            }
            finally
            {
                emitter.Dispose();
            }
        }

        [Test]
        public void MaximumSnapshot_SurvivesLossyLatency_ThroughFragmentation()
        {
            var profile = new ImpairmentProfile
            {
                Seed = 11,
                LatencyMs = 15,
                LossProbability = 0.05,
                ReorderJitterMs = 5
            };
            var rig = TransportTestSupport.CreateRig(profile, capacity: 1);
            var client = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, client, budgetMs: 15_000), Is.True);
            Assert.That(rig.ServerTransport.TryGetPlayerForSession(client.Session, out var player), Is.True);
            var server = rig.Host.Server;
            SpawnProductionBuildings(server, player, 128, ProductionBase);
            StartSites(server, player, 128, SiteBase);

            var received = 0;
            var digestCount = -1;
            var constructionCount = -1;
            var lastSiteId = 0UL;
            client.PlayerStateSyncReceived += (payload, queues, sites) =>
            {
                received++;
                digestCount = queues;
                constructionCount = sites;
                lastSiteId = client.GetPlayerStateSyncConstruction(sites - 1).BuildingEntityId;
            };

            var emitter = new PlayerStateSyncEmitter(server, rig.ServerTransport);
            try
            {
                emitter.OnTickCompleted(PlayerStateSyncEmitter.PeriodTicks);
                var elapsed = 0L;
                while (received == 0 && elapsed < 15_000)
                {
                    rig.Pump(5);
                    client.Pump(rig.Clock.NowMs);
                    elapsed += 5;
                }

                Assert.That(received, Is.EqualTo(1),
                    "reliable fragmentation reassembles the 3229-byte body under loss");
                Assert.That(digestCount, Is.EqualTo(128));
                Assert.That(constructionCount, Is.EqualTo(128));
                Assert.That(lastSiteId, Is.EqualTo(SiteBase + 127));
            }
            finally
            {
                emitter.Dispose();
            }
        }

        [Test]
        public void Attach_ImmediateChanges_EqualCountSwap_EmptyReplacement_AndPeriodic()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile(), capacity: 1);
            var emitter = new PlayerStateSyncEmitter(rig.Host.Server, rig.ServerTransport);
            var client = TransportTestSupport.CreateClient(rig);
            var received = new List<PlayerStateSyncPayload>();
            var siteCounts = new List<int>();
            var siteIds = new List<ulong>();
            client.PlayerStateSyncReceived += (payload, queues, sites) =>
            {
                received.Add(payload);
                siteCounts.Add(sites);
                siteIds.Add(sites > 0 ? client.GetPlayerStateSyncConstruction(0).BuildingEntityId : 0UL);
            };

            try
            {
                Assert.That(TransportTestSupport.PumpUntilEstablished(rig, client), Is.True);
                PumpUntil(rig, client, () => received.Count >= 1);
                Assert.That(received.Count, Is.EqualTo(1), "attach pushes a snapshot immediately");
                Assert.That(received[0].Tick, Is.EqualTo(0UL), "initial paused/not-yet-ticked snapshot uses tick 0");
                Assert.That(siteCounts[0], Is.EqualTo(0));

                Assert.That(rig.ServerTransport.TryGetPlayerForSession(client.Session, out var player), Is.True);
                var server = rig.Host.Server;

                // Start A: immediate (non-periodic) composition update.
                Assert.That(
                    server.Construction.TryStartExactConstruction(
                        SiteBase, player, new WorldPointMm(-10_000, -10_000), SiteFootprint,
                        ConstructionMethod.DozerWorker, 40, 0, out _, snapCenter: false),
                    Is.True);
                emitter.OnTickCompleted(1);
                PumpUntil(rig, client, () => received.Count >= 2);
                Assert.That(received.Count, Is.EqualTo(2), "a start triggers an out-of-cadence snapshot");
                Assert.That(siteCounts[1], Is.EqualTo(1));
                Assert.That(siteIds[1], Is.EqualTo(SiteBase));

                // Builder presence/freeze flag change: immediate even off cadence.
                const ulong builderId = 99_001;
                Assert.That(server.Construction.AssignBuilder(
                        builderId, BuilderKind.Dozer, SiteBase),
                    Is.EqualTo(BuilderAssignmentRejection.None));
                server.Construction.AdvanceTick(
                    new[] { new BuilderTickInput(builderId, new WorldPointMm(-10_000, -10_000), true) },
                    1);
                emitter.OnTickCompleted(2);
                PumpUntil(rig, client, () => received.Count >= 3);
                Assert.That(received.Count, Is.EqualTo(3),
                    "present-builder / freeze changes trigger an immediate snapshot");
                var progressed = client.GetPlayerStateSyncConstruction(0);
                Assert.That(progressed.PresentBuilders, Is.EqualTo(1));
                Assert.That(progressed.ProgressMilli, Is.GreaterThan((ushort)0));
                Assert.That(progressed.IsFrozen, Is.False);

                // Progress-only change with unchanged builders/flags: no immediate send.
                server.Construction.AdvanceTick(
                    new[] { new BuilderTickInput(builderId, new WorldPointMm(-10_000, -10_000), true) },
                    1);
                emitter.OnTickCompleted(3);
                rig.Pump(20);
                client.Pump(rig.Clock.NowMs);
                Assert.That(received.Count, Is.EqualTo(3),
                    "smooth progress alone must not push every tick");

                // Periodic tick 20 carries the progressed state.
                emitter.OnTickCompleted(20);
                PumpUntil(rig, client, () => received.Count >= 4);
                Assert.That(received.Count, Is.EqualTo(4));
                Assert.That(received[3].Tick, Is.EqualTo(20UL));
                var periodicSite = client.GetPlayerStateSyncConstruction(0);
                Assert.That(periodicSite.ProgressMilli, Is.GreaterThan(progressed.ProgressMilli));

                // Builder leaves: presence/freeze flag change immediate.
                server.Construction.AdvanceTick(
                    new[] { new BuilderTickInput(builderId, new WorldPointMm(150_000, 150_000), true) },
                    1);
                emitter.OnTickCompleted(21);
                PumpUntil(rig, client, () => received.Count >= 5);
                Assert.That(received.Count, Is.EqualTo(5),
                    "present-builder / freeze changes trigger an immediate snapshot");
                var frozen = client.GetPlayerStateSyncConstruction(0);
                Assert.That(frozen.PresentBuilders, Is.EqualTo(0));
                Assert.That(frozen.IsFrozen, Is.True);
                Assert.That(frozen.IsPowered, Is.True,
                    "a DozerWorker freeze is due to absent builders, not player LowPower");

                // Cancel(A) → Build(B) in the same tick: equal Count must still send.
                const ulong siteB = SiteBase + 1;
                Assert.That(server.Construction.TryCancel(SiteBase, out _), Is.True);
                Assert.That(
                    server.Construction.TryStartExactConstruction(
                        siteB, player, new WorldPointMm(20_000, 20_000), SiteFootprint,
                        ConstructionMethod.Modular, 40, 0, out _, snapCenter: false),
                    Is.True);
                emitter.OnTickCompleted(22);
                PumpUntil(rig, client, () => received.Count >= 6);
                Assert.That(received.Count, Is.EqualTo(6),
                    "equal counts do not prove the composition is unchanged");
                Assert.That(siteCounts[5], Is.EqualTo(1));
                Assert.That(siteIds[5], Is.EqualTo(siteB));

                // To empty list: one update replaces the whole previous list.
                Assert.That(server.Construction.TryCancel(siteB, out _), Is.True);
                emitter.OnTickCompleted(23);
                PumpUntil(rig, client, () => received.Count >= 7);
                Assert.That(received.Count, Is.EqualTo(7));
                Assert.That(siteCounts[6], Is.EqualTo(0), "an empty list replaces the previous active list");

                // A quiet tick changes nothing: no send.
                emitter.OnTickCompleted(24);
                rig.Pump(20);
                client.Pump(rig.Clock.NowMs);
                Assert.That(received.Count, Is.EqualTo(7));
            }
            finally
            {
                emitter.Dispose();
            }
        }

        [Test]
        public void RefusedSend_IsRetriedWithFreshAuthoritativeData()
        {
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var host = new LocalMatchHost();
            var serverAddress = pipe.CreateEndpoint();
            var innerServerCarrier = OwnDatagramCarrier.CreateServer(pipe, serverAddress, clock);
            var serverCarrier = new FailOnceCarrier(innerServerCarrier);
            var serverTransport = new ServerTransportHost(serverCarrier, host.Sessions, host.Server);
            var match = host.CreateSessionMatch(1);
            serverTransport.AutoJoinMatch = match;
            serverTransport.StartServer();
            var clientAddress = pipe.CreateEndpoint();
            var clientCarrier = OwnDatagramCarrier.CreateClient(pipe, clientAddress, serverAddress, clock);
            var endpoint = new ClientTransportEndpoint(clientCarrier);
            endpoint.Connect("virtual", 0);

            void Pump(long ms)
            {
                pipe.Advance(ms);
                clock.Advance(ms);
                serverTransport.Pump(clock.NowMs);
                endpoint.Pump(clock.NowMs);
            }

            var elapsed = 0L;
            while (endpoint.State != ClientTransportState.Established && elapsed < 5_000)
            {
                Pump(5);
                elapsed += 5;
            }

            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            Assert.That(serverTransport.TryGetPlayerForSession(endpoint.Session, out var player), Is.True);
            host.Server.Economy.SetCredits(player, 100);

            var payloads = new List<PlayerStateSyncPayload>();
            endpoint.PlayerStateSyncReceived += (payload, queues, sites) => payloads.Add(payload);
            var emitter = new PlayerStateSyncEmitter(host.Server, serverTransport);
            try
            {
                serverCarrier.FailNextControlSends = 1;
                host.Server.Economy.SetCredits(player, 250);
                emitter.OnTickCompleted(20);
                Pump(20);
                Assert.That(payloads.Count, Is.EqualTo(0), "the refused send delivered nothing");
                Assert.That(serverCarrier.FailedControlSends, Is.GreaterThan(0));

                // Next tick is not periodic and nothing changed: dirty state
                // forces the retry with the current authoritative credits.
                host.Server.Economy.SetCredits(player, 375);
                emitter.OnTickCompleted(21);
                Pump(50);
                Assert.That(payloads.Count, Is.EqualTo(1), "a refused send is retried on the next tick");
                Assert.That(payloads[0].Tick, Is.EqualTo(21UL));
                Assert.That(payloads[0].Credits, Is.EqualTo(375),
                    "the retry carries fresh data, not the replayed snapshot");
            }
            finally
            {
                emitter.Dispose();
                endpoint.GracefulDisconnect();
                serverTransport.Shutdown();
                serverCarrier.Dispose();
            }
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
