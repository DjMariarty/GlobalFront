using System;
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
using UnityEngine.TestTools.Constraints;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit finding 11 (P1): a harvester must have exactly one owner of its
    /// position. <c>UnitRecord.Position</c> moves only in <c>MoveUnits</c> (at
    /// most one step per tick); the supply economy FSM owns dock slots, queues,
    /// cargo and credits, feeds on the roster position and reports an auto-move
    /// target that is applied only when no manual order / RallyPoint owns the
    /// harvester. These tests pin the audit reproduction and the whole behaviour
    /// matrix of the fix.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket3B1HarvesterPositionTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);

        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static readonly CombatStats PassiveStats = new CombatStats(100, 10, 12_000, 2);

        private static readonly CombatStats HarvesterStats = new CombatStats(400, 1, 0, 1);

        private static readonly CombatStats HeavyTargetStats = new CombatStats(100_000, 1, 1_000, 1);

        private static readonly BuildingFootprint ShedFootprint = new BuildingFootprint(500, 500);

        private const ulong DockId = 910;

        private const ulong CenterId = 920;

        private const ushort HarvesterBlueprint = 1;

        // ------------------------------------------------------------------
        // 1 — audit reproduction: manual Move is never overwritten
        // ------------------------------------------------------------------

        [Test]
        public void ManualMove_WithNoDocks_ReachesDestinationWithoutRollback()
        {
            MatchServer server = CreateBaseServer();
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(1_176, 0));

            IssueMove(server, harvesterId, 1, server.CurrentTick, new WorldPointMm(10_000, 0));

            int previousX = 1_176;
            for (int tick = 0; tick < 30; tick++)
            {
                server.TickOnce();
                Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var step), Is.True);
                int deltaX = step.Position.X - previousX;
                Assert.That(deltaX, Is.GreaterThanOrEqualTo(0), $"tick {tick}: position rolled back");
                Assert.That(deltaX, Is.LessThanOrEqualTo(500), $"tick {tick}: more than one step");
                previousX = step.Position.X;
            }

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var arrived), Is.True);
            Assert.That(arrived.Position, Is.EqualTo(new WorldPointMm(10_000, 0)),
                "the harvester reached the ordered X=10 000 instead of sticking at the spawn X");
            Assert.That(arrived.HasMoveTarget, Is.False, "HasMoveTarget clears on arrival");
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
        }

        [Test]
        public void ManualMove_WithNoResourcePoints_StaysAtDestination()
        {
            MatchServer server = CreateBaseServer();
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(0, 0));

            IssueMove(server, harvesterId, 1, server.CurrentTick, new WorldPointMm(3_000, 0));
            server.ExecuteTicks(100);

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var parked), Is.True);
            Assert.That(parked.Position, Is.EqualTo(new WorldPointMm(3_000, 0)));
            Assert.That(parked.HasMoveTarget, Is.False);
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // 2 — Move during Loading releases the slot and promotes the queue head
        // ------------------------------------------------------------------

        [Test]
        public void Move_DuringLoading_FreesSlot_PromotesWaiter_KeepsCargo_AndMovesToOrder()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong[] harvesters = SpawnHarvesters(server, 5, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);

            ulong loader = harvesters[0];
            ulong waiter = harvesters[4];
            Assert.That(server.Economy.TryGetHarvesterState(loader, out var before), Is.True);
            Assert.That(before.State, Is.EqualTo(HarvesterState.Loading));
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockBefore), Is.True);
            Assert.That(dockBefore.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(dockBefore.WaitingQueueCount, Is.EqualTo(1));

            IssueMove(server, loader, 1, server.CurrentTick, new WorldPointMm(30_000, 0));
            server.TickOnce();

            Assert.That(server.Economy.TryGetHarvesterState(loader, out var after), Is.True);
            Assert.That(after.State, Is.EqualTo(HarvesterState.Idle), "the loading timer is cancelled");
            Assert.That(after.CarriedDollars, Is.EqualTo(before.CarriedDollars), "cargo is preserved");
            Assert.That(server.Economy.TryGetHarvesterState(waiter, out var promoted), Is.True);
            Assert.That(promoted.State, Is.EqualTo(HarvesterState.Loading), "the queue head entered the freed slot");
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockAfter), Is.True);
            Assert.That(dockAfter.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(dockAfter.WaitingQueueCount, Is.EqualTo(0));
            Assert.That(dockAfter.RemainingDollars, Is.EqualTo(30_000), "no withdrawal was charged to the cancelled load");

            Assert.That(server.TryGetUnit(new EntityId(loader), out var moving), Is.True);
            Assert.That(moving.Position.X, Is.GreaterThan(500), "the server drove the truck toward the player's target");
            Assert.That(moving.HasMoveTarget, Is.True);
            Assert.That(moving.MoveTarget, Is.EqualTo(new WorldPointMm(30_000, 0)));
        }

        // ------------------------------------------------------------------
        // 3 — Stop / Move during WaitSlot remove the queue entry in order
        // ------------------------------------------------------------------

        [Test]
        public void StopAndMove_DuringWaitSlot_CompactQueuePreservingOrder_AndKeepCargo()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong[] harvesters = SpawnHarvesters(server, 7, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);

            Assert.That(server.Economy.TryGetDockState(DockId, out var before), Is.True);
            Assert.That(before.WaitingQueueCount, Is.EqualTo(3), "four loaders and three waiters");

            ulong stoppedWaiter = harvesters[4];
            ulong movedWaiter = harvesters[5];
            ulong survivingWaiter = harvesters[6];
            Assert.That(server.Economy.TryGetHarvesterState(stoppedWaiter, out var stoppedBefore), Is.True);
            Assert.That(stoppedBefore.State, Is.EqualTo(HarvesterState.WaitSlot));
            Assert.That(server.Economy.TryGetHarvesterState(movedWaiter, out var movedBefore), Is.True);
            Assert.That(movedBefore.State, Is.EqualTo(HarvesterState.WaitSlot));

            IssueStop(server, stoppedWaiter, 1, server.CurrentTick);
            IssueMove(server, movedWaiter, 2, server.CurrentTick, new WorldPointMm(30_000, 0));
            server.TickOnce();

            Assert.That(server.Economy.TryGetDockState(DockId, out var after), Is.True);
            Assert.That(after.WaitingQueueCount, Is.EqualTo(1), "both interrupted waiters left the queue");
            Assert.That(server.Economy.TryGetHarvesterState(stoppedWaiter, out var stoppedAfter), Is.True);
            Assert.That(stoppedAfter.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(stoppedAfter.CarriedDollars, Is.EqualTo(stoppedBefore.CarriedDollars));
            Assert.That(server.Economy.TryGetHarvesterState(movedWaiter, out var movedAfter), Is.True);
            Assert.That(movedAfter.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(movedAfter.CarriedDollars, Is.EqualTo(movedBefore.CarriedDollars));
            Assert.That(server.Economy.TryGetHarvesterState(survivingWaiter, out var waitAfter), Is.True);
            Assert.That(waitAfter.State, Is.EqualTo(HarvesterState.WaitSlot), "the survivor keeps its queue slot");

            // Let the first loading batch finish: the surviving waiter (ids order)
            // is promoted; the interrupted waiters are never promoted.
            server.ExecuteTicks(45);
            Assert.That(server.Economy.TryGetHarvesterState(survivingWaiter, out var promoted), Is.True);
            Assert.That(promoted.State, Is.EqualTo(HarvesterState.Loading),
                "queue compaction preserved the order — the survivor is next");
            Assert.That(server.Economy.TryGetHarvesterState(stoppedWaiter, out var stoppedStill), Is.True);
            Assert.That(stoppedStill.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(server.Economy.TryGetHarvesterState(movedWaiter, out var movedStill), Is.True);
            Assert.That(movedStill.State, Is.EqualTo(HarvesterState.Idle));
        }

        // ------------------------------------------------------------------
        // 4 — manual Stop parks the harvester; AutoAcquire never moves it
        // ------------------------------------------------------------------

        [Test]
        public void Stop_DuringAutoHarvest_ParksAndNeverResumes()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var before), Is.True);
            Assert.That(before.State, Is.EqualTo(HarvesterState.Loading));
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var beforeUnit), Is.True);
            WorldPointMm parkedPosition = beforeUnit.Position;

            IssueStop(server, harvesterId, 1, server.CurrentTick);
            server.ExecuteTicks(120);

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var after), Is.True);
            Assert.That(after.Position, Is.EqualTo(parkedPosition), "Stop leaves the harvester in place");
            Assert.That(after.HasMoveTarget, Is.False);
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(state.CarriedDollars, Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0), "economy did not resume harvesting");
        }

        [Test]
        public void StoppedHarvester_WithAutoAcquireFlag_AndEnemyInRange_StaysImmobile()
        {
            MatchServer server = CreateBaseServer();
            EntityId enemy = server.SpawnUnit(
                PlayerTwo, HeavyTargetStats, new WorldPointMm(2_000, 0), 500, autoAcquire: false);
            ulong harvesterId = SpawnHarvester(
                server, new WorldPointMm(3_000, 0), autoAcquire: true);
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var before), Is.True);
            WorldPointMm parked = before.Position;

            IssueStop(server, harvesterId, 1, server.CurrentTick);
            server.ExecuteTicks(120);

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var after), Is.True);
            Assert.That(after.Position, Is.EqualTo(parked),
                "a stopped harvester must not chase an enemy inside the auto-acquire radius");
            Assert.That(after.AttackTarget.IsValid, Is.False);
            Assert.That(server.TryGetUnit(enemy, out var enemyAfter), Is.True);
            Assert.That(enemyAfter.CurrentHealth, Is.EqualTo(HeavyTargetStats.MaximumHealth));
        }

        [Test]
        public void Harvester_WithAutoAcquire_DoesNotChaseEnemyDuringAutoHarvest()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 300, CenterId, new WorldPointMm(12_000, 0));
            EntityId enemy = server.SpawnUnit(
                PlayerTwo, HeavyTargetStats, new WorldPointMm(2_000, 0), 500, autoAcquire: false);
            ulong harvesterId = SpawnHarvester(
                server, new WorldPointMm(1_000, 0), autoAcquire: true);

            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var first), Is.True);
            Assert.That(first.AttackTarget.IsValid, Is.False,
                "a harvester never auto-acquires an enemy in range");

            server.ExecuteTicks(90);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(300),
                "auto-harvesting was not interrupted by a spontaneous pursuit");
            Assert.That(server.TryGetUnit(enemy, out var enemyAfter), Is.True);
            Assert.That(enemyAfter.CurrentHealth, Is.EqualTo(HeavyTargetStats.MaximumHealth));
        }

        [Test]
        public void Tank_WithAutoAcquire_StillAcquiresEnemy()
        {
            MatchServer server = CreateBaseServer();
            EntityId enemy = server.SpawnUnit(
                PlayerTwo, HeavyTargetStats, new WorldPointMm(2_000, 0), 500, autoAcquire: false);
            EntityId tank = server.SpawnUnit(
                PlayerOne, new CombatStats(400, 10, 10_000, 2), new WorldPointMm(0, 0), 500,
                autoAcquire: true, unitKind: UnitKinds.Tank);

            server.TickOnce();

            Assert.That(server.TryGetUnit(tank, out var after), Is.True);
            Assert.That(after.AttackTarget, Is.EqualTo(enemy), "other units keep auto-acquire behaviour");
        }

        [Test]
        public void ManualAttack_OnHarvester_InterceptsEconomy_ThenStopKeepsItParked()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(1_000, 0));
            EntityId enemy = server.SpawnUnit(
                PlayerTwo, HeavyTargetStats, new WorldPointMm(3_000, 0), 500, autoAcquire: false);
            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockBefore), Is.True);
            Assert.That(dockBefore.OccupiedSlotCount, Is.EqualTo(1));

            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, 1, server.CurrentTick, GameCommandType.Attack),
                    new[] { new EntityId(harvesterId) },
                    enemy),
                Is.EqualTo(MatchCommandRejection.None));
            server.TickOnce();

            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var manual), Is.True);
            Assert.That(manual.State, Is.EqualTo(HarvesterState.Idle), "Attack releases the economy FSM");
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockAfter), Is.True);
            Assert.That(dockAfter.OccupiedSlotCount, Is.EqualTo(0));
            Assert.That(dockAfter.WaitingQueueCount, Is.EqualTo(0));
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var attacking), Is.True);
            Assert.That(attacking.AttackTarget, Is.EqualTo(enemy));

            IssueStop(server, harvesterId, 2, server.CurrentTick);
            server.TickOnce();
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var stopped), Is.True);
            WorldPointMm parked = stopped.Position;
            Assert.That(stopped.AttackTarget.IsValid, Is.False);

            server.ExecuteTicks(60);
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var after), Is.True);
            Assert.That(after.Position, Is.EqualTo(parked), "Stop after a manual Attack keeps the truck parked");
            Assert.That(after.AttackTarget.IsValid, Is.False, "no re-acquire after Stop");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // 5 — manual Move completion resumes only near a resource point
        // ------------------------------------------------------------------

        [Test]
        public void ManualMove_EndingNearDock_ResumesHarvesting()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(30_000, 0));

            IssueMove(server, harvesterId, 1, server.CurrentTick, new WorldPointMm(5_000, 0));
            server.ExecuteTicks(50);

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var arrived), Is.True);
            Assert.That(arrived.Position, Is.EqualTo(new WorldPointMm(5_000, 0)));
            Assert.That(arrived.HasMoveTarget, Is.False);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));

            server.ExecuteTicks(50);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(300),
                "arriving inside the dock radius resumed autonomous harvesting");
            Assert.That(server.Economy.TryGetDockState(DockId, out var dock), Is.True);
            Assert.That(dock.RemainingDollars, Is.EqualTo(29_700));
        }

        [Test]
        public void ManualMove_EndingFarFromDock_StaysIdle()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(30_000, 0));

            IssueMove(server, harvesterId, 1, server.CurrentTick, new WorldPointMm(50_000, 0));
            server.ExecuteTicks(120);

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var far), Is.True);
            Assert.That(far.Position, Is.EqualTo(new WorldPointMm(50_000, 0)));
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
            Assert.That(server.Economy.TryGetDockState(DockId, out var dock), Is.True);
            Assert.That(dock.RemainingDollars, Is.EqualTo(30_000));
        }

        [TestCase(5_999, true)]
        [TestCase(6_000, true)]
        [TestCase(6_001, false)]
        public void ManualMove_InteractionRadiusBoundary_ResumesOnlyWithinRange(int radiusMm, bool shouldResume)
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(radiusMm + 25_000, 0));

            IssueMove(server, harvesterId, 1, server.CurrentTick, new WorldPointMm(radiusMm, 0));
            server.ExecuteTicks(50);
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var arrived), Is.True);
            Assert.That(arrived.Position, Is.EqualTo(new WorldPointMm(radiusMm, 0)));
            Assert.That(arrived.HasMoveTarget, Is.False);

            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            if (shouldResume)
            {
                Assert.That(state.State, Is.EqualTo(HarvesterState.Loading),
                    $"{radiusMm} mm is inside the 6 000 mm radius — harvesting resumed");
            }
            else
            {
                Assert.That(state.State, Is.EqualTo(HarvesterState.Idle),
                    $"{radiusMm} mm is outside the radius — manual idle");
                Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var parked), Is.True);
                Assert.That(parked.Position, Is.EqualTo(new WorldPointMm(radiusMm, 0)));
            }
        }

        [TestCase(1, true)]
        [TestCase(0, true)]
        [TestCase(-1, false)]
        public void RallyPoint_InteractionRadiusBoundary_FollowsSameResumePolicy(int dockOffsetX, bool shouldResume)
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(
                DockId, new WorldPointMm(dockOffsetX, 0), 30_000, out var dockRejection), Is.True,
                $"dock registration failed: {dockRejection}");
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(0, 0), ShedFootprint, ConstructionMethod.Modular,
                    1000, 0, 0, true, new WorldPointMm(31_000, 0), out var buildRejection),
                Is.True, $"factory start failed: {buildRejection}");
            StartCenter(server, CenterId, new WorldPointMm(12_000, 0));
            server.RegisterBlueprint(
                HarvesterBlueprint, HarvesterStats, 500, UnitKinds.Harvester, autoAcquire: false);
            server.TickOnce();
            Assert.That(server.Production.TryGetBuildingState(900, out _), Is.True);
            Assert.That(server.Economy.CenterCount, Is.EqualTo(1));
            Assert.That(
                server.TrySetRallyPoint(PlayerOne, 900, new WorldPointMm(6_000, 0), out var rallyRejection),
                Is.True, rallyRejection.ToString());
            Assert.That(
                server.TryEnqueueProduce(PlayerOne, 900, HarvesterBlueprint, 1, 0, out var produceRejection),
                Is.True, produceRejection.ToString());
            server.TickOnce();
            ulong harvesterId = 921; // passive=1, factory=900, produced truck=921
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var spawned), Is.True);
            Assert.That(spawned.Position, Is.EqualTo(new WorldPointMm(31_000, 0)));
            Assert.That(spawned.HasMoveTarget, Is.True);
            Assert.That(spawned.MoveTarget, Is.EqualTo(new WorldPointMm(6_000, 0)));

            int previousX = 31_000;
            for (int tick = 0; tick < 50; tick++)
            {
                server.TickOnce();
                Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var step), Is.True);
                Assert.That(step.Position.X, Is.EqualTo(previousX - 500),
                    $"rally tick {tick}: economy must not intercept the RallyPoint march");
                previousX = step.Position.X;
            }

            Assert.That(previousX, Is.EqualTo(6_000));
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var arrived), Is.True);
            Assert.That(arrived.HasMoveTarget, Is.False);

            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            if (shouldResume)
            {
                Assert.That(state.State, Is.EqualTo(HarvesterState.Loading),
                    "the RallyPoint endpoint obeys the manual-Move resume radius");
            }
            else
            {
                Assert.That(state.State, Is.EqualTo(HarvesterState.Idle));
                Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var parked), Is.True);
                Assert.That(parked.Position, Is.EqualTo(new WorldPointMm(6_000, 0)));
            }
        }

        [Test]
        public void RallyPoint_FarFromDock_StaysIdleInManualMode()
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 30_000, out _), Is.True);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(0, 0), ShedFootprint, ConstructionMethod.Modular,
                    1000, 0, 0, true, new WorldPointMm(31_000, 0), out _),
                Is.True);
            StartCenter(server, CenterId, new WorldPointMm(12_000, 0));
            server.RegisterBlueprint(
                HarvesterBlueprint, HarvesterStats, 500, UnitKinds.Harvester, autoAcquire: false);
            server.TickOnce();
            Assert.That(server.Economy.CenterCount, Is.EqualTo(1));
            Assert.That(
                server.TrySetRallyPoint(PlayerOne, 900, new WorldPointMm(20_000, 0), out _),
                Is.True);
            Assert.That(server.TryEnqueueProduce(PlayerOne, 900, HarvesterBlueprint, 1, 0, out _), Is.True);
            server.TickOnce();
            ulong harvesterId = 921;

            server.ExecuteTicks(150);

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var parked), Is.True);
            Assert.That(parked.Position, Is.EqualTo(new WorldPointMm(20_000, 0)),
                "a rally point far from any dock leaves the harvester parked there");
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // 6 — deferred 1B commands intercept only at the execution tick
        // ------------------------------------------------------------------

        [Test]
        public void DeferredMove_FutureTick_DoesNotFreeSlotBeforeTick_InterruptsAtTick()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong[] harvesters = SpawnHarvesters(server, 5, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);
            ulong loader = harvesters[0];
            ulong waiter = harvesters[4];
            Assert.That(server.Economy.TryGetHarvesterState(loader, out var before), Is.True);
            Assert.That(before.State, Is.EqualTo(HarvesterState.Loading));
            Assert.That(server.TryGetUnit(new EntityId(loader), out var beforeUnit), Is.True);
            WorldPointMm loadingPosition = beforeUnit.Position;

            ulong executeTick = server.CurrentTick + 10;
            IssueMove(server, loader, 1, executeTick, new WorldPointMm(30_000, 0));
            server.ExecuteTicks(9); // T - 1

            Assert.That(server.CurrentTick, Is.EqualTo(executeTick - 1));
            Assert.That(server.Economy.TryGetHarvesterState(loader, out var beforeTick), Is.True);
            Assert.That(beforeTick.State, Is.EqualTo(HarvesterState.Loading),
                "a deferred Move must not intercept the economy before its tick");
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockBefore), Is.True);
            Assert.That(dockBefore.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(dockBefore.WaitingQueueCount, Is.EqualTo(1));
            Assert.That(server.TryGetUnit(new EntityId(loader), out var still), Is.True);
            Assert.That(still.Position, Is.EqualTo(loadingPosition));
            Assert.That(still.HasMoveTarget, Is.False);

            server.ExecuteTicks(1); // tick T

            Assert.That(server.CurrentTick, Is.EqualTo(executeTick));
            Assert.That(server.Economy.TryGetHarvesterState(loader, out var after), Is.True);
            Assert.That(after.State, Is.EqualTo(HarvesterState.Idle), "interception happens exactly at T");
            Assert.That(server.Economy.TryGetHarvesterState(waiter, out var promoted), Is.True);
            Assert.That(promoted.State, Is.EqualTo(HarvesterState.Loading));
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockAfter), Is.True);
            Assert.That(dockAfter.WaitingQueueCount, Is.EqualTo(0));
            Assert.That(server.TryGetUnit(new EntityId(loader), out var moving), Is.True);
            Assert.That(moving.Position.X, Is.GreaterThan(loadingPosition.X));
            Assert.That(moving.HasMoveTarget, Is.True);
        }

        [Test]
        public void DeferredStop_FutureTick_KeepsQueueEntryBeforeTick_RemovesAtTick()
        {
            MatchServer server = CreateDockCenterServer(DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong[] harvesters = SpawnHarvesters(server, 5, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);
            ulong waiter = harvesters[4];
            Assert.That(server.Economy.TryGetHarvesterState(waiter, out var before), Is.True);
            Assert.That(before.State, Is.EqualTo(HarvesterState.WaitSlot));
            Assert.That(server.TryGetUnit(new EntityId(waiter), out var beforeUnit), Is.True);
            WorldPointMm waitingPosition = beforeUnit.Position;

            ulong executeTick = server.CurrentTick + 10;
            IssueStop(server, waiter, 1, executeTick);
            server.ExecuteTicks(9); // T - 1

            Assert.That(server.Economy.TryGetDockState(DockId, out var dockBefore), Is.True);
            Assert.That(dockBefore.WaitingQueueCount, Is.EqualTo(1),
                "a deferred Stop must not remove the queue entry before its tick");
            Assert.That(server.Economy.TryGetHarvesterState(waiter, out var still), Is.True);
            Assert.That(still.State, Is.EqualTo(HarvesterState.WaitSlot));

            server.ExecuteTicks(1); // tick T
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockAfter), Is.True);
            Assert.That(dockAfter.WaitingQueueCount, Is.EqualTo(0), "the queue entry is removed exactly at T");
            Assert.That(server.Economy.TryGetHarvesterState(waiter, out var after), Is.True);
            Assert.That(after.State, Is.EqualTo(HarvesterState.Idle));

            server.ExecuteTicks(30);
            Assert.That(server.TryGetUnit(new EntityId(waiter), out var parked), Is.True);
            Assert.That(parked.Position, Is.EqualTo(waitingPosition), "a stopped waiter stays put");
            Assert.That(server.Economy.TryGetHarvesterState(waiter, out var stillIdle), Is.True);
            Assert.That(stillIdle.State, Is.EqualTo(HarvesterState.Idle));
        }

        // ------------------------------------------------------------------
        // 7 — center destruction with cargo
        // ------------------------------------------------------------------

        [Test]
        public void SupplyCenterDeath_WithCargo_RetargetsSecondCenter_AndCreditsOnce()
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 300, out _), Is.True);
            StartCenter(server, CenterId, new WorldPointMm(12_000, 0));
            StartCenter(server, CenterId + 5, new WorldPointMm(-12_000, 0));
            server.TickOnce();
            Assert.That(server.Economy.CenterCount, Is.EqualTo(2));
            ulong secondCenterId = CenterId + 5;
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(1_000, 0));

            TickUntil(
                server,
                () => server.Economy.TryGetHarvesterState(harvesterId, out var s) &&
                      s.State == HarvesterState.ToCenter && s.CarriedDollars == 300,
                120,
                "scenario setup: the truck must be returning with 300 dollars");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));

            KillInOneCombatTick(server, CenterId, new WorldPointMm(31_000, 0), sequence: 1);

            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var retargeted), Is.True);
            Assert.That(retargeted.State, Is.EqualTo(HarvesterState.ToCenter));
            Assert.That(retargeted.TargetCenterId, Is.EqualTo(secondCenterId),
                "the destroyed center's cargo run switched to the remaining friendly center");
            Assert.That(retargeted.CarriedDollars, Is.EqualTo(300));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0), "no payout on retarget");

            server.ExecuteTicks(200);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(300), "credits landed exactly once");
            Assert.That(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits, Is.EqualTo(300));
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var delivered), Is.True);
            Assert.That(delivered.CarriedDollars, Is.EqualTo(0));
            Assert.That(server.Economy.TryGetDockState(DockId, out var dock), Is.True);
            Assert.That(dock.RemainingDollars, Is.EqualTo(0));
        }

        [Test]
        public void SupplyCenterDeath_NoReplacement_KeepsCargoIdle_UntilNewCenter()
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 600, out _), Is.True);
            StartCenter(server, CenterId, new WorldPointMm(12_000, 0));
            server.TickOnce();
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(1_000, 0));

            TickUntil(
                server,
                () => server.Economy.TryGetHarvesterState(harvesterId, out var s) &&
                      s.State == HarvesterState.ToCenter && s.CarriedDollars == 300,
                120,
                "scenario setup: the truck must be carrying 300 dollars toward the center");

            KillInOneCombatTick(server, CenterId, new WorldPointMm(31_000, 0), sequence: 1);

            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var idle), Is.True);
            Assert.That(idle.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(idle.CarriedDollars, Is.EqualTo(300), "cargo survives the center's death");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var beforeWait), Is.True);
            WorldPointMm waiting = beforeWait.Position;
            server.ExecuteTicks(20);

            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var waitingState), Is.True);
            Assert.That(waitingState.State, Is.EqualTo(HarvesterState.Idle),
                "without a center the loaded truck idles instead of going back to a dock");
            Assert.That(waitingState.CarriedDollars, Is.EqualTo(300));
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var afterWait), Is.True);
            Assert.That(afterWait.Position, Is.EqualTo(waiting));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));

            StartCenter(server, 930, new WorldPointMm(5_000, 0));
            server.TickOnce();
            server.ExecuteTicks(3);

            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(300),
                "the stored cargo is delivered exactly once when a new center appears");
            Assert.That(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits, Is.EqualTo(300));
        }

        // ------------------------------------------------------------------
        // 8 — dock depletion: partial loads and retargeting
        // ------------------------------------------------------------------

        [TestCase(1)]
        [TestCase(150)]
        [TestCase(300)]
        public void PartialLoad_DeliversExactlyTheTakenDollars(int dockDollars)
        {
            MatchServer server = CreateDockCenterServer(
                DockId, new WorldPointMm(0, 0), dockDollars, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(1_000, 0));

            TickUntil(
                server,
                () => server.Economy.GetCredits(PlayerOne) == dockDollars &&
                      server.Economy.TryGetHarvesterState(harvesterId, out var s) &&
                      s.State == HarvesterState.Idle,
                200,
                "the partial load must be delivered and the empty dock left");

            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(dockDollars));
            Assert.That(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits, Is.EqualTo(dockDollars));
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var after), Is.True);
            Assert.That(after.CarriedDollars, Is.EqualTo(0));
            Assert.That(server.Economy.TryGetDockState(DockId, out var dock), Is.True);
            Assert.That(dock.RemainingDollars, Is.EqualTo(0), "no negative dock balance");

            server.ExecuteTicks(100);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(dockDollars),
                "no duplicate payout after the dock runs dry");
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var idle), Is.True);
            Assert.That(idle.State, Is.EqualTo(HarvesterState.Idle));
        }

        [Test]
        public void DockDepletion_ReleasesLoadingAndQueuedHarvesters_ToSecondDock()
        {
            MatchServer server = CreateBaseServer();
            ulong secondDockId = DockId + 1;
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 1, out _), Is.True);
            Assert.That(
                server.TryRegisterSupplyDock(secondDockId, new WorldPointMm(20_000, 0), 10_000, out _),
                Is.True);
            StartCenter(server, CenterId, new WorldPointMm(12_000, 0));
            server.TickOnce();
            ulong[] harvesters = SpawnHarvesters(server, 5, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetDockState(DockId, out var before), Is.True);
            Assert.That(before.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(before.WaitingQueueCount, Is.EqualTo(1));

            // 40 loading ticks from the arrival tick; the first load takes the last dollar.
            server.ExecuteTicks(40);

            Assert.That(server.Economy.TryGetDockState(DockId, out var drained), Is.True);
            Assert.That(drained.RemainingDollars, Is.EqualTo(0));
            Assert.That(drained.OccupiedSlotCount, Is.EqualTo(0), "the depleted dock released its slots");
            Assert.That(drained.WaitingQueueCount, Is.EqualTo(0), "the depleted dock released its queue");

            Assert.That(server.Economy.TryGetHarvesterState(harvesters[0], out var first), Is.True);
            Assert.That(first.State, Is.EqualTo(HarvesterState.ToCenter));
            Assert.That(first.CarriedDollars, Is.EqualTo(1), "the partial remainder is carried to the center");
            for (int index = 1; index < harvesters.Length; index++)
            {
                Assert.That(server.Economy.TryGetHarvesterState(harvesters[index], out var other), Is.True);
                Assert.That(other.State, Is.EqualTo(HarvesterState.ToDock),
                    $"harvester {index} must seek the second dock instead of waiting on an empty one");
                Assert.That(other.TargetDockId, Is.EqualTo(secondDockId));
                Assert.That(other.CarriedDollars, Is.EqualTo(0));
            }
        }

        [Test]
        public void DockDepletion_NoSecondDock_ReleasesEveryoneToIdleWithCargo()
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 1, out _), Is.True);
            ulong[] harvesters = SpawnHarvesters(server, 5, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetDockState(DockId, out var before), Is.True);
            Assert.That(before.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(before.WaitingQueueCount, Is.EqualTo(1));

            server.ExecuteTicks(40);

            Assert.That(server.Economy.TryGetDockState(DockId, out var drained), Is.True);
            Assert.That(drained.RemainingDollars, Is.EqualTo(0));
            Assert.That(drained.OccupiedSlotCount, Is.EqualTo(0));
            Assert.That(drained.WaitingQueueCount, Is.EqualTo(0));

            Assert.That(server.Economy.TryGetHarvesterState(harvesters[0], out var first), Is.True);
            Assert.That(first.State, Is.EqualTo(HarvesterState.Idle), "no center for the partial cargo — idle");
            Assert.That(first.CarriedDollars, Is.EqualTo(1));
            for (int index = 1; index < harvesters.Length; index++)
            {
                Assert.That(server.Economy.TryGetHarvesterState(harvesters[index], out var other), Is.True);
                Assert.That(other.State, Is.EqualTo(HarvesterState.Idle));
                Assert.That(other.CarriedDollars, Is.EqualTo(0));
            }

            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // 9 — harvester death: slot / queue release and promotion
        // ------------------------------------------------------------------

        [Test]
        public void HarvesterDeath_InLoading_PromotesQueueHeadAndFreesSlot()
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 30_000, out _), Is.True);
            ulong[] harvesters = SpawnHarvesters(server, 5, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetHarvesterState(harvesters[0], out var before), Is.True);
            Assert.That(before.State, Is.EqualTo(HarvesterState.Loading));
            Assert.That(server.Economy.TryGetHarvesterState(harvesters[4], out var waiterBefore), Is.True);
            Assert.That(waiterBefore.State, Is.EqualTo(HarvesterState.WaitSlot));

            KillInOneCombatTick(server, harvesters[0], new WorldPointMm(19_500, 0), sequence: 1);

            Assert.That(server.Economy.HarvesterCount, Is.EqualTo(4));
            Assert.That(server.Economy.TryGetHarvesterState(harvesters[0], out _), Is.False);
            Assert.That(server.Economy.TryGetHarvesterState(harvesters[4], out var promoted), Is.True);
            Assert.That(promoted.State, Is.EqualTo(HarvesterState.Loading),
                "the queued harvester occupied the freed slot in the death tick");
            Assert.That(server.Economy.TryGetDockState(DockId, out var dock), Is.True);
            Assert.That(dock.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(dock.WaitingQueueCount, Is.EqualTo(0));
            Assert.That(dock.RemainingDollars, Is.EqualTo(30_000), "no posthumous withdrawal");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
        }

        [Test]
        public void HarvesterDeath_InWaitSlot_RemovesQueueEntry_NextWaiterPromoted()
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 30_000, out _), Is.True);
            ulong[] harvesters = SpawnHarvesters(server, 6, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);
            Assert.That(server.Economy.TryGetDockState(DockId, out var before), Is.True);
            Assert.That(before.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(before.WaitingQueueCount, Is.EqualTo(2));

            KillInOneCombatTick(server, harvesters[4], new WorldPointMm(19_500, 0), sequence: 1);

            Assert.That(server.Economy.HarvesterCount, Is.EqualTo(5));
            Assert.That(server.Economy.TryGetHarvesterState(harvesters[4], out _), Is.False);
            Assert.That(server.Economy.TryGetDockState(DockId, out var afterWaitDeath), Is.True);
            Assert.That(afterWaitDeath.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(afterWaitDeath.WaitingQueueCount, Is.EqualTo(1), "its queue entry was removed");
            Assert.That(server.Economy.TryGetHarvesterState(harvesters[5], out var survivor), Is.True);
            Assert.That(survivor.State, Is.EqualTo(HarvesterState.WaitSlot));

            KillInOneCombatTick(server, harvesters[0], new WorldPointMm(19_500, 0), sequence: 2);

            Assert.That(server.Economy.HarvesterCount, Is.EqualTo(4));
            Assert.That(server.Economy.TryGetDockState(DockId, out var afterSlotDeath), Is.True);
            Assert.That(afterSlotDeath.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(afterSlotDeath.WaitingQueueCount, Is.EqualTo(0));
            Assert.That(server.Economy.TryGetHarvesterState(harvesters[5], out var promoted), Is.True);
            Assert.That(promoted.State, Is.EqualTo(HarvesterState.Loading),
                "the remaining waiter took the freed loading slot");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // 10 — autonomous cycle, single-step bound and exact credits
        // ------------------------------------------------------------------

        [Test]
        public void AutonomousCycle_CreditsExactly300PerUnload_AndMovesAtMostOneStepPerTick()
        {
            MatchServer server = CreateDockCenterServer(
                DockId, new WorldPointMm(0, 0), 600, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(1_000, 0));

            int creditsBefore = 0;
            int unloadEvents = 0;
            int previousX = 1_000;
            int previousZ = 0;
            for (int tick = 0; tick < 220; tick++)
            {
                server.TickOnce();

                Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var snapshot), Is.True);
                long dx = (long)snapshot.Position.X - previousX;
                long dz = (long)snapshot.Position.Z - previousZ;
                Assert.That(
                    dx * dx + dz * dz,
                    Is.LessThanOrEqualTo(500L * 500L),
                    $"tick {tick}: more than one 500 mm movement step");
                previousX = snapshot.Position.X;
                previousZ = snapshot.Position.Z;

                int credits = server.Economy.GetCredits(PlayerOne);
                if (credits != creditsBefore)
                {
                    Assert.That(credits - creditsBefore, Is.EqualTo(300),
                        $"tick {tick}: an unload credits exactly capacityDollars");
                    Assert.That(
                        credits,
                        Is.EqualTo(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits),
                        "balance and TotalHarvestedCredits grow together");
                    creditsBefore = credits;
                    unloadEvents++;
                }
            }

            Assert.That(unloadEvents, Is.EqualTo(2), "two full loads from the 600-dollar dock");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(600));
            Assert.That(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits, Is.EqualTo(600));
            Assert.That(server.Economy.TryGetDockState(DockId, out var dock), Is.True);
            Assert.That(dock.RemainingDollars, Is.EqualTo(0));
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Idle));
        }

        // ------------------------------------------------------------------
        // 11 — zero-GC hot path with active harvesting and manual orders
        // ------------------------------------------------------------------

        [Test]
        public void AdvanceEconomyAndMoveUnits_WithActiveHarvestingAndManualOrders_IsAllocationFree()
        {
            MatchServer server = CreateDockCenterServer(
                DockId, new WorldPointMm(0, 0), 60_000, CenterId, new WorldPointMm(12_000, 0));
            ulong[] harvesters = SpawnHarvesters(server, 6, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(200); // JIT warmup and steady harvesting

            ulong executeTick = server.CurrentTick + 20;
            IssueMove(server, harvesters[0], 1, executeTick, new WorldPointMm(30_000, 0));
            IssueStop(server, harvesters[1], 2, executeTick + 5);

            Assert.That(
                () => server.ExecuteTicks(60),
                GcAssert.Not.AllocatingGCMemory(),
                "AdvanceEconomy + MoveUnits + manual harvester interception must allocate nothing");

            Assert.That(server.Economy.HarvesterCount, Is.EqualTo(6), "the trucks survived the run");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.GreaterThan(0), "sanity: harvesting was active");
            Assert.That(server.TryGetUnit(new EntityId(harvesters[0]), out var ordered), Is.True);
            Assert.That(ordered.Position.X, Is.GreaterThan(1_000), "the manual Move executed inside the measured ticks");
        }

        // ------------------------------------------------------------------
        // 12 — 21..24 harvesters at one dock (4 slots + 16 queue)
        // ------------------------------------------------------------------

        [Test]
        public void DockOverflow_24Harvesters_FourSlotsSixteenQueued_OverflowWaitersStayWaiting()
        {
            MatchServer server = CreateBaseServer();
            Assert.That(server.TryRegisterSupplyDock(DockId, new WorldPointMm(0, 0), 100_000, out _), Is.True);
            StartCenter(server, CenterId, new WorldPointMm(12_000, 0));
            server.TickOnce();
            ulong[] harvesters = SpawnHarvesters(server, 24, new WorldPointMm(1_000, 0));
            server.ExecuteTicks(2);

            Assert.That(server.Economy.TryGetDockState(DockId, out var full), Is.True);
            Assert.That(full.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(full.WaitingQueueCount, Is.EqualTo(16), "four slots + sixteen queue entries");

            for (int index = 0; index < 20; index++)
            {
                Assert.That(
                    server.Economy.TryGetHarvesterState(harvesters[index], out var state), Is.True);
                Assert.That(
                    state.State,
                    Is.Not.EqualTo(HarvesterState.Idle),
                    $"harvester {index} is served by the dock");
            }

            for (int index = 20; index < 24; index++)
            {
                Assert.That(server.Economy.TryGetHarvesterState(harvesters[index], out var overflow), Is.True);
                Assert.That(overflow.State, Is.EqualTo(HarvesterState.WaitSlot),
                    "queue overflow harvesters wait unqueued");
            }

            // Four loading batches serve the 20 slot/queue harvesters; the four
            // unqueued overflow waiters are never promoted on this non-empty dock.
            server.ExecuteTicks(320);

            for (int index = 20; index < 24; index++)
            {
                Assert.That(server.Economy.TryGetHarvesterState(harvesters[index], out var stuck), Is.True);
                Assert.That(stuck.State, Is.EqualTo(HarvesterState.WaitSlot),
                    "base behaviour documented in the report: beyond 16 waiters stay unqueued indefinitely");
            }

            Assert.That(server.Economy.TryGetDockState(DockId, out var after), Is.True);
            Assert.That(after.RemainingDollars, Is.GreaterThan(0), "the dock itself never ran dry");
        }

        // ------------------------------------------------------------------
        // 13 — review follow-up: depleted dock retarget uses actual position
        // ------------------------------------------------------------------

        [TestCase(true)]
        [TestCase(false)]
        public void DockDepletion_RetargetsNearestFromActualPosition_BothEntityOrders(bool aFirst)
        {
            const ulong LeftDockId = DockId + 1;
            const ulong RightDockId = DockId + 2;
            MatchServer server = CreateDockCenterServer(
                DockId, new WorldPointMm(0, 0), 300, CenterId, new WorldPointMm(12_000, 0));
            Assert.That(
                server.TryRegisterSupplyDock(LeftDockId, new WorldPointMm(-41_500, 0), 30_000, out _),
                Is.True);
            Assert.That(
                server.TryRegisterSupplyDock(RightDockId, new WorldPointMm(55_000, 0), 30_000, out _),
                Is.True);

            ulong a;
            ulong b;
            if (aFirst)
            {
                a = SpawnHarvester(server, new WorldPointMm(27_000, 0));
                b = SpawnHarvester(server, new WorldPointMm(1_000, 0));
            }
            else
            {
                b = SpawnHarvester(server, new WorldPointMm(1_000, 0));
                a = SpawnHarvester(server, new WorldPointMm(27_000, 0));
            }

            server.ExecuteTicks(41);
            Assert.That(server.CurrentTick, Is.EqualTo(42));
            Assert.That(server.TryGetUnit(new EntityId(a), out var beforeDrain), Is.True);
            Assert.That(beforeDrain.Position, Is.EqualTo(new WorldPointMm(7_000, 0)));
            Assert.That(server.Economy.TryGetDockState(DockId, out var dockBefore), Is.True);
            Assert.That(dockBefore.RemainingDollars, Is.EqualTo(300), "scenario setup: B has not taken the load yet");
            Assert.That(dockBefore.OccupiedSlotCount, Is.EqualTo(1), "scenario setup: B is inside its loading slot");
            Assert.That(dockBefore.WaitingQueueCount, Is.EqualTo(0));

            server.TickOnce(); // tick 43: B drains dock 910, A's scheduled step is retargeted

            Assert.That(server.CurrentTick, Is.EqualTo(43));
            Assert.That(server.Economy.TryGetDockState(DockId, out var drained), Is.True);
            Assert.That(drained.RemainingDollars, Is.EqualTo(0));
            Assert.That(drained.OccupiedSlotCount, Is.EqualTo(0), "the drained dock released its slot");
            Assert.That(drained.WaitingQueueCount, Is.EqualTo(0), "the drained dock released its queue");
            Assert.That(server.Economy.TryGetHarvesterState(b, out var bLoaded), Is.True);
            Assert.That(bLoaded.State, Is.EqualTo(HarvesterState.ToCenter));
            Assert.That(bLoaded.CarriedDollars, Is.EqualTo(300), "B keeps the full load");

            Assert.That(server.TryGetUnit(new EntityId(a), out var aAfterDrain), Is.True);
            Assert.That(server.Economy.TryGetHarvesterState(a, out var aState), Is.True);
            Assert.That(aState.State, Is.EqualTo(HarvesterState.ToDock));
            Assert.That(aState.TargetDockId, Is.EqualTo(RightDockId),
                "the replacement dock must be nearest to the actual position");
            Assert.That(aAfterDrain.Position.X, Is.GreaterThanOrEqualTo(7_000),
                "the cancelled prediction must not roll the roster back");
            Assert.That(aAfterDrain.Position.X, Is.LessThanOrEqualTo(7_500),
                "at most one 500 mm step on the depletion tick");

            HarvesterSyncEntry aMirror = RegistryHarvester(server, a);
            Assert.That(aMirror.Position, Is.EqualTo(aAfterDrain.Position),
                "registry decision, mirror position and roster position must agree");
            Assert.That(RegistryHarvester(server, b).Position, Is.EqualTo(new WorldPointMm(500, 0)));

            long dxToLeft = (long)aAfterDrain.Position.X + 41_500;
            long dxToRight = (long)aAfterDrain.Position.X - 55_000;
            Assert.That(
                dxToRight * dxToRight,
                Is.LessThan(dxToLeft * dxToLeft),
                "the chosen dock must be the nearest available one from the actual point");

            int previousX = aAfterDrain.Position.X;
            for (int tick = 0; tick < 11; tick++)
            {
                server.TickOnce();
                Assert.That(server.TryGetUnit(new EntityId(a), out var step), Is.True);
                int deltaX = step.Position.X - previousX;
                Assert.That(deltaX, Is.GreaterThanOrEqualTo(0), "A must not roll back toward the depleted dock");
                Assert.That(deltaX, Is.LessThanOrEqualTo(500), "A must respect the speed limit");
                previousX = step.Position.X;
                Assert.That(RegistryHarvester(server, a).Position, Is.EqualTo(step.Position),
                    "registry mirror and roster must stay consistent on every tick");
                Assert.That(server.Economy.TryGetHarvesterState(a, out var following), Is.True);
                Assert.That(following.TargetDockId, Is.EqualTo(RightDockId));
            }

            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(300),
                "B's 300 dollars are credited exactly once");
            Assert.That(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits, Is.EqualTo(300));
            Assert.That(server.Economy.TryGetHarvesterState(b, out var bDelivered), Is.True);
            Assert.That(bDelivered.CarriedDollars, Is.EqualTo(0));
        }

        // ------------------------------------------------------------------
        // 14 — review follow-up: lost Attack target is not a Move completion
        // ------------------------------------------------------------------

        [Test]
        public void ManualAttack_TargetLost_StaysManualWithoutAutoResume_ThenNewMoveResumes()
        {
            MatchServer server = CreateDockCenterServer(
                DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(20_000, 0));
            EntityId ally = server.SpawnUnit(
                PlayerOne, new CombatStats(1_000, 100, 20_000, 1), new WorldPointMm(3_000, 0), 500,
                autoAcquire: false, unitKind: UnitKinds.Tank);
            EntityId enemy = server.SpawnUnit(
                PlayerTwo, new CombatStats(1, 1, 1_000, 1), new WorldPointMm(1_000, 0), 500,
                autoAcquire: false, unitKind: UnitKinds.Tank);

            IssueAttack(server, 1, server.CurrentTick + 1, new[] { new EntityId(harvesterId), ally }, enemy);
            server.TickOnce(); // tick 2: both execute Attack, ally kills the 1 HP target
            Assert.That(server.TryGetUnit(enemy, out var deadEnemy), Is.True);
            Assert.That(deadEnemy.CurrentHealth, Is.EqualTo(0), "scenario setup: the ally killed the target");

            server.TickOnce(); // tick 3: the invalid target is cleared, pursuit still owns the last known point
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var chasing), Is.True);
            Assert.That(chasing.AttackTarget.IsValid, Is.False, "AttackTarget is cleared after the target dies");
            Assert.That(chasing.HasMoveTarget, Is.True, "the pursuit keeps moving to the last known point");
            Assert.That(chasing.MoveTarget, Is.EqualTo(new WorldPointMm(1_000, 0)));

            server.ExecuteTicks(37); // tick 40: had the pursuit resumed harvesting, the FSM would already be ToDock
            Assert.That(server.CurrentTick, Is.EqualTo(40));
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var atTick40), Is.True);
            Assert.That(atTick40.State, Is.EqualTo(HarvesterState.Idle),
                "losing an Attack target must not resume harvesting");

            server.ExecuteTicks(180); // tick 220
            Assert.That(server.CurrentTick, Is.EqualTo(220));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));
            Assert.That(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits, Is.EqualTo(0));
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var parked), Is.True);
            Assert.That(parked.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var parkedUnit), Is.True);
            Assert.That(parkedUnit.Position, Is.EqualTo(new WorldPointMm(1_000, 0)));
            Assert.That(parkedUnit.HasMoveTarget, Is.False);

            // Positive control: an explicit new Move near the dock resumes harvesting.
            IssueMove(server, harvesterId, 2, server.CurrentTick, new WorldPointMm(4_000, 0));
            server.ExecuteTicks(120);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.GreaterThanOrEqualTo(300),
                "a new explicit Move ending near the dock resumes auto-harvesting");
            Assert.That(
                server.Economy.GetCredits(PlayerOne),
                Is.EqualTo(server.Economy.GetPlayerState(PlayerOne).TotalHarvestedCredits));
        }

        [Test]
        public void ManualAttack_TargetLostNearDock_StaysManualUntilExplicitMove()
        {
            MatchServer server = CreateDockCenterServer(
                DockId, new WorldPointMm(0, 0), 30_000, CenterId, new WorldPointMm(12_000, 0));
            ulong harvesterId = SpawnHarvester(server, new WorldPointMm(3_000, 0));
            EntityId ally = server.SpawnUnit(
                PlayerOne, new CombatStats(1_000, 100, 20_000, 1), new WorldPointMm(2_000, 0), 500,
                autoAcquire: false, unitKind: UnitKinds.Tank);
            EntityId enemy = server.SpawnUnit(
                PlayerTwo, new CombatStats(1, 1, 1_000, 1), new WorldPointMm(1_000, 0), 500,
                autoAcquire: false, unitKind: UnitKinds.Tank);

            IssueAttack(server, 1, server.CurrentTick + 1, new[] { new EntityId(harvesterId), ally }, enemy);
            server.ExecuteTicks(80);

            Assert.That(server.TryGetUnit(new EntityId(harvesterId), out var parked), Is.True);
            Assert.That(parked.AttackTarget.IsValid, Is.False);
            Assert.That(parked.Position, Is.EqualTo(new WorldPointMm(1_000, 0)));
            Assert.That(server.Economy.TryGetHarvesterState(harvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Idle),
                "even inside the dock radius a lost Attack target stays manual");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0));

            IssueMove(server, harvesterId, 2, server.CurrentTick, new WorldPointMm(4_000, 0));
            server.ExecuteTicks(120);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.GreaterThanOrEqualTo(300),
                "only the explicit new Move resumes harvesting near the dock");
        }

        // ------------------------------------------------------------------
        // 15 — review follow-up: real catalog Chinook 109 via factory 114
        // ------------------------------------------------------------------

        [Test]
        public void RealCatalogChinook109_Factory114DeferredProduce_MovesTo10000AndStops()
        {
            IBlueprintCatalog catalog = DefaultBlueprintCatalog.Create();
            Assert.That(catalog.TryGet(new BlueprintId(111), out var reactorDefinition), Is.True);
            Assert.That(catalog.TryGet(new BlueprintId(114), out var factoryDefinition), Is.True);
            Assert.That(catalog.TryGet(new BlueprintId(109), out var chinookDefinition), Is.True);
            Assert.That(chinookDefinition.LegacyKind, Is.EqualTo(UnitKinds.Harvester));

            var server = new MatchServer();
            server.SpawnUnit(PlayerTwo, PassiveStats, new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 5_000);

            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 850, new WorldPointMm(-12_000, 0),
                    new BuildingFootprint(
                        reactorDefinition.FootprintWidthCells * 500,
                        reactorDefinition.FootprintHeightCells * 500),
                    ConstructionMethod.Modular, 1000, 0,
                    reactorDefinition.PowerProduction - reactorDefinition.PowerConsumption,
                    false, null, UnitKinds.BaseStructure, 111, out var reactorRejection),
                Is.True, $"reactor start failed: {reactorRejection}");
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 900, new WorldPointMm(0, 0),
                    new BuildingFootprint(
                        factoryDefinition.FootprintWidthCells * 500,
                        factoryDefinition.FootprintHeightCells * 500),
                    ConstructionMethod.Modular, 1000, 0,
                    factoryDefinition.PowerProduction - factoryDefinition.PowerConsumption,
                    true, new WorldPointMm(5_000, 0), UnitKinds.BaseStructure, 114, out var factoryRejection),
                Is.True, $"factory start failed: {factoryRejection}");
            server.TickOnce();
            Assert.That(server.Production.TryGetBuildingState(900, out _), Is.True);

            int creditsBefore = server.Economy.GetCredits(PlayerOne);
            ulong produceTick = server.CurrentTick + 2;
            Assert.That(
                server.TryScheduleProduction(
                    new CommandHeader(PlayerOne, 1, produceTick, GameCommandType.Produce),
                    new EntityId(900),
                    new BlueprintId(109)),
                Is.EqualTo(MatchCommandRejection.None));

            server.ExecuteTicks(1); // still before the requested Produce tick
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "a deferred Produce debits nothing before its execution tick");
            Assert.That(
                server.Production.TryGetBuildingState(900, out var beforeTick) &&
                beforeTick.QueueCount == 0,
                Is.True, "a deferred Produce queues nothing before its execution tick");

            server.TickOnce(); // Produce executes: debit 1400 and enqueue one Chinook
            Assert.That(server.CurrentTick, Is.EqualTo(produceTick));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore - 1_400),
                "the catalog cost of blueprint 109 is debited once");
            Assert.That(
                server.Production.TryGetBuildingState(900, out var queued) && queued.QueueCount == 1,
                Is.True);

            TickUntil(
                server,
                () => server.Economy.HarvesterCount == 1,
                400,
                "factory 114 must complete the 300-tick Chinook 109 through AdvanceProduction");
            ulong chinookId = 901; // passive=1, reactor=850, factory=900, produced truck=901
            Assert.That(server.TryGetUnit(new EntityId(chinookId), out var spawned), Is.True);
            Assert.That(spawned.Owner, Is.EqualTo(PlayerOne));
            Assert.That(spawned.UnitKind, Is.EqualTo(UnitKinds.Harvester));
            Assert.That(spawned.BlueprintId, Is.EqualTo(109));
            Assert.That(spawned.Position, Is.EqualTo(new WorldPointMm(5_000, 0)),
                "the Chinook leaves through the factory exit point");
            Assert.That(server.Economy.TryGetHarvesterState(chinookId, out var registered), Is.True,
                "AdvanceProduction registered the produced Chinook in the supply economy");
            Assert.That(registered.State, Is.EqualTo(HarvesterState.Idle));
            int creditsAtSpawn = server.Economy.GetCredits(PlayerOne);

            IssueMove(server, chinookId, 2, server.CurrentTick, new WorldPointMm(10_000, 0));
            int previousX = spawned.Position.X;
            bool arrived = false;
            for (int tick = 0; tick < 30 && !arrived; tick++)
            {
                server.TickOnce();
                Assert.That(server.TryGetUnit(new EntityId(chinookId), out var step), Is.True);
                int deltaX = step.Position.X - previousX;
                Assert.That(deltaX, Is.GreaterThanOrEqualTo(0), $"tick {tick}: the Chinook rolled back");
                Assert.That(deltaX, Is.LessThanOrEqualTo(chinookDefinition.SpeedMmPerTick),
                    $"tick {tick}: the Chinook exceeded its catalog speed");
                previousX = step.Position.X;
                arrived = !step.HasMoveTarget && step.Position == new WorldPointMm(10_000, 0);
            }

            Assert.That(arrived, Is.True, "the Chinook must reach X=10 000");
            Assert.That(server.TryGetUnit(new EntityId(chinookId), out var arrivedUnit), Is.True);
            Assert.That(arrivedUnit.Position, Is.EqualTo(new WorldPointMm(10_000, 0)));
            Assert.That(arrivedUnit.HasMoveTarget, Is.False);
            Assert.That(server.Economy.TryGetHarvesterState(chinookId, out var parked), Is.True);
            Assert.That(parked.State, Is.EqualTo(HarvesterState.Idle));

            server.ExecuteTicks(120);
            Assert.That(server.TryGetUnit(new EntityId(chinookId), out var stopped), Is.True);
            Assert.That(stopped.Position, Is.EqualTo(new WorldPointMm(10_000, 0)),
                "with no resource points the Chinook stays at the destination");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsAtSpawn),
                "no resource points means no harvesting credits");
        }

        // ------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------

        private static MatchServer CreateBaseServer()
        {
            var server = new MatchServer();
            server.SpawnUnit(PlayerTwo, PassiveStats, new WorldPointMm(-150_000, 0), 500);
            return server;
        }

        private static MatchServer CreateDockCenterServer(
            ulong dockId,
            WorldPointMm dockPosition,
            int dockDollars,
            ulong centerId,
            WorldPointMm centerPosition)
        {
            MatchServer server = CreateBaseServer();
            Assert.That(
                server.TryRegisterSupplyDock(dockId, dockPosition, dockDollars, out var rejection),
                Is.True, $"dock registration failed: {rejection}");
            StartCenter(server, centerId, centerPosition);
            server.TickOnce();
            Assert.That(server.Economy.CenterCount, Is.EqualTo(1), "scenario setup: the center must be registered");
            return server;
        }

        private static void StartCenter(MatchServer server, ulong centerId, WorldPointMm position)
        {
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, centerId, position, ShedFootprint, ConstructionMethod.Modular,
                    1000, 0, 0, false, null, UnitKinds.SupplyCenter, out var rejection),
                Is.True, $"center start failed: {rejection}");
        }

        private static ulong SpawnHarvester(
            MatchServer server,
            WorldPointMm position,
            bool autoAcquire = false,
            int speedMmPerTick = 500)
        {
            EntityId entity = server.SpawnUnit(
                PlayerOne, HarvesterStats, position, speedMmPerTick, autoAcquire,
                UnitKinds.Harvester, HarvesterBlueprint);
            Assert.That(
                server.Economy.TryRegisterHarvester(
                    entity.Value,
                    PlayerOne,
                    position,
                    speedMmPerTick,
                    SimulationConstants.DefaultHarvesterCapacityDollars,
                    out var rejection),
                Is.True, $"harvester registration failed: {rejection}");
            return entity.Value;
        }

        private static ulong[] SpawnHarvesters(MatchServer server, int count, WorldPointMm position)
        {
            var ids = new ulong[count];
            for (int index = 0; index < count; index++)
            {
                ids[index] = SpawnHarvester(server, position);
            }

            return ids;
        }

        private static void IssueMove(
            MatchServer server,
            ulong entityId,
            uint sequence,
            ulong requestedTick,
            WorldPointMm destination)
        {
            Assert.That(
                server.TryEnqueueMove(
                    new CommandHeader(PlayerOne, sequence, requestedTick, GameCommandType.Move),
                    new[] { new EntityId(entityId) },
                    destination,
                    new FormationSpec(1, 2000, CardinalFacing.North)),
                Is.EqualTo(MatchCommandRejection.None));
        }

        private static void IssueStop(
            MatchServer server,
            ulong entityId,
            uint sequence,
            ulong requestedTick)
        {
            Assert.That(
                server.TryEnqueueStop(
                    new CommandHeader(PlayerOne, sequence, requestedTick, GameCommandType.Stop),
                    new[] { new EntityId(entityId) }),
                Is.EqualTo(MatchCommandRejection.None));
        }

        private static void IssueAttack(
            MatchServer server,
            uint sequence,
            ulong requestedTick,
            EntityId[] attackers,
            EntityId target)
        {
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerOne, sequence, requestedTick, GameCommandType.Attack),
                    attackers,
                    target),
                Is.EqualTo(MatchCommandRejection.None));
        }

        private static HarvesterSyncEntry RegistryHarvester(MatchServer server, ulong entityId)
        {
            var buffer = new HarvesterSyncEntry[SimulationConstants.MaxHarvesters];
            int count = server.Economy.CopyHarvesterSync(buffer);
            for (int index = 0; index < count; index++)
            {
                if (buffer[index].EntityId == entityId)
                {
                    return buffer[index];
                }
            }

            Assert.Fail($"registry harvester {entityId} not found");
            return default;
        }

        private static void KillInOneCombatTick(
            MatchServer server,
            ulong targetId,
            WorldPointMm attackerPosition,
            uint sequence)
        {
            EntityId attacker = server.SpawnUnit(
                PlayerTwo, new CombatStats(1_000_000, 100_000, 20_000, 1), attackerPosition, 500,
                autoAcquire: false);
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(PlayerTwo, sequence, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker },
                    new EntityId(targetId)),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(
                server.TryGetUnit(new EntityId(targetId), out var dead) && dead.CurrentHealth == 0,
                Is.True, "scenario setup: the attack must have destroyed the target");
        }

        private static void TickUntil(
            MatchServer server,
            Func<bool> condition,
            int maxTicks,
            string message)
        {
            for (int tick = 0; tick < maxTicks && !condition(); tick++)
            {
                server.TickOnce();
            }

            Assert.That(condition(), Is.True, message);
        }
    }
}
