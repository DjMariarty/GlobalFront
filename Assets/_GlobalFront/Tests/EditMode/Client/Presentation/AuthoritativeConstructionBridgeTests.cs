using System;
using System.Collections.Generic;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Reconnect;
using GlobalFront.Core.Snapshot;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Client.Presentation
{
    /// <summary>
    /// Audit subpackage 3A (item 20) client bridge contract: the validated
    /// owner snapshot atomically replaces the previous construction list
    /// (including the empty list), refuses foreign PlayerId, stale ticks,
    /// structural violations and old-session data, and accepts zero tick.
    /// </summary>
    [TestFixture]
    public sealed class AuthoritativeConstructionBridgeTests
    {
        private static readonly PlayerId AssignedPlayer = new PlayerId(2);
        private static readonly MatchId TestMatch = new MatchId(777);
        private const ulong TestToken = 0x5A5A_1234_ABCD_0001UL;

        private sealed class SnapshotEndpointSource
        {
            public ClientTransportEndpoint Endpoint;
            public ClientTransportReplicationBridge Bridge;
        }

        private static SnapshotEndpointSource CreateEstablished()
        {
            var carrier = new StubCarrier();
            var endpoint = new ClientTransportEndpoint(carrier);
            var response = new ReconnectResponse(
                ReconnectResult.Accepted, AssignedPlayer, TestMatch, 100UL, 1, TestToken);
            var buffer = new byte[ReconnectWireCodec.ResponseSizeBytes];
            Assert.That(ReconnectWireCodec.TryEncodeResponse(in response, buffer, out var written), Is.True);
            carrier.EnqueueMessage(buffer, written);
            endpoint.Pump(0);
            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            var receiver = new ClientReplicationReceiver(16);
            var bridge = new ClientTransportReplicationBridge(
                new NoopUplink(), receiver, ClientTransportReplicationBridgeConfig.Default);
            endpoint.PlayerStateSyncReceived += (payload, digestCount, constructionCount) =>
                bridge.HandlePlayerStateSync(endpoint, payload, digestCount, constructionCount);
            return new SnapshotEndpointSource { Endpoint = endpoint, Bridge = bridge };
        }

        private static void Deliver(
            SnapshotEndpointSource source,
            ulong tick,
            PlayerId player,
            PlayerQueueDigestEntry[] digest,
            PlayerConstructionDigestEntry[] sites,
            int credited = 500)
        {
            var payload = new PlayerStateSyncPayload(
                PlayerStateSyncCodec.Version, tick, player, credited, 0, 0, 0, false);
            var encode = new byte[PlayerStateSyncCodec.GetEncodedSize(digest.Length, sites.Length)];
            Assert.That(
                PlayerStateSyncCodec.Encode(encode, payload, digest, sites),
                Is.GreaterThan(0));
            // Feed through the endpoint decoder so the accessor contract is real.
            var carrier = (StubCarrier)source.Endpoint.Carrier;
            var framed = new byte[encode.Length + 32];
            var offset = MessageCodec.WriteHeader(
                framed, 0, TransportMessageType.PlayerStateSync, source.Endpoint.Token, 0);
            encode.CopyTo(framed, offset);
            carrier.EnqueueMessage(framed, offset + encode.Length);
            source.Endpoint.Pump(0);
        }

        private static PlayerConstructionDigestEntry Site(ulong id, ushort progress = 100)
        {
            return new PlayerConstructionDigestEntry(
                id, progress, 1, PlayerConstructionDigestEntry.FlagPowered);
        }

        private static void DeliverDuplicateSiteWire(
            SnapshotEndpointSource source, ulong tick, PlayerId player)
        {
            var payload = new PlayerStateSyncPayload(
                PlayerStateSyncCodec.Version, tick, player, 500, 0, 0, 0, false);
            var sites = new[] { Site(310), Site(311) };
            var encode = new byte[PlayerStateSyncCodec.GetEncodedSize(0, 2)];
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    encode, payload, Array.Empty<PlayerQueueDigestEntry>(), sites),
                Is.GreaterThan(0));
            // Overwrite the second construction entry's id with the first one.
            var secondIdOffset = PlayerStateSyncCodec.HeaderSizeBytes + 1 +
                PlayerStateSyncCodec.ConstructionEntrySizeBytes;
            for (var index = 0; index < 8; index++)
            {
                encode[secondIdOffset + index] = encode[PlayerStateSyncCodec.HeaderSizeBytes + 1 + index];
            }

            var carrier = (StubCarrier)source.Endpoint.Carrier;
            var framed = new byte[encode.Length + 32];
            var offset = MessageCodec.WriteHeader(
                framed, 0, TransportMessageType.PlayerStateSync, source.Endpoint.Token, 0);
            encode.CopyTo(framed, offset);
            carrier.EnqueueMessage(framed, offset + encode.Length);
            source.Endpoint.Pump(0);
        }

        [Test]
        public void OwnSnapshot_ReplacesConstructionList_Atomically_IncludingEmpty()
        {
            var source = CreateEstablished();
            Deliver(source, 10, AssignedPlayer,
                new[] { new PlayerQueueDigestEntry(100, 0, 0, 0) },
                new[] { Site(200), Site(201, 500) });
            Assert.That(source.Bridge.HasPlayerState, Is.True);
            Assert.That(source.Bridge.TryGetLatestPlayerState(out var payload, out var q, out var c), Is.True);
            Assert.That(payload.Tick, Is.EqualTo(10UL));
            Assert.That(q, Is.EqualTo(1));
            Assert.That(c, Is.EqualTo(2));
            Assert.That(source.Bridge.GetPlayerStateConstruction(1).BuildingEntityId, Is.EqualTo(201UL));

            // One update with only one different site replaces the whole list.
            Deliver(source, 11, AssignedPlayer,
                Array.Empty<PlayerQueueDigestEntry>(),
                new[] { Site(202, 25) });
            Assert.That(source.Bridge.TryGetLatestPlayerState(out _, out q, out c), Is.True);
            Assert.That(q, Is.EqualTo(0));
            Assert.That(c, Is.EqualTo(1));
            Assert.That(source.Bridge.GetPlayerStateConstruction(0).BuildingEntityId, Is.EqualTo(202UL));

            // Empty list replaces previous active data.
            Deliver(source, 12, AssignedPlayer,
                Array.Empty<PlayerQueueDigestEntry>(),
                Array.Empty<PlayerConstructionDigestEntry>());
            Assert.That(source.Bridge.TryGetLatestPlayerState(out _, out q, out c), Is.True);
            Assert.That(q, Is.EqualTo(0));
            Assert.That(c, Is.EqualTo(0));
        }

        [Test]
        public void ForeignPlayer_StaleTick_AndMalformedRecords_AreRefusedAtomically()
        {
            var source = CreateEstablished();
            Deliver(source, 20, AssignedPlayer,
                new[] { new PlayerQueueDigestEntry(100, 0, 0, 0) },
                new[] { Site(200, 400) });
            var rejectedBefore = source.Bridge.PlayerStateSyncRejectedCount;

            // Foreign PlayerId even with valid v2 payload.
            Deliver(source, 21, new PlayerId(1),
                Array.Empty<PlayerQueueDigestEntry>(),
                Array.Empty<PlayerConstructionDigestEntry>());
            Assert.That(source.Bridge.PlayerStateSyncRejectedCount, Is.EqualTo(rejectedBefore + 1));
            Assert.That(source.Bridge.PlayerStateTick, Is.EqualTo(20UL),
                "foreign state must not replace our state");

            // Older tick.
            Deliver(source, 19, AssignedPlayer,
                Array.Empty<PlayerQueueDigestEntry>(),
                Array.Empty<PlayerConstructionDigestEntry>());
            Assert.That(source.Bridge.PlayerStateSyncRejectedCount, Is.EqualTo(rejectedBefore + 2));
            Assert.That(source.Bridge.PlayerStateTick, Is.EqualTo(20UL));

            // Duplicate entity inside the construction section: the codec
            // refuses it before the endpoint raises the event, so the previous
            // snapshot stays intact.
            DeliverDuplicateSiteWire(source, 22, AssignedPlayer);
            Assert.That(source.Bridge.PlayerStateTick, Is.EqualTo(20UL));
            Assert.That(source.Bridge.TryGetLatestPlayerState(out _, out _, out var count), Is.True);
            Assert.That(count, Is.EqualTo(1));
            Assert.That(source.Bridge.GetPlayerStateConstruction(0).BuildingEntityId, Is.EqualTo(200UL));
            Assert.That(source.Bridge.GetPlayerStateConstruction(0).ProgressMilli, Is.EqualTo(400));

            // Equal tick and zero tick policy.
            Deliver(source, 20, AssignedPlayer,
                Array.Empty<PlayerQueueDigestEntry>(),
                new[] { Site(200, 450) });
            Assert.That(source.Bridge.GetPlayerStateConstruction(0).ProgressMilli, Is.EqualTo(450),
                "same-tick resend (e.g. resync) applies");
            source.Bridge.ClearPlayerState();
            Assert.That(source.Bridge.HasPlayerState, Is.False);
            Deliver(source, 0, AssignedPlayer,
                Array.Empty<PlayerQueueDigestEntry>(),
                Array.Empty<PlayerConstructionDigestEntry>());
            Assert.That(source.Bridge.HasPlayerState, Is.True);
            Assert.That(source.Bridge.PlayerStateTick, Is.EqualTo(0UL),
                "zero tick is accepted after a session reset");
            Deliver(source, 5, AssignedPlayer,
                Array.Empty<PlayerQueueDigestEntry>(),
                Array.Empty<PlayerConstructionDigestEntry>());
            Assert.That(source.Bridge.PlayerStateSyncRejectedCount, Is.EqualTo(rejectedBefore + 2),
                "tick 0 never blocks a newer legitimately-sent tick");
            Deliver(source, 0, AssignedPlayer,
                Array.Empty<PlayerQueueDigestEntry>(),
                Array.Empty<PlayerConstructionDigestEntry>());
            Assert.That(source.Bridge.PlayerStateTick, Is.EqualTo(5UL),
                "tick 0 is refused once a newer tick was accepted");
        }

        private sealed class NoopUplink : IReplicationUplink
        {
            public event Action<ulong, byte[], int> SnapshotPayloadReceived;

            public bool TrySendFeedback(ReplicationFeedbackKind kind, byte[] payload, int length) => true;
        }

        private sealed class StubCarrier : INetworkCarrier
        {
            private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();
            public TransportMetrics Metrics { get; } = new TransportMetrics();
            public ITransportClock Clock { get; } = new SystemTransportClock();
            public int EventQueueDepth => _events.Count;
            public void StartServer() { }
            public int ConnectToServer(string host, int port) => 1;
            public bool Send(int connectionId, TransportChannel channel, byte[] data, int offset, int length) => true;
            public void CloseConnection(int connectionId, TransportDisconnectReason reason) { }
            public void AssignSessionToken(int connectionId, ulong token) { }
            public void Shutdown(TransportDisconnectReason reason) { }
            public void Pump(long nowMs) { }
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

            public void EnqueueMessage(byte[] data, int length)
            {
                var copy = new byte[length];
                Array.Copy(data, 0, copy, 0, length);
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Message,
                    ConnectionId = 1,
                    Channel = TransportChannel.Control,
                    Data = copy,
                    Length = length,
                });
            }

            public void Dispose() { }
        }
    }
}
