using System;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using NUnit.Framework;
using UnityEngine.TestTools.Constraints;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Economy
{
    /// <summary>
    /// Audit finding 11 (P1): the external-movement contract of
    /// <see cref="SupplyEconomyRegistry"/> keeps the autonomous Core API intact
    /// while letting the server own <c>UnitRecord.Position</c>. Positions are
    /// fed in before the advance, the FSM still predicts one step so its tick
    /// timing does not shift, and the auto-move request is what the server
    /// applies to the roster.
    /// </summary>
    [TestFixture]
    public sealed class SupplyEconomyExternalMovementTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);

        private const ulong DockId = 100;

        private const ulong CenterId = 200;

        private const ulong HarvesterId = 300;

        [Test]
        public void AutonomousFirstTick_StillTransitionsWithoutMoving()
        {
            SupplyEconomyRegistry registry = CreateFullCycleRegistry();

            registry.AdvanceTick();

            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.ToDock), "first tick seeks the dock");
            Assert.That(PositionOf(registry, HarvesterId), Is.EqualTo(new WorldPointMm(10_000, 0)),
                "the transition tick never moves (no one-tick timing shift)");
            Assert.That(MoveTargetOf(registry, HarvesterId).HasAutoMoveTarget, Is.False,
                "an autonomous transition tick reports no external step either");
        }

        [Test]
        public void ExternalAdvance_TransitionTickReportsNoMove_NextTickReportsDockTarget()
        {
            SupplyEconomyRegistry registry = CreateFullCycleRegistry();

            Sync(registry, HarvesterId, new WorldPointMm(10_000, 0));
            registry.AdvanceTick();
            Assert.That(MoveTargetOf(registry, HarvesterId).HasAutoMoveTarget, Is.False);

            // The server's MoveUnits did not move on the transition tick, so the
            // next sync feeds the same point back; the FSM then predicts its
            // first 500 mm step and reports the dock as the auto target.
            Sync(registry, HarvesterId, new WorldPointMm(10_000, 0));
            registry.AdvanceTick();

            HarvesterMoveTargetEntry target = MoveTargetOf(registry, HarvesterId);
            Assert.That(target.HasAutoMoveTarget, Is.True);
            Assert.That(target.AutoMoveTarget, Is.EqualTo(new WorldPointMm(0, 0)));
            Assert.That(PositionOf(registry, HarvesterId), Is.EqualTo(new WorldPointMm(9_500, 0)),
                "the FSM mirror predicts the same single step");
        }

        [Test]
        public void ExternalAdvance_FeedsAuthoritativePositionIntoArrivalDecision()
        {
            SupplyEconomyRegistry registry = CreateFullCycleRegistry();
            Sync(registry, HarvesterId, new WorldPointMm(10_000, 0));
            registry.AdvanceTick(); // Idle -> ToDock

            // The server moved the harvester manually to 6 500 mm on the
            // transition tick; the registry must use that authoritative point.
            Sync(registry, HarvesterId, new WorldPointMm(6_500, 0));
            registry.AdvanceTick();

            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Loading),
                "6 500 - 500 lands on the 6 000 mm radius on the canonical arrival tick");
            HarvesterMoveTargetEntry target = MoveTargetOf(registry, HarvesterId);
            Assert.That(target.HasAutoMoveTarget, Is.True, "the arrival step is still executed by MoveUnits");
            Assert.That(target.AutoMoveTarget, Is.EqualTo(new WorldPointMm(0, 0)));
            Assert.That(PositionOf(registry, HarvesterId), Is.EqualTo(new WorldPointMm(6_000, 0)));
        }

        [Test]
        public void ExternalAdvance_LoadingTickReportsNoMove()
        {
            SupplyEconomyRegistry registry = CreateArrivedAtDockRegistry();

            Sync(registry, HarvesterId, new WorldPointMm(6_000, 0));
            registry.AdvanceTick();

            Assert.That(MoveTargetOf(registry, HarvesterId).HasAutoMoveTarget, Is.False,
                "loading is stationary; the residual auto target must be cleared");
        }

        [Test]
        public void TryBeginManualControl_OnLoading_FreesSlotPromotesHeadAndKeepsCargo()
        {
            SupplyEconomyRegistry registry = CreateFiveHarvesterQueueRegistry(out ulong waiterId);
            AdvanceToLoaders(registry);

            Assert.That(registry.TryGetDockState(DockId, out var before), Is.True);
            Assert.That(before.OccupiedSlotCount, Is.EqualTo(4));
            Assert.That(before.WaitingQueueCount, Is.EqualTo(1));
            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var loading), Is.True);
            Assert.That(loading.State, Is.EqualTo(HarvesterState.Loading));

            Assert.That(registry.TryBeginManualControl(HarvesterId), Is.True);

            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var manual), Is.True);
            Assert.That(manual.State, Is.EqualTo(HarvesterState.Idle), "the loading timer is cancelled");
            Assert.That(manual.LoadingTicksRemaining, Is.EqualTo(0));
            Assert.That(manual.CarriedDollars, Is.EqualTo(loading.CarriedDollars), "cargo is preserved");
            Assert.That(registry.TryGetDockState(DockId, out var after), Is.True);
            Assert.That(after.OccupiedSlotCount, Is.EqualTo(4), "the waiter took the freed slot");
            Assert.That(after.WaitingQueueCount, Is.EqualTo(0), "the queue head was promoted");
            Assert.That(registry.TryGetHarvesterState(waiterId, out var promoted), Is.True);
            Assert.That(promoted.State, Is.EqualTo(HarvesterState.Loading));
            Assert.That(MoveTargetOf(registry, HarvesterId).HasAutoMoveTarget, Is.False);
        }

        [Test]
        public void TryBeginManualControl_OnWaitSlot_RemovesEntryPreservingOrder()
        {
            SupplyEconomyRegistry registry = CreateSixHarvesterQueueRegistry(out ulong firstWaiter, out ulong secondWaiter);
            AdvanceToLoaders(registry);

            Assert.That(registry.TryGetHarvesterState(firstWaiter, out var firstBefore), Is.True);
            Assert.That(firstBefore.State, Is.EqualTo(HarvesterState.WaitSlot));
            Assert.That(registry.TryGetHarvesterState(secondWaiter, out var secondBefore), Is.True);
            Assert.That(secondBefore.State, Is.EqualTo(HarvesterState.WaitSlot));

            Assert.That(registry.TryBeginManualControl(firstWaiter), Is.True);

            Assert.That(registry.TryGetDockState(DockId, out var dock), Is.True);
            Assert.That(dock.WaitingQueueCount, Is.EqualTo(1), "only the second waiter remains queued");
            Assert.That(registry.TryGetHarvesterState(firstWaiter, out var firstAfter), Is.True);
            Assert.That(firstAfter.State, Is.EqualTo(HarvesterState.Idle));
            Assert.That(registry.TryGetHarvesterState(secondWaiter, out var secondAfter), Is.True);
            Assert.That(secondAfter.State, Is.EqualTo(HarvesterState.WaitSlot));

            // Free a slot: the surviving waiter (second) is the next promoted.
            Assert.That(registry.TryBeginManualControl(HarvesterId), Is.True);
            Assert.That(registry.TryGetHarvesterState(secondWaiter, out var promoted), Is.True);
            Assert.That(promoted.State, Is.EqualTo(HarvesterState.Loading),
                "order is preserved after compaction — the second waiter moved to the head");
        }

        [Test]
        public void ManualControl_IsSkippedByAdvanceTick_AndResumesOnlyInsideRadius()
        {
            SupplyEconomyRegistry registry = CreateFullCycleRegistry();
            Sync(registry, HarvesterId, new WorldPointMm(10_000, 0));
            registry.AdvanceTick();

            Assert.That(registry.TryBeginManualControl(HarvesterId), Is.True);
            for (int tick = 0; tick < 100; tick++)
            {
                registry.AdvanceTick();
            }

            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var manual), Is.True);
            Assert.That(manual.State, Is.EqualTo(HarvesterState.Idle), "manual idle is never auto-resumed by AdvanceTick");
            Assert.That(MoveTargetOf(registry, HarvesterId).HasAutoMoveTarget, Is.False);
            Assert.That(registry.GetCredits(PlayerOne), Is.EqualTo(0));

            // 6 001 mm from the dock: outside the interaction radius.
            Assert.That(registry.TryResumeAfterManualMove(HarvesterId, new WorldPointMm(6_001, 0)), Is.False);
            Assert.That(registry.TryResumeAfterManualMove(HarvesterId, new WorldPointMm(6_000, 0)), Is.True);

            registry.AdvanceTick(); // Idle -> ToDock transition
            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var resumed), Is.True);
            Assert.That(resumed.State, Is.EqualTo(HarvesterState.ToDock));
        }

        [Test]
        public void TryResumeAfterManualMove_WithCargo_UsesOwnCenterRadiusBoundaries()
        {
            SupplyEconomyRegistry registry = CreateFullCycleRegistry();
            Sync(registry, HarvesterId, new WorldPointMm(10_000, 0));
            // Tick 1 transition, ticks 2..9 approach, ticks 10..49 loading.
            for (int tick = 1; tick <= 49; tick++)
            {
                registry.AdvanceTick();
            }

            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var loaded), Is.True);
            Assert.That(loaded.State, Is.EqualTo(HarvesterState.ToCenter));
            Assert.That(loaded.CarriedDollars, Is.EqualTo(300));

            // Interrupt the return trip: cargo must survive under manual control.
            Assert.That(registry.TryBeginManualControl(HarvesterId), Is.True);
            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var manual), Is.True);
            Assert.That(manual.CarriedDollars, Is.EqualTo(300));
            Assert.That(registry.GetCredits(PlayerOne), Is.EqualTo(0), "manual control never credits cargo");

            // Center sits at (12 000, 0); test 5 999 / 6 000 / 6 001 mm distance.
            Assert.That(
                registry.TryResumeAfterManualMove(HarvesterId, new WorldPointMm(12_000 - 6_001, 0)),
                Is.False, "6 001 mm is outside the 6 000 mm interaction radius");
            Assert.That(
                registry.TryResumeAfterManualMove(HarvesterId, new WorldPointMm(12_000 - 6_000, 0)),
                Is.True, "6 000 mm is inclusive");

            registry.AdvanceTick(); // Idle -> ToCenter transition
            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var resumed), Is.True);
            Assert.That(resumed.State, Is.EqualTo(HarvesterState.ToCenter));
            Assert.That(resumed.CarriedDollars, Is.EqualTo(300));
        }

        [Test]
        public void ExternalAdvance_WithManualAndAutoHarvesters_DoesNotAllocate()
        {
            var registry = new SupplyEconomyRegistry();
            Assert.That(registry.TryRegisterDock(DockId, new WorldPointMm(0, 0), 1_000_000, out _), Is.True);
            Assert.That(
                registry.TryRegisterCenter(CenterId, PlayerOne, new WorldPointMm(12_000, 0), out _),
                Is.True);
            var entries = new HarvesterSyncEntry[4];
            var targets = new HarvesterMoveTargetEntry[4];
            for (int i = 0; i < 4; i++)
            {
                Assert.That(
                    registry.TryRegisterHarvester(
                        300 + (ulong)i, PlayerOne, new WorldPointMm(10_000 + i * 500, 0), 500, 300, out _),
                    Is.True);
            }

            Assert.That(registry.TryBeginManualControl(303), Is.True);
            for (int tick = 0; tick < 300; tick++)
            {
                for (int i = 0; i < 4; i++)
                {
                    entries[i] = new HarvesterSyncEntry(300 + (ulong)i, new WorldPointMm(5_000 + i * 500, 0));
                }

                registry.SyncHarvesterPositions(entries);
                registry.AdvanceTick();
                registry.CopyHarvesterMoveTargets(targets);
            }

            Assert.That(
                () =>
                {
                    for (int tick = 0; tick < 1000; tick++)
                    {
                        for (int i = 0; i < 4; i++)
                        {
                            entries[i] = new HarvesterSyncEntry(300 + (ulong)i, new WorldPointMm(5_000 + i * 500, 0));
                        }

                        registry.SyncHarvesterPositions(entries);
                        registry.AdvanceTick();
                        registry.CopyHarvesterMoveTargets(targets);
                    }
                },
                GcAssert.Not.AllocatingGCMemory(),
                "the external-movement contract is a tick hot path and must stay allocation-free");
        }

        // ------------------------------------------------------------------
        // helpers
        // ------------------------------------------------------------------

        private static SupplyEconomyRegistry CreateFullCycleRegistry()
        {
            var registry = new SupplyEconomyRegistry();
            Assert.That(registry.TryRegisterDock(DockId, new WorldPointMm(0, 0), 30_000, out _), Is.True);
            Assert.That(
                registry.TryRegisterCenter(CenterId, PlayerOne, new WorldPointMm(12_000, 0), out _),
                Is.True);
            Assert.That(
                registry.TryRegisterHarvester(300, PlayerOne, new WorldPointMm(10_000, 0), 500, 300, out _),
                Is.True);
            return registry;
        }

        private static SupplyEconomyRegistry CreateArrivedAtDockRegistry()
        {
            SupplyEconomyRegistry registry = CreateFullCycleRegistry();
            Sync(registry, HarvesterId, new WorldPointMm(10_000, 0));
            registry.AdvanceTick(); // Idle -> ToDock
            Sync(registry, HarvesterId, new WorldPointMm(6_500, 0));
            registry.AdvanceTick(); // arrival -> Loading
            Assert.That(registry.TryGetHarvesterState(HarvesterId, out var state), Is.True);
            Assert.That(state.State, Is.EqualTo(HarvesterState.Loading));
            return registry;
        }

        private static SupplyEconomyRegistry CreateFiveHarvesterQueueRegistry(out ulong waiterId)
        {
            var registry = new SupplyEconomyRegistry();
            Assert.That(registry.TryRegisterDock(DockId, new WorldPointMm(0, 0), 30_000, out _), Is.True);
            for (int i = 0; i < 5; i++)
            {
                Assert.That(
                    registry.TryRegisterHarvester(
                        300 + (ulong)i, PlayerOne, new WorldPointMm(1_000, 0), 500, 300, out _),
                    Is.True);
            }

            waiterId = 304;
            return registry;
        }

        private static SupplyEconomyRegistry CreateSixHarvesterQueueRegistry(out ulong firstWaiter, out ulong secondWaiter)
        {
            var registry = new SupplyEconomyRegistry();
            Assert.That(registry.TryRegisterDock(DockId, new WorldPointMm(0, 0), 30_000, out _), Is.True);
            for (int i = 0; i < 6; i++)
            {
                Assert.That(
                    registry.TryRegisterHarvester(
                        300 + (ulong)i, PlayerOne, new WorldPointMm(1_000, 0), 500, 300, out _),
                    Is.True);
            }

            firstWaiter = 304;
            secondWaiter = 305;
            return registry;
        }

        private static void AdvanceToLoaders(SupplyEconomyRegistry registry)
        {
            // t1: Idle -> ToDock; t2: arrival for the first four; the rest queue.
            registry.AdvanceTick();
            registry.AdvanceTick();
        }

        private static void Sync(SupplyEconomyRegistry registry, ulong entityId, WorldPointMm position)
        {
            var entry = new HarvesterSyncEntry(entityId, position);
            registry.SyncHarvesterPositions(new[] { entry });
        }

        private static WorldPointMm PositionOf(SupplyEconomyRegistry registry, ulong entityId)
        {
            var buffer = new HarvesterSyncEntry[SimulationConstants.MaxHarvesters];
            int count = registry.CopyHarvesterSync(buffer);
            for (int i = 0; i < count; i++)
            {
                if (buffer[i].EntityId == entityId)
                {
                    return buffer[i].Position;
                }
            }

            Assert.Fail($"harvester {entityId} not found");
            return default;
        }

        private static HarvesterMoveTargetEntry MoveTargetOf(SupplyEconomyRegistry registry, ulong entityId)
        {
            var buffer = new HarvesterMoveTargetEntry[SimulationConstants.MaxHarvesters];
            int count = registry.CopyHarvesterMoveTargets(buffer);
            for (int i = 0; i < count; i++)
            {
                if (buffer[i].EntityId == entityId)
                {
                    return buffer[i];
                }
            }

            Assert.Fail($"harvester {entityId} not found");
            return default;
        }
    }
}
