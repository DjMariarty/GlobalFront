using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Presentation;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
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
    /// Audit followup 3A P2 (item 22): the command deadline is evaluated
    /// before incoming ACKs on the real runner PumpNetwork order, and both
    /// the sink and the network channel close cleanly on either Dispose order.
    /// </summary>
    [TestFixture]
    public sealed class CommandDeadlineAndDisposeFollowupTests
    {
        private static readonly PlayerId Player = new PlayerId(2);
        private static readonly SessionId TestSession =
            new SessionId(new Guid("11111111-2222-3333-4444-555555555555"));
        private static readonly MatchId TestMatch =
            new MatchId(new Guid("66666666-7777-8888-9999-aaaaaaaaaaaa"));
        private const ulong TestToken = 0xC3C3_1111_2222_3333UL;
        private const long LargeStartMs = 1_000_000_000L;

        private readonly List<GameObject> _created = new List<GameObject>();
        private readonly List<TacticalVerticalSliceRunner> _runners = new List<TacticalVerticalSliceRunner>();
        private readonly List<RemoteSliceSession> _sessions = new List<RemoteSliceSession>();

        [TearDown]
        public void TearDown()
        {
            for (var index = 0; index < _runners.Count; index++)
            {
                _runners[index]?.Shutdown();
            }

            _runners.Clear();
            for (var index = 0; index < _sessions.Count; index++)
            {
                _sessions[index]?.Dispose();
            }

            _sessions.Clear();
            for (var index = 0; index < _created.Count; index++)
            {
                if (_created[index] != null)
                {
                    Object.DestroyImmediate(_created[index]);
                }
            }

            _created.Clear();
        }

        private sealed class SyntheticCarrier : INetworkCarrier
        {
            private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();
            private readonly ITransportClock _clock;
            private ulong _token;
            public readonly List<byte[]> SentFrames = new List<byte[]>();
            public int CommandSendCount;
            public TransportMetrics Metrics { get; } = new TransportMetrics();
            public ITransportClock Clock => _clock;
            public int EventQueueDepth => _events.Count;

            public SyntheticCarrier(ITransportClock clock)
            {
                _clock = clock;
            }

            public void StartServer() { }

            public int ConnectToServer(string host, int port)
            {
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Connected,
                    ConnectionId = 1,
                });
                return 1;
            }

            public bool Send(int connectionId, TransportChannel channel, byte[] data, int offset, int length)
            {
                if (MessageCodec.TryDecodeHeader(data, offset, length, out var header) !=
                    MessageError.None)
                {
                    return false;
                }

                switch (header.Type)
                {
                    case TransportMessageType.ConnectRequest:
                        EnqueueMessage(buffer =>
                        {
                            var write = MessageCodec.WriteHeader(
                                buffer, 0, TransportMessageType.ConnectAccept,
                                TransportProtocol.HandshakeToken, 0);
                            return MessageCodec.EncodeConnectAccept(
                                buffer, write, new ConnectAcceptPayload
                                {
                                    SessionToken = TestToken,
                                    Session = TestSession,
                                    Match = TestMatch,
                                    Player = Player,
                                });
                        });
                        break;
                    case TransportMessageType.Ping:
                        if (MessageCodec.TryDecodePingPong(
                                data, header.PayloadOffset, length, out var timestamp))
                        {
                            EnqueueMessage(buffer =>
                            {
                                var write = MessageCodec.WriteHeader(
                                    buffer, 0, TransportMessageType.Pong, _token, 0);
                                return MessageCodec.EncodePingPong(buffer, write, timestamp);
                            });
                        }

                        break;
                    case TransportMessageType.Command:
                        CommandSendCount++;
                        var copy = new byte[length];
                        Array.Copy(data, offset, copy, 0, length);
                        SentFrames.Add(copy);
                        break;
                }

                return true;
            }

            public void CloseConnection(int connectionId, TransportDisconnectReason reason) { }
            public void AssignSessionToken(int connectionId, ulong token) => _token = token;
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

            private void EnqueueMessage(Func<byte[], int> encode)
            {
                var buffer = new byte[256];
                var length = encode(buffer);
                var copy = new byte[length];
                Array.Copy(buffer, copy, length);
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Message,
                    ConnectionId = 1,
                    Channel = TransportChannel.Control,
                    Data = copy,
                    Length = length,
                });
            }

            public void EnqueueAck(
                ulong token,
                PlayerId player,
                uint sequence,
                SessionRejection session,
                MatchCommandRejection command)
            {
                var buffer = new byte[
                    MessageCodec.GetHeaderSize(TransportMessageType.CommandAck) +
                    MessageCodec.CommandAckSize];
                var offset = MessageCodec.WriteHeader(
                    buffer, 0, TransportMessageType.CommandAck, token, 0);
                offset = MessageCodec.EncodeCommandAck(buffer, offset, new CommandAckPayload
                {
                    Player = player,
                    CommandSequence = sequence,
                    Session = session,
                    Command = command,
                });
                var length = offset;
                var copy = new byte[length];
                Array.Copy(buffer, copy, length);
                _events.Enqueue(new TransportEvent
                {
                    Type = TransportEventType.Message,
                    ConnectionId = 1,
                    Channel = TransportChannel.Control,
                    Data = copy,
                    Length = length,
                });
            }
        }

        private sealed class Fixture
        {
            public VirtualTransportClock Clock;
            public SyntheticCarrier Carrier;
            public ClientTransportEndpoint Endpoint;
            public RemoteSliceSession Session;
            public NetworkCommandChannel Channel;
            public TacticalVerticalSliceRunner Runner;
            public UnitCommandChannelSink Sink;
        }

        private Fixture CreateEndpointFixture()
        {
            var clock = new VirtualTransportClock();
            var carrier = new SyntheticCarrier(clock);
            var endpoint = new ClientTransportEndpoint(carrier);
            endpoint.Connect("virtual", 0);
            for (var pump = 0; pump < 8 && endpoint.State != ClientTransportState.Established; pump++)
            {
                endpoint.Pump(0);
            }

            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            Assert.That(endpoint.Token, Is.EqualTo(TestToken));
            var channel = new NetworkCommandChannel(endpoint);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 5_000);
            return new Fixture
            {
                Clock = clock,
                Carrier = carrier,
                Endpoint = endpoint,
                Channel = channel,
                Sink = sink,
            };
        }

        private Fixture CreateRunnerFixture()
        {
            var clock = new VirtualTransportClock();
            var carrier = new SyntheticCarrier(clock);
            var session = new RemoteSliceSession(carrier, clock);
            _sessions.Add(session);
            session.Connect("virtual", 0);
            for (var pump = 0; pump < 12 && !session.IsConnected; pump++)
            {
                session.Pump(clock.NowMs);
            }

            Assert.That(session.IsConnected, Is.True);
            Assert.That(session.Endpoint.Token, Is.EqualTo(TestToken));
            var go = new GameObject("CommandDeadlineFollowup_Runner");
            _created.Add(go);
            var runner = go.AddComponent<TacticalVerticalSliceRunner>();
            _runners.Add(runner);
            runner.InitializeDedicatedClient(session, createVisuals: false, autoStartRealTime: false);
            return new Fixture
            {
                Clock = clock,
                Carrier = carrier,
                Endpoint = session.Endpoint,
                Session = session,
                Runner = runner,
                Sink = runner.CommandSink,
            };
        }

        private static IssuedCommand StopCommand(uint sequence)
        {
            return new IssuedCommand(
                new CommandHeader(Player, sequence, 10, GameCommandType.Stop),
                new[] { new EntityId(1) },
                1,
                default,
                default,
                default);
        }

        private static CommandHeader Header(uint sequence)
        {
            return new CommandHeader(Player, sequence, 10, GameCommandType.Stop);
        }

        [TestCase(5099L, false, CommandOutcomeState.Accepted)]
        [TestCase(5100L, false, CommandOutcomeState.Unknown)]
        [TestCase(5101L, false, CommandOutcomeState.Unknown)]
        [TestCase(5099L, true, CommandOutcomeState.Rejected)]
        [TestCase(5100L, true, CommandOutcomeState.Unknown)]
        [TestCase(5101L, true, CommandOutcomeState.Unknown)]
        public void RunnerPumpNetwork_ClosesDeadlineBeforeIncomingAck(
            long ackAtMs, bool negativeAck, CommandOutcomeState expected)
        {
            var fixture = CreateRunnerFixture();
            var runner = fixture.Runner;
            var sink = fixture.Sink;

            runner.PumpNetwork(100L);
            sink.Submit(StopCommand(1));
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));
            Assert.That(runner.CurrentTick, Is.Zero,
                "no simulation tick advances; only the monotonic network clock moves");

            fixture.Carrier.EnqueueAck(
                fixture.Endpoint.Token,
                Player,
                1,
                SessionRejection.None,
                negativeAck ? MatchCommandRejection.ConstructionRejected : MatchCommandRejection.None);
            runner.PumpNetwork(ackAtMs);

            Assert.That(sink.LastOutcome, Is.EqualTo(expected));
            Assert.That(sink.PendingCount, Is.Zero);
            Assert.That(sink.SubmittedCount, Is.EqualTo(1));
            if (expected == CommandOutcomeState.Unknown)
            {
                Assert.That(sink.RejectedCount, Is.Zero,
                    "a late answer including a negative one is Unknown, never Rejected");
                Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.None));
            }
            else if (expected == CommandOutcomeState.Rejected)
            {
                Assert.That(sink.RejectedCount, Is.EqualTo(1));
                Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            }
            else
            {
                Assert.That(sink.RejectedCount, Is.Zero);
                Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.None));
            }
        }

        [Test]
        public void LargeFirstClockValue_PreservesCorrectSendDeadline()
        {
            var before = CreateRunnerFixture();
            before.Runner.PumpNetwork(LargeStartMs);
            before.Sink.Submit(StopCommand(1));
            before.Carrier.EnqueueAck(
                before.Endpoint.Token, Player, 1, SessionRejection.None,
                MatchCommandRejection.None);
            before.Runner.PumpNetwork(LargeStartMs + 4_999L);
            Assert.That(before.Sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted),
                "deadline must be anchored to the large send clock, not to a zero initial clock");

            var onBoundary = CreateRunnerFixture();
            onBoundary.Runner.PumpNetwork(LargeStartMs);
            onBoundary.Sink.Submit(StopCommand(1));
            onBoundary.Carrier.EnqueueAck(
                onBoundary.Endpoint.Token, Player, 1, SessionRejection.None,
                MatchCommandRejection.None);
            onBoundary.Runner.PumpNetwork(LargeStartMs + 5_000L);
            Assert.That(onBoundary.Sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown));
        }

        [Test]
        public void SinkDispose_ClosesPendingUnknownBeforeClearing_AndIsIdempotent()
        {
            var fixture = CreateEndpointFixture();
            var sink = fixture.Sink;
            sink.Submit(StopCommand(1));
            var revision = sink.OutcomeRevision;
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));

            sink.Dispose();

            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown));
            Assert.That(sink.PendingCount, Is.Zero);
            Assert.That(sink.OutcomeRevision, Is.GreaterThan(revision));
            Assert.That(sink.RejectedCount, Is.Zero);
            Assert.That(sink.SubmittedCount, Is.EqualTo(1));
            var revisionAfterDispose = sink.OutcomeRevision;

            sink.Dispose();
            Assert.That(sink.OutcomeRevision, Is.EqualTo(revisionAfterDispose),
                "a repeated sink Dispose is a no-op");

            fixture.Carrier.EnqueueAck(
                fixture.Endpoint.Token, Player, 1, SessionRejection.None,
                MatchCommandRejection.None);
            fixture.Endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown),
                "a late ACK cannot revive a disposed sink");
            Assert.That(sink.PendingCount, Is.Zero);
            Assert.That(sink.RejectedCount, Is.Zero);
        }

        [Test]
        public void CompletedOutcome_SurvivesBothDisposeOrders_WithoutDoubleCount()
        {
            var fixture = CreateEndpointFixture();
            var sink = fixture.Sink;
            sink.Submit(StopCommand(1));
            fixture.Carrier.EnqueueAck(
                fixture.Endpoint.Token, Player, 1, SessionRejection.None,
                MatchCommandRejection.None);
            fixture.Endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            var revision = sink.OutcomeRevision;

            fixture.Channel.Dispose();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted),
                "closing the channel does not rewrite a completed result");
            Assert.That(sink.OutcomeRevision, Is.EqualTo(revision));
            sink.Dispose();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(sink.OutcomeRevision, Is.EqualTo(revision));
            Assert.That(sink.RejectedCount, Is.Zero);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DisposeOrders_ClosePendingOnce_AndIgnoreLateAck(bool channelFirst)
        {
            var fixture = CreateEndpointFixture();
            var channel = new NetworkCommandChannel(fixture.Endpoint);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 5_000);
            sink.Submit(StopCommand(1));
            var revision = sink.OutcomeRevision;

            if (channelFirst)
            {
                channel.Dispose();
            }
            else
            {
                sink.Dispose();
            }

            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown));
            Assert.That(sink.PendingCount, Is.Zero);
            Assert.That(sink.RejectedCount, Is.Zero);
            var revisionAfterFirst = sink.OutcomeRevision;
            Assert.That(revisionAfterFirst, Is.GreaterThan(revision));

            if (channelFirst)
            {
                sink.Dispose();
            }
            else
            {
                channel.Dispose();
            }

            Assert.That(sink.OutcomeRevision, Is.EqualTo(revisionAfterFirst),
                "the second release must not double-process the already closed pending attempt");
            Assert.That(sink.RejectedCount, Is.Zero);
            channel.Dispose();
            sink.Dispose();
            Assert.That(sink.OutcomeRevision, Is.EqualTo(revisionAfterFirst));

            fixture.Carrier.EnqueueAck(
                fixture.Endpoint.Token, Player, 1, SessionRejection.None,
                MatchCommandRejection.None);
            fixture.Endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown));
            Assert.That(sink.RejectedCount, Is.Zero);
        }

        [Test]
        public void ClosedChannel_RefusesNewSendLocally_AndCompletedResultIsPreserved()
        {
            var fixture = CreateEndpointFixture();
            var channel = new NetworkCommandChannel(fixture.Endpoint);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 5_000);
            channel.Dispose();

            var sendsBefore = fixture.Carrier.CommandSendCount;
            var direct = channel.TrySubmitStop(Header(1), new[] { new EntityId(1) });
            Assert.That(direct, Is.EqualTo(MatchCommandRejection.SessionRejected));
            Assert.That(channel.LastSessionRejection, Is.EqualTo(SessionRejection.SessionClosed));
            Assert.That(fixture.Carrier.CommandSendCount, Is.EqualTo(sendsBefore),
                "a disposed channel must not reach the transport");

            sink.Submit(StopCommand(2));
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.SessionRejected));
            Assert.That(sink.LastSessionRejection, Is.EqualTo(SessionRejection.SessionClosed));
            Assert.That(sink.SubmittedCount, Is.Zero);
            Assert.That(sink.RejectedCount, Is.EqualTo(1));
            Assert.That(sink.PendingCount, Is.Zero);
            Assert.That(fixture.Carrier.CommandSendCount, Is.EqualTo(sendsBefore),
                "sink submission through a closed channel is a local refusal");

            fixture.Carrier.EnqueueAck(
                fixture.Endpoint.Token, Player, 2, SessionRejection.None,
                MatchCommandRejection.None);
            fixture.Endpoint.Pump(0);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected),
                "no ACK listener remains after channel Dispose");
            Assert.That(sink.RejectedCount, Is.EqualTo(1));
            sink.Dispose();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected),
                "completed rejection keeps its outcome through Dispose");
        }
    }
}
