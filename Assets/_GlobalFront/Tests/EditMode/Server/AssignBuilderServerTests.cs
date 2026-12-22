using System.Collections;
using System.Reflection;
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
    /// Audit finding 09 (P1), subpackage 2B-1 — authoritative AssignBuilder
    /// behaviour on the match server: timing (35 active ticks then Stop then a
    /// future-tick assignment and exact remainder completion, plus Move out and
    /// back), builder limits (USA second dozer, GLA 1→2→3 workers, fourth
    /// rejected, presence contribution only inside the radius, repeated
    /// same-site assignment, A→B reassign, failures preserving A, FSM slot
    /// reuse under a full table), death (T+1 replacement for 1/1 and 3/3,
    /// frame death relative to execution phases) and same-tick ordering /
    /// inverted sequence delivery.
    /// </summary>
    [TestFixture]
    public sealed class AssignBuilderServerTests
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

        private static CommandHeader Header(
            PlayerId player, uint sequence, ulong tick, GameCommandType type) =>
            new CommandHeader(player, sequence, tick, type);

        private static byte[] FactionsFor(byte faction)
        {
            var factions = new byte[11];
            factions[PlayerOne.Value] = faction;
            return factions;
        }

        private static MatchServer CreateServer(byte[] factions = null, PlayerId? ownerOfPassive = null)
        {
            var server = factions == null
                ? new MatchServer()
                : new MatchServer(null, null, factions);
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            server.Economy.SetCredits(PlayerTwo, 1_000_000);
            return server;
        }

        private static EntityId SpawnBuilder(
            MatchServer server,
            ulong idValue,
            ushort blueprintId,
            WorldPointMm position,
            int speed = 500,
            PlayerId? owner = null)
        {
            var player = owner ?? PlayerOne;
            var entity = new EntityId(idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity,
                    player,
                    new CombatStats(100, 1, 0, 1),
                    position,
                    speed,
                    false,
                    Def(blueprintId).LegacyKind,
                    blueprintId),
                Is.EqualTo(entity),
                $"scenario setup: builder {idValue} must spawn");
            return entity;
        }

        private static EntityId SpawnUnit(
            MatchServer server,
            ulong idValue,
            ushort blueprintId,
            WorldPointMm position,
            PlayerId? owner = null)
        {
            var player = owner ?? PlayerOne;
            var entity = new EntityId(idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity,
                    player,
                    new CombatStats(100, 1, 0, 1),
                    position,
                    500,
                    false,
                    Def(blueprintId).LegacyKind,
                    blueprintId),
                Is.EqualTo(entity));
            return entity;
        }

        private static EntityId SpawnAttacker(MatchServer server, WorldPointMm position)
        {
            return server.SpawnUnit(
                PlayerTwo, new CombatStats(1_000_000, 100_000, 20_000, 1),
                position, 500, autoAcquire: false, UnitKinds.Tank);
        }

        private static EntityId StartDirectFrame(
            MatchServer server,
            ulong idValue,
            ushort blueprintId,
            int cellX,
            int cellZ,
            PlayerId? owner = null,
            ConstructionMethod method = ConstructionMethod.DozerWorker,
            int baseWorkPerTick = 1)
        {
            var player = owner ?? PlayerOne;
            var definition = Def(blueprintId);
            var center = SnapGrid.GridCellToCenterPointMm(cellX, cellZ);
            var footprint = new BuildingFootprint(
                definition.FootprintWidthCells * BuildingFootprint.SnapStepMm,
                definition.FootprintHeightCells * BuildingFootprint.SnapStepMm);
            Assert.That(
                server.TryStartBuilding(
                    player,
                    idValue,
                    center,
                    footprint,
                    method,
                    baseWorkPerTick,
                    0,
                    0,
                    false,
                    null,
                    definition.LegacyKind,
                    blueprintId,
                    out var rejection),
                Is.True, $"scenario setup: direct frame {idValue} must start: {rejection}");
            return new EntityId(idValue);
        }

        private static EntityId StartCompletedBuilding(
            MatchServer server,
            ulong idValue,
            ushort blueprintId,
            int cellX,
            int cellZ,
            PlayerId? owner = null)
        {
            var entity = StartDirectFrame(
                server, idValue, blueprintId, cellX, cellZ, owner,
                ConstructionMethod.Modular, baseWorkPerTick: 1000);
            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGet(idValue, out _), Is.False,
                "scenario setup: the 1000-permille frame must complete in one tick");
            return entity;
        }

        private static void KillForTest(MatchServer server, EntityId entity)
        {
            var unitsField = typeof(MatchServer).GetField(
                "_units", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(unitsField, Is.Not.Null);
            var units = (IDictionary)unitsField.GetValue(server);
            var record = units[entity];
            Assert.That(record, Is.Not.Null);
            var combatField = record.GetType().GetField("Combat");
            var combat = (CombatantState)combatField.GetValue(record);
            combat.ApplyDamage(combat.CurrentHealth);
            Assert.That(combat.IsAlive, Is.False);
        }

        private static void SetAttackTargetForTest(
            MatchServer server, EntityId entity, EntityId target)
        {
            var unitsField = typeof(MatchServer).GetField(
                "_units", BindingFlags.NonPublic | BindingFlags.Instance);
            var units = (IDictionary)unitsField.GetValue(server);
            var record = units[entity];
            var combat = (CombatantState)record.GetType().GetField("Combat").GetValue(record);
            Assert.That(combat.TryAssignTarget(target), Is.True);
        }

        private static int ProgressOf(MatchServer server, EntityId site)
        {
            Assert.That(server.Construction.TryGet(site.Value, out var state), Is.True,
                $"site {site} must be active");
            return state.BuildProgressMilli;
        }

        private static int PresentOf(MatchServer server, EntityId site)
        {
            Assert.That(server.Construction.TryGet(site.Value, out var state), Is.True);
            return state.PresentBuilders;
        }

        private static int LivingCountByBlueprint(MatchServer server, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            var copied = server.CopySnapshots(snapshots);
            var count = 0;
            for (var i = 0; i < copied; i++)
            {
                if (snapshots[i].BlueprintId == blueprintId && snapshots[i].CurrentHealth > 0)
                {
                    count++;
                }
            }

            return count;
        }

        private static bool IsWithinRadius(WorldPointMm a, WorldPointMm b) =>
            CombatMath.IsWithinRange(a, b, ConstructionRegistry.DefaultBuildWorkRadiusMm);

        // ------------------------------------------------------------------
        // 1 — time: Build → 35 active ticks → Stop → freeze → future Assign
        // ------------------------------------------------------------------

        [Test]
        public void Time_Build35_Stop_Freeze_FutureAssign_ResumesExactRemainder()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var builder = SpawnBuilder(server, 900, 174, new WorldPointMm(250, -5_000));
            const int startingCredits = 1_000_000;
            var barracks = Def(113);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(35);

            Assert.That(server.CurrentTick, Is.EqualTo(35));
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(140),
                "35 active ticks of 1000 work against T=250");
            Assert.That(PresentOf(server, frame), Is.EqualTo(1));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne),
                Is.EqualTo(startingCredits - barracks.Cost));
            Assert.That(server.UnitCount, Is.EqualTo(3), "one frame spawned, no extra unit");

            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 2, 36, GameCommandType.Stop), new[] { builder }),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 36: Stop executes before construction

            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(140), "Stop freezes the frame");
            Assert.That(PresentOf(server, frame), Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne),
                Is.EqualTo(startingCredits - barracks.Cost));

            // Freeze window: progress and credits frozen.
            server.ExecuteTicks(4); // ticks 37..40
            Assert.That(ProgressOf(server, frame), Is.EqualTo(140));
            Assert.That(PresentOf(server, frame), Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne),
                Is.EqualTo(startingCredits - barracks.Cost));

            // Future-tick AssignBuilder: receipt mutates nothing.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, 45, GameCommandType.AssignBuilder), builder, frame),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(140));

            server.ExecuteTicks(4); // ticks 41..44, still before the execute tick
            Assert.That(server.CurrentTick, Is.EqualTo(44));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False,
                "no binding before the requested tick");
            Assert.That(ProgressOf(server, frame), Is.EqualTo(140));
            Assert.That(PresentOf(server, frame), Is.EqualTo(0));

            server.TickOnce(); // tick 45: assignment executes and contributes in the same tick
            Assert.That(server.CurrentTick, Is.EqualTo(45));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.True);
            Assert.That(PresentOf(server, frame), Is.EqualTo(1));
            Assert.That(ProgressOf(server, frame), Is.EqualTo(144),
                "accumulated 35000 + 1000 work at tick 45");
            Assert.That(server.Economy.GetCredits(PlayerOne),
                Is.EqualTo(startingCredits - barracks.Cost));

            // 35 active + 1 at 45 = 36 active ticks; 214 more needed, completing at 259.
            server.ExecuteTicks(213); // ticks 46..258
            Assert.That(server.CurrentTick, Is.EqualTo(258));
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "not completed one tick before the exact remainder deadline");
            Assert.That(ProgressOf(server, frame), Is.EqualTo(996));
            Assert.That(PresentOf(server, frame), Is.EqualTo(1));

            server.TickOnce(); // tick 259
            Assert.That(server.Construction.Count, Is.EqualTo(0), "completed at the exact remainder tick");
            Assert.That(server.TryGetUnit(frame, out var completed), Is.True);
            Assert.That(completed.CurrentHealth, Is.EqualTo(barracks.Stats.MaximumHealth));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False);
            Assert.That(server.Economy.GetCredits(PlayerOne),
                Is.EqualTo(startingCredits - barracks.Cost), "no extra cost or refund");
            Assert.That(LivingCountByBlueprint(server, 113), Is.EqualTo(1), "no second building");
            Assert.That(server.UnitCount, Is.EqualTo(3), "AssignBuilder spawns nothing");
        }

        [Test]
        public void Time_MoveOutOfRadius_Freezes_ThenAssignReturnsAndCompletes()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var builder = SpawnBuilder(server, 900, 174, new WorldPointMm(250, -5_000), speed: 2000);
            var barracks = Def(113);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(4));

            // A manual Move beyond the work radius releases the builder and the
            // site freezes.
            var far = new WorldPointMm(40_000, 250);
            Assert.That(
                server.TryEnqueueMove(
                    Header(PlayerOne, 2, 2, GameCommandType.Move),
                    new[] { builder }, far, new FormationSpec(1, 2000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 2
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False,
                "a Move out of the work radius releases the assignment");
            Assert.That(ProgressOf(server, frame), Is.EqualTo(4));
            Assert.That(PresentOf(server, frame), Is.EqualTo(0));

            server.ExecuteTicks(25);
            Assert.That(server.TryGetUnit(builder, out var away), Is.True);
            Assert.That(
                IsWithinRadius(away.Position, server.Construction.GetAt(0).Center), Is.False,
                "the builder is outside the work radius");
            Assert.That(ProgressOf(server, frame), Is.EqualTo(4), "frozen while the builder is away");
            Assert.That(PresentOf(server, frame), Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(1_000_000 - barracks.Cost));

            // AssignBuilder recalls and re-drives the builder back to the site.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    builder, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out var activity), Is.True);
            Assert.That(activity, Is.EqualTo(BuilderActivity.MovingToSite));
            Assert.That(server.TryGetUnit(builder, out var recalled) && recalled.HasMoveTarget, Is.True,
                "DriveBuilderToSite arms the return target");
            Assert.That(ProgressOf(server, frame), Is.EqualTo(4));

            int firstPresentTick = -1;
            int completionTick = -1;
            for (var guard = 0; guard < 1000; guard++)
            {
                var before = server.Construction.TryGet(frame.Value, out _)
                    ? ProgressOf(server, frame)
                    : 1000;
                server.TickOnce();
                if (!server.Construction.TryGet(frame.Value, out _))
                {
                    completionTick = (int)server.CurrentTick;
                    break;
                }

                var present = PresentOf(server, frame);
                if (firstPresentTick < 0 && present >= 1)
                {
                    firstPresentTick = (int)server.CurrentTick;
                    Assert.That(ProgressOf(server, frame), Is.GreaterThan(4),
                        "the returning builder resumes work immediately");
                }
                else if (firstPresentTick < 0)
                {
                    Assert.That(present, Is.EqualTo(0));
                    Assert.That(ProgressOf(server, frame), Is.EqualTo(before),
                        "no contribution before entering the radius");
                }
            }

            Assert.That(firstPresentTick, Is.GreaterThan(0), "the builder entered the radius");
            Assert.That(completionTick, Is.EqualTo(firstPresentTick + (int)barracks.BuildTimeTicks - 2),
                "exact remaining work after one completed active tick");
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(1_000_000 - barracks.Cost));
            Assert.That(LivingCountByBlueprint(server, 113), Is.EqualTo(1));
            Assert.That(server.UnitCount, Is.EqualTo(3));
        }

        // ------------------------------------------------------------------
        // 2 — limits: USA second dozer, GLA 1/2/3 workers, radius entry
        // ------------------------------------------------------------------

        [Test]
        public void Limits_UsaSecondDozer_RejectedAtExecution_PreservesMovementAndAttack()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var dozerOne = SpawnBuilder(server, 900, 174, new WorldPointMm(250, -5_000));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    dozerOne, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);

            var dozerTwo = SpawnBuilder(server, 950, 174, new WorldPointMm(250, -2_000));
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            var moveDestination = new WorldPointMm(1_500, 250);

            // Move first (seq2), then the doomed second-dozer assignment (seq3)
            // on the same tick.
            Assert.That(
                server.TryEnqueueMove(
                    Header(PlayerOne, 2, 2, GameCommandType.Move),
                    new[] { dozerTwo }, moveDestination,
                    new FormationSpec(1, 2000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, 2, GameCommandType.AssignBuilder), dozerTwo, frame),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt accepts: occupancy is decided at execution");
            Assert.That(server.Construction.TryGetBuilderActivity(dozerTwo.Value, out _), Is.False,
                "receipt mutates nothing");

            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            server.TickOnce(); // tick 2

            Assert.That(observer.TryFind(3, out var result), Is.True);
            Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "the second dozer is refused for the site limit at T");
            Assert.That(server.Construction.TryGetBuilderActivity(dozerTwo.Value, out _), Is.False);
            Assert.That(server.Construction.TryGetBuilderSite(dozerOne.Value, out var site), Is.True);
            Assert.That(site, Is.EqualTo(frame.Value), "the first dozer keeps the site");
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(1));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "no credits move on refusal");

            // The refused builder keeps its manual movement order.
            Assert.That(server.TryGetUnit(dozerTwo, out var snapshot), Is.True);
            Assert.That(snapshot.HasMoveTarget, Is.True);
            Assert.That(snapshot.MoveTarget, Is.EqualTo(moveDestination));
            Assert.That(snapshot.AttackTarget, Is.EqualTo(default(EntityId)),
                "the Move order executed first and cleared any previous attack target; the refused assignment did not touch it");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Limits_GlaWorkers_1_2_3_WorkLadder_AndFourthRejected()
        {
            var server = CreateServer(FactionsFor(FactionId.GLA));
            var workerOne = SpawnBuilder(server, 900, 373, new WorldPointMm(250, 0));
            var workerTwo = SpawnBuilder(server, 901, 373, new WorldPointMm(1_000, 250));
            var workerThree = SpawnBuilder(server, 902, 373, new WorldPointMm(250, 1_500));
            var workerFour = SpawnBuilder(server, 903, 373, new WorldPointMm(1_500, 1_500));
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    workerOne, new BlueprintId(317), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(8), "1 worker: 1000 work / T=120");
            Assert.That(PresentOf(server, frame), Is.EqualTo(1));

            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 2, 2, GameCommandType.AssignBuilder), workerTwo, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();
            Assert.That(PresentOf(server, frame), Is.EqualTo(2));
            Assert.That(ProgressOf(server, frame), Is.EqualTo(21),
                "1 tick at 1000 + 1 tick at 1600 against T=120");
            Assert.That(observer.TryFind(2, out var second) &&
                         second.Rejection == MatchCommandRejection.None, Is.True);

            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, 3, GameCommandType.AssignBuilder), workerThree, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();
            Assert.That(PresentOf(server, frame), Is.EqualTo(3));
            Assert.That(ProgressOf(server, frame), Is.EqualTo(38),
                "the 3-worker presence step is 2000 work: accumulated 1000+1600+2000");
            Assert.That(observer.TryFind(3, out var third) &&
                         third.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(3));
            Assert.That(server.Construction.TotalAssignedBuilders, Is.EqualTo(3));

            Assert.That(ConstructionRegistry.WorkMultiplierPermille(1), Is.EqualTo(1000));
            Assert.That(ConstructionRegistry.WorkMultiplierPermille(2), Is.EqualTo(1600));
            Assert.That(ConstructionRegistry.WorkMultiplierPermille(3), Is.EqualTo(2000));
            Assert.That(ConstructionRegistry.WorkMultiplierPermille(0), Is.EqualTo(0));

            // Fourth worker: accepted at receipt, refused at execution.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 4, 4, GameCommandType.AssignBuilder), workerFour, frame),
                Is.EqualTo(MatchCommandRejection.None));
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            server.TickOnce(); // tick 4
            Assert.That(observer.TryFind(4, out var fourth), Is.True);
            Assert.That(fourth.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "the fourth GLA worker is refused at execution");
            Assert.That(PresentOf(server, frame), Is.EqualTo(3));
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(3));
            Assert.That(server.Construction.TotalAssignedBuilders, Is.EqualTo(3));
            Assert.That(server.Construction.TryGetBuilderActivity(workerFour.Value, out _), Is.False);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(55),
                "three present workers keep contributing 2000 work");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Limits_GlaWorkerOutsideRadius_ContributesOnlyAfterEntry()
        {
            var server = CreateServer(FactionsFor(FactionId.GLA));
            var workerOne = SpawnBuilder(server, 900, 373, new WorldPointMm(250, -2_000));
            var workerTwo = SpawnBuilder(
                server, 901, 373, new WorldPointMm(30_000, 250), speed: 5_000);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    workerOne, new BlueprintId(317), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(8));

            // Assign the second worker while it is far outside the radius.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 2, 2, GameCommandType.AssignBuilder), workerTwo, frame),
                Is.EqualTo(MatchCommandRejection.None));

            long accumulated = 1000; // tick 1 active contribution
            bool sawOnePresent = false;
            bool sawTwoPresent = false;
            for (var tick = 2; tick <= 50 && !sawTwoPresent; tick++)
            {
                server.TickOnce();
                var present = PresentOf(server, frame);
                if (present == 1)
                {
                    sawOnePresent = true;
                    Assert.That(server.Construction.TryGetBuilderActivity(workerTwo.Value, out var activity) &&
                                 activity == BuilderActivity.MovingToSite, Is.True,
                        "the far worker is still approaching");
                }

                if (present == 2)
                {
                    sawTwoPresent = true;
                }

                accumulated += ConstructionRegistry.WorkMultiplierPermille(present);
                var expectedProgress = (int)System.Math.Min(
                    1000, accumulated * 1000 / ((long)Def(317).BuildTimeTicks * 1000L));
                Assert.That(ProgressOf(server, frame), Is.EqualTo(expectedProgress),
                    $"tick {tick}: only living builders inside the radius contribute");
            }

            Assert.That(sawOnePresent, Is.True, "the far worker was outside the radius at least one tick");
            Assert.That(sawTwoPresent, Is.True, "the worker entered the radius and joined the work");
            Assert.That(server.Construction.TryGetBuilderActivity(workerTwo.Value, out var entered), Is.True);
            Assert.That(entered, Is.EqualTo(BuilderActivity.Building));
        }

        [Test]
        public void Limits_RepeatedSameSite_SucceedsAtFullSite_NoDuplicateSlot()
        {
            var server = CreateServer(FactionsFor(FactionId.GLA));
            var workerOne = SpawnBuilder(server, 900, 373, new WorldPointMm(250, 0));
            var workerTwo = SpawnBuilder(server, 901, 373, new WorldPointMm(1_000, 250));
            var workerThree = SpawnBuilder(server, 902, 373, new WorldPointMm(250, 1_500));
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    workerOne, new BlueprintId(317), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 2, 2, GameCommandType.AssignBuilder), workerTwo, frame),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, 3, GameCommandType.AssignBuilder), workerThree, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(2);
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(3));

            // Repeated assignment to the already bound site at the cap: success.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 4, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    workerOne, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();
            Assert.That(observer.TryFind(4, out var result), Is.True);
            Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "a repeated assignment to the builder's own site succeeds at 3/3");
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(3),
                "no duplicate record");
            Assert.That(server.Construction.TotalAssignedBuilders, Is.EqualTo(3));
            Assert.That(server.Construction.TryGetBuilderSite(workerOne.Value, out var site) &&
                         site == frame.Value, Is.True);
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Limits_AssignAtoB_ReusesSlot_AndFailuresPreserveA()
        {
            // Successful A -> B: the existing slot moves, A loses its builder.
            var server = CreateServer(FactionsFor(FactionId.USA));
            var dozer = SpawnBuilder(server, 900, 174, new WorldPointMm(250, 30_000));
            var frameA = StartDirectFrame(server, 800, 113, 0, 0);
            var frameB = StartDirectFrame(server, 801, 113, 8, 0);
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dozer.Value, BuilderKind.Dozer, frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGetBuilderActivity(dozer.Value, out var beforeActivity), Is.True);
            Assert.That(beforeActivity, Is.EqualTo(BuilderActivity.MovingToSite));
            Assert.That(server.TryGetUnit(dozer, out var before) && before.HasMoveTarget, Is.True);

            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    dozer, frameB),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();
            Assert.That(server.Construction.TryGetBuilderSite(dozer.Value, out var site), Is.True);
            Assert.That(site, Is.EqualTo(frameB.Value), "A -> B moves the existing record");
            Assert.That(server.Construction.AssignedBuilderCount(frameA.Value), Is.EqualTo(0));
            Assert.That(server.Construction.AssignedBuilderCount(frameB.Value), Is.EqualTo(1));
            Assert.That(server.Construction.TotalAssignedBuilders, Is.EqualTo(1), "slot reused, not duplicated");
            Assert.That(server.Construction.TryGetBuilderActivity(dozer.Value, out var afterActivity), Is.True);
            Assert.That(afterActivity, Is.EqualTo(BuilderActivity.MovingToSite));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
            Assert.That(ProgressOf(server, frameA), Is.EqualTo(0), "A stops advancing");
            Assert.That(ProgressOf(server, frameB), Is.EqualTo(0), "B has no present builder yet");

            // Failed A -> B: B full (second dozer bound to it); A keeps binding,
            // activity and movement.
            var occupied = StartDirectFrame(server, 802, 113, 16, 0);
            var blocker = SpawnBuilder(server, 950, 174, new WorldPointMm(8_250, 250));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, blocker.Value, BuilderKind.Dozer, occupied.Value),
                Is.EqualTo(BuilderAssignmentRejection.None));
            Assert.That(server.TryGetUnit(dozer, out var pre), Is.True);

            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    dozer, occupied),
                Is.EqualTo(MatchCommandRejection.None));
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.TickOnce();
            Assert.That(observer.TryFind(2, out var failed), Is.True);
            Assert.That(failed.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            Assert.That(server.Construction.TryGetBuilderSite(dozer.Value, out site), Is.True);
            Assert.That(site, Is.EqualTo(frameB.Value), "failed A -> B keeps the old binding");
            Assert.That(server.Construction.AssignedBuilderCount(frameB.Value), Is.EqualTo(1));
            Assert.That(server.Construction.AssignedBuilderCount(occupied.Value), Is.EqualTo(1));
            Assert.That(server.Construction.TryGetBuilderActivity(dozer.Value, out var keptActivity), Is.True);
            Assert.That(keptActivity, Is.EqualTo(BuilderActivity.MovingToSite));
            Assert.That(server.TryGetUnit(dozer, out var post), Is.True);
            Assert.That(post.HasMoveTarget, Is.True);
            Assert.That(post.MoveTarget, Is.EqualTo(pre.MoveTarget), "movement target preserved");
            Assert.That(post.Position, Is.Not.EqualTo(pre.Position), "the builder kept moving as well");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));

            // A second failed A -> B with an explicit attack target: the refusal
            // preserves the combat target as well.
            var enemy = new EntityId(1);
            Assert.That(server.TryGetUnit(enemy, out _), Is.True);
            SetAttackTargetForTest(server, dozer, enemy);
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 6, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    dozer, occupied),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();
            Assert.That(observer.TryFind(6, out var failedAgain), Is.True);
            Assert.That(failedAgain.Rejection, Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            Assert.That(server.Construction.TryGetBuilderSite(dozer.Value, out site) &&
                         site == frameB.Value, Is.True, "second failure keeps B");
            Assert.That(server.TryGetUnit(dozer, out post), Is.True);
            Assert.That(post.AttackTarget, Is.EqualTo(enemy), "attack target preserved");
            Assert.That(post.HasMoveTarget, Is.True);

            // Cancelled B: static rejection, A preserved.
            var cancelled = StartDirectFrame(server, 803, 113, 24, 0);
            Assert.That(server.TryCancelBuilding(PlayerOne, cancelled.Value, out _), Is.True);
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 7, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    dozer, cancelled),
                Is.EqualTo(MatchCommandRejection.EntityNotAlive));
            Assert.That(server.Construction.TryGetBuilderSite(dozer.Value, out site) && site == frameB.Value,
                Is.True, "cancelled B keeps A");

            // Completed B: ConstructionRejected, A preserved.
            var completed = StartCompletedBuilding(server, 804, 113, 32, 0);
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 8, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    dozer, completed),
                Is.EqualTo(MatchCommandRejection.ConstructionRejected));
            Assert.That(server.Construction.TryGetBuilderSite(dozer.Value, out site) && site == frameB.Value,
                Is.True, "completed B keeps A");

            // Destroyed B (dead in the roster): EntityNotAlive, A preserved.
            var destroyed = StartDirectFrame(server, 805, 113, 40, 0);
            KillForTest(server, destroyed);
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 9, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    dozer, destroyed),
                Is.EqualTo(MatchCommandRejection.EntityNotAlive));
            Assert.That(server.Construction.TryGetBuilderSite(dozer.Value, out site) && site == frameB.Value,
                Is.True, "destroyed B keeps A");
            Assert.That(server.Construction.AssignedBuilderCount(frameB.Value), Is.EqualTo(1));
            server.SetExecutionObserver(null);
        }

        private static int CountOnSite(BuilderFsm fsm, ulong siteEntityId)
        {
            var count = 0;
            for (var i = 0; i < fsm.Count; i++)
            {
                if (fsm.GetAt(i).SiteEntityId == siteEntityId)
                {
                    count++;
                }
            }

            return count;
        }

        [Test]
        public void Limits_BuilderFsm_FullTable_ReusesSlot_AndRejectsIdle()
        {
            var fsm = new BuilderFsm();
            for (var i = 1; i <= BuilderFsm.MaxBuilders; i++)
            {
                Assert.That(
                    fsm.AssignOrReassign((ulong)i, BuilderKind.Dozer, (ulong)(1_000 + i)),
                    Is.EqualTo(BuilderAssignmentRejection.None));
            }

            Assert.That(fsm.Count, Is.EqualTo(BuilderFsm.MaxBuilders));
            Assert.That(fsm.AssignOrReassign(1, BuilderKind.Dozer, 1_001),
                Is.EqualTo(BuilderAssignmentRejection.None),
                "the same-site repeat succeeds with a full table");
            Assert.That(fsm.Count, Is.EqualTo(BuilderFsm.MaxBuilders), "no duplicate record");
            Assert.That(fsm.AssignOrReassign(1, BuilderKind.Worker, 1_001),
                Is.EqualTo(BuilderAssignmentRejection.BuilderKindMismatch),
                "same-site repeat with a different kind still refuses");

            // Reassigning A -> B where B is full: refuse without touching A.
            Assert.That(fsm.AssignOrReassign(1, BuilderKind.Dozer, 1_002),
                Is.EqualTo(BuilderAssignmentRejection.SiteBuilderLimitReached));
            Assert.That(fsm.TryGet(1, out var record), Is.True);
            Assert.That(record.SiteEntityId, Is.EqualTo(1_001), "failed reassignment preserves A");
            Assert.That(record.Activity, Is.EqualTo(BuilderActivity.MovingToSite));

            // Reassigning to an empty site reuses the existing slot at full table.
            Assert.That(fsm.AssignOrReassign(1, BuilderKind.Dozer, 9_999),
                Is.EqualTo(BuilderAssignmentRejection.None));
            Assert.That(fsm.Count, Is.EqualTo(BuilderFsm.MaxBuilders));
            Assert.That(CountOnSite(fsm, 1_001), Is.EqualTo(0));
            Assert.That(CountOnSite(fsm, 9_999), Is.EqualTo(1));
            Assert.That(fsm.TryGet(1, out record) && record.SiteEntityId == 9_999, Is.True);

            // An idle builder cannot enter a full table.
            Assert.That(fsm.AssignOrReassign(5_000, BuilderKind.Dozer, 9_998),
                Is.EqualTo(BuilderAssignmentRejection.BuilderTableFull));
            Assert.That(fsm.Count, Is.EqualTo(BuilderFsm.MaxBuilders));

            // Kind compatibility on the target site.
            Assert.That(fsm.AssignOrReassign(2, BuilderKind.Worker, 9_999),
                Is.EqualTo(BuilderAssignmentRejection.BuilderKindMismatch));
            Assert.That(fsm.TryGet(2, out record) && record.SiteEntityId == 1_002, Is.True);

            // Unknown site through the registry wrapper.
            var registry = new ConstructionRegistry(new BuildingPlacementRegistry());
            Assert.That(
                registry.ReassignBuilder(10, BuilderKind.Dozer, 12345),
                Is.EqualTo(BuilderAssignmentRejection.SiteUnknown));
        }

        // ------------------------------------------------------------------
        // 3 — death: T+1 replacement, frame death phases
        // ------------------------------------------------------------------

        [Test]
        public void Death_UsaDozer1of1_KilledInCombat_ReplacedAtTplus1_NoEmptyTick()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var dozerOne = SpawnBuilder(server, 900, 174, new WorldPointMm(250, 500));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    dozerOne, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(4); // ticks 1..4
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(ProgressOf(server, frame), Is.EqualTo(16));

            var replacement = SpawnBuilder(server, 950, 174, new WorldPointMm(250, -5_000));
            var attacker = SpawnAttacker(server, new WorldPointMm(250, 19_500));
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            // T = 5 kills the bound dozer; the replacement is booked for T+1.
            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, 1, 5, GameCommandType.Attack), new[] { attacker }, dozerOne),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 2, 6, GameCommandType.AssignBuilder), replacement, frame),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt accepts the replacement while the old dozer is still alive");

            server.TickOnce(); // T = 5
            Assert.That(server.TryGetUnit(dozerOne, out var dead) && dead.CurrentHealth == 0, Is.True);
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(0),
                "the death tick releases the dead builder's own binding");
            Assert.That(server.Construction.TryGetBuilderActivity(dozerOne.Value, out _), Is.False);
            Assert.That(server.Construction.TryGetBuilderActivity(replacement.Value, out _), Is.False,
                "the replacement is not bound before T+1");
            var progressAtT = ProgressOf(server, frame);

            server.TickOnce(); // T+1 = 6: replacement executes and contributes immediately
            Assert.That(server.CurrentTick, Is.EqualTo(6));
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(1));
            Assert.That(server.Construction.TryGetBuilderActivity(replacement.Value, out var activity), Is.True);
            Assert.That(activity, Is.EqualTo(BuilderActivity.Building));
            Assert.That(PresentOf(server, frame), Is.EqualTo(1));
            Assert.That(ProgressOf(server, frame), Is.GreaterThan(progressAtT),
                "no empty tick after the death tick");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "death or replacement moves no credits");
        }

        [Test]
        public void Death_GlaWorkers3of3_OneKilledInCombat_ReplacedAtTplus1_NoEmptyTick()
        {
            var server = CreateServer(FactionsFor(FactionId.GLA));
            var workerOne = SpawnBuilder(server, 900, 373, new WorldPointMm(250, 500));
            var workerTwo = SpawnBuilder(server, 901, 373, new WorldPointMm(800, 250));
            var workerThree = SpawnBuilder(server, 902, 373, new WorldPointMm(250, 1_000));
            var workerFour = SpawnBuilder(server, 903, 373, new WorldPointMm(250, -5_000));

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    workerOne, new BlueprintId(317), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 2, 2, GameCommandType.AssignBuilder), workerTwo, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, 3, GameCommandType.AssignBuilder), workerThree, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 3: 3/3, progress 38
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(3));
            Assert.That(ProgressOf(server, frame), Is.EqualTo(38));

            var attacker = SpawnAttacker(server, new WorldPointMm(250, 19_500));
            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, 1, 4, GameCommandType.Attack), new[] { attacker }, workerOne),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 4, 5, GameCommandType.AssignBuilder), workerFour, frame),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt accepts the fourth worker while the roster is still 3/3");

            server.TickOnce(); // T = 4: workerOne dies after contributing this tick
            Assert.That(server.TryGetUnit(workerOne, out var dead) && dead.CurrentHealth == 0, Is.True);
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(2),
                "death cleanup frees the worker's site slot in the death tick");
            Assert.That(server.Construction.TotalAssignedBuilders, Is.EqualTo(2));
            Assert.That(ProgressOf(server, frame), Is.EqualTo(55),
                "three present workers contributed at T before the combat phase");

            server.TickOnce(); // T+1 = 5: replacement bound and contributing
            Assert.That(server.CurrentTick, Is.EqualTo(5));
            Assert.That(server.Construction.AssignedBuilderCount(frame.Value), Is.EqualTo(3));
            Assert.That(server.Construction.TotalAssignedBuilders, Is.EqualTo(3));
            Assert.That(server.Construction.TryGetBuilderActivity(workerFour.Value, out var activity), Is.True);
            Assert.That(activity, Is.EqualTo(BuilderActivity.Building));
            Assert.That(PresentOf(server, frame), Is.EqualTo(3));
            Assert.That(ProgressOf(server, frame), Is.EqualTo(71),
                "3-worker ladder resumed at T+1: accumulated 4600+2000+2000");
        }

        [Test]
        public void Death_FrameKilledInCombatAfterAssign_SuccessResult_CleanupStopsBuilder()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var dozerOne = SpawnBuilder(server, 900, 174, new WorldPointMm(250, 500));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    dozerOne, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 1
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 2, 2, GameCommandType.Stop), new[] { dozerOne }),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 2: Stop releases the builder, frame stays active
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            var creditsAfterBuild = server.Economy.GetCredits(PlayerOne);
            Assert.That(creditsAfterBuild, Is.EqualTo(1_000_000 - Def(113).Cost));

            var enRoute = SpawnBuilder(server, 950, 174, new WorldPointMm(250, 30_000));
            var attacker = SpawnAttacker(server, new WorldPointMm(250, -18_750));
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            // Same tick 3: P1 assigns (success), P2's shot destroys the frame.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, 3, GameCommandType.AssignBuilder), enRoute, frame),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, 1, 3, GameCommandType.Attack), new[] { attacker }, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 3

            Assert.That(observer.TryFind(3, out var result), Is.True);
            Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.None),
                "the execution result remains successful; the frame died later in the tick");
            Assert.That(result.Type, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(server.TryGetUnit(frame, out var deadFrame) && deadFrame.CurrentHealth == 0, Is.True);
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the collapsed frame's site is cancelled");
            Assert.That(server.Placement.Count, Is.EqualTo(0), "the cell is freed in the death tick");
            Assert.That(server.Construction.TryGetBuilderActivity(enRoute.Value, out _), Is.False,
                "the binding is gone before TickOnce returns");
            Assert.That(server.TryGetUnit(enRoute, out var stopped) && !stopped.HasMoveTarget, Is.True,
                "no movement target stays hung on the dead frame");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAfterBuild),
                "a destroyed frame refunds nobody");
            Assert.That(server.Construction.TotalAssignedBuilders, Is.EqualTo(0));
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Death_FrameKilledBeforeExecution_AssignRejected_NoMovement()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var dozerOne = SpawnBuilder(server, 900, 174, new WorldPointMm(250, 500));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 1, GameCommandType.Build),
                    dozerOne, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 1
            var frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 2, 2, GameCommandType.Stop), new[] { dozerOne }),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce(); // tick 2: Stop freezes the frame
            var creditsAfterBuild = server.Economy.GetCredits(PlayerOne);

            var dozerTwo = SpawnBuilder(server, 950, 174, new WorldPointMm(250, 30_000));
            var attacker = SpawnAttacker(server, new WorldPointMm(250, -18_750));
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            // Frame dies at T=3 in combat; the assignment was booked for T+1=4.
            Assert.That(
                server.TryEnqueueAttack(
                    Header(PlayerTwo, 1, 3, GameCommandType.Attack), new[] { attacker }, frame),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 3, 4, GameCommandType.AssignBuilder), dozerTwo, frame),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt accepts while the frame is alive");

            server.TickOnce(); // tick 3 kills the frame and cleans the site
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.TryGetUnit(frame, out var deadFrame) && deadFrame.CurrentHealth == 0, Is.True);

            server.TickOnce(); // tick 4: execution re-validates and refuses
            Assert.That(observer.TryFind(3, out var result), Is.True);
            Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                "a frame that died before execution refuses with EntityNotAlive");
            Assert.That(server.Construction.TryGetBuilderActivity(dozerTwo.Value, out _), Is.False);
            Assert.That(server.TryGetUnit(dozerTwo, out var idle) && !idle.HasMoveTarget, Is.True,
                "the refused assignment leaves no drive target");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAfterBuild));
            server.SetExecutionObserver(null);
        }

        // ------------------------------------------------------------------
        // 4 — same-tick ordering and inverted sequence delivery
        // ------------------------------------------------------------------

        private sealed class OrderFixture
        {
            public MatchServer Server;
            public EntityId Builder;
            public EntityId FrameA;
            public EntityId FrameB;
        }

        private static OrderFixture CreateOrderFixture(byte faction = FactionId.USA)
        {
            var server = CreateServer(FactionsFor(faction));
            var blueprint = faction == FactionId.GLA ? (ushort)373 : (ushort)174;
            var builder = SpawnBuilder(server, 900, blueprint, new WorldPointMm(250, -5_000));
            var frameA = StartDirectFrame(server, 800, 113, 0, 0);
            var frameB = StartDirectFrame(server, 801, 113, 8, 0);
            Assert.That(
                server.TryAssignBuilder(
                    PlayerOne, builder.Value,
                    faction == FactionId.GLA ? BuilderKind.Worker : BuilderKind.Dozer,
                    frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.None));
            server.ExecuteTicks(1); // settle: builder is Building on A, both sites active
            return new OrderFixture
            {
                Server = server,
                Builder = builder,
                FrameA = frameA,
                FrameB = frameB,
            };
        }

        [Test]
        public void Order_CancelB_Then_AssignB_EarlyCancelKeepsA_AssignFailsKeepingA()
        {
            var fixture = CreateOrderFixture();
            var server = fixture.Server;
            var tick = server.CurrentTick + 1;
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            var progressA = ProgressOf(server, fixture.FrameA);
            var credits = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 10, tick, GameCommandType.Cancel), fixture.FrameB, -1),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 11, tick, GameCommandType.AssignBuilder),
                    fixture.Builder, fixture.FrameB),
                Is.EqualTo(MatchCommandRejection.None));

            server.TickOnce();

            Assert.That(observer.TryFind(10, out var cancel), Is.True);
            Assert.That(cancel.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(observer.TryFind(11, out var assign), Is.True);
            Assert.That(assign.Rejection, Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                "Cancel(B) ran first; the later Assign(B) fails on the corpse");
            Assert.That(server.Construction.TryGet(fixture.FrameB.Value, out _), Is.False);
            Assert.That(server.Construction.TryGet(fixture.FrameA.Value, out _), Is.True,
                "the early Cancel(B) did not touch A");
            Assert.That(server.Construction.TryGetBuilderSite(fixture.Builder.Value, out var site), Is.True);
            Assert.That(site, Is.EqualTo(fixture.FrameA.Value),
                "the failed assignment to B keeps A");
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameA.Value), Is.EqualTo(1));
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out var activity), Is.True);
            Assert.That(activity, Is.EqualTo(BuilderActivity.Building));
            Assert.That(ProgressOf(server, fixture.FrameA), Is.GreaterThan(progressA),
                "A keeps receiving work in the same tick");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(credits));
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Order_AssignB_Then_CancelB_SameTick_CancelWins()
        {
            var fixture = CreateOrderFixture();
            var server = fixture.Server;
            var tick = server.CurrentTick + 1;
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 10, tick, GameCommandType.AssignBuilder),
                    fixture.Builder, fixture.FrameB),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 11, tick, GameCommandType.Cancel), fixture.FrameB, -1),
                Is.EqualTo(MatchCommandRejection.None));

            server.TickOnce();

            Assert.That(observer.TryFind(10, out var assign) &&
                         assign.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(observer.TryFind(11, out var cancel) &&
                         cancel.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(server.Construction.TryGet(fixture.FrameB.Value, out _), Is.False);
            Assert.That(server.Construction.TryGet(fixture.FrameA.Value, out _), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False,
                "Cancel(B) released the reassigned builder");
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameA.Value), Is.EqualTo(0));
            Assert.That(server.TryGetUnit(fixture.Builder, out var snapshot) && !snapshot.HasMoveTarget, Is.True);
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Order_Assign_Then_Stop_SameTick_StopWins()
        {
            var fixture = CreateOrderFixture();
            var server = fixture.Server;
            var tick = server.CurrentTick + 1;
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 10, tick, GameCommandType.AssignBuilder),
                    fixture.Builder, fixture.FrameB),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 11, tick, GameCommandType.Stop), new[] { fixture.Builder }),
                Is.EqualTo(MatchCommandRejection.None));

            server.TickOnce();

            Assert.That(observer.TryFind(10, out var assign) &&
                         assign.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(observer.TryFind(11, out var stop) &&
                         stop.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False);
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameB.Value), Is.EqualTo(0));
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameA.Value), Is.EqualTo(0));
            Assert.That(server.Construction.TryGet(fixture.FrameA.Value, out _), Is.True);
            Assert.That(server.Construction.TryGet(fixture.FrameB.Value, out _), Is.True);
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Order_Stop_Then_Assign_SameTick_AssignWins()
        {
            var fixture = CreateOrderFixture();
            var server = fixture.Server;
            var tick = server.CurrentTick + 1;
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 10, tick, GameCommandType.Stop), new[] { fixture.Builder }),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 11, tick, GameCommandType.AssignBuilder),
                    fixture.Builder, fixture.FrameB),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt accepts while the builder is still bound; execution decides");

            server.TickOnce();

            Assert.That(observer.TryFind(10, out var stop) &&
                         stop.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(observer.TryFind(11, out var assign) &&
                         assign.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(server.Construction.TryGetBuilderSite(fixture.Builder.Value, out var site), Is.True);
            Assert.That(site, Is.EqualTo(fixture.FrameB.Value),
                "Stop freed the builder before the later Assign executed");
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameA.Value), Is.EqualTo(0));
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameB.Value), Is.EqualTo(1));
            Assert.That(server.Construction.TryGet(fixture.FrameA.Value, out _), Is.True);
            server.SetExecutionObserver(null);
        }

        [Test]
        public void Order_InvertedDelivery_HigherSequenceFirst_LowerIsDuplicateSequence()
        {
            var fixture = CreateOrderFixture();
            var server = fixture.Server;
            var tick = server.CurrentTick + 1;
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            // n+1 (Stop) delivered first, then n (Assign) for the same execute tick.
            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 11, tick, GameCommandType.Stop), new[] { fixture.Builder }),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 10, tick, GameCommandType.AssignBuilder),
                    fixture.Builder, fixture.FrameB),
                Is.EqualTo(MatchCommandRejection.DuplicateSequence),
                "the lower sequence is refused as a duplicate at receipt");
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out var last) && last == 11, Is.True);

            server.TickOnce();

            Assert.That(observer.Count, Is.EqualTo(1), "only the accepted command executed");
            Assert.That(observer.TryFind(11, out var stop) &&
                         stop.Rejection == MatchCommandRejection.None, Is.True);
            Assert.That(observer.TryFind(10, out _), Is.False);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False);
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameB.Value), Is.EqualTo(0));
            Assert.That(server.Construction.AssignedBuilderCount(fixture.FrameA.Value), Is.EqualTo(0));
            server.SetExecutionObserver(null);
        }

        // ------------------------------------------------------------------
        // 5 — legacy synchronous TryAssignBuilder contracts
        // ------------------------------------------------------------------

        [Test]
        public void Legacy_TryAssignBuilder_ContractsUnchanged()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var own = SpawnBuilder(server, 900, 174, new WorldPointMm(250, -5_000));
            var otherOwn = SpawnBuilder(server, 901, 174, new WorldPointMm(500, -5_000));
            var foreign = SpawnBuilder(server, 700, 174, new WorldPointMm(-150_000, 0), owner: PlayerTwo);
            var dead = SpawnBuilder(server, 902, 174, new WorldPointMm(750, -5_000));
            KillForTest(server, dead);
            var frameA = StartDirectFrame(server, 800, 113, 0, 0);
            var frameB = StartDirectFrame(server, 801, 113, 8, 0);
            var foreignFrame = StartDirectFrame(server, 802, 113, 16, 0, owner: PlayerTwo);

            Assert.That(
                server.TryAssignBuilder(PlayerOne, 999_999, BuilderKind.Dozer, frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.OwnerMismatch));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, foreign.Value, BuilderKind.Dozer, frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.OwnerMismatch));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, dead.Value, BuilderKind.Dozer, frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.BuilderNotAlive));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, own.Value, BuilderKind.Dozer, 999_998),
                Is.EqualTo(BuilderAssignmentRejection.SiteUnknown));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, own.Value, BuilderKind.Dozer, foreignFrame.Value),
                Is.EqualTo(BuilderAssignmentRejection.SiteUnknown));

            Assert.That(
                server.TryAssignBuilder(PlayerOne, own.Value, BuilderKind.Dozer, frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.None));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, own.Value, BuilderKind.Dozer, frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.AlreadyAssigned),
                "the legacy Assign contract still refuses a duplicate record");
            Assert.That(
                server.TryAssignBuilder(PlayerOne, otherOwn.Value, BuilderKind.Dozer, frameA.Value),
                Is.EqualTo(BuilderAssignmentRejection.SiteBuilderLimitReached));
            Assert.That(
                server.TryAssignBuilder(PlayerOne, otherOwn.Value, BuilderKind.Dozer, frameB.Value),
                Is.EqualTo(BuilderAssignmentRejection.None));

            var registry = new ConstructionRegistry(new BuildingPlacementRegistry());
            Assert.That(
                registry.AssignBuilder(10, BuilderKind.Dozer, 12345),
                Is.EqualTo(BuilderAssignmentRejection.SiteUnknown));
        }
    }
}
