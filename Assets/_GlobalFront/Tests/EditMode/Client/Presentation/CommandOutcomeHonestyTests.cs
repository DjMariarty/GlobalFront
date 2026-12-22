using System;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Reconnect;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using GlobalFront.Tests.EditMode.Server;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using UnityEngine.UI;
using EntityId = GlobalFront.Core.Model.EntityId;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.Presentation
{
    /// <summary>
    /// Audit subpackage 3A (item 22): the HUD must show the honest result of
    /// the newest command attempt — None, Sent, Accepted, Rejected, Unknown —
    /// across a real VirtualNetworkPipe path and synthetic ACK edge cases,
    /// without confusing channel hand-off, authoritative admission and later
    /// execution, and without leaking allocations on the tracker hot path.
    /// </summary>
    [TestFixture]
    public sealed class CommandOutcomeHonestyTests
    {
        private static readonly PlayerId Player = new PlayerId(2);
        private const byte Local = 1;
        private const ulong TestToken = 0x6B6B_9876_5432_0001UL;

        private readonly List<GameObject> _created = new List<GameObject>();
        private GameObject _hudRoot;
        private UnitViewPool _pool;
        private ClientReplicationWorld _world;
        private UnitViewTickBuffer _buffer;
        private UnitViewBinder _binder;
        private UnitSelectionController _selection;

        [SetUp]
        public void SetUp()
        {
            _hudRoot = new GameObject("CommandOutcomeHonestyTests_Root");
            _created.Add(_hudRoot);
            _pool = new UnitViewPool(_hudRoot.transform);
            _world = new ClientReplicationWorld(64);
            _buffer = new UnitViewTickBuffer(64, 0.05);
            _binder = new UnitViewBinder(_pool, _world, _buffer);
            _selection = new UnitSelectionController(
                _binder, _world, new PlayerId(Local), blueprints: DefaultBlueprintCatalog.Create());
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

        private SelectionHudPresenter BuildHud(UnitCommandChannelSink sink)
        {
            var hudObject = new GameObject("Hud");
            hudObject.transform.SetParent(_hudRoot.transform, false);
            var presenter = hudObject.AddComponent<SelectionHudPresenter>();
            Assert.That(presenter.Build(), Is.True);
            var state = new SelectionHudState(_selection, _world)
            {
                CommandFeedback = sink,
            };
            presenter.Configure(state);
            return presenter;
        }

        private static IssuedCommand StopCommand(
            PlayerId player,
            uint sequence,
            ulong tick = 10,
            params EntityId[] entities)
        {
            var copy = new EntityId[entities?.Length ?? 0];
            if (entities != null)
            {
                Array.Copy(entities, copy, entities.Length);
            }

            return new IssuedCommand(
                new CommandHeader(player, sequence, tick, GameCommandType.Stop),
                copy,
                copy.Length,
                default,
                default,
                default);
        }

        private static IssuedCommand AssignBuilderCommand(
            PlayerId player,
            uint sequence,
            EntityId builder,
            EntityId site)
        {
            return new IssuedCommand(
                new CommandHeader(player, sequence, 10, GameCommandType.AssignBuilder),
                Array.Empty<EntityId>(),
                0,
                default,
                site,
                default,
                builder: builder);
        }

        private static TransportEvent MessageEvent(byte[] data, int length, int connectionId = 1)
        {
            return new TransportEvent
            {
                Type = TransportEventType.Message,
                ConnectionId = connectionId,
                Channel = TransportChannel.Control,
                Data = data,
                Length = length,
            };
        }

        private sealed class StubCarrier : INetworkCarrier
        {
            private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();
            public readonly List<byte[]> Sent = new List<byte[]>();
            public bool CaptureSends;
            public bool SendResult = true;
            public TransportMetrics Metrics { get; } = new TransportMetrics();
            public ITransportClock Clock { get; } = new SystemTransportClock();
            public int EventQueueDepth => _events.Count;
            public void StartServer() { }
            public int ConnectToServer(string host, int port) => 1;
            public bool Send(int connectionId, TransportChannel channel, byte[] data, int offset, int length)
            {
                if (CaptureSends)
                {
                    var copy = new byte[length];
                    Array.Copy(data, offset, copy, 0, length);
                    Sent.Add(copy);
                }

                return SendResult;
            }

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

            public void ReturnEventBuffer(byte[] buffer) { }
            public void Enqueue(TransportEvent evt) => _events.Enqueue(evt);
            public void Dispose() { }
        }

        private static ClientTransportEndpoint EstablishedEndpoint(StubCarrier carrier, PlayerId? player = null)
        {
            var endpoint = new ClientTransportEndpoint(carrier);
            var response = new ReconnectResponse(
                GlobalFront.Core.Reconnect.ReconnectResult.Accepted,
                player ?? new PlayerId(2),
                new MatchId(9),
                serverTick: 1,
                activeKeyframeSeq: 1,
                token: TestToken);
            var buffer = new byte[ReconnectWireCodec.ResponseSizeBytes];
            Assert.That(
                ReconnectWireCodec.TryEncodeResponse(in response, buffer, out var written),
                Is.True);
            var copy = new byte[written];
            Array.Copy(buffer, copy, written);
            carrier.Enqueue(MessageEvent(copy, copy.Length));
            endpoint.Pump(0);
            Assert.That(endpoint.State, Is.EqualTo(ClientTransportState.Established));
            return endpoint;
        }

        private static byte[] BuildAckFrame(
            ulong token,
            PlayerId player,
            uint sequence,
            SessionRejection session,
            MatchCommandRejection command)
        {
            var frame = new byte[MessageCodec.GetHeaderSize(TransportMessageType.CommandAck) + MessageCodec.CommandAckSize];
            var offset = MessageCodec.WriteHeader(
                frame, 0, TransportMessageType.CommandAck, token, 0);
            offset = MessageCodec.EncodeCommandAck(frame, offset, new CommandAckPayload
            {
                Player = player,
                CommandSequence = sequence,
                Session = session,
                Command = command,
            });
            var exact = new byte[offset];
            Array.Copy(frame, exact, offset);
            return exact;
        }

        private static void DeliverAck(
            StubCarrier carrier,
            ClientTransportEndpoint endpoint,
            PlayerId player,
            uint sequence,
            SessionRejection session,
            MatchCommandRejection command)
        {
            var frame = BuildAckFrame(endpoint.Token, player, sequence, session, command);
            carrier.Enqueue(MessageEvent(frame, frame.Length));
            endpoint.Pump(0);
        }

        private sealed class FakeImmediateChannel : ICommandChannel, ICommandChannelDiagnostics
        {
            public MatchCommandRejection Result;
            public SessionRejection SessionResult;
            public int Calls;
            public SessionRejection LastSessionRejection => SessionResult;
            private MatchCommandRejection Done() { Calls++; return Result; }
            public MatchCommandRejection TrySubmitMove(CommandHeader h, EntityId[] e, WorldPointMm d, FormationSpec f) => Done();
            public MatchCommandRejection TrySubmitAttack(CommandHeader h, EntityId[] a, EntityId t) => Done();
            public MatchCommandRejection TrySubmitStop(CommandHeader h, EntityId[] e) => Done();
            public MatchCommandRejection TrySubmitBuild(CommandHeader h, EntityId b, BlueprintId bp, int x, int z) => Done();
            public MatchCommandRejection TrySubmitProduce(CommandHeader h, EntityId f, BlueprintId bp) => Done();
            public MatchCommandRejection TrySubmitCancel(CommandHeader h, EntityId t, int s) => Done();
            public MatchCommandRejection TrySubmitAssignBuilder(CommandHeader h, EntityId b, EntityId s) => Done();
        }

        [Test]
        public void ImmediateChannel_DistinguishesAcceptedAndRejected_AndCountsEachOnce()
        {
            var channel = new FakeImmediateChannel { Result = MatchCommandRejection.None };
            var sink = new UnitCommandChannelSink(channel);
            var hud = BuildHud(sink);
            hud.ManualUpdate();
            Assert.That(hud.DisplayedRejection, Is.EqualTo("--"));
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.None));

            sink.Submit(StopCommand(Player, 1, 10, new EntityId(1)));
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(sink.SubmittedCount, Is.EqualTo(1));
            Assert.That(sink.RejectedCount, Is.EqualTo(0));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Accepted"));
            Assert.That(hud.DisplayedIssued, Is.EqualTo("1"));
            Assert.That(hud.DisplayedRefused, Is.EqualTo("0"));

            channel.Result = MatchCommandRejection.NotEntityOwner;
            channel.SessionResult = SessionRejection.None;
            sink.Submit(StopCommand(Player, 2, 11, new EntityId(1)));
            sink.Submit(StopCommand(Player, 3, 12, new EntityId(1)));
            hud.ManualUpdate();
            Assert.That(sink.AttemptedCount, Is.EqualTo(3));
            Assert.That(sink.SubmittedCount, Is.EqualTo(1));
            Assert.That(sink.RejectedCount, Is.EqualTo(2),
                "two commands in one frame count two refusals, not one");
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.NotEntityOwner));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Not your unit"));
            Assert.That(hud.DisplayedRefused, Is.EqualTo("2"));
        }

        [Test]
        public void RealVirtualPipe_SentThenAccepted_AndServerSessionRefusalPriority()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile(), capacity: 2);
            var client = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, client), Is.True);
            Assert.That(rig.ServerTransport.TryGetPlayerForSession(client.Session, out var player), Is.True);

            var placeholder = rig.Host.CreateSession(rig.Host.CreateConnectionHandle());
            Assert.That(rig.Host.TryJoinMatch(placeholder, rig.Match, out var other), Is.EqualTo(JoinResult.Assigned));
            Assert.That(
                rig.Host.TryStartSessionMatch(
                    rig.Match,
                    TransportTestSupport.BuildMatchConfig(player, other),
                    out _),
                Is.True);
            rig.Host.Resume();

            var server = rig.Host.Server;
            var snapshots = new ServerUnitSnapshot[16];
            var count = server.CopySnapshots(snapshots);
            var ownEntity = default(EntityId);
            for (var index = 0; index < count; index++)
            {
                if (snapshots[index].Owner == player)
                {
                    ownEntity = snapshots[index].Entity;
                    break;
                }
            }

            Assert.That(ownEntity.IsValid, Is.True);

            var channel = new NetworkCommandChannel(client);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 1_000);
            var hud = BuildHud(sink);
            var transitions = new List<CommandOutcomeState>();
            var rawAcks = new List<CommandAckPayload>();
            channel.CommandResultReceived += ack => rawAcks.Add(ack);

            void PumpUntil(Func<bool> condition)
            {
                var elapsed = 0;
                while (!condition() && elapsed < 5_000)
                {
                    rig.Pump(5);
                    client.Pump(rig.Clock.NowMs);
                    elapsed += 5;
                }
            }

            // None → Sent → Accepted without a second command.
            hud.ManualUpdate();
            transitions.Add(sink.LastOutcome);
            Assert.That(hud.DisplayedRejection, Is.EqualTo("--"));

            sink.Submit(StopCommand(player, 1, server.CurrentTick + 1, ownEntity));
            transitions.Add(sink.LastOutcome);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Sent"));
            Assert.That(sink.SubmittedCount, Is.EqualTo(1));
            Assert.That(rawAcks.Count, Is.EqualTo(0));

            PumpUntil(() => sink.LastOutcome != CommandOutcomeState.Sent);
            transitions.Add(sink.LastOutcome);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Accepted"));
            Assert.That(rawAcks.Count, Is.EqualTo(1));
            Assert.That(rawAcks[0].Session, Is.EqualTo(SessionRejection.None));
            Assert.That(rawAcks[0].Command, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(rawAcks[0].CommandSequence, Is.EqualTo(1u));
            Assert.That(sink.RejectedCount, Is.EqualTo(0));

            // Valid command while paused is refused at session admission;
            // session reason takes priority and the raw ACK carries it.
            rig.Host.Pause();
            sink.Submit(StopCommand(player, 2, server.CurrentTick + 1, ownEntity));
            PumpUntil(() => sink.LastOutcome != CommandOutcomeState.Sent);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(rawAcks.Count, Is.EqualTo(2));
            Assert.That(rawAcks[1].Session, Is.EqualTo(SessionRejection.MatchNotRunning));
            Assert.That(sink.LastSessionRejection, Is.EqualTo(SessionRejection.MatchNotRunning));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Match paused"));
            rig.Host.Resume();

            // Duplicate sequence: first accepts, second ACK is the actual
            // DuplicateSequence match rejection.
            sink.Submit(StopCommand(player, 3, server.CurrentTick + 1, ownEntity));
            PumpUntil(() => sink.LastOutcome != CommandOutcomeState.Sent);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            sink.Submit(StopCommand(player, 3, server.CurrentTick + 1, ownEntity));
            PumpUntil(() => sink.LastOutcome != CommandOutcomeState.Sent);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.DuplicateSequence));
            Assert.That(sink.LastSessionRejection, Is.EqualTo(SessionRejection.None));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Duplicate order"));

            // Unknown target: the real server code is shown.
            var acksBeforeUnknown = rawAcks.Count;
            sink.Submit(StopCommand(player, 4, server.CurrentTick + 1, new EntityId(900_000)));
            PumpUntil(() => sink.LastOutcome != CommandOutcomeState.Sent);
            hud.ManualUpdate();
            Assert.That(rawAcks.Count, Is.EqualTo(acksBeforeUnknown + 1));
            Assert.That(rawAcks[rawAcks.Count - 1].Command, Is.Not.EqualTo(MatchCommandRejection.None));
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(rawAcks[rawAcks.Count - 1].Command));
            Assert.That(
                hud.DisplayedRejection,
                Is.EqualTo(TacticalHudText.ForRejection(sink.LastRejection, true)));

            // Local pre-flight refusal (empty payload) never becomes Sent.
            var submittedBefore = sink.SubmittedCount;
            sink.Submit(StopCommand(player, 5, server.CurrentTick + 1));
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.InvalidPayload));
            Assert.That(sink.SubmittedCount, Is.EqualTo(submittedBefore));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Invalid payload"));

            Assert.That(
                transitions,
                Is.EqualTo(new[]
                {
                    CommandOutcomeState.None,
                    CommandOutcomeState.Sent,
                    CommandOutcomeState.Accepted,
                }),
                "the journal shows the three distinct steps");

            channel.Dispose();
            sink.Dispose();
            client.DropConnection(TransportDisconnectReason.ClientRequested);
            rig.ServerTransport.Shutdown();
        }

        [Test]
        public void SyntheticAcks_InversionForeignDuplicateUnknownTimeoutAndLateReply()
        {
            var carrier = new StubCarrier();
            var endpoint = EstablishedEndpoint(carrier);
            var channel = new NetworkCommandChannel(endpoint);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 1_000);
            var hud = BuildHud(sink);

            // Two commands sent in order; seq2 answer arrives first.
            sink.Submit(StopCommand(Player, 1, 10, new EntityId(1)));
            sink.Submit(StopCommand(Player, 2, 11, new EntityId(1)));
            Assert.That(sink.PendingCount, Is.EqualTo(2));
            DeliverAck(carrier, endpoint, Player, 2, SessionRejection.None, MatchCommandRejection.None);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Accepted"));

            // Late rejection for the OLDER command must not overwrite the newer
            // attempt, but its refusal is still counted once.
            DeliverAck(carrier, endpoint, Player, 1, SessionRejection.None, MatchCommandRejection.UnknownEntity);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Accepted"));
            Assert.That(sink.RejectedCount, Is.EqualTo(1));
            Assert.That(hud.DisplayedRefused, Is.EqualTo("1"));

            // Newer locally rejected attempt is not overwritten by an older ACK.
            sink.Submit(StopCommand(Player, 3, 12, new EntityId(1)));
            sink.Submit(StopCommand(Player, 4, 13));
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.InvalidPayload));
            DeliverAck(carrier, endpoint, Player, 3, SessionRejection.None, MatchCommandRejection.None);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.InvalidPayload));
            Assert.That(sink.RejectedCount, Is.EqualTo(2));

            // Foreign PlayerId ACK is ignored.
            sink.Submit(StopCommand(Player, 5, 14, new EntityId(1)));
            DeliverAck(carrier, endpoint, new PlayerId(1), 5, SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink.PendingCount, Is.EqualTo(1));

            // Duplicate ACK counts a refusal once.
            var rejectedBefore = sink.RejectedCount;
            DeliverAck(carrier, endpoint, Player, 5, SessionRejection.None, MatchCommandRejection.ConstructionRejected);
            DeliverAck(carrier, endpoint, Player, 5, SessionRejection.None, MatchCommandRejection.ConstructionRejected);
            Assert.That(sink.RejectedCount, Is.EqualTo(rejectedBefore + 1));
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected));

            // Unknown sequence is ignored.
            DeliverAck(carrier, endpoint, Player, 999, SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));

            // Timeout closes pending as Unknown (not Rejected); a late reply
            // does not rewrite it.
            sink.Pump(500);
            sink.Submit(StopCommand(Player, 6, 15, new EntityId(1)));
            sink.Pump(1_500);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Unknown"));
            Assert.That(sink.RejectedCount, Is.EqualTo(rejectedBefore + 1),
                "Unknown is never mixed with Rejected");
            DeliverAck(carrier, endpoint, Player, 6, SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown),
                "a late reply after the finite timeout is ignored");

            sink.Dispose();
            channel.Dispose();
        }

        [Test]
        public void RingOverflowDisconnectResubscribeDispose_AreBoundedAndSymmetric()
        {
            var carrier = new StubCarrier();
            var endpoint = EstablishedEndpoint(carrier);
            var channel = new NetworkCommandChannel(endpoint);
            var sink1 = new UnitCommandChannelSink(channel, timeoutMs: 1_000);
            var acks = 0;
            channel.CommandResultReceived += _ => acks++;

            for (var index = 0; index < UnitCommandChannelSink.PendingCapacity + 4; index++)
            {
                sink1.Submit(StopCommand(Player, (uint)(100 + index), 10, new EntityId(1)));
            }

            Assert.That(sink1.PendingCount, Is.EqualTo(UnitCommandChannelSink.PendingCapacity));
            Assert.That(sink1.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(sink1.RejectedCount, Is.EqualTo(0),
                "evicted pending attempts become Unknown, not Rejected");

            // Oldest evicted attempt's ACK is ignored.
            DeliverAck(carrier, endpoint, Player, 100, SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink1.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));
            Assert.That(acks, Is.EqualTo(1));

            // Newest pending resolves normally.
            DeliverAck(carrier, endpoint, Player,
                (uint)(100 + UnitCommandChannelSink.PendingCapacity + 3),
                SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink1.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));

            // Pending closes as Unknown on disconnect; stale ACK cannot revive it.
            sink1.Submit(StopCommand(Player, 500, 10, new EntityId(1)));
            Assert.That(sink1.PendingCount, Is.EqualTo(UnitCommandChannelSink.PendingCapacity));
            endpoint.DropConnection(TransportDisconnectReason.TransportLost);
            Assert.That(sink1.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown));
            Assert.That(sink1.PendingCount, Is.EqualTo(0));
            var rejectedOnDisconnect = sink1.RejectedCount;
            DeliverAck(carrier, endpoint, Player, 500, SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink1.LastOutcome, Is.EqualTo(CommandOutcomeState.Unknown));
            Assert.That(sink1.RejectedCount, Is.EqualTo(rejectedOnDisconnect));

            // Sink swap: disposed sink receives nothing from a second sink's ACK.
            carrier.SendResult = true;
            var endpoint2 = EstablishedEndpoint(new StubCarrier());
            var channel2 = new NetworkCommandChannel(endpoint2);
            var sink2 = new UnitCommandChannelSink(channel2, timeoutMs: 1_000);
            var sink3 = new UnitCommandChannelSink(channel2, timeoutMs: 1_000);
            sink2.Dispose();
            sink3.Submit(StopCommand(Player, 7, 10, new EntityId(1)));
            DeliverAck((StubCarrier)endpoint2.Carrier, endpoint2, Player, 7,
                SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink3.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(sink2.AttemptedCount, Is.EqualTo(0), "disposed sink was unsubscribed");

            // Channel Dispose refuses further sends locally (no listener/ACK
            // path remains on the closed channel).
            channel2.Dispose();
            Assert.That(sink3.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted),
                "closing the channel preserves the completed outcome");
            sink3.Submit(StopCommand(Player, 8, 10, new EntityId(1)));
            Assert.That(sink3.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink3.LastSessionRejection, Is.EqualTo(SessionRejection.SessionClosed));
            Assert.That(sink3.PendingCount, Is.Zero);
            DeliverAck((StubCarrier)endpoint2.Carrier, endpoint2, Player, 8,
                SessionRejection.None, MatchCommandRejection.None);
            Assert.That(sink3.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected),
                "a disposed channel no longer forwards ACKs");

            sink3.Dispose();
            sink1.Dispose();
            channel.Dispose();
        }

        [Test]
        public void SyntheticAcks_DisplayArbitraryCodes_AndSessionReasonPriority()
        {
            var carrier = new StubCarrier();
            var endpoint = EstablishedEndpoint(carrier);
            var channel = new NetworkCommandChannel(endpoint);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 1_000);
            var hud = BuildHud(sink);

            var codes = new[]
            {
                MatchCommandRejection.InsufficientFunds,
                MatchCommandRejection.ConstructionRejected,
                MatchCommandRejection.FactionMismatch,
                MatchCommandRejection.UnknownEntity,
                MatchCommandRejection.ProductionQueueFull,
            };
            uint sequence = 1;
            var expectedRejected = 0;
            foreach (var code in codes)
            {
                sink.Submit(StopCommand(Player, sequence, 10, new EntityId(1)));
                DeliverAck(carrier, endpoint, Player, sequence, SessionRejection.None, code);
                hud.ManualUpdate();
                expectedRejected++;
                Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
                Assert.That(sink.LastRejection, Is.EqualTo(code));
                Assert.That(hud.DisplayedRejection, Is.EqualTo(TacticalHudText.ForRejection(code, true)));
                Assert.That(sink.RejectedCount, Is.EqualTo(expectedRejected));
                DeliverAck(carrier, endpoint, Player, sequence, SessionRejection.None, code);
                Assert.That(sink.RejectedCount, Is.EqualTo(expectedRejected),
                    "duplicate ACK for the same command does not double-count");
                sequence++;
            }

            // Session reason wins over the match code carried in the same ACK.
            sink.Submit(StopCommand(Player, sequence, 10, new EntityId(1)));
            DeliverAck(carrier, endpoint, Player, sequence,
                SessionRejection.PlayerMismatch, MatchCommandRejection.NotEntityOwner);
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Rejected));
            Assert.That(sink.LastSessionRejection, Is.EqualTo(SessionRejection.PlayerMismatch));
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Wrong player"));
            Assert.That(sink.LastRejection, Is.EqualTo(MatchCommandRejection.NotEntityOwner));

            sink.Dispose();
            channel.Dispose();
        }

        [Test]
        public void SelectionChange_KeepsGlobalCommandHistory_AndAckDoesNotTouchSelection()
        {
            var carrier = new StubCarrier();
            var endpoint = EstablishedEndpoint(carrier);
            var channel = new NetworkCommandChannel(endpoint);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 1_000);
            var hud = BuildHud(sink);

            _world.ApplyAdd(new DeltaAddRecord(
                new EntityId(10), new PlayerId(Local), new WorldPointMm(0, 0), 100,
                false, default, default, false, UnitKinds.Tank, new BlueprintId(100)));
            _world.ApplyAdd(new DeltaAddRecord(
                new EntityId(11), new PlayerId(Local), new WorldPointMm(1000, 0), 100,
                false, default, default, false, UnitKinds.Tank, new BlueprintId(100)));
            Assert.That(_world.TryGetSlot(new EntityId(10), out var slot10), Is.True);
            Assert.That(_world.TryGetSlot(new EntityId(11), out var slot11), Is.True);
            _buffer.CaptureTick(1, _world);
            _pool.Warmup(UnitKinds.Tank, 2);
            _binder.Render(1.0 / 60.0);
            _selection.AddSelected(new EntityId(10), slot10);
            Assert.That(_selection.SelectedCount, Is.EqualTo(1));

            sink.Submit(StopCommand(Player, 1, 10, new EntityId(10)));
            hud.ManualUpdate();
            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent));

            _selection.ClearSelection();
            _selection.AddSelected(new EntityId(11), slot11);
            hud.ManualUpdate();
            Assert.That(hud.State.LastOutcome, Is.EqualTo(CommandOutcomeState.Sent),
                "changing the selection keeps the global last-command history");
            Assert.That(hud.State.LastCommandKind, Is.EqualTo(GameCommandType.Stop));

            DeliverAck(carrier, endpoint, Player, 1, SessionRejection.None, MatchCommandRejection.None);
            hud.ManualUpdate();
            Assert.That(hud.DisplayedRejection, Is.EqualTo("Accepted"));
            Assert.That(_selection.SelectedCount, Is.EqualTo(1));
            Assert.That(_selection.GetSelectedEntity(0), Is.EqualTo(new EntityId(11)),
                "an ACK never changes the selection or its target");

            sink.Dispose();
            channel.Dispose();
        }

        [Test]
        public void HudOutcomeTexts_AllFitInside156PixelValueColumn()
        {
            var carrier = new StubCarrier();
            var endpoint = EstablishedEndpoint(carrier);
            var channel = new NetworkCommandChannel(endpoint);
            var sink = new UnitCommandChannelSink(channel);
            var hud = BuildHud(sink);
            hud.ManualUpdate();

            Text resultValue = null;
            var texts = hud.PanelTransform.GetComponentsInChildren<Text>(true);
            for (var index = 0; index < texts.Length; index++)
            {
                if (texts[index].name == "Value Result")
                {
                    resultValue = texts[index];
                    break;
                }
            }

            Assert.That(resultValue, Is.Not.Null);
            var columnWidth = resultValue.rectTransform.rect.width;
            Assert.That(columnWidth, Is.EqualTo(156f).Within(0.01f));

            void Check(string wording)
            {
                resultValue.text = wording;
                Assert.That(
                    resultValue.preferredWidth,
                    Is.LessThanOrEqualTo(columnWidth),
                    $"outcome '{wording}' ({resultValue.preferredWidth:0.#} px) exceeds {columnWidth:0.#} px");
            }

            Check(TacticalHudText.ForOutcome(CommandOutcomeState.None, MatchCommandRejection.None, SessionRejection.None, false));
            Assert.That(
                TacticalHudText.ForOutcome(CommandOutcomeState.None, MatchCommandRejection.None, SessionRejection.None, false),
                Is.EqualTo("--"));
            Check(TacticalHudText.ForOutcome(CommandOutcomeState.Sent, MatchCommandRejection.None, SessionRejection.None, true));
            Check(TacticalHudText.ForOutcome(CommandOutcomeState.Accepted, MatchCommandRejection.None, SessionRejection.None, true));
            Check(TacticalHudText.ForOutcome(CommandOutcomeState.Unknown, MatchCommandRejection.None, SessionRejection.None, true));
            Assert.That(
                TacticalHudText.ForOutcome(CommandOutcomeState.Unknown, MatchCommandRejection.None, SessionRejection.None, true),
                Is.EqualTo("Unknown"));

            for (var code = 0; code <= 20; code++)
            {
                Check(TacticalHudText.ForOutcome(
                    CommandOutcomeState.Rejected,
                    (MatchCommandRejection)code,
                    SessionRejection.None,
                    true));
            }

            for (var code = 1; code <= 6; code++)
            {
                var wording = TacticalHudText.ForOutcome(
                    CommandOutcomeState.Rejected,
                    MatchCommandRejection.SessionRejected,
                    (SessionRejection)code,
                    true);
                Assert.That(wording, Is.Not.EqualTo("Session rejected"),
                    "session reason must take priority over the collapsed code");
                Check(wording);
            }

            sink.Dispose();
            channel.Dispose();
        }

        [Test]
        public void TrackerAndHudReceive_HotPathAllocatesNothing_AfterWarmup()
        {
            var carrier = new StubCarrier();
            var endpoint = EstablishedEndpoint(carrier);
            var channel = new NetworkCommandChannel(endpoint);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 10_000);
            var hud = BuildHud(sink);
            var command = AssignBuilderCommand(Player, 1, new EntityId(2), new EntityId(3));

            // Warm up every path once.
            sink.Submit(command);
            hud.ManualUpdate();
            var ack = BuildAckFrame(endpoint.Token, Player, 1, SessionRejection.None, MatchCommandRejection.None);
            carrier.Enqueue(MessageEvent(ack, ack.Length));
            endpoint.Pump(0);
            hud.ManualUpdate();

            var next = AssignBuilderCommand(Player, 2, new EntityId(2), new EntityId(3));
            Assert.That(
                () =>
                {
                    sink.Submit(next);
                },
                Is.Not.AllocatingGCMemory(),
                "AssignBuilder handoff (no entity array copy) is zero-GC");

            var ack2 = BuildAckFrame(endpoint.Token, Player, 2, SessionRejection.None, MatchCommandRejection.None);
            carrier.Enqueue(MessageEvent(ack2, ack2.Length));
            Assert.That(
                () =>
                {
                    endpoint.Pump(0);
                },
                Is.Not.AllocatingGCMemory(),
                "ACK delivery through channel/sink is zero-GC");

            Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
            Assert.That(
                () =>
                {
                    sink.Pump(20_000);
                    hud.ManualUpdate();
                },
                Is.Not.AllocatingGCMemory(),
                "timeout pump and HUD update on real events are zero-GC");

            // Group commands keep their pre-existing array copy; document it
            // as a separate cost rather than hiding it inside this claim.
            var move = new IssuedCommand(
                new CommandHeader(Player, 3, 10, GameCommandType.Stop),
                new[] { new EntityId(1), new EntityId(2) },
                2,
                default,
                default,
                default);
            Assert.That(() => sink.Submit(move), GcAssert.AllocatingGCMemory(),
                "existing per-command entity array copy is accounted separately");

            sink.Dispose();
            channel.Dispose();
        }
    }
}
