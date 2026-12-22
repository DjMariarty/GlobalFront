#pragma warning disable CS0067
using System;
using System.Collections.Generic;
using System.Linq;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Visibility;
using GlobalFront.Server;
using GlobalFront.Server.Replication;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine.TestTools.Constraints;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server.Replication
{
    /// <summary>
    /// Subpackage 2B-2 (finding 02) stage A: dense visibility slots mapped to
    /// real entity ids through the per-tick slot owner table, entity-id based
    /// filtered deltas, keyframe fallback and client capacity accounting.
    /// </summary>
    [TestFixture]
    public sealed class Subpacket2B2VisibilityTests
    {
        private static readonly PlayerId P1 = new PlayerId(1);
        private static readonly PlayerId P2 = new PlayerId(2);
        private static readonly PlayerId P3 = new PlayerId(3);

        [Test]
        public void RealMatchServer_FilteredStream_DeliversHighIdToClientUnderFog()
        {
            var server = new MatchServer();
            var filter = new FogOfWarReplicationFilter();
            var transport = new Subpacket2B2Transport();
            var emitter = new ServerReplicationEmitter(
                server, transport, ServerReplicationEmitterConfig.Default, filter);
            var ownHigh = server.SpawnUnitWithEntity(
                new EntityId(1025), P1, new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new WorldPointMm(0, 0), 500);
            var hiddenHigh = server.SpawnUnitWithEntity(
                new EntityId(15000), P2, new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new WorldPointMm(500_000, 0), 500);
            emitter.OnTickCompleted(0);
            var session = new SessionId(Guid.NewGuid());
            var client = new Subpacket2B2Client(session, P1, ClientReplicationWorld.DefaultCapacity);
            transport.Attach(session, P1);
            transport.RequestSnapshot(session);
            var cursor = 0;
            while (cursor < transport.Packets.Count)
            {
                client.Receive(transport.Packets[cursor++]);
            }

            Assert.That(client.LastKeyframe, Is.Not.Null);
            Assert.That(client.LastKeyframe.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025 }));
            Assert.That(client.Receiver.World.Contains(ownHigh), Is.True);
            Assert.That(client.Receiver.World.Contains(hiddenHigh), Is.False,
                "the hidden high id stays out of the client under active fog");

            var spawnedHigh = server.SpawnUnit(
                P1, new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new WorldPointMm(250, 0), 500);
            Assert.That(spawnedHigh.Value, Is.GreaterThan(1024UL));
            server.TickOnce();
            emitter.OnTickCompleted(server.CurrentTick);
            while (cursor < transport.Packets.Count)
            {
                client.Receive(transport.Packets[cursor++]);
            }

            Assert.That(client.Deltas.Count, Is.GreaterThan(0));
            Assert.That(client.Deltas.Last().Adds.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { spawnedHigh.Value }));
            Assert.That(client.Receiver.World.Contains(spawnedHigh), Is.True,
                "real client received the high id ADD with fog active");
            Assert.That(client.Receiver.World.Contains(hiddenHigh), Is.False);
            Assert.That(filter.IgnoredUnitCount, Is.Zero);
            UnityEngine.Debug.Log(
                $"[2B2] real MatchServer -> filtered client: keyframe id={ownHigh.Value}, " +
                $"delta ADD id={spawnedHigh.Value}, hidden={hiddenHigh.Value} absent, ignored=0");
        }

        [Test]
        public void MatchServer_HighIdFogGate_CurrentTickAndChaseLastCompletedTick()
        {
            var server = new MatchServer();
            var filter = new FogOfWarReplicationFilter();
            server.SetVisibilityFilter(filter);
            var attacker = server.SpawnUnitWithEntity(
                new EntityId(1025), P1, new GlobalFront.Core.Combat.CombatStats(1000, 10, 5_000, 1),
                new WorldPointMm(0, 0), 500);
            var enemy = server.SpawnUnitWithEntity(
                new EntityId(15000), P2, new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new WorldPointMm(10_000, 0), 500);
            var world = new[]
            {
                new ServerUnitSnapshot(attacker, P1, new WorldPointMm(0, 0), 1000, false, default, default, false),
                new ServerUnitSnapshot(enemy, P2, new WorldPointMm(10_000, 0), 100, false, default, default, false)
            };
            filter.UpdateTick(0, world, world.Length);
            Assert.That(
                server.TryEnqueueAttack(
                    new CommandHeader(P1, 1, 1, GlobalFront.Core.Commands.GameCommandType.Attack),
                    new[] { attacker }, enemy),
                Is.EqualTo(MatchCommandRejection.None),
                "current-tick visibility gate accepts the visible high-id enemy");

            server.TickOnce();
            Assert.That(server.TryGetUnit(attacker, out var chasing), Is.True);
            Assert.That(chasing.HasMoveTarget, Is.True,
                "chase consults the last completed tick and the high id is visible there");
            Assert.That(chasing.Position, Is.EqualTo(new WorldPointMm(500, 0)));

            var hiddenServer = new MatchServer();
            var hiddenFilter = new FogOfWarReplicationFilter();
            hiddenServer.SetVisibilityFilter(hiddenFilter);
            var hiddenAttacker = hiddenServer.SpawnUnitWithEntity(
                new EntityId(1025), P1, new GlobalFront.Core.Combat.CombatStats(1000, 10, 20_000, 1),
                new WorldPointMm(0, 0), 500);
            var hiddenEnemy = hiddenServer.SpawnUnitWithEntity(
                new EntityId(15000), P2, new GlobalFront.Core.Combat.CombatStats(100, 1, 0, 1),
                new WorldPointMm(500_000, 0), 500);
            var hiddenWorld = new[]
            {
                new ServerUnitSnapshot(hiddenAttacker, P1, new WorldPointMm(0, 0), 1000, false, default, default, false),
                new ServerUnitSnapshot(hiddenEnemy, P2, new WorldPointMm(500_000, 0), 100, false, default, default, false)
            };
            hiddenFilter.UpdateTick(0, hiddenWorld, hiddenWorld.Length);
            Assert.That(
                hiddenServer.TryEnqueueAttack(
                    new CommandHeader(P1, 1, 1, GlobalFront.Core.Commands.GameCommandType.Attack),
                    new[] { hiddenAttacker }, hiddenEnemy),
                Is.EqualTo(MatchCommandRejection.TargetInFogOfWar),
                "hidden high id keeps the TargetInFogOfWar priority");
        }

        [Test]
        public void VisibilityEngine_OldContractStillRejects1025_DenseOverloadAcceptsHighIds()
        {
            var engine = new VisibilityEngine();
            var highUnits = new[]
            {
                new VisibilityUnitSnapshot(new EntityId(1025), P1, new WorldPointMm(0, 0)),
                new VisibilityUnitSnapshot(new EntityId(15000), P2, new WorldPointMm(5_000, 0))
            };
            var masks = new BitMask1024[SimulationConstants.MaxPlayers + 1];

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                engine.CalculateVisibility(highUnits, highUnits.Length, masks),
                "the legacy id-based overload keeps its 1..1024 rejection");

            engine.CalculateVisibilityForSlots(highUnits, highUnits.Length, masks);
            Assert.That(masks[1].IsSet(0), Is.True, "slot 0 belongs to the P1 unit");
            Assert.That(masks[1].IsSet(1), Is.True, "P1 sees the enemy 5 m away");
            Assert.That(masks[2].IsSet(1), Is.True, "P2 always sees itself");
        }

        [Test]
        public void VisibilityHistoryRing_SlotOwnersAreAtomic_TickZero_DuplicateEvictClear()
        {
            var ring = new VisibilityHistoryRing();
            Assert.That(VisibilityHistoryRing.SlotOwnerCapacity, Is.EqualTo(1024));
            Assert.That(VisibilityHistoryRing.Capacity, Is.EqualTo(120));
            var masks = new BitMask1024[SimulationConstants.MaxPlayers + 1];
            masks[1].Set(0);
            masks[1].Set(2);
            masks[2].Set(1);
            masks[2].Set(2);
            var owners = new[]
            {
                new EntityId(1025), new EntityId(2000), new EntityId(15000)
            };

            ring.RecordTick(0, masks, owners, owners.Length);

            Assert.That(ring.ContainsTick(0), Is.True, "tick 0 is a valid history entry");
            Assert.That(ring.IsVisible(0, P1, new EntityId(1025)), Is.True);
            Assert.That(ring.IsVisible(0, P1, new EntityId(2000)), Is.False);
            Assert.That(ring.IsVisible(0, P1, new EntityId(15000)), Is.True);
            Assert.That(ring.IsVisible(0, P2, new EntityId(2000)), Is.True);
            Assert.That(ring.IsVisible(0, P2, new EntityId(1025)), Is.False);
            Assert.That(ring.IsVisible(0, P1, new EntityId(7777)), Is.False);

            Span<EntityId> visible = stackalloc EntityId[8];
            Assert.That(ring.TryCopyVisibleEntities(0, P1, visible, out var count), Is.True);
            Assert.That(count, Is.EqualTo(2));
            Assert.That(visible[0].Value, Is.EqualTo(1025UL));
            Assert.That(visible[1].Value, Is.EqualTo(15000UL));

            // Duplicate/old tick is ignored for masks and owners together.
            var replacement = new BitMask1024[SimulationConstants.MaxPlayers + 1];
            replacement[1].Set(1);
            ring.RecordTick(0, replacement, new[] { new EntityId(77) }, 1);
            Assert.That(ring.IgnoredRecordCount, Is.EqualTo(1));
            Assert.That(ring.IsVisible(0, P1, new EntityId(1025)), Is.True);
            Assert.That(ring.IsVisible(0, P2, new EntityId(77)), Is.False);
            Assert.That(ring.Count, Is.EqualTo(1));

            // Slot reassignment: tick 5 has only id 2000 in slot 0, nothing from tick 0 leaks.
            var tick5Masks = new BitMask1024[SimulationConstants.MaxPlayers + 1];
            tick5Masks[1].Set(0);
            ring.RecordTick(5, tick5Masks, new[] { new EntityId(2000) }, 1);
            Assert.That(ring.IsVisible(5, P1, new EntityId(2000)), Is.True);
            Assert.That(ring.IsVisible(5, P1, new EntityId(1025)), Is.False,
                "old owner 1025 must not inherit the reused slot 0");

            ring.RecordTick(4, replacement, new[] { new EntityId(77) }, 1);
            Assert.That(ring.IgnoredRecordCount, Is.EqualTo(2));
            Assert.That(ring.IsVisible(5, P1, new EntityId(2000)), Is.True);

            var newestOwner = new[] { new EntityId(5000), new EntityId(10050) };
            var newestMasks = new BitMask1024[SimulationConstants.MaxPlayers + 1];
            newestMasks[1].Set(1);
            for (var tick = 6; tick <= 124; tick++)
            {
                ring.RecordTick((ulong)tick, newestMasks, newestOwner, newestOwner.Length);
            }

            Assert.That(ring.ContainsTick(0), Is.False, "tick 0 was evicted after 120 newer ticks");
            Assert.That(ring.IsVisible(0, P1, new EntityId(1025)), Is.False);
            Assert.That(ring.TryCopyVisibleEntities(0, P1, visible, out _), Is.False);
            Assert.That(ring.IsVisible(124, P1, new EntityId(10050)), Is.True);
            Assert.That(ring.IsVisible(124, P1, new EntityId(5000)), Is.False);

            ring.Clear();
            Assert.That(ring.Count, Is.Zero);
            Assert.That(ring.IsVisible(124, P1, new EntityId(10050)), Is.False);
            Assert.That(ring.TryCopyVisibleEntities(124, P1, visible, out _), Is.False);
        }

        [Test]
        public void Filter_HighIds_OwnerAllyVisibleHiddenCorpse_AndSlotReassignment()
        {
            var filter = new FogOfWarReplicationFilter();
            var world = new[]
            {
                new ServerUnitSnapshot(new EntityId(1025), P1, new WorldPointMm(0, 0), 100, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(2000), P2, new WorldPointMm(500_000, 0), 100, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(5000), P1, new WorldPointMm(1_000, 0), 100, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(10050), P2, new WorldPointMm(600_000, 0), 100, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(15000), P2, new WorldPointMm(5_000, 0), 100, false, default, default, false)
            };

            filter.UpdateTick(1, world, world.Length);

            Assert.That(filter.IgnoredUnitCount, Is.Zero);
            Assert.That(filter.IsVisible(1, P1, new EntityId(1025)), Is.True, "owner");
            Assert.That(filter.IsVisible(1, P1, new EntityId(5000)), Is.True, "ally");
            Assert.That(filter.IsVisible(1, P1, new EntityId(15000)), Is.True, "visible enemy");
            Assert.That(filter.IsVisible(1, P1, new EntityId(2000)), Is.False, "hidden enemy");
            Assert.That(filter.IsVisible(1, P1, new EntityId(10050)), Is.False, "hidden enemy");
            Assert.That(filter.IsVisible(1, P1, new EntityId(7777)), Is.False, "unknown high id");
            Assert.That(filter.IsVisible(1, P2, new EntityId(2000)), Is.True, "enemy owner sees its hidden unit");
            Assert.That(filter.IsVisible(1, P2, new EntityId(15000)), Is.True);

            Span<EntityId> visible = stackalloc EntityId[16];
            Assert.That(filter.TryCopyVisibleEntities(1, P1, visible, out var count), Is.True);
            Assert.That(
                visible.Slice(0, count).ToArray().Select(entity => entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025, 5000, 15000 }));

            // Corpse (hp 0) has no vision and is not visible even to its owner;
            // removing it reassigns dense slots for the next tick.
            var nextWorld = new[]
            {
                new ServerUnitSnapshot(new EntityId(1025), P1, new WorldPointMm(0, 0), 0, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(2000), P2, new WorldPointMm(500_000, 0), 100, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(5000), P1, new WorldPointMm(1_000, 0), 100, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(10050), P2, new WorldPointMm(600_000, 0), 100, false, default, default, false),
                new ServerUnitSnapshot(new EntityId(15000), P2, new WorldPointMm(5_000, 0), 100, false, default, default, false)
            };
            filter.UpdateTick(2, nextWorld, nextWorld.Length);

            Assert.That(filter.IgnoredUnitCount, Is.Zero);
            Assert.That(filter.IsVisible(2, P1, new EntityId(1025)), Is.False, "corpse is not visible");
            Assert.That(filter.IsVisible(1, P1, new EntityId(1025)), Is.True,
                "the saved snapshot before death stays correct");
            Assert.That(filter.IsVisible(2, P1, new EntityId(5000)), Is.True,
                "ally moved from slot 1 to slot 0 and stays visible");
            Assert.That(filter.TryCopyVisibleEntities(2, P1, visible, out count), Is.True);
            Assert.That(
                visible.Slice(0, count).ToArray().Select(entity => entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 5000, 15000 }));

            var invalid = new[]
            {
                new ServerUnitSnapshot(default, P1, new WorldPointMm(0, 0), 100, false, default, default, false)
            };
            filter.UpdateTick(3, invalid, invalid.Length);
            Assert.That(filter.IgnoredUnitCount, Is.EqualTo(1), "only id 0 is ignored");
        }

        [Test]
        public void Emitter_HighIds_SlotChanges_RealIdAddUpdateRemove_CauseAndChecksum()
        {
            var harness = new Subpacket2B2Harness();
            var own = new EntityId(1025);
            var ally = new EntityId(5000);
            var hiddenA = new EntityId(2000);
            var hiddenB = new EntityId(10050);
            var visibleEnemy = new EntityId(15000);
            harness.Source.Spawn(own, P1, 0, 0);
            harness.Source.Spawn(ally, P1, 1_000, 0);
            harness.Source.Spawn(visibleEnemy, P2, 5_000, 0);
            harness.Source.Spawn(hiddenA, P2, 500_000, 0);
            harness.Source.Spawn(hiddenB, P2, 600_000, 0);
            var client = harness.AddClient(P1);

            Assert.That(client.LastKeyframe.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025, 5000, 15000 }));
            Assert.That(harness.Filter.IgnoredUnitCount, Is.Zero);

            // Visibility combinations in one tick: 1->1 (own/ally, slots shift),
            // 1->0 (visible enemy hides), 0->1 (hidden enemy enters sight).
            harness.Source.Move(own, 100, 0);
            harness.Source.Move(ally, 1_100, 0);
            harness.Source.Move(visibleEnemy, 500_000, 0);
            harness.Source.Move(hiddenB, 6_000, 0);
            harness.Step();

            var delta = client.Deltas[client.Deltas.Count - 1];
            Assert.That(delta.Adds.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 10050 }));
            Assert.That(delta.Updates.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 1025, 5000 }),
                "slot shifts keep UPDATE by real id");
            Assert.That(delta.Removes.Length, Is.EqualTo(1));
            Assert.That(delta.Removes[0].Entity.Value, Is.EqualTo(15000UL));
            Assert.That((DeltaRemoveCause)delta.Removes[0].Cause, Is.EqualTo(DeltaRemoveCause.FogOfWarHidden));
            Assert.That(client.Receiver.World.Contains(new EntityId(10050)), Is.True);
            Assert.That(client.Receiver.World.Contains(new EntityId(15000)), Is.False);

            // Hidden death (0->0) produces no REMOVE; visible death is Destroyed.
            harness.Source.Damage(visibleEnemy, 0);
            harness.Source.Damage(hiddenB, 0);
            harness.Source.Move(hiddenA, 6_000, 0);
            harness.Step();
            var delta2 = client.Deltas[client.Deltas.Count - 1];
            Assert.That(delta2.Adds.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 2000 }));
            Assert.That(delta2.Removes.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 10050 }), "only the visible death becomes REMOVE");
            Assert.That((DeltaRemoveCause)delta2.Removes[0].Cause, Is.EqualTo(DeltaRemoveCause.Destroyed));

            // Checksum over 25 ticks with slot changes stays green.
            for (var tick = 0; tick < 25; tick++)
            {
                harness.Source.Move(own, 200 + tick, 0);
                harness.Source.Move(ally, 1_200 + tick, 0);
                harness.Source.Move(hiddenA, 6_100 + tick, 0);
                harness.Step();
            }

            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);
            Assert.That(harness.Emitter.StateChecksumCount, Is.GreaterThanOrEqualTo(1));
            Assert.That(harness.Emitter.KeyframeFallbackCount, Is.Zero);
        }

        [Test]
        public void TwoClients_DifferentAcks_OwnerChange_RemoveOrdering_AndClientCapacity()
        {
            var harness = new Subpacket2B2Harness();
            var ownA = new EntityId(1025);
            var ownB = new EntityId(15000);
            var switcher = new EntityId(5000);
            harness.Source.Spawn(ownA, P1, 0, 0);
            harness.Source.Spawn(ownB, P2, 500_000, 0);
            harness.Source.Spawn(switcher, P2, 500_000, 0);

            // Client capacity equal to its 2-unit baseline: a later delta with
            // ADD+REMOVE succeeds only if the REMOVE is counted before rejecting.
            var clientA = harness.AddClient(P1, capacity: 3);
            var clientB = harness.AddClient(P2, capacity: 3);
            Assert.That(clientA.Receiver.World.LiveCount, Is.EqualTo(1));
            Assert.That(clientB.Receiver.World.LiveCount, Is.EqualTo(2));

            // Owner change: client A gains an ADD (0->1), client B gets a fog
            // REMOVE (1->0); different ACKs: A acks tick 1, B stays at 0.
            harness.Source.SetOwner(switcher, P1);
            harness.Source.Move(switcher, 0, 0);
            harness.Step();
            harness.Transport.SendAck(clientA.Session, 1, 0);

            var deltaA = clientA.Deltas.Last();
            Assert.That(deltaA.Adds.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 5000 }));
            Assert.That(deltaA.Removes.Length, Is.Zero);
            var deltaB = clientB.Deltas.Last();
            Assert.That(deltaB.Removes.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 5000 }));
            Assert.That((DeltaRemoveCause)deltaB.Removes[0].Cause, Is.EqualTo(DeltaRemoveCause.FogOfWarHidden));
            Assert.That(clientB.LastOutcome, Is.EqualTo(ClientReplicationOutcome.Applied));

            // Same entity visible at both ends but its slot changes because a
            // lower id appears; it stays an UPDATE by real id.
            var lower = new EntityId(2000);
            harness.Source.Spawn(lower, P1, 0, 500);
            harness.Source.Move(ownA, 100, 0);
            harness.Step();
            var clientA2 = clientA.Deltas.Last();
            Assert.That(clientA2.Adds.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 2000 }));
            Assert.That(clientA2.Updates.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 1025 }));
            Assert.That(clientA2.Removes.Length, Is.Zero);

            // Several entities leave P1 view at once (killed while visible):
            // REMOVE section is strictly ascending by real id.
            harness.Source.Damage(new EntityId(2000), 0);
            harness.Source.Damage(switcher, 0);
            harness.Step();
            var removes = clientA.Deltas.Last().Removes.Select(r => r.Entity.Value).ToArray();
            Assert.That(removes, Is.EqualTo(new ulong[] { 2000, 5000 }));
            Assert.That(clientA.Deltas.Last().Removes.All(r => (DeltaRemoveCause)r.Cause == DeltaRemoveCause.Destroyed));

            // Client C at capacity 3 holding 3 visible units: one visible unit
            // dies while another hidden unit enters sight in the same delta.
            var harnessC = new Subpacket2B2Harness();
            var u1 = new EntityId(1025);
            var u2 = new EntityId(2000);
            var u3 = new EntityId(5000);
            var hiddenIn = new EntityId(15000);
            harnessC.Source.Spawn(u1, P1, 0, 0);
            harnessC.Source.Spawn(u2, P1, 100, 0);
            harnessC.Source.Spawn(u3, P1, 200, 0);
            harnessC.Source.Spawn(hiddenIn, P2, 500_000, 0);
            var clientC = harnessC.AddClient(P1, capacity: 3);
            Assert.That(clientC.Receiver.World.LiveCount, Is.EqualTo(3));
            harnessC.Source.Damage(u3, 0);
            harnessC.Source.Move(hiddenIn, 0, 0);
            harnessC.Step();
            var deltaC = clientC.Deltas.Last();
            Assert.That(deltaC.Adds.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 15000 }));
            Assert.That(deltaC.Removes.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 5000 }));
            Assert.That(clientC.LastOutcome, Is.EqualTo(ClientReplicationOutcome.Applied),
                "full client capacity accounts for the concurrent REMOVE");
            Assert.That(clientC.Receiver.World.LiveCount, Is.EqualTo(3));
            Assert.That(clientC.Receiver.CapacityRejectCount, Is.Zero);
        }

        [Test]
        public void MissingHistory_FallsBackToFilteredKeyframe_NeverUnfiltered()
        {
            var harness = new Subpacket2B2Harness();
            harness.Source.Spawn(new EntityId(1025), P1, 0, 0);
            harness.Source.Spawn(new EntityId(15000), P2, 5_000, 0);
            harness.Source.Spawn(new EntityId(10050), P2, 500_000, 0);
            var client = harness.AddClient(P1);

            // Advance past the 120-tick visibility history window.
            harness.Step(125);
            var keyframesBefore = harness.Emitter.EmittedKeyframeCount;

            harness.Transport.RequestDeltaResume(client.Session, 0);
            harness.Deliver();

            Assert.That(harness.Emitter.KeyframeFallbackCount, Is.GreaterThan(0));
            Assert.That(harness.Emitter.EmittedKeyframeCount, Is.GreaterThan(keyframesBefore));
            Assert.That(client.LastKeyframe, Is.Not.Null);
            Assert.That(client.LastKeyframe.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025, 15000 }));
            Assert.That(client.LastKeyframe.Any(r => r.Entity.Value == 10050), Is.False,
                "fallback must not send hidden units");
            Assert.That(client.Deltas.All(d => d.Adds.All(r => r.Entity.Value != 10050) &&
                                               d.Updates.All(r => r.Entity.Value != 10050) &&
                                               d.Removes.All(r => r.Entity.Value != 10050)), Is.True);
        }

        [Test]
        public void PacketLossAndReattach_HighIds_RecoverToReferenceVisibleSet()
        {
            var harness = new Subpacket2B2Harness();
            var own = new EntityId(1025);
            var enemy = new EntityId(15000);
            var hidden = new EntityId(10050);
            harness.Source.Spawn(own, P1, 0, 0);
            harness.Source.Spawn(enemy, P2, 5_000, 0);
            harness.Source.Spawn(hidden, P2, 500_000, 0);
            var client = harness.AddClient(P1);
            Assert.That(client.LastKeyframe.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025, 15000 }));

            // Drop one delta packet; the next delta cannot establish on the
            // missing tick, and the client must recover through a fresh base.
            harness.Source.Move(own, 500, 0);
            harness.Transport.DropNext = true;
            harness.Transport.DropSession = client.Session;
            harness.Step();
            harness.Source.Move(enemy, 500_000, 0);
            harness.Source.Move(hidden, 6_000, 0);
            harness.Step();
            Assert.That(client.LastOutcome, Is.Not.EqualTo(ClientReplicationOutcome.Applied));

            harness.Transport.RequestSnapshot(client.Session);
            harness.Deliver();
            Assert.That(client.LastOutcome, Is.EqualTo(ClientReplicationOutcome.BaselineInstalled));
            Assert.That(client.LastKeyframe.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025, 10050 }));
            Assert.That(client.Receiver.World.Contains(enemy), Is.False);
            Assert.That(client.Receiver.World.Contains(hidden), Is.True);

            // Reattach forces a fresh filtered baseline at the current tick.
            harness.Transport.Reattach(client.Session, P1);
            harness.Deliver();
            Assert.That(client.LastKeyframe.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025, 10050 }));
            harness.Source.Move(own, 900, 0);
            harness.Step();
            Assert.That(client.LastOutcome, Is.EqualTo(ClientReplicationOutcome.Applied));
            Assert.That(client.Deltas.Last().Updates.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025 }));
            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);
            Assert.That(harness.Filter.IgnoredUnitCount, Is.Zero);
        }

        [Test]
        public void RepeatedDeltaOverflow_AfterCompletedAckedKeyframe_RecoversWithoutCooldown()
        {
            var harness = new Subpacket2B2Harness();
            const int unitCount = 1000;
            var ids = new EntityId[unitCount];
            for (var index = 0; index < unitCount; index++)
            {
                ids[index] = new EntityId((ulong)(1000 + index));
                harness.Source.Spawn(ids[index], P1, index * 10, 0);
            }

            var hiddenEnemy = new EntityId(9000);
            harness.Source.Spawn(hiddenEnemy, P2, 500_000, 0);
            var client = harness.AddClient(P1);
            DrainKeyframe(harness, client);
            Assert.That(client.LastKeyframe.Length, Is.EqualTo(unitCount));

            // First overflow: the whole 1000-unit batch moves; the delta is too
            // large, so a fallback keyframe is transmitted and confirmed.
            for (var index = 0; index < unitCount; index++)
            {
                harness.Source.Move(ids[index], (index * 10) + 1, 0);
            }

            harness.Step();
            DrainKeyframe(harness, client);
            var firstKeyframeTick = client.LastKeyframeTick;
            var firstApplied = client.LastAppliedTick;
            harness.Transport.SendAck(client.Session, firstKeyframeTick, firstKeyframeTick);

            // Second independent overflow after the first keyframe completed
            // and was acknowledged: recovery must start immediately, without a
            // global per-client cooldown window.
            for (var index = 0; index < unitCount; index++)
            {
                harness.Source.Move(ids[index], (index * 10) + 2, 0);
            }

            var keyframesBeforeSecond = harness.Emitter.EmittedKeyframeCount;
            var fallbacksBeforeSecond = harness.Emitter.KeyframeFallbackCount;
            harness.Step();
            Assert.That(harness.Emitter.EmittedKeyframeCount, Is.EqualTo(keyframesBeforeSecond + 1),
                "a new overflow after a confirmed keyframe starts the next needed snapshot immediately");
            Assert.That(harness.Emitter.KeyframeFallbackCount, Is.EqualTo(fallbacksBeforeSecond + 1));

            // While that keyframe is being paced out, change one unit; after
            // the transfer finishes the normal delta stream must carry it.
            harness.Source.Move(ids[0], 777_000, 0);
            harness.Step();

            var lastAckedKeyframeTick = firstKeyframeTick;
            var recovered = false;
            for (var tick = 0; tick < 200; tick++)
            {
                if (client.LastKeyframe != null &&
                    client.LastKeyframeTick != lastAckedKeyframeTick &&
                    client.LastOutcome == ClientReplicationOutcome.BaselineInstalled)
                {
                    lastAckedKeyframeTick = client.LastKeyframeTick;
                    harness.Transport.SendAck(
                        client.Session, client.LastKeyframeTick, client.LastKeyframeTick);
                }

                if (client.Receiver.LastAppliedTick >= harness.Tick &&
                    client.Receiver.World.Contains(ids[0]) &&
                    client.Receiver.TryGetUnit(ids[0], out var state) &&
                    state.PosX == 777_000)
                {
                    recovered = true;
                    break;
                }

                harness.Step();
            }

            Assert.That(recovered, Is.True,
                "the client automatically catches up after the second overflow");
            Assert.That(client.Receiver.LastAppliedTick, Is.GreaterThan(firstApplied));
            Assert.That(client.LastKeyframeTick, Is.GreaterThan(firstKeyframeTick));
            Assert.That(client.Receiver.World.LiveCount, Is.EqualTo(unitCount));
            Assert.That(client.Receiver.World.Contains(hiddenEnemy), Is.False,
                "the hidden high id never leaks through a filtered snapshot or delta");

            var states = new ClientUnitState[client.Receiver.World.Capacity];
            var liveCount = client.Receiver.World.CopyLiveStates(states);
            Assert.That(liveCount, Is.EqualTo(unitCount));
            for (var index = 0; index < liveCount; index++)
            {
                var state = states[index];
                Assert.That(state.Entity.Value, Is.Not.EqualTo(hiddenEnemy.Value));
                var ordinal = (int)(state.Entity.Value - 1000UL);
                Assert.That(ordinal, Is.InRange(0, unitCount - 1));
                Assert.That(state.PosX, Is.EqualTo(ordinal == 0 ? 777_000 : (ordinal * 10) + 2));
            }

            // A small change after the confirmed snapshot returns to a delta.
            harness.Source.Move(ids[0], 778_000, 0);
            var deltasBeforeSmall = client.Deltas.Count;
            harness.Step();
            Assert.That(client.Deltas.Count, Is.GreaterThan(deltasBeforeSmall));
            Assert.That(client.Deltas.Last().Updates.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1000 }));
            Assert.That(client.Receiver.TryGetUnit(ids[0], out var updated) && updated.PosX == 778_000, Is.True);
            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);
            Assert.That(harness.Filter.IgnoredUnitCount, Is.Zero);
            Assert.That(harness.Emitter.KeyframeRestartSuppressedCount, Is.Zero,
                "no duplicate restart was needed for two distinct overflows");
        }

        [Test]
        public void UnfilteredRepeatedDeltaOverflow_AfterCompletedKeyframe_StartsNextSnapshotImmediately()
        {
            var harness = new Subpacket2B2Harness(filterEnabled: false);
            const int unitCount = 1024;
            var ids = new EntityId[unitCount];
            for (var index = 0; index < unitCount; index++)
            {
                ids[index] = new EntityId((ulong)(1000 + index));
                harness.Source.Spawn(ids[index], P1, index * 10, 0);
            }

            var client = harness.AddClient(P1);
            DrainKeyframe(harness, client);
            Assert.That(client.LastKeyframe.Length, Is.EqualTo(unitCount));

            for (var index = 0; index < unitCount; index++)
            {
                harness.Source.Move(ids[index], (index * 10) + 1, 0);
            }

            harness.Step();
            DrainKeyframe(harness, client);
            var firstTick = client.LastKeyframeTick;
            harness.Transport.SendAck(client.Session, firstTick, firstTick);

            for (var index = 0; index < unitCount; index++)
            {
                harness.Source.Move(ids[index], (index * 10) + 2, 0);
            }

            var keyframesBefore = harness.Emitter.EmittedKeyframeCount;
            harness.Step();
            Assert.That(harness.Emitter.EmittedKeyframeCount, Is.EqualTo(keyframesBefore + 1),
                "the unfiltered path uses the same immediate new-snapshot recovery");
            DrainKeyframe(harness, client);
            var secondTick = client.LastKeyframeTick;
            harness.Transport.SendAck(client.Session, secondTick, secondTick);
            Assert.That(client.LastKeyframeTick, Is.GreaterThan(firstTick));
            Assert.That(client.Receiver.LastAppliedTick, Is.GreaterThanOrEqualTo(secondTick));

            harness.Source.Move(ids[0], 888_000, 0);
            harness.Step();
            Assert.That(client.Receiver.TryGetUnit(ids[0], out var state) && state.PosX == 888_000, Is.True);
            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);
            Assert.That(harness.Emitter.KeyframeRestartSuppressedCount, Is.Zero);
        }

        [Test]
        public void DeltaResume_UnavailableBase_RecoversImmediately_AndDuplicateRequestsDoNotRestart()
        {
            var harness = new Subpacket2B2Harness();
            var own = new EntityId(1025);
            var enemy = new EntityId(15000);
            var hidden = new EntityId(10050);
            harness.Source.Spawn(own, P1, 0, 0);
            harness.Source.Spawn(enemy, P2, 5_000, 0);
            harness.Source.Spawn(hidden, P2, 500_000, 0);
            var client = harness.AddClient(P1);
            harness.Step(130);

            var keyframesBefore = harness.Emitter.EmittedKeyframeCount;
            harness.Transport.RequestDeltaResume(client.Session, 0);
            harness.Deliver();
            var firstFallbackTick = client.LastKeyframeTick;
            Assert.That(harness.Emitter.EmittedKeyframeCount, Is.EqualTo(keyframesBefore + 1));
            Assert.That(client.LastKeyframe.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025, 15000 }));

            // The base is still unavailable for a second DeltaResume right after
            // the completed snapshot: recovery must start again immediately.
            harness.Transport.RequestDeltaResume(client.Session, 0);
            harness.Deliver();
            Assert.That(harness.Emitter.EmittedKeyframeCount, Is.EqualTo(keyframesBefore + 2));
            Assert.That(client.LastKeyframeTick, Is.GreaterThanOrEqualTo(firstFallbackTick));
            Assert.That(client.LastKeyframe.Any(r => r.Entity.Value == 10050), Is.False);
            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);

            // Multi-slice transfer: duplicate SnapshotRequests while the first
            // snapshot is still being paced must not restart or reschedule it.
            var large = new Subpacket2B2Harness();
            for (var index = 0; index < 1000; index++)
            {
                large.Source.Spawn(new EntityId((ulong)(2000 + index)), P1, index * 10, 0);
            }

            var largeClient = large.AddClient(P1);
            large.Emitter.TryGetClientView(largeClient.Session, out var view);
            Assert.That(view.KeyframeInFlight, Is.True, "1000 adds require multiple slices");
            var largeKeyframesBefore = large.Emitter.EmittedKeyframeCount;
            large.Transport.RequestSnapshot(largeClient.Session);
            large.Transport.RequestSnapshot(largeClient.Session);
            large.Deliver();
            DrainKeyframe(large, largeClient);
            Assert.That(large.Emitter.EmittedKeyframeCount, Is.EqualTo(largeKeyframesBefore),
                "duplicate requests during transfer do not start another snapshot");
            Assert.That(large.Emitter.KeyframeRestartSuppressedCount, Is.GreaterThanOrEqualTo(2));
            large.Step();
            Assert.That(large.Emitter.EmittedKeyframeCount, Is.EqualTo(largeKeyframesBefore),
                "the completed transfer is not immediately restarted");
            Assert.That(largeClient.LastOutcome, Is.EqualTo(ClientReplicationOutcome.BaselineInstalled));
            Assert.That(largeClient.LastKeyframe.Length, Is.EqualTo(1000));
        }

        [Test]
        public void FilteredDeltaOverflow_ContinuousLoad_ProgressesThenSmallDeltaAfterAck()
        {
            var harness = new Subpacket2B2Harness();
            const int unitCount = 1000;
            const int loadTicks = 120;
            var ids = new EntityId[unitCount];
            for (var index = 0; index < unitCount; index++)
            {
                ids[index] = new EntityId((ulong)(1000 + index));
                harness.Source.Spawn(ids[index], P1, index * 10, 0);
            }

            var hiddenEnemy = new EntityId(9000);
            harness.Source.Spawn(hiddenEnemy, P2, 500_000, 0);
            var client = harness.AddClient(P1);
            DrainKeyframe(harness, client);
            Assert.That(client.LastKeyframe.Length, Is.EqualTo(unitCount));

            var fallbacksBefore = harness.Emitter.KeyframeFallbackCount;
            var keyframesBefore = harness.Emitter.EmittedKeyframeCount;
            var suppressedBefore = harness.Emitter.KeyframeRestartSuppressedCount;
            var lastAckedKeyframeTick = client.LastKeyframeTick;
            var completedKeyframes = 0;

            // Continuous full-batch movement: every tick cannot fit a delta.
            // While a keyframe is transferring, duplicate recovery requests
            // must be suppressed without restarting its slices; once it
            // completes, the next needed snapshot may start immediately.
            for (var tick = 0; tick < loadTicks; tick++)
            {
                for (var index = 0; index < unitCount; index++)
                {
                    harness.Source.Move(ids[index], (index * 10) + 1 + tick, 0);
                }

                harness.Step();
                harness.Emitter.TryGetClientView(client.Session, out var view);
                if (view.KeyframeInFlight)
                {
                    harness.Transport.RequestSnapshot(client.Session);
                    harness.Transport.RequestSnapshot(client.Session);
                    harness.Deliver();
                }

                if (client.LastKeyframe != null &&
                    client.LastKeyframeTick != lastAckedKeyframeTick &&
                    client.LastOutcome == ClientReplicationOutcome.BaselineInstalled)
                {
                    lastAckedKeyframeTick = client.LastKeyframeTick;
                    harness.Transport.SendAck(
                        client.Session, client.LastKeyframeTick, client.LastKeyframeTick);
                    completedKeyframes++;
                }
            }

            var fallbacks = harness.Emitter.KeyframeFallbackCount - fallbacksBefore;
            var startedKeyframes = harness.Emitter.EmittedKeyframeCount - keyframesBefore;
            var suppressed = harness.Emitter.KeyframeRestartSuppressedCount - suppressedBefore;
            UnityEngine.Debug.Log(
                $"[2B2] filtered overflow continuous load: units={unitCount}, loadTicks={loadTicks}, " +
                $"fallbacks={fallbacks}, startedKeyframes={startedKeyframes}, completedKeyframes={completedKeyframes}, " +
                $"suppressedRestarts={suppressed}, clientTick={client.LastAppliedTick}, serverTick={harness.Tick}");
            Assert.That(completedKeyframes, Is.GreaterThanOrEqualTo(3),
                "the client keeps receiving and completing snapshots under continuous load");
            Assert.That(startedKeyframes, Is.EqualTo(fallbacks),
                "every started snapshot is a needed new one, not a duplicate restart");
            Assert.That(fallbacks, Is.LessThan(loadTicks / 2),
                "keyframe frequency is bounded by the transfer/pacing budget, not restarted every tick");
            Assert.That(suppressed, Is.GreaterThan(fallbacks),
                "duplicate in-flight recovery requests are suppressed separately from needed snapshots");
            Assert.That(client.LastKeyframe.Any(r => r.Entity.Value == hiddenEnemy.Value), Is.False,
                "the filtered snapshots never leak the hidden enemy id");

            // Stop the load; the client must catch up to the final positions on
            // its own, confirming completed snapshots as they arrive.
            var finalX = loadTicks;
            var caughtUp = false;
            for (var attempt = 0; attempt < 200; attempt++)
            {
                harness.Emitter.TryGetClientView(client.Session, out var view);
                if (!view.KeyframeInFlight &&
                    client.LastKeyframe != null &&
                    client.LastKeyframeTick != lastAckedKeyframeTick &&
                    client.LastOutcome == ClientReplicationOutcome.BaselineInstalled)
                {
                    lastAckedKeyframeTick = client.LastKeyframeTick;
                    harness.Transport.SendAck(
                        client.Session, client.LastKeyframeTick, client.LastKeyframeTick);
                }

                if (!view.KeyframeInFlight &&
                    client.LastAppliedTick >= harness.Tick &&
                    client.Receiver.World.Contains(ids[0]) &&
                    client.Receiver.TryGetUnit(ids[0], out var firstState) &&
                    firstState.PosX == finalX)
                {
                    caughtUp = true;
                    break;
                }

                harness.Step();
            }

            Assert.That(caughtUp, Is.True,
                "after the load stops the client automatically catches up to the server state");
            Assert.That(client.Receiver.World.LiveCount, Is.EqualTo(unitCount));
            Assert.That(client.Receiver.World.Contains(hiddenEnemy), Is.False);
            var states = new ClientUnitState[client.Receiver.World.Capacity];
            var liveCount = client.Receiver.World.CopyLiveStates(states);
            Assert.That(liveCount, Is.EqualTo(unitCount));
            for (var index = 0; index < liveCount; index++)
            {
                var state = states[index];
                var ordinal = (int)(state.Entity.Value - 1000UL);
                Assert.That(ordinal, Is.InRange(0, unitCount - 1));
                Assert.That(state.PosX, Is.EqualTo((ordinal * 10) + finalX));
            }

            // A small change after the confirmed snapshot returns to a delta.
            harness.Source.Move(ids[0], 777_000, 0);
            var deltasBeforeSmall = client.Deltas.Count;
            var fallbacksBeforeSmall = harness.Emitter.KeyframeFallbackCount;
            harness.Step();
            Assert.That(client.Deltas.Count, Is.GreaterThan(deltasBeforeSmall),
                "a small change after the keyframe ACK returns to the delta stream");
            var delta = client.Deltas.Last();
            Assert.That(delta.Updates.Select(r => r.Entity.Value).ToArray(), Is.EqualTo(new ulong[] { 1000 }));
            Assert.That(delta.Updates.Length, Is.EqualTo(1));
            Assert.That(harness.Emitter.KeyframeFallbackCount, Is.EqualTo(fallbacksBeforeSmall),
                "the small change needs no new snapshot");
            Assert.That(client.Receiver.TryGetUnit(ids[0], out var updated) && updated.PosX == 777_000, Is.True);
            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);
            Assert.That(client.Receiver.IsWorldUsable, Is.True);
            Assert.That(harness.Filter.IgnoredUnitCount, Is.Zero);
        }

        [Test]
        public void ResyncAfter1100Cycles_HighIdsAndVisibilityFlips_ChecksumMirrorMatches()
        {
            var harness = new Subpacket2B2Harness();
            var own = new EntityId(1025);
            var ally = new EntityId(5000);
            var enemy = new EntityId(15000);
            var hidden = new EntityId(10050);
            harness.Source.Spawn(own, P1, 0, 0);
            harness.Source.Spawn(ally, P1, 500, 0);
            harness.Source.Spawn(enemy, P2, 5_000, 0);
            harness.Source.Spawn(hidden, P2, 500_000, 0);
            var client = harness.AddClient(P1);

            for (var cycle = 0; cycle < 1100; cycle++)
            {
                var visibleNow = (cycle & 1) == 0;
                harness.Source.Move(own, cycle, 0);
                harness.Source.Move(enemy, visibleNow ? 5_000 : 500_000, 0);
                harness.Source.Move(hidden, visibleNow ? 500_000 : 6_000, 0);
                harness.Step();
                if (cycle > 0 && cycle % 10 == 0)
                {
                    harness.Transport.SendAck(
                        client.Session,
                        client.Receiver.LastAppliedTick,
                        client.Receiver.BaseKeyframeTick);
                }
            }

            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);
            Assert.That(harness.Filter.IgnoredUnitCount, Is.Zero);
            Assert.That(client.Receiver.World.LiveCount, Is.EqualTo(3),
                "own, ally and exactly one of the alternating enemies are visible");
            Assert.That(client.LastAppliedTick, Is.EqualTo(harness.Tick));
            AssertClientMirrorMatchesVisible(harness, client, P1, "after >1100 cycles");

            // After 1100 ticks: lose one delta, change the visible composition
            // and slot ownership (a new visible id shifts later slots), then
            // use a real DeltaResume from the client's last applied tick.
            var lastAppliedBeforeLoss = client.LastAppliedTick;
            harness.Source.Move(own, 1_200, 0);
            harness.Source.Move(enemy, 5_000, 0);
            harness.Source.Move(hidden, 500_000, 0);
            harness.Source.Spawn(new EntityId(6000), P1, 700, 0);
            harness.Transport.DropNext = true;
            harness.Transport.DropSession = client.Session;
            harness.Step();
            Assert.That(client.LastAppliedTick, Is.EqualTo(lastAppliedBeforeLoss),
                "the dropped delta leaves the client at its last applied tick");

            harness.Transport.RequestDeltaResume(client.Session, lastAppliedBeforeLoss);
            harness.Deliver();
            Assert.That(client.LastOutcome, Is.EqualTo(ClientReplicationOutcome.Applied),
                "DeltaResume from the last applied tick catches up through the filtered delta");
            Assert.That(client.LastAppliedTick, Is.EqualTo(harness.Tick));
            AssertClientMirrorMatchesVisible(harness, client, P1, "after real DeltaResume recovery");
            Assert.That(client.Receiver.World.Contains(hidden), Is.False);
            Assert.That(client.Receiver.World.Contains(enemy), Is.True);
            Assert.That(client.Receiver.World.Contains(new EntityId(6000)), Is.True);

            // Reattach: alter composition and slots again, then verify the
            // forced filtered keyframe and the following normal delta.
            harness.Source.Move(own, 1_250, 0);
            harness.Source.Move(enemy, 500_000, 0);
            harness.Source.Move(hidden, 8_000, 0);
            harness.Source.Spawn(new EntityId(7000), P1, 900, 0);
            harness.Step();
            harness.Transport.Reattach(client.Session, P1);
            harness.Deliver();
            Assert.That(client.LastOutcome, Is.EqualTo(ClientReplicationOutcome.BaselineInstalled));
            Assert.That(client.LastKeyframe, Is.Not.Null);
            Assert.That(client.LastKeyframe.Any(r => r.Entity.Value == enemy.Value), Is.False,
                "the filtered keyframe contains no hidden ids");
            Assert.That(client.LastKeyframe.Any(r => r.Entity.Value == hidden.Value), Is.True);
            AssertClientMirrorMatchesVisible(harness, client, P1, "after Reattach keyframe");
            var reattachTick = client.LastKeyframeTick;
            harness.Transport.SendAck(client.Session, reattachTick, reattachTick);

            harness.Source.Move(own, 1_300, 0);
            var deltasBefore = client.Deltas.Count;
            harness.Step();
            Assert.That(client.Deltas.Count, Is.GreaterThan(deltasBefore));
            Assert.That(client.LastOutcome, Is.EqualTo(ClientReplicationOutcome.Applied));
            Assert.That(client.Deltas.Last().Updates.Select(r => r.Entity.Value).ToArray(),
                Is.EqualTo(new ulong[] { 1025 }));
            AssertClientMirrorMatchesVisible(harness, client, P1, "after post-Reattach delta");
            Assert.That(client.Receiver.ChecksumMismatchCount, Is.Zero);
            Assert.That(harness.Filter.IgnoredUnitCount, Is.Zero);
            UnityEngine.Debug.Log(
                $"[2B2] resync>1100 + packet-loss + DeltaResume + Reattach: tick={harness.Tick}, " +
                $"clientTick={client.LastAppliedTick}, keyframes={harness.Emitter.EmittedKeyframeCount}, " +
                $"fallbacks={harness.Emitter.KeyframeFallbackCount}, suppressed={harness.Emitter.KeyframeRestartSuppressedCount}, " +
                $"deltas={client.Deltas.Count}, mirror={client.Receiver.World.LiveCount}");
        }

        private static void AssertClientMirrorMatchesVisible(
            Subpacket2B2Harness harness,
            Subpacket2B2Client client,
            PlayerId player,
            string context)
        {
            Span<EntityId> visible = stackalloc EntityId[16];
            Assert.That(harness.Filter.TryCopyVisibleEntities(harness.Tick, player, visible, out var count),
                Is.True, $"{context}: reference visible set must exist");
            var expectedStates = new List<(ulong Id, ServerUnitSnapshot Snapshot)>();
            var sourceSnapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
            var sourceCount = harness.Source.CopySnapshots(sourceSnapshots);
            for (var index = 0; index < count; index++)
            {
                var found = false;
                for (var sourceIndex = 0; sourceIndex < sourceCount; sourceIndex++)
                {
                    if (sourceSnapshots[sourceIndex].Entity.Value == visible[index].Value)
                    {
                        expectedStates.Add((visible[index].Value, sourceSnapshots[sourceIndex]));
                        found = true;
                        break;
                    }
                }

                Assert.That(found, Is.True, $"{context}: visible id {visible[index].Value} is in the source");
            }

            var mirrorStates = new ClientUnitState[client.Receiver.World.Capacity];
            var mirrorCount = client.Receiver.World.CopyLiveStates(mirrorStates);
            Assert.That(mirrorCount, Is.EqualTo(expectedStates.Count),
                $"{context}: client holds exactly the reference visible set");
            for (var index = 0; index < mirrorCount; index++)
            {
                var state = mirrorStates[index];
                var match = false;
                for (var expectedIndex = 0; expectedIndex < expectedStates.Count; expectedIndex++)
                {
                    var expected = expectedStates[expectedIndex];
                    if (expected.Id != state.Entity.Value)
                    {
                        continue;
                    }

                    Assert.That(state.Owner, Is.EqualTo(expected.Snapshot.Owner), $"{context}: owner");
                    Assert.That(state.PosX, Is.EqualTo(expected.Snapshot.Position.X), $"{context}: x");
                    Assert.That(state.PosZ, Is.EqualTo(expected.Snapshot.Position.Z), $"{context}: z");
                    Assert.That(state.Health, Is.EqualTo(expected.Snapshot.CurrentHealth), $"{context}: health");
                    match = true;
                    break;
                }

                Assert.That(match, Is.True,
                    $"{context}: client id {state.Entity.Value} belongs to the reference visible set");
            }
        }

        [Test]
        public void Emitter_GcZero_AndTiming_At1024HighIdLiveUnits()
        {
            var filterOnly = new FogOfWarReplicationFilter();
            var world = new ServerUnitSnapshot[1025];
            for (var index = 0; index < world.Length; index++)
            {
                world[index] = new ServerUnitSnapshot(
                    new EntityId((ulong)(1000 + index)), P1,
                    new WorldPointMm(index * 26, 0), 100, false, default, default, false);
            }

            for (var warmup = 0; warmup < 32; warmup++)
            {
                var warmupOffset = warmup & 1;
                filterOnly.UpdateTick(
                    (ulong)warmup,
                    world.AsSpan(warmupOffset, 1024),
                    1024);
            }

            var filterRecorder = UnityEngine.Profiling.Recorder.Get("GC.Alloc");
            filterRecorder.enabled = false;
            filterRecorder.FilterToCurrentThread();
            var filterStart = DateTime.UtcNow;
            filterRecorder.enabled = true;
            for (var iteration = 0; iteration < 60; iteration++)
            {
                var offset = iteration & 1;
                filterOnly.UpdateTick(
                    (ulong)(100 + iteration),
                    world.AsSpan(offset, 1024),
                    1024);
            }

            filterRecorder.enabled = false;
            var filterElapsedMs = (DateTime.UtcNow - filterStart).TotalMilliseconds;
            UnityEngine.Debug.Log(
                $"[2B2 GC] filter only 60 ticks at 1024 live high ids (two 1024 slices from 1025 entries, " +
                $"slot reassignment each tick): {filterElapsedMs:F1} ms ({filterElapsedMs / 60.0:F3} ms/tick), " +
                $"GC.Alloc blocks={filterRecorder.sampleBlockCount}, " +
                $"ownerBytes={VisibilityHistoryRing.Capacity * VisibilityHistoryRing.SlotOwnerCapacity * 8}, " +
                $"maskBytes={VisibilityHistoryRing.Capacity * VisibilityHistoryRing.PlayerMaskCapacity * BitMask1024.SizeBytes}, " +
                $"ignored={filterOnly.IgnoredUnitCount}");
            Assert.That(filterRecorder.sampleBlockCount, Is.Zero,
                "visibility filter on 1024 high ids with slot reassignment must be allocation-free");

            var harness = new Subpacket2B2Harness();
            harness.Transport.CapturePayloads = false;
            for (var index = 0; index < 1024; index++)
            {
                harness.Source.Spawn(new EntityId((ulong)(1000 + index)), P1, index * 10, 0);
            }

            var client = harness.AddClient(P1);
            Assert.That(harness.Filter.IgnoredUnitCount, Is.Zero);

            var tick = harness.Tick;
            for (var index = 0; index < 128; index++)
            {
                harness.Source.Move(new EntityId((ulong)(1000 + index)), index * 10 + 1, 0);
                harness.Emitter.OnTickCompleted(++tick);
            }

            var deltasBeforeWindow = harness.Emitter.EmittedDeltaCount;
            var keyframesBeforeWindow = harness.Emitter.EmittedKeyframeCount;
            var slicesBeforeWindow = harness.Emitter.EmittedSliceCount;
            var fallbacksBeforeWindow = harness.Emitter.KeyframeFallbackCount;
            var start = DateTime.UtcNow;
            Assert.That(
                () =>
                {
                    for (var iteration = 0; iteration < 60; iteration++)
                    {
                        harness.Source.Move(
                            new EntityId((ulong)(1000 + (iteration % 128))),
                            iteration * 3, iteration * 7);
                        harness.Emitter.OnTickCompleted(++tick);
                    }
                },
                Is.Not.AllocatingGCMemory(),
                "filter + entity-id filtered delta path must be allocation-free at 1024 live high ids");
            var elapsedMs = (DateTime.UtcNow - start).TotalMilliseconds;
            var windowDeltas = harness.Emitter.EmittedDeltaCount - deltasBeforeWindow;
            var windowKeyframes = harness.Emitter.EmittedKeyframeCount - keyframesBeforeWindow;
            var windowSlices = harness.Emitter.EmittedSliceCount - slicesBeforeWindow;
            var windowFallbacks = harness.Emitter.KeyframeFallbackCount - fallbacksBeforeWindow;
            UnityEngine.Debug.Log(
                $"[2B2 GC] filter+emitter measured window 60 ticks at 1024 live high ids: " +
                $"{elapsedMs:F1} ms ({elapsedMs / 60.0:F3} ms/tick), windowDeltas={windowDeltas}, " +
                $"windowKeyframes={windowKeyframes}, windowSlices={windowSlices}, " +
                $"windowFallbacks={windowFallbacks}, totalDeltas={harness.Emitter.EmittedDeltaCount}, " +
                $"totalFallbacks={harness.Emitter.KeyframeFallbackCount}, client={client.Session}");
            Assert.That(windowDeltas, Is.EqualTo(60), "the measured window emits one delta per tick");
            Assert.That(windowFallbacks, Is.Zero, "no fallback occurs in the steady measured window");
            Assert.That(windowKeyframes, Is.Zero, "no keyframe is started in the measured window");
            Assert.That(harness.Emitter.SnapshotShortfallCount, Is.Zero);
            Assert.That(harness.Emitter.SendFailureCount, Is.Zero);
        }

        private static void DrainKeyframe(Subpacket2B2Harness harness, Subpacket2B2Client client)
        {
            for (var tick = 0; tick < 32; tick++)
            {
                harness.Emitter.TryGetClientView(client.Session, out var view);
                if (!view.KeyframeInFlight)
                {
                    return;
                }

                harness.Step();
            }

            harness.Emitter.TryGetClientView(client.Session, out var finalView);
            Assert.That(finalView.KeyframeInFlight, Is.False, "keyframe slices must finish draining");
        }

        private sealed class Subpacket2B2Source : IServerSnapshotSource
        {
            private readonly ServerUnitSnapshot[] _units =
                new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];

            public int Count { get; private set; }

            public void Spawn(EntityId entity, PlayerId owner, int x, int z, int health = 100)
            {
                var snapshot = new ServerUnitSnapshot(
                    entity, owner, new WorldPointMm(x, z), health, false, default, default, false);
                var index = Count;
                while (index > 0 && _units[index - 1].Entity.Value > entity.Value)
                {
                    _units[index] = _units[index - 1];
                    index--;
                }

                _units[index] = snapshot;
                Count++;
            }

            public void Move(EntityId entity, int x, int z)
            {
                var index = RequireIndex(entity);
                var unit = _units[index];
                _units[index] = new ServerUnitSnapshot(
                    unit.Entity, unit.Owner, new WorldPointMm(x, z), unit.CurrentHealth,
                    unit.HasMoveTarget, unit.MoveTarget, unit.AttackTarget,
                    unit.AutoAcquireEnemies, unit.UnitKind, unit.BlueprintId);
            }

            public void Damage(EntityId entity, int health)
            {
                var index = RequireIndex(entity);
                var unit = _units[index];
                _units[index] = new ServerUnitSnapshot(
                    unit.Entity, unit.Owner, unit.Position, health,
                    unit.HasMoveTarget, unit.MoveTarget, unit.AttackTarget,
                    unit.AutoAcquireEnemies, unit.UnitKind, unit.BlueprintId);
            }

            public void SetOwner(EntityId entity, PlayerId owner)
            {
                var index = RequireIndex(entity);
                var unit = _units[index];
                _units[index] = new ServerUnitSnapshot(
                    unit.Entity, owner, unit.Position, unit.CurrentHealth,
                    unit.HasMoveTarget, unit.MoveTarget, unit.AttackTarget,
                    unit.AutoAcquireEnemies, unit.UnitKind, unit.BlueprintId);
            }

            public int CopySnapshots(Span<ServerUnitSnapshot> destination)
            {
                if (destination.Length < Count)
                {
                    return -1;
                }

                _units.AsSpan(0, Count).CopyTo(destination);
                return Count;
            }

            private int RequireIndex(EntityId entity)
            {
                for (var index = 0; index < Count; index++)
                {
                    if (_units[index].Entity == entity)
                    {
                        return index;
                    }
                }

                throw new InvalidOperationException($"entity {entity} is not in the world");
            }
        }

        private sealed class Subpacket2B2Transport : IReplicationTransport
        {
            public sealed class Packet
            {
                public SessionId Session;
                public byte[] Payload;
                public int Length;
            }

            public readonly List<Packet> Packets = new List<Packet>();
            public bool CapturePayloads = true;
            public bool DropNext;
            public SessionId DropSession;

            public event Action<SessionId, MatchId, PlayerId> SessionAttached;
            public event Action<SessionId, MatchId, PlayerId> SessionReattached;
            public event Action<SessionId> PostSessionReattached;
            public event Action<SessionId, TransportDisconnectReason> SessionDetached;
            public event Action<ReplicationFeedbackMessage> FeedbackReceived;

            public void Attach(SessionId session, PlayerId player) =>
                SessionAttached?.Invoke(session, default, player);

            public void Reattach(SessionId session, PlayerId player)
            {
                SessionReattached?.Invoke(session, default, player);
                PostSessionReattached?.Invoke(session);
            }

            public void SendAck(SessionId session, ulong lastAppliedTick, ulong baseKeyframeTick)
            {
                var ack = SnapshotAck.CreateProgress(lastAppliedTick, baseKeyframeTick);
                var buffer = new byte[SnapshotAckCodec.SizeBytes];
                Assert.That(SnapshotAckCodec.TryEncode(ack, buffer, out var written),
                    Is.EqualTo(SnapshotAckCodecResult.Ok));
                FeedbackReceived?.Invoke(new ReplicationFeedbackMessage(
                    session, TransportMessageType.SnapshotAck, buffer, 0, written));
            }

            public void RequestSnapshot(SessionId session)
            {
                var request = new ReplicationRequestWire(
                    ReplicationRequestWireKind.SnapshotRequest, 1, 0, 0, 0);
                SendRequest(session, in request);
            }

            public void RequestDeltaResume(SessionId session, ulong lastAppliedTick)
            {
                var request = new ReplicationRequestWire(
                    ReplicationRequestWireKind.DeltaResume, 1, lastAppliedTick, 0, 0);
                SendRequest(session, in request);
            }

            public bool SendToSession(SessionId session, ulong envelopeTick, byte[] buffer, int length)
            {
                if (DropNext && session == DropSession)
                {
                    DropNext = false;
                    return true;
                }

                if (!CapturePayloads)
                {
                    return true;
                }

                var payload = new byte[length];
                Array.Copy(buffer, 0, payload, 0, length);
                Packets.Add(new Packet { Session = session, Payload = payload, Length = length });
                return true;
            }

            private void SendRequest(SessionId session, in ReplicationRequestWire request)
            {
                var buffer = new byte[ReplicationRequestCodec.SizeBytes];
                Assert.That(ReplicationRequestCodec.TryEncode(request, buffer, out var written),
                    Is.EqualTo(ReplicationRequestCodecResult.Ok));
                FeedbackReceived?.Invoke(new ReplicationFeedbackMessage(
                    session, TransportMessageType.ReplicationRequest, buffer, 0, written));
            }
        }

        private sealed class Decoded : IDisposable
        {
            public Decoded(in DeltaSnapshotHeader header,
                ReadOnlySpan<DeltaAddRecord> adds,
                ReadOnlySpan<DeltaUpdateRecord> updates,
                ReadOnlySpan<DeltaRemoveRecord> removes)
            {
                Header = header;
                Adds = adds.ToArray();
                Updates = updates.ToArray();
                Removes = removes.ToArray();
            }

            public DeltaSnapshotHeader Header { get; }
            public DeltaAddRecord[] Adds { get; }
            public DeltaUpdateRecord[] Updates { get; }
            public DeltaRemoveRecord[] Removes { get; }
            public void Dispose() { }
        }

        private sealed class Subpacket2B2Client
        {
            private readonly DeltaAddRecord[] _adds = new DeltaAddRecord[1024];
            private readonly DeltaUpdateRecord[] _updates = new DeltaUpdateRecord[4096];
            private readonly DeltaRemoveRecord[] _removes = new DeltaRemoveRecord[1024];
            private readonly DeltaAddRecord[] _keyframe =
                new DeltaAddRecord[SimulationConstants.MaxUnitsPerMatch];

            private ushort _keyframeSeq;
            private ulong _keyframeTick;
            private int _parts;
            private int _partsReceived;
            private int _units;
            private int _unitCount;
            private long _nowMs;

            public Subpacket2B2Client(SessionId session, PlayerId player, int capacity)
            {
                Session = session;
                Player = player;
                Receiver = new ClientReplicationReceiver(capacity);
            }

            public SessionId Session { get; }
            public PlayerId Player { get; }
            public ClientReplicationReceiver Receiver { get; }
            public List<Decoded> Deltas { get; } = new List<Decoded>();
            public DeltaAddRecord[] LastKeyframe { get; private set; }
            public ulong LastKeyframeTick => _keyframeTick;
            public ulong LastAppliedTick => Receiver.LastAppliedTick;
            public ClientReplicationOutcome LastOutcome { get; private set; }

            public void Receive(Subpacket2B2Transport.Packet packet)
            {
                var payload = packet.Payload.AsSpan(0, packet.Length);
                if (payload[0] == KeyframeSliceCodec.MessageType)
                {
                    var slice = KeyframeSliceCodec.TryDecodeSlice(
                        payload, _adds, out var header, out var read);
                    Assert.That(slice, Is.EqualTo(KeyframeSliceCodecResult.Ok));
                    if (_keyframeSeq != header.KeyframeSeq)
                    {
                        _keyframeSeq = header.KeyframeSeq;
                        _keyframeTick = header.Tick;
                        _parts = header.PartCount;
                        _units = (int)header.TotalUnitCount;
                        _partsReceived = 0;
                        _unitCount = 0;
                    }

                    _adds.AsSpan(0, read).CopyTo(_keyframe.AsSpan(_unitCount));
                    _unitCount += read;
                    _partsReceived++;
                    if (_partsReceived < _parts)
                    {
                        return;
                    }

                    Assert.That(_unitCount, Is.EqualTo(_units));
                    LastKeyframe = _keyframe.AsSpan(0, _unitCount).ToArray();
                    LastOutcome = Receiver.ReceiveKeyframe(
                        NextNowMs(), _keyframeSeq, _keyframeTick, _keyframe.AsSpan(0, _unitCount));
                    return;
                }

                Assert.That(payload[0], Is.EqualTo(DeltaSnapshotProtocol.MessageTypeDelta));
                Assert.That(DeltaSnapshotWireCodec.TryDecode(
                    payload, out var deltaHeader, _adds, _updates, _removes),
                    Is.EqualTo(DeltaCodecResult.Ok));
                var decoded = new Decoded(
                    in deltaHeader,
                    _adds.AsSpan(0, deltaHeader.AddCount),
                    _updates.AsSpan(0, deltaHeader.UpdateCount),
                    _removes.AsSpan(0, deltaHeader.RemoveCount));
                Deltas.Add(decoded);
                LastOutcome = Receiver.ReceiveDelta(
                    NextNowMs(),
                    in deltaHeader,
                    deltaHeader.KeyframeRef,
                    _adds.AsSpan(0, deltaHeader.AddCount),
                    _updates.AsSpan(0, deltaHeader.UpdateCount),
                    _removes.AsSpan(0, deltaHeader.RemoveCount));
            }

            private long NextNowMs() => _nowMs += 50;
        }

        private sealed class Subpacket2B2Harness
        {
            private int _packetCursor;

            public Subpacket2B2Harness(
                ServerReplicationEmitterConfig? config = null,
                bool filterEnabled = true)
            {
                Filter = new FogOfWarReplicationFilter(filterEnabled);
                Emitter = new ServerReplicationEmitter(
                    Source,
                    Transport,
                    config ?? ServerReplicationEmitterConfig.Default,
                    Filter);
            }

            public Subpacket2B2Source Source { get; } = new Subpacket2B2Source();
            public Subpacket2B2Transport Transport { get; } = new Subpacket2B2Transport();
            public FogOfWarReplicationFilter Filter { get; }
            public ServerReplicationEmitter Emitter { get; }
            public List<Subpacket2B2Client> Clients { get; } = new List<Subpacket2B2Client>();
            public ulong Tick { get; private set; }

            public Subpacket2B2Client AddClient(PlayerId player, int capacity = ClientReplicationWorld.DefaultCapacity)
            {
                var client = new Subpacket2B2Client(new SessionId(Guid.NewGuid()), player, capacity);
                Clients.Add(client);
                Transport.Attach(client.Session, player);
                Transport.RequestSnapshot(client.Session);
                Deliver();
                return client;
            }

            public void Step(int count = 1)
            {
                for (var index = 0; index < count; index++)
                {
                    Emitter.OnTickCompleted(++Tick);
                    Deliver();
                }
            }

            public void Deliver()
            {
                for (; _packetCursor < Transport.Packets.Count; _packetCursor++)
                {
                    var packet = Transport.Packets[_packetCursor];
                    for (var index = 0; index < Clients.Count; index++)
                    {
                        if (Clients[index].Session == packet.Session)
                        {
                            Clients[index].Receive(packet);
                            break;
                        }
                    }
                }
            }
        }
    }
}
