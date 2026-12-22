using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Reconnect;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server.Transport
{
    /// <summary>
    /// Audit followup 3A P1 (items 20 and 22): incoming CommandAck and
    /// PlayerStateSync frames must belong to the established attachment and
    /// carry the endpoint's current non-zero session token. Regression tests
    /// drive the real framed decoder / endpoint and the real bridge/sink.
    /// </summary>
    [TestFixture]
    public sealed class ClientMessageSessionTokenTests
    {
        private static readonly PlayerId Player = new PlayerId(2);
        private static readonly SessionId TestSession =
            new SessionId(new Guid("11111111-2222-3333-4444-555555555555"));
        private static readonly MatchId TestMatch =
            new MatchId(new Guid("66666666-7777-8888-9999-aaaaaaaaaaaa"));

        private const ulong TokenA = 0xA1A1_0001_0002_0003UL;
        private const ulong TokenB = 0xB2B2_0004_0005_0006UL;

        private sealed class SyntheticCarrier : INetworkCarrier
        {
            private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();
            public readonly List<byte[]> Sent = new List<byte[]>();
            public ulong AcceptToken = TokenA;
            public ulong ReconnectToken = TokenB;
            public ulong Token;
            public int ConnectCalls;
            public TransportMetrics Metrics { get; } = new TransportMetrics();
            public ITransportClock Clock { get; } = new SystemTransportClock();
            public int EventQueueDepth => _events.Count;

            public void StartServer() { }

            public int ConnectToServer(string host, int port)
            {
                ConnectCalls++;
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Connected,
                    ConnectionId = 1,
                });
                return 1;
            }

            public bool Send(int connectionId, TransportChannel channel, byte[] data, int offset, int length)
            {
                var copy = new byte[length];
                Array.Copy(data, offset, copy, 0, length);
                Sent.Add(copy);
                if (length == ReconnectRequest.SizeBytes &&
                    data[offset] == ReconnectWireCodec.RequestOpcode)
                {
                    EnqueueReconnectAccepted(ReconnectToken);
                    return true;
                }

                if (MessageCodec.TryDecodeHeader(data, offset, length, out var header) ==
                    MessageError.None)
                {
                    if (header.Type == TransportMessageType.ConnectRequest)
                    {
                        EnqueueConnectAccept(AcceptToken);
                    }
                }

                return true;
            }

            public void CloseConnection(int connectionId, TransportDisconnectReason reason) { }
            public void AssignSessionToken(int connectionId, ulong token) => Token = token;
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

            public void ReturnEventBuffer(byte[] buffer) { }
            public void Dispose() { }

            public void EnqueueConnectAccept(ulong token)
            {
                var buffer = new byte[128];
                var offset = MessageCodec.WriteHeader(
                    buffer, 0, TransportMessageType.ConnectAccept,
                    TransportProtocol.HandshakeToken, 0);
                offset = MessageCodec.EncodeConnectAccept(
                    buffer, offset, new ConnectAcceptPayload
                    {
                        SessionToken = token,
                        Session = TestSession,
                        Match = TestMatch,
                        Player = Player,
                    });
                EnqueueRaw(buffer, offset);
            }

            public void EnqueueReconnectAccepted(ulong token)
            {
                var response = new ReconnectResponse(
                    GlobalFront.Core.Reconnect.ReconnectResult.Accepted,
                    Player,
                    TestMatch,
                    serverTick: 10UL,
                    activeKeyframeSeq: 1,
                    token: token);
                var buffer = new byte[ReconnectWireCodec.ResponseSizeBytes];
                Assert.That(
                    ReconnectWireCodec.TryEncodeResponse(in response, buffer, out var written),
                    Is.True);
                EnqueueRaw(buffer, written);
            }

            public void EnqueueRaw(byte[] data, int length, int connectionId = 1)
            {
                var copy = new byte[length];
                Array.Copy(data, copy, length);
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Message,
                    ConnectionId = connectionId,
                    Channel = TransportChannel.Control,
                    Data = copy,
                    Length = length,
                });
            }
        }

        private static ClientTransportEndpoint ConnectedEndpoint(
            SyntheticCarrier carrier, ulong expectedToken = TokenA)
        {
            var endpoint = new ClientTransportEndpoint(carrier);
            endpoint.Connect("virtual", 0);
            for (var pump = 0; pump < 8 && endpoint.State != ClientTransportState.Established; pump++)
            {
                endpoint.Pump(0);
            }

            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            Assert.That(endpoint.Token, Is.EqualTo(expectedToken));
            Assert.That(endpoint.Player, Is.EqualTo(Player));
            return endpoint;
        }

        private static ClientTransportEndpoint EstablishedZeroTokenEndpoint(SyntheticCarrier carrier)
        {
            var endpoint = new ClientTransportEndpoint(carrier);
            var response = new ReconnectResponse(
                GlobalFront.Core.Reconnect.ReconnectResult.Accepted,
                Player, TestMatch, 1UL, 1, token: 0UL);
            var buffer = new byte[ReconnectWireCodec.ResponseSizeBytes];
            Assert.That(
                ReconnectWireCodec.TryEncodeResponse(in response, buffer, out var written), Is.True);
            carrier.EnqueueRaw(buffer, written);
            endpoint.Pump(0);
            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            Assert.That(endpoint.Token, Is.Zero, "the synthetic stand is explicitly zero-token");
            return endpoint;
        }

        private static PlayerStateSyncPayload Payload(ulong tick, int credits)
        {
            return new PlayerStateSyncPayload(
                GlobalFront.Core.Economy.PlayerStateSyncCodec.Version,
                tick, Player, credits, 0, 0, 0, false);
        }

        private static byte[] SyncFrame(ulong token, ulong tick, int credits)
        {
            var payload = Payload(tick, credits);
            var body = new byte[GlobalFront.Core.Economy.PlayerStateSyncCodec.GetEncodedSize(0, 0)];
            Assert.That(
                GlobalFront.Core.Economy.PlayerStateSyncCodec.Encode(
                    body, payload, Array.Empty<GlobalFront.Core.Economy.PlayerQueueDigestEntry>()),
                Is.GreaterThan(0));
            var frame = new byte[body.Length + 32];
            var offset = MessageCodec.WriteHeader(
                frame, 0, TransportMessageType.PlayerStateSync, token, 0);
            body.CopyTo(frame, offset);
            return Trim(frame, offset + body.Length);
        }

        private static byte[] AckFrame(
            ulong token,
            PlayerId player,
            uint sequence,
            SessionRejection session,
            GlobalFront.Server.MatchCommandRejection command)
        {
            var frame = new byte[
                MessageCodec.GetHeaderSize(TransportMessageType.CommandAck) +
                MessageCodec.CommandAckSize];
            var offset = MessageCodec.WriteHeader(
                frame, 0, TransportMessageType.CommandAck, token, 0);
            offset = MessageCodec.EncodeCommandAck(frame, offset, new CommandAckPayload
            {
                Player = player,
                CommandSequence = sequence,
                Session = session,
                Command = command,
            });
            return Trim(frame, offset);
        }

        private static byte[] Trim(byte[] source, int length)
        {
            var result = new byte[length];
            Array.Copy(source, result, length);
            return result;
        }

        private static IssuedCommand StopCommand(uint sequence)
        {
            return new IssuedCommand(
                new CommandHeader(Player, sequence, 10, GlobalFront.Core.Commands.GameCommandType.Stop),
                new[] { new EntityId(1) },
                1,
                default,
                default,
                default);
        }

        private static ClientTransportEndpointAttachments Attach(
            ClientTransportEndpoint endpoint, bool withSink = false)
        {
            var receiver = new ClientReplicationReceiver(16);
            var bridge = new ClientTransportReplicationBridge(
                new NoopUplink(), receiver, ClientTransportReplicationBridgeConfig.Default);
            endpoint.PlayerStateSyncReceived += (payload, queues, sites) =>
                bridge.HandlePlayerStateSync(endpoint, payload, queues, sites);
            NetworkCommandChannel channel = null;
            UnitCommandChannelSink sink = null;
            if (withSink)
            {
                channel = new NetworkCommandChannel(endpoint);
                sink = new UnitCommandChannelSink(channel, timeoutMs: 5_000);
            }

            return new ClientTransportEndpointAttachments
            {
                Bridge = bridge,
                Channel = channel,
                Sink = sink,
            };
        }

        private sealed class ClientTransportEndpointAttachments
        {
            public ClientTransportReplicationBridge Bridge;
            public NetworkCommandChannel Channel;
            public UnitCommandChannelSink Sink;
        }

        private sealed class NoopUplink : IReplicationUplink
        {
            public event Action<ulong, byte[], int> SnapshotPayloadReceived;
            public bool TrySendFeedback(
                GlobalFront.Client.Replication.ReplicationFeedbackKind kind,
                byte[] payload,
                int length) => true;
        }

        [Test]
        public void PlayerStateSync_WrongOrZeroToken_IsDropped_ThenCorrectTokenApplies()
        {
            var carrier = new SyntheticCarrier();
            var endpoint = ConnectedEndpoint(carrier);
            var attachments = Attach(endpoint);
            var bridge = attachments.Bridge;

            var initial = SyncFrame(TokenA, 10UL, 500);
            carrier.EnqueueRaw(initial, initial.Length);
            endpoint.Pump(0);
            var correctAfterStart = bridge.PlayerStateSyncCount;
            Assert.That(correctAfterStart, Is.EqualTo(1));
            Assert.That(bridge.TryGetLatestPlayerState(out var initialPayload, out _), Is.True);
            Assert.That(initialPayload.Tick, Is.EqualTo(10UL));
            Assert.That(initialPayload.Credits, Is.EqualTo(500));

            var wrong = SyncFrame(TokenB, 11UL, 999);
            var droppedBefore = carrier.Metrics.DroppedMalformed;
            carrier.EnqueueRaw(wrong, wrong.Length);
            endpoint.Pump(0);

            Assert.That(carrier.Metrics.DroppedMalformed, Is.EqualTo(droppedBefore + 1));
            Assert.That(bridge.PlayerStateSyncCount, Is.EqualTo(correctAfterStart),
                "a foreign token must not publish to the bridge");
            Assert.That(bridge.PlayerStateSyncRejectedCount, Is.Zero);
            Assert.That(bridge.TryGetLatestPlayerState(out var payload, out _), Is.True);
            Assert.That(payload.Tick, Is.EqualTo(10UL));
            Assert.That(payload.Credits, Is.EqualTo(500));

            var zeroToken = SyncFrame(0UL, 12UL, 777);
            carrier.EnqueueRaw(zeroToken, zeroToken.Length);
            endpoint.Pump(0);
            Assert.That(carrier.Metrics.DroppedMalformed, Is.EqualTo(droppedBefore + 2));
            Assert.That(bridge.TryGetLatestPlayerState(out payload, out _), Is.True);
            Assert.That(payload.Tick, Is.EqualTo(10UL));

            var correct = SyncFrame(TokenA, 13UL, 777);
            carrier.EnqueueRaw(correct, correct.Length);
            endpoint.Pump(0);
            Assert.That(bridge.PlayerStateSyncCount, Is.EqualTo(correctAfterStart + 1));
            Assert.That(bridge.TryGetLatestPlayerState(out payload, out _), Is.True);
            Assert.That(payload.Tick, Is.EqualTo(13UL));
            Assert.That(payload.Credits, Is.EqualTo(777),
                "the next correctly-tokened snapshot still applies");
        }

        [Test]
        public void CommandAck_WrongToken_LeavesPendingAndCounters_ThenCorrectAckApplies()
        {
            var carrier = new SyntheticCarrier();
            var endpoint = ConnectedEndpoint(carrier);
            var attachments = Attach(endpoint, withSink: true);
            var sink = attachments.Sink;

            sink.Submit(StopCommand(1));
            var revision = sink.OutcomeRevision;
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));
            Assert.That(sink.SubmittedCount, Is.EqualTo(1));

            var wrongPositive = AckFrame(
                TokenB, Player, 1, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.None);
            carrier.EnqueueRaw(wrongPositive, wrongPositive.Length);
            endpoint.Pump(0);

            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));
            Assert.That(sink.SubmittedCount, Is.EqualTo(1));
            Assert.That(sink.RejectedCount, Is.Zero);
            Assert.That(sink.OutcomeRevision, Is.EqualTo(revision));

            var zeroAck = AckFrame(
                0UL, Player, 1, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.None);
            carrier.EnqueueRaw(zeroAck, zeroAck.Length);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));

            var correctPositive = AckFrame(
                TokenA, Player, 1, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.None);
            carrier.EnqueueRaw(correctPositive, correctPositive.Length);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(sink.PendingCount, Is.Zero);

            sink.Submit(StopCommand(2));
            var wrongNegative = AckFrame(
                TokenB, Player, 2, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.ConstructionRejected);
            carrier.EnqueueRaw(wrongNegative, wrongNegative.Length);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));
            Assert.That(sink.RejectedCount, Is.Zero);

            var correctNegative = AckFrame(
                TokenA, Player, 2, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.ConstructionRejected);
            carrier.EnqueueRaw(correctNegative, correctNegative.Length);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection,
                Is.EqualTo(GlobalFront.Server.MatchCommandRejection.ConstructionRejected));
            Assert.That(sink.RejectedCount, Is.EqualTo(1));
            Assert.That(sink.PendingCount, Is.Zero);
            sink.Dispose();
            attachments.Channel.Dispose();
        }

        [Test]
        public void ZeroTokenEndpoint_NeverAcceptsSyncOrAck_NoBypass()
        {
            var carrier = new SyntheticCarrier();
            var endpoint = EstablishedZeroTokenEndpoint(carrier);
            var attachments = Attach(endpoint, withSink: true);
            var sink = attachments.Sink;

            var sync = SyncFrame(0UL, 10UL, 500);
            carrier.EnqueueRaw(sync, sync.Length);
            endpoint.Pump(0);
            Assert.That(attachments.Bridge.HasPlayerState, Is.False,
                "a zero-token endpoint must not accept private sync");
            Assert.That(carrier.Metrics.DroppedMalformed, Is.EqualTo(1));

            sink.Submit(StopCommand(1));
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            var ack = AckFrame(
                0UL, Player, 1, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.None);
            carrier.EnqueueRaw(ack, ack.Length);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));
            Assert.That(carrier.Metrics.DroppedMalformed, Is.EqualTo(2));
            sink.Dispose();
            attachments.Channel.Dispose();
        }

        [Test]
        public void Reconnect_NewToken_RejectsOldTokenMessages_AndAcceptsNewToken()
        {
            var carrier = new SyntheticCarrier();
            var endpoint = ConnectedEndpoint(carrier);
            var attachments = Attach(endpoint, withSink: true);
            var sink = attachments.Sink;
            var bridge = attachments.Bridge;

            endpoint.DropConnection(TransportDisconnectReason.TransportLost);
            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Disconnected));
            endpoint.Reconnect("virtual", 0, 0UL);
            for (var pump = 0;
                 pump < 16 && (endpoint.State != ClientTransportState.Established ||
                               endpoint.Token != TokenB);
                 pump++)
            {
                endpoint.Pump(0);
            }

            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            Assert.That(endpoint.Token, Is.EqualTo(TokenB),
                "reconnect adopts the fresh token without changing the handshake order");

            var oldSync = SyncFrame(TokenA, 20UL, 111);
            carrier.EnqueueRaw(oldSync, oldSync.Length);
            endpoint.Pump(0);
            Assert.That(bridge.HasPlayerState, Is.False,
                "an old-token snapshot after reconnect is rejected");

            var newSync = SyncFrame(TokenB, 21UL, 222);
            carrier.EnqueueRaw(newSync, newSync.Length);
            endpoint.Pump(0);
            Assert.That(bridge.TryGetLatestPlayerState(out var payload, out _), Is.True);
            Assert.That(payload.Tick, Is.EqualTo(21UL));
            Assert.That(payload.Credits, Is.EqualTo(222));

            sink.Submit(StopCommand(1));
            var oldAck = AckFrame(
                TokenA, Player, 1, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.None);
            carrier.EnqueueRaw(oldAck, oldAck.Length);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));

            var newAck = AckFrame(
                TokenB, Player, 1, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.None);
            carrier.EnqueueRaw(newAck, newAck.Length);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(sink.PendingCount, Is.Zero);
            sink.Dispose();
            attachments.Channel.Dispose();
        }

        [Test]
        public void DifferentConnectionId_WithCorrectToken_IsStillIgnored()
        {
            var carrier = new SyntheticCarrier();
            var endpoint = ConnectedEndpoint(carrier);
            var attachments = Attach(endpoint, withSink: true);
            var sink = attachments.Sink;

            var sync = SyncFrame(TokenA, 10UL, 500);
            carrier.EnqueueRaw(sync, sync.Length, connectionId: 99);
            endpoint.Pump(0);
            Assert.That(attachments.Bridge.HasPlayerState, Is.False,
                "the connectionId filter remains ahead of token binding");

            sink.Submit(StopCommand(1));
            var ack = AckFrame(
                TokenA, Player, 1, SessionRejection.None,
                GlobalFront.Server.MatchCommandRejection.None);
            carrier.EnqueueRaw(ack, ack.Length, connectionId: 99);
            endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));

            // Same frames on the established connection id are accepted.
            carrier.EnqueueRaw(sync, sync.Length, connectionId: 1);
            carrier.EnqueueRaw(ack, ack.Length, connectionId: 1);
            endpoint.Pump(0);
            Assert.That(attachments.Bridge.HasPlayerState, Is.True);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            sink.Dispose();
            attachments.Channel.Dispose();
        }
    }
}
