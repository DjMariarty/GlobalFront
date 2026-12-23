using System.Collections.Generic;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using NUnit.Framework;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit subpackage 3B-2 — behaviour regressions that compile against base
    /// d682c71 and fail there, reproducing findings 10 (HQ builder / paging)
    /// and 28-adjacent RTS start gaps:
    /// <list type="bullet">
    /// <item>HQ → own builder rule, starting-HQ production registration and
    /// all five factions;</item>
    /// <item>symmetric starting SupplyDocks with the USA payback math
    /// (1500 + 2000 + 1400 = 4900, 17 × 300 = 5100 → 10 200);</item>
    /// <item>dock footprint rejection and the full 1v1 match to Victory.</item>
    /// </list>
    /// </summary>
    [TestFixture]
    public sealed class Subpacket3B2BaseBehaviorTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);

        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static readonly byte[] AllFactions =
        {
            FactionId.USA, FactionId.China, FactionId.GLA, FactionId.Russia, FactionId.NATO
        };

        // ------------------------------------------------------------------
        // 1 — HQ produces strictly its own faction builder
        // ------------------------------------------------------------------

        [Test]
        public void ProductionRules_Hq_ProducesStrictlyOwnFactionBuilder_AllFiveFactions()
        {
            var catalog = DefaultBlueprintCatalog.Create();
            var combatUnitByFaction = new Dictionary<byte, ushort>
            {
                { FactionId.USA, 100 },
                { FactionId.China, 200 },
                { FactionId.GLA, 300 },
                { FactionId.Russia, 400 },
                { FactionId.NATO, 500 },
            };
            var vehicleByFaction = new Dictionary<byte, ushort>
            {
                { FactionId.USA, 101 },
                { FactionId.China, 201 },
                { FactionId.GLA, 301 },
                { FactionId.Russia, 401 },
                { FactionId.NATO, 501 },
            };
            var harvesterByFaction = new Dictionary<byte, ushort>
            {
                { FactionId.USA, 109 },
                { FactionId.China, 222 },
                { FactionId.GLA, 323 },
                { FactionId.Russia, 434 },
                { FactionId.NATO, 534 },
            };
            var supplyByFaction = new Dictionary<byte, ushort>
            {
                { FactionId.USA, 112 },
                { FactionId.China, 212 },
                { FactionId.GLA, 311 },
                { FactionId.Russia, 412 },
                { FactionId.NATO, 512 },
            };

            for (var index = 0; index < AllFactions.Length; index++)
            {
                var faction = AllFactions[index];
                var hqId = FactionRosterCompletenessValidator.GetHqBlueprintId(faction);
                var ownBuilder = FactionRosterCompletenessValidator.GetBuilderBlueprintId(faction);
                Assert.That(catalog.TryGet(hqId, out var hq), Is.True);
                Assert.That(catalog.TryGet(ownBuilder, out var builder), Is.True);

                Assert.That(
                    ProductionRules.CanProduceBlueprint(hq, builder, faction), Is.True,
                    $"faction {faction}: HQ must produce its own builder {ownBuilder}");

                for (var other = 0; other < AllFactions.Length; other++)
                {
                    var foreignBuilder =
                        FactionRosterCompletenessValidator.GetBuilderBlueprintId(AllFactions[other]);
                    if (foreignBuilder == ownBuilder)
                    {
                        continue;
                    }

                    Assert.That(
                        catalog.TryGet(foreignBuilder, out var foreign), Is.True);
                    Assert.That(
                        ProductionRules.CanProduceBlueprint(hq, foreign, faction), Is.False,
                        $"faction {faction}: HQ must reject foreign builder {foreignBuilder}");
                }

                ushort rejectedId = combatUnitByFaction[faction];
                Assert.That(catalog.TryGet(rejectedId, out var infantry), Is.True);
                Assert.That(ProductionRules.CanProduceBlueprint(hq, infantry, faction), Is.False,
                    "HQ must reject combat infantry");

                rejectedId = vehicleByFaction[faction];
                Assert.That(catalog.TryGet(rejectedId, out var vehicle), Is.True);
                Assert.That(ProductionRules.CanProduceBlueprint(hq, vehicle, faction), Is.False,
                    "HQ must reject combat vehicles");

                rejectedId = harvesterByFaction[faction];
                Assert.That(catalog.TryGet(rejectedId, out var harvester), Is.True);
                Assert.That(ProductionRules.CanProduceBlueprint(hq, harvester, faction), Is.False,
                    "HQ must reject harvesters");

                rejectedId = supplyByFaction[faction];
                Assert.That(catalog.TryGet(rejectedId, out var building), Is.True);
                Assert.That(ProductionRules.CanProduceBlueprint(hq, building, faction), Is.False,
                    "HQ must reject structures");
            }
        }

        [Test]
        public void StartingHq_IsRegisteredInProduction_AndOrdersOwnBuilder_AllFiveFactions()
        {
            foreach (var faction in AllFactions)
            {
                var server = CreateRtsServer(faction, out var entityIds, out _);
                var hq = new EntityId(entityIds[0].Value);
                var builder = new EntityId(entityIds[1].Value);
                Assert.That(server.TryGetUnit(hq, out var hqSnapshot), Is.True);
                Assert.That(hqSnapshot.BlueprintId,
                    Is.EqualTo(FactionRosterCompletenessValidator.GetHqBlueprintId(faction)));

                Assert.That(server.Production.TryGetBuildingState(hq.Value, out var state), Is.True,
                    $"faction {faction}: a starting ready HQ must be registered as a production building");
                Assert.That(state.QueueCount, Is.EqualTo(0), "starting HQ queue is empty");

                var ownBuilder =
                    FactionRosterCompletenessValidator.GetBuilderBlueprintId(faction);
                uint sequence = 1;
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                        hq, new BlueprintId(ownBuilder)),
                    Is.EqualTo(MatchCommandRejection.None),
                    $"faction {faction}: HQ must accept its own builder");
                server.ExecuteTicks(1);
                Assert.That(server.Production.TryGetBuildingState(hq.Value, out var queued), Is.True);
                Assert.That(queued.QueueCount, Is.EqualTo(1));

                // Foreign builder, combat infantry, vehicle, harvester and a
                // structure are all rejected by the same gate.
                var foreignFaction = faction == FactionId.USA ? FactionId.China : FactionId.USA;
                var foreignBuilder =
                    FactionRosterCompletenessValidator.GetBuilderBlueprintId(foreignFaction);
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                        hq, new BlueprintId(foreignBuilder)),
                    Is.Not.EqualTo(MatchCommandRejection.None),
                    "HQ rejects a foreign builder");
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                        hq, new BlueprintId(SampleCombatInfantry(faction))),
                    Is.Not.EqualTo(MatchCommandRejection.None),
                    "HQ rejects combat infantry");
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                        hq, new BlueprintId(SampleCombatVehicle(faction))),
                    Is.Not.EqualTo(MatchCommandRejection.None),
                    "HQ rejects combat vehicles");
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                        hq, new BlueprintId(SampleHarvester(faction))),
                    Is.Not.EqualTo(MatchCommandRejection.None),
                    "HQ rejects harvesters");
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                        hq, new BlueprintId(SampleSupply(faction))),
                    Is.Not.EqualTo(MatchCommandRejection.None),
                    "HQ rejects structures");

                // The queued own builder finishes production and spawns outside
                // the headquarters footprint.
                var ticks = 0;
                while (ticks < 1000)
                {
                    server.TickOnce();
                    ticks++;
                    if (!server.Production.TryGetQueueItem(hq.Value, 0, out _))
                    {
                        break;
                    }
                }

                Assert.That(
                    server.Production.TryGetQueueItem(hq.Value, 0, out _), Is.False,
                    "the HQ-built builder left the queue");
                Assert.That(
                    CountLiveUnits(server, PlayerOne, ownBuilder), Is.EqualTo(2),
                    $"faction {faction}: starter builder + HQ-built builder are both alive");
                Assert.That(server.TryGetUnit(builder, out var starter), Is.True);
                Assert.That(starter.BlueprintId, Is.EqualTo(ownBuilder));
            }
        }

        [Test]
        public void RtsStartingHq_WithDamagedHealth_StillOperationalInBuildingState()
        {
            var server = CreateRtsServer(FactionId.USA, out var entityIds, out _);
            var hq = new EntityId(entityIds[0].Value);

            // Apply combat damage that keeps the HQ alive (hull damage arrives
            // through the real combat path: a strong scripted enemy in range).
            server.SpawnUnit(
                PlayerTwo,
                new CombatStats(100, 100, 2_500, 100_000),
                new WorldPointMm(-58_000, 0), // 2 km from HQ, 3 km from the builder
                500,
                autoAcquire: true);
            // Only one scripted shot is wanted; the huge cooldown prevents a second.
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(hq, out var damaged), Is.True);
            Assert.That(damaged.CurrentHealth, Is.LessThan(4_000), "the HQ took damage");
            Assert.That(damaged.CurrentHealth, Is.GreaterThan(0), "the HQ is still alive");
            Assert.That(server.Production.TryGetBuildingState(hq.Value, out _), Is.True,
                "a damaged living HQ keeps its production registration");
        }

        [Test]
        public void RebuiltHq_RegistersAsProductionBuilding_AndProducesOwnBuilder()
        {
            var server = CreateRtsServer(FactionId.USA, out var entityIds, out _);
            var playerBuilder = new EntityId(entityIds[1].Value);
            uint sequence = 1;

            // Build a second HQ through the real Build command path.
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, sequence++, server, GameCommandType.Build),
                    playerBuilder, new BlueprintId(110), -104, -20),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var newHqId = server.Construction.GetAt(0).BuildingEntityId;

            var ticks = 0;
            while (server.Construction.Count > 0 && ticks < 2000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.Production.TryGetBuildingState(newHqId, out _), Is.True,
                "a newly built HQ must register in the production registry on completion");

            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                    new EntityId(newHqId), new BlueprintId(174)),
                Is.EqualTo(MatchCommandRejection.None),
                "the new HQ accepts the faction builder");
        }

        // ------------------------------------------------------------------
        // 2 — starting SupplyDocks
        // ------------------------------------------------------------------

        [Test]
        public void RtsSkirmishStart_ProvisionsTwoSymmetricSupplyDocks_OnlyInThatMode()
        {
            var skirmish = DedicatedServerRunner.BuildRtsStartingRoster(
                new[] { PlayerOne, PlayerTwo }, factions: null,
                MatchTopologyMode.Skirmish1v1,
                DedicatedServerRunner.DefaultStartingCredits);
            var server = new MatchServer();
            var entities = server.InitializeMatch(skirmish);
            Assert.That(entities.Length, Is.EqualTo(4), "dock objects are not roster units");
            Assert.That(server.Economy.DockCount, Is.EqualTo(2),
                "1v1 RTS skirmish provisions two neutral docks");

            var ids = new ulong[8];
            var count = server.Economy.CopyEntityIds(ids);
            Assert.That(count, Is.EqualTo(2));
            Assert.That(ids[0] >= 0x8000_0000_0000_0000UL && ids[1] >= 0x8000_0000_0000_0000UL,
                Is.True, "fixed dock ids live outside the 63-bit unit id space");
            Assert.That(ids[0] > MatchServer.MaxEncodableEntityValue, Is.True);
            Assert.That(ids[1] > MatchServer.MaxEncodableEntityValue, Is.True);

            Assert.That(server.Economy.TryGetDockState(ids[0], out var first), Is.True);
            Assert.That(server.Economy.TryGetDockState(ids[1], out var second), Is.True);
            Assert.That(first.Position.X + second.Position.X, Is.EqualTo(0),
                "the two docks are mirrored across the map centre");
            Assert.That(first.Position.Z, Is.EqualTo(0));
            Assert.That(second.Position.Z, Is.EqualTo(0));
            Assert.That(first.RemainingDollars, Is.EqualTo(second.RemainingDollars));
            Assert.That(first.RemainingDollars, Is.GreaterThanOrEqualTo(30_000));

            // Team2v2 and the legacy prototype roster keep zero docks.
            var team = DedicatedServerRunner.BuildRtsStartingRoster(
                new[] { PlayerOne, PlayerTwo, new PlayerId(3), new PlayerId(4) },
                factions: null, MatchTopologyMode.Team2v2,
                DedicatedServerRunner.DefaultStartingCredits);
            var teamServer = new MatchServer();
            teamServer.InitializeMatch(team);
            Assert.That(teamServer.Economy.DockCount, Is.EqualTo(0),
                "2v2 roster keeps its legacy composition");

            var prototype = DedicatedServerRunner.BuildDefaultMatchConfig(
                new[] { PlayerOne, PlayerTwo });
            var prototypeServer = new MatchServer();
            prototypeServer.InitializeMatch(prototype);
            Assert.That(prototypeServer.Economy.DockCount, Is.EqualTo(0),
                "PrototypeArmies keeps zero docks");
        }

        [Test]
        public void RtsStartingDocks_DoNotCollideWith1200AutoUnitIds()
        {
            var server = CreateRtsServer(FactionId.USA, out var entityIds, out _);
            Assert.That(server.Economy.DockCount, Is.EqualTo(2));
            var dockIds = new ulong[8];
            Assert.That(server.Economy.CopyEntityIds(dockIds), Is.EqualTo(2));

            // Fill the whole roster capacity with auto-issued id units; verify
            // no auto id ever lands on a dock id and the docks survive.
            var stats = new CombatStats(100, 1, 0, 1);
            var spawned = 0;
            var capacity = SimulationConstants.MaxUnitsPerMatch - entityIds.Length;
            for (var index = 0; index < capacity; index++)
            {
                var x = -199_000 + (index % 80) * 1_000;
                var z = -199_000 + (index / 80) * 1_000;
                server.SpawnUnit(PlayerOne, stats, new WorldPointMm(x, z), 500);
                spawned++;
            }

            Assert.That(spawned, Is.GreaterThanOrEqualTo(1000));
            Assert.That(server.UnitCount, Is.EqualTo(SimulationConstants.MaxUnitsPerMatch));

            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            var copied = server.CopySnapshots(snapshots);
            Assert.That(copied, Is.EqualTo(server.UnitCount));
            for (var index = 0; index < copied; index++)
            {
                Assert.That(snapshots[index].Entity.Value, Is.LessThanOrEqualTo(MatchServer.MaxEncodableEntityValue));
                Assert.That(snapshots[index].Entity.Value, Is.Not.EqualTo(dockIds[0]));
                Assert.That(snapshots[index].Entity.Value, Is.Not.EqualTo(dockIds[1]));
            }

            Assert.That(server.Economy.DockCount, Is.EqualTo(2));
            Assert.That(server.Economy.TryGetDockState(dockIds[0], out _), Is.True);
            Assert.That(server.Economy.TryGetDockState(dockIds[1], out _), Is.True);
        }

        [Test]
        public void UsaPaybackMath_ServerOnly_4900SpentThen17LoadsReach10200()
        {
            var server = CreateRtsServer(FactionId.USA, out var entityIds, out _);
            var builder = new EntityId(entityIds[1].Value);
            var startCredits = server.Economy.GetCredits(PlayerOne);
            Assert.That(startCredits, Is.EqualTo(10_000));
            var harvestedAtStart = server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits;
            Assert.That(harvestedAtStart, Is.EqualTo(10_000),
                "base contract: starting cash is credited through AddCredits");

            uint sequence = 1;
            var supplyCenter = BuildAndWait(server, builder, 112, -104, -8, ref sequence);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(8_500),
                "SupplyCenter costs $1500");

            var warFactory = BuildAndWait(server, builder, 114, -92, -8, ref sequence);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(6_500),
                "WarFactory costs $2000");

            var factoryEntity = new EntityId(warFactory);
            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                    factoryEntity, new BlueprintId(109)),
                Is.EqualTo(MatchCommandRejection.None),
                "Chinook must be purchasable from the real WarFactory");
            server.ExecuteTicks(1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(5_100),
                "Chinook costs $1400; 10 000 - 4 900 = 5 100");

            var productionTicks = 0;
            while (server.Production.TryGetQueueItem(factoryEntity.Value, 0, out _) &&
                   productionTicks < 1500)
            {
                server.TickOnce();
                productionTicks++;
            }

            Assert.That(server.Production.TryGetQueueItem(factoryEntity.Value, 0, out _), Is.False);
            Assert.That(CountLiveUnits(server, PlayerOne, 109), Is.EqualTo(1),
                "the purchased Chinook spawned and began harvesting");

            var harvestedBeforeHarvest = server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits;
            var dockSnapshotBefore = ReadDockTotalRemaining(server, out var dockId);
            Assert.That(dockSnapshotBefore, Is.GreaterThanOrEqualTo(25_800),
                "the 17-load test dock must hold enough reserve");

            var ticks = 0;
            while (server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits -
                   harvestedBeforeHarvest < 5_100 &&
                   ticks < 12_000)
            {
                server.TickOnce();
                ticks++;
            }

            var harvestedDelta =
                server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits -
                harvestedBeforeHarvest;
            Assert.That(harvestedDelta, Is.EqualTo(5_100),
                "17 full Chinook loads of $300 deliver exactly $5100 of harvested income");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(10_200),
                "5 100 remaining + 5 100 harvested = 10 200 (> 10 000)");
            Assert.That(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits,
                Is.EqualTo(15_100),
                "absolute counter keeps the starting AddCredits per the existing contract");
            Assert.That(server.Economy.TryGetDockState(dockId, out var dockAfter), Is.True);
            Assert.That(dockAfter.RemainingDollars, Is.EqualTo(dockSnapshotBefore - 5_100),
                "dock reserve falls by exactly the harvested amount");
            Assert.That(server.CurrentTick, Is.GreaterThan(0UL));
        }

        [Test]
        public void BuildingOnDock_IsRejectedAtExecution_WithNoFrameAndNoDebit()
        {
            var server = CreateRtsServer(FactionId.USA, out var entityIds, out _);
            var builder = new EntityId(entityIds[1].Value);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var unitsBefore = server.UnitCount;

            // Cell centre -136*500+250 = -67 750 — overlaps the west dock
            // centred at -68 000 (4x4 cells = 2 000 mm footprint).
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, server, GameCommandType.Build),
                    builder, new BlueprintId(112), -136, 0),
                Is.EqualTo(MatchCommandRejection.None),
                "the receipt only checks static geometry; overlap is decided at execution");
            server.ExecuteTicks(1);

            Assert.That(server.Construction.Count, Is.EqualTo(0),
                "a build overlapping a dock must not create a frame");
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                "no frame spawns on a rejected build");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "a rejected build leaves no debit");
        }

        // ------------------------------------------------------------------
        // 3 — full 1v1 match, harvest to Victory without debug commands
        // ------------------------------------------------------------------

        [Test]
        public void FullRtsMatch_HarvestBuildRebuildHqBuilderAndVictory()
        {
            var server = CreateRtsServer(FactionId.USA, out var entityIds, out _);
            var hqOne = new EntityId(entityIds[0].Value);
            var starterBuilder = new EntityId(entityIds[1].Value);
            var hqTwo = new EntityId(entityIds[2].Value);
            var builderTwo = new EntityId(entityIds[3].Value);
            Assert.That(server.Economy.DockCount, Is.EqualTo(2), "both sides see the shared docks");

            uint sequence = 1;
            var harvestedStart = server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits;

            var powerPlant = BuildAndWait(server, starterBuilder, 111, -104, 10, ref sequence);
            var supplyCenter = BuildAndWait(server, starterBuilder, 112, -104, -8, ref sequence);
            var barracks = BuildAndWait(server, starterBuilder, 113, -92, 10, ref sequence);
            var factory = BuildAndWait(server, starterBuilder, 114, -92, -8, ref sequence);

            // Buy the Chinook from the factory and let real harvesting run.
            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                    new EntityId(factory), new BlueprintId(109)),
                Is.EqualTo(MatchCommandRejection.None));
            var ticks = 0;
            while (server.Production.TryGetQueueItem(factory, 0, out _) && ticks < 1500)
            {
                server.TickOnce();
                ticks++;
            }

            ticks = 0;
            while (server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits -
                   harvestedStart <= 0 && ticks < 4000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(
                server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits - harvestedStart,
                Is.GreaterThan(0),
                "real harvesting produced income for player one");
            _ = supplyCenter;
            _ = powerPlant;

            // Kill the starter builder with a real one-shot combat unit.
            Assert.That(server.TryGetUnit(starterBuilder, out var builderState), Is.True);
            server.SpawnUnit(
                PlayerTwo,
                new CombatStats(100, 100_000, 3_000, 100_000),
                new WorldPointMm(builderState.Position.X + 500, builderState.Position.Z),
                500,
                autoAcquire: true);
            ticks = 0;
            while (server.TryGetUnit(starterBuilder, out var dying) &&
                   dying.CurrentHealth > 0 && ticks < 100)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.TryGetUnit(starterBuilder, out var deadBuilder), Is.True);
            Assert.That(deadBuilder.CurrentHealth, Is.EqualTo(0), "the starting builder died");

            // Rebuild the builder from the HQ, let it spawn and build a building.
            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                    hqOne, new BlueprintId(174)),
                Is.EqualTo(MatchCommandRejection.None),
                "the HQ orders a replacement Dozer");
            server.ExecuteTicks(1);
            ticks = 0;
            while (CountLiveUnits(server, PlayerOne, 174) == 0 && ticks < 1500)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(CountLiveUnits(server, PlayerOne, 174), Is.EqualTo(1),
                "the replacement builder left the HQ");
            var newBuilder = FindLiveUnit(server, PlayerOne, 174);
            var rebuiltBarracks = BuildAndWait(server, newBuilder, 113, -116, 10, ref sequence);
            Assert.That(server.TryGetUnit(new EntityId(rebuiltBarracks), out var built), Is.True);
            Assert.That(built.CurrentHealth, Is.GreaterThan(0));

            // Produce an army from the War Factory.
            ticks = 0;
            while (server.Economy.GetCredits(PlayerOne) < 4_000 && ticks < 4000)
            {
                server.TickOnce();
                ticks++;
            }

            for (var index = 0; index < 4; index++)
            {
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, sequence++, server, GameCommandType.Produce),
                        new EntityId(factory), new BlueprintId(101)),
                    Is.EqualTo(MatchCommandRejection.None),
                    $"Crusader order {index}");
                server.ExecuteTicks(1);
            }

            ticks = 0;
            while (CountLiveUnits(server, PlayerOne, 101) < 4 && ticks < 4000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(CountLiveUnits(server, PlayerOne, 101), Is.EqualTo(4),
                "four Crusaders completed production");

            // Find the scripted P2 executioner (last spawned enemy unit).
            var executioner = FindLastLiveUnit(server, PlayerTwo);
            Assert.That(executioner.IsValid, Is.True);

            var army = new List<EntityId>();
            for (var id = 1; id < 10_000 && army.Count < 4; id++)
            {
                if (server.TryGetUnit(new EntityId((ulong)id), out var snap) &&
                    snap.Owner == PlayerOne && snap.BlueprintId == 101 && snap.CurrentHealth > 0)
                {
                    army.Add(snap.Entity);
                }
            }

            Assert.That(army.Count, Is.EqualTo(4));
            if (server.TryGetUnit(executioner, out var executionerState) &&
                executionerState.CurrentHealth > 0)
            {
                Assert.That(
                    server.TryEnqueueAttack(
                        Header(PlayerOne, sequence++, server, GameCommandType.Attack),
                        army.ToArray(), executioner),
                    Is.EqualTo(MatchCommandRejection.None));
            }

            ticks = 0;
            while (server.TryGetUnit(executioner, out var victim) &&
                   victim.CurrentHealth > 0 && ticks < 1000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.TryGetUnit(executioner, out var deadExecutioner), Is.True);
            Assert.That(deadExecutioner.CurrentHealth, Is.EqualTo(0),
                "the executioner is destroyed by the army");

            // March to the enemy base and destroy every remaining P2 entity
            // (builder and HQ) — not only the HQ counts for the outcome.
            Assert.That(
                server.TryEnqueueMove(
                    Header(PlayerOne, sequence++, server, GameCommandType.Move),
                    army.ToArray(),
                    new WorldPointMm(54_000, 0),
                    new FormationSpec(army.Count, 2_000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
            ticks = 0;
            while (ticks < 400 && !AllWithinDistance(server, army, new WorldPointMm(56_000, 0), 12_000))
            {
                server.TickOnce();
                ticks++;
            }

            if (server.TryGetUnit(builderTwo, out var enemyBuilder) &&
                enemyBuilder.CurrentHealth > 0)
            {
                Assert.That(
                    server.TryEnqueueAttack(
                        Header(PlayerOne, sequence++, server, GameCommandType.Attack),
                        army.ToArray(), builderTwo),
                    Is.EqualTo(MatchCommandRejection.None));
            }

            ticks = 0;
            while (!server.Outcome.IsTerminal &&
                   server.TryGetUnit(builderTwo, out var enemyBuilderNow) &&
                   enemyBuilderNow.CurrentHealth > 0 && ticks < 1500)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.TryGetUnit(builderTwo, out var deadEnemyBuilder), Is.True);
            Assert.That(deadEnemyBuilder.CurrentHealth, Is.EqualTo(0),
                "the enemy starting builder was destroyed too");

            if (!server.Outcome.IsTerminal &&
                server.TryGetUnit(hqTwo, out var enemyHq) &&
                enemyHq.CurrentHealth > 0)
            {
                Assert.That(
                    server.TryEnqueueAttack(
                        Header(PlayerOne, sequence++, server, GameCommandType.Attack),
                        army.ToArray(), hqTwo),
                    Is.EqualTo(MatchCommandRejection.None));
            }

            ticks = 0;
            while (!server.Outcome.IsTerminal && ticks < 4000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.TryGetUnit(hqTwo, out var deadEnemyHq), Is.True);
            Assert.That(deadEnemyHq.CurrentHealth, Is.EqualTo(0),
                "the enemy HQ was destroyed as well");

            Assert.That(server.Outcome.IsTerminal, Is.True, "the 1v1 match reached a terminal outcome");
            Assert.That(server.Outcome.Kind, Is.EqualTo(BattleOutcomeKind.Victory));
            Assert.That(server.Outcome.Winner, Is.EqualTo(PlayerOne),
                "PlayerOne alone won — not a draw");
        }

        // ------------------------------------------------------------------
        // 4 — fully stock 1v1 match: P2 produces a catalog combat unit and
        // destroys P1's starter builder; P1 recovers through normal play to Victory
        // ------------------------------------------------------------------

        [Test]
        public void FullRtsMatch_StockProductionP2KillsStarterBuilder_ThenP1WinsVictory()
        {
            var server = CreateRtsServer(FactionId.USA, out var entityIds, out _);
            var hqOne = entityIds[0];
            var starterBuilderOne = entityIds[1];
            var hqTwo = entityIds[2];
            var starterBuilderTwo = entityIds[3];

            uint p1Sequence = 1;
            uint p2Sequence = 1;
            var p1CreditsStart = server.Economy.GetCredits(PlayerOne);
            var p2CreditsStart = server.Economy.GetCredits(PlayerTwo);
            Assert.That(p1CreditsStart, Is.EqualTo(10_000));
            Assert.That(p2CreditsStart, Is.EqualTo(10_000));

            // P1 Barracks (real Build command) so it can produce after its builder dies.
            var barracksOne = BuildAndWaitFor(
                server, PlayerOne, starterBuilderOne, 113, -92, 10, ref p1Sequence);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));

            // P2 also builds a catalog Barracks, strictly through commands.
            var barracksTwo = BuildAndWaitFor(
                server, PlayerTwo, starterBuilderTwo, 113, 92, 10, ref p2Sequence);
            Assert.That(server.Economy.GetCredits(PlayerTwo), Is.EqualTo(9_500));

            // P2 queues a real catalog combat unit (Missile Defender 102).
            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerTwo, p2Sequence++, server, GameCommandType.Produce),
                    new EntityId(barracksTwo), new BlueprintId(102)),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Economy.GetCredits(PlayerTwo), Is.EqualTo(9_200));

            var ticks = 0;
            while (CountLiveUnits(server, PlayerTwo, 102) == 0 && ticks < 500)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(CountLiveUnits(server, PlayerTwo, 102), Is.EqualTo(1),
                "P2 produced its combat unit from the catalog Barracks");
            var defender = FindLiveUnit(server, PlayerTwo, 102);

            // P2 moves the produced unit into range and explicitly attacks the
            // P1 starting builder — no SpawnUnit, no injected stats, no HP edits.
            Assert.That(
                server.TryEnqueueMove(
                    Header(PlayerTwo, p2Sequence++, server, GameCommandType.Move),
                    new[] { defender },
                    new WorldPointMm(-45_000, 5_000),
                    new FormationSpec(1, 1_000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
            ticks = 0;
            while (ticks < 600 &&
                   !AllWithinDistance(server, new List<EntityId> { defender },
                       new WorldPointMm(-45_000, 5_000), 3_000))
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, p2Sequence++, server, GameCommandType.Attack),
                    new[] { defender }, starterBuilderOne),
                Is.EqualTo(MatchCommandRejection.None));
            ticks = 0;
            while (server.TryGetUnit(starterBuilderOne, out var builderOneState) &&
                   builderOneState.CurrentHealth > 0 && ticks < 1500)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.TryGetUnit(starterBuilderOne, out var deadBuilderOne), Is.True);
            Assert.That(deadBuilderOne.CurrentHealth, Is.EqualTo(0),
                "P2's catalog unit destroyed P1's starting builder through real combat");
            Assert.That(server.Outcome.IsTerminal, Is.False,
                "P1 still owns its HQ and Barracks, so the match is not over");

            // P1 recovers with its existing Barracks: four catalog Missile Defenders.
            for (var index = 0; index < 4; index++)
            {
                Assert.That(
                    server.TryScheduleProduction(
                        Header(PlayerOne, p1Sequence++, server, GameCommandType.Produce),
                        new EntityId(barracksOne), new BlueprintId(102)),
                    Is.EqualTo(MatchCommandRejection.None));
                server.ExecuteTicks(1);
            }

            ticks = 0;
            while ((CountLiveUnits(server, PlayerOne, 102) < 4 ||
                    CountLiveUnits(server, PlayerTwo, 102) > 0) &&
                   ticks < 3000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(CountLiveUnits(server, PlayerOne, 102), Is.GreaterThanOrEqualTo(1),
                "P1 produced catalog combat units after losing its builder");
            Assert.That(CountLiveUnits(server, PlayerTwo, 102), Is.EqualTo(0),
                "the produced armies resolved P2's defender through normal combat");

            var army = new List<EntityId>();
            for (var index = 0; index < 5; index++)
            {
                var snapshotList = new ServerUnitSnapshot[server.UnitCount];
                var copied = server.CopySnapshots(snapshotList);
                army.Clear();
                for (var snapIndex = 0; snapIndex < copied; snapIndex++)
                {
                    if (snapshotList[snapIndex].Owner == PlayerOne &&
                        snapshotList[snapIndex].BlueprintId == 102 &&
                        snapshotList[snapIndex].CurrentHealth > 0)
                    {
                        army.Add(snapshotList[snapIndex].Entity);
                    }
                }

                if (army.Count > 0)
                {
                    break;
                }

                server.TickOnce();
            }

            Assert.That(army.Count, Is.GreaterThan(0));
            Assert.That(
                server.TryEnqueueMove(
                    Header(PlayerOne, p1Sequence++, server, GameCommandType.Move),
                    army.ToArray(),
                    new WorldPointMm(46_000, 4_000),
                    new FormationSpec(army.Count, 1_000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
            ticks = 0;
            while (ticks < 800 &&
                   !AllWithinDistance(server, army,
                       new WorldPointMm(46_000, 4_000), 6_000))
            {
                server.TickOnce();
                ticks++;
            }

            // Destroy P2 Barracks, its builder and its HQ — all living P2
            // entities required by the victory rule.
            var targets = new[]
            {
                new EntityId(barracksTwo), starterBuilderTwo, hqTwo
            };
            for (var targetIndex = 0; targetIndex < targets.Length; targetIndex++)
            {
                var target = targets[targetIndex];
                if (!server.TryGetUnit(target, out var targetState) ||
                    targetState.CurrentHealth <= 0)
                {
                    continue;
                }

                var liveArmy = LiveUnits(server, PlayerOne, 102);
                if (liveArmy.Count == 0)
                {
                    break;
                }

                Assert.That(
                    server.TryEnqueueAttack(
                        Header(PlayerOne, p1Sequence++, server, GameCommandType.Attack),
                        liveArmy.ToArray(), target),
                    Is.EqualTo(MatchCommandRejection.None),
                    $"P1 attacks P2 target {target.Value}");
                ticks = 0;
                while (!server.Outcome.IsTerminal &&
                       server.TryGetUnit(target, out var current) &&
                       current.CurrentHealth > 0 && ticks < 3000)
                {
                    server.TickOnce();
                    ticks++;
                }
            }

            ticks = 0;
            while (!server.Outcome.IsTerminal && ticks < 3000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.Outcome.IsTerminal, Is.True);
            Assert.That(server.Outcome.Kind, Is.EqualTo(BattleOutcomeKind.Victory));
            Assert.That(server.Outcome.Winner, Is.EqualTo(PlayerOne));

            // Every credit movement above came from real catalog costs only.
            Assert.That(server.Economy.GetCredits(PlayerOne),
                Is.EqualTo(10_000 - 500 - 4 * 300),
                "P1 spent only Barracks + four catalog Missile Defenders");
            Assert.That(server.Economy.GetCredits(PlayerTwo),
                Is.EqualTo(10_000 - 500 - 300),
                "P2 spent only Barracks + one catalog Missile Defender");
            _ = hqOne;
        }

        // ------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------

        private static MatchServer CreateRtsServer(
            byte faction, out EntityId[] entityIds, out MatchConfig config)
        {
            config = DedicatedServerRunner.BuildRtsStartingRoster(
                new[] { PlayerOne, PlayerTwo },
                new[] { faction, faction },
                MatchTopologyMode.Skirmish1v1,
                DedicatedServerRunner.DefaultStartingCredits);
            var server = new MatchServer();
            entityIds = server.InitializeMatch(config);
            return server;
        }

        private static CommandHeader Header(
            PlayerId player, uint sequence, MatchServer server, GameCommandType type) =>
            new CommandHeader(player, sequence, server.CurrentTick + 1, type);

        private static ulong BuildAndWait(
            MatchServer server,
            EntityId builder,
            ushort blueprintId,
            int cellX,
            int cellZ,
            ref uint sequence) =>
            BuildAndWaitFor(
                server, PlayerOne, builder, blueprintId, cellX, cellZ, ref sequence);

        private static ulong BuildAndWaitFor(
            MatchServer server,
            PlayerId owner,
            EntityId builder,
            ushort blueprintId,
            int cellX,
            int cellZ,
            ref uint sequence)
        {
            Assert.That(
                server.TryOrderBuild(
                    Header(owner, sequence++, server, GameCommandType.Build),
                    builder, new BlueprintId(blueprintId), cellX, cellZ),
                Is.EqualTo(MatchCommandRejection.None),
                $"Build order {blueprintId} at ({cellX},{cellZ}) for {owner.Value}");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                $"frame for blueprint {blueprintId} exists after execution");
            var entityId = server.Construction.GetAt(0).BuildingEntityId;
            var ticks = 0;
            while (server.Construction.Count > 0 && ticks < 2000)
            {
                server.TickOnce();
                ticks++;
            }

            Assert.That(server.Construction.Count, Is.EqualTo(0),
                $"blueprint {blueprintId} completed construction");
            return entityId;
        }

        private static List<EntityId> LiveUnits(
            MatchServer server, PlayerId owner, ushort blueprintId)
        {
            var found = new List<EntityId>();
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            var copied = server.CopySnapshots(snapshots);
            for (var index = 0; index < copied; index++)
            {
                if (snapshots[index].Owner == owner &&
                    snapshots[index].BlueprintId == blueprintId &&
                    snapshots[index].CurrentHealth > 0)
                {
                    found.Add(snapshots[index].Entity);
                }
            }

            return found;
        }

        private static int CountLiveUnits(MatchServer server, PlayerId owner, ushort blueprintId)
        {
            var count = 0;
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            var copied = server.CopySnapshots(snapshots);
            for (var index = 0; index < copied; index++)
            {
                if (snapshots[index].Owner == owner &&
                    snapshots[index].BlueprintId == blueprintId &&
                    snapshots[index].CurrentHealth > 0)
                {
                    count++;
                }
            }

            return count;
        }

        private static EntityId FindLiveUnit(MatchServer server, PlayerId owner, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            var copied = server.CopySnapshots(snapshots);
            for (var index = 0; index < copied; index++)
            {
                if (snapshots[index].Owner == owner &&
                    snapshots[index].BlueprintId == blueprintId &&
                    snapshots[index].CurrentHealth > 0)
                {
                    return snapshots[index].Entity;
                }
            }

            return default;
        }

        private static EntityId FindLastLiveUnit(MatchServer server, PlayerId owner)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            var copied = server.CopySnapshots(snapshots);
            EntityId last = default;
            for (var index = 0; index < copied; index++)
            {
                if (snapshots[index].Owner == owner && snapshots[index].CurrentHealth > 0)
                {
                    last = snapshots[index].Entity;
                }
            }

            return last;
        }

        private static bool AllWithinDistance(
            MatchServer server, List<EntityId> units, WorldPointMm point, int maxDistanceMm)
        {
            for (var index = 0; index < units.Count; index++)
            {
                if (!server.TryGetUnit(units[index], out var snap) ||
                    !CombatMath.IsWithinRange(snap.Position, point, maxDistanceMm))
                {
                    return false;
                }
            }

            return true;
        }

        private static int ReadDockTotalRemaining(MatchServer server, out ulong dockId)
        {
            var ids = new ulong[8];
            var count = server.Economy.CopyEntityIds(ids);
            Assert.That(count, Is.GreaterThanOrEqualTo(2));
            var total = 0;
            dockId = 0;
            for (var index = 0; index < count; index++)
            {
                if (server.Economy.TryGetDockState(ids[index], out var snapshot))
                {
                    // Pick the west dock (player one side) for the accounting.
                    if (snapshot.Position.X < 0)
                    {
                        dockId = ids[index];
                        total = snapshot.RemainingDollars;
                    }
                }
            }

            Assert.That(dockId, Is.Not.EqualTo(0UL), "west dock resolved");
            return total;
        }

        private static ushort SampleCombatInfantry(byte faction) => faction switch
        {
            FactionId.USA => 100,
            FactionId.China => 200,
            FactionId.GLA => 300,
            FactionId.Russia => 400,
            _ => 500,
        };

        private static ushort SampleCombatVehicle(byte faction) => faction switch
        {
            FactionId.USA => 101,
            FactionId.China => 201,
            FactionId.GLA => 301,
            FactionId.Russia => 401,
            _ => 501,
        };

        private static ushort SampleHarvester(byte faction) => faction switch
        {
            FactionId.USA => 109,
            FactionId.China => 222,
            FactionId.GLA => 323,
            FactionId.Russia => 434,
            _ => 534,
        };

        private static ushort SampleSupply(byte faction) => faction switch
        {
            FactionId.USA => 112,
            FactionId.China => 212,
            FactionId.GLA => 311,
            FactionId.Russia => 412,
            _ => 512,
        };

    }
}
