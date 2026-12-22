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
    /// Audit finding 09 (P1), subpackage 2B-1 — fail-closed security and
    /// accounting on the AssignBuilder gate: foreign and missing ids answer
    /// identically (including foreign corpses), ownership runs before health,
    /// own dead entities are EntityNotAlive, a living non-builder is
    /// BuilderRequired (blueprint 101), completed buildings / unsuitable
    /// targets / Modular sites are ConstructionRejected, declared faction maps
    /// fail closed on missing or invalid slots while null stays compatible,
    /// sequences are consumed once after a valid header on content refusals
    /// (and never on header/session/pause/decoder refusals), and a late
    /// dynamic refusal produces exactly one observer result without mutating
    /// the world.
    /// </summary>
    [TestFixture]
    public sealed class AssignBuilderSecurityTests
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

        private static MatchServer CreateServer(byte[] factions)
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

        private static EntityId Spawn(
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
                Is.True, $"scenario setup: frame {idValue} must start: {rejection}");
            return new EntityId(idValue);
        }

        private static EntityId StartCompletedBuilding(
            MatchServer server, ulong idValue, ushort blueprintId, int cellX, int cellZ)
        {
            var entity = StartDirectFrame(
                server, idValue, blueprintId, cellX, cellZ,
                method: ConstructionMethod.Modular, baseWorkPerTick: 1000);
            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGet(idValue, out _), Is.False);
            return entity;
        }

        private static void KillForTest(MatchServer server, EntityId entity)
        {
            var unitsField = typeof(MatchServer).GetField(
                "_units", BindingFlags.NonPublic | BindingFlags.Instance);
            var units = (IDictionary)unitsField.GetValue(server);
            var record = units[entity];
            var combat = (CombatantState)record.GetType().GetField("Combat").GetValue(record);
            combat.ApplyDamage(combat.CurrentHealth);
            Assert.That(combat.IsAlive, Is.False);
        }

        private static int ProgressOf(MatchServer server, EntityId site)
        {
            Assert.That(server.Construction.TryGet(site.Value, out var state), Is.True);
            return state.BuildProgressMilli;
        }

        // ------------------------------------------------------------------
        // Exact static reasons, indistinguishable probes, no mutations
        // ------------------------------------------------------------------

        [Test]
        public void Security_StaticReasons_IndistinguishableProbes_NoMutations()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var completed = StartCompletedBuilding(server, 600, 113, 32, 0);
            var modular = StartDirectFrame(
                server, 610, 113, 40, 0, method: ConstructionMethod.Modular);

            var ownBuilder = Spawn(server, 900, 174, new WorldPointMm(250, -5_000));
            var ownNonBuilder = Spawn(server, 901, 101, new WorldPointMm(500, -5_000));
            var ownDeadBuilder = Spawn(server, 902, 174, new WorldPointMm(750, -5_000));
            KillForTest(server, ownDeadBuilder);
            var foreignBuilder = Spawn(server, 700, 174, new WorldPointMm(-100_000, 0), PlayerTwo);
            var foreignDeadBuilder = Spawn(server, 701, 174, new WorldPointMm(-110_000, 0), PlayerTwo);
            KillForTest(server, foreignDeadBuilder);

            var frameA = StartDirectFrame(server, 800, 113, 0, 0);
            var ownDeadFrame = StartDirectFrame(server, 810, 113, 8, 0);
            KillForTest(server, ownDeadFrame);
            var foreignFrame = StartDirectFrame(server, 820, 113, 16, 0, PlayerTwo);
            var foreignDeadFrame = StartDirectFrame(server, 821, 113, 24, 0, PlayerTwo);
            KillForTest(server, foreignDeadFrame);

            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var progressBefore = ProgressOf(server, frameA);
            uint sequence = 1;

            MatchCommandRejection Probe(EntityId builder, EntityId site)
            {
                var result = server.TryOrderAssignBuilder(
                    Header(PlayerOne, sequence, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    builder, site);
                sequence++;
                Assert.That(server.Construction.TryGetBuilderActivity(ownBuilder.Value, out _), Is.False,
                    "a receipt refusal never binds the builder");
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                    "a receipt refusal moves no credits");
                if (server.Construction.TryGet(frameA.Value, out var state))
                {
                    Assert.That(state.BuildProgressMilli, Is.EqualTo(progressBefore),
                        "a receipt refusal makes no construction progress");
                }

                Assert.That(observer.Count, Is.EqualTo(0),
                    "receipt refusals are not scheduled and produce no execution result");
                return result;
            }

            var foreignLiving = Probe(foreignBuilder, frameA);
            var missing = Probe(new EntityId(999_999), frameA);
            var foreignDead = Probe(foreignDeadBuilder, frameA);
            Assert.That(foreignLiving, Is.EqualTo(MatchCommandRejection.UnknownEntity));
            Assert.That(missing, Is.EqualTo(MatchCommandRejection.UnknownEntity),
                "a missing builder id is indistinguishable from a foreign one");
            Assert.That(foreignDead, Is.EqualTo(MatchCommandRejection.UnknownEntity),
                "a foreign corpse is indistinguishable from a foreign living unit");

            Assert.That(Probe(ownDeadBuilder, frameA), Is.EqualTo(MatchCommandRejection.EntityNotAlive));
            Assert.That(Probe(ownBuilder, new EntityId(999_998)), Is.EqualTo(MatchCommandRejection.UnknownEntity));
            Assert.That(Probe(ownBuilder, foreignFrame), Is.EqualTo(MatchCommandRejection.UnknownEntity));
            Assert.That(Probe(ownBuilder, foreignDeadFrame), Is.EqualTo(MatchCommandRejection.UnknownEntity),
                "a foreign dead frame is indistinguishable from any foreign target");
            Assert.That(Probe(ownBuilder, ownDeadFrame), Is.EqualTo(MatchCommandRejection.EntityNotAlive));
            Assert.That(Probe(ownNonBuilder, frameA), Is.EqualTo(MatchCommandRejection.BuilderRequired),
                "own living non-builder blueprint 101 is BuilderRequired");
            Assert.That(Probe(ownBuilder, completed), Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "a completed building is not a construction site");
            Assert.That(Probe(ownBuilder, modular), Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "a Modular site refuses the DozerWorker assignment command");
            Assert.That(Probe(ownBuilder, ownBuilder), Is.EqualTo(MatchCommandRejection.ConstructionRejected),
                "a living unit that is not an active site is ConstructionRejected");
            Assert.That(Probe(ownBuilder, ownNonBuilder), Is.EqualTo(MatchCommandRejection.ConstructionRejected));

            Assert.That(server.Construction.TryGetBuilderActivity(ownBuilder.Value, out _), Is.False);
            Assert.That(server.Construction.TryGetBuilderActivity(ownNonBuilder.Value, out _), Is.False);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
            server.SetExecutionObserver(null);
        }

        // ------------------------------------------------------------------
        // Faction map fail-closed and null compatibility
        // ------------------------------------------------------------------

        [Test]
        public void Security_DeclaredFactionMap_InvalidOrMissingSlot_FailsClosed_NullCompatible()
        {
            byte[][] invalidMaps =
            {
                new byte[11], // slot 1 = None (invalid)
                new byte[1], // slot 1 missing (out of range)
                CreateInvalidValueMap(),
            };

            foreach (var map in invalidMaps)
            {
                var server = CreateServer(map);
                var builder = Spawn(server, 900, 174, new WorldPointMm(250, -5_000));
                var frame = StartDirectFrame(server, 800, 113, 0, 0);
                var creditsBefore = server.Economy.GetCredits(PlayerOne);
                Assert.That(
                    server.TryOrderAssignBuilder(
                        Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                        builder, frame),
                    Is.EqualTo(MatchCommandRejection.FactionMismatch),
                    "declared map with a missing or invalid slot fails closed");
                Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False);
                Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));
            }

            // Null map keeps the legacy unconstrained behaviour: kind derives
            // as Dozer (same as ExecuteBuild's IsGlaPlayer false) and succeeds.
            var nullServer = CreateServer(null);
            var nullBuilder = Spawn(nullServer, 900, 174, new WorldPointMm(250, -5_000));
            var nullFrame = StartDirectFrame(nullServer, 800, 113, 0, 0);
            Assert.That(
                nullServer.TryOrderAssignBuilder(
                    Header(PlayerOne, 1, nullServer.CurrentTick + 1, GameCommandType.AssignBuilder),
                    nullBuilder, nullFrame),
                Is.EqualTo(MatchCommandRejection.None));
            nullServer.TickOnce();
            Assert.That(nullServer.Construction.TryGetBuilderSite(nullBuilder.Value, out var site), Is.True);
            Assert.That(site, Is.EqualTo(nullFrame.Value));
        }

        private static byte[] CreateInvalidValueMap()
        {
            var factions = new byte[11];
            factions[PlayerOne.Value] = 99; // invalid faction value
            return factions;
        }

        // ------------------------------------------------------------------
        // Sequence accounting
        // ------------------------------------------------------------------

        [Test]
        public void Security_SequenceCommittedOnceAfterValidHeader_NotOnHeaderOrDuplicate()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var builder = Spawn(server, 900, 174, new WorldPointMm(250, -5_000));
            var nonBuilder = Spawn(server, 901, 101, new WorldPointMm(500, -5_000));
            var frame = StartDirectFrame(server, 800, 113, 0, 0);
            var observer = new RecordingExecutionObserver();

            // Header rejection: no sequence consumed.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 5, 1_000, GameCommandType.AssignBuilder), builder, frame),
                Is.EqualTo(MatchCommandRejection.HeaderRejected));
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out _), Is.False);

            // Wrong type: header rejected, no sequence consumed.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 5, 1, GameCommandType.Build), builder, frame),
                Is.EqualTo(MatchCommandRejection.UnsupportedCommandType));
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out _), Is.False);

            // Content refusal after a valid header consumes the number once.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 10, 1, GameCommandType.AssignBuilder),
                    new EntityId(999_999), frame),
                Is.EqualTo(MatchCommandRejection.UnknownEntity));
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out var last) && last == 10, Is.True);

            // A retry of the consumed number is a duplicate, even with valid ids.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 10, 1, GameCommandType.AssignBuilder), builder, frame),
                Is.EqualTo(MatchCommandRejection.DuplicateSequence));
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out last) && last == 10, Is.True);

            // Another content refusal (non-builder) also consumes once.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 11, 1, GameCommandType.AssignBuilder), nonBuilder, frame),
                Is.EqualTo(MatchCommandRejection.BuilderRequired));
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out last) && last == 11, Is.True);

            // No execution result has been produced by any receipt refusal.
            server.SetExecutionObserver(observer);
            Assert.That(observer.Count, Is.EqualTo(0));

            // A valid command is accepted, scheduled and executed exactly once.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 12, 1, GameCommandType.AssignBuilder), builder, frame),
                Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out last) && last == 12, Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False,
                "receipt does not bind");
            server.TickOnce();
            Assert.That(observer.Count, Is.EqualTo(1));
            Assert.That(observer.TryFind(12, out var executed), Is.True);
            Assert.That(executed.Rejection, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(server.Construction.TryGetBuilderSite(builder.Value, out var site) &&
                         site == frame.Value, Is.True);

            // Invalid player header with a fresh number does not consume it.
            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(default, 13, 2, GameCommandType.AssignBuilder), builder, frame),
                Is.EqualTo(MatchCommandRejection.HeaderRejected));
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out last) && last == 12, Is.True);

            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 13, 2, GameCommandType.AssignBuilder), builder, frame),
                Is.EqualTo(MatchCommandRejection.None),
                "the header-rejected number is still free");
            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out last) && last == 13, Is.True);
            server.SetExecutionObserver(null);
        }

        // ------------------------------------------------------------------
        // Late dynamic refusal: exactly one observer result, no mutation
        // ------------------------------------------------------------------

        [Test]
        public void Security_LateDynamicRefusal_OneObserverResult_NoMutation()
        {
            var server = CreateServer(FactionsFor(FactionId.USA));
            var builder = Spawn(server, 900, 174, new WorldPointMm(250, -5_000));
            var frame = StartDirectFrame(server, 800, 113, 0, 0);
            var observer = new RecordingExecutionObserver();

            Assert.That(
                server.TryOrderAssignBuilder(
                    Header(PlayerOne, 1, 2, GameCommandType.AssignBuilder), builder, frame),
                Is.EqualTo(MatchCommandRejection.None),
                "receipt accepts the statically valid request");
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False);

            // The frame is cancelled before the execute tick: the accepted
            // command must be refused at execution without mutating anything.
            Assert.That(server.TryCancelBuilding(PlayerOne, frame.Value, out _), Is.True);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            server.SetExecutionObserver(observer);
            server.ExecuteTicks(2);

            Assert.That(observer.Count, Is.EqualTo(1), "exactly one execution result");
            Assert.That(observer.TryFind(1, out var result), Is.True);
            Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.EntityNotAlive));
            Assert.That(result.Player, Is.EqualTo(PlayerOne));
            Assert.That(result.Type, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.False);
            Assert.That(server.TryGetUnit(builder, out var snapshot) && !snapshot.HasMoveTarget, Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                "no credits move on the late refusal");
            server.SetExecutionObserver(null);
        }
    }
}
