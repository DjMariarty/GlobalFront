using System;
using System.Collections.Generic;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using GlobalFront.Server.Replication;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Subpackage 2B-2 (finding 02) stage B: bounded corpse retention,
    /// centralized capacity eviction, monotonic/encodable entity ids and the
    /// long-run stability of the bounded roster.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket2B2CorpseLifecycleTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly CombatStats Passive = new CombatStats(100, 1, 0, 1);
        private static readonly CombatStats ShooterStats = new CombatStats(1_000_000, 100_000, 20_000, 1);

        [Test]
        public void CorpseRetention_ExactBoundaries_SavedSnapshot_AndCommandRejections()
        {
            var server = new MatchServer();
            var doomed = server.SpawnUnitWithEntity(
                new EntityId(1025), PlayerOne, Passive, new WorldPointMm(0, 0), 500);
            server.SpawnUnitWithEntity(
                new EntityId(2000), PlayerOne, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(150_000, 0), 500);
            var attacker = server.SpawnUnitWithEntity(
                new EntityId(2048), PlayerTwo, ShooterStats, new WorldPointMm(0, -19_000), 500);

            uint sequence = 1;
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerTwo, sequence++, 1, GameCommandType.Attack),
                    new[] { attacker }, doomed),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            const ulong deathTick = 1;
            Assert.That(deathTick, Is.EqualTo(server.CurrentTick));
            Assert.That(server.TryGetUnit(doomed, out var corpse), Is.True);
            Assert.That(corpse.CurrentHealth, Is.Zero);
            Assert.That(server.LivingUnitCount, Is.EqualTo(2));
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(1));
            Assert.That(
                server.TryEnqueueStop(
                    new CommandHeader(PlayerOne, sequence++, server.CurrentTick + 1, GameCommandType.Stop),
                    new[] { doomed }),
                Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                "a fresh corpse answers its owner with the pre-existing EntityNotAlive");

            var targetHorizon = deathTick + (ulong)MatchServer.CorpseRetentionTicks;
            server.ExecuteTicks((int)(targetHorizon - 1 - server.CurrentTick));
            Assert.That(server.CurrentTick, Is.EqualTo(targetHorizon - 1));
            Assert.That(server.TryGetUnit(doomed, out _), Is.True,
                "T + R - 1 still retains the corpse");
            Assert.That(
                server.TryEnqueueStop(
                    new CommandHeader(PlayerOne, sequence++, server.CurrentTick + 1, GameCommandType.Stop),
                    new[] { doomed }),
                Is.EqualTo(MatchCommandRejection.EntityNotAlive));

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            var deferredSequence = sequence++;
            Assert.That(
                server.TryEnqueueStop(
                    new CommandHeader(PlayerOne, deferredSequence, server.CurrentTick + 2, GameCommandType.Stop),
                    new[] { doomed }),
                Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                "a dead entity cannot even enter the deferred schedule while T+R-1 keeps it");
            Assert.That(observer.Count, Is.Zero);

            server.ExecuteTicks(1);
            Assert.That(server.CurrentTick, Is.EqualTo(targetHorizon));
            Assert.That(server.TryGetUnit(doomed, out _), Is.False, "T + R evicts the corpse");
            Assert.That(server.UnitCount, Is.EqualTo(2));
            Assert.That(server.RetainedCorpseCount, Is.Zero);
            Assert.That(
                server.TryEnqueueStop(
                    new CommandHeader(PlayerOne, sequence++, server.CurrentTick + 1, GameCommandType.Stop),
                    new[] { doomed }),
                Is.EqualTo(MatchCommandRejection.UnknownEntity));
            Assert.That(
                server.TryEnqueueMove(
                    new CommandHeader(PlayerOne, sequence++, server.CurrentTick + 1, GameCommandType.Move),
                    new[] { doomed },
                    new WorldPointMm(10_000, 0),
                    new FormationSpec(1, 2000, CardinalFacing.East)),
                Is.EqualTo(MatchCommandRejection.UnknownEntity));

            server.ExecuteTicks(1);
            Assert.That(server.CurrentTick, Is.EqualTo(targetHorizon + 1));
            Assert.That(server.TryGetUnit(doomed, out _), Is.False);
            server.SetExecutionObserver(null);
        }

        [Test]
        public void CorpseRetention_TerminalDeathTick_StillCleansRegistrationsAndOutcome()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 12_345);
            server.Economy.SetCredits(PlayerTwo, 12_345);
            var victim = server.SpawnUnitWithEntity(
                new EntityId(1025), PlayerTwo, Passive, new WorldPointMm(0, 0), 500);
            var killer = server.SpawnUnitWithEntity(
                new EntityId(2048), PlayerOne, ShooterStats, new WorldPointMm(0, -19_000), 500);
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, 1, 1, GameCommandType.Attack),
                    new[] { killer }, victim),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var outcomeAtDeath = server.Outcome;
            var creditsOne = server.Economy.GetCredits(PlayerOne);
            var creditsTwo = server.Economy.GetCredits(PlayerTwo);
            const ulong deathTick = 1;
            Assert.That(server.CurrentTick, Is.EqualTo(deathTick));
            Assert.That(server.Outcome.IsTerminal, Is.True);
            Assert.That(server.Outcome.Winner, Is.EqualTo(PlayerOne));
            Assert.That(server.TryGetUnit(victim, out var dead), Is.True);
            Assert.That(dead.CurrentHealth, Is.Zero);
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(1));

            var horizon = deathTick + (ulong)MatchServer.CorpseRetentionTicks;
            server.ExecuteTicks((int)(horizon - 1 - server.CurrentTick));
            var snapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
            Assert.That(server.CurrentTick, Is.EqualTo(horizon - 1));
            Assert.That(server.TryGetUnit(victim, out var stillThere), Is.True,
                "terminal outcome still retains a corpse through T + R - 1");
            Assert.That(stillThere.CurrentHealth, Is.Zero);
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(1));
            Assert.That(server.UnitCount, Is.EqualTo(2));
            var copiedBefore = server.CopySnapshots(snapshots);
            Assert.That(copiedBefore, Is.EqualTo(2));
            Assert.That(snapshots[0].Entity.Value, Is.EqualTo(1025UL));
            Assert.That(snapshots[1].Entity.Value, Is.EqualTo(2048UL));
            Assert.That(server.Outcome, Is.EqualTo(outcomeAtDeath));
            Assert.That(server.TryGetUnit(killer, out var killerAlive) && killerAlive.CurrentHealth > 0, Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsOne));
            Assert.That(server.Economy.GetCredits(PlayerTwo), Is.EqualTo(creditsTwo));

            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            recorder.enabled = true;
            server.TickOnce();
            recorder.enabled = false;
            Assert.That(recorder.sampleBlockCount, Is.Zero,
                "terminal corpse expiry allocates nothing");
            Assert.That(server.CurrentTick, Is.EqualTo(horizon));
            Assert.That(server.TryGetUnit(victim, out _), Is.False,
                "terminal outcome still retires the processed corpse at T + R");
            Assert.That(server.RetainedCorpseCount, Is.Zero);
            Assert.That(server.UnitCount, Is.EqualTo(1));
            Assert.That(server.CopySnapshots(snapshots), Is.EqualTo(1));
            Assert.That(snapshots[0].Entity.Value, Is.EqualTo(2048UL));
            Assert.That(server.Outcome, Is.EqualTo(outcomeAtDeath));
            Assert.That(server.TryGetUnit(killer, out killerAlive) && killerAlive.CurrentHealth > 0, Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsOne));
            Assert.That(server.Economy.GetCredits(PlayerTwo), Is.EqualTo(creditsTwo));

            server.ExecuteTicks(1);
            Assert.That(server.CurrentTick, Is.EqualTo(horizon + 1));
            Assert.That(server.TryGetUnit(victim, out _), Is.False);
            Assert.That(server.RetainedCorpseCount, Is.Zero);
            Assert.That(server.UnitCount, Is.EqualTo(1));
            Assert.That(server.CopySnapshots(snapshots), Is.EqualTo(1));
            Assert.That(server.Outcome, Is.EqualTo(outcomeAtDeath), "terminal outcome never reopens");
            Assert.That(server.TryGetUnit(killer, out killerAlive) && killerAlive.CurrentHealth > 0, Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsOne),
                "terminal expiry issues no refund");
            Assert.That(server.Economy.GetCredits(PlayerTwo), Is.EqualTo(creditsTwo));
        }

        [Test]
        public void Capacity1024_Refuses1025_FreeOnDeathAndCancelThenBuild_ReadyOrderHeldAndReleased()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 100_000_000);
            server.Economy.SetCredits(PlayerTwo, 100_000_000);
            var builder = server.SpawnUnitWithEntity(
                new EntityId(1), PlayerOne, Passive, new WorldPointMm(0, -10_000), 500,
                false, UnitKinds.Tank, 174);
            var attacker = server.SpawnUnitWithEntity(
                new EntityId(2), PlayerTwo, new CombatStats(1_000_000, 100_000, 500_000, 1),
                new WorldPointMm(-150_000, -19_000), 500);
            var victim = server.SpawnUnitWithEntity(
                new EntityId(1024), PlayerOne, Passive, new WorldPointMm(-150_000, 0), 500);
            for (var index = 0; index < 1021; index++)
            {
                server.SpawnUnit(
                    PlayerOne, Passive,
                    new WorldPointMm(150_000, 100_000 + index * 10), 500);
            }

            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.LivingUnitCount, Is.EqualTo(1024));
            var nextBefore = server.NextEntityValue;
            Assert.Throws<InvalidOperationException>(() =>
                server.SpawnUnit(PlayerOne, Passive, new WorldPointMm(0, 0), 500));
            Assert.That(server.NextEntityValue, Is.EqualTo(nextBefore),
                "a refused spawn consumes no id");

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var rejectedSequence = (uint)1;
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, rejectedSequence, server.CurrentTick + 1, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(observer.TryFind(rejectedSequence, out var rejected), Is.True);
            Assert.That(rejected.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            Assert.That(server.Construction.Count, Is.Zero);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "capacity refusal spends no money");
            Assert.That(server.NextEntityValue, Is.EqualTo(nextBefore), "capacity refusal consumes no id");
            Assert.That(server.UnitCount, Is.EqualTo(1024));

            // Kill one passive P1 target; the fresh corpse is evicted by the
            // next Build execution at capacity, freeing the slot.
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerTwo, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, victim),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(1));
            Assert.That(server.LivingUnitCount, Is.EqualTo(1023));

            var buildAfterDeath = (uint)2;
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, buildAfterDeath, server.CurrentTick + 1, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(observer.TryFind(buildAfterDeath, out var executed), Is.True);
            Assert.That(executed.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            Assert.That(server.TryGetUnit(victim, out _), Is.False,
                "the fresh corpse was evicted to open capacity");
            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.LivingUnitCount, Is.EqualTo(1024));

            // Cancel -> Build in the same tick while the cancelled frame sits
            // at HP 0 until the post-combat sweep.
            server.ExecuteTicks(1); // tick 3: let the frame use one construction step
            var frameId = server.Construction.GetAt(0).BuildingEntityId;
            var creditsBeforePair = server.Economy.GetCredits(PlayerOne);
            var cancelSequence = (uint)3;
            var rebuildSequence = (uint)4;
            Assert.That(
                server.TryOrderCancel(
                    new CommandHeader(PlayerOne, cancelSequence, server.CurrentTick + 1, GameCommandType.Cancel),
                    new EntityId(frameId), -1),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, rebuildSequence, server.CurrentTick + 1, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(observer.TryFind(cancelSequence, out var cancelled), Is.True);
            Assert.That(cancelled.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(observer.TryFind(rebuildSequence, out var rebuilt), Is.True);
            Assert.That(rebuilt.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.TryGetUnit(new EntityId(frameId), out _), Is.False,
                "cancelled HP-0 record is gone before the new build completes");
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBeforePair),
                "cancel refunds once and the new same-tick build spends once");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void FullLivingRoster_ReadyProductionOrderIsHeld_ThenReleasedByEarlyCorpseEviction()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 100_000_000);
            server.Economy.SetCredits(PlayerTwo, 100_000_000);
            var attacker = server.SpawnUnitWithEntity(
                new EntityId(1), PlayerTwo, new CombatStats(1_000_000, 100_000, 500_000, 1),
                new WorldPointMm(0, -19_000), 500);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 2, new WorldPointMm(0, 0), new BuildingFootprint(3_000, 3_000),
                    ConstructionMethod.Modular, 1000, 2_000, -2,
                    true, null, UnitKinds.BaseStructure, 114, out _),
                Is.True);
            server.ExecuteTicks(1);
            Assert.That(server.Production.TryGetBuildingState(2, out _), Is.True);
            for (var index = 0; index < 1022; index++)
            {
                server.SpawnUnit(
                    PlayerOne, Passive,
                    new WorldPointMm(150_000, 100_000 + index * 10), 500);
            }

            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.LivingUnitCount, Is.EqualTo(1024));
            Assert.That(
                server.TryEnqueueProduce(PlayerOne, 2, 100, 1, 100, out var rejection),
                Is.True, rejection.ToString());
            var creditsAfterOrder = server.Economy.GetCredits(PlayerOne);
            var nextBefore = server.NextEntityValue;
            server.ExecuteTicks(5);
            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.NextEntityValue, Is.EqualTo(nextBefore),
                "held ready order consumes no id while every slot is living");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAfterOrder));
            Assert.That(server.Production.TryGetQueueItem(2, 0, out var held), Is.True);
            Assert.That(held.RemainingTicks, Is.EqualTo(0), "ready order is held, not lost");

            // A death leaves a corpse; the next AdvanceProduction evicts it
            // early under pressure and the held order completes.
            var victim = new EntityId(1024);
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerTwo, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, victim),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(1));
            var nextBeforeRelease = server.NextEntityValue;
            server.ExecuteTicks(1);
            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.LivingUnitCount, Is.EqualTo(1024));
            Assert.That(server.TryGetUnit(new EntityId(nextBeforeRelease), out var produced), Is.True,
                "the held factory order spawns once a corpse frees the slot");
            Assert.That(produced.Owner, Is.EqualTo(PlayerOne));
            Assert.That(server.NextEntityValue, Is.EqualTo(nextBeforeRelease + 1));
            Assert.That(server.TryGetUnit(victim, out _), Is.False);
        }

        [Test]
        public void Synchronous1200StartsAndCancels_BeforeTickAdvance_PressureEvictsAndExpiryClears()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            server.Economy.SetCredits(PlayerTwo, 1_000_000);
            var livingOne = server.SpawnUnitWithEntity(
                new EntityId(1), PlayerOne, Passive, new WorldPointMm(-150_000, 0), 500);
            var livingTwo = server.SpawnUnitWithEntity(
                new EntityId(2), PlayerTwo, Passive, new WorldPointMm(150_000, 0), 500);
            const int paidCost = 500;
            const int pairs = 1200;
            var initialCredits = server.Economy.GetCredits(PlayerOne);
            var peakRoster = server.UnitCount;

            for (var pair = 0; pair < pairs; pair++)
            {
                var frameId = new EntityId((ulong)(1000 + pair));
                Assert.That(server.Economy.TrySpendCredits(PlayerOne, paidCost), Is.True);
                Assert.That(
                    server.TryStartBuilding(
                        PlayerOne, frameId.Value, new WorldPointMm(0, 0),
                        new BuildingFootprint(2_000, 2_000), ConstructionMethod.DozerWorker,
                        1000, paidCost, 0, false, null, UnitKinds.BaseStructure, 113,
                        out var rejection),
                    Is.True, $"pair {pair}: {rejection}");
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(initialCredits - paidCost));
                Assert.That(server.TryGetUnit(frameId, out var frame), Is.True);
                Assert.That(frame.CurrentHealth, Is.GreaterThan(0));

                Assert.That(server.TryCancelBuilding(PlayerOne, frameId.Value, out var refund), Is.True);
                Assert.That(refund, Is.EqualTo(paidCost), $"pair {pair}: full single refund");
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(initialCredits),
                    $"pair {pair}: wallet returns to the starting balance");
                Assert.That(server.TryCancelBuilding(PlayerOne, frameId.Value, out var secondRefund), Is.False);
                Assert.That(secondRefund, Is.Zero, "a repeated cancel never refunds twice");
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(initialCredits));
                Assert.That(server.Construction.Count, Is.Zero);
                Assert.That(server.CurrentTick, Is.Zero, "no tick has advanced during the synchronous pairs");
                if (server.UnitCount > peakRoster)
                {
                    peakRoster = server.UnitCount;
                }
            }

            Assert.That(peakRoster, Is.EqualTo(1024));
            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.LivingUnitCount, Is.EqualTo(2), "both living units survived all pressure");
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(1022));
            Assert.That(server.TryGetUnit(livingOne, out var livingSnapshotOne) && livingSnapshotOne.CurrentHealth > 0, Is.True);
            Assert.That(server.TryGetUnit(livingTwo, out var livingSnapshotTwo) && livingSnapshotTwo.CurrentHealth > 0, Is.True);
            Assert.That(server.TryGetUnit(new EntityId(1000), out _), Is.False,
                "the oldest fresh corpse was evicted under synchronous pressure");
            Assert.That(server.TryGetUnit(new EntityId(1177), out _), Is.False);
            Assert.That(server.TryGetUnit(new EntityId(1178), out var retained), Is.True);
            Assert.That(retained.CurrentHealth, Is.Zero);
            Assert.That(server.TryGetUnit(new EntityId(2199), out var newest), Is.True);
            Assert.That(newest.CurrentHealth, Is.Zero);

            // The next tick cleans the retained corpses with DeathTick=1;
            // natural expiry is T+R=301, so T+R-1 must still retain them.
            server.ExecuteTicks(MatchServer.CorpseRetentionTicks);
            Assert.That(server.CurrentTick, Is.EqualTo(MatchServer.CorpseRetentionTicks));
            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(1022),
                "T+R-1 still retains every processed corpse without pressure");
            Assert.That(server.LivingUnitCount, Is.EqualTo(2));

            server.ExecuteTicks(1);
            Assert.That(server.CurrentTick, Is.EqualTo(MatchServer.CorpseRetentionTicks + 1));
            Assert.That(server.UnitCount, Is.EqualTo(2));
            Assert.That(server.LivingUnitCount, Is.EqualTo(2));
            Assert.That(server.RetainedCorpseCount, Is.Zero);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(initialCredits));
            Assert.That(server.TryGetUnit(livingOne, out livingSnapshotOne) && livingSnapshotOne.CurrentHealth > 0, Is.True);
            Assert.That(server.TryGetUnit(livingTwo, out livingSnapshotTwo) && livingSnapshotTwo.CurrentHealth > 0, Is.True);
            UnityEngine.Debug.Log(
                $"[2B2] synchronous 1200 start/cancel pairs at tick0: peak={peakRoster}, " +
                $"final units=2, retained after expiry={server.RetainedCorpseCount}, " +
                $"credits={server.Economy.GetCredits(PlayerOne)}, tick={server.CurrentTick}");
        }

        [Test]
        public void TwoThousandPlus_FactoryQueueProducedUnits_WithCombatDeaths_AndPower()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 100_000_000);
            server.Economy.SetCredits(PlayerTwo, 100_000_000);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(150_000, 0), new BuildingFootprint(2_000, 2_000),
                    ConstructionMethod.Modular, 1000, 800, 8, false, null,
                    UnitKinds.BaseStructure, 111, out var reactorRejection),
                Is.True, reactorRejection.ToString());
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 901, new WorldPointMm(0, 0), new BuildingFootprint(3_000, 3_000),
                    ConstructionMethod.Modular, 1000, 2_000, -2,
                    true, new WorldPointMm(0, 5_000),
                    UnitKinds.BaseStructure, 114, out var factoryRejection),
                Is.True, factoryRejection.ToString());
            // Attacker at 22 m: outside the 18 m auto-acquire radius of the
            // factory (0,0), but inside the radius of the 5 m exit point.
            // Spawned before the first tick so the match never becomes
            // terminal with only PlayerOne's buildings alive.
            var attacker = server.SpawnUnitWithEntity(
                new EntityId(902), PlayerTwo, new CombatStats(1_000_000, 100_000, 500_000, 1),
                new WorldPointMm(0, 22_000), 500, autoAcquire: true);
            server.ExecuteTicks(1);
            Assert.That(server.Outcome.IsTerminal, Is.False);
            Assert.That(server.Construction.Count, Is.Zero);
            Assert.That(server.Production.TryGetBuildingState(901, out _), Is.True);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.False,
                "the reactor keeps the factory on normal power");
            var initialNext = server.NextEntityValue;
            var produced = 0;
            var deaths = 0;
            EntityId lastProduced = default;
            EntityId lastCountedDead = default;
            var ticks = 0;
            while (produced < 2100 && ticks < 6000)
            {
                if (!server.Production.TryGetQueueItem(901, 0, out _))
                {
                    Assert.That(
                        server.TryEnqueueProduce(PlayerOne, 901, 100, 1, 1, out var orderRejection),
                        Is.True, orderRejection.ToString());
                }

                server.ExecuteTicks(1);
                ticks++;
                var previousId = lastProduced;
                var totalProduced = (int)(server.NextEntityValue - initialNext);
                if (totalProduced > produced)
                {
                    produced = totalProduced;
                    lastProduced = new EntityId(initialNext + (ulong)produced - 1);
                }

                if (previousId.IsValid && previousId.Value != lastCountedDead.Value &&
                    server.TryGetUnit(previousId, out var previous) && previous.CurrentHealth == 0)
                {
                    lastCountedDead = previousId;
                    deaths++;
                }
            }

            server.ExecuteTicks(2);
            if (lastProduced.IsValid && lastProduced.Value != lastCountedDead.Value &&
                server.TryGetUnit(lastProduced, out var finalProduced) && finalProduced.CurrentHealth == 0)
            {
                lastCountedDead = lastProduced;
                deaths++;
            }

            Assert.That(produced, Is.EqualTo(2100), "2100 units released through the real factory queue");
            Assert.That(deaths, Is.EqualTo(2100), "every released unit died in combat");
            Assert.That(server.Outcome.IsTerminal, Is.False);
            Assert.That(server.TryGetUnit(new EntityId(900), out var reactor) && reactor.CurrentHealth > 0, Is.True);
            Assert.That(server.TryGetUnit(new EntityId(901), out var factory) && factory.CurrentHealth > 0, Is.True);
            Assert.That(server.TryGetUnit(attacker, out var attackerState) && attackerState.CurrentHealth > 0, Is.True);
            Assert.That(server.LivingUnitCount, Is.EqualTo(3));
            Assert.That(server.UnitCount, Is.LessThan(400),
                "the 2100 produced corpses are bounded by retention");
            Assert.That(server.RetainedCorpseCount, Is.GreaterThanOrEqualTo(298));
            Assert.That(server.RetainedCorpseCount, Is.LessThanOrEqualTo(MatchServer.CorpseRetentionTicks + 2));
            Assert.That(server.TryGetUnit(lastProduced, out var lastCorpse), Is.True);
            Assert.That(lastCorpse.CurrentHealth, Is.Zero);
            UnityEngine.Debug.Log(
                $"[2B2] factory queue: produced={produced}, deaths={deaths}, ticks={ticks}, " +
                $"tick={server.CurrentTick}, units={server.UnitCount}, living={server.LivingUnitCount}, " +
                $"corpses={server.RetainedCorpseCount}, lastId={lastProduced.Value}, lowPower=false");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void TenThousandBuildCancelPairs_TwoLive_BoundedRoster_ThenFactoryProduceHighId()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 100_000_000);
            server.Economy.SetCredits(PlayerTwo, 100_000_000);
            var builder = server.SpawnUnitWithEntity(
                new EntityId(1), PlayerOne, Passive, new WorldPointMm(0, -10_000), 500,
                false, UnitKinds.Tank, 174);
            server.SpawnUnitWithEntity(
                new EntityId(2), PlayerTwo, Passive, new WorldPointMm(150_000, 0), 500);
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            var creditsStart = server.Economy.GetCredits(PlayerOne);
            var peakRoster = server.UnitCount;
            uint sequence = 1;
            const int pairs = 10_000;
            for (var pair = 0; pair < pairs; pair++)
            {
                var buildSequence = sequence++;
                Assert.That(
                    server.TryOrderBuild(
                        new CommandHeader(PlayerOne, buildSequence, server.CurrentTick + 1, GameCommandType.Build),
                        builder, new BlueprintId(113), 0, 0),
                    Is.EqualTo(MatchCommandRejection.None), $"pair {pair} build receipt");
                server.ExecuteTicks(1);
                Assert.That(observer.TryFind(buildSequence, out var buildResult), Is.True);
                Assert.That(buildResult.Rejection, Is.EqualTo(MatchCommandRejection.None),
                    $"pair {pair} build execution");
                Assert.That(server.Construction.Count, Is.EqualTo(1), $"pair {pair} site created");

                var frameId = server.Construction.GetAt(0).BuildingEntityId;
                var cancelSequence = sequence++;
                Assert.That(
                    server.TryOrderCancel(
                        new CommandHeader(PlayerOne, cancelSequence, server.CurrentTick + 1, GameCommandType.Cancel),
                        new EntityId(frameId), -1),
                    Is.EqualTo(MatchCommandRejection.None), $"pair {pair} cancel receipt");
                server.ExecuteTicks(1);
                Assert.That(observer.TryFind(cancelSequence, out var cancelResult), Is.True);
                Assert.That(cancelResult.Rejection, Is.EqualTo(MatchCommandRejection.None),
                    $"pair {pair} cancel execution");
                Assert.That(server.Construction.Count, Is.Zero, $"pair {pair} site freed");
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsStart),
                    $"pair {pair} exact refund");
                if (server.UnitCount > peakRoster)
                {
                    peakRoster = server.UnitCount;
                }
            }

            Assert.That(server.UnitCount, Is.LessThan(400),
                "retention bounds the roster instead of growing with history");
            Assert.That(server.RetainedCorpseCount, Is.LessThanOrEqualTo(MatchServer.CorpseRetentionTicks / 2 + 4));
            Assert.That(server.NextEntityValue, Is.GreaterThan(10_000));
            UnityEngine.Debug.Log(
                $"[2B2] 10k build/cancel pairs: tick={server.CurrentTick}, UnitCount={server.UnitCount}, " +
                $"living={server.LivingUnitCount}, corpses={server.RetainedCorpseCount}, peak={peakRoster}, " +
                $"nextId={server.NextEntityValue}, credits={server.Economy.GetCredits(PlayerOne)}");

            // Really finish a factory and produce a unit with id > 10 000.
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, sequence++, server.CurrentTick + 1, GameCommandType.Build),
                    builder, new BlueprintId(114), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var factoryId = server.Construction.GetAt(0).BuildingEntityId;
            Assert.That(factoryId, Is.GreaterThan(10_000UL));
            var guard = 0;
            while (server.Construction.Count > 0 && guard++ < 2000)
            {
                server.ExecuteTicks(1);
            }

            Assert.That(server.Construction.Count, Is.Zero, "factory completes through the real build path");
            Assert.That(server.Production.TryGetBuildingState(factoryId, out _), Is.True);
            Assert.That(
                server.TryEnqueueProduce(PlayerOne, factoryId, 100, 5, 100, out var rejection),
                Is.True, rejection.ToString());
            guard = 0;
            EntityId produced = default;
            var nextBeforeProduce = server.NextEntityValue;
            while (guard++ < 30)
            {
                server.ExecuteTicks(1);
                for (var index = 0; index < 64; index++)
                {
                    if (server.TryGetUnit(new EntityId(nextBeforeProduce), out _))
                    {
                        produced = new EntityId(nextBeforeProduce);
                        break;
                    }
                }

                if (produced.IsValid)
                {
                    break;
                }
            }

            Assert.That(produced.IsValid, Is.True, "factory produced a unit");
            Assert.That(produced.Value, Is.GreaterThan(10_000UL));
            Assert.That(server.TryGetUnit(produced, out var producedSnapshot), Is.True);
            Assert.That(producedSnapshot.Owner, Is.EqualTo(PlayerOne));
            UnityEngine.Debug.Log(
                $"[2B2] produced unit id={produced.Value}, tick={server.CurrentTick}, " +
                $"UnitCount={server.UnitCount}, construction={server.Construction.Count}");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void ExplicitIds_LowerThanCounterAllowed_RetiredRejected_EncodableLimitAndCounterOverflow()
        {
            // The concrete "builder 900 then frame 800" shape through the real
            // TryStartBuilding entrance: 800 is a never-issued gap below the
            // counter and must be accepted.
            var gapServer = new MatchServer();
            gapServer.SpawnUnitWithEntity(
                new EntityId(900), PlayerOne, Passive, new WorldPointMm(0, -10_000), 500,
                false, UnitKinds.Tank, 174);
            Assert.That(
                gapServer.TryStartBuilding(
                    PlayerOne, 800, new WorldPointMm(0, 0), new BuildingFootprint(2_000, 2_000),
                    ConstructionMethod.DozerWorker, 1000, 500, 0,
                    true, null, UnitKinds.BaseStructure, 113, out var gapRejection),
                Is.True, gapRejection.ToString());
            Assert.That(gapServer.TryGetUnit(new EntityId(800), out _), Is.True);
            Assert.That(gapServer.NextEntityValue, Is.EqualTo(901UL),
                "an issued gap id must not move the auto counter");
            Assert.That(
                gapServer.TryStartBuilding(
                    PlayerOne, 800, new WorldPointMm(20_000, 0), new BuildingFootprint(2_000, 2_000),
                    ConstructionMethod.DozerWorker, 1000, 500, 0,
                    true, null, UnitKinds.BaseStructure, 113, out var replayRejection),
                Is.False);
            Assert.That(replayRejection, Is.EqualTo(ConstructionStartRejection.InvalidEntityId));

            var server = new MatchServer();
            var builder = server.SpawnUnitWithEntity(
                new EntityId(900), PlayerOne, Passive, new WorldPointMm(0, 0), 500,
                false, UnitKinds.Tank, 174);
            var frame = server.SpawnUnitWithEntity(
                new EntityId(800), PlayerOne, Passive, new WorldPointMm(5_000, 0), 500);
            Assert.That(server.NextEntityValue, Is.EqualTo(901UL));
            var attacker = server.SpawnUnit(PlayerTwo, ShooterStats, new WorldPointMm(0, -19_000), 500);
            Assert.That(attacker.Value, Is.EqualTo(901UL), "auto ids continue above explicit 900");
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerTwo, 1, 1, GameCommandType.Attack),
                    new[] { attacker }, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(frame, out var dead) && dead.CurrentHealth == 0, Is.True);
            server.ExecuteTicks(MatchServer.CorpseRetentionTicks);
            Assert.That(server.TryGetUnit(frame, out _), Is.False);
            Assert.That(server.NextEntityValue, Is.EqualTo(902UL));

            Assert.Throws<ArgumentException>(() =>
                server.SpawnUnitWithEntity(new EntityId(800), PlayerOne, Passive, new WorldPointMm(0, 0), 500));
            Assert.Throws<ArgumentException>(() =>
                server.SpawnUnitWithEntity(new EntityId(900), PlayerOne, Passive, new WorldPointMm(0, 0), 500));
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 800, new WorldPointMm(20_000, 0), new BuildingFootprint(2_000, 2_000),
                    ConstructionMethod.DozerWorker, 1000, 500, 0,
                    true, null, UnitKinds.BaseStructure, 113, out var rejection),
                Is.False, "a retired explicit id is rejected by TryStartBuilding too");
            Assert.That(rejection, Is.EqualTo(ConstructionStartRejection.InvalidEntityId));

            var revivedGap = server.SpawnUnitWithEntity(
                new EntityId(700), PlayerOne, Passive, new WorldPointMm(1_000, 0), 500);
            Assert.That(revivedGap.Value, Is.EqualTo(700UL),
                "a never-issued gap id below the counter stays available");

            var limitServer = new MatchServer();
            limitServer.SpawnUnitWithEntity(
                new EntityId(MatchServer.MaxEncodableEntityValue), PlayerOne, Passive,
                new WorldPointMm(0, 0), 500);
            limitServer.SpawnUnitWithEntity(
                new EntityId(1), PlayerTwo, Passive, new WorldPointMm(150_000, 0), 500);
            Assert.That(limitServer.NextEntityValue, Is.EqualTo(MatchServer.MaxEncodableEntityValue + 1UL));
            var nextAtLimit = limitServer.NextEntityValue;
            Assert.Throws<InvalidOperationException>(() =>
                limitServer.SpawnUnit(PlayerOne, Passive, new WorldPointMm(100, 0), 500));
            Assert.That(limitServer.NextEntityValue, Is.EqualTo(nextAtLimit));
            Assert.Throws<ArgumentException>(() =>
                limitServer.SpawnUnitWithEntity(
                    new EntityId(MatchServer.MaxEncodableEntityValue + 1), PlayerOne, Passive,
                    new WorldPointMm(200, 0), 500));
        }

        [Test]
        public void OldDeferredOrder_AfterEarlyEviction_DoesNotTouchNewSlotOwner_AndIsUnknown()
        {
            var server = new MatchServer();
            var doomed = server.SpawnUnitWithEntity(
                new EntityId(1025), PlayerOne, Passive, new WorldPointMm(0, 0), 500);
            server.SpawnUnitWithEntity(
                new EntityId(2000), PlayerOne, Passive, new WorldPointMm(150_000, 0), 500);
            var attacker = server.SpawnUnitWithEntity(
                new EntityId(2048), PlayerTwo, ShooterStats, new WorldPointMm(0, -19_000), 500);
            Assert.That(
                server.TryEnqueueMove(
                    new CommandHeader(PlayerOne, 1, 60, GameCommandType.Move),
                    new[] { doomed }, new WorldPointMm(50_000, 50_000),
                    new FormationSpec(1, 2000, CardinalFacing.East)),
                Is.EqualTo(MatchCommandRejection.None), "deferred while alive");
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerTwo, 1, 1, GameCommandType.Attack),
                    new[] { attacker }, doomed),
                Is.EqualTo(MatchCommandRejection.None));
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(doomed, out var dead) && dead.CurrentHealth == 0, Is.True);

            // Fill the roster to 1024 living records; the next spawn evicts
            // the early corpse at tick 1, far before tick 60 and retention.
            for (var index = 0; index < 1021; index++)
            {
                server.SpawnUnit(
                    PlayerOne, Passive,
                    new WorldPointMm(100_000, 100_000 + index * 10), 500);
            }

            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.TryGetUnit(doomed, out _), Is.True,
                "the roster is full but the fresh corpse has not been evicted yet");
            server.SpawnUnit(PlayerOne, Passive, new WorldPointMm(100_000, 120_000), 500);
            Assert.That(server.UnitCount, Is.EqualTo(1024));
            Assert.That(server.TryGetUnit(doomed, out _), Is.False,
                "capacity pressure evicted the fresh corpse before its natural deadline");
            var newSlotOwner = new EntityId(server.NextEntityValue - 1);
            Assert.That(newSlotOwner.Value, Is.Not.EqualTo(1025UL));
            Assert.That(server.TryGetUnit(newSlotOwner, out var ownerSnapshot), Is.True);
            var ownerStart = ownerSnapshot.Position;
            Assert.Throws<ArgumentException>(() =>
                server.SpawnUnitWithEntity(
                    new EntityId(1025), PlayerOne, Passive, new WorldPointMm(100, 100), 500),
                "the retired id may not be reused by a new slot owner");

            server.ExecuteTicks(60 - (int)server.CurrentTick);
            Assert.That(observer.TryFind(1, out var oldResult), Is.True);
            Assert.That(oldResult.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "the deferred Move executes as a no-op on the missing id");
            Assert.That(server.TryGetUnit(newSlotOwner, out ownerSnapshot), Is.True);
            Assert.That(ownerSnapshot.Position, Is.EqualTo(ownerStart),
                "the new roster occupant is untouched by the old id's order");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void NaturalExpiry_MassCorpses_T101_AndZeroGcSweep()
        {
            var server = new MatchServer();
            var attackers = new EntityId[100];
            for (var index = 0; index < attackers.Length; index++)
            {
                attackers[index] = server.SpawnUnit(
                    PlayerOne, new CombatStats(1_000_000, 100_000, 200_000, 1),
                    new WorldPointMm(index * 10, 0), 500, autoAcquire: false);
            }

            server.SpawnUnit(PlayerTwo, Passive, new WorldPointMm(150_000, 0), 500);
            var targets = new EntityId[300];
            for (var index = 0; index < targets.Length; index++)
            {
                targets[index] = server.SpawnUnit(
                    PlayerTwo, new CombatStats(1, 1, 0, 1),
                    new WorldPointMm((index % 30) * 500 - 7_000, (index / 30) * 500 - 2_000),
                    500, autoAcquire: false);
            }

            uint sequence = 1;
            for (var round = 0; round < 3; round++)
            {
                var tick = (ulong)(round + 1);
                for (var index = 0; index < attackers.Length; index++)
                {
                    Assert.That(
                        server.TryEnqueueAttack(
                            new CommandHeader(PlayerOne, sequence++, tick, GameCommandType.Attack),
                            new[] { attackers[index] }, targets[(round * 100) + index]),
                        Is.EqualTo(MatchCommandRejection.None));
                }
            }

            // Mass death on ticks 1..3; warm up every tick path before the
            // measured window (tick 20 .. 340 crosses the T+R = 301..303 edge).
            server.ExecuteTicks(20);
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(300),
                "all 300 targets are processed corpses before the measured window");

            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();
            var occupiedBefore = GC.GetTotalMemory(true);
            recorder.enabled = true;
            var expiredTotal = 0;
            var start = DateTime.UtcNow;
            for (var index = 0; index < 320; index++)
            {
                var before = server.UnitCount;
                server.TickOnce();
                if (server.UnitCount < before)
                {
                    expiredTotal += before - server.UnitCount;
                }
            }

            recorder.enabled = false;
            var occupiedAfter = GC.GetTotalMemory(true);
            var elapsed = (DateTime.UtcNow - start).TotalMilliseconds;
            UnityEngine.Debug.Log(
                $"[2B2 GC] natural corpse expiry over 320 ticks: expired={expiredTotal}, " +
                $"remainingCorpses={server.RetainedCorpseCount}, remainingUnits={server.UnitCount}, " +
                $"GC.Alloc blocks={recorder.sampleBlockCount}, time={elapsed:F1} ms");
            Assert.That(expiredTotal, Is.GreaterThanOrEqualTo(250),
                "mass expiry actually removed processed corpses");
            Assert.That(server.RetainedCorpseCount, Is.LessThanOrEqualTo(2));
            Assert.That(recorder.sampleBlockCount, Is.EqualTo(0),
                "natural expiry/compaction allocates nothing");
            Assert.That(occupiedAfter - occupiedBefore, Is.LessThanOrEqualTo(0));
        }

        [Test]
        public void TwoThousandPlus_SpawnsDeaths_WithCombatMovementHighIds_NoPrematureTerminal()
        {
            var server = new MatchServer();
            var attacker = server.SpawnUnitWithEntity(
                new EntityId(15000), PlayerOne, new CombatStats(1_000_000, 100_000, 500_000, 1),
                new WorldPointMm(0, 0), 500);
            var survivor = server.SpawnUnitWithEntity(
                new EntityId(15001), PlayerTwo, Passive, new WorldPointMm(500_000, 0), 500);
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            uint sequence = 1;
            const int cycles = 2100;
            EntityId lastTarget = default;
            for (var cycle = 0; cycle < cycles; cycle++)
            {
                var target = server.SpawnUnit(
                    PlayerTwo, new CombatStats(1, 1, 0, 1),
                    new WorldPointMm(1_000, 0), 500, autoAcquire: false);
                Assert.That(target.Value, Is.GreaterThan(15000UL));
                lastTarget = target;
                var moveSequence = sequence++;
                Assert.That(
                    server.TryEnqueueMove(
                        new CommandHeader(PlayerTwo, moveSequence, server.CurrentTick + 1, GameCommandType.Move),
                        new[] { target }, new WorldPointMm(5_000, 0),
                        new FormationSpec(1, 2000, CardinalFacing.East)),
                    Is.EqualTo(MatchCommandRejection.None));
                var attackSequence = sequence++;
                Assert.That(
                    server.TryEnqueueAttack(
                        new CommandHeader(PlayerOne, attackSequence, server.CurrentTick + 1, GameCommandType.Attack),
                        new[] { attacker }, target),
                    Is.EqualTo(MatchCommandRejection.None));
                server.ExecuteTicks(1);
                Assert.That(server.Outcome.IsTerminal, Is.False,
                    $"cycle {cycle} must not end the match prematurely");
                Assert.That(observer.TryFind(moveSequence, out var moveResult), Is.True);
                Assert.That(moveResult.Rejection, Is.EqualTo(MatchCommandRejection.None));
                Assert.That(observer.TryFind(attackSequence, out var attackResult), Is.True);
                Assert.That(attackResult.Rejection, Is.EqualTo(MatchCommandRejection.None));
                Assert.That(server.TryGetUnit(target, out var dead), Is.True);
                Assert.That(dead.CurrentHealth, Is.Zero);
                if (cycle == 0)
                {
                    Assert.That(dead.Position, Is.EqualTo(new WorldPointMm(1_500, 0)),
                        "the target moved one step before the lethal combat resolution");
                }

                Assert.That(server.UnitCount, Is.LessThan(1024));
            }

            Assert.That(server.TryGetUnit(attacker, out var attackerState) && attackerState.CurrentHealth > 0, Is.True);
            Assert.That(server.TryGetUnit(survivor, out var survivorState) && survivorState.CurrentHealth > 0, Is.True);
            Assert.That(server.NextEntityValue, Is.GreaterThan(15000UL + cycles));
            Assert.That(server.TryGetUnit(lastTarget, out var lastDead) && lastDead.CurrentHealth == 0, Is.True);
            Assert.That(server.UnitCount, Is.LessThan(400));
            UnityEngine.Debug.Log(
                $"[2B2] {cycles} high-id spawns/deaths with move+attack: tick={server.CurrentTick}, " +
                $"units={server.UnitCount}, corpses={server.RetainedCorpseCount}, nextId={server.NextEntityValue}, " +
                $"terminal={server.Outcome.IsTerminal}");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Stability_1200CancelBuildCycles_MonotonicIds_OrderedSnapshots()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 100_000_000);
            var builder = server.SpawnUnitWithEntity(
                new EntityId(900), PlayerOne, Passive, new WorldPointMm(0, -10_000), 500,
                false, UnitKinds.Tank, 174);
            server.SpawnUnitWithEntity(
                new EntityId(901), PlayerTwo, Passive, new WorldPointMm(150_000, 0), 500);
            server.SetExecutionObserver(new NullObserver());
            var previousId = 0UL;
            uint sequence = 1;
            var snapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
            for (var cycle = 0; cycle < 1200; cycle++)
            {
                Assert.That(
                    server.TryOrderBuild(
                        new CommandHeader(PlayerOne, sequence++, server.CurrentTick + 1, GameCommandType.Build),
                        builder, new BlueprintId(113), 0, 0),
                    Is.EqualTo(MatchCommandRejection.None));
                server.ExecuteTicks(1);
                var frameId = server.Construction.GetAt(0).BuildingEntityId;
                Assert.That(frameId, Is.GreaterThan(previousId));
                previousId = frameId;
                Assert.That(
                    server.TryOrderCancel(
                        new CommandHeader(PlayerOne, sequence++, server.CurrentTick + 1, GameCommandType.Cancel),
                        new EntityId(frameId), -1),
                    Is.EqualTo(MatchCommandRejection.None));
                server.ExecuteTicks(1);
                if (cycle % 100 == 99)
                {
                    var copied = server.CopySnapshots(snapshots);
                    for (var index = 1; index < copied; index++)
                    {
                        Assert.That(snapshots[index].Entity.Value, Is.GreaterThan(snapshots[index - 1].Entity.Value),
                            "CopySnapshots stays strictly ascending after middle eviction");
                    }

                    Assert.That(server.UnitCount, Is.EqualTo(copied));
                    Assert.That(server.UnitCount, Is.LessThan(1024));
                }
            }

            Assert.That(server.TryGetUnit(builder, out _), Is.True);
            Assert.That(server.Construction.Count, Is.Zero);
            Assert.That(server.UnitCount, Is.LessThan(400));
            UnityEngine.Debug.Log(
                $"[2B2] 1200 cancel/build cycles: tick={server.CurrentTick}, units={server.UnitCount}, " +
                $"corpses={server.RetainedCorpseCount}, lastFrameId={previousId}");
        }

        private sealed class NullObserver : ICommandExecutionObserver
        {
            public void OnCommandExecuted(in CommandExecutionResult result)
            {
            }
        }
    }
}
