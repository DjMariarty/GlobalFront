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
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using GlobalFront.Tests.EditMode.Server;
using NUnit.Framework;
using UnityEngine;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.EditMode.Client.Presentation
{
    /// <summary>
    /// Audit subpackage 3A (item 22) + 1B regression: admission ACKs stay
    /// honest. Two valid Produce commands with funds for one, and two Builds on
    /// the same cell, both receive successful admission ACKs because the
    /// dynamic checks execute later at tick T. Those late refusals are observed
    /// in <see cref="ICommandExecutionObserver"/>; the HUD keeps the admission
    /// result and no second command ACK appears.
    /// </summary>
    [TestFixture]
    public sealed class ProductionAdmissionExecutionTests
    {
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();
        private static readonly BlueprintId BarracksBlueprint = new BlueprintId(113);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);
        private static readonly BlueprintId RangerBlueprint = new BlueprintId(100);

        private readonly List<GameObject> _created = new List<GameObject>();

        [TearDown]
        public void TearDown()
        {
            for (var index = 0; index < _created.Count; index++)
            {
                if (_created[index] != null)
                {
                    Object.DestroyImmediate(_created[index]);
                }
            }

            _created.Clear();
        }

        private SelectionHudState CreateHudState(UnitCommandChannelSink sink)
        {
            var root = new GameObject("ProductionAdmissionExecutionTests_Root");
            _created.Add(root);
            var pool = new UnitViewPool(root.transform);
            var world = new ClientReplicationWorld(32);
            var buffer = new UnitViewTickBuffer(32, 0.05);
            var binder = new UnitViewBinder(pool, world, buffer);
            var selection = new UnitSelectionController(
                binder, world, new PlayerId(1), blueprints: Catalog);
            return new SelectionHudState(selection, world)
            {
                CommandFeedback = sink,
            };
        }

        private static IssuedCommand ProduceCommand(PlayerId player, uint sequence, ulong tick, EntityId factory)
        {
            return new IssuedCommand(
                new CommandHeader(player, sequence, tick, GameCommandType.Produce),
                Array.Empty<EntityId>(),
                0,
                default,
                factory,
                default,
                blueprint: RangerBlueprint);
        }

        private static IssuedCommand BuildCommand(
            PlayerId player, uint sequence, ulong tick, EntityId builder, int gridX, int gridZ)
        {
            return new IssuedCommand(
                new CommandHeader(player, sequence, tick, GameCommandType.Build),
                Array.Empty<EntityId>(),
                0,
                default,
                default,
                default,
                builder: builder,
                blueprint: BarracksBlueprint,
                gridCellX: gridX,
                gridCellZ: gridZ);
        }

        [Test]
        public void OneBRegression_AdmissionAcksAccepted_LateDynamicRefusalsObserved_NoSecondAck()
        {
            Assert.That(Catalog.TryGet(BarracksBlueprint.Value, out var barracks), Is.True);
            Assert.That(Catalog.TryGet(BuilderBlueprint.Value, out var builder), Is.True);
            Assert.That(Catalog.TryGet(RangerBlueprint.Value, out var ranger), Is.True);

            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile(), capacity: 2);
            var client = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, client), Is.True);
            Assert.That(rig.ServerTransport.TryGetPlayerForSession(client.Session, out var player), Is.True);
            var placeholder = rig.Host.CreateSession(rig.Host.CreateConnectionHandle());
            Assert.That(rig.Host.TryJoinMatch(placeholder, rig.Match, out var other), Is.EqualTo(JoinResult.Assigned));

            var specs = new[]
            {
                new UnitSpawnSpec(
                    player, new WorldPointMm(-40_000, -40_000), barracks.SpeedMmPerTick,
                    false, barracks.LegacyKind, BarracksBlueprint.Value),
                new UnitSpawnSpec(
                    player, new WorldPointMm(-30_000, -40_000), builder.SpeedMmPerTick,
                    false, builder.LegacyKind, BuilderBlueprint.Value),
                new UnitSpawnSpec(
                    player, new WorldPointMm(-20_000, -40_000), builder.SpeedMmPerTick,
                    false, builder.LegacyKind, BuilderBlueprint.Value),
                new UnitSpawnSpec(
                    other, new WorldPointMm(-150_000, 0), barracks.SpeedMmPerTick,
                    false, barracks.LegacyKind, BarracksBlueprint.Value),
            };
            Assert.That(
                rig.Host.TryStartSessionMatch(
                    rig.Match, new MatchConfig(barracks.Stats, specs), out var entityIds),
                Is.True);
            rig.Host.Resume();
            var server = rig.Host.Server;
            var factory = entityIds[0];
            var builderA = entityIds[1];
            var builderB = entityIds[2];
            Assert.That(server.TryRegisterProductionBuilding(factory.Value), Is.True);
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            var channel = new NetworkCommandChannel(client);
            var sink = new UnitCommandChannelSink(channel, timeoutMs: 2_000);
            var hud = CreateHudState(sink);
            var rawAcks = new List<CommandAckPayload>();
            channel.CommandResultReceived += ack => rawAcks.Add(ack);

            void PumpUntil(Func<bool> condition, int budgetMs = 5_000)
            {
                var elapsed = 0;
                while (!condition() && elapsed < budgetMs)
                {
                    rig.Pump(5);
                    client.Pump(rig.Clock.NowMs);
                    elapsed += 5;
                }
            }

            try
            {
                // Two valid Produce orders with funds for only one: both are
                // admitted (ACK None) because debit/queue checks occur at T.
                server.Economy.SetCredits(player, ranger.Cost);
                sink.Submit(ProduceCommand(player, 1, server.CurrentTick + 1, factory));
                PumpUntil(() => rawAcks.Count >= 1);
                Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
                sink.Submit(ProduceCommand(player, 2, server.CurrentTick + 1, factory));
                PumpUntil(() => rawAcks.Count >= 2);
                hud.Update();
                Assert.That(rawAcks.Count, Is.EqualTo(2));
                Assert.That(rawAcks[0].Command, Is.EqualTo(MatchCommandRejection.None));
                Assert.That(rawAcks[1].Command, Is.EqualTo(MatchCommandRejection.None));
                Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
                Assert.That(hud.RejectionText, Is.EqualTo("Accepted"));
                Assert.That(server.Economy.GetCredits(player), Is.EqualTo(ranger.Cost),
                    "receipt does not debit or enqueue");

                // Execute T: the second Produce fails late and is observed.
                rig.Host.TickOnce();
                Assert.That(observer.TryFind(2, out var lateProduce), Is.True);
                Assert.That(lateProduce.Rejection, Is.EqualTo(MatchCommandRejection.InsufficientFunds),
                    "the late InsufficientFunds is an execution result, not an admission ACK");

                // No second ACK; HUD keeps the admission result.
                rig.Pump(20);
                client.Pump(rig.Clock.NowMs);
                hud.Update();
                Assert.That(rawAcks.Count, Is.EqualTo(2), "execution never emits a second ACK");
                Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
                Assert.That(sink.RejectedCount, Is.EqualTo(0));
                Assert.That(hud.RejectionText, Is.EqualTo("Accepted"));

                // Two Builds on the same cell: both admitted with ACK None.
                observer.Reset();
                server.Economy.SetCredits(player, 1_000_000);
                var buildTick = server.CurrentTick + 1;
                sink.Submit(BuildCommand(player, 10, buildTick, builderA, 4, 4));
                PumpUntil(() => rawAcks.Count >= 3);
                sink.Submit(BuildCommand(player, 11, buildTick, builderB, 4, 4));
                PumpUntil(() => rawAcks.Count >= 4);
                hud.Update();
                Assert.That(rawAcks.Count, Is.EqualTo(4));
                Assert.That(rawAcks[2].Command, Is.EqualTo(MatchCommandRejection.None));
                Assert.That(rawAcks[3].Command, Is.EqualTo(MatchCommandRejection.None));
                Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));

                // Execute T: first frame occupies the cell, second Build fails late.
                rig.Host.TickOnce();
                Assert.That(observer.TryFind(11, out var lateBuild), Is.True);
                Assert.That(lateBuild.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                    "the late ConstructionRejected is an execution result, not an admission ACK");

                rig.Pump(20);
                client.Pump(rig.Clock.NowMs);
                hud.Update();
                Assert.That(rawAcks.Count, Is.EqualTo(4), "no second ACK appears for the late build refusal");
                Assert.That(sink.LastOutcome, Is.EqualTo(CommandOutcomeState.Accepted));
                Assert.That(sink.RejectedCount, Is.EqualTo(0));
                Assert.That(hud.RejectionText, Is.EqualTo("Accepted"));
            }
            finally
            {
                server.SetExecutionObserver(null);
                sink.Dispose();
                channel.Dispose();
                client.DropConnection(TransportDisconnectReason.ClientRequested);
                rig.ServerTransport.Shutdown();
            }
        }
    }
}
