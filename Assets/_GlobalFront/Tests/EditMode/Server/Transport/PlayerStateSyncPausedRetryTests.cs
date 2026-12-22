using System;
using GlobalFront.Client;
using GlobalFront.Client.Presentation;
using GlobalFront.Core.Model;
using GlobalFront.Core.Snapshot;
using GlobalFront.DedicatedServer;
using GlobalFront.Server.Replication;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Server.Transport
{
    /// <summary>
    /// Audit followup 3A P1 (item 20): a refused PlayerStateSync must retry
    /// while tactical pause stops TickCompleted, using bounded cadence on the
    /// real DedicatedServerRunner update path, deliver fresh state at the same
    /// CurrentTick without another request or Resume, stop after success and
    /// stop after detach.
    /// </summary>
    [TestFixture]
    public sealed class PlayerStateSyncPausedRetryTests
    {
        private const int ExpectedRetryIntervalMs = 100;

        private sealed class FailPlayerStateSyncCarrier : INetworkCarrier
        {
            private readonly INetworkCarrier _inner;
            public int FailuresRemaining;
            public int PlayerStateSyncAttempts;
            public int PlayerStateSyncDelivered;

            public FailPlayerStateSyncCarrier(INetworkCarrier inner)
            {
                _inner = inner;
            }

            public TransportMetrics Metrics => _inner.Metrics;
            public ITransportClock Clock => _inner.Clock;
            public void StartServer() => _inner.StartServer();
            public int ConnectToServer(string host, int port) => _inner.ConnectToServer(host, port);

            public bool Send(int connectionId, TransportChannel channel, byte[] data, int offset, int length)
            {
                if (channel == TransportChannel.Control &&
                    data != null &&
                    MessageCodec.TryDecodeHeader(data, offset, length, out var header) ==
                    MessageError.None &&
                    header.Type == TransportMessageType.PlayerStateSync)
                {
                    PlayerStateSyncAttempts++;
                    if (FailuresRemaining > 0)
                    {
                        FailuresRemaining--;
                        return false;
                    }

                    PlayerStateSyncDelivered++;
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
            public void Dispose() => _inner.Dispose();
        }

        private sealed class Harness
        {
            public GameObject RunnerObject;
            public DedicatedServerRunner Runner;
            public RemoteSliceSession Session;
            public FailPlayerStateSyncCarrier Carrier;
            public VirtualNetworkPipe Pipe;
            public VirtualTransportClock Clock;
            public PlayerId Player;
            public int SuccessDeliveries;

            public void Step(int ms = 5)
            {
                Pipe.Advance(ms);
                Clock.Advance(ms);
                Runner.Update();
                Session?.Pump(Clock.NowMs);
            }

            public void RequestResync()
            {
                var request = new ReplicationRequestWire(
                    ReplicationRequestWireKind.SnapshotRequest,
                    1,
                    Runner.Host.CurrentTick,
                    0,
                    0);
                var buffer = new byte[ReplicationRequestCodec.SizeBytes];
                Assert.That(
                    ReplicationRequestCodec.TryEncode(in request, buffer, out var written),
                    Is.EqualTo(ReplicationRequestCodecResult.Ok));
                Assert.That(
                    Session.Endpoint.TrySendReplicationFeedback(
                        TransportMessageType.ReplicationRequest, buffer, written),
                    Is.True);
            }

            public void Dispose()
            {
                if (Session != null)
                {
                    Session.Endpoint.PlayerStateSyncReceived -= OnSync;
                }

                Session?.Dispose();
                Runner?.Shutdown();
                Carrier?.Dispose();
                if (RunnerObject != null)
                {
                    Object.DestroyImmediate(RunnerObject);
                }
            }

            public void TrackSync()
            {
                Session.Endpoint.PlayerStateSyncReceived += OnSync;
            }

            private void OnSync(
                GlobalFront.Core.Economy.PlayerStateSyncPayload payload,
                int digestCount,
                int constructionCount)
            {
                SuccessDeliveries++;
            }
        }

        private static Harness CreatePausedHarness()
        {
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var serverAddress = pipe.CreateEndpoint();
            var inner = OwnDatagramCarrier.CreateServer(pipe, serverAddress, clock);
            var carrier = new FailPlayerStateSyncCarrier(inner);
            var go = new GameObject("PlayerStateSyncPausedRetryTests_Runner");
            var runner = go.AddComponent<DedicatedServerRunner>();
            runner.AutoStartMatch = false;
            runner.Initialize(carrier, clock);
            runner.Host.Pause();

            var session = new RemoteSliceSession(
                OwnDatagramCarrier.CreateClient(pipe, pipe.CreateEndpoint(), serverAddress, clock),
                clock);
            var harness = new Harness
            {
                RunnerObject = go,
                Runner = runner,
                Session = session,
                Carrier = carrier,
                Pipe = pipe,
                Clock = clock,
            };
            harness.TrackSync();
            session.Connect("virtual", 0);

            var elapsed = 0;
            while (elapsed < 5_000 &&
                   (!session.IsConnected ||
                    !runner.TransportHost.TryGetPlayerForSession(
                        session.Endpoint.Session, out harness.Player)))
            {
                harness.Step(5);
                elapsed += 5;
            }

            Assert.That(session.IsConnected, Is.True, "client handshake must finish");
            Assert.That(harness.Player.IsValid, Is.True,
                "the attached session must own an authoritative PlayerId");
            Assert.That(runner.Host.IsPaused, Is.True);
            Assert.That(runner.Host.CurrentTick, Is.Zero);

            // Drain the initial attach snapshot before a test starts measuring
            // refused retries and delivered fresh snapshots.
            elapsed = 0;
            while (!session.Bridge.HasPlayerState && elapsed < 2_000)
            {
                harness.Step(5);
                elapsed += 5;
            }

            Assert.That(session.Bridge.HasPlayerState, Is.True,
                "initial attach snapshot must reach the client first");
            harness.Carrier.PlayerStateSyncAttempts = 0;
            harness.Carrier.PlayerStateSyncDelivered = 0;
            harness.SuccessDeliveries = 0;
            return harness;
        }

        [Test]
        public void PausedRetry_DeliversFreshStateAtSameTick_NoRepeatRequestOrResume_AndStopsAfterSuccess()
        {
            var harness = CreatePausedHarness();
            try
            {
                // Initial attach snapshot may already have arrived; start clean.
                harness.Session.Bridge.ClearPlayerState();
                harness.SuccessDeliveries = 0;
                harness.Runner.Host.Server.Economy.SetCredits(harness.Player, 250);
                harness.Carrier.FailuresRemaining = 1;
                harness.RequestResync();

                var wait = 0;
                while (harness.Carrier.PlayerStateSyncAttempts == 0 && wait < 100)
                {
                    harness.Step(5);
                    wait += 5;
                }

                Assert.That(harness.Carrier.PlayerStateSyncAttempts, Is.EqualTo(1));
                Assert.That(harness.Session.Bridge.HasPlayerState, Is.False,
                    "the one refused PlayerStateSync delivered nothing");
                harness.Runner.Host.Server.Economy.SetCredits(harness.Player, 375);
                var pausedTick = harness.Runner.Host.CurrentTick;
                for (var cycle = 0; cycle < 400; cycle++)
                {
                    harness.Step(5);
                }

                Assert.That(harness.Session.Bridge.HasPlayerState, Is.True,
                    "paused runner must retry the refused snapshot without a tick");
                Assert.That(harness.Session.Bridge.TryGetLatestPlayerState(
                    out var payload, out _, out _), Is.True);
                Assert.That(payload.Tick, Is.EqualTo(pausedTick));
                Assert.That(payload.Credits, Is.EqualTo(375),
                    "the retry carries fresh authoritative data, not the failed snapshot");
                Assert.That(harness.Runner.Host.CurrentTick, Is.EqualTo(pausedTick),
                    "no tick was advanced for the retry");
                Assert.That(harness.Runner.Host.IsPaused, Is.True);
                Assert.That(harness.SuccessDeliveries, Is.EqualTo(1));
                Assert.That(
                    harness.Carrier.PlayerStateSyncAttempts,
                    Is.LessThanOrEqualTo(1 + 1 + 2_000 / ExpectedRetryIntervalMs + 2),
                    "retries are bounded by the paused cadence, not one per frame");

                var attemptsAfterSuccess = harness.Carrier.PlayerStateSyncAttempts;
                var deliveriesAfterSuccess = harness.SuccessDeliveries;
                for (var cycle = 0; cycle < 50; cycle++)
                {
                    harness.Step(5);
                }

                Assert.That(harness.Carrier.PlayerStateSyncAttempts, Is.EqualTo(attemptsAfterSuccess),
                    "a successful retry clears dirty and sends no more");
                Assert.That(harness.SuccessDeliveries, Is.EqualTo(deliveriesAfterSuccess));

                harness.Runner.Host.Resume();
                for (var cycle = 0; cycle < 20; cycle++)
                {
                    harness.Step(5);
                }

                Assert.That(harness.Carrier.PlayerStateSyncAttempts, Is.EqualTo(attemptsAfterSuccess),
                    "the normal next-tick path does not duplicate the paused retry");
                Assert.That(harness.SuccessDeliveries, Is.EqualTo(deliveriesAfterSuccess));
            }
            finally
            {
                harness.Dispose();
            }
        }

        [Test]
        public void PausedRetry_IsRateLimitedDuringFailures_AndStopsAfterDetach()
        {
            var harness = CreatePausedHarness();
            try
            {
                harness.Session.Bridge.ClearPlayerState();
                harness.Runner.Host.Server.Economy.SetCredits(harness.Player, 300);
                harness.Carrier.FailuresRemaining = 1_000;
                harness.RequestResync();

                for (var cycle = 0; cycle < 400; cycle++)
                {
                    harness.Step(5);
                }

                Assert.That(harness.Carrier.PlayerStateSyncAttempts, Is.GreaterThan(1),
                    "a persistent refusal must still be retried while paused");
                Assert.That(
                    harness.Carrier.PlayerStateSyncAttempts,
                    Is.LessThanOrEqualTo(1 + 2_000 / ExpectedRetryIntervalMs + 2),
                    "a series of refusals must not send every frame");
                Assert.That(harness.Session.Bridge.HasPlayerState, Is.False);

                harness.Session.Dispose();
                for (var cycle = 0; cycle < 20; cycle++)
                {
                    harness.Step(5);
                }

                var attemptsAfterDetach = harness.Carrier.PlayerStateSyncAttempts;
                for (var cycle = 0; cycle < 100; cycle++)
                {
                    harness.Step(5);
                }

                Assert.That(harness.Carrier.PlayerStateSyncAttempts, Is.EqualTo(attemptsAfterDetach),
                    "after detach no further retries are sent");
                Assert.That(harness.Session.Bridge.HasPlayerState, Is.False);
            }
            finally
            {
                harness.Dispose();
            }
        }
    }
}
