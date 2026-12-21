using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Reconnect;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine.TestTools.Constraints;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit finding 03 (P0), subpackage 1B — the acceptance scenarios that need
    /// the execution observer, the transport path, the tactical-pause policy and
    /// the allocation measurements: exact dynamic refusal reasons, sequence
    /// reuse after a late refusal, a producer destroyed between receipt and T,
    /// two-player cell conflicts over VirtualNetworkPipe in both delivery orders,
    /// the six local and seven wire pause gates, and the zero-GC accept/execute
    /// paths (with the successful-build spawn residual documented as an open
    /// question).
    /// </summary>
    [TestFixture]
    public sealed class DeferredCommandRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();
        private const ulong FutureTick = 6;

        private static MatchServer CreateServer()
        {
            var server = new MatchServer();
            server.SpawnUnit(PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            server.Economy.SetCredits(PlayerTwo, 1_000_000);
            return server;
        }

        private static BlueprintDefinition Def(ushort id)
        {
            Assert.That(Catalog.TryGet(new BlueprintId(id), out var d), Is.True);
            return d;
        }

        private static CommandHeader Header(PlayerId p, uint seq, ulong tick, GameCommandType type) =>
            new CommandHeader(p, seq, tick, type);

        private static EntityId SpawnBuilder(MatchServer server, PlayerId owner, int idValue)
        {
            var entity = new EntityId((ulong)idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity, owner, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(0, -10_000), 500, false, UnitKinds.Tank, blueprintId: 174),
                Is.EqualTo(entity));
            return entity;
        }

        private static void SpawnCompletedFactory(MatchServer server, PlayerId owner, ulong factoryId)
        {
            Assert.That(
                server.TryStartBuilding(
                    owner, factoryId, new WorldPointMm(0, 0), new BuildingFootprint(3000, 3000),
                    ConstructionMethod.Modular, 1000, 2000, -2, true, null, UnitKinds.BaseStructure, 414,
                    out var rejection),
                Is.True, $"factory start: {rejection}");
            Assert.That(
                server.TryStartBuilding(
                    owner, factoryId + 1, new WorldPointMm(15_000, 0), new BuildingFootprint(2000, 2000),
                    ConstructionMethod.Modular, 1000, 900, 7, false, null, UnitKinds.BaseStructure, 411,
                    out rejection),
                Is.True, $"reactor start: {rejection}");
            server.ExecuteTicks(2);
            Assert.That(server.Production.TryGetBuildingState(factoryId, out _), Is.True);
        }

        // ------------------------------------------------------------------
        // Exact dynamic refusal reasons (observer) + the tick keeps going
        // ------------------------------------------------------------------

        [Test]
        public void FundsConflict_ExactReasonAndNextCommandExecutes()
        {
            var server = CreateServer();
            var a = SpawnBuilder(server, PlayerOne, 900);
            var b = SpawnBuilder(server, PlayerOne, 950);
            var barracks = Def(113);
            server.Economy.SetCredits(PlayerOne, barracks.Cost);
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            Assert.That(server.TryOrderBuild(Header(PlayerOne, 1, FutureTick, GameCommandType.Build), a, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 2, FutureTick, GameCommandType.Build), b, new BlueprintId(113), 10, 0), Is.EqualTo(MatchCommandRejection.None));
            // An independent third command (a Stop) must still execute after the
            // refusal — the dynamic refusal does not abort the rest of the tick.
            Assert.That(server.TryEnqueueStop(Header(PlayerOne, 3, FutureTick, GameCommandType.Stop), new[] { b }), Is.EqualTo(MatchCommandRejection.None));

            server.ExecuteTicks((int)FutureTick);

            Assert.That(observer.TryFind(1, out var first), Is.True);
            Assert.That(first.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(first.Tick, Is.EqualTo(FutureTick));
            Assert.That(observer.TryFind(2, out var second), Is.True);
            Assert.That(second.Rejection, Is.EqualTo(MatchCommandRejection.InsufficientFunds),
                "the second build refuses for funds — the exact reason");
            Assert.That(observer.TryFind(3, out var third), Is.True);
            Assert.That(third.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "the independent Stop after the refusal still executes");
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            server.SetExecutionObserver(null);
        }

        [Test]
        public void CellConflict_ExactReason_OccupancyDecidedAtT()
        {
            var server = CreateServer();
            var a = SpawnBuilder(server, PlayerOne, 900);
            var b = SpawnBuilder(server, PlayerOne, 950);
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            Assert.That(server.TryOrderBuild(Header(PlayerOne, 1, FutureTick, GameCommandType.Build), a, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 2, FutureTick, GameCommandType.Build), b, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));

            server.ExecuteTicks((int)FutureTick);

            Assert.That(observer.TryFind(2, out var second), Is.True);
            Assert.That(second.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "the second build refuses on the occupied cell — the exact reason");
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            server.SetExecutionObserver(null);
        }

        [Test]
        public void SequenceReuse_AfterLateRefusal_IsDuplicate()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            var barracks = Def(113);
            server.Economy.SetCredits(PlayerOne, barracks.Cost - 1);

            // seq1 is accepted, then refuses dynamically at T (funds).
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 1, FutureTick, GameCommandType.Build), builder, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks((int)FutureTick);
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the late refusal built nothing");

            // Reusing seq1 after the late refusal is still a duplicate: the number
            // was consumed at acceptance, not at execution.
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.DuplicateSequence));
            // A fresh number is accepted.
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
        }

        [Test]
        public void BusyBuilder_FreedByStop_ThenBuildReassigns()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            // Occupy the builder with a direct frame.
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 950, new WorldPointMm(250, 250), new BuildingFootprint(2000, 2000),
                    ConstructionMethod.DozerWorker, 4, 500, 0, false, null, UnitKinds.BaseStructure, 113, out _),
                Is.True);
            Assert.That(server.TryAssignBuilder(PlayerOne, builder.Value, BuilderKind.Dozer, 950), Is.EqualTo(BuilderAssignmentRejection.None));

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            Assert.That(server.TryEnqueueStop(Header(PlayerOne, 1, FutureTick, GameCommandType.Stop), new[] { builder }), Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 2, FutureTick, GameCommandType.Build), builder, new BlueprintId(113), 10, 0), Is.EqualTo(MatchCommandRejection.None));

            server.ExecuteTicks((int)FutureTick);

            Assert.That(observer.TryFind(2, out var build), Is.True);
            Assert.That(build.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "the Stop freed the busy builder before the Build ran");
            Assert.That(server.Construction.TryGetBuilderSite(builder.Value, out var site), Is.True);
            Assert.That(site, Is.Not.EqualTo(950ul));
            server.SetExecutionObserver(null);
        }

        // ------------------------------------------------------------------
        // Producer destroyed between receipt and T (normal combat)
        // ------------------------------------------------------------------

        [Test]
        public void ProducerDestroyedBeforeT_NoSpawnNoDebit_MatchesControl()
        {
            // Run the scenario twice: with the deferred Produce accepted before the
            // producer dies, and a control without it. The wallet/roster at T must
            // match — the refused Produce nets nothing.
            var withOrder = RunDestroyedProducerScenario(issueProduce: true);
            var control = RunDestroyedProducerScenario(issueProduce: false);

            Assert.That(withOrder.credits, Is.EqualTo(control.credits),
                "the refused Produce debits nothing — wallet matches the control");
            Assert.That(withOrder.unitCount, Is.EqualTo(control.unitCount),
                "the refused Produce spawns nothing — roster matches the control");
            Assert.That(withOrder.queueCount, Is.EqualTo(control.queueCount),
                "the destroyed producer's queue matches the control");
        }

        private static (int credits, int unitCount, int queueCount) RunDestroyedProducerScenario(bool issueProduce)
        {
            var server = new MatchServer();
            // A far passive player-1 unit (outside the attacker's range) keeps the
            // match running after the factory dies — otherwise the elimination
            // turns the match terminal and clears the pending schedule.
            server.SpawnUnit(PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            // Spawn the (passive) enemy attacker so the two-owner roster keeps the
            // match running while the factory completes; it only fires on the
            // explicit Attack order below, not via auto-acquire.
            var attacker = server.SpawnUnit(
                PlayerTwo, new CombatStats(100_000, 5000, 20_000, 1), new WorldPointMm(2_000, 0), 500,
                autoAcquire: false);
            SpawnCompletedFactory(server, PlayerOne, 800);
            var factory = new EntityId(800);
            server.Economy.SetCredits(PlayerOne, 100_000);
            server.Economy.SetCredits(PlayerTwo, 100_000);

            // Accept the Produce at a future tick T while the factory is still alive.
            const ulong produceTick = 20;
            if (issueProduce)
            {
                Assert.That(
                    server.TryScheduleProduction(Header(PlayerOne, 1, produceTick, GameCommandType.Produce), factory, new BlueprintId(401)),
                    Is.EqualTo(MatchCommandRejection.None));
            }

            // Attack the factory; combat destroys it on an earlier tick than T.
            Assert.That(
                server.TryEnqueueAttack(Header(PlayerTwo, 1, server.CurrentTick + 1, GameCommandType.Attack), new[] { attacker }, factory),
                Is.EqualTo(MatchCommandRejection.None));

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks((int)produceTick + 2);
            server.SetExecutionObserver(null);

            Assert.That(server.TryGetUnit(factory, out var dead) && dead.CurrentHealth == 0, Is.True,
                "normal combat must have destroyed the factory before T");
            Assert.That(server.Outcome.IsTerminal, Is.False,
                "the far passive unit keeps the match running so the Produce still executes at T");
            if (issueProduce)
            {
                // Disambiguate by player: the Attack (player 2) also used sequence 1.
                Assert.That(observer.TryFindPlayer(1, out var result), Is.True);
                Assert.That(result.Type, Is.EqualTo(GameCommandType.Produce));
                Assert.That(result.Tick, Is.EqualTo(produceTick));
                Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                    "the Produce refuses at T because the producer is dead");
            }

            server.Production.TryGetBuildingState(800, out var state);
            return (server.Economy.GetCredits(PlayerOne), server.UnitCount, state.QueueCount);
        }

        // ------------------------------------------------------------------
        // Two-player cell conflict over the transport, both delivery orders
        // ------------------------------------------------------------------

        [Test]
        public void TwoPlayers_SameCell_Transport_BothDeliveryOrders_SmallerPlayerIdWins()
        {
            Assert.That(RunTransportCellConflict(deliverPlayerTwoFirst: true), Is.True);
            Assert.That(RunTransportCellConflict(deliverPlayerTwoFirst: false), Is.True);
        }

        private static bool RunTransportCellConflict(bool deliverPlayerTwoFirst)
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile());
            var clientA = TransportTestSupport.CreateClient(rig);
            var clientB = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientA), Is.True);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientB), Is.True);

            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(0, -10_000), 500, false, UnitKinds.Tank, blueprintId: 174),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(0, -12_000), 500, false, UnitKinds.Tank, blueprintId: 174),
            };
            Assert.That(
                rig.Host.TryStartSessionMatch(rig.Match, new MatchConfig(new CombatStats(100, 1, 0, 1), specs), out var entities),
                Is.True);
            var builderOne = entities[0];
            var builderTwo = entities[1];
            rig.Host.Server.Economy.SetCredits(PlayerOne, 1_000_000);
            rig.Host.Server.Economy.SetCredits(PlayerTwo, 1_000_000);

            var channelA = new NetworkCommandChannel(clientA);
            var channelB = new NetworkCommandChannel(clientB);
            var acksA = new List<CommandAckPayload>();
            var acksB = new List<CommandAckPayload>();
            channelA.CommandResultReceived += acksA.Add;
            channelB.CommandResultReceived += acksB.Add;

            var server = rig.Host.Server;
            var tick = server.CurrentTick + 4;
            var headerA = Header(PlayerOne, 1, tick, GameCommandType.Build);
            var headerB = Header(PlayerTwo, 1, tick, GameCommandType.Build);

            if (deliverPlayerTwoFirst)
            {
                Assert.That(channelB.TrySubmitBuild(headerB, builderTwo, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
                Assert.That(channelA.TrySubmitBuild(headerA, builderOne, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            }
            else
            {
                Assert.That(channelA.TrySubmitBuild(headerA, builderOne, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
                Assert.That(channelB.TrySubmitBuild(headerB, builderTwo, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            }

            // Pump until both commands are acknowledged (accepted into the schedule).
            var elapsed = 0;
            while ((acksA.Count == 0 || acksB.Count == 0) && elapsed < 5000)
            {
                rig.Pump(5); clientA.Pump(rig.Clock.NowMs); clientB.Pump(rig.Clock.NowMs); elapsed += 5;
            }
            Assert.That(acksA.Count, Is.GreaterThan(0), "player 1 must receive an ack");
            Assert.That(acksB.Count, Is.GreaterThan(0), "player 2 must receive an ack");
            Assert.That(acksA[0].IsAccepted, Is.True, "player 1's build is accepted");
            Assert.That(acksB[0].IsAccepted, Is.True, "player 2's build is accepted");
            Assert.That(server.Construction.Count, Is.EqualTo(0), "no frame at receipt");

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks((int)(tick - server.CurrentTick));
            server.SetExecutionObserver(null);

            Assert.That(server.Construction.Count, Is.EqualTo(1), "only one frame wins the cell");
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            server.CopySnapshots(snapshots);
            ServerUnitSnapshot frame = default;
            var found = false;
            for (var i = 0; i < snapshots.Length; i++)
            {
                if (snapshots[i].BlueprintId == 113) { frame = snapshots[i]; found = true; }
            }
            Assert.That(found, Is.True);
            Assert.That(frame.Owner, Is.EqualTo(PlayerOne), "the smaller PlayerId wins regardless of delivery order");

            // Player 1's build executed (None); player 2's refused (ConstructionRejected).
            // Both players used sequence 1, so disambiguate by player.
            Assert.That(observer.TryFindPlayer(1, out var p1), Is.True);
            Assert.That(p1.Rejection, Is.EqualTo(MatchCommandRejection.None), "player 1's build executed");
            Assert.That(observer.TryFindPlayer(2, out var p2), Is.True);
            Assert.That(p2.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "player 2's build refused on occupancy");

            Assert.That(server.Construction.TryGetBuilderActivity(builderOne.Value, out _), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(builderTwo.Value, out _), Is.False);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(1_000_000 - Def(113).Cost));
            Assert.That(server.Economy.GetCredits(PlayerTwo), Is.EqualTo(1_000_000), "the loser debits nothing");
            return true;
        }

        // ------------------------------------------------------------------
        // Pause: six local session gates
        // ------------------------------------------------------------------

        [Test]
        public void Pause_LocalSessionGates_RefuseAllSix_WithoutMutation()
        {
            var server = new MatchServer();
            var host = new LocalMatchHost(server);
            var match = host.CreateSessionMatch(2);
            var s1 = host.CreateSession(host.CreateConnectionHandle());
            var s2 = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(s1, match, out var p1), Is.EqualTo(JoinResult.Assigned));
            Assert.That(host.TryJoinMatch(s2, match, out var p2), Is.EqualTo(JoinResult.Assigned));
            var specs = new[]
            {
                new UnitSpawnSpec(p1, new WorldPointMm(0, 0), 500, false, UnitKinds.Tank, blueprintId: 174),
                new UnitSpawnSpec(p2, new WorldPointMm(5000, 0), 500, false, UnitKinds.Tank, blueprintId: 174),
            };
            Assert.That(host.TryStartSessionMatch(match, new MatchConfig(new CombatStats(100, 1, 0, 1), specs), out var entities), Is.True);
            server.Economy.SetCredits(p1, 1_000_000);
            var builder = entities[0];
            var enemy = entities[1];

            host.Pause();
            Assert.That(host.IsPaused, Is.True);
            var tickBefore = host.CurrentTick;
            var creditsBefore = server.Economy.GetCredits(p1);
            var unitsBefore = server.UnitCount;
            var constructionBefore = server.Construction.Count;
            var tick = host.CurrentTick + 1;

            // All six local session gates refuse an otherwise-valid session while paused.
            var move = host.TrySessionMove(s1, Header(p1, 1, tick, GameCommandType.Move), new[] { builder }, new WorldPointMm(1000, 0), new FormationSpec(1, 2000, CardinalFacing.North));
            var attack = host.TrySessionAttack(s1, Header(p1, 2, tick, GameCommandType.Attack), new[] { builder }, enemy);
            var stop = host.TrySessionStop(s1, Header(p1, 3, tick, GameCommandType.Stop), new[] { builder });
            var build = host.TrySessionBuild(s1, Header(p1, 4, tick, GameCommandType.Build), builder, new BlueprintId(113), 0, 0);
            var produce = host.TrySessionProduce(s1, Header(p1, 5, tick, GameCommandType.Produce), builder, new BlueprintId(100));
            var cancel = host.TrySessionCancel(s1, Header(p1, 6, tick, GameCommandType.Cancel), builder, -1);

            foreach (var result in new[] { move, attack, stop, build, produce, cancel })
            {
                Assert.That(result.Session, Is.EqualTo(SessionRejection.MatchNotRunning),
                    "the pause refuses with MatchNotRunning before MatchServer");
                Assert.That(result.IsAccepted, Is.False);
            }

            // The local channel collapses the session refusal to SessionRejected.
            var channel = new LocalCommandChannel(host, s1);
            Assert.That(
                channel.TrySubmitBuild(Header(p1, 7, tick, GameCommandType.Build), builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.SessionRejected));

            // Nothing mutated: tick, credits, roster, construction, sequence watermark.
            Assert.That(host.CurrentTick, Is.EqualTo(tickBefore));
            Assert.That(server.Economy.GetCredits(p1), Is.EqualTo(creditsBefore));
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore));
            Assert.That(server.Construction.Count, Is.EqualTo(constructionBefore));

            // After Resume the rejected number is reusable with a still-valid header.
            host.Resume();
            Assert.That(host.IsPaused, Is.False);
            Assert.That(
                host.TrySessionBuild(s1, Header(p1, 4, host.CurrentTick + 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0).IsAccepted,
                Is.True, "the paused-refused sequence is reusable after Resume");
        }

        // ------------------------------------------------------------------
        // Pause: seven wire command branches
        // ------------------------------------------------------------------

        [Test]
        public void Pause_TransportGates_RefuseAllSeven_WithoutMutation()
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile());
            var clientA = TransportTestSupport.CreateClient(rig);
            var clientB = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientA), Is.True);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientB), Is.True);
            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(0, 0), 500, false, UnitKinds.Tank, blueprintId: 174),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(5000, 0), 500, false, UnitKinds.Tank, blueprintId: 174),
            };
            Assert.That(rig.Host.TryStartSessionMatch(rig.Match, new MatchConfig(new CombatStats(100, 1, 0, 1), specs), out var entities), Is.True);
            var builder = entities[0];
            var enemy = entities[1];
            var server = rig.Host.Server;
            server.Economy.SetCredits(PlayerOne, 1_000_000);

            var acks = new List<CommandAckPayload>();
            clientA.CommandAckReceived += acks.Add;

            rig.Host.Pause();
            Assert.That(rig.Host.IsPaused, Is.True);
            var tickBefore = server.CurrentTick;
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var unitsBefore = server.UnitCount;
            var tick = server.CurrentTick + 1;
            var buffer = new byte[256];

            // All seven wire branches: Move, Attack, Stop, Build, Produce, SetRally, Cancel.
            SendWire(clientA, buffer, CommandWireCodec.EncodeMove(buffer, Header(PlayerOne, 1, tick, GameCommandType.Move), new[] { builder }, new WorldPointMm(1000, 0), new FormationSpec(1, 2000, CardinalFacing.North)));
            SendWire(clientA, buffer, CommandWireCodec.EncodeAttack(buffer, Header(PlayerOne, 2, tick, GameCommandType.Attack), new[] { builder }, enemy));
            SendWire(clientA, buffer, CommandWireCodec.EncodeStop(buffer, Header(PlayerOne, 3, tick, GameCommandType.Stop), new[] { builder }));
            SendWire(clientA, buffer, CommandWireCodec.EncodeBuild(buffer, Header(PlayerOne, 4, tick, GameCommandType.Build), new BlueprintId(113), 0, 0, builder));
            SendWire(clientA, buffer, CommandWireCodec.EncodeProduce(buffer, Header(PlayerOne, 5, tick, GameCommandType.Produce), builder, new BlueprintId(100)));
            SendWire(clientA, buffer, CommandWireCodec.EncodeSetRally(buffer, Header(PlayerOne, 6, tick, GameCommandType.SetRally), builder, new WorldPointMm(2000, 2000)));
            SendWire(clientA, buffer, CommandWireCodec.EncodeCancel(buffer, Header(PlayerOne, 7, tick, GameCommandType.Cancel), builder, -1));

            var elapsed = 0;
            while (acks.Count < 7 && elapsed < 5000)
            {
                rig.Pump(5); clientA.Pump(rig.Clock.NowMs); clientB.Pump(rig.Clock.NowMs); elapsed += 5;
            }
            Assert.That(acks.Count, Is.EqualTo(7), "all seven wire commands must be acknowledged");
            for (var i = 0; i < acks.Count; i++)
            {
                Assert.That(acks[i].Session, Is.EqualTo(SessionRejection.MatchNotRunning),
                    $"wire command {i} refuses with MatchNotRunning while paused");
                Assert.That(acks[i].Command, Is.EqualTo(MatchCommandRejection.SessionRejected));
                Assert.That(acks[i].IsAccepted, Is.False);
            }

            Assert.That(server.CurrentTick, Is.EqualTo(tickBefore));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore));
            Assert.That(server.Construction.Count, Is.EqualTo(0));

            // After Resume a paused-refused number is reusable with a valid header.
            rig.Host.Resume();
            Assert.That(rig.Host.IsPaused, Is.False);
            var channel = new NetworkCommandChannel(clientA);
            var resumedAcks = new List<CommandAckPayload>();
            channel.CommandResultReceived += resumedAcks.Add;
            Assert.That(
                channel.TrySubmitBuild(Header(PlayerOne, 4, server.CurrentTick + 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            elapsed = 0;
            while (resumedAcks.Count == 0 && elapsed < 5000)
            {
                rig.Pump(5); clientA.Pump(rig.Clock.NowMs); clientB.Pump(rig.Clock.NowMs); elapsed += 5;
            }
            Assert.That(resumedAcks.Count, Is.GreaterThan(0));
            Assert.That(resumedAcks[0].IsAccepted, Is.True, "the paused-refused sequence is accepted after Resume");
        }

        private static void SendWire(ClientTransportEndpoint endpoint, byte[] buffer, int length)
        {
            Assert.That(endpoint.TrySendCommand(buffer, length), Is.True, "the wire command must send");
        }

        [Test]
        public void Pause_PreviouslyScheduledOrder_ExecutesOnceAfterResume()
        {
            var server = new MatchServer();
            var host = new LocalMatchHost(server);
            var match = host.CreateSessionMatch(2);
            var s1 = host.CreateSession(host.CreateConnectionHandle());
            var s2 = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(s1, match, out var p1), Is.EqualTo(JoinResult.Assigned));
            Assert.That(host.TryJoinMatch(s2, match, out var p2), Is.EqualTo(JoinResult.Assigned));
            var specs = new[]
            {
                new UnitSpawnSpec(p1, new WorldPointMm(0, -10_000), 500, false, UnitKinds.Tank, blueprintId: 174),
                new UnitSpawnSpec(p2, new WorldPointMm(-150_000, 0), 500, false, UnitKinds.Tank),
            };
            Assert.That(host.TryStartSessionMatch(match, new MatchConfig(new CombatStats(100, 1, 0, 1), specs), out var entities), Is.True);
            server.Economy.SetCredits(p1, 1_000_000);
            var builder = entities[0];

            // Schedule a build at a future tick, then pause before it executes.
            var tick = server.CurrentTick + 3;
            Assert.That(
                host.TrySessionBuild(s1, Header(p1, 1, tick, GameCommandType.Build), builder, new BlueprintId(113), 0, 0).IsAccepted,
                Is.True);
            host.Pause();
            Assert.That(server.Construction.Count, Is.EqualTo(0));

            // Pumping paused time must not execute or drop the scheduled order.
            host.AdvancePauseTicks(10);
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the order stays pending during pause");
            Assert.That(server.CurrentTick, Is.EqualTo(tick - 3), "paused time does not advance the sim tick");

            host.Resume();
            server.ExecuteTicks((int)(tick - server.CurrentTick));
            Assert.That(server.Construction.Count, Is.EqualTo(1), "the order executes exactly once after Resume");
            server.ExecuteTicks(3);
            Assert.That(server.Construction.Count, Is.EqualTo(1), "no second execution");
        }

        // ------------------------------------------------------------------
        // Allocation measurements (zero-GC accept/execute; spawn residual)
        // ------------------------------------------------------------------

        [Test]
        public void BuildReceipt_AfterWarmup_IsAllocationFree()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            // Warmup: accept+execute a build and a cancel so the pools are hot.
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 1, 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = FindFrame(server, 113);
            Assert.That(server.TryOrderCancel(Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel), frame, -1), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            // Measured receipt of a fresh build (no spawn at receipt). Explicit
            // TestDelegate so the value-returning gate binds to the void overload.
            TestDelegate measured = () =>
                server.TryOrderBuild(Header(PlayerOne, 3, server.CurrentTick + 3, GameCommandType.Build), builder, new BlueprintId(113), 10, 0);
            Assert.That(
                measured,
                GcAssert.Not.AllocatingGCMemory(),
                "accepting a build into the schedule allocates nothing after warmup");
        }

        [Test]
        public void CancelExecution_WithoutSpawn_IsAllocationFree()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 1, 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = FindFrame(server, 113);
            // Warmup the execute path with a cancel.
            Assert.That(server.TryOrderCancel(Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel), frame, -1), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            // A fresh frame for the measured cancel.
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 3, server.CurrentTick + 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame2 = FindFrame(server, 113);
            Assert.That(server.TryOrderCancel(Header(PlayerOne, 4, server.CurrentTick + 1, GameCommandType.Cancel), frame2, -1), Is.EqualTo(MatchCommandRejection.None));

            Assert.That(
                () => server.TickOnce(),
                GcAssert.Not.AllocatingGCMemory(),
                "executing a cancel (no spawn) allocates nothing after warmup");
        }

        [Test]
        public void BuildExecution_WithSpawn_ReportsResidualBytes()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            // Warmup the accept/execute path with a build+cancel cycle.
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 1, 1, GameCommandType.Build), builder, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = FindFrame(server, 113);
            Assert.That(server.TryOrderCancel(Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel), frame, -1), Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            // Accept a fresh build, then MEASURE the executing tick (which spawns
            // the frame: UnitRecord + CombatantState). This is a measurement, not
            // a requirement: a future optimization to zero must not break it, so
            // the only success condition is that the frame actually spawned.
            // Codex 1B follow-up: separate ALLOCATIONS (GC.Alloc blocks/bytes on
            // the tick) from OCCUPIED memory (live-heap growth). They differ —
            // the earlier "77 bytes" was a live-heap average, the allocation is
            // the UnitRecord + CombatantState object size.
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 3, server.CurrentTick + 1, GameCommandType.Build), builder, new BlueprintId(113), 10, 0), Is.EqualTo(MatchCommandRejection.None));

            // Allocations: the scoped GC.Alloc recorder counts allocation blocks
            // on this thread (the same mechanism the synthetic playtest scopes).
            // Occupied memory: live-heap growth via GC.GetTotalMemory. These are
            // distinct quantities — the earlier "77 bytes" was a live-heap
            // average, not the per-spawn allocation.
            var scopedRecorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            scopedRecorder.enabled = false;
            scopedRecorder.FilterToCurrentThread();

            var occupiedBefore = System.GC.GetTotalMemory(true);
            scopedRecorder.enabled = true;
            server.TickOnce();
            scopedRecorder.enabled = false;
            var occupiedAfter = System.GC.GetTotalMemory(true);

            var allocBlocks = scopedRecorder.sampleBlockCount;
            var occupiedDelta = occupiedAfter - occupiedBefore;

            Assert.That(server.Construction.Count, Is.EqualTo(1), "the measured tick spawned the frame");
            UnityEngine.Debug.Log(
                $"[1B GC] successful-build execution tick: allocations={allocBlocks} GC.Alloc blocks, " +
                $"occupied-memory delta={occupiedDelta} bytes (live heap). " +
                "Spawn residual (UnitRecord + CombatantState) is the open question — zeroing needs entity-storage pooling, out of 1B scope.");
        }

        private static EntityId FindFrame(MatchServer server, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            server.CopySnapshots(snapshots);
            for (var i = 0; i < snapshots.Length; i++)
            {
                if (snapshots[i].BlueprintId == blueprintId && snapshots[i].CurrentHealth > 0)
                {
                    return snapshots[i].Entity;
                }
            }
            Assert.Fail($"no living frame carries blueprint {blueprintId}");
            return default;
        }
    }
}