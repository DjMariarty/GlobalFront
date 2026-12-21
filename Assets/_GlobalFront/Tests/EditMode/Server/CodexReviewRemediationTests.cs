using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using UnityEngine.TestTools.Constraints;
using GcAssert = UnityEngine.TestTools.Constraints.Is;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Targeted 1B follow-up after the independent Codex review:
    /// (P1) a Cancel must never refund a destroyed construction frame — refused
    /// with EntityNotAlive at receipt, at execution and inside TryCancelBuilding,
    /// while the normal collapse cleanup keeps its no-refund semantics;
    /// (P1) the command/bucket pools must not grow inside the tick when a batch
    /// crosses the warmed capacity (overflow is dropped, never re-allocated on
    /// the tick path, and no accepted command is lost);
    /// (P2) a faulty execution observer must not abort TickOnce or change the
    /// outcome of the game commands.
    /// </summary>
    [TestFixture]
    public sealed class CodexReviewRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly IBlueprintCatalog Catalog = DefaultBlueprintCatalog.Create();

        private static MatchServer CreateServer()
        {
            var server = new MatchServer();
            // Far passive units keep the two-owner match running across the
            // destruction/cleanup ticks (a single owner would resolve terminal).
            server.SpawnUnit(PlayerOne, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.SpawnUnit(PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 10_000);
            server.Economy.SetCredits(PlayerTwo, 10_000);
            return server;
        }

        private static CommandHeader Header(PlayerId p, uint seq, ulong tick, GameCommandType type) =>
            new CommandHeader(p, seq, tick, type);

        private static EntityId SpawnBuilder(MatchServer server, int idValue)
        {
            var entity = new EntityId((ulong)idValue);
            Assert.That(
                server.SpawnUnitWithEntity(
                    entity, PlayerOne, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(0, -10_000), 500, false, UnitKinds.Tank, blueprintId: 174),
                Is.EqualTo(entity));
            return entity;
        }

        /// <summary>
        /// Builds a barracks frame through the wire gate (debits 500 at its
        /// execution tick), assigns the builder, and returns the frame entity.
        /// </summary>
        private static EntityId BuildBarracks(MatchServer server, EntityId builder, uint seq)
        {
            Assert.That(
                server.TryOrderBuild(Header(PlayerOne, seq, server.CurrentTick + 1, GameCommandType.Build),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            return new EntityId(server.Construction.GetAt(0).BuildingEntityId);
        }

        private static EntityId SpawnAttacker(MatchServer server) =>
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100_000, 5000, 20_000, 1),
                new WorldPointMm(2_000, 0), 500, autoAcquire: false);

        /// <summary>
        /// Destroys the frame through normal combat. ResolveCombat runs last in
        /// the tick; since subpackage 2A (audit finding 04) the unified death
        /// cleanup runs right after it, so once this returns the frame is dead
        /// AND its construction site is already cancelled — the corpse stays
        /// in the roster with zero health, which is what the receipt gate
        /// below refuses against.
        /// </summary>
        private static void KillFrame(MatchServer server, EntityId frame)
        {
            var attacker = SpawnAttacker(server);
            Assert.That(
                server.TryEnqueueAttack(Header(PlayerTwo, 9000, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, frame),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(frame, out var dead) && dead.CurrentHealth == 0, Is.True,
                "combat must have destroyed the frame");
        }

        // ------------------------------------------------------------------
        // P1 — Cancel of a destroyed frame
        // ------------------------------------------------------------------

        [Test]
        public void CancelScheduledBeforeDeath_ExecutesAfterDestruction_NoRefund()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, 900);
            var attacker = SpawnAttacker(server);
            var frame = BuildBarracks(server, builder, 1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));

            // Cancel booked while the frame is alive, for the tick AFTER the
            // destruction tick (combat resolves last, cleanup runs next tick).
            var cancelTick = server.CurrentTick + 2;
            Assert.That(
                server.TryOrderCancel(Header(PlayerOne, 2, cancelTick, GameCommandType.Cancel), frame, -1),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                server.TryEnqueueAttack(Header(PlayerTwo, 1, server.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, frame),
                Is.EqualTo(MatchCommandRejection.None));

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            server.ExecuteTicks(4);
            server.SetExecutionObserver(null);

            Assert.That(observer.TryFindPlayer(1, out var cancelResult), Is.True);
            Assert.That(cancelResult.Type, Is.EqualTo(GameCommandType.Cancel));
            Assert.That(cancelResult.Rejection, Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                "a destroyed frame refuses the cancel — no refund for a destroyed building");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500),
                "the destroyed frame must not refund its cost");
            Assert.That(server.TryGetUnit(frame, out var dead) && dead.CurrentHealth == 0, Is.True);
            Assert.That(server.Construction.Count, Is.EqualTo(0), "the collapse cleanup removed the site");
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.False,
                "the cell is freed by the normal cleanup");
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False,
                "the builder is released by the collapse cleanup");
        }

        [Test]
        public void CancelSentAfterDeath_BeforeRegistryCleanup_RefusedAtReceipt()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, 900);
            var frame = BuildBarracks(server, builder, 1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));

            // Destroy the frame directly. Since subpackage 2A (audit finding
            // 04) the death tick itself cancels the site: the registry is
            // already empty while the corpse stays in the roster. The 1B
            // expectation "Count == 1 until the next tick" is obsolete; the
            // refusal below now keys on the corpse's zero health alone.
            KillFrame(server, frame);
            Assert.That(server.Construction.Count, Is.EqualTo(0));

            Assert.That(
                server.TryOrderCancel(Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel), frame, -1),
                Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                "a cancel sent after the frame died is refused at receipt");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500), "no refund");

            // The next tick passes over the processed corpse: still no site,
            // still no refund.
            server.ExecuteTicks(1);
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));
        }

        [Test]
        public void DestroyedFrame_ControlWithoutCancel_MatchesCancelScenario()
        {
            // Control: destroy the frame, no cancel at all.
            var control = CreateServer();
            var controlBuilder = SpawnBuilder(control, 900);
            var controlAttacker = SpawnAttacker(control);
            var controlFrame = BuildBarracks(control, controlBuilder, 1);
            Assert.That(
                control.TryEnqueueAttack(Header(PlayerTwo, 1, control.CurrentTick + 1, GameCommandType.Attack),
                    new[] { controlAttacker }, controlFrame),
                Is.EqualTo(MatchCommandRejection.None));
            control.ExecuteTicks(4);

            // With a (refused) cancel scheduled before death.
            var withCancel = CreateServer();
            var builder = SpawnBuilder(withCancel, 900);
            var attacker = SpawnAttacker(withCancel);
            var frame = BuildBarracks(withCancel, builder, 1);
            Assert.That(
                withCancel.TryOrderCancel(Header(PlayerOne, 2, withCancel.CurrentTick + 2, GameCommandType.Cancel), frame, -1),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(
                withCancel.TryEnqueueAttack(Header(PlayerTwo, 1, withCancel.CurrentTick + 1, GameCommandType.Attack),
                    new[] { attacker }, frame),
                Is.EqualTo(MatchCommandRejection.None));
            withCancel.ExecuteTicks(4);

            Assert.That(withCancel.Economy.GetCredits(PlayerOne), Is.EqualTo(control.Economy.GetCredits(PlayerOne)),
                "the refused cancel leaves the balance identical to the no-cancel control");
            Assert.That(withCancel.UnitCount, Is.EqualTo(control.UnitCount));
            Assert.That(withCancel.Construction.Count, Is.EqualTo(control.Construction.Count));
            Assert.That(withCancel.PowerLedger.GetPowerState(PlayerOne).Produced,
                Is.EqualTo(control.PowerLedger.GetPowerState(PlayerOne).Produced));
        }

        [Test]
        public void CancelLiveFrame_FullRefund_AndFreesBuilder()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, 900);
            var frame = BuildBarracks(server, builder, 1);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.True);

            Assert.That(
                server.TryOrderCancel(Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Cancel), frame, -1),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);

            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(10_000),
                "a live frame cancels with the full refund");
            Assert.That(server.Construction.Count, Is.EqualTo(0));
            Assert.That(server.Placement.IsPointOccupied(new WorldPointMm(250, 250)), Is.False);
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False,
                "the builder is released");
            Assert.That(server.TryGetUnit(frame, out var corpse) && corpse.CurrentHealth == 0, Is.True);
        }

        [Test]
        public void TryCancelBuilding_DeadFrame_ReturnsFalse_NoRefund()
        {
            var server = CreateServer();
            var builder = SpawnBuilder(server, 900);
            var frame = BuildBarracks(server, builder, 1);
            KillFrame(server, frame);

            Assert.That(server.TryCancelBuilding(PlayerOne, frame.Value, out var refund), Is.False,
                "TryCancelBuilding refuses a dead frame");
            Assert.That(refund, Is.EqualTo(0));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(9_500));
        }

        // ------------------------------------------------------------------
        // P1 — pool must not grow inside the tick
        // ------------------------------------------------------------------

        private static EntityId[] SpawnStopRoster(MatchServer server, int count)
        {
            var units = new EntityId[count];
            for (var i = 0; i < count; i++)
            {
                units[i] = server.SpawnUnit(
                    PlayerOne, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(i * 500, 20_000), 500);
            }
            return units;
        }

        private static void ScheduleStops(MatchServer server, EntityId[] units, ulong tick, ref uint seq)
        {
            for (var i = 0; i < units.Length; i++)
            {
                seq++;
                Assert.That(
                    server.TryEnqueueStop(Header(PlayerOne, seq, tick, GameCommandType.Stop), new[] { units[i] }),
                    Is.EqualTo(MatchCommandRejection.None));
            }
        }

        [Test]
        public void TickExecution_CrossingWarmedPoolCapacity_IsAllocationFree()
        {
            var server = CreateServer();
            var units = SpawnStopRoster(server, 257);
            uint seq = 0;

            // Warmup a SMALL batch (JIT + partially fill the pool, staying well
            // under capacity so the pool array is not pre-grown), then measure a
            // batch that crosses the warmed capacity.
            var warmup = new EntityId[10];
            for (var i = 0; i < warmup.Length; i++) warmup[i] = units[i];
            ScheduleStops(server, warmup, server.CurrentTick + 1, ref seq);
            server.ExecuteTicks(1);

            ScheduleStops(server, units, server.CurrentTick + 1, ref seq);
            Assert.That(
                () => server.TickOnce(),
                GcAssert.Not.AllocatingGCMemory(),
                "executing 257 stops (past the 256 warmed capacity) must not grow the pool in the tick");
        }

        [Test]
        public void TickExecution_ThreeFutureBuckets_EachIsAllocationFree()
        {
            var server = CreateServer();
            var units = SpawnStopRoster(server, 100);
            uint seq = 0;

            // Pre-book 100 stops on each of three consecutive future ticks, so
            // the pool accumulates across ticks without re-renting.
            var t1 = server.CurrentTick + 1;
            ScheduleStops(server, units, t1, ref seq);
            ScheduleStops(server, units, t1 + 1, ref seq);
            ScheduleStops(server, units, t1 + 2, ref seq);

            Assert.That(() => server.TickOnce(), GcAssert.Not.AllocatingGCMemory(), "bucket 1");
            Assert.That(() => server.TickOnce(), GcAssert.Not.AllocatingGCMemory(), "bucket 2");
            Assert.That(() => server.TickOnce(), GcAssert.Not.AllocatingGCMemory(),
                "bucket 3 crosses the accumulated capacity — still no tick allocation");
        }

        [Test]
        public void TickExecution_ReusedPoolAcrossBatches_IsAllocationFree()
        {
            var server = CreateServer();
            var units = SpawnStopRoster(server, 120);
            uint seq = 0;

            // Warmup, then several batches reusing the same pooled records.
            ScheduleStops(server, units, server.CurrentTick + 1, ref seq);
            server.ExecuteTicks(1);
            for (var batch = 0; batch < 4; batch++)
            {
                ScheduleStops(server, units, server.CurrentTick + 1, ref seq);
                Assert.That(
                    () => server.TickOnce(),
                    GcAssert.Not.AllocatingGCMemory(),
                    $"reused batch {batch} must stay allocation-free");
            }
        }

        // ------------------------------------------------------------------
        // P2 — faulty observer must not break the simulation
        // ------------------------------------------------------------------

        private sealed class ThrowingObserver : ICommandExecutionObserver
        {
            public int Calls;

            public void OnCommandExecuted(in CommandExecutionResult result)
            {
                Calls++;
                throw new System.InvalidOperationException("faulty diagnostic observer");
            }
        }

        [Test]
        public void ThrowingObserver_DoesNotAbortTick_OrChangeCommandOutcomes()
        {
            // Control: two builds, no observer.
            var control = CreateServer();
            var controlBuilderA = SpawnBuilder(control, 900);
            var controlBuilderB = SpawnBuilder(control, 950);
            Assert.That(control.TryOrderBuild(Header(PlayerOne, 1, 1, GameCommandType.Build), controlBuilderA, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            Assert.That(control.TryOrderBuild(Header(PlayerOne, 2, 1, GameCommandType.Build), controlBuilderB, new BlueprintId(113), 10, 0), Is.EqualTo(MatchCommandRejection.None));
            control.ExecuteTicks(1);

            // With a throwing observer installed.
            var server = CreateServer();
            var builderA = SpawnBuilder(server, 900);
            var builderB = SpawnBuilder(server, 950);
            var observer = new ThrowingObserver();
            server.SetExecutionObserver(observer);
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 1, 1, GameCommandType.Build), builderA, new BlueprintId(113), 0, 0), Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.TryOrderBuild(Header(PlayerOne, 2, 1, GameCommandType.Build), builderB, new BlueprintId(113), 10, 0), Is.EqualTo(MatchCommandRejection.None));

            Assert.That(() => server.ExecuteTicks(1), Throws.Nothing,
                "a faulty observer must not abort the tick");
            server.SetExecutionObserver(null);

            Assert.That(observer.Calls, Is.GreaterThan(0), "the observer was actually invoked");
            Assert.That(server.Construction.Count, Is.EqualTo(control.Construction.Count),
                "both builds executed despite the observer fault");
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(control.Economy.GetCredits(PlayerOne)));
            Assert.That(server.UnitCount, Is.EqualTo(control.UnitCount));
            Assert.That(server.CurrentTick, Is.EqualTo(control.CurrentTick),
                "the tick advanced through all phases");
        }
    }
}