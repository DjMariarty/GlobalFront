using System.Reflection;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit finding 04 (P0), subpackage 2A: a building's registrations must be
    /// released in the tick it dies, not one tick later. One idempotent cleanup
    /// path keyed on the actual registrations (construction site, production
    /// queue, power ledger, placement, supply and secondary economy) runs right
    /// after ResolveCombat — including on a terminal outcome — and again at the
    /// start of the next active tick BEFORE deferred commands execute, so a
    /// deferred Build can take the freed cell. Corpses stay in the roster with
    /// zero health; a destroyed building never refunds; a live cancel keeps its
    /// single 100% refund; independent Supply Docks and Oil Derricks survive.
    ///
    /// Categories: DEFECT tests fail on the unmodified base 84a3177 (they pin
    /// the death-tick state the base leaves dirty until the next tick);
    /// PROTECTIVE tests pass on both base and fix (1B refund/refusal contracts,
    /// corpse model, world-object independence). Every kill is a real
    /// ResolveCombat shot through the existing public command API.
    /// </summary>
    [TestFixture]
    public sealed class DeathCleanupRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private static BlueprintDefinition Def(ushort blueprintId)
        {
            Assert.That(Catalog.TryGet(new BlueprintId(blueprintId), out var definition), Is.True,
                $"scenario setup: blueprint {blueprintId} must resolve");
            return definition;
        }

        private static CommandHeader Header(PlayerId p, uint seq, ulong tick, GameCommandType type) =>
            new CommandHeader(p, seq, tick, type);

        /// <summary>
        /// Two far passive units keep the match non-terminal across the death
        /// tick (a single living owner would resolve Victory and early-exit).
        /// </summary>
        private static MatchServer CreateServer(int credits = 10_000)
        {
            var server = new MatchServer();
            server.SpawnUnit(PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.SpawnUnit(PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, credits);
            server.Economy.SetCredits(PlayerTwo, credits);
            return server;
        }

        private static EntityId SpawnDozer(MatchServer server, ulong idValue, WorldPointMm position)
        {
            var entity = new EntityId(idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity, PlayerOne, new CombatStats(100, 1, 0, 1), position, 500,
                    false, UnitKinds.Tank, blueprintId: 174),
                Is.EqualTo(entity));
            return entity;
        }

        /// <summary>
        /// A passive shooter: enough damage to one-shot any scenario target,
        /// cooldown 1. ExecuteAttack enables auto-acquire on the attacker, so
        /// scenarios place it ~19 000 mm from the target: the manual shot
        /// (range 20 000) lands, but after the kill nothing sits inside the
        /// 18 000 mm auto-acquire radius and the shooter stands down.
        /// </summary>
        private static EntityId SpawnAttacker(
            MatchServer server, WorldPointMm position, int rangeMm = 20_000, PlayerId? owner = null) =>
            server.SpawnUnit(
                owner ?? PlayerTwo, new CombatStats(1_000_000, 100_000, rangeMm, 1), position, 500,
                autoAcquire: false);

        /// <summary>
        /// Books a real Attack for the next tick and runs exactly that tick:
        /// the target dies inside ResolveCombat of the returned tick. The
        /// command header carries the attacker's own owner.
        /// </summary>
        private static void KillInCombat(MatchServer server, EntityId attacker, EntityId target, uint seq = 9000)
        {
            Assert.That(server.TryGetUnit(attacker, out var shooter), Is.True);
            Assert.That(
                server.TryEnqueueAttack(
                    Header(shooter.Owner, seq, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, target),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(target, out var dead) && dead.CurrentHealth == 0, Is.True,
                "combat must have destroyed the target in the measured tick");
        }

        /// <summary>
        /// Starts a wire Build at the next tick with the dozer already inside
        /// the work radius, then runs the catalog's exact T active ticks so the
        /// frame completes through the ordinary gameplay path (1C contract:
        /// execution tick S is the first active tick, completion at S + T - 1).
        /// Returns the completed building entity.
        /// </summary>
        private static EntityId CompleteWireBuild(
            MatchServer server, EntityId dozer, ushort blueprintId, int cellX, int cellZ, uint seq)
        {
            var row = Def(blueprintId);
            int sitesBefore = server.Construction.Count;
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, seq, server.CurrentTick + 1, GameCommandType.Build),
                    dozer, new BlueprintId(blueprintId), cellX, cellZ),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(sitesBefore + 1),
                "the wire Build must execute at its requested tick");
            var frame = new EntityId(
                server.Construction.GetAt(server.Construction.Count - 1).BuildingEntityId);
            server.ExecuteTicks((int)row.BuildTimeTicks - 1);
            Assert.That(server.Construction.TryGet(frame.Value, out _), Is.False,
                "the frame must complete at its exact catalog deadline");
            Assert.That(
                server.TryGetUnit(frame, out var done) && done.CurrentHealth == row.Stats.MaximumHealth,
                Is.True, "the completed building owns its catalog health");
            return frame;
        }

        /// <summary>
        /// Legacy fast completion (explicit 1000 permille, one tick) for
        /// scenarios that need several completed buildings without hundreds of
        /// wire ticks. Modular needs no builder; the power delta is registered
        /// up front and connected on completion exactly like the wire path.
        /// </summary>
        private static EntityId CompleteLegacyBuilding(
            MatchServer server, PlayerId owner, ulong idValue, ushort blueprintId,
            WorldPointMm center, bool isProduction = false)
        {
            var row = Def(blueprintId);
            var footprint = new BuildingFootprint(
                row.FootprintWidthCells * BuildingFootprint.SnapStepMm,
                row.FootprintHeightCells * BuildingFootprint.SnapStepMm);
            Assert.That(
                server.TryStartBuilding(
                    owner, idValue, center, footprint, ConstructionMethod.Modular,
                    1000, row.Cost, row.PowerProduction - row.PowerConsumption,
                    isProduction, null, row.LegacyKind, blueprintId, out var rejection),
                Is.True, $"legacy start must succeed: {rejection}");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGet(idValue, out _), Is.False,
                "the 1000 permille explicit rate completes the frame in one tick");
            return new EntityId(idValue);
        }

        // ------------------------------------------------------------------
        // DEFECT — completed reactor: power and placement in the death tick
        // ------------------------------------------------------------------

        [Test]
        public void CompletedReactor_Killed_ProducedDropsAndCellFrees_InDeathTick()
        {
            var server = CreateServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var reactor = CompleteWireBuild(server, dozer, 111, 0, 0, seq: 1);

            // Every checked registration exists BEFORE the lethal shot.
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(8),
                "the completed reactor generates +8");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.True,
                "the reactor occupies its cell");

            var attacker = SpawnAttacker(server, new WorldPointMm(250, -18_750));
            int unitsBefore = server.UnitCount;
            KillInCombat(server, attacker, reactor);

            // Immediately after TickOnce — no extra tick.
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(0),
                "the death tick must drop the reactor's +8");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.False,
                "the death tick must free the reactor's cell");
            Assert.That(server.Placement.Count, Is.EqualTo(0));
            Assert.That(server.TryGetUnit(reactor, out var corpse) && corpse.CurrentHealth == 0, Is.True,
                "the corpse stays in the roster with zero health");
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore), "no roster removal");

            // Repeated ticks: no double subtraction, no resurrection.
            server.ExecuteTicks(5);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(0));
            Assert.That(server.Placement.Count, Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(10_000 - 800),
                "a destroyed building never refunds");
        }

        // ------------------------------------------------------------------
        // DEFECT — deferred Build takes the freed cell at T+1
        // ------------------------------------------------------------------

        [Test]
        public void DeferredBuild_ExecutesOnFreedCell_NextTickAfterDeath()
        {
            var server = CreateServer();
            var dozerOne = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dozerTwo = SpawnDozer(server, 950, new WorldPointMm(250, -5_000));
            var reactor = CompleteWireBuild(server, dozerOne, 111, 0, 0, seq: 1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_200));

            var attacker = SpawnAttacker(server, new WorldPointMm(-18_750, 250));
            ulong deathTick = server.CurrentTick + 1;

            // The lethal shot at T and a replacement Build booked for T+1 —
            // both while the reactor is still alive.
            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, 9000, deathTick, GameCommandType.Attack),
                    new[] { attacker }, reactor),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, deathTick + 1, GameCommandType.Build),
                    dozerTwo, new BlueprintId(111), 0, 0),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt validates static geometry only (1B): the occupied cell is decided at T+1");

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            server.ExecuteTicks(1); // T: reactor dies.
            Assert.That(server.TryGetUnit(reactor, out var dead) && dead.CurrentHealth == 0, Is.True);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(0),
                "the death tick releases the power entry");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.False,
                "the death tick frees the cell for the deferred Build");

            server.ExecuteTicks(1); // T+1: the deferred Build executes.
            server.SetExecutionObserver(null);

            Assert.That(observer.TryFind(2, out var buildResult), Is.True);
            Assert.That(buildResult.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "the deferred Build must take the cell freed by the death cleanup");
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            ulong newFrameId = server.Construction.GetAt(0).BuildingEntityId;
            Assert.That(newFrameId, Is.Not.EqualTo(reactor.Value), "a fresh frame owns a fresh id");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(8_400),
                "the replacement debits exactly once; the destroyed reactor never refunded");

            // The new frame keeps its registration on subsequent ticks.
            server.ExecuteTicks(10);
            Assert.That(server.Construction.TryGet(newFrameId, out var site), Is.True);
            Assert.That(site.BuildProgressMilli, Is.GreaterThan(0));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(8_400));
        }

        // ------------------------------------------------------------------
        // DEFECT — completed factory: the queue burns in the death tick
        // ------------------------------------------------------------------

        [Test]
        public void CompletedFactory_Killed_QueueBurns_NoRefund_NoSpawn()
        {
            var server = CreateServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var factory = CompleteWireBuild(server, dozer, 114, 0, 0, seq: 1);
            Assert.That(server.Production.TryGetBuildingState(factory.Value, out _), Is.True,
                "the ordinary Build registers 114 as a factory on completion");
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(2));

            // A real paid, unfinished order (Ranger 100: cost 225, T=150).
            Assert.That(
                server.TryEnqueueProduce(PlayerOne, factory.Value, 100, 150, 225, out var rejection),
                Is.True);
            Assert.That(rejection, Is.EqualTo(ProductionRejection.None));
            Assert.That(server.Production.TryGetBuildingState(factory.Value, out var queued), Is.True);
            Assert.That(queued.QueueCount, Is.EqualTo(1));
            int creditsAfterQueue = server.Economy.GetCredits(PlayerOne);

            var attacker = SpawnAttacker(server, new WorldPointMm(250, -18_750));
            int unitsBefore = server.UnitCount;
            KillInCombat(server, attacker, factory);

            // Immediately after the death tick: registration gone, queue burned.
            Assert.That(server.Production.TryGetBuildingState(factory.Value, out _), Is.False,
                "the death tick unregisters the destroyed factory");
            Assert.That(server.Production.Count, Is.EqualTo(0));
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(0),
                "the death tick drops the factory's consumption");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAfterQueue),
                "the burned queue refunds nobody");

            // Past the order's deadline: nothing spawns, nothing refunds.
            server.ExecuteTicks(200);
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore), "the burned queue never spawns");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAfterQueue));
        }

        // ------------------------------------------------------------------
        // DEFECT — unfinished frame with an en-route builder
        // ------------------------------------------------------------------

        [Test]
        public void FrameKilled_EnRouteBuilder_ReleasedInDeathTick()
        {
            var server = CreateServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(20_250, 250));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build),
                    dozer, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            ulong frameId = server.Construction.GetAt(0).BuildingEntityId;
            var frame = new EntityId(frameId);
            Assert.That(server.TryGetUnit(dozer, out var enRoute) && enRoute.HasMoveTarget, Is.True,
                "the builder is driving to the site");
            Assert.That(server.Construction.TryGetBuilderActivity(dozer.Value, out _), Is.True);
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.True);

            var attacker = SpawnAttacker(server, new WorldPointMm(250, -18_750));
            KillInCombat(server, attacker, frame);

            // Immediately after the death tick.
            Assert.That(server.Construction.Count, Is.EqualTo(0),
                "the death tick cancels the destroyed site");
            Assert.That(server.TryGetUnit(dozer, out var stopped) && !stopped.HasMoveTarget, Is.True,
                "the en-route builder stops");
            Assert.That(server.Construction.TryGetBuilderActivity(dozer.Value, out _), Is.False,
                "the builder assignment is released");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.False,
                "the cell is freed");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500),
                "a destroyed frame refunds nobody");

            // No factory registration may appear later for the dead frame.
            server.ExecuteTicks(300);
            Assert.That(server.Production.Count, Is.EqualTo(0));
            Assert.That(server.Production.TryGetBuildingState(frameId, out _), Is.False);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));
            Assert.That(server.Construction.TryGetBuilderActivity(dozer.Value, out _), Is.False);
        }

        // ------------------------------------------------------------------
        // DEFECT — terminal outcome: cleanup before the match stops
        // ------------------------------------------------------------------

        [Test]
        public void LastObjectOfSide_Killed_Terminal_CleanupRunsBeforeMatchStop()
        {
            var server = new MatchServer();
            server.SpawnUnit(PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 10_000);
            server.Economy.SetCredits(PlayerTwo, 10_000);

            // P2's ONLY object: a completed reactor (Modular, no builder unit).
            var reactor = CompleteLegacyBuilding(
                server, PlayerTwo, 900, 111, new WorldPointMm(0, 0));
            Assert.That(server.PowerLedger.GetPowerState(PlayerTwo).Produced, Is.EqualTo(8));
            Assert.That(server.Placement.Count, Is.EqualTo(1));

            var attacker = SpawnAttacker(server, new WorldPointMm(0, -19_000), owner: PlayerOne);
            KillInCombat(server, attacker, reactor);

            Assert.That(server.Outcome.IsTerminal, Is.True,
                "the last object of a side died — the match resolves terminal");
            Assert.That(server.PowerLedger.GetPowerState(PlayerTwo).Produced, Is.EqualTo(0),
                "cleanup must run in the terminal death tick, before TickOnce returns");
            Assert.That(server.Placement.Count, Is.EqualTo(0));
            Assert.That(server.TryGetUnit(reactor, out var corpse) && corpse.CurrentHealth == 0, Is.True);

            // The next tick early-exits (terminal) — the state must already be clean.
            server.ExecuteTicks(1);
            Assert.That(server.PowerLedger.GetPowerState(PlayerTwo).Produced, Is.EqualTo(0));
            Assert.That(server.Placement.Count, Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // DEFECT — 1C link: sole generator loss blackouts the Patriot
        // ------------------------------------------------------------------

        private static MatchServer CreateUsaServer()
        {
            var factions = new byte[11];
            factions[1] = FactionId.USA;
            var server = new MatchServer(null, null, factions);
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            server.Economy.SetCredits(PlayerTwo, 1_000_000);
            return server;
        }

        [Test]
        public void SoleGenerator_Killed_OwnerLowPower_PatriotStopsFiring()
        {
            var server = CreateUsaServer();
            // HQ +5, reactor +8; consumers 114(-2) + 115(-2) + 116(-1) + 116(-1) = -6.
            // Net +7 while the reactor lives; losing it leaves 5 - 6 = -1 → LowPower.
            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(-60_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 110),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(0, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 111),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(6_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 116),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(12_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 114),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(18_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 115),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(24_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 116),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(6_500, 500), 500, false, UnitKinds.Tank),
            };
            var entities = server.InitializeMatch(new MatchConfig(new CombatStats(1_000_000, 1, 0, 1), specs));
            var reactor = entities[1];
            var patriotA = entities[2];
            var patriotB = entities[5];
            var enemy = entities[6];

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(13),
                "HQ +5 and reactor +8");
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(6));
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.False);

            // The Patriots acquire and damage the passive enemy (1C behavior).
            server.ExecuteTicks(70);
            Assert.That(server.TryGetUnit(enemy, out var shot), Is.True);
            Assert.That(shot.CurrentHealth, Is.LessThan(1_000_000),
                "the powered Patriots fire on their own");
            Assert.That(server.TryGetUnit(patriotA, out var armed) && armed.AttackTarget.IsValid, Is.True);

            var attacker = SpawnAttacker(server, new WorldPointMm(0, -19_000));
            KillInCombat(server, attacker, reactor);
            Assert.That(server.TryGetUnit(enemy, out var atDeath), Is.True);
            int enemyHealthAtDeath = atDeath.CurrentHealth;

            // End of the death tick: the grid collapses to HQ only.
            var power = server.PowerLedger.GetPowerState(PlayerOne);
            Assert.That(power.Produced, Is.EqualTo(5), "only the HQ's +5 survives");
            Assert.That(power.Consumed, Is.EqualTo(6));
            Assert.That(power.IsLowPower, Is.True,
                "losing the sole generator must blackout the owner in the death tick");

            // From the nearest next combat phase the Patriots stand down.
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(patriotA, out var a) && !a.AttackTarget.IsValid, Is.True,
                "the power gate drops the Patriot's target");
            Assert.That(server.TryGetUnit(patriotB, out var b) && !b.AttackTarget.IsValid, Is.True);
            Assert.That(server.TryGetUnit(enemy, out var e) && e.CurrentHealth == enemyHealthAtDeath, Is.True,
                "the cleanup never recomputes the already-resolved combat");
            server.ExecuteTicks(120);
            Assert.That(server.TryGetUnit(enemy, out var untouched) && untouched.CurrentHealth == enemyHealthAtDeath,
                Is.True, "no Patriot shot lands while the owner is blacked out");
        }

        [Test]
        public void PatriotKilled_ConsumedDropsByOne_InDeathTick()
        {
            var server = CreateUsaServer();
            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(-60_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 110),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(0, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 111),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(6_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 116),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(150_000, 0), 500, false, UnitKinds.Tank),
            };
            var entities = server.InitializeMatch(new MatchConfig(new CombatStats(1_000_000, 1, 0, 1), specs));
            var patriot = entities[2];
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(1));

            var attacker = SpawnAttacker(server, new WorldPointMm(6_000, -19_000));
            KillInCombat(server, attacker, patriot);

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(0),
                "the death tick drops the destroyed Patriot's consumption");
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(13),
                "the generators stay registered");
            server.ExecuteTicks(5);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(0),
                "no double subtraction on later ticks");
        }

        // ------------------------------------------------------------------
        // DEFECT — starting buildings (InitializeMatch) vs Build-completed
        // ------------------------------------------------------------------

        [Test]
        public void StartingHqAndReactor_Killed_PowerAndPlacementReleased()
        {
            var server = new MatchServer();
            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(-60_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 110),
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(0, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 111),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(150_000, 0), 500, false, UnitKinds.Tank),
            };
            var entities = server.InitializeMatch(new MatchConfig(new CombatStats(1_000_000, 1, 0, 1), specs));
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(13),
                "starting HQ +5 and reactor +8");
            Assert.That(server.Placement.Count, Is.EqualTo(2));

            var attackerA = SpawnAttacker(server, new WorldPointMm(-60_000, -19_000));
            var attackerB = SpawnAttacker(server, new WorldPointMm(0, -19_000));
            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attackerA }, entities[0]),
                Is.EqualTo(MatchCommandRejection.None));
            KillInCombat(server, attackerB, entities[1], seq: 2);

            Assert.That(server.TryGetUnit(entities[0], out var hq) && hq.CurrentHealth == 0, Is.True);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(0),
                "both starting generators release their power in the death tick");
            Assert.That(server.Placement.Count, Is.EqualTo(0));
        }

        [Test]
        public void StartingSupplyCenter_Killed_CenterUnregisteredInDeathTick()
        {
            var server = new MatchServer();
            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(10_000, 10_000), 0, false,
                    UnitKinds.SupplyCenter, blueprintId: 112),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(150_000, 0), 500, false, UnitKinds.Tank),
            };
            var entities = server.InitializeMatch(new MatchConfig(new CombatStats(1_000_000, 1, 0, 1), specs));
            var center = entities[0];

            // The starting building carries a real supply registration (direct
            // registration path — InitializeMatch itself books placement/power).
            Assert.That(
                server.Economy.TryRegisterCenter(center.Value, PlayerOne, new WorldPointMm(10_000, 10_000), out _),
                Is.True);
            Assert.That(server.Economy.CenterCount, Is.EqualTo(1));
            Assert.That(server.Placement.Count, Is.EqualTo(1));

            var attacker = SpawnAttacker(server, new WorldPointMm(10_000, -9_000));
            KillInCombat(server, attacker, center);

            Assert.That(server.Economy.CenterCount, Is.EqualTo(0),
                "the death tick unregisters the destroyed supply center");
            Assert.That(server.Placement.Count, Is.EqualTo(0));
            server.ExecuteTicks(5);
            Assert.That(server.Economy.CenterCount, Is.EqualTo(0));
        }

        [Test]
        public void SupplyCenter_CompletedViaBuild_Killed_UnregisteredInDeathTick()
        {
            var server = CreateServer(credits: 20_000);
            var dozer = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var center = CompleteWireBuild(server, dozer, 112, 0, 0, seq: 1);
            Assert.That(server.Economy.CenterCount, Is.EqualTo(1),
                "the ordinary Build registers the supply center on completion");

            var attacker = SpawnAttacker(server, new WorldPointMm(2_000, 250));
            KillInCombat(server, attacker, center);

            Assert.That(server.Economy.CenterCount, Is.EqualTo(0),
                "the death tick unregisters the destroyed supply center");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.False);
        }

        // ------------------------------------------------------------------
        // DEFECT — secondary income buildings: registration and payouts
        // ------------------------------------------------------------------

        [TestCase(UnitKinds.DropZone, SecondaryIncomeKind.DropZone, (ushort)160)]
        [TestCase(UnitKinds.BlackMarket, SecondaryIncomeKind.BlackMarket, (ushort)358)]
        [TestCase(UnitKinds.OilRig, SecondaryIncomeKind.OilRig, (ushort)415)]
        [TestCase(UnitKinds.LogisticsHub, SecondaryIncomeKind.LogisticsHub, (ushort)515)]
        public void SecondaryIncomeBuilding_Killed_DeregisteredInDeathTick_NoFurtherPayouts(
            byte unitKind, SecondaryIncomeKind incomeKind, ushort blueprintId)
        {
            var server = CreateServer();
            var building = server.SpawnUnitWithEntity(
                new EntityId(700), PlayerOne, new CombatStats(1_500, 1, 0, 1),
                new WorldPointMm(0, 0), 500, false, unitKind, blueprintId);
            Assert.That(
                server.SecondaryEconomy.TryRegisterIncomeBuilding(700, PlayerOne, incomeKind, out _),
                Is.True);
            Assert.That(server.SecondaryEconomy.IncomeBuildingCount, Is.EqualTo(1));
            server.ExecuteTicks(10);

            var attacker = SpawnAttacker(server, new WorldPointMm(2_000, 0));
            KillInCombat(server, attacker, building);

            Assert.That(server.SecondaryEconomy.IncomeBuildingCount, Is.EqualTo(0),
                "the death tick removes the destroyed income building");
            int creditsAtDeath = server.Economy.GetCredits(PlayerOne);
            server.ExecuteTicks(SimulationConstants.BlackMarketPayoutIntervalTicks +
                SimulationConstants.LogisticsHubPayoutIntervalTicks + 10);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAtDeath),
                "no payout accrues to a destroyed income building");
        }

        [Test]
        public void DropZone_CompletedViaBuild_Killed_DeregisteredInDeathTick()
        {
            var server = CreateServer(credits: 20_000);
            var dozer = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dropZone = CompleteWireBuild(server, dozer, 160, 0, 0, seq: 1);
            Assert.That(server.SecondaryEconomy.IncomeBuildingCount, Is.EqualTo(1),
                "the ordinary Build registers the Drop Zone on completion");

            var attacker = SpawnAttacker(server, new WorldPointMm(2_000, 250));
            KillInCombat(server, attacker, dropZone);

            Assert.That(server.SecondaryEconomy.IncomeBuildingCount, Is.EqualTo(0),
                "the death tick removes the destroyed Drop Zone");
        }

        // ------------------------------------------------------------------
        // DEFECT — harvester / hacker / legacy zero-blueprint registrations
        // ------------------------------------------------------------------

        [Test]
        public void Harvester_Killed_UnregisteredInDeathTick_DockSurvives()
        {
            var server = CreateServer();
            var harvester = server.SpawnUnitWithEntity(
                new EntityId(710), PlayerOne, new CombatStats(400, 1, 0, 1),
                new WorldPointMm(5_000, 0), 500, false, UnitKinds.Harvester, 109);
            Assert.That(
                server.Economy.TryRegisterHarvester(710, PlayerOne, new WorldPointMm(5_000, 0), 500, 1_000, out _),
                Is.True);
            Assert.That(server.TryRegisterSupplyDock(8_000, new WorldPointMm(6_000, 0), 5_000, out _), Is.True);
            Assert.That(server.Economy.HarvesterCount, Is.EqualTo(1));
            Assert.That(server.Economy.DockCount, Is.EqualTo(1));

            var attacker = SpawnAttacker(server, new WorldPointMm(7_000, 0));
            KillInCombat(server, attacker, harvester);

            Assert.That(server.Economy.HarvesterCount, Is.EqualTo(0),
                "the death tick unregisters the destroyed harvester");
            Assert.That(server.Economy.DockCount, Is.EqualTo(1),
                "the independent dock is a world object and survives");
        }

        [Test]
        public void Hacker_Killed_UnregisteredInDeathTick()
        {
            var server = CreateServer();
            var hacker = server.SpawnUnitWithEntity(
                new EntityId(720), PlayerOne, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(0, 0), 500, false, UnitKinds.Hacker, 219);
            Assert.That(server.SecondaryEconomy.TryRegisterHacker(720, PlayerOne, out _), Is.True);
            Assert.That(server.SecondaryEconomy.HackerCount, Is.EqualTo(1));

            var attacker = SpawnAttacker(server, new WorldPointMm(2_000, 0));
            KillInCombat(server, attacker, hacker);

            Assert.That(server.SecondaryEconomy.HackerCount, Is.EqualTo(0),
                "the death tick unregisters the destroyed hacker");
            server.ExecuteTicks(5);
            Assert.That(server.SecondaryEconomy.HackerCount, Is.EqualTo(0));
        }

        [Test]
        public void LegacyZeroBlueprintBuilding_Killed_DirectRegistrationsReleased()
        {
            var server = CreateServer();
            // A legacy building outside the catalog: zero blueprint id, direct
            // registrations in power, production and placement.
            var building = server.SpawnUnitWithEntity(
                new EntityId(700), PlayerOne, new CombatStats(1_000, 1, 0, 1),
                new WorldPointMm(0, 0), 500, false, UnitKinds.BaseStructure, blueprintId: 0);
            Assert.That(
                server.PowerLedger.RegisterBuilding(PlayerOne, 700, 8, isComplete: true),
                Is.EqualTo(PowerLedgerRejection.None));
            Assert.That(server.Production.TryRegisterBuilding(700, PlayerOne, new WorldPointMm(0, 0)), Is.True);
            Assert.That(
                server.Placement.TryRegister(700, new WorldPointMm(0, 0), new BuildingFootprint(2_000, 2_000), out _),
                Is.True);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(8));

            var attacker = SpawnAttacker(server, new WorldPointMm(2_000, 0));
            KillInCombat(server, attacker, building);

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(0),
                "the cleanup keys on registrations, not on blueprint id or kind");
            Assert.That(server.Production.TryGetBuildingState(700, out _), Is.False);
            Assert.That(server.Placement.Count, Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // DEFECT — simultaneous deaths, swap-and-pop, living neighbor
        // ------------------------------------------------------------------

        [Test]
        public void SimultaneousDeaths_SwapAndPop_LivingNeighborIntact_NoDoubleCleanup()
        {
            var server = CreateServer(credits: 100_000);
            var reactorA = CompleteLegacyBuilding(server, PlayerOne, 900, 111, new WorldPointMm(0, 0));
            var reactorB = CompleteLegacyBuilding(server, PlayerOne, 910, 111, new WorldPointMm(5_000, 0));
            var reactorC = CompleteLegacyBuilding(server, PlayerOne, 920, 111, new WorldPointMm(10_000, 0));
            var neighbor = CompleteLegacyBuilding(
                server, PlayerOne, 930, 114, new WorldPointMm(20_000, 0), isProduction: true);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(24));
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(2));
            Assert.That(server.Placement.Count, Is.EqualTo(4));
            Assert.That(server.Production.Count, Is.EqualTo(1));
            int creditsBefore = server.Economy.GetCredits(PlayerOne);

            // Three real shots in ONE tick; the neighbor is never targeted.
            // Each shooter stands 19 000 mm south of its target — outside the
            // 18 000 mm auto-acquire radius of every living unit afterwards.
            var attackerA = SpawnAttacker(server, new WorldPointMm(0, -19_000));
            var attackerB = SpawnAttacker(server, new WorldPointMm(5_000, -19_000));
            var attackerC = SpawnAttacker(server, new WorldPointMm(10_000, -19_000));
            ulong killTick = server.CurrentTick + 1;
            Assert.That(
                server.TryEnqueueAttack(Header(PlayerTwo, 1, killTick, GameCommandType.Attack),
                    new[] { attackerA }, reactorA),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryEnqueueAttack(Header(PlayerTwo, 2, killTick, GameCommandType.Attack),
                    new[] { attackerB }, reactorB),
                Is.EqualTo(MatchCommandRejection.None));
            KillInCombat(server, attackerC, reactorC, seq: 3);

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(0),
                "all three generators release their power in the death tick");
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(2),
                "the living neighbor keeps its consumption");
            Assert.That(server.Placement.Count, Is.EqualTo(1),
                "swap-and-pop must not skip or double-remove records");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(20_000, 0)), Is.True);
            Assert.That(server.Production.Count, Is.EqualTo(1));
            Assert.That(server.TryGetUnit(neighbor, out var alive) && alive.CurrentHealth > 0, Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "destroyed buildings refund nobody");

            // Repeated ticks over the processed corpses: state stays identical.
            server.ExecuteTicks(5);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Produced, Is.EqualTo(0));
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).Consumed, Is.EqualTo(2));
            Assert.That(server.Placement.Count, Is.EqualTo(1));
            Assert.That(server.Production.Count, Is.EqualTo(1));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
        }

        // ------------------------------------------------------------------
        // PROTECTIVE — 1B refund/refusal contracts and world objects
        // ------------------------------------------------------------------

        [Test]
        public void LiveFrameCancel_FullRefundExactlyOnce_AcrossSubsequentTicks()
        {
            var server = CreateServer();
            var dozer = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build),
                    dozer, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));

            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel), frame, -1),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(10_000),
                "a live frame cancels with the full refund");
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.TryGetUnit(frame, out var corpse) && corpse.CurrentHealth == 0, Is.True);

            // The death sweep passes over the cancelled corpse on later ticks —
            // it must never refund a second time.
            server.ExecuteTicks(5);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(10_000),
                "the refund lands exactly once, including subsequent tick passes");
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.Placement.Count, Is.EqualTo(0));
        }

        [Test]
        public void IndependentDockAndDerrick_SurviveUnitDeaths()
        {
            var server = CreateServer();
            Assert.That(server.TryRegisterSupplyDock(8_000, new WorldPointMm(6_000, 0), 5_000, out _), Is.True);
            Assert.That(server.TryRegisterOilDerrick(8_100, new WorldPointMm(8_000, 0), out _), Is.True);
            var victim = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(0, 0), 500);

            var attacker = SpawnAttacker(server, new WorldPointMm(2_000, 0));
            KillInCombat(server, attacker, victim);

            Assert.That(server.Economy.DockCount, Is.EqualTo(1), "the dock has no roster unit and survives");
            Assert.That(server.SecondaryEconomy.DerrickCount, Is.EqualTo(1),
                "the derrick has no roster unit and survives");
            Assert.That(server.Economy.TryGetDockState(8_000, out var dock), Is.True,
                "the dock reserve is untouched");
            Assert.That(dock.RemainingDollars, Is.EqualTo(5_000));
            server.ExecuteTicks(5);
            Assert.That(server.Economy.DockCount, Is.EqualTo(1));
            Assert.That(server.SecondaryEconomy.DerrickCount, Is.EqualTo(1));
        }

        [Test]
        public void DerrickIdCollidingWithRosterUnit_SurvivesTheUnitDeath()
        {
            var server = CreateServer();
            // A derrick booked under an id that later becomes a roster unit:
            // the cleanup must not treat the world object as the dead unit.
            Assert.That(server.TryRegisterOilDerrick(750, new WorldPointMm(8_000, 0), out _), Is.True);
            var unit = server.SpawnUnitWithEntity(
                new EntityId(750), PlayerOne, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(0, 0), 500);

            var attacker = SpawnAttacker(server, new WorldPointMm(2_000, 0));
            KillInCombat(server, attacker, unit);

            Assert.That(server.SecondaryEconomy.DerrickCount, Is.EqualTo(1),
                "the independent derrick survives even under a colliding id");
            Assert.That(server.SecondaryEconomy.TryGetDerrickState(750, out _), Is.True);
        }

        // ------------------------------------------------------------------
        // Codex 2A review P1 — independent SupplyDock under a colliding id
        // ------------------------------------------------------------------

        [Test]
        public void SupplyDockIdCollidingWithRosterUnit_SurvivesTheUnitDeath()
        {
            var server = CreateServer();
            // A dock booked under an id that later becomes a roster unit: the
            // cleanup must not treat the world object as the dead unit.
            Assert.That(server.TryRegisterSupplyDock(750, new WorldPointMm(6_000, 0), 5_000, out _), Is.True);
            var unit = server.SpawnUnitWithEntity(
                new EntityId(750), PlayerOne, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(0, 0), 500);
            Assert.That(server.Economy.DockCount, Is.EqualTo(1));
            Assert.That(server.Economy.TryGetDockState(750, out var booked), Is.True);
            Assert.That(booked.RemainingDollars, Is.EqualTo(5_000));

            var attacker = SpawnAttacker(server, new WorldPointMm(0, -19_000));
            KillInCombat(server, attacker, unit);

            // In the death tick itself: registration and reserve intact.
            Assert.That(server.Economy.DockCount, Is.EqualTo(1),
                "the independent dock survives the colliding unit's death");
            Assert.That(server.Economy.TryGetDockState(750, out var after), Is.True);
            Assert.That(after.RemainingDollars, Is.EqualTo(5_000), "the reserve is untouched");

            // And on subsequent ticks.
            server.ExecuteTicks(5);
            Assert.That(server.Economy.DockCount, Is.EqualTo(1));
            Assert.That(server.Economy.TryGetDockState(750, out var later), Is.True);
            Assert.That(later.RemainingDollars, Is.EqualTo(5_000));
        }

        [Test]
        public void SupplyDockIdCollidingWithLastUnit_SurvivesTerminalDeath()
        {
            var server = new MatchServer();
            server.Economy.SetCredits(PlayerOne, 10_000);
            server.Economy.SetCredits(PlayerTwo, 10_000);
            Assert.That(server.TryRegisterSupplyDock(750, new WorldPointMm(6_000, 0), 5_000, out _), Is.True);
            // P1's ONLY unit carries the colliding id; P2 keeps a far passive.
            var last = server.SpawnUnitWithEntity(
                new EntityId(750), PlayerOne, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(0, 0), 500);
            server.SpawnUnit(PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(150_000, 0), 500);

            var attacker = SpawnAttacker(server, new WorldPointMm(0, -19_000));
            KillInCombat(server, attacker, last);

            Assert.That(server.Outcome.IsTerminal, Is.True,
                "the last unit of a side died — the match resolves terminal");
            Assert.That(server.Economy.DockCount, Is.EqualTo(1),
                "the terminal death tick must not remove the independent dock");
            Assert.That(server.Economy.TryGetDockState(750, out var after), Is.True);
            Assert.That(after.RemainingDollars, Is.EqualTo(5_000));

            // The next tick early-exits (terminal) — the dock stays intact.
            server.ExecuteTicks(1);
            Assert.That(server.Economy.DockCount, Is.EqualTo(1));
            Assert.That(server.Economy.TryGetDockState(750, out var later), Is.True);
            Assert.That(later.RemainingDollars, Is.EqualTo(5_000));
        }

        // ------------------------------------------------------------------
        // Codex 2A review P2 — the tick-entry sweep pass is load-bearing
        // ------------------------------------------------------------------

        /// <summary>
        /// Isolated test preparation (Codex 2A review P2): destroys a frame
        /// BETWEEN ticks — outside ResolveCombat — so the post-combat sweep
        /// never sees this death and only the tick-entry sweep can release the
        /// registrations before deferred commands run. Reflection into the
        /// private roster record is deliberate: the public API has no
        /// between-tick damage path and the review forbids adding one. The
        /// runtime is untouched; this helper lives only in the test.
        /// </summary>
        private static void KillFrameBetweenTicks(MatchServer server, EntityId frame)
        {
            var unitsField = typeof(MatchServer).GetField(
                "_units", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(unitsField, Is.Not.Null, "the private roster field must exist");
            var units = (System.Collections.IDictionary)unitsField.GetValue(server);
            var record = units[frame];
            Assert.That(record, Is.Not.Null, "the frame must be in the roster");
            var combatField = record.GetType().GetField("Combat");
            var combat = (CombatantState)combatField.GetValue(record);
            combat.ApplyDamage(combat.CurrentHealth);
        }

        [Test]
        public void EntrySweep_CleansFrameKilledBetweenTicks_DeferredBuildTakesCell()
        {
            var server = CreateServer();
            var dozerOne = SpawnDozer(server, 900, new WorldPointMm(250, 250));
            var dozerTwo = SpawnDozer(server, 950, new WorldPointMm(250, -5_000));

            // A live registered frame with its assigned builder at cell (0,0).
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build),
                    dozerOne, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(server.Construction.TryGetBuilderActivity(dozerOne.Value, out _), Is.True,
                "the builder is assigned to the live frame");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));

            // A replacement Build on the SAME cell, scheduled for the next tick.
            ulong buildTick = server.CurrentTick + 1;
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, buildTick, GameCommandType.Build),
                    dozerTwo, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt validates static geometry only (1B)");

            // The frame dies BETWEEN ticks: no sweep has run yet, the site is
            // still registered. Only the tick-entry pass can free the cell
            // before the deferred Build executes.
            KillFrameBetweenTicks(server, frame);
            Assert.That(server.TryGetUnit(frame, out var dead) && dead.CurrentHealth == 0, Is.True);
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "between ticks the dead site is still registered");

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks(1);
            server.SetExecutionObserver(null);

            Assert.That(observer.TryFind(2, out var buildResult), Is.True);
            Assert.That(buildResult.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "the entry sweep must clean the dead frame BEFORE the deferred Build executes");
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            ulong newFrameId = server.Construction.GetAt(0).BuildingEntityId;
            Assert.That(newFrameId, Is.Not.EqualTo(frame.Value), "a fresh frame owns a fresh id");
            Assert.That(server.Construction.GetAt(0).Center, Is.EqualTo(new WorldPointMm(250, 250)));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_000),
                "the destroyed frame never refunds; the replacement debits exactly once");
            Assert.That(server.Construction.TryGetBuilderActivity(dozerTwo.Value, out _), Is.True,
                "the replacement builder is assigned to the new frame");
            Assert.That(server.Construction.TryGetBuilderActivity(dozerOne.Value, out _), Is.False,
                "the old frame's builder is released by the cleanup");
            Assert.That(server.TryGetUnit(frame, out var corpse) && corpse.CurrentHealth == 0, Is.True,
                "the old corpse stays in the roster");

            // The new frame keeps its registration on subsequent ticks.
            server.ExecuteTicks(5);
            Assert.That(server.Construction.TryGet(newFrameId, out _), Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_000));
        }
    }
}