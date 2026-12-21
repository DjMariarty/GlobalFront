using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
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
    /// Audit finding 03 (P0), subpackage 1B: Build / Produce / SetRally / Cancel
    /// must join Move / Attack / Stop in the deferred schedule — accepted into
    /// <c>ExecuteScheduledCommands</c> at the requested tick, never mutating the
    /// world at receipt. These scenarios reproduce the defect on the 79c1245
    /// base (the four gates mutate on receipt) and pin the deferred contract:
    /// no premature effect, single execution at T, deterministic ordering by
    /// (tick, PlayerId, Sequence), and dynamic conflicts resolved against the
    /// state left by every earlier command in the same tick.
    /// </summary>
    [TestFixture]
    public sealed class DeferredCommandExecutionTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private const ulong FutureTick = 5;

        private static MatchServer CreateServer()
        {
            var server = new MatchServer();
            // Passive far-away opponent keeps the simulation running (a
            // single-owner roster would resolve Victory on the first tick).
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            server.Economy.SetCredits(PlayerTwo, 1_000_000);
            return server;
        }

        private static BlueprintDefinition Def(ushort blueprintId)
        {
            Assert.That(
                Catalog.TryGet(new BlueprintId(blueprintId), out var definition), Is.True,
                $"scenario setup: blueprint {blueprintId} must resolve from the catalog");
            return definition;
        }

        private static CommandHeader Header(PlayerId player, uint sequence, ulong tick, GameCommandType type) =>
            new CommandHeader(player, sequence, tick, type);

        private static EntityId SpawnBuilder(MatchServer server, PlayerId owner, int idValue)
        {
            var entity = new EntityId((ulong)idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity, owner, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(0, -10_000), 500, false, UnitKinds.Tank,
                    blueprintId: 174),
                Is.EqualTo(entity),
                "scenario setup: the physical builder must spawn");
            return entity;
        }

        /// <summary>
        /// Spawns a completed, registered production building the direct way
        /// (Russia factory 414 + reactor 411 so the grid stays powered).
        /// </summary>
        private static void SpawnCompletedFactory(MatchServer server, PlayerId owner, ulong factoryId)
        {
            Assert.That(
                server.TryStartBuilding(
                    owner, factoryId, new WorldPointMm(0, 0),
                    new BuildingFootprint(3000, 3000), ConstructionMethod.Modular,
                    1000, 2000, -2, true, null, UnitKinds.BaseStructure, 414, out var rejection),
                Is.True, $"factory start must succeed: {rejection}");
            Assert.That(
                server.TryStartBuilding(
                    owner, factoryId + 1, new WorldPointMm(15_000, 0),
                    new BuildingFootprint(2000, 2000), ConstructionMethod.Modular,
                    1000, 900, 7, false, null, UnitKinds.BaseStructure, 411, out rejection),
                Is.True, $"reactor start must succeed: {rejection}");
            server.ExecuteTicks(2);
            Assert.That(
                server.Production.TryGetBuildingState(factoryId, out _), Is.True,
                "the completed factory must be registered for production");
        }

        private static ServerUnitSnapshot FindFrame(MatchServer server, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[server.UnitCount];
            Assert.That(server.CopySnapshots(snapshots), Is.EqualTo(server.UnitCount));
            for (var index = 0; index < snapshots.Length; index++)
            {
                if (snapshots[index].BlueprintId == blueprintId)
                {
                    return snapshots[index];
                }
            }

            Assert.Fail($"no unit carries blueprint {blueprintId}");
            return default;
        }

        // ------------------------------------------------------------------
        // 1 — deferral: no effect at receipt, single execution at T
        // ------------------------------------------------------------------

        [Test]
        public void Build_AcceptedIntoSchedule_NoEffectUntilRequestedTick()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            var barracks = Def(113);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var unitsBefore = server.UnitCount;

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));

            Assert.That(server.Construction.Count, Is.EqualTo(0),
                "receipt must not start the frame");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "receipt must not debit credits");
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                "receipt must not allocate a frame entity");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.False,
                "receipt must not occupy the cell");

            server.ExecuteTicks((int)FutureTick - 1);
            Assert.That(server.CurrentTick, Is.EqualTo(FutureTick - 1));
            Assert.That(server.Construction.Count, Is.EqualTo(0), "still nothing at T-1");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));

            server.ExecuteTicks(1);
            Assert.That(server.CurrentTick, Is.EqualTo(FutureTick));
            Assert.That(server.Construction.Count, Is.EqualTo(1), "the frame starts exactly at T");
            Assert.That(
                server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore - barracks.Cost),
                "the catalog cost is debited at T");
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore + 1));
            Assert.That(
                server.Construction.TryGetBuilderActivity(builder.Value, out var activity), Is.True,
                "the builder is assigned at T");

            server.ExecuteTicks(3);
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "the command executes once, not again on later ticks");
            Assert.That(
                server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore - barracks.Cost),
                "no second debit");
        }

        [Test]
        public void Produce_AcceptedIntoSchedule_NoEffectUntilRequestedTick()
        {
            var server = CreateServer();
            SpawnCompletedFactory(server, PlayerOne, 800);
            var tank = Def(401);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Produce),
                    new EntityId(800), new BlueprintId(401)),
                Is.EqualTo(MatchCommandRejection.None));

            Assert.That(
                server.Production.TryGetBuildingState(800, out var atReceipt) && atReceipt.QueueCount == 0,
                Is.True, "receipt must not enqueue");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "receipt must not debit credits");

            server.ExecuteTicks((int)FutureTick - 1 - (int)server.CurrentTick);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var before) && before.QueueCount == 0,
                Is.True, "still empty at T-1");

            server.ExecuteTicks(1);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var atTick) && atTick.QueueCount == 1,
                Is.True, "the order enqueues exactly at T");
            Assert.That(
                server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore - tank.Cost),
                "the cost is debited at T");
        }

        [Test]
        public void SetRally_AcceptedIntoSchedule_NoEffectUntilRequestedTick()
        {
            var server = CreateServer();
            SpawnCompletedFactory(server, PlayerOne, 800);
            var rally = new WorldPointMm(5_000, 5_000);

            Assert.That(
                server.TryOrderSetRally(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.SetRally),
                    new EntityId(800), rally),
                Is.EqualTo(MatchCommandRejection.None));

            Assert.That(
                server.Production.TryGetBuildingState(800, out var atReceipt) && !atReceipt.HasRally,
                Is.True, "receipt must not set the rally point");

            server.ExecuteTicks((int)FutureTick - 1 - (int)server.CurrentTick);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var before) && !before.HasRally,
                Is.True, "still no rally at T-1");

            server.ExecuteTicks(1);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var atTick) &&
                    atTick.HasRally && atTick.RallyPoint == rally,
                Is.True, "the rally point is set exactly at T");
        }

        [Test]
        public void CancelConstruction_AcceptedIntoSchedule_NoEffectUntilRequestedTick()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            // Start a frame the direct way so it exists before the cancel order.
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 950, new WorldPointMm(250, 250),
                    new BuildingFootprint(2000, 2000), ConstructionMethod.DozerWorker,
                    4, 500, 0, false, null, UnitKinds.BaseStructure, 113, out var rejection),
                Is.True, $"frame start must succeed: {rejection}");
            Assert.That(server.TryAssignBuilder(PlayerOne, builder.Value, BuilderKind.Dozer, 950),
                Is.EqualTo(BuilderAssignmentRejection.None));
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Cancel),
                    new EntityId(950), -1),
                Is.EqualTo(MatchCommandRejection.None));

            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "receipt must not cancel the frame");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "receipt must not refund");

            server.ExecuteTicks((int)FutureTick - 1);
            Assert.That(server.Construction.Count, Is.EqualTo(1), "still standing at T-1");

            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the frame is cancelled exactly at T");
            Assert.That(
                server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore + 500),
                "the full refund reaches the wallet at T");
            Assert.That(
                server.TryGetUnit(new EntityId(950), out var corpse) && corpse.CurrentHealth == 0,
                Is.True, "the frame dies through the regular death flow at T");
        }

        [Test]
        public void CancelProduction_AcceptedIntoSchedule_NoEffectUntilRequestedTick()
        {
            var server = CreateServer();
            SpawnCompletedFactory(server, PlayerOne, 800);
            // Enqueue a slot the direct way so it exists before the cancel order.
            Assert.That(
                server.TryEnqueueProduce(PlayerOne, 800, 401, 500, 900, out var enqueueRejection),
                Is.True, $"enqueue must succeed: {enqueueRejection}");
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Cancel),
                    new EntityId(800), 0),
                Is.EqualTo(MatchCommandRejection.None));

            Assert.That(
                server.Production.TryGetBuildingState(800, out var atReceipt) && atReceipt.QueueCount == 1,
                Is.True, "receipt must not cancel the slot");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "receipt must not refund");

            server.ExecuteTicks((int)FutureTick - 1 - (int)server.CurrentTick);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var before) && before.QueueCount == 1,
                Is.True, "still queued at T-1");

            server.ExecuteTicks(1);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var atTick) && atTick.QueueCount == 0,
                Is.True, "the slot is cancelled exactly at T");
            Assert.That(
                server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore + 900),
                "the full refund reaches the wallet at T");
        }

        [Test]
        public void Build_CurrentAndPastRequestedTick_ExecutesNextTick()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            server.ExecuteTicks(10);
            Assert.That(server.CurrentTick, Is.EqualTo(10));

            // requestedTick == CurrentTick and a recent past tick both clamp to
            // CurrentTick + 1 (the existing executeTick rule).
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, 10, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.Construction.Count, Is.EqualTo(0), "no immediate effect");

            server.ExecuteTicks(1);
            Assert.That(server.CurrentTick, Is.EqualTo(11));
            Assert.That(server.Construction.Count, Is.EqualTo(1), "executes at CurrentTick+1");
        }

        // ------------------------------------------------------------------
        // 2 — single player: Stop frees the builder before Build in the same tick
        // ------------------------------------------------------------------

        [Test]
        public void StopThenBuild_SameTick_BuilderReassignedToNewSite()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);
            // Occupy the builder with an existing frame (direct start).
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 950, new WorldPointMm(250, 250),
                    new BuildingFootprint(2000, 2000), ConstructionMethod.DozerWorker,
                    4, 500, 0, false, null, UnitKinds.BaseStructure, 113, out var rejection),
                Is.True, $"frame start must succeed: {rejection}");
            Assert.That(server.TryAssignBuilder(PlayerOne, builder.Value, BuilderKind.Dozer, 950),
                Is.EqualTo(BuilderAssignmentRejection.None));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.True);

            // Stop(1) then Build(2), both at T. On the base Build runs at receipt
            // and is refused (builder busy); deferred, Stop frees the builder first.
            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Stop), new[] { builder }),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Build),
                    builder, new BlueprintId(113), 10, 0),
                Is.EqualTo(MatchCommandRejection.None),
                "the build must be accepted even though the builder is busy at receipt");

            server.ExecuteTicks((int)FutureTick);
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.True,
                "the builder ends assigned (to the new site)");
            Assert.That(server.Construction.TryGetBuilderSite(builder.Value, out var site), Is.True);
            Assert.That(site, Is.Not.EqualTo(950ul), "the builder moved to the new site");
            Assert.That(server.Construction.TryGet(950, out var oldSite), Is.True,
                "the old frame stays standing");
            Assert.That(oldSite.PresentBuilders, Is.EqualTo(0), "the old site froze after the Stop");
        }

        [Test]
        public void BuildThenStop_SameTick_FrameStandsBuilderReleased()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryEnqueueStop(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Stop), new[] { builder }),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.Construction.Count, Is.EqualTo(0), "no frame at receipt");

            server.ExecuteTicks((int)FutureTick);
            Assert.That(server.Construction.Count, Is.EqualTo(1), "the frame stands after T");
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False,
                "the Stop released the builder");
            Assert.That(server.TryGetUnit(builder, out var stopped), Is.True);
            Assert.That(stopped.HasMoveTarget, Is.False, "the builder stopped");
        }

        [Test]
        public void RegressingSequence_AfterAcceptedBuild_IsDuplicate()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, PlayerOne, 900);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            // Sequence 1 arrives after 2 was accepted: rejected, no second schedule.
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Build),
                    builder, new BlueprintId(113), 10, 0),
                Is.EqualTo(MatchCommandRejection.DuplicateSequence));

            server.ExecuteTicks((int)FutureTick);
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "only the accepted sequence 2 produced a frame");
        }

        // ------------------------------------------------------------------
        // 3 — two players: same cell, smaller PlayerId wins at T
        // ------------------------------------------------------------------

        [Test]
        public void TwoPlayers_SameCell_SmallerPlayerIdWins()
        {
            var server = CreateServer();
            var builderOne = SpawnBuilder(server, PlayerOne, 900);
            var builderTwo = SpawnBuilder(server, PlayerTwo, 950);

            // Both orders accepted at receipt (the cell is still free); the
            // conflict is resolved at T against the state left by player 1.
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerTwo, 1, FutureTick, GameCommandType.Build),
                    builderTwo, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Build),
                    builderOne, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.Construction.Count, Is.EqualTo(0), "no frame at receipt");

            server.ExecuteTicks((int)FutureTick);
            Assert.That(server.Construction.Count, Is.EqualTo(1), "only one frame wins the cell");
            var frame = FindFrame(server, 113);
            Assert.That(frame.Owner, Is.EqualTo(PlayerOne), "the smaller PlayerId wins");
            Assert.That(server.Construction.TryGetBuilderActivity(builderOne.Value, out _), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(builderTwo.Value, out _), Is.False,
                "the losing builder stays free");
        }

        // ------------------------------------------------------------------
        // 4 — single player conflicts: smaller Sequence wins
        // ------------------------------------------------------------------

        [Test]
        public void TwoBuilds_FundsForOne_SmallerSequenceWins()
        {
            var server = CreateServer();
            var builderA = SpawnBuilder(server, PlayerOne, 900);
            var builderB = SpawnBuilder(server, PlayerOne, 950);
            var barracks = Def(113);
            server.Economy.SetCredits(PlayerOne, barracks.Cost);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Build),
                    builderA, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Build),
                    builderB, new BlueprintId(113), 10, 0),
                Is.EqualTo(MatchCommandRejection.None),
                "the second build is accepted; funds are decided at T");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(barracks.Cost),
                "no debit at receipt");

            server.ExecuteTicks((int)FutureTick);
            Assert.That(server.Construction.Count, Is.EqualTo(1), "only the first sequence builds");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(0), "funds spent once");
            Assert.That(server.Construction.TryGetBuilderActivity(builderA.Value, out _), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(builderB.Value, out _), Is.False);
        }

        [Test]
        public void TwoBuilds_SameCellFundsForBoth_SmallerSequenceWins()
        {
            var server = CreateServer();
            var builderA = SpawnBuilder(server, PlayerOne, 900);
            var builderB = SpawnBuilder(server, PlayerOne, 950);

            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Build),
                    builderA, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderBuild(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Build),
                    builderB, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));

            server.ExecuteTicks((int)FutureTick);
            Assert.That(server.Construction.Count, Is.EqualTo(1), "only one frame on the cell");
            Assert.That(server.Construction.TryGetBuilderActivity(builderA.Value, out _), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(builderB.Value, out _), Is.False);
        }

        // ------------------------------------------------------------------
        // 5 — production conflicts resolved at T
        // ------------------------------------------------------------------

        [Test]
        public void TwoProduces_LastQueueSlot_SmallerSequenceWins()
        {
            var server = CreateServer();
            SpawnCompletedFactory(server, PlayerOne, 800);
            // Fill 8 of 9 slots directly; one slot remains.
            for (var slot = 0; slot < SimulationConstants.MaxProductionQueueSlots - 1; slot++)
            {
                Assert.That(
                    server.TryEnqueueProduce(PlayerOne, 800, 401, 500, 900, out _), Is.True);
            }

            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Produce),
                    new EntityId(800), new BlueprintId(401)),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Produce),
                    new EntityId(800), new BlueprintId(401)),
                Is.EqualTo(MatchCommandRejection.None),
                "the second produce is accepted; the slot is decided at T");

            server.ExecuteTicks((int)FutureTick - (int)server.CurrentTick);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var state) &&
                    state.QueueCount == SimulationConstants.MaxProductionQueueSlots,
                Is.True, "only the first sequence took the last slot");
        }

        [Test]
        public void CancelThenProduce_FullQueue_SlotFreedBeforeEnqueue()
        {
            var server = CreateServer();
            SpawnCompletedFactory(server, PlayerOne, 800);
            for (var slot = 0; slot < SimulationConstants.MaxProductionQueueSlots; slot++)
            {
                Assert.That(
                    server.TryEnqueueProduce(PlayerOne, 800, 401, 500, 900, out _), Is.True);
            }

            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Cancel),
                    new EntityId(800), 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryScheduleProduction(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Produce),
                    new EntityId(800), new BlueprintId(401)),
                Is.EqualTo(MatchCommandRejection.None),
                "the produce is accepted; the freed slot is decided at T");
            Assert.That(
                server.Production.TryGetBuildingState(800, out var atReceipt) &&
                    atReceipt.QueueCount == SimulationConstants.MaxProductionQueueSlots,
                Is.True, "the queue is still full at receipt");

            server.ExecuteTicks((int)FutureTick - (int)server.CurrentTick);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var state) &&
                    state.QueueCount == SimulationConstants.MaxProductionQueueSlots,
                Is.True, "cancel freed a slot and produce refilled it");
        }

        [Test]
        public void DoubleCancel_SingleSlot_NoDoubleRefund()
        {
            var server = CreateServer();
            SpawnCompletedFactory(server, PlayerOne, 800);
            Assert.That(
                server.TryEnqueueProduce(PlayerOne, 800, 401, 500, 900, out _), Is.True);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);

            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 1, FutureTick, GameCommandType.Cancel),
                    new EntityId(800), 0),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryOrderCancel(
                    Header(PlayerOne, 2, FutureTick, GameCommandType.Cancel),
                    new EntityId(800), 0),
                Is.EqualTo(MatchCommandRejection.None),
                "the second cancel is accepted; the empty slot is decided at T");

            server.ExecuteTicks((int)FutureTick - (int)server.CurrentTick);
            Assert.That(
                server.Production.TryGetBuildingState(800, out var state) && state.QueueCount == 0,
                Is.True);
            Assert.That(
                server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore + 900),
                "exactly one refund, not two");
        }
    }
}