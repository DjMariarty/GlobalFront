using System;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Subpackage 1C GC measurements (audit findings 06/07). Every test runs
    /// the SAME scenario on the base and on the fixed source; the logged
    /// numbers feed the subpackage report. Three quantities are kept apart
    /// (the 1B Codex follow-up convention): GC.Alloc BLOCKS on the measured
    /// thread (Recorder), allocated bytes, and OCCUPIED memory (live-heap
    /// growth via GC.GetTotalMemory). The steady-state tick paths (target
    /// selection + power check, active construction) must stay allocation-
    /// free; the spawn and completion residuals are measured, not required
    /// to be zero (entity-storage pooling is out of 1C scope).
    /// </summary>
    [TestFixture]
    public sealed class Subpacket1CGcMeasurements
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private static BlueprintDefinition Def(ushort blueprintId)
        {
            Assert.That(Catalog.TryGet(new BlueprintId(blueprintId), out var definition), Is.True);
            return definition;
        }

        private static MatchServer CreateUsaServer()
        {
            var factions = new byte[11];
            factions[1] = FactionId.USA;
            var server = new MatchServer(null, null, factions);
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            return server;
        }

        private static EntityId SpawnUsaDozer(MatchServer server, ulong idValue, WorldPointMm position)
        {
            var entity = new EntityId(idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity, PlayerOne, new CombatStats(100, 1, 0, 1), position, 500,
                    false, UnitKinds.Tank, 174),
                Is.EqualTo(entity));
            return entity;
        }

        private static EntityId SpawnCompletedPatriot(MatchServer server, ulong entityId)
        {
            var row = Def(116);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, entityId, new WorldPointMm(0, 0),
                    new BuildingFootprint(2000, 2000), ConstructionMethod.DozerWorker,
                    1000, row.Cost, -1, false, null, UnitKinds.BaseStructure, 116, out _),
                Is.True);
            var dozer = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(0, 0), 500,
                false, UnitKinds.Tank, 174);
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, entityId),
                Is.EqualTo(BuilderAssignmentRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGet(entityId, out _), Is.False);
            return new EntityId(entityId);
        }

        /// <summary>
        /// Runs the measured window under a thread-scoped GC.Alloc recorder
        /// and logs blocks + occupied-memory delta. Returns the block count.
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
                $"[1C GC] {label}: allocations={blocks} GC.Alloc blocks, " +
                $"occupied-memory delta={occupiedAfter - occupiedBefore} bytes (live heap).");
            return blocks;
        }

        // ------------------------------------------------------------------
        // 1 — target selection + power check on the steady-state tick
        // ------------------------------------------------------------------

        [Test]
        public void DefenseTargetSelection_AndPowerCheck_Tick_AfterWarmup_IsAllocationFree()
        {
            var server = new MatchServer();
            Assert.That(
                server.PowerLedger.RegisterBuilding(PlayerOne, 5000, 5, isComplete: true),
                Is.EqualTo(PowerLedgerRejection.None));
            server.SpawnUnit(
                PlayerTwo, new CombatStats(1_000_000, 1, 0, 1),
                new WorldPointMm(4_000, 0), 500, false);
            // A couple of mobile units so the acquisition walk has real work.
            server.SpawnUnit(
                PlayerOne, new CombatStats(1_000_000, 25, 12_000, 10),
                new WorldPointMm(-6_000, 0), 500, true);
            server.SpawnUnit(
                PlayerTwo, new CombatStats(1_000_000, 25, 12_000, 10),
                new WorldPointMm(-8_000, 0), 500, true);
            SpawnCompletedPatriot(server, 900);

            // Warmup: acquisition, shots, cooldown cycling all hot.
            server.ExecuteTicks(200);

            long blocks = MeasureWindow(
                "defense target-selection + power-check steady tick (200 ticks)",
                () => server.ExecuteTicks(200));

            Assert.That(blocks, Is.EqualTo(0),
                "the defense readiness / power gate adds no tick-path allocations");
        }

        // ------------------------------------------------------------------
        // 2 — active construction without completion
        // ------------------------------------------------------------------

        [Test]
        public void ActiveConstruction_WithoutCompletion_Tick_AfterWarmup_IsAllocationFree()
        {
            var server = CreateUsaServer();
            var dozer = SpawnUsaDozer(server, 900, new WorldPointMm(250, -5_000));
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, 1, 1, GameCommandType.Build),
                    dozer, new BlueprintId(116), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-500_000, -500_000), 500);

            // Warmup well inside the 300-tick budget: nothing completes yet.
            server.ExecuteTicks(100);
            Assert.That(server.Construction.Count, Is.EqualTo(1));

            long blocks = MeasureWindow(
                "active exact construction without completion (100 ticks)",
                () => server.ExecuteTicks(100));

            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "the measured window stayed inside the build budget");
            Assert.That(blocks, Is.EqualTo(0),
                "the exact-duration construction tick adds no allocations");
        }

        // ------------------------------------------------------------------
        // 3 — the completion tick (CombatantState replacement residual)
        // ------------------------------------------------------------------

        [Test]
        public void CompletionTick_ReportsResidual()
        {
            var server = new MatchServer();
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-500_000, -500_000), 500);

            // Warmup: one full build+completion cycle outside the measurement.
            SpawnCompletedPatriot(server, 900);

            // A fresh frame whose completion lands on the measured tick.
            var row = Def(116);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 910, new WorldPointMm(20_000, 0),
                    new BuildingFootprint(2000, 2000), ConstructionMethod.DozerWorker,
                    1000, row.Cost, -1, false, null, UnitKinds.BaseStructure, 116, out _),
                Is.True);
            var dozer = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(20_000, 0), 500,
                false, UnitKinds.Tank, 174);
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, 910),
                Is.EqualTo(BuilderAssignmentRejection.None));

            long blocks = MeasureWindow(
                "completion tick (CombatantState replacement residual)",
                () => server.TickOnce());

            Assert.That(server.Construction.TryGet(910, out _), Is.False,
                "the measured tick completed the frame");
            Assert.That(server.TryGetUnit(new EntityId(910), out var done), Is.True);
            Assert.That(done.CurrentHealth, Is.EqualTo(row.Stats.MaximumHealth));
            UnityEngine.Debug.Log($"[1C GC] completion-tick residual blocks={blocks} (measurement, not a zero requirement).");
        }

        // ------------------------------------------------------------------
        // 4 — the frame-spawn tick (UnitRecord + CombatantState residual)
        // ------------------------------------------------------------------

        [Test]
        public void FrameSpawn_ExecutionTick_ReportsResidual()
        {
            var server = CreateUsaServer();
            var dozer = SpawnUsaDozer(server, 900, new WorldPointMm(250, -5_000));
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-500_000, -500_000), 500);

            // Warmup the accept/execute pools with a build+cancel cycle.
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, 1, 1, GameCommandType.Build),
                    dozer, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = FindFrame(server, 113);
            Assert.That(
                server.TryOrderCancel(
                    new CommandHeader(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel),
                    frame, -1),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            // The measured tick executes a fresh Build: it spawns the frame.
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, 3, server.CurrentTick + 1, GameCommandType.Build),
                    dozer, new BlueprintId(116), 10, 0),
                Is.EqualTo(MatchCommandRejection.None));

            long blocks = MeasureWindow(
                "frame-spawn execution tick (UnitRecord + CombatantState residual)",
                () => server.TickOnce());

            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "the measured tick spawned the frame");
            UnityEngine.Debug.Log($"[1C GC] frame-spawn residual blocks={blocks} (measurement, not a zero requirement; entity pooling out of 1C scope).");
        }

        // ------------------------------------------------------------------
        // 5 — REAL continuous target search after warmup (Codex follow-up)
        // ------------------------------------------------------------------

        /// <summary>
        /// The static-target steady-tick test above holds one live target for the
        /// whole window, so the acquisition gate is skipped and ZERO searches run
        /// (Codex instrumentation). This test forces a real acquisition every
        /// measured tick: a cooldown-1 searcher one-shots a 1-HP target each tick,
        /// the kill is cleared next tick and the searcher re-acquires (runs the
        /// full candidate scan) again. All targets are spawned BEFORE warmup so
        /// the measured window spawns nothing; the kill count proves the searches
        /// actually ran continuously.
        /// </summary>
        [Test]
        public void ContinuousTargetSearch_AfterWarmup_IsAllocationFree()
        {
            var server = new MatchServer();
            var searcher = server.SpawnUnit(
                PlayerOne, new CombatStats(1_000_000, 1000, 12_000, 1),
                new WorldPointMm(0, 0), 500, autoAcquire: true, UnitKinds.Tank);

            // 300 passive 1-HP targets clustered within the 12 000 mm weapon
            // range, all spawned before warmup (no spawn in the measured window).
            const int targetCount = 300;
            for (int i = 0; i < targetCount; i++)
            {
                int col = i % 20;
                int row = i / 20;
                server.SpawnUnit(
                    PlayerTwo, new CombatStats(1, 1, 0, 1),
                    new WorldPointMm(400 + col * 400, 400 + row * 400), 500,
                    autoAcquire: false, UnitKinds.Tank);
            }

            // Warmup: the searcher already kills + re-acquires every tick, and
            // the combatant input cache reaches its steady capacity.
            server.ExecuteTicks(50);
            int aliveBefore = CountAlive(server, PlayerTwo);
            Assert.That(aliveBefore, Is.GreaterThan(200), "warmup left plenty of targets");

            long blocks = MeasureWindow(
                "continuous target search (kill + re-acquire every tick, 200 ticks)",
                () => server.ExecuteTicks(200));

            int aliveAfter = CountAlive(server, PlayerTwo);
            int kills = aliveBefore - aliveAfter;
            UnityEngine.Debug.Log(
                $"[1C GC] continuous search: kills during window={kills} " +
                $"(one real re-acquisition/search per kill), blocks={blocks}.");
            Assert.That(kills, Is.GreaterThanOrEqualTo(150),
                "the window must run real continuous searches (a kill + re-acquisition per tick)");
            Assert.That(server.TryGetUnit(searcher, out var s) && s.CurrentHealth > 0, Is.True,
                "the searcher survives the window");
            Assert.That(blocks, Is.EqualTo(0),
                "real continuous target search after warmup is allocation-free");
        }

        private static int CountAlive(MatchServer server, PlayerId owner)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            server.CopySnapshots(snapshots);
            int alive = 0;
            for (int i = 0; i < snapshots.Length; i++)
            {
                if (snapshots[i].Owner == owner && snapshots[i].CurrentHealth > 0)
                {
                    alive++;
                }
            }
            return alive;
        }

        private static EntityId FindFrame(MatchServer server, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            server.CopySnapshots(snapshots);
            for (int i = 0; i < snapshots.Length; i++)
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