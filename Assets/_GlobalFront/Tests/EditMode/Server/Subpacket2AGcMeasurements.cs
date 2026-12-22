using System;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Subpackage 2A GC measurements (audit finding 04). The death-cleanup
    /// sweep must add no tick-path allocations: the real death tick that
    /// releases registrations, the subsequent ticks over already-processed
    /// corpses, and a large dead roster all stay allocation-free after warmup.
    /// Setup and assertions live OUTSIDE the measured window; spawn and
    /// completion residuals are never inside it (the measured frame dies
    /// unfinished, the measured factory was completed before warmup ended).
    /// The same scenarios run on the base and on the fixed source; the logged
    /// numbers feed the subpackage report. The GC assertions hold on both —
    /// the death-tick STATE proof lives in DeathCleanupRemediationTests.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket2AGcMeasurements
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private static MatchServer CreateServer()
        {
            var server = new MatchServer();
            server.SpawnUnit(PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.SpawnUnit(PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 100_000);
            server.Economy.SetCredits(PlayerTwo, 100_000);
            return server;
        }

        /// <summary>
        /// A one-shot shooter placed ~19 000 mm from the target: ExecuteAttack
        /// enables auto-acquire, and at that distance the manual shot (range
        /// 20 000) lands while nothing living sits inside the 18 000 mm
        /// auto-acquire radius afterwards.
        /// </summary>
        private static EntityId SpawnAttacker(MatchServer server, WorldPointMm position) =>
            server.SpawnUnit(
                PlayerTwo, new CombatStats(1_000_000, 100_000, 20_000, 1), position, 500,
                autoAcquire: false);

        private static void BookAttack(MatchServer server, EntityId attacker, EntityId target, uint seq)
        {
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerTwo, seq, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, target),
                Is.EqualTo(MatchCommandRejection.None));
        }

        /// <summary>
        /// Runs the measured window under a thread-scoped GC.Alloc recorder
        /// and logs blocks + occupied-memory delta (the 1B/1C convention).
        /// </summary>
        private static long MeasureWindow(string label, Action window)
        {
            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();

            var occupiedBefore = GC.GetTotalMemory(true);
            recorder.enabled = true;
            window();
            recorder.enabled = false;
            var occupiedAfter = GC.GetTotalMemory(true);

            var blocks = recorder.sampleBlockCount;
            UnityEngine.Debug.Log(
                $"[2A GC] {label}: allocations={blocks} GC.Alloc blocks, " +
                $"occupied-memory delta={occupiedAfter - occupiedBefore} bytes (live heap).");
            return blocks;
        }

        /// <summary>
        /// A slow legacy frame (1 permille, factory-bound) with its dozer in
        /// radius; it cannot complete inside any measured window.
        /// </summary>
        private static EntityId StartSlowFrame(MatchServer server, ulong idValue, WorldPointMm center)
        {
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, idValue, center, new BuildingFootprint(2_000, 2_000),
                    ConstructionMethod.DozerWorker, 1, 500, 0,
                    true, null, UnitKinds.BaseStructure, 113, out var rejection),
                Is.True, $"frame start must succeed: {rejection}");
            return new EntityId(idValue);
        }

        // ------------------------------------------------------------------
        // 1 — the real death tick with registration cleanup
        // ------------------------------------------------------------------

        [Test]
        public void FrameDeathTick_WithCleanup_AfterWarmup_IsAllocationFree()
        {
            var server = CreateServer();
            var dozer = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(250, 250), 500,
                false, UnitKinds.Tank, 174);
            var attacker = SpawnAttacker(server, new WorldPointMm(0, -19_000));

            // Warmup: a full build → assign → kill → cleanup cycle outside the
            // window warms the command pools, the combat cache and every
            // registry path the death tick touches.
            var warmFrame = StartSlowFrame(server, 900, new WorldPointMm(0, 0));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, 900),
                Is.EqualTo(BuilderAssignmentRejection.None));
            BookAttack(server, attacker, warmFrame, 1);
            server.ExecuteTicks(3);
            Assert.That(server.TryGetUnit(warmFrame, out var warmDead) && warmDead.CurrentHealth == 0, Is.True);

            // The measured tick kills a fresh unfinished frame: construction
            // cancel, builder stop/release, power, placement and the pending
            // factory exit all release inside the window.
            var frame = StartSlowFrame(server, 910, new WorldPointMm(5_000, 0));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, 910),
                Is.EqualTo(BuilderAssignmentRejection.None));
            BookAttack(server, attacker, frame, 2);
            int sitesBefore = server.Construction.Count;

            long blocks = MeasureWindow(
                "frame death tick with registration cleanup (1 tick)",
                () => server.TickOnce());

            Assert.That(server.TryGetUnit(frame, out var dead) && dead.CurrentHealth == 0, Is.True,
                "the measured tick resolved the lethal combat");
            UnityEngine.Debug.Log(
                $"[2A GC] frame death tick: Construction.Count {sitesBefore} -> {server.Construction.Count}, " +
                $"builder activity={(server.Construction.TryGetBuilderActivity(dozer.Value, out _))}, " +
                $"placement.Count={server.Placement.Count} (cleanup proof: 0 sites after the fix).");
            Assert.That(blocks, Is.EqualTo(0),
                "the death-tick cleanup adds no allocations");
        }

        // ------------------------------------------------------------------
        // 2 — completed factory death: queue burn inside the window
        // ------------------------------------------------------------------

        [Test]
        public void CompletedFactoryDeathTick_WithQueueBurn_AfterWarmup_IsAllocationFree()
        {
            var server = CreateServer();
            // 19 646 mm from BOTH factories: inside the 20 000 mm weapon range,
            // outside the 18 000 mm auto-acquire radius.
            var attacker = SpawnAttacker(server, new WorldPointMm(5_000, -19_000));

            // Warmup: one full factory build → queue → kill cycle.
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(0, 0), new BuildingFootprint(3_000, 3_000),
                    ConstructionMethod.Modular, 1000, 2_000, -2,
                    true, null, UnitKinds.BaseStructure, 114, out _),
                Is.True);
            server.ExecuteTicks(1);
            Assert.That(server.TryEnqueueProduce(PlayerOne, 900, 100, 150, 225, out _), Is.True);
            BookAttack(server, attacker, new EntityId(900), 1);
            server.ExecuteTicks(3);

            // The measured factory: completed and queue-loaded BEFORE the
            // window; the window contains only the lethal tick.
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 910, new WorldPointMm(10_000, 0), new BuildingFootprint(3_000, 3_000),
                    ConstructionMethod.Modular, 1000, 2_000, -2,
                    true, null, UnitKinds.BaseStructure, 114, out _),
                Is.True);
            server.ExecuteTicks(1);
            Assert.That(server.Production.TryGetBuildingState(910, out _), Is.True);
            Assert.That(server.TryEnqueueProduce(PlayerOne, 910, 100, 150, 225, out _), Is.True);
            BookAttack(server, attacker, new EntityId(910), 2);
            int productionBefore = server.Production.Count;
            int creditsBefore = server.Economy.GetCredits(PlayerOne);

            long blocks = MeasureWindow(
                "completed factory death tick with queue burn (1 tick)",
                () => server.TickOnce());

            Assert.That(server.TryGetUnit(new EntityId(910), out var dead) && dead.CurrentHealth == 0, Is.True);
            UnityEngine.Debug.Log(
                $"[2A GC] factory death tick: Production.Count {productionBefore} -> {server.Production.Count}, " +
                $"credits delta={server.Economy.GetCredits(PlayerOne) - creditsBefore} (burn, no refund), " +
                $"Consumed={server.PowerLedger.GetPowerState(PlayerOne).Consumed}.");
            Assert.That(blocks, Is.EqualTo(0),
                "the factory death-tick cleanup adds no allocations");
        }

        // ------------------------------------------------------------------
        // 3 — subsequent ticks over already-processed corpses
        // ------------------------------------------------------------------

        [Test]
        public void SubsequentTicks_WithProcessedCorpses_IsAllocationFree()
        {
            var server = CreateServer();
            var dozer = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(250, 250), 500,
                false, UnitKinds.Tank, 174);
            var attacker = SpawnAttacker(server, new WorldPointMm(0, -19_000));

            var frame = StartSlowFrame(server, 900, new WorldPointMm(0, 0));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, 900),
                Is.EqualTo(BuilderAssignmentRejection.None));
            BookAttack(server, attacker, frame, 1);
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(frame, out var dead) && dead.CurrentHealth == 0, Is.True);

            // Warmup past the death tick so the corpse is fully processed
            // (flag set on the fix; collapse done on the base).
            server.ExecuteTicks(10);
            int corpses = 0;
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            int copied = server.CopySnapshots(snapshots);
            for (int i = 0; i < copied; i++)
            {
                if (snapshots[i].CurrentHealth == 0)
                {
                    corpses++;
                }
            }
            Assert.That(corpses, Is.GreaterThanOrEqualTo(1), "the roster carries the processed corpse");

            long blocks = MeasureWindow(
                "subsequent ticks over processed corpses (200 ticks)",
                () => server.ExecuteTicks(200));

            Assert.That(blocks, Is.EqualTo(0),
                "the sweep skips processed corpses without allocating");
        }

        // ------------------------------------------------------------------
        // 4 — large dead roster: the list walk under load
        // ------------------------------------------------------------------

        [Test]
        public void LargeDeadRoster_Sweep_IsAllocationFree()
        {
            // Subpackage 2B-2 migration: corpses now expire after
            // MatchServer.CorpseRetentionTicks, so the old one-kill-per-tick
            // 950-tick setup no longer leaves ~900 corpses. The real load is
            // preserved as a mass death: 200 shooters kill 800 passive targets
            // across ticks 1..4 (800 corpses in the roster within the retention
            // window), and the measured 200 ticks still walk the full 1001-unit
            // roster with expiry active outside the window.
            var server = new MatchServer();
            const int attackerCount = 200;
            const int targetCount = 800;

            var attackers = new EntityId[attackerCount];
            for (int i = 0; i < attackerCount; i++)
            {
                attackers[i] = server.SpawnUnit(
                    PlayerOne, new CombatStats(1_000_000, 100_000, 200_000, 1),
                    new WorldPointMm(i * 10, 0), 500, autoAcquire: false, UnitKinds.Tank);
            }

            // Far P2 survivor keeps the match non-terminal after all targets die.
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(150_000, 0), 500);

            var targets = new EntityId[targetCount];
            for (int i = 0; i < targetCount; i++)
            {
                int col = i % 40;
                int row = i / 40;
                targets[i] = server.SpawnUnit(
                    PlayerTwo, new CombatStats(1, 1, 0, 1),
                    new WorldPointMm(col * 500 - 9_750, row * 500 - 4_750), 500,
                    autoAcquire: false, UnitKinds.Tank);
            }

            uint sequence = 1;
            for (int round = 0; round < 4; round++)
            {
                ulong tick = server.CurrentTick + 1 + (ulong)round;
                for (int i = 0; i < attackerCount; i++)
                {
                    int targetIndex = (round * attackerCount) + i;
                    Assert.That(
                        server.TryEnqueueAttack(
                            new CommandHeader(PlayerOne, sequence++, tick, GameCommandType.Attack),
                            new[] { attackers[i] }, targets[targetIndex]),
                        Is.EqualTo(MatchCommandRejection.None));
                }
            }

            server.ExecuteTicks(20);
            int corpses = 0;
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            int copied = server.CopySnapshots(snapshots);
            for (int i = 0; i < copied; i++)
            {
                if (snapshots[i].CurrentHealth == 0)
                {
                    corpses++;
                }
            }
            int living = server.LivingUnitCount;
            UnityEngine.Debug.Log(
                $"[2A GC] large dead roster: {corpses} corpses, {living} living, {copied} units, " +
                $"tick={server.CurrentTick}, retention={MatchServer.CorpseRetentionTicks}.");
            Assert.That(corpses, Is.GreaterThanOrEqualTo(800),
                "the window must walk a large dead roster");
            Assert.That(living, Is.EqualTo(attackerCount + 1));
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(corpses));

            var start = DateTime.UtcNow;
            long blocks = MeasureWindow(
                "large dead roster sweep (200 ticks, 800 corpses)",
                () => server.ExecuteTicks(200));
            double elapsedMs = (DateTime.UtcNow - start).TotalMilliseconds;
            UnityEngine.Debug.Log(
                $"[2A GC] large dead roster: 200 ticks over {corpses} corpses took {elapsedMs:F1} ms, " +
                $"tick={server.CurrentTick}, retained={server.RetainedCorpseCount}, living={server.LivingUnitCount}.");
            Assert.That(server.RetainedCorpseCount, Is.EqualTo(800),
                "the 200-tick window stays inside CorpseRetentionTicks");
            Assert.That(server.LivingUnitCount, Is.EqualTo(attackerCount + 1));

            Assert.That(blocks, Is.EqualTo(0),
                "walking a large processed-corpse roster allocates nothing");
        }
    }
}