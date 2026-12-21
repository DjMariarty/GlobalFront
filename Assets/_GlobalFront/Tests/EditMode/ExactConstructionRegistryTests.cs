using System;
using System.Collections.Generic;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using NUnit.Framework;

namespace GlobalFront.Tests.EditMode
{
    /// <summary>
    /// Audit finding 07 (P1), subpackage 1C — the ConstructionRegistry's exact
    /// duration mode (TryStartExactConstruction). The site accumulates integer
    /// work coefficients against targetWork = T * 1000 and completes the tick the
    /// accumulated work reaches the target; the external BuildProgressMilli is
    /// min(1000, accumulatedWork * 1000 / targetWork) and never feeds the next
    /// step. Covers every catalog duration (including T = 1 and the neutral
    /// rows), the worker presence ladder, the modular power freeze, swap-and-pop
    /// field preservation, slot reuse, and the uint.MaxValue boundary without a
    /// multi-billion-tick run. The legacy explicit-rate contract is pinned too.
    /// </summary>
    [TestFixture]
    public sealed class ExactConstructionRegistryTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly BuildingFootprint Footprint = new BuildingFootprint(2000, 2000);
        private static readonly WorldPointMm Center = new WorldPointMm(0, 0);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private const ulong SiteA = 100;
        private const ulong SiteB = 200;

        private static ulong WorkerId(int index) => 1000ul + (ulong)index;

        private static ConstructionRegistry CreateRegistry(out BuildingPlacementRegistry placement, PowerLedger ledger = null)
        {
            placement = new BuildingPlacementRegistry();
            return new ConstructionRegistry(placement, powerLedger: ledger);
        }

        private static void StartExact(
            ConstructionRegistry registry, ulong siteId, uint buildTimeTicks, ConstructionMethod method,
            WorldPointMm center = default)
        {
            Assert.That(
                registry.TryStartExactConstruction(
                    siteId, PlayerOne, center, Footprint, method, buildTimeTicks, 500, out var rejection),
                Is.True, $"exact start T={buildTimeTicks} must succeed: {rejection}");
        }

        private static void SetWorkerCount(ConstructionRegistry registry, ulong siteId, int target)
        {
            int current = registry.AssignedBuilderCount(siteId);
            while (current < target)
            {
                Assert.That(
                    registry.AssignBuilder(WorkerId(current), BuilderKind.Worker, siteId),
                    Is.EqualTo(BuilderAssignmentRejection.None));
                current++;
            }
            while (current > target)
            {
                current--;
                Assert.That(registry.UnassignBuilder(WorkerId(current)), Is.True);
            }
        }

        private static ConstructionTickResult AdvancePresent(
            ConstructionRegistry registry, int workerCount, BuilderTickInput[] scratch,
            WorldPointMm center = default)
        {
            for (int i = 0; i < workerCount; i++)
            {
                scratch[i] = new BuilderTickInput(WorkerId(i), center, true);
            }
            return registry.AdvanceTick(scratch, workerCount);
        }

        /// <summary>Advances a one-dozer site until completion; returns the tick count.</summary>
        private static int RunToDozerCompletion(
            ConstructionRegistry registry, ulong siteId, uint expectedTicks, WorldPointMm center = default)
        {
            Assert.That(
                registry.AssignBuilder(WorkerId(0), BuilderKind.Dozer, siteId),
                Is.EqualTo(BuilderAssignmentRejection.None));
            var scratch = new BuilderTickInput[8];
            int ticks = 0;
            while (ticks <= (int)expectedTicks + 5)
            {
                var result = AdvancePresent(registry, 1, scratch, center);
                ticks++;
                if (result.CompletedCount > 0)
                {
                    Assert.That(registry.GetCompletedBuildingEntityId(0), Is.EqualTo(siteId));
                    return ticks;
                }
            }
            Assert.Fail($"site {siteId} did not complete within {expectedTicks + 5} ticks");
            return -1;
        }

        // ------------------------------------------------------------------
        // 1 — every catalog duration, both methods
        // ------------------------------------------------------------------

        [Test]
        public void ExactMode_All59FootprintRows_DozerWorker_CompleteAtExactlyT()
        {
            var ids = new ushort[Catalog.Count];
            int count = Catalog.CopyBlueprintIds(ids);
            int checkedRows = 0;

            for (int i = 0; i < count; i++)
            {
                Assert.That(Catalog.TryGet(new BlueprintId(ids[i]), out var row), Is.True);
                if (row.FootprintWidthCells <= 0 || row.FootprintHeightCells <= 0)
                {
                    continue;
                }
                checkedRows++;

                var registry = CreateRegistry(out _);
                StartExact(registry, SiteA, row.BuildTimeTicks, ConstructionMethod.DozerWorker);
                int actual = RunToDozerCompletion(registry, SiteA, row.BuildTimeTicks);
                Assert.That(actual, Is.EqualTo((int)row.BuildTimeTicks),
                    $"row {ids[i]} (T={row.BuildTimeTicks}): exact mode completes at T active ticks");
                Assert.That(registry.Count, Is.EqualTo(0), "the completed site left the registry");
            }

            Assert.That(checkedRows, Is.EqualTo(59), "all 59 positive-footprint rows were exercised");
        }

        [Test]
        public void ExactMode_All59FootprintRows_ModularPowered_CompleteAtExactlyT()
        {
            var ids = new ushort[Catalog.Count];
            int count = Catalog.CopyBlueprintIds(ids);
            var scratch = new BuilderTickInput[8];
            int checkedRows = 0;

            for (int i = 0; i < count; i++)
            {
                Assert.That(Catalog.TryGet(new BlueprintId(ids[i]), out var row), Is.True);
                if (row.FootprintWidthCells <= 0 || row.FootprintHeightCells <= 0)
                {
                    continue;
                }
                checkedRows++;

                // No ledger => always powered.
                var registry = CreateRegistry(out _);
                StartExact(registry, SiteA, row.BuildTimeTicks, ConstructionMethod.Modular);
                int ticks = 0;
                int completed = 0;
                while (ticks <= (int)row.BuildTimeTicks + 5 && completed == 0)
                {
                    completed = registry.AdvanceTick(scratch, 0).CompletedCount;
                    ticks++;
                }
                Assert.That(completed, Is.EqualTo(1), $"row {ids[i]}: modular completion");
                Assert.That(ticks, Is.EqualTo((int)row.BuildTimeTicks),
                    $"row {ids[i]} (T={row.BuildTimeTicks}): powered modular completes at T");
            }

            Assert.That(checkedRows, Is.EqualTo(59));
        }

        // ------------------------------------------------------------------
        // 2 — boundaries: T = 1, 1001, uint.MaxValue, and the zero refusal
        // ------------------------------------------------------------------

        [Test]
        public void ExactMode_T1_CompletesInOneTick()
        {
            var registry = CreateRegistry(out _);
            StartExact(registry, SiteA, 1, ConstructionMethod.DozerWorker);
            Assert.That(RunToDozerCompletion(registry, SiteA, 1), Is.EqualTo(1));
        }

        [Test]
        public void ExactMode_T1001_CompletesIn1001Ticks()
        {
            var registry = CreateRegistry(out _);
            StartExact(registry, SiteA, 1001, ConstructionMethod.DozerWorker);
            Assert.That(
                registry.AssignBuilder(WorkerId(0), BuilderKind.Dozer, SiteA),
                Is.EqualTo(BuilderAssignmentRejection.None));
            var scratch = new BuilderTickInput[8];
            for (int tick = 1; tick <= 1000; tick++)
            {
                Assert.That(AdvancePresent(registry, 1, scratch).CompletedCount, Is.EqualTo(0),
                    $"tick {tick}: no early completion");
            }
            Assert.That(AdvancePresent(registry, 1, scratch).CompletedCount, Is.EqualTo(1),
                "completion exactly at tick 1001");
        }

        [Test]
        public void ExactMode_UintMaxValue_InitializesWithoutOverflow()
        {
            var registry = CreateRegistry(out var placement);
            Assert.That(
                registry.TryStartExactConstruction(
                    SiteA, PlayerOne, Center, Footprint, ConstructionMethod.Modular,
                    uint.MaxValue, 500, out var rejection),
                Is.True, $"uint.MaxValue duration must initialize: {rejection}");

            var scratch = new BuilderTickInput[8];
            // A handful of ticks only — never a multi-billion-tick run. The
            // accumulated work (a few thousand) over targetWork (~4.29e12)
            // derives a 0‰ progress with no overflow and no throw.
            for (int tick = 0; tick < 10; tick++)
            {
                Assert.That(registry.AdvanceTick(scratch, 0).CompletedCount, Is.EqualTo(0));
                Assert.That(registry.TryGet(SiteA, out var site), Is.True);
                Assert.That(site.BuildProgressMilli, Is.EqualTo(0));
                Assert.That(site.IsPowered, Is.True);
            }

            // The site is cancellable (full refund) — no partial-state trap.
            Assert.That(registry.TryCancel(SiteA, out var refund), Is.True);
            Assert.That(refund, Is.EqualTo(500));
            Assert.That(placement.TryGet(SiteA, out _), Is.False);
        }

        [Test]
        public void ExactMode_ZeroDuration_Rejected_NoPartialState_NoThrow()
        {
            var registry = CreateRegistry(out var placement);
            Assert.That(
                registry.TryStartExactConstruction(
                    SiteA, PlayerOne, Center, Footprint, ConstructionMethod.Modular,
                    0, 500, out var rejection),
                Is.False, "a zero duration is refused, never divided by zero");
            Assert.That(rejection, Is.EqualTo(ConstructionStartRejection.InvalidWorkRate));
            Assert.That(registry.Count, Is.EqualTo(0));
            Assert.That(placement.TryGet(SiteA, out _), Is.False, "no orphaned placement");
        }

        // ------------------------------------------------------------------
        // 3 — the worker presence ladder (constant and changing composition)
        // ------------------------------------------------------------------

        [Test]
        public void ExactMode_ConstantWorkers_MatchCeilFormula()
        {
            // T = 300: 1 worker = 300, 2 = 188, 3 = 150 active ticks.
            // T = 250: 1 = 250, 2 = 157, 3 = 125.
            uint[] durations = { 300, 250 };
            int[] workerCounts = { 1, 2, 3 };
            for (int d = 0; d < durations.Length; d++)
            {
                for (int w = 0; w < workerCounts.Length; w++)
                {
                    int workers = workerCounts[w];
                    uint T = durations[d];
                    int multiplier = ConstructionRegistry.WorkMultiplierPermille(workers);
                    int expected = (int)(((long)T * 1000 + multiplier - 1) / multiplier);

                    var registry = CreateRegistry(out _);
                    StartExact(registry, SiteA, T, ConstructionMethod.DozerWorker);
                    SetWorkerCount(registry, SiteA, workers);
                    var scratch = new BuilderTickInput[8];
                    int ticks = 0;
                    int completed = 0;
                    while (completed == 0 && ticks <= expected + 5)
                    {
                        completed = AdvancePresent(registry, workers, scratch).CompletedCount;
                        ticks++;
                    }
                    Assert.That(ticks, Is.EqualTo(expected),
                        $"T={T}, workers={workers}: ceil(T*1000/{multiplier}) = {expected}");
                }
            }
        }

        [Test]
        public void ExactMode_WorkerSequence_1_2_3_0_1_MatchesIndependentSum()
        {
            const uint T = 300;
            long targetWork = (long)T * 1000;
            var registry = CreateRegistry(out _);
            StartExact(registry, SiteA, T, ConstructionMethod.DozerWorker);
            var scratch = new BuilderTickInput[8];

            // The opening composition sequence, then a steady single worker.
            int[] opening = { 1, 2, 3, 0, 1 };
            long independentAccumulated = 0;
            int tick = 0;
            int completed = 0;
            int previousProgress = 0;

            while (completed == 0 && tick < 1000)
            {
                int workers = tick < opening.Length ? opening[tick] : 1;
                SetWorkerCount(registry, SiteA, workers);
                independentAccumulated += ConstructionRegistry.WorkMultiplierPermille(workers);

                completed = AdvancePresent(registry, workers, scratch).CompletedCount;
                tick++;

                int expectedProgress = (int)Math.Min(1000L, independentAccumulated * 1000L / targetWork);
                if (completed == 0)
                {
                    Assert.That(registry.TryGet(SiteA, out var site), Is.True);
                    Assert.That(site.BuildProgressMilli, Is.EqualTo(expectedProgress),
                        $"tick {tick} (workers={workers}): progress matches the independent coefficient sum");
                    Assert.That(site.BuildProgressMilli, Is.GreaterThanOrEqualTo(previousProgress),
                        "progress never decreases");
                    if (workers == 0)
                    {
                        Assert.That(site.BuildProgressMilli, Is.EqualTo(previousProgress),
                            "zero workers freeze the site (the 0 entry of the ladder)");
                    }
                    previousProgress = site.BuildProgressMilli;
                }
            }

            Assert.That(completed, Is.EqualTo(1), "the site completes");
            Assert.That(independentAccumulated, Is.GreaterThanOrEqualTo(targetWork),
                "completion coincides with the accumulated work reaching the target");
            Assert.That(tick, Is.EqualTo(300),
                "5 opening ticks (5600 work) + 295 single-worker ticks = 300");
        }

        // ------------------------------------------------------------------
        // 4 — power: modular freeze/resume, dozer autonomy
        // ------------------------------------------------------------------

        [Test]
        public void ExactMode_Modular_PowerLoss_FreezesAndResumes()
        {
            var ledger = new PowerLedger();
            var registry = CreateRegistry(out _, ledger);
            // Force a real deficit for the owner.
            Assert.That(
                ledger.RegisterBuilding(PlayerOne, 9000, -5, isComplete: true),
                Is.EqualTo(PowerLedgerRejection.None));
            Assert.That(ledger.IsModularConstructionPowered(PlayerOne), Is.False);

            StartExact(registry, SiteA, 10, ConstructionMethod.Modular);
            var scratch = new BuilderTickInput[8];

            // Frozen: three blackout ticks add nothing.
            for (int i = 0; i < 3; i++)
            {
                Assert.That(registry.AdvanceTick(scratch, 0).CompletedCount, Is.EqualTo(0));
                Assert.That(registry.TryGet(SiteA, out var frozen), Is.True);
                Assert.That(frozen.BuildProgressMilli, Is.EqualTo(0));
                Assert.That(frozen.IsPowered, Is.False);
            }

            // Restore power; the modular frame resumes and needs exactly 10
            // powered ticks total (the frozen ticks contributed nothing).
            Assert.That(ledger.UnregisterBuilding(PlayerOne, 9000), Is.True);
            Assert.That(ledger.IsModularConstructionPowered(PlayerOne), Is.True);
            int completed = 0;
            int poweredTicks = 0;
            while (completed == 0 && poweredTicks < 20)
            {
                completed = registry.AdvanceTick(scratch, 0).CompletedCount;
                poweredTicks++;
            }
            Assert.That(poweredTicks, Is.EqualTo(10), "exactly T powered ticks after resume");
        }

        [Test]
        public void ExactMode_DozerWorker_ContinuesUnderLowPower_ZeroWorkersFrozen()
        {
            var ledger = new PowerLedger();
            var registry = CreateRegistry(out _, ledger);
            Assert.That(
                ledger.RegisterBuilding(PlayerOne, 9000, -5, isComplete: true),
                Is.EqualTo(PowerLedgerRejection.None));
            Assert.That(ledger.GetPowerState(PlayerOne).IsLowPower, Is.True);

            // Dozer construction is autonomous: it completes in T ticks despite
            // the owner's blackout.
            StartExact(registry, SiteA, 10, ConstructionMethod.DozerWorker);
            Assert.That(RunToDozerCompletion(registry, SiteA, 10), Is.EqualTo(10));

            // A second site (at a distinct cell) with no builder present stays
            // frozen at 0.
            StartExact(registry, SiteB, 10, ConstructionMethod.DozerWorker, new WorldPointMm(10_000, 0));
            var scratch = new BuilderTickInput[8];
            for (int i = 0; i < 20; i++)
            {
                Assert.That(registry.AdvanceTick(scratch, 0).CompletedCount, Is.EqualTo(0));
            }
            Assert.That(registry.TryGet(SiteB, out var frozen), Is.True);
            Assert.That(frozen.BuildProgressMilli, Is.EqualTo(0));
            Assert.That(frozen.PresentBuilders, Is.EqualTo(0));
            Assert.That(frozen.IsFrozen, Is.True);
        }

        // ------------------------------------------------------------------
        // 5 — swap-and-pop field preservation, slot reuse, cancel semantics
        // ------------------------------------------------------------------

        [Test]
        public void ExactMode_TwoSites_SwapAndPopPreservesAccumulatedWork()
        {
            var registry = CreateRegistry(out _);
            var centerB = new WorldPointMm(10_000, 0);
            StartExact(registry, SiteA, 7, ConstructionMethod.DozerWorker);
            StartExact(registry, SiteB, 11, ConstructionMethod.DozerWorker, centerB);
            Assert.That(registry.AssignBuilder(WorkerId(0), BuilderKind.Dozer, SiteA), Is.EqualTo(BuilderAssignmentRejection.None));
            Assert.That(registry.AssignBuilder(WorkerId(1), BuilderKind.Dozer, SiteB), Is.EqualTo(BuilderAssignmentRejection.None));
            var scratch = new BuilderTickInput[8];

            // Six ticks: A at 6000/7000, B at 6000/11000.
            for (int tick = 1; tick <= 6; tick++)
            {
                scratch[0] = new BuilderTickInput(WorkerId(0), Center, true);
                scratch[1] = new BuilderTickInput(WorkerId(1), centerB, true);
                Assert.That(registry.AdvanceTick(scratch, 2).CompletedCount, Is.EqualTo(0));
            }
            Assert.That(registry.TryGet(SiteB, out var bBefore), Is.True);
            Assert.That(bBefore.BuildProgressMilli, Is.EqualTo(6 * 1000 / 11), "B at 545‰ before the swap");

            // Cancel A: swap-and-pop moves B into A's slot. B's exact fields
            // (targetWork, accumulatedWork) must survive the move.
            Assert.That(registry.TryCancel(SiteA, out var refund), Is.True);
            Assert.That(refund, Is.EqualTo(500));
            Assert.That(registry.Count, Is.EqualTo(1));

            // B completes on its own schedule: 5 more ticks (global tick 11).
            int completed = 0;
            int extra = 0;
            while (completed == 0 && extra < 10)
            {
                scratch[0] = new BuilderTickInput(WorkerId(1), centerB, true);
                completed = registry.AdvanceTick(scratch, 1).CompletedCount;
                extra++;
            }
            Assert.That(extra, Is.EqualTo(5), "B finishes exactly at its own T=11");
            Assert.That(registry.GetCompletedBuildingEntityId(0), Is.EqualTo(SiteB));
            Assert.That(registry.Count, Is.EqualTo(0));
        }

        [Test]
        public void ExactMode_SlotReuse_StartsFromZero()
        {
            var registry = CreateRegistry(out _);
            StartExact(registry, SiteA, 3, ConstructionMethod.DozerWorker);
            Assert.That(RunToDozerCompletion(registry, SiteA, 3), Is.EqualTo(3));
            Assert.That(registry.Count, Is.EqualTo(0));

            // A fresh site (at a distinct cell) reuses the freed slot; it must
            // start from zero work.
            StartExact(registry, SiteB, 5, ConstructionMethod.DozerWorker, new WorldPointMm(10_000, 0));
            Assert.That(registry.TryGet(SiteB, out var fresh), Is.True);
            Assert.That(fresh.BuildProgressMilli, Is.EqualTo(0));
            Assert.That(RunToDozerCompletion(registry, SiteB, 5, new WorldPointMm(10_000, 0)), Is.EqualTo(5),
                "the reused slot accumulates from zero, not from the previous site's residue");
        }

        [Test]
        public void ExactMode_CancelBeforeCompletion_Refunds_AfterCompletion_Refuses()
        {
            var registry = CreateRegistry(out var placement);
            StartExact(registry, SiteA, 5, ConstructionMethod.DozerWorker);
            Assert.That(registry.AssignBuilder(WorkerId(0), BuilderKind.Dozer, SiteA), Is.EqualTo(BuilderAssignmentRejection.None));
            var scratch = new BuilderTickInput[8];
            for (int i = 0; i < 4; i++)
            {
                AdvancePresent(registry, 1, scratch);
            }
            Assert.That(registry.TryCancel(SiteA, out var refund), Is.True, "cancel one tick before completion");
            Assert.That(refund, Is.EqualTo(500));
            Assert.That(registry.Count, Is.EqualTo(0));
            Assert.That(placement.TryGet(SiteA, out _), Is.False);

            // A completed site cannot be cancelled.
            StartExact(registry, SiteB, 5, ConstructionMethod.DozerWorker);
            Assert.That(RunToDozerCompletion(registry, SiteB, 5), Is.EqualTo(5));
            Assert.That(registry.TryCancel(SiteB, out var noRefund), Is.False);
            Assert.That(noRefund, Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // 6 — the external progress formula and the legacy contract
        // ------------------------------------------------------------------

        [Test]
        public void ExactMode_ExternalProgress_FollowsIntegerFormula_NonDivisibleT()
        {
            var registry = CreateRegistry(out _);
            StartExact(registry, SiteA, 7, ConstructionMethod.DozerWorker);
            Assert.That(registry.AssignBuilder(WorkerId(0), BuilderKind.Dozer, SiteA), Is.EqualTo(BuilderAssignmentRejection.None));
            var scratch = new BuilderTickInput[8];
            for (int tick = 1; tick <= 6; tick++)
            {
                AdvancePresent(registry, 1, scratch);
                Assert.That(registry.TryGet(SiteA, out var site), Is.True);
                Assert.That(site.BuildProgressMilli, Is.EqualTo(tick * 1000 / 7),
                    $"tick {tick}: min(1000, accumulated*1000/7000)");
            }
            Assert.That(AdvancePresent(registry, 1, scratch).CompletedCount, Is.EqualTo(1));
        }

        [Test]
        public void LegacyMode_TryStartConstruction_RoundingUnchanged()
        {
            // 25 -> 40 ticks, 3 -> 334 ticks (half-up rounding), 1000 -> 1 tick.
            int[] rates = { 25, 3, 1000 };
            int[] expected = { 40, 334, 1 };
            for (int r = 0; r < rates.Length; r++)
            {
                var registry = CreateRegistry(out _);
                Assert.That(
                    registry.TryStartConstruction(
                        SiteA, PlayerOne, Center, Footprint, ConstructionMethod.DozerWorker,
                        rates[r], 100, out _),
                    Is.True);
                Assert.That(RunToDozerCompletion(registry, SiteA, (uint)expected[r]), Is.EqualTo(expected[r]),
                    $"legacy rate {rates[r]} keeps its {expected[r]}-tick semantics");
            }
        }
    }
}