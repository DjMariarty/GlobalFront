using System;
using System.Collections.Generic;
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
    /// Audit finding 07 (P1), subpackage 1C: the ordinary gameplay Build path
    /// (TryOrderBuild → schedule → ExecuteBuild) must complete a frame in
    /// EXACTLY the catalog's BuildTimeTicks active work steps — the legacy
    /// 1000/T integer work rate lost the division remainder and stretched 35
    /// of the 55 player-buildable rows (e.g. the 300-tick Power Station 111
    /// and Patriot 116 took 334 ticks).
    ///
    /// The explicit-rate public contracts (TryStartBuilding /
    /// TryStartConstruction with baseWorkPerTick) keep their legacy semantics
    /// for ANY blueprint id — mode selection never keys off the blueprint id.
    ///
    /// Every scenario runs through the existing public server API — the suite
    /// compiles and reproduces the defect on the unmodified base.
    /// </summary>
    [TestFixture]
    public sealed class ExactBuildTimeRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private static BlueprintDefinition Def(ushort blueprintId)
        {
            Assert.That(
                Catalog.TryGet(new BlueprintId(blueprintId), out var definition), Is.True,
                $"scenario setup: blueprint {blueprintId} must resolve");
            return definition;
        }

        private static ushort BuilderForFaction(byte faction)
        {
            switch (faction)
            {
                case FactionId.USA: return 174;
                case FactionId.China: return 224;
                case FactionId.GLA: return 373;
                case FactionId.Russia: return 424;
                case FactionId.NATO: return 524;
                default:
                    Assert.Fail($"no builder row for faction {faction}");
                    return 0;
            }
        }

        /// <summary>
        /// Isolated server for one catalog row: the row's own faction map, its
        /// physical builder inside the work radius of cell (0,0), a generous
        /// wallet and a passive far-away opponent so the match never ends.
        /// </summary>
        private static MatchServer CreateRowServer(BlueprintDefinition row, out EntityId builder)
        {
            var factions = new byte[11];
            factions[1] = row.Faction;
            var server = new MatchServer(null, null, factions);
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-500_000, -500_000), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);

            ushort builderBlueprint = BuilderForFaction(row.Faction);
            var builderDef = Def(builderBlueprint);
            builder = new EntityId(900);
            Assert.That(
                server.SpawnUnitWithEntity(
                    builder, PlayerOne, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(250, -5_000), 500, false,
                    builderDef.LegacyKind, builderBlueprint),
                Is.EqualTo(builder));
            return server;
        }

        private static CommandHeader BuildHeader(uint sequence, ulong requestedTick) =>
            new CommandHeader(PlayerOne, sequence, requestedTick, GameCommandType.Build);

        private static ServerUnitSnapshot FindUnitByBlueprint(MatchServer server, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            Assert.That(server.CopySnapshots(snapshots), Is.EqualTo(server.UnitCount));
            for (int i = 0; i < snapshots.Length; i++)
            {
                if (snapshots[i].BlueprintId == blueprintId)
                {
                    return snapshots[i];
                }
            }
            Assert.Fail($"no unit carries blueprint {blueprintId}");
            return default;
        }

        private static ulong ReadEntityCounter(MatchServer server)
        {
            var field = typeof(MatchServer).GetField(
                "_nextEntityValue",
                System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance);
            Assert.That(field, Is.Not.Null);
            return (ulong)field.GetValue(server);
        }

        // ------------------------------------------------------------------
        // 1 — catalog recalculation and the neutral-row gate
        // ------------------------------------------------------------------

        [Test]
        public void Catalog_RowCounts_AndNeutralRows_RefusedWithoutSideEffects()
        {
            var ids = new ushort[Catalog.Count];
            int count = Catalog.CopyBlueprintIds(ids);
            Assert.That(count, Is.EqualTo(140), "the base catalog carries 140 rows");

            int footprintRows = 0;
            int playerRows = 0;
            for (int i = 0; i < count; i++)
            {
                var definition = Def(ids[i]);
                if (definition.FootprintWidthCells > 0 && definition.FootprintHeightCells > 0)
                {
                    footprintRows++;
                    if (definition.Faction != FactionId.None)
                    {
                        playerRows++;
                    }
                }
            }
            Assert.That(footprintRows, Is.EqualTo(59), "59 rows carry a positive footprint on both sides");
            Assert.That(playerRows, Is.EqualTo(55), "55 of them are player-buildable (non-neutral)");

            // The four neutral world rows are scenery: the user Build gate
            // refuses them with no side effects whatsoever.
            ushort[] neutralRows = { 1, 2, 10, 11 };
            for (int n = 0; n < neutralRows.Length; n++)
            {
                var factions = new byte[11];
                factions[1] = FactionId.USA;
                var server = new MatchServer(null, null, factions);
                server.SpawnUnit(
                    PlayerTwo, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(-500_000, -500_000), 500);
                server.Economy.SetCredits(PlayerOne, 1_000_000);
                var builder = new EntityId(900);
                Assert.That(
                    server.SpawnUnitWithEntity(
                        builder, PlayerOne, new CombatStats(100, 1, 0, 1),
                        new WorldPointMm(250, -5_000), 500, false, UnitKinds.Tank, 174),
                    Is.EqualTo(builder));

                var creditsBefore = server.Economy.GetCredits(PlayerOne);
                var unitsBefore = server.UnitCount;
                var counterBefore = ReadEntityCounter(server);

                Assert.That(
                    server.TryOrderBuild(BuildHeader(1, 1), builder, new BlueprintId(neutralRows[n]), 0, 0),
                    Is.EqualTo(MatchCommandRejection.InvalidPayload),
                    $"neutral row {neutralRows[n]} cannot be built through the user Build gate");

                server.ExecuteTicks(1);
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
                Assert.That(server.UnitCount, Is.EqualTo(unitsBefore));
                Assert.That(server.Construction.Count, Is.EqualTo(0));
                Assert.That(ReadEntityCounter(server), Is.EqualTo(counterBefore));
            }
        }

        // ------------------------------------------------------------------
        // 2 — every player row completes at its exact catalog tick
        // ------------------------------------------------------------------

        [Test]
        public void AllPlayerRows_CompleteAtExactCatalogTick_PerId()
        {
            var ids = new ushort[Catalog.Count];
            int count = Catalog.CopyBlueprintIds(ids);

            var mismatches = new List<string>();
            var durations = new HashSet<uint>();
            int checkedRows = 0;

            for (int i = 0; i < count; i++)
            {
                var row = Def(ids[i]);
                if (row.Faction == FactionId.None ||
                    row.FootprintWidthCells <= 0 || row.FootprintHeightCells <= 0)
                {
                    continue;
                }

                checkedRows++;
                durations.Add(row.BuildTimeTicks);
                int expected = (int)row.BuildTimeTicks;

                var server = CreateRowServer(row, out var builder);
                Assert.That(
                    server.TryOrderBuild(BuildHeader(1, 1), builder, new BlueprintId(ids[i]), 0, 0),
                    Is.EqualTo(MatchCommandRejection.None),
                    $"row {ids[i]}: the build order must be accepted");

                // The builder stands in the radius at the execution tick, so
                // tick 1 is the first active work step: completion at S+T-1 = T.
                int actual = -1;
                for (int tick = 1; tick <= expected + 2000; tick++)
                {
                    server.TickOnce();
                    if (server.Construction.Count == 0)
                    {
                        actual = tick;
                        break;
                    }
                }

                if (actual != expected)
                {
                    mismatches.Add($"id={ids[i]} expected={expected} actual={actual}");
                    continue;
                }

                // Completed state: catalog health, placement kept, power connected.
                var frame = FindUnitByBlueprint(server, ids[i]);
                Assert.That(frame.CurrentHealth, Is.EqualTo(row.Stats.MaximumHealth),
                    $"row {ids[i]}: the completed building owns its catalog health");
                Assert.That(server.Placement.TryGet(frame.Entity.Value, out _), Is.True,
                    $"row {ids[i]}: the completed building keeps its footprint");
                var power = server.PowerLedger.GetPowerState(PlayerOne);
                if (row.PowerProduction > 0)
                {
                    Assert.That(power.Produced, Is.EqualTo(row.PowerProduction),
                        $"row {ids[i]}: completion connects the generation delta");
                }
                if (row.PowerConsumption > 0)
                {
                    Assert.That(power.Consumed, Is.EqualTo(row.PowerConsumption),
                        $"row {ids[i]}: completion connects the consumption delta");
                }

                // No second completion: the registry stays empty, the roster
                // and the building are unchanged on the following tick.
                var unitsAfter = server.UnitCount;
                server.TickOnce();
                Assert.That(server.Construction.Count, Is.EqualTo(0),
                    $"row {ids[i]}: no repeated completion");
                Assert.That(server.UnitCount, Is.EqualTo(unitsAfter));
                Assert.That(server.TryGetUnit(frame.Entity, out var stable), Is.True);
                Assert.That(stable.CurrentHealth, Is.EqualTo(row.Stats.MaximumHealth));
            }

            Assert.That(checkedRows, Is.EqualTo(55), "all 55 non-neutral footprint rows were exercised");
            foreach (uint required in new uint[] { 120, 200, 220, 250, 300, 350, 400, 450, 500, 600, 900 })
            {
                Assert.That(durations.Contains(required), Is.True,
                    $"the catalog must exercise the T={required} duration class");
            }

            Assert.That(mismatches, Is.Empty,
                "every row must complete at its exact catalog tick (S + T - 1). Mismatches: " +
                string.Join("; ", mismatches));
        }

        // ------------------------------------------------------------------
        // 3 — delayed execution and the approaching builder
        // ------------------------------------------------------------------

        [Test]
        public void DelayedRequestedTick_BuilderInRadius_CompletesAtExecutionPlusT()
        {
            var row = Def(116);
            var server = CreateRowServer(row, out var builder);

            Assert.That(
                server.TryOrderBuild(BuildHeader(1, 6), builder, new BlueprintId(116), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));

            server.ExecuteTicks(5);
            Assert.That(server.Construction.Count, Is.EqualTo(0),
                "a deferred order starts no frame before its execution tick");

            server.TickOnce(); // tick 6 = S
            Assert.That(server.Construction.Count, Is.EqualTo(1));

            // S + T - 1 = 6 + 300 - 1 = 305.
            server.ExecuteTicks(298); // ticks 7..304
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "no early completion one tick before the exact deadline");
            server.TickOnce(); // tick 305
            Assert.That(server.Construction.Count, Is.EqualTo(0),
                "completion lands exactly at S + T - 1");
        }

        [Test]
        public void ApproachingBuilder_FirstActiveTickCounts_CompletesExactly()
        {
            var row = Def(116);
            var factions = new byte[11];
            factions[1] = FactionId.USA;
            var server = new MatchServer(null, null, factions);
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-500_000, -500_000), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            var builder = new EntityId(900);
            Assert.That(
                server.SpawnUnitWithEntity(
                    builder, PlayerOne, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(250, 30_000), 500, false, UnitKinds.Tank, 174),
                Is.EqualTo(builder));

            Assert.That(
                server.TryOrderBuild(BuildHeader(1, 1), builder, new BlueprintId(116), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));

            int firstActiveTick = -1;
            int completionTick = -1;
            for (int tick = 1; tick <= 2000; tick++)
            {
                server.TickOnce();
                if (server.Construction.Count == 0)
                {
                    completionTick = tick;
                    break;
                }
                if (firstActiveTick < 0 &&
                    server.Construction.GetAt(0).PresentBuilders >= 1)
                {
                    firstActiveTick = tick;
                }
            }

            Assert.That(firstActiveTick, Is.GreaterThan(1),
                "the builder must actually drive in (the first active tick is later than the order tick)");
            Assert.That(completionTick, Is.EqualTo(firstActiveTick + (int)row.BuildTimeTicks - 1),
                "continuous work from the first active tick F completes at F + T - 1");
        }

        // ------------------------------------------------------------------
        // 4 — cancel semantics around the exact completion tick
        // ------------------------------------------------------------------

        [Test]
        public void CancelOneTickBeforeCompletion_RefundsFull()
        {
            var row = Def(113); // T = 250, cost 500
            var server = CreateRowServer(row, out var builder);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryOrderBuild(BuildHeader(1, 1), builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(248); // ticks 1..248, completion would be tick 250
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var frame = FindUnitByBlueprint(server, 113);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore - row.Cost));

            Assert.That(
                server.TryOrderCancel(
                    new CommandHeader(PlayerOne, 2, 249, GameCommandType.Cancel),
                    frame.Entity, -1),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 249: the cancel executes before the deadline

            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "a live construction cancelled one tick before completion refunds 100%");
            Assert.That(server.TryGetUnit(frame.Entity, out var dead), Is.True);
            Assert.That(dead.CurrentHealth, Is.EqualTo(0), "the cancelled frame dies through the regular flow");
        }

        [Test]
        public void CancelAfterCompletion_Refused_NoRefund()
        {
            var row = Def(113);
            var server = CreateRowServer(row, out var builder);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryOrderBuild(BuildHeader(1, 1), builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(250); // completes at tick 250
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            var frame = FindUnitByBlueprint(server, 113);
            var creditsAfterBuild = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryOrderCancel(
                    new CommandHeader(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel),
                    frame.Entity, -1),
                Is.EqualTo(MatchCommandRejection.InvalidPayload),
                "a completed building is not a cancellable construction");
            server.ExecuteTicks(1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAfterBuild),
                "no refund after completion");
            Assert.That(server.TryCancelBuilding(PlayerOne, frame.Entity.Value, out _), Is.False);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore - row.Cost));
        }

        // ------------------------------------------------------------------
        // 5 — the legacy explicit-rate contracts are untouched
        // ------------------------------------------------------------------

        [Test]
        public void LegacyExplicitRate1000_RealBlueprintIds_StillCompleteInOneTick()
        {
            // The direct test contract: baseWorkPerTick = 1000 completes in one
            // step for ANY blueprint id — mode selection must not key off the
            // presence of a blueprint id.
            ushort[] realIds = { 113, 114, 414, 411, 116 };
            for (int i = 0; i < realIds.Length; i++)
            {
                var row = Def(realIds[i]);
                var server = new MatchServer();
                server.SpawnUnit(
                    PlayerTwo, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(-500_000, -500_000), 500);

                ulong frameId = (ulong)(900 + i * 10);
                Assert.That(
                    server.TryStartBuilding(
                        PlayerOne, frameId, new WorldPointMm(0, 0),
                        new BuildingFootprint(
                            row.FootprintWidthCells * BuildingFootprint.SnapStepMm,
                            row.FootprintHeightCells * BuildingFootprint.SnapStepMm),
                        ConstructionMethod.DozerWorker, 1000, row.Cost,
                        row.PowerProduction - row.PowerConsumption,
                        false, null, UnitKinds.BaseStructure, realIds[i], out var rejection),
                    Is.True, $"blueprint {realIds[i]}: legacy start must succeed: {rejection}");
                var dozer = server.SpawnUnit(
                    PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(0, 0), 500,
                    false, UnitKinds.Tank, 174);
                Assert.That(
                    server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, frameId),
                    Is.EqualTo(BuilderAssignmentRejection.None));

                server.ExecuteTicks(1);
                Assert.That(server.Construction.Count, Is.EqualTo(0),
                    $"blueprint {realIds[i]}: the explicit 1000 rate still completes in one tick");
                Assert.That(server.TryGetUnit(new EntityId(frameId), out var done), Is.True);
                Assert.That(done.CurrentHealth, Is.EqualTo(row.Stats.MaximumHealth));
            }
        }

        [Test]
        public void LegacyExplicitRate_RoundingSemantics_Unchanged()
        {
            // 25‰/tick: the classic 40-tick shed. 3‰/tick: the legacy half-up
            // rounding still stretches 1000‰ over 334 ticks — the explicit
            // contract is preserved verbatim (only the WIRE path goes exact).
            var server = new MatchServer();
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-500_000, -500_000), 500);

            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(0, 0), new BuildingFootprint(500, 500),
                    ConstructionMethod.DozerWorker, 25, 100, 0, out _),
                Is.True);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 901, new WorldPointMm(10_000, 0), new BuildingFootprint(500, 500),
                    ConstructionMethod.DozerWorker, 3, 100, 0, out _),
                Is.True);
            var dozerA = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(0, 0), 500, false, UnitKinds.Tank, 174);
            var dozerB = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(10_000, 0), 500, false, UnitKinds.Tank, 174);
            Assert.That(server.TryAssignBuilder(PlayerOne, dozerA.Value, BuilderKind.Dozer, 900), Is.EqualTo(BuilderAssignmentRejection.None));
            Assert.That(server.TryAssignBuilder(PlayerOne, dozerB.Value, BuilderKind.Dozer, 901), Is.EqualTo(BuilderAssignmentRejection.None));

            server.ExecuteTicks(39);
            Assert.That(server.Construction.TryGet(900, out var shed39), Is.True);
            Assert.That(shed39.BuildProgressMilli, Is.EqualTo(975), "25‰ x 39 = 975‰");
            server.TickOnce(); // tick 40
            Assert.That(server.Construction.TryGet(900, out _), Is.False, "the 25-rate shed completes at 40");
            Assert.That(server.Construction.TryGet(901, out var slow), Is.True);
            Assert.That(slow.BuildProgressMilli, Is.EqualTo(120), "3‰ x 40 = 120‰ (legacy rounding)");

            server.ExecuteTicks(293); // ticks 41..333
            Assert.That(server.Construction.TryGet(901, out var slow333), Is.True);
            Assert.That(slow333.BuildProgressMilli, Is.EqualTo(999));
            server.TickOnce(); // tick 334
            Assert.That(server.Construction.TryGet(901, out _), Is.False,
                "the legacy 3-rate still takes 334 ticks — the explicit contract is unchanged");
        }

        // ------------------------------------------------------------------
        // 6 — the external progress formula of the exact wire path
        // ------------------------------------------------------------------

        [Test]
        public void WireBuild_ProgressFollowsExactIntegerFormula()
        {
            var row = Def(116); // T = 300
            var server = CreateRowServer(row, out var builder);
            Assert.That(
                server.TryOrderBuild(BuildHeader(1, 1), builder, new BlueprintId(116), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));

            long targetWork = (long)row.BuildTimeTicks * 1000L;
            int previous = 0;
            for (int tick = 1; tick < (int)row.BuildTimeTicks; tick++)
            {
                server.TickOnce();
                Assert.That(server.Construction.TryGet(901, out var site), Is.True,
                    $"tick {tick}: the site is still active");
                int expected = (int)Math.Min(1000L, (long)tick * 1000L * 1000L / targetWork);
                Assert.That(site.BuildProgressMilli, Is.EqualTo(expected),
                    $"tick {tick}: BuildProgressMilli = min(1000, accumulatedWork*1000/targetWork)");
                Assert.That(site.BuildProgressMilli, Is.GreaterThanOrEqualTo(previous),
                    "progress never decreases");
                previous = site.BuildProgressMilli;
            }
            server.TickOnce(); // tick 300
            Assert.That(server.Construction.Count, Is.EqualTo(0));
        }
    }
}