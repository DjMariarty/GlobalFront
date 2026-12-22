using System;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using NUnit.Framework;
using Is = NUnit.Framework.Is;
using EntityId = GlobalFront.Core.Model.EntityId;
using Debug = UnityEngine.Debug;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit finding 09 (P1), subpackage 2B-1 — allocation measurements on the
    /// AssignBuilder hot paths after warmup: EncodeAssignBuilder, the receiver
    /// decode overload the transport actually uses for type 11, and repeated
    /// acceptance + execution of same-site assignments without spawn or
    /// completion. The legacy allocating overload is measured separately and
    /// only logged (the public API is preserved on purpose). The scope is
    /// exactly these paths — not the whole transport or UI.
    /// </summary>
    [TestFixture]
    public sealed class AssignBuilderGcMeasurements
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static CommandHeader Header(uint sequence, ulong tick) =>
            new CommandHeader(PlayerOne, sequence, tick, GameCommandType.AssignBuilder);

        private static long MeasureWindow(string label, Action window)
        {
            var recorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            recorder.enabled = false;
            recorder.FilterToCurrentThread();

            var occupiedBefore = GC.GetTotalMemory(true);
            recorder.enabled = true;
            window();
            recorder.enabled = false;
            var occupiedAfter = GC.GetTotalMemory(true);

            var blocks = recorder.sampleBlockCount;
            Debug.Log(
                $"[2B1 GC] {label}: allocations={blocks} GC.Alloc blocks, " +
                $"occupied-memory delta={occupiedAfter - occupiedBefore} bytes (live heap).");
            return blocks;
        }

        private sealed class CountingObserver : ICommandExecutionObserver
        {
            public int Count;
            public int Accepted;

            public void OnCommandExecuted(in CommandExecutionResult result)
            {
                Count++;
                if (result.Rejection == MatchCommandRejection.None)
                {
                    Accepted++;
                }
            }

            public void Reset()
            {
                Count = 0;
                Accepted = 0;
            }
        }

        [Test]
        public void EncodeAssignBuilder_AfterWarmup_IsAllocationFree()
        {
            var header = Header(7, 123);
            var buffer = new byte[64];
            var builder = new EntityId(0x0123456789ABCDEFUL);
            var site = new EntityId(0xFEDCBA9876543210UL);

            // Warmup the encoder and the buffer.
            for (var i = 0; i < 100; i++)
            {
                CommandWireCodec.EncodeAssignBuilder(buffer, header, builder, site);
            }

            var length = 0;
            var blocks = MeasureWindow("EncodeAssignBuilder x1000", () =>
            {
                for (var i = 0; i < 1000; i++)
                {
                    length = CommandWireCodec.EncodeAssignBuilder(buffer, header, builder, site);
                }
            });

            Assert.That(length, Is.EqualTo(31));
            Assert.That(blocks, Is.EqualTo(0), "encoding type 11 allocates nothing after warmup");
        }

        [Test]
        public void DecodeAssignBuilder_TransportOverload_IsAllocationFree_LegacyLogged()
        {
            var header = Header(7, 123);
            var buffer = new byte[64];
            var builder = new EntityId(0x0123456789ABCDEFUL);
            var site = new EntityId(0xFEDCBA9876543210UL);
            var length = CommandWireCodec.EncodeAssignBuilder(buffer, header, builder, site);
            var receiver = new WireCommand();

            // Warmup the exact overload ServerTransportHost.HandleCommand calls.
            for (var i = 0; i < 100; i++)
            {
                Assert.That(CommandWireCodec.TryDecode(buffer, 0, length, receiver, out _), Is.True);
            }

            var decoded = 0;
            var blocks = MeasureWindow("receiver TryDecode (transport overload) x1000", () =>
            {
                for (var i = 0; i < 1000; i++)
                {
                    if (CommandWireCodec.TryDecode(buffer, 0, length, receiver, out _))
                    {
                        decoded++;
                    }
                }
            });

            Assert.That(decoded, Is.EqualTo(1000));
            Assert.That(blocks, Is.EqualTo(0), "the transport decode of type 11 allocates nothing");
            Assert.That(receiver.Header.Type, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(receiver.Header.Player, Is.EqualTo(PlayerOne));
            Assert.That(receiver.Header.Sequence, Is.EqualTo(7u));
            Assert.That(receiver.Header.RequestedTick, Is.EqualTo(123UL));
            Assert.That(receiver.SubjectEntity, Is.EqualTo(builder));
            Assert.That(receiver.Target, Is.EqualTo(site));

            // The preserved legacy API with out WireCommand allocates one
            // WireCommand per decode (logged separately, not asserted to zero).
            var legacyDecoded = 0;
            var legacyBlocks = MeasureWindow("legacy TryDecode (out WireCommand) x100", () =>
            {
                for (var i = 0; i < 100; i++)
                {
                    if (CommandWireCodec.TryDecode(buffer, 0, length, out _, out _))
                    {
                        legacyDecoded++;
                    }
                }
            });
            Assert.That(legacyDecoded, Is.EqualTo(100));
            Debug.Log(
                $"[2B1 GC] legacy TryDecode with out WireCommand: {legacyBlocks} GC.Alloc blocks " +
                "for 100 decodes (public API preserved; not used by transport for type 11).");
        }

        [Test]
        public void RepeatedAssignments_AcceptAndExecute_AfterWarmup_IsAllocationFree()
        {
            const int batch = 128;
            var server = new MatchServer();
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1), new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);

            var builder = new EntityId(900);
            Assert.That(
                server.SpawnUnitWithEntity(
                    builder, PlayerOne, new CombatStats(100, 1, 0, 1),
                    new WorldPointMm(250, 0), 500, false, UnitKinds.Tank, 174),
                Is.EqualTo(builder));

            var definition = DefaultBlueprintCatalog.Create();
            Assert.That(definition.TryGet(new BlueprintId(113), out var barracks), Is.True);
            Assert.That(
                server.TryStartBuilding(
                    PlayerOne, 800, new WorldPointMm(250, 250),
                    new BuildingFootprint(2_000, 2_000), ConstructionMethod.DozerWorker,
                    1, 0, 0, false, null, barracks.LegacyKind, 113, out var rejection),
                Is.True, $"frame start: {rejection}");
            var frame = new EntityId(800);
            Assert.That(
                server.TryAssignBuilder(PlayerOne, builder.Value, BuilderKind.Dozer, frame.Value),
                Is.EqualTo(BuilderAssignmentRejection.None));
            int unitsBefore = server.UnitCount;

            var observer = new CountingObserver();
            server.SetExecutionObserver(observer);

            // Warmup: a full batch accepted and executed with the same site and
            // builder, filling the command pool and the tick bucket list.
            for (var i = 0; i < batch; i++)
            {
                Assert.That(
                    server.TryOrderAssignBuilder(
                        Header((uint)(1 + i), server.CurrentTick + 1), builder, frame),
                    Is.EqualTo(MatchCommandRejection.None), $"warmup accept {i}");
            }

            server.TickOnce();
            Assert.That(observer.Count, Is.EqualTo(batch));
            Assert.That(observer.Accepted, Is.EqualTo(batch));
            observer.Reset();
            Assert.That(server.Construction.Count, Is.EqualTo(1), "the measured site stays unfinished");

            // Measured acceptance window: a second batch of fresh sequences.
            var accepted = 0;
            var acceptBlocks = MeasureWindow("AssignBuilder receipt x128", () =>
            {
                for (var i = 0; i < batch; i++)
                {
                    if (server.TryOrderAssignBuilder(
                            Header((uint)(1 + batch + i), server.CurrentTick + 1),
                            builder, frame) == MatchCommandRejection.None)
                    {
                        accepted++;
                    }
                }
            });

            Assert.That(accepted, Is.EqualTo(batch), "all measured assignments were accepted");
            Assert.That(acceptBlocks, Is.EqualTo(0), "receipt of repeated assignments allocates nothing");
            Assert.That(observer.Count, Is.EqualTo(0), "receipt alone executes nothing");

            // Measured execution window: the next tick executes the whole batch.
            var executeBlocks = MeasureWindow("AssignBuilder execution tick (128 commands)", () =>
                server.TickOnce());

            Assert.That(observer.Count, Is.EqualTo(batch), "all measured assignments executed");
            Assert.That(observer.Accepted, Is.EqualTo(batch), "all executed successfully");
            Assert.That(executeBlocks, Is.EqualTo(0), "execution of repeated assignments allocates nothing");
            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "no completion inside the measured window");
            Assert.That(server.UnitCount, Is.EqualTo(unitsBefore), "no spawn inside the measured window");
            Assert.That(server.Construction.TryGetBuilderActivity(builder.Value, out _), Is.True);
            Debug.Log(
                $"[2B1 GC] repeated AssignBuilder: accepted={accepted}, executed={observer.Count}, " +
                $"accepted-at-execution={observer.Accepted}; accept blocks={acceptBlocks}, execute blocks={executeBlocks}.");
            server.SetExecutionObserver(null);
        }
    }
}
