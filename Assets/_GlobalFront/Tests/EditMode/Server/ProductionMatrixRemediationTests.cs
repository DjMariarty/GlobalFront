using GlobalFront.Client.Presentation;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools.Constraints;
using EntityId = GlobalFront.Core.Model.EntityId;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit 8dabda4 finding 01 (P0): the server and the production menu share
    /// one default-deny production matrix (ProductionRules.CanProduceBlueprint).
    /// Before the fix the server accepted any non-Building blueprint from any
    /// registered production building while the role/faction filter lived only
    /// in the client. These tests pin: the audit regression, an exhaustive
    /// (producer, product) matrix against an INDEPENDENT encoding of the rules
    /// (both with and without a faction map), the no-mutation-on-rejection
    /// contract, and that every button the menu shows is server-acceptable.
    /// </summary>
    [TestFixture]
    public sealed class ProductionMatrixRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        /// <summary>
        /// Canonical production-building ids, hard-coded INDEPENDENTLY of the
        /// implementation so the matrix expectation is not a tautology over
        /// the same role lookup the code under test uses.
        /// </summary>
        private static readonly ushort[] BarracksIds = { 113, 213, 312, 413, 513 };
        private static readonly ushort[] FactoryIds = { 114, 214, 313, 414, 514 };

        // Audit subpackage 3B-2: the five faction HQs and their own builders,
        // hard-coded independently of the catalog role helpers.
        private static readonly ushort[] HqIds = { 110, 210, 310, 410, 510 };
        private static readonly ushort[] BuilderIds = { 174, 224, 373, 424, 524 };

        private static BlueprintDefinition Def(ushort blueprintId)
        {
            Assert.That(
                Catalog.TryGet(new BlueprintId(blueprintId), out var definition), Is.True,
                $"scenario setup: blueprint {blueprintId} must resolve");
            return definition;
        }

        private static BlueprintDefinition[] AllDefinitions()
        {
            var ids = new ushort[512];
            var count = Catalog.CopyBlueprintIds(ids);
            var definitions = new BlueprintDefinition[count];
            for (var index = 0; index < count; index++)
            {
                Assert.That(
                    Catalog.TryGet(new BlueprintId(ids[index]), out definitions[index]), Is.True);
            }

            return definitions;
        }

        private static ushort[] OwnBuildersForFaction(byte faction)
        {
            switch (faction)
            {
                case FactionId.USA:
                    return new ushort[] { 174 };
                case FactionId.China:
                    return new ushort[] { 224 };
                case FactionId.GLA:
                    return new ushort[] { 373 };
                case FactionId.Russia:
                    return new ushort[] { 424 };
                case FactionId.NATO:
                    return new ushort[] { 524 };
                default:
                    return System.Array.Empty<ushort>();
            }
        }

        private static bool Contains(ushort[] set, ushort value)
        {
            for (var index = 0; index < set.Length; index++)
            {
                if (set[index] == value)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Independent encoding of the ТЗ production rules — the expected
        /// matrix the implementation must match. Default-deny.
        /// </summary>
        private static bool ExpectedAllowed(
            BlueprintDefinition producer, BlueprintDefinition product, byte playerFaction)
        {
            if (producer.Faction == FactionId.None || product.Faction == FactionId.None)
            {
                return false;
            }

            if (product.Faction != producer.Faction)
            {
                return false;
            }

            if (playerFaction != FactionId.None &&
                (producer.Faction != playerFaction || product.Faction != playerFaction))
            {
                return false;
            }

            if (product.FootprintWidthCells != 0 || product.FootprintHeightCells != 0)
            {
                return false;
            }

            if (Contains(BarracksIds, producer.Id.Value))
            {
                return product.Category == BlueprintCategory.Infantry;
            }

            if (Contains(FactoryIds, producer.Id.Value))
            {
                return product.Category == BlueprintCategory.Vehicle;
            }

            if (Contains(HqIds, producer.Id.Value))
            {
                // Audit subpackage 3B-2: HQ produces strictly its own faction's
                // builder (zero footprint already enforced above).
                return Contains(OwnBuildersForFaction(producer.Faction), product.Id.Value);
            }

            return false;
        }

        // ------------------------------------------------------------------
        // Pure Core matrix: every (producer, product) pair, every player faction
        // ------------------------------------------------------------------

        [Test]
        public void CanProduceBlueprint_ExhaustiveMatrix_MatchesIndependentRules()
        {
            var definitions = AllDefinitions();
            var playerFactions = new byte[]
            {
                FactionId.None, FactionId.USA, FactionId.China,
                FactionId.GLA, FactionId.Russia, FactionId.NATO,
            };

            var allowed = 0;
            var denied = 0;
            var uniqueAllowed = 0;
            var perFaction = new int[FactionId.Count];
            var barracksPairs = new int[FactionId.Count];
            var factoryPairs = new int[FactionId.Count];
            var hqPairs = new int[FactionId.Count];

            for (var p = 0; p < definitions.Length; p++)
            {
                for (var q = 0; q < definitions.Length; q++)
                {
                    // A unique (producer, product) pair is allowed exactly when
                    // it passes with no player-faction constraint (None).
                    var pairAllowed = ExpectedAllowed(
                        definitions[p], definitions[q], FactionId.None);
                    if (pairAllowed)
                    {
                        uniqueAllowed++;
                        perFaction[definitions[p].Faction]++;
                        if (Contains(BarracksIds, definitions[p].Id.Value))
                        {
                            barracksPairs[definitions[p].Faction]++;
                        }
                        else if (Contains(FactoryIds, definitions[p].Id.Value))
                        {
                            factoryPairs[definitions[p].Faction]++;
                        }
                        else
                        {
                            hqPairs[definitions[p].Faction]++;
                        }
                    }

                    for (var f = 0; f < playerFactions.Length; f++)
                    {
                        var expected = ExpectedAllowed(
                            definitions[p], definitions[q], playerFactions[f]);
                        var actual = ProductionRules.CanProduceBlueprint(
                            definitions[p], definitions[q], playerFactions[f]);
                        if (actual != expected)
                        {
                            Assert.Fail(
                                $"matrix mismatch: producer={definitions[p].Id.Value} " +
                                $"product={definitions[q].Id.Value} playerFaction={playerFactions[f]} " +
                                $"expected={expected} actual={actual}");
                        }

                        if (expected)
                        {
                            allowed++;
                        }
                        else
                        {
                            denied++;
                        }
                    }
                }
            }

            // Exact census, every figure derived from the INDEPENDENT rule
            // encoding above (hard-coded canonical ids), not from the code
            // under test.
            Assert.That(definitions.Length, Is.EqualTo(140), "catalog blueprint count");
            Assert.That(
                definitions.Length * definitions.Length * playerFactions.Length,
                Is.EqualTo(117600), "total (producer, product, playerFaction) combinations");
            Assert.That(allowed, Is.EqualTo(146), "allowed combinations");
            Assert.That(denied, Is.EqualTo(117454), "denied combinations");
            Assert.That(uniqueAllowed, Is.EqualTo(73), "unique allowed (producer, product) pairs");
            Assert.That(allowed, Is.EqualTo(uniqueAllowed * 2),
                "each unique pair passes for playerFaction None and its own faction only");

            // Per-faction breakdown of the 73 unique allowed pairs.
            Assert.That(perFaction[FactionId.USA], Is.EqualTo(12), "USA allowed pairs");
            Assert.That(perFaction[FactionId.China], Is.EqualTo(14), "China allowed pairs");
            Assert.That(perFaction[FactionId.GLA], Is.EqualTo(17), "GLA allowed pairs");
            Assert.That(perFaction[FactionId.Russia], Is.EqualTo(16), "Russia allowed pairs");
            Assert.That(perFaction[FactionId.NATO], Is.EqualTo(14), "NATO allowed pairs");

            // The single new rule per faction is HQ → own builder; HQ pairs
            // are counted separately from Barracks and War Factory.
            for (var faction = 1; faction < FactionId.Count; faction++)
            {
                Assert.That(hqPairs[faction], Is.EqualTo(1),
                    $"faction {faction}: exactly one HQ→builder pair");
                Assert.That(perFaction[faction],
                    Is.EqualTo(barracksPairs[faction] + factoryPairs[faction] + hqPairs[faction]));
            }

            Assert.That(BuilderIds.Length, Is.EqualTo(5), "five faction builders");

            // Barracks→Infantry / Factory→Vehicle split per faction.
            Assert.That(barracksPairs[FactionId.USA], Is.EqualTo(4), "USA barracks→infantry");
            Assert.That(factoryPairs[FactionId.USA], Is.EqualTo(7), "USA factory→vehicle");
            Assert.That(barracksPairs[FactionId.China], Is.EqualTo(4), "China barracks→infantry");
            Assert.That(factoryPairs[FactionId.China], Is.EqualTo(9), "China factory→vehicle");
            Assert.That(barracksPairs[FactionId.GLA], Is.EqualTo(6), "GLA barracks→infantry");
            Assert.That(factoryPairs[FactionId.GLA], Is.EqualTo(10), "GLA factory→vehicle");
            Assert.That(barracksPairs[FactionId.Russia], Is.EqualTo(5), "Russia barracks→infantry");
            Assert.That(factoryPairs[FactionId.Russia], Is.EqualTo(10), "Russia factory→vehicle");
            Assert.That(barracksPairs[FactionId.NATO], Is.EqualTo(5), "NATO barracks→infantry");
            Assert.That(factoryPairs[FactionId.NATO], Is.EqualTo(8), "NATO factory→vehicle");
        }

        // ------------------------------------------------------------------
        // Zero-GC: CanProduceBlueprint allocates nothing after warm-up
        // ------------------------------------------------------------------

        [Test]
        public void CanProduceBlueprint_AfterWarmup_IsZeroGC()
        {
            var definitions = AllDefinitions();

            // Warm-up: JIT the method and touch every branch before measuring.
            for (var warm = 0; warm < 3; warm++)
            {
                for (var p = 0; p < definitions.Length; p++)
                {
                    for (var q = 0; q < definitions.Length; q++)
                    {
                        ProductionRules.CanProduceBlueprint(
                            definitions[p], definitions[q], FactionId.USA);
                    }
                }
            }

            // Actual managed-byte measurement across a full 140x140 sweep.
            var before = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
            for (var p = 0; p < definitions.Length; p++)
            {
                for (var q = 0; q < definitions.Length; q++)
                {
                    ProductionRules.CanProduceBlueprint(
                        definitions[p], definitions[q], FactionId.USA);
                }
            }

            var delta = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() - before;
            Debug.Log($"[ProductionMatrix] CanProduceBlueprint 140x140 sweep GC delta = {delta} bytes");
            Assert.That(delta, Is.EqualTo(0L),
                "CanProduceBlueprint must allocate nothing on the command path");

            // The project's sanctioned zero-GC constraint over the same sweep.
            // Statement-bodied lambda on purpose (a value-returning one binds
            // the generic Assert.That<T> overload).
            Assert.That(
                () =>
                {
                    for (var p = 0; p < definitions.Length; p++)
                    {
                        for (var q = 0; q < definitions.Length; q++)
                        {
                            ProductionRules.CanProduceBlueprint(
                                definitions[p], definitions[q], FactionId.USA);
                        }
                    }
                },
                GcAssert.Not.AllocatingGCMemory(),
                "CanProduceBlueprint is pure and allocation-free after warm-up");
        }

        // ------------------------------------------------------------------
        // Audit regression: USA barracks refuses the audited payloads
        // ------------------------------------------------------------------

        [Test]
        public void TryScheduleProduction_AuditRegression_USABarracks_RejectsForeignAndStructures()
        {
            // The exact audit payloads: 200 China infantry, 101 USA tank,
            // 116 Patriot, 112 Supply Center, 118 Particle Cannon — all once
            // accepted (None) by a USA barracks. Every one must now be refused
            // and leave the wallet, the queue and the roster untouched.
            ushort[] payloads = { 200, 101, 116, 112, 118 };

            var server = CreateServerWithProducer(113, factions: null, out var barracks);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var unitsBefore = server.UnitCount;

            for (var index = 0; index < payloads.Length; index++)
            {
                var rejection = server.TryScheduleProduction(
                    ProduceHeader((uint)(index + 1), server.CurrentTick + 1),
                    barracks, new BlueprintId(payloads[index]));
                Assert.That(rejection, Is.Not.EqualTo(MatchCommandRejection.None),
                    $"USA barracks must refuse payload {payloads[index]}");
                Assert.That(
                    server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                    $"payload {payloads[index]} debits nothing");
                Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                    $"payload {payloads[index]} spawns nothing");
                Assert.That(
                    server.Production.TryGetBuildingState(barracks.Value, out var state) &&
                    state.QueueCount == 0,
                    Is.True,
                    $"payload {payloads[index]} queues nothing");
            }
        }

        // ------------------------------------------------------------------
        // Server gate matrix: every production building x every product
        // ------------------------------------------------------------------

        [Test]
        public void TryScheduleProduction_ServerMatrix_AllProductionBuildings_BothFactionModes()
        {
            var definitions = AllDefinitions();
            var producers = new ushort[BarracksIds.Length + FactoryIds.Length + HqIds.Length];
            BarracksIds.CopyTo(producers, 0);
            FactoryIds.CopyTo(producers, BarracksIds.Length);
            HqIds.CopyTo(producers, BarracksIds.Length + FactoryIds.Length);

            // Mode 0: no faction map. Mode 1: player faction == producer faction.
            for (var mode = 0; mode < 2; mode++)
            {
                for (var pi = 0; pi < producers.Length; pi++)
                {
                    var producerId = producers[pi];
                    var producerDef = Def(producerId);
                    var factions = mode == 0
                        ? null
                        : new byte[] { FactionId.None, producerDef.Faction, FactionId.None };
                    var playerFaction = mode == 0 ? FactionId.None : producerDef.Faction;

                    for (var q = 0; q < definitions.Length; q++)
                    {
                        var product = definitions[q];
                        var expected = ExpectedAllowed(producerDef, product, playerFaction);

                        var server = CreateServerWithProducer(producerId, factions, out var building);
                        var creditsBefore = server.Economy.GetCredits(PlayerOne);
                        var unitsBefore = server.UnitCount;

                        var rejection = server.TryScheduleProduction(
                            ProduceHeader(1, server.CurrentTick + 1),
                            building, product.Id);

                        if (expected)
                        {
                            Assert.That(rejection, Is.EqualTo(MatchCommandRejection.None),
                                $"mode={mode} producer={producerId} product={product.Id.Value} must enqueue");
                        }
                        else
                        {
                            Assert.That(rejection, Is.Not.EqualTo(MatchCommandRejection.None),
                                $"mode={mode} producer={producerId} product={product.Id.Value} must be refused");
                            Assert.That(
                                server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                                $"mode={mode} producer={producerId} product={product.Id.Value} debits nothing");
                            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                                $"mode={mode} producer={producerId} product={product.Id.Value} spawns nothing");
                            Assert.That(
                                server.Production.TryGetBuildingState(building.Value, out var state) &&
                                state.QueueCount == 0,
                                Is.True,
                                $"mode={mode} producer={producerId} product={product.Id.Value} queues nothing");
                        }
                    }
                }
            }
        }

        [Test]
        public void TryScheduleProduction_PlayerFactionDiffersFromProducer_Rejected()
        {
            // A China player commanding a USA barracks: even the USA barracks'
            // own infantry is refused because the player's faction differs.
            var factions = new byte[] { FactionId.None, FactionId.China, FactionId.None };
            var server = CreateServerWithProducer(113, factions, out var barracks);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryScheduleProduction(
                    ProduceHeader(1, server.CurrentTick + 1),
                    barracks, new BlueprintId(100)),
                Is.EqualTo(MatchCommandRejection.FactionMismatch),
                "a China player cannot queue from a USA barracks");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
        }

        // ------------------------------------------------------------------
        // Codex review: a declared map must fail closed on an uncovered or
        // invalid player slot (None included), exactly like the build gate.
        // ------------------------------------------------------------------

        [Test]
        public void TryScheduleProduction_InvalidPlayerFactionSlot_FailsClosed_NoMutation()
        {
            // Player 1 owns a completed USA barracks (113) and orders a Ranger
            // (100). With a DECLARED map, every uncovered/invalid player slot
            // must be refused with FactionMismatch — the pre-fix code passed the
            // slot's None into the matrix as "no constraint" and accepted it.
            // The queue is PRE-FILLED (via the faction-agnostic registry gate)
            // so the refusal must leave its length AND content untouched.
            var maps = new byte[][]
            {
                new byte[] { FactionId.None },                  // player 1: missing index
                new byte[] { FactionId.None, FactionId.None },  // player 1: None slot
                new byte[] { FactionId.None, 99 },              // player 1: invalid value
                new byte[] { FactionId.None, FactionId.China }, // player 1: mismatched faction
            };

            for (var m = 0; m < maps.Length; m++)
            {
                var server = CreateServerWithProducer(113, maps[m], out var barracks);
                Assert.That(
                    server.TryEnqueueProduce(PlayerOne, barracks.Value, 100, 150, 225, out var preRejection),
                    Is.True, $"case {m}: pre-fill must enqueue");
                Assert.That(preRejection, Is.EqualTo(ProductionRejection.None));

                var creditsBefore = server.Economy.GetCredits(PlayerOne);
                var unitsBefore = server.UnitCount;
                Assert.That(
                    server.Production.TryGetBuildingState(barracks.Value, out var before) &&
                    before.QueueCount == 1,
                    Is.True, $"case {m}: scenario sanity — one queued order");
                Assert.That(
                    server.Production.TryGetQueueItem(barracks.Value, 0, out var beforeItem) &&
                    beforeItem.BlueprintId == 100,
                    Is.True, $"case {m}: scenario sanity — slot 0 is the Ranger");

                var rejection = server.TryScheduleProduction(
                    ProduceHeader(1, server.CurrentTick + 1), barracks, new BlueprintId(100));

                Assert.That(rejection, Is.EqualTo(MatchCommandRejection.FactionMismatch),
                    $"case {m}: an uncovered/invalid player slot must fail closed");
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                    $"case {m}: the refusal debits nothing");
                Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                    $"case {m}: the refusal spawns nothing");
                Assert.That(
                    server.Production.TryGetBuildingState(barracks.Value, out var after) &&
                    after.QueueCount == 1,
                    Is.True, $"case {m}: the refusal leaves the queue length unchanged");
                Assert.That(
                    server.Production.TryGetQueueItem(barracks.Value, 0, out var afterItem) &&
                    afterItem.BlueprintId == 100,
                    Is.True, $"case {m}: the refusal leaves the queue content unchanged");
            }
        }

        [Test]
        public void TryScheduleProduction_CorrectPlayerFaction_AcceptsAndAppendsToQueue()
        {
            // The valid-slot counterpart: a USA player queues a Ranger from a
            // USA barracks — accepted, debited, appended after the pre-fill.
            var server = CreateServerWithProducer(
                113, new byte[] { FactionId.None, FactionId.USA }, out var barracks);
            Assert.That(
                server.TryEnqueueProduce(PlayerOne, barracks.Value, 100, 150, 225, out _),
                Is.True);

            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var unitsBefore = server.UnitCount;

            Assert.That(
                server.TryScheduleProduction(
                    ProduceHeader(1, server.CurrentTick + 1), barracks, new BlueprintId(100)),
                Is.EqualTo(MatchCommandRejection.None),
                "a USA player queues a Ranger from a USA barracks");
            // Audit finding 03: acceptance books the order; the debit and the
            // queue append happen at the requested tick, not at receipt.
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore), "no debit at receipt");
            Assert.That(
                server.Production.TryGetBuildingState(barracks.Value, out var atReceipt) && atReceipt.QueueCount == 1,
                Is.True, "only the pre-filled slot sits in the queue at receipt");
            server.ExecuteTicks(1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore - 225),
                "the accepted order debits the Ranger cost at the execution tick");
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                "the accepted order enqueues, it does not spawn yet");
            Assert.That(
                server.Production.TryGetBuildingState(barracks.Value, out var state) &&
                state.QueueCount == 2,
                Is.True, "the accepted order appends after the pre-filled slot");
            Assert.That(
                server.Production.TryGetQueueItem(barracks.Value, 0, out var item0) &&
                item0.BlueprintId == 100,
                Is.True);
            Assert.That(
                server.Production.TryGetQueueItem(barracks.Value, 1, out var item1) &&
                item1.BlueprintId == 100,
                Is.True);
        }

        // ------------------------------------------------------------------
        // UI consistency: every shown button is server-acceptable
        // ------------------------------------------------------------------

        [Test]
        public void ProductionMenu_ShownEntries_PassMatrix_AndAreServerAcceptable()
        {
            var producers = new ushort[BarracksIds.Length + FactoryIds.Length + HqIds.Length];
            BarracksIds.CopyTo(producers, 0);
            FactoryIds.CopyTo(producers, BarracksIds.Length);
            HqIds.CopyTo(producers, BarracksIds.Length + FactoryIds.Length);

            var menuObject = new GameObject("ProductionMenu_MatrixConsistency");
            try
            {
                var menu = menuObject.AddComponent<ProductionMenuPresenter>();
                Assert.That(menu.Build(), Is.True);
                menu.Configure(Catalog, null, null);

                for (var pi = 0; pi < producers.Length; pi++)
                {
                    var producerId = producers[pi];
                    var producerDef = Def(producerId);
                    var factions = new byte[] { FactionId.None, producerDef.Faction, FactionId.None };

                    menu.Sync(
                        show: true, selected: new EntityId(10), blueprint: producerDef.Id,
                        status: OwnedBuildingStatus.Operational, progressMilli: 0,
                        credits: 1_000_000, hasDigest: false, digest: default);
                    Assert.That(menu.CurrentMode, Is.EqualTo(ProductionMenuPresenter.MenuMode.Production),
                        $"producer {producerId} must raise the production menu");
                    Assert.That(menu.EntryCount, Is.GreaterThan(0),
                        $"producer {producerId} must show at least one unit");

                    var server = CreateServerWithProducer(producerId, factions, out var building);
                    for (var slot = 0; slot < menu.TotalEntryCount; slot++)
                    {
                        var entry = menu.GetEntry(slot);
                        Assert.That(
                            ProductionRules.CanProduceBlueprint(producerDef, entry, producerDef.Faction),
                            Is.True,
                            $"menu slot {slot} of {producerId} must pass the matrix");
                        Assert.That(
                            server.TryScheduleProduction(
                                ProduceHeader((uint)(slot + 1), server.CurrentTick + 1),
                                building, entry.Id),
                            Is.EqualTo(MatchCommandRejection.None),
                            $"menu slot {slot} of {producerId} ({entry.Id.Value}) must be server-acceptable");
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(menuObject);
            }
        }

        // ------------------------------------------------------------------
        // Harness
        // ------------------------------------------------------------------

        private static CommandHeader ProduceHeader(uint sequence, ulong tick) =>
            new CommandHeader(PlayerOne, sequence, tick, GameCommandType.Produce);

        /// <summary>
        /// A funded server owning one COMPLETED, registered production building
        /// (blueprint <paramref name="producerBlueprint"/>) at entity 800, plus
        /// a passive far-away opponent so the victory gate stays quiet. The
        /// building draws its catalog power; production is only enqueued, never
        /// advanced, so no reactor is required.
        /// </summary>
        private static MatchServer CreateServerWithProducer(
            ushort producerBlueprint, byte[] factions, out EntityId building)
        {
            var server = new MatchServer(null, null, factions);
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);

            var definition = Def(producerBlueprint);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 800, new WorldPointMm(0, 0),
                    new BuildingFootprint(
                        definition.FootprintWidthCells * 500, definition.FootprintHeightCells * 500),
                    ConstructionMethod.Modular,
                    1000, definition.Cost,
                    definition.PowerProduction - definition.PowerConsumption,
                    true, null, UnitKinds.BaseStructure, producerBlueprint, out var rejection),
                Is.True, $"producer {producerBlueprint} start must succeed: {rejection}");
            server.ExecuteTicks(2);

            building = new EntityId(800);
            Assert.That(
                server.Production.TryGetBuildingState(building.Value, out _), Is.True,
                $"producer {producerBlueprint} must register in the production registry");
            return server;
        }
    }
}