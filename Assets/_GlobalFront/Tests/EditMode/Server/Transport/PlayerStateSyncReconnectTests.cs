using System;
using GlobalFront.Client;
using GlobalFront.Client.Presentation;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.Server.Replication;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using GlobalFront.Tests.EditMode.Integration.Replication;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server.Transport
{
    /// <summary>
    /// Audit subpackage 3A (item 20) reconnect/resync contract: the old
    /// private snapshot is cleared at disconnect, and a fresh authoritative
    /// snapshot is pushed right after the reconnect response and on a resync
    /// request while tactical pause holds CurrentTick constant.
    /// </summary>
    [TestFixture]
    public sealed class PlayerStateSyncReconnectTests
    {
        private static void PumpUntil(
            TransportTestSupport.Rig rig,
            RemoteSliceSession session,
            Func<bool> condition,
            int budgetMs,
            bool tickHost = false)
        {
            var elapsed = 0;
            while (!condition() && elapsed < budgetMs)
            {
                if (tickHost)
                {
                    rig.Host.TickOnce();
                }

                rig.Pump(5);
                session.Pump(rig.Clock.NowMs);
                elapsed += 5;
            }
        }

        private static void DropEndpoint(
            TransportTestSupport.Rig rig,
            ClientTransportEndpoint endpoint)
        {
            Assert.That(
                rig.ServerTransport.Binder.TryGetTokenBySession(endpoint.Session, out var token),
                Is.True);
            Assert.That(
                rig.ServerTransport.Binder.TryGetByToken(token, out var binding),
                Is.True);
            endpoint.DropConnection(TransportDisconnectReason.TransportLost);
            rig.ServerCarrier.CloseConnection(binding.ConnectionId, TransportDisconnectReason.TransportLost);
            for (var pump = 0; pump < 5; pump++)
            {
                rig.Pump(5);
            }
        }

        [Test]
        public void ReconnectAndResync_WhilePaused_DeliverFreshSnapshot_AndClearOldState()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile());
            rig.Host.AttachReplication(
                new TransportReplicationAdapter(rig.ServerTransport),
                ServerReplicationEmitterConfig.Default);
            var address = rig.Pipe.CreateEndpoint();
            var carrier = OwnDatagramCarrier.CreateClient(
                rig.Pipe, address, TransportTestSupport.ServerAddressOf(rig), rig.Clock);
            var session = new RemoteSliceSession(carrier, rig.Clock);
            var emitter = new PlayerStateSyncEmitter(rig.Host.Server, rig.ServerTransport);
            try
            {
                session.Connect("virtual", 0);
                PumpUntil(rig, session, () => session.IsConnected, 5_000);

                var enemySession = rig.Host.CreateSession(rig.Host.CreateConnectionHandle());
                Assert.That(
                    rig.Host.TryJoinMatch(enemySession, rig.Match, out _),
                    Is.EqualTo(JoinResult.Assigned));
                Assert.That(
                    rig.Host.TryStartSessionMatch(
                        rig.Match,
                        TransportTestSupport.BuildMatchConfig(new PlayerId(1), new PlayerId(2)),
                        out _),
                    Is.True);
                PumpUntil(
                    rig,
                    session,
                    () => session.World.LiveCount == 2 && session.Receiver.IsWorldUsable,
                    5_000,
                    tickHost: true);

                var player = session.Endpoint.Player;
                Assert.That(player.IsValid, Is.True);
                var server = rig.Host.Server;
                server.Economy.SetCredits(player, 123);
                const ulong siteA = 77_001;
                const ulong siteB = 77_002;
                Assert.That(
                    server.Construction.TryStartExactConstruction(
                        siteA, player, new WorldPointMm(150_000, 150_000),
                        new BuildingFootprint(1000, 1000), ConstructionMethod.DozerWorker,
                        100_000, 0, out _, snapCenter: false),
                    Is.True);

                session.Bridge.ClearPlayerState();
                emitter.EmitSnapshot(session.Endpoint.Session, rig.Host.CurrentTick);
                PumpUntil(rig, session, () => session.Bridge.HasPlayerState, 5_000);
                Assert.That(session.Bridge.HasPlayerState, Is.True);
                Assert.That(session.Bridge.TryGetLatestPlayerState(
                    out var payload, out var queues, out var sites), Is.True);
                Assert.That(payload.Credits, Is.EqualTo(123));
                Assert.That(queues, Is.EqualTo(0));
                Assert.That(sites, Is.EqualTo(1));
                Assert.That(
                    session.Bridge.GetPlayerStateConstruction(0).BuildingEntityId,
                    Is.EqualTo(siteA));

                DropEndpoint(rig, session.Endpoint);
                Assert.That(rig.Host.IsPaused, Is.True, "the server pauses while the client is gone");
                Assert.That(session.Bridge.HasPlayerState, Is.False,
                    "disconnect clears old private data before any new sync");
                var pausedTick = rig.Host.CurrentTick;

                // Mutate authoritative state while the server stays paused.
                Assert.That(server.Construction.TryCancel(siteA, out _), Is.True);
                Assert.That(
                    server.Construction.TryStartExactConstruction(
                        siteB, player, new WorldPointMm(152_000, 150_000),
                        new BuildingFootprint(1000, 1000), ConstructionMethod.DozerWorker,
                        100_000, 0, out _, snapCenter: false),
                    Is.True);
                server.Economy.SetCredits(player, 456);

                Assert.That(session.TryReconnect(), Is.True);
                PumpUntil(
                    rig,
                    session,
                    () => session.IsConnected &&
                          session.Endpoint.Token != 0 &&
                          session.Receiver.IsWorldUsable &&
                          session.Bridge.HasPlayerState,
                    10_000);
                Assert.That(session.IsConnected, Is.True);
                Assert.That(session.Bridge.HasPlayerState, Is.True,
                    "PostSessionReattached pushes the current private snapshot while paused");
                Assert.That(rig.Host.CurrentTick, Is.EqualTo(pausedTick),
                    "no tick advanced during the paused reconnect");
                Assert.That(session.Bridge.TryGetLatestPlayerState(
                    out payload, out queues, out sites), Is.True);
                Assert.That(payload.Tick, Is.EqualTo(pausedTick),
                    "the fresh snapshot uses the paused CurrentTick (zero/equal tick is valid)");
                Assert.That(payload.Credits, Is.EqualTo(456));
                Assert.That(sites, Is.EqualTo(1));
                Assert.That(
                    session.Bridge.GetPlayerStateConstruction(0).BuildingEntityId,
                    Is.EqualTo(siteB),
                    "the new session sees the post-reconnect authoritative list, not old A");

                // Resync request (SnapshotRequest feedback) triggers another
                // fresh snapshot without advancing ticks.
                server.Economy.SetCredits(player, 789);
                session.Bridge.ClearPlayerState();
                var request = new ReplicationRequestWire(
                    ReplicationRequestWireKind.SnapshotRequest, 1, pausedTick, 0, 0);
                var requestBuffer = new byte[ReplicationRequestCodec.SizeBytes];
                Assert.That(
                    ReplicationRequestCodec.TryEncode(in request, requestBuffer, out var written),
                    Is.EqualTo(ReplicationRequestCodecResult.Ok));
                Assert.That(
                    session.Endpoint.TrySendReplicationFeedback(
                        TransportMessageType.ReplicationRequest, requestBuffer, written),
                    Is.True);
                PumpUntil(rig, session, () => session.Bridge.HasPlayerState, 5_000);
                Assert.That(session.Bridge.HasPlayerState, Is.True,
                    "a resync request receives a fresh private snapshot");
                Assert.That(session.Bridge.TryGetLatestPlayerState(out payload, out _, out _), Is.True);
                Assert.That(payload.Credits, Is.EqualTo(789));
                Assert.That(payload.Tick, Is.EqualTo(pausedTick));
            }
            finally
            {
                rig.Host.Resume();
                emitter.Dispose();
                session.Dispose();
            }
        }
    }
}
