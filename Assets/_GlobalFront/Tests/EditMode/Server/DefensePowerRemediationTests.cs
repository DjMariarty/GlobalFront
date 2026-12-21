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
    /// Audit finding 06 (P1), subpackage 1C: a completed armed Defense structure
    /// owns its auto-acquire by default, but a power-dependent one fires only
    /// while the owner's PowerLedger reports the Defense consumer powered. The
    /// gate is re-read immediately before combat because construction and
    /// production completions can flip the grid inside the same tick. Unfinished
    /// frames never fire (manually or automatically); zero-consumption defense
    /// ignores the blackout; cooldowns survive a power cycle; an unpowered
    /// structure stays in the combat set (takes damage, counts for the outcome).
    ///
    /// Every scenario runs through the existing public server API — the suite
    /// compiles and reproduces the defect on the unmodified base.
    /// </summary>
    [TestFixture]
    public sealed class DefensePowerRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        /// <summary>The USA Patriot: T=300, range 12 000, cooldown 60, consumes 1.</summary>
        private const ushort Patriot = 116;

        /// <summary>The USA Firebase: zero consumption, range 10 000, cooldown 20.</summary>
        private const ushort Firebase = 117;

        /// <summary>The GLA Stinger Site: zero consumption, range 100 mm.</summary>
        private const ushort StingerSite = 317;

        private static BlueprintDefinition Def(ushort blueprintId)
        {
            Assert.That(
                Catalog.TryGet(new BlueprintId(blueprintId), out var definition), Is.True,
                $"scenario setup: blueprint {blueprintId} must resolve");
            return definition;
        }

        private static BuildingFootprint Footprint(BlueprintDefinition definition) =>
            new BuildingFootprint(
                definition.FootprintWidthCells * BuildingFootprint.SnapStepMm,
                definition.FootprintHeightCells * BuildingFootprint.SnapStepMm);

        /// <summary>
        /// A passive enemy: positive damage but zero weapon range, so it can
        /// never shoot back, and no auto-acquire. High health survives every
        /// shot the scenario lands.
        /// </summary>
        private static EntityId SpawnPassiveEnemy(MatchServer server, WorldPointMm position) =>
            server.SpawnUnit(
                PlayerTwo, new CombatStats(1_000_000, 1, 0, 1), position, 500,
                autoAcquire: false);

        private static int EnemyHealth(MatchServer server, EntityId enemy)
        {
            Assert.That(server.TryGetUnit(enemy, out var snapshot), Is.True);
            return snapshot.CurrentHealth;
        }

        /// <summary>
        /// Starts a catalog defense frame the direct way and completes it in one
        /// tick with an in-radius dozer (the legacy 1000‰ explicit work rate —
        /// the public TryStartBuilding contract keeps that semantics). The
        /// ledger receives the frame's power delta on completion.
        /// </summary>
        private static EntityId SpawnCompletedDefense(
            MatchServer server, ulong entityId, ushort blueprintId, WorldPointMm center)
        {
            var definition = Def(blueprintId);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, entityId, center, Footprint(definition),
                    ConstructionMethod.DozerWorker, 1000, definition.Cost,
                    definition.PowerProduction - definition.PowerConsumption,
                    false, null, UnitKinds.BaseStructure, blueprintId,
                    out var rejection),
                Is.True, $"defense start must succeed: {rejection}");

            var dozer = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), center, 500,
                autoAcquire: false, UnitKinds.Tank, blueprintId: 174);
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, entityId),
                Is.EqualTo(BuilderAssignmentRejection.None));

            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGet(entityId, out _), Is.False,
                "the 1000‰ explicit rate completes the frame in one tick");
            Assert.That(server.TryGetUnit(new EntityId(entityId), out var completed), Is.True);
            Assert.That(completed.CurrentHealth, Is.EqualTo(definition.Stats.MaximumHealth),
                "the completed defense owns its catalog health");
            return new EntityId(entityId);
        }

        /// <summary>A synthetic completed generator (+delta) straight in the ledger.</summary>
        private static void RegisterGenerator(MatchServer server, ulong entityId, int delta) =>
            Assert.That(
                server.PowerLedger.RegisterBuilding(PlayerOne, entityId, delta, isComplete: true),
                Is.EqualTo(PowerLedgerRejection.None));

        /// <summary>A synthetic completed consumer (-delta) straight in the ledger.</summary>
        private static void RegisterConsumer(MatchServer server, ulong entityId, int delta) =>
            Assert.That(
                server.PowerLedger.RegisterBuilding(PlayerOne, entityId, -delta, isComplete: true),
                Is.EqualTo(PowerLedgerRejection.None));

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
                    autoAcquire: false, UnitKinds.Tank, blueprintId: 174),
                Is.EqualTo(entity));
            return entity;
        }

        // ------------------------------------------------------------------
        // 1 — catalog classification (data, not hard-coded runtime lists)
        // ------------------------------------------------------------------

        [Test]
        public void Catalog_DefenseRows_ClassifyByPowerConsumption()
        {
            var ids = new ushort[Catalog.Count];
            int count = Catalog.CopyBlueprintIds(ids);

            var consumers = new List<ushort>();
            var selfPowered = new List<ushort>();
            for (int i = 0; i < count; i++)
            {
                var definition = Def(ids[i]);
                if (definition.Category != BlueprintCategory.Defense)
                {
                    continue;
                }

                Assert.That(definition.Stats.Damage, Is.GreaterThan(0),
                    $"defense {ids[i]} must carry a positive Damage stat");
                if (definition.PowerConsumption > 0)
                {
                    consumers.Add(ids[i]);
                }
                else
                {
                    selfPowered.Add(ids[i]);
                }
            }

            Assert.That(consumers, Is.EquivalentTo(new ushort[] { 116, 223, 423, 518, 523 }),
                "the power-dependent Defense rows classify by PowerConsumption > 0");
            Assert.That(selfPowered, Is.EquivalentTo(new ushort[] { 117, 217, 218, 316, 317, 419, 519 }),
                "the zero-consumption Defense rows never consult the power gate");
            Assert.That(consumers.Count + selfPowered.Count, Is.EqualTo(12),
                "the catalog carries exactly 12 Defense rows");
        }

        // ------------------------------------------------------------------
        // 2 — completed armed defense auto-acquires (built AND starting)
        // ------------------------------------------------------------------

        [Test]
        public void WireBuiltDefense_WithPower_AutoAcquiresAndDamagesEnemy()
        {
            var server = CreateUsaServer();
            // The Patriot consumes 1 — a completed generator keeps it powered.
            RegisterGenerator(server, 5000, 5);
            var dozer = SpawnUsaDozer(server, 900, new WorldPointMm(250, -5_000));
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_250, 250));

            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, 1, 1, GameCommandType.Build),
                    dozer, new BlueprintId(Patriot), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));

            int completedTick = -1;
            for (int tick = 1; tick <= 1000; tick++)
            {
                server.TickOnce();
                if (server.Construction.Count == 0)
                {
                    completedTick = tick;
                    break;
                }
            }
            Assert.That(completedTick, Is.GreaterThan(0), "the wire-built Patriot must complete");

            var healthBefore = EnemyHealth(server, enemy);
            server.ExecuteTicks(70);

            Assert.That(EnemyHealth(server, enemy), Is.LessThan(healthBefore),
                "a completed powered Patriot damages a passive enemy at 4 000 mm on its own");
            var defense = FindUnitByBlueprint(server, Patriot);
            Assert.That(defense.AutoAcquireEnemies, Is.True,
                "completed armed defense owns auto-acquire by default");
            Assert.That(defense.AttackTarget, Is.EqualTo(enemy),
                "the defense holds the enemy it acquired");
        }

        [Test]
        public void StartingDefense_InitializeMatch_WithPower_AutoAcquires()
        {
            var server = new MatchServer();
            var specs = new[]
            {
                new UnitSpawnSpec(
                    PlayerOne, new WorldPointMm(0, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: Patriot),
                new UnitSpawnSpec(
                    PlayerOne, new WorldPointMm(20_000, 0), 0, false,
                    UnitKinds.BaseStructure, blueprintId: 111),
                new UnitSpawnSpec(
                    PlayerTwo, new WorldPointMm(4_000, 0), 500, false, UnitKinds.Tank),
            };
            var entities = server.InitializeMatch(
                new MatchConfig(new CombatStats(1_000_000, 1, 0, 1), specs));

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.False,
                "the starting reactor (+8) powers the Patriot (-1)");

            var healthBefore = EnemyHealth(server, entities[2]);
            server.ExecuteTicks(2);

            Assert.That(EnemyHealth(server, entities[2]), Is.LessThan(healthBefore),
                "a starting defense spawned through InitializeMatch fires on its own");
            Assert.That(server.TryGetUnit(entities[0], out var defense), Is.True);
            Assert.That(defense.AutoAcquireEnemies, Is.True,
                "the readiness policy applies to InitializeMatch defense too");
        }

        [Test]
        public void NonDefenseCategories_NeverGainAutoAcquire()
        {
            var server = new MatchServer();
            // Superweapon 118 (damage 500, range 20 000, consumes 10) with a
            // generous grid, and a plain Building (113 barracks).
            RegisterGenerator(server, 5000, 50);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var superweapon = SpawnCompletedDefense(server, 900, 118, new WorldPointMm(0, 0));
            var barracks = SpawnCompletedDefense(server, 910, 113, new WorldPointMm(20_000, 0));

            var healthBefore = EnemyHealth(server, enemy);
            server.ExecuteTicks(100);

            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthBefore),
                "neither the Superweapon nor the Building category auto-fires");
            Assert.That(server.TryGetUnit(superweapon, out var sw), Is.True);
            Assert.That(sw.AutoAcquireEnemies, Is.False,
                "the readiness policy must not enable auto-acquire for Superweapon");
            Assert.That(sw.AttackTarget.IsValid, Is.False);
            Assert.That(server.TryGetUnit(barracks, out var bb), Is.True);
            Assert.That(bb.AutoAcquireEnemies, Is.False);
        }

        // ------------------------------------------------------------------
        // 3 — unfinished frames never fire (manual or automatic)
        // ------------------------------------------------------------------

        [Test]
        public void DefenseFrame_WithoutCommand_DoesNotFire()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 5);
            var definition = Def(Patriot);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(0, 0), Footprint(definition),
                    ConstructionMethod.DozerWorker, 1, definition.Cost, -1,
                    false, null, UnitKinds.BaseStructure, Patriot, out _),
                Is.True);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));

            var healthBefore = EnemyHealth(server, enemy);
            server.ExecuteTicks(100);

            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthBefore),
                "an unfinished frame never fires on its own");
            Assert.That(server.TryGetUnit(new EntityId(900), out var frame), Is.True);
            Assert.That(frame.AutoAcquireEnemies, Is.False);
            Assert.That(frame.AttackTarget.IsValid, Is.False);
            Assert.That(frame.CurrentHealth, Is.EqualTo(500), "still the placeholder frame");
        }

        [Test]
        public void DefenseFrame_ManualAttack_DoesNotFire_MixedOrderKeepsOthers()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 5);
            var definition = Def(Patriot);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(0, 0), Footprint(definition),
                    ConstructionMethod.DozerWorker, 1, definition.Cost, -1,
                    false, null, UnitKinds.BaseStructure, Patriot, out _),
                Is.True);

            var tank = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 25, 12_000, 10),
                new WorldPointMm(2_000, 0), 500, autoAcquire: false);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));

            // Mixed order: the frame and the tank attack the same target.
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { new EntityId(900), tank }, enemy),
                Is.EqualTo(MatchCommandRejection.None));

            var healthBefore = EnemyHealth(server, enemy);
            server.ExecuteTicks(1);

            Assert.That(EnemyHealth(server, enemy), Is.LessThan(healthBefore),
                "the tank half of the mixed order still fires");
            Assert.That(server.TryGetUnit(new EntityId(900), out var frame), Is.True);
            Assert.That(frame.AttackTarget.IsValid, Is.False,
                "the unfinished frame must not receive a manual target");
            Assert.That(frame.AutoAcquireEnemies, Is.False,
                "the unfinished frame must not gain auto-acquire from a manual Attack");

            server.ExecuteTicks(60);
            Assert.That(server.TryGetUnit(new EntityId(900), out var later), Is.True);
            Assert.That(later.AttackTarget.IsValid, Is.False);
            Assert.That(later.AutoAcquireEnemies, Is.False);
        }

        // ------------------------------------------------------------------
        // 4 — LowPower: no auto-acquire, manual target cleared, held target dropped
        // ------------------------------------------------------------------

        [Test]
        public void LowPower_Defense_DoesNotAutoAcquire_PoweredControlFires()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 1);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));

            // Powered control: NetPower = 0 is NOT LowPower.
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.False);
            var healthBefore = EnemyHealth(server, enemy);
            server.ExecuteTicks(2);
            Assert.That(EnemyHealth(server, enemy), Is.LessThan(healthBefore),
                "powered control: the defense fires");

            // Real deficit: an extra completed consumer pushes NetPower below 0.
            RegisterConsumer(server, 5001, 5);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.True);

            var healthAtBlackout = EnemyHealth(server, enemy);
            server.ExecuteTicks(120);
            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthAtBlackout),
                "two full cooldowns pass without a single shot under LowPower");
            Assert.That(server.TryGetUnit(defense, out var snapshot), Is.True);
            Assert.That(snapshot.AttackTarget.IsValid, Is.False,
                "the blackout clears the previously acquired target");
            Assert.That(snapshot.AutoAcquireEnemies, Is.True,
                "the capability is suspended, not permanently disabled");
        }

        [Test]
        public void LowPower_ManualAttack_TargetCleared_NoShot()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 1);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));
            RegisterConsumer(server, 5001, 5);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.True);

            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { defense }, enemy),
                Is.EqualTo(MatchCommandRejection.None),
                "the order itself is legal — the target is alive and hostile");

            var healthBefore = EnemyHealth(server, enemy);
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(defense, out var after), Is.True);
            Assert.That(after.AttackTarget.IsValid, Is.False,
                "a manual target issued under LowPower is cleared at execution");
            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthBefore),
                "the freshly issued manual target never resolves into a shot");

            server.ExecuteTicks(60);
            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthBefore));
        }

        [Test]
        public void DisabledDefense_StillTakesDamage_AndCountsForOutcome()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 1);
            // A far passive enemy keeps the match alive through the completion
            // tick; the actual attacker spawns after the defense is complete.
            SpawnPassiveEnemy(server, new WorldPointMm(100_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));
            RegisterConsumer(server, 5001, 5);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.True);

            // The enemy attacker stands in range of the disabled defense.
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 50, 12_000, 10),
                new WorldPointMm(4_000, 0), 500, autoAcquire: true);

            var healthBefore = EnemyHealth(server, defense);
            server.ExecuteTicks(15);
            Assert.That(EnemyHealth(server, defense), Is.LessThan(healthBefore),
                "an unpowered defense stays in the combat set and takes damage");

            server.ExecuteTicks(300);
            Assert.That(server.TryGetUnit(defense, out var dead), Is.True);
            Assert.That(dead.CurrentHealth, Is.EqualTo(0), "the enemy destroys the disabled defense");
            Assert.That(server.Outcome.IsTerminal, Is.True,
                "the disabled defense counted for the match outcome");
            Assert.That(server.Outcome.Kind, Is.EqualTo(BattleOutcomeKind.Victory));
        }

        // ------------------------------------------------------------------
        // 5 — power flips INSIDE the tick (construction completes after acquisition)
        // ------------------------------------------------------------------

        /// <summary>
        /// Shared rig: a completed Patriot (consumes 1) on a +1 generator
        /// (NetPower = 0), an enemy at 4 000 mm, and a War Factory frame
        /// (consumes 2) that completes on the measured tick. The defense fires
        /// at tick 2 (cooldown 60 → next shot due at tick 62); the measured
        /// tick is 62, so cooldown alone cannot explain a missing shot.
        /// </summary>
        private static void SetupMidTickRig(
            MatchServer server, out EntityId defense, out EntityId enemy, out EntityId factoryFrame)
        {
            RegisterGenerator(server, 5000, 1);
            enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));

            // Ticks 2..61: the defense acquires (tick 2) and fires once (tick 2).
            server.ExecuteTicks(60);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).NetPower, Is.EqualTo(0));

            // The factory frame completes on the NEXT tick (explicit 1000‰).
            var factoryDef = Def(114);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 910, new WorldPointMm(20_000, 0), Footprint(factoryDef),
                    ConstructionMethod.DozerWorker, 1000, factoryDef.Cost,
                    factoryDef.PowerProduction - factoryDef.PowerConsumption,
                    true, null, UnitKinds.BaseStructure, 114, out _),
                Is.True);
            var dozer = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(20_000, 0), 500,
                autoAcquire: false, UnitKinds.Tank, blueprintId: 174);
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, 910),
                Is.EqualTo(BuilderAssignmentRejection.None));
            factoryFrame = new EntityId(910);
        }

        [Test]
        public void MidTickPowerLoss_ManualTarget_NoShot()
        {
            var server = new MatchServer();
            SetupMidTickRig(server, out var defense, out var enemy, out _);

            // Manual target issued exactly on the measured tick (62).
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { defense }, enemy),
                Is.EqualTo(MatchCommandRejection.None));

            var healthBefore = EnemyHealth(server, enemy);
            server.TickOnce(); // tick 62: the factory completes -> LowPower before combat

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.True,
                "the factory completion flipped the grid inside this tick");
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the factory completed");
            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthBefore),
                "the defense must not fire on the tick the grid went dark");
            Assert.That(server.TryGetUnit(defense, out var snapshot), Is.True);
            Assert.That(snapshot.AttackTarget.IsValid, Is.False,
                "the pre-combat power recheck cleared the manual target");
        }

        [Test]
        public void MidTickPowerLoss_AutoTarget_NoShot()
        {
            var server = new MatchServer();
            SetupMidTickRig(server, out var defense, out var enemy, out _);

            // The defense already holds its auto-acquired target (since tick 2).
            Assert.That(server.TryGetUnit(defense, out var primed), Is.True);
            Assert.That(primed.AttackTarget, Is.EqualTo(enemy),
                "scenario sanity: the auto-acquired target is held before the measured tick");

            var healthBefore = EnemyHealth(server, enemy);
            server.TickOnce(); // tick 62

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.True);
            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthBefore),
                "the auto-acquired target must not resolve into a shot after the mid-tick blackout");
            Assert.That(server.TryGetUnit(defense, out var snapshot), Is.True);
            Assert.That(snapshot.AttackTarget.IsValid, Is.False);
        }

        [Test]
        public void MidTickControl_StillPowered_ManualTarget_Shots()
        {
            var server = new MatchServer();
            SetupMidTickRig(server, out var defense, out var enemy, out var factoryFrame);

            // Freeze the factory (no builder contribution): the grid stays at 0.
            Assert.That(server.Construction.UnassignBuilder(
                GetAssignedBuilder(server, factoryFrame)), Is.True);

            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { defense }, enemy),
                Is.EqualTo(MatchCommandRejection.None));

            var healthBefore = EnemyHealth(server, enemy);
            server.TickOnce(); // tick 62, still powered

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.False);
            Assert.That(EnemyHealth(server, enemy), Is.LessThan(healthBefore),
                "powered control: the same manual target DOES fire on tick 62 — " +
                "the missing shot in the blackout variant is the power gate, not the cooldown");
        }

        [Test]
        public void MidTickControl_StillPowered_AutoTarget_Shots()
        {
            var server = new MatchServer();
            SetupMidTickRig(server, out var defense, out var enemy, out var factoryFrame);
            Assert.That(server.Construction.UnassignBuilder(
                GetAssignedBuilder(server, factoryFrame)), Is.True);

            var healthBefore = EnemyHealth(server, enemy);
            server.TickOnce(); // tick 62, still powered, auto target held

            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.False);
            Assert.That(EnemyHealth(server, enemy), Is.LessThan(healthBefore),
                "powered control: the held auto target fires on tick 62");
        }

        private static ulong GetAssignedBuilder(MatchServer server, EntityId site)
        {
            Span<ulong> scratch = stackalloc ulong[BuilderFsm.MaxBuilders];
            int copied = server.Construction.CopyBuildersForSite(site.Value, scratch);
            Assert.That(copied, Is.EqualTo(1), "scenario sanity: one builder assigned");
            return scratch[0];
        }

        // ------------------------------------------------------------------
        // 6 — restoration: dozer-built generator, cooldown preserved, 117 unaffected
        // ------------------------------------------------------------------

        [Test]
        public void PowerRestored_GeneratorBuiltByDozerUnderLowPower_AutoAcquireResumes()
        {
            var server = CreateUsaServer();
            RegisterGenerator(server, 5000, 1);
            var patriotEnemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var firebaseEnemy = SpawnPassiveEnemy(server, new WorldPointMm(104_000, 0));
            var patriot = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));
            var firebase = SpawnCompletedDefense(server, 910, Firebase, new WorldPointMm(100_000, 0));

            // The Patriot fired on tick 2; this tick the Firebase fires too.
            server.ExecuteTicks(1);
            var patriotHpAfterFirstShot = EnemyHealth(server, patriotEnemy);
            var firebaseHpAfterFirstShot = EnemyHealth(server, firebaseEnemy);
            Assert.That(patriotHpAfterFirstShot, Is.LessThan(1_000_000));
            Assert.That(firebaseHpAfterFirstShot, Is.LessThan(1_000_000));

            // Real deficit for the owner: the Patriot goes dark, the Firebase does not.
            RegisterConsumer(server, 5001, 5);
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.True);

            // Build the reactor (111, +8) through the WIRE while blacked out —
            // the dozer builds regardless of the grid.
            var dozer = SpawnUsaDozer(server, 950, new WorldPointMm(20_250, -5_000));
            Assert.That(
                server.TryOrderBuild(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build),
                    dozer, new BlueprintId(111), 40, 0),
                Is.EqualTo(MatchCommandRejection.None));

            int restoredTick = -1;
            var patriotHpAtBlackout = EnemyHealth(server, patriotEnemy);
            var firebaseHpAtBlackout = EnemyHealth(server, firebaseEnemy);
            for (int tick = 0; tick < 1000; tick++)
            {
                server.TickOnce();
                if (!server.PowerLedger.GetPowerState(PlayerOne).IsLowPower)
                {
                    restoredTick = (int)server.CurrentTick;
                    break;
                }
                Assert.That(EnemyHealth(server, patriotEnemy), Is.EqualTo(patriotHpAtBlackout),
                    "the power-dependent Patriot stays silent for the whole blackout");
            }
            Assert.That(restoredTick, Is.GreaterThan(0),
                "the dozer-built reactor must lift the blackout (DozerWorker ignores LowPower)");
            Assert.That(EnemyHealth(server, firebaseEnemy), Is.LessThan(firebaseHpAtBlackout),
                "the zero-consumption Firebase (117) kept firing through the real deficit");

            // The Patriot re-acquires and damages its enemy again.
            var patriotHpBeforeResume = EnemyHealth(server, patriotEnemy);
            server.ExecuteTicks(70);
            Assert.That(EnemyHealth(server, patriotEnemy), Is.LessThan(patriotHpBeforeResume),
                "auto-acquire resumes after restoration");
            Assert.That(server.TryGetUnit(patriot, out var snapshot), Is.True);
            Assert.That(snapshot.AutoAcquireEnemies, Is.True);
        }

        [Test]
        public void PowerCycle_DoesNotResetCooldown()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 1);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));

            // Tick 2: first shot. Cooldown 60 -> next shot due at tick 62.
            server.ExecuteTicks(1);
            var healthAfterFirstShot = EnemyHealth(server, enemy);
            Assert.That(healthAfterFirstShot, Is.LessThan(1_000_000), "scenario sanity: first shot landed");

            // Tick 3: blackout. Tick 4: a dozer-built +5 generator restores power
            // (one explicit-rate tick, built UNDER LowPower).
            RegisterConsumer(server, 5001, 5);
            server.ExecuteTicks(1);
            var generatorDef = Def(111);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 902, new WorldPointMm(20_000, 0), Footprint(generatorDef),
                    ConstructionMethod.DozerWorker, 1000, generatorDef.Cost,
                    generatorDef.PowerProduction - generatorDef.PowerConsumption,
                    false, null, UnitKinds.BaseStructure, 111, out _),
                Is.True);
            var dozer = server.SpawnUnit(
                PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(20_000, 0), 500,
                autoAcquire: false, UnitKinds.Tank, blueprintId: 174);
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, 902),
                Is.EqualTo(BuilderAssignmentRejection.None));
            server.ExecuteTicks(1); // tick 4: generator completes, power restored
            Assert.That(server.PowerLedger.GetPowerState(PlayerOne).IsLowPower, Is.False);

            // Ticks 5..61: powered again, target re-acquired, but the cooldown
            // from the tick-2 shot still holds — not a single early shot.
            for (int tick = 5; tick <= 61; tick++)
            {
                server.TickOnce();
                Assert.That(EnemyHealth(server, enemy), Is.EqualTo(healthAfterFirstShot),
                    $"tick {tick}: the preserved NextAttackTick (62) must block an early shot");
            }

            server.TickOnce(); // tick 62: the original cooldown expires
            Assert.That(EnemyHealth(server, enemy), Is.LessThan(healthAfterFirstShot),
                "the shot lands exactly on the original cooldown schedule");
        }

        // ------------------------------------------------------------------
        // 7 — weapon range vs the 18 000 mm search radius
        // ------------------------------------------------------------------

        [Test]
        public void UnreachableAutoTarget_DoesNotBlockReachableEnemy()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 5);
            // A sits inside the 18 000 mm search radius but outside the 12 000 mm
            // weapon range; B is reachable. The defense must damage B.
            var unreachable = SpawnPassiveEnemy(server, new WorldPointMm(15_000, 0));
            var reachable = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));

            server.ExecuteTicks(70);

            Assert.That(EnemyHealth(server, reachable), Is.LessThan(1_000_000),
                "the reachable enemy takes damage");
            Assert.That(EnemyHealth(server, unreachable), Is.EqualTo(1_000_000),
                "the out-of-weapon-range enemy is never shot");
            Assert.That(server.TryGetUnit(defense, out var snapshot), Is.True);
            Assert.That(snapshot.AttackTarget, Is.EqualTo(reachable),
                "the defense holds the reachable target, not the unreachable one");
        }

        [Test]
        public void ShortRangeDefense_317_AcquiresOnlyWithin100mm()
        {
            var server = new MatchServer();
            var far = SpawnPassiveEnemy(server, new WorldPointMm(500, 0));
            var near = SpawnPassiveEnemy(server, new WorldPointMm(50, 0));
            var defense = SpawnCompletedDefense(server, 900, StingerSite, new WorldPointMm(0, 0));

            server.ExecuteTicks(10);

            Assert.That(EnemyHealth(server, near), Is.LessThan(1_000_000),
                "the 100 mm stinger site damages the enemy at 50 mm");
            Assert.That(EnemyHealth(server, far), Is.EqualTo(1_000_000),
                "the enemy at 500 mm is outside the 100 mm weapon range");
            Assert.That(server.TryGetUnit(defense, out var snapshot), Is.True);
            Assert.That(snapshot.AttackTarget, Is.EqualTo(near));
        }

        [Test]
        public void ManualTarget_OutOfWeaponRange_KeptWhilePowered()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 5);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(15_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));

            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { defense }, enemy),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(30);

            Assert.That(server.TryGetUnit(defense, out var snapshot), Is.True);
            Assert.That(snapshot.AttackTarget, Is.EqualTo(enemy),
                "a valid manual target is NOT cleared just because it is out of weapon range");
            Assert.That(EnemyHealth(server, enemy), Is.EqualTo(1_000_000),
                "out of range means no shot, not a cleared target");

            // The enemy walks into range under its own player's Move order.
            Assert.That(
                server.TryEnqueueMove(
                    new CommandHeader(PlayerTwo, 1, server.CurrentTick + 1, GameCommandType.Move),
                    new[] { enemy }, new WorldPointMm(4_000, 0),
                    new FormationSpec(1, 2_000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(60);
            Assert.That(EnemyHealth(server, enemy), Is.LessThan(1_000_000),
                "once the manual target enters weapon range the defense fires");
        }

        [Test]
        public void Stop_OnDefense_ClearsTarget_AutoAcquireResumesNextTick()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 5);
            var enemy = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));
            server.ExecuteTicks(2);
            Assert.That(server.TryGetUnit(defense, out var primed), Is.True);
            Assert.That(primed.AttackTarget.IsValid, Is.True);

            Assert.That(
                server.TryEnqueueStop(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Stop),
                    new[] { defense }),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();

            // Stop semantics are unchanged for every unit: it clears the target
            // and movement but never disables auto-acquire. The defense therefore
            // re-acquires within the same tick (acquisition runs after commands),
            // exactly like any auto-acquire unit.
            Assert.That(server.TryGetUnit(defense, out var stopped), Is.True);
            Assert.That(stopped.HasMoveTarget, Is.False, "Stop clears movement");
            Assert.That(stopped.AutoAcquireEnemies, Is.True,
                "Stop does not disable auto-acquire — the unchanged semantics for every unit");
            Assert.That(stopped.AttackTarget.IsValid, Is.True,
                "the defense re-acquires on the Stop tick itself (commands precede acquisition)");

            server.TickOnce();
            Assert.That(server.TryGetUnit(defense, out var reacquired), Is.True);
            Assert.That(reacquired.AttackTarget.IsValid, Is.True,
                "the defense keeps operating after Stop");
        }

        [Test]
        public void AutoTarget_LeavesWeaponRange_SwitchesToReachableEnemy()
        {
            var server = new MatchServer();
            RegisterGenerator(server, 5000, 5);
            // A is the nearer enemy (acquired first); B is farther but stays in
            // weapon range. Both passive, high health.
            var enemyA = SpawnPassiveEnemy(server, new WorldPointMm(4_000, 0));
            var enemyB = SpawnPassiveEnemy(server, new WorldPointMm(8_000, 0));
            var defense = SpawnCompletedDefense(server, 900, Patriot, new WorldPointMm(0, 0));

            // Tick 2: the defense auto-acquires the nearer A and fires once.
            server.ExecuteTicks(2);
            Assert.That(server.TryGetUnit(defense, out var primed), Is.True);
            Assert.That(primed.AttackTarget, Is.EqualTo(enemyA),
                "scenario sanity: the defense first acquires the nearer enemy A");

            var healthBBefore = EnemyHealth(server, enemyB);

            // A walks out of the 12 000 mm weapon range (to 15 000 mm); B stays
            // reachable at 8 000 mm. The defense must drop the now-unreachable
            // auto target A and switch to B.
            Assert.That(
                server.TryEnqueueMove(
                    new CommandHeader(PlayerTwo, 1, server.CurrentTick + 1, GameCommandType.Move),
                    new[] { enemyA }, new WorldPointMm(15_000, 0),
                    new FormationSpec(1, 2_000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(70);

            Assert.That(server.TryGetUnit(enemyA, out var movedA), Is.True);
            Assert.That(movedA.Position.X, Is.GreaterThan(12_000),
                "scenario sanity: A left the weapon range");
            Assert.That(server.TryGetUnit(defense, out var switched), Is.True);
            Assert.That(switched.AttackTarget, Is.EqualTo(enemyB),
                "the defense switches to the reachable enemy once the auto target leaves weapon range");
            Assert.That(EnemyHealth(server, enemyB), Is.LessThan(healthBBefore),
                "the reachable enemy B takes damage after the switch");
        }

        private static ServerUnitSnapshot FindUnitByBlueprint(MatchServer server, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            Assert.That(server.CopySnapshots(snapshots), Is.EqualTo(server.UnitCount));
            for (int i = 0; i < snapshots.Length; i++)
            {
                if (snapshots[i].BlueprintId == blueprintId && snapshots[i].CurrentHealth > 0)
                {
                    return snapshots[i];
                }
            }
            Assert.Fail($"no living unit carries blueprint {blueprintId}");
            return default;
        }
    }
}