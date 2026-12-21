using System;
using GlobalFront.Client;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine;
using EntityId = GlobalFront.Core.Model.EntityId;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit 8dabda4 finding 05 (P1): the simulation keys factions by
    /// PlayerId.Value, but the dedicated lobby owns a SLOT-indexed table.
    /// These tests pin the remediation: the runner re-keys the table from the
    /// actual sorted owners before the match starts (also after a lobby
    /// departure shifted the ids to [2, 3]), neutral map objects are not
    /// player-buildable, an uncovered player fails closed instead of
    /// bypassing the gate, and SetPlayerFactions re-derives the horde flag.
    /// </summary>
    [TestFixture]
    public sealed class FactionMapRemediationTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);
        private static readonly PlayerId PlayerThree = new PlayerId(3);

        // ------------------------------------------------------------------
        // Runner: 1v1 with a declared faction table
        // ------------------------------------------------------------------

        [Test]
        public void Runner1v1_FactionTable_ProvisionsAndGatesByPlayerId()
        {
            RunRts1v1(
                lobbyDeparture: false,
                playerFactions: new byte[] { FactionId.USA, FactionId.China },
                (runner, pipe, clock, clients) =>
                {
                    var server = runner.Host.Server;
                    var usa = clients[0].Endpoint.Player;
                    var china = clients[1].Endpoint.Player;
                    Assert.That(usa, Is.EqualTo(PlayerOne));
                    Assert.That(china, Is.EqualTo(PlayerTwo));

                    AssertFactionBase(server, usa, hqBlueprint: 110, builderBlueprint: 174);
                    AssertFactionBase(server, china, hqBlueprint: 210, builderBlueprint: 224);

                    var usaBuilder = FindUnitByBlueprint(server, usa, 174).Entity;
                    var chinaBuilder = FindUnitByBlueprint(server, china, 224).Entity;

                    // Own-faction barracks build through the wire gate.
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(usa, 1, server.CurrentTick + 1),
                            usaBuilder, new BlueprintId(113), -100, 0),
                        Is.EqualTo(MatchCommandRejection.None),
                        "the USA player builds USA barracks");
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(china, 1, server.CurrentTick + 1),
                            chinaBuilder, new BlueprintId(213), 100, 0),
                        Is.EqualTo(MatchCommandRejection.None),
                        "the China player builds China barracks");

                    // Cross-faction builds are refused without mutation.
                    var usaCredits = server.Economy.GetCredits(usa);
                    var chinaCredits = server.Economy.GetCredits(china);
                    var unitsBefore = server.UnitCount;

                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(usa, 2, server.CurrentTick + 1),
                            usaBuilder, new BlueprintId(213), -90, 0),
                        Is.EqualTo(MatchCommandRejection.FactionMismatch),
                        "the USA player cannot build China barracks");
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(china, 2, server.CurrentTick + 1),
                            chinaBuilder, new BlueprintId(113), 90, 0),
                        Is.EqualTo(MatchCommandRejection.FactionMismatch),
                        "the China player cannot build USA barracks");

                    Assert.That(server.Economy.GetCredits(usa), Is.EqualTo(usaCredits));
                    Assert.That(server.Economy.GetCredits(china), Is.EqualTo(chinaCredits));
                    Assert.That(server.UnitCount, Is.EqualTo(unitsBefore));
                });
        }

        [Test]
        public void Runner1v1_ShiftedLobbyIds_FactionsFollowSlots_NotPlayerIds()
        {
            // The audit lobby: the first participant leaves before the start,
            // the replacements take PlayerIds 2 and 3 (OD-3 never reuses the
            // retired id). The slot table [USA, China] must follow the SORTED
            // OWNERS, not the raw PlayerId values: the old direct hand-off
            // gave player 2 the China slot and let player 3 bypass the gate
            // past the array's end.
            RunRts1v1(
                lobbyDeparture: true,
                playerFactions: new byte[] { FactionId.USA, FactionId.China },
                (runner, pipe, clock, clients) =>
                {
                    var server = runner.Host.Server;
                    var usa = clients[0].Endpoint.Player;
                    var china = clients[1].Endpoint.Player;
                    Assert.That(usa, Is.EqualTo(PlayerTwo),
                        "the retired PlayerId 1 is never handed out again");
                    Assert.That(china, Is.EqualTo(PlayerThree));

                    AssertFactionBase(server, usa, hqBlueprint: 110, builderBlueprint: 174);
                    AssertFactionBase(server, china, hqBlueprint: 210, builderBlueprint: 224);

                    var usaBuilder = FindUnitByBlueprint(server, usa, 174).Entity;
                    var chinaBuilder = FindUnitByBlueprint(server, china, 224).Entity;

                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(usa, 1, server.CurrentTick + 1),
                            usaBuilder, new BlueprintId(113), -100, 0),
                        Is.EqualTo(MatchCommandRejection.None),
                        "slot 0's faction (USA) belongs to PlayerId 2");
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(china, 1, server.CurrentTick + 1),
                            chinaBuilder, new BlueprintId(213), 100, 0),
                        Is.EqualTo(MatchCommandRejection.None),
                        "slot 1's faction (China) belongs to PlayerId 3");

                    // Both cross-builds must be refused — the old code skipped
                    // the gate entirely for ids >= the slot array's length.
                    var usaCredits = server.Economy.GetCredits(usa);
                    var chinaCredits = server.Economy.GetCredits(china);
                    var unitsBefore = server.UnitCount;

                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(usa, 2, server.CurrentTick + 1),
                            usaBuilder, new BlueprintId(213), -90, 0),
                        Is.EqualTo(MatchCommandRejection.FactionMismatch),
                        "PlayerId 2 does not inherit China from slot index 2");
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(china, 2, server.CurrentTick + 1),
                            chinaBuilder, new BlueprintId(113), 90, 0),
                        Is.EqualTo(MatchCommandRejection.FactionMismatch),
                        "PlayerId 3 must not bypass the gate past the array's end");

                    Assert.That(server.Economy.GetCredits(usa), Is.EqualTo(usaCredits));
                    Assert.That(server.Economy.GetCredits(china), Is.EqualTo(chinaCredits));
                    Assert.That(server.UnitCount, Is.EqualTo(unitsBefore));
                });
        }

        // ------------------------------------------------------------------
        // TryOrderBuild: neutral rows and fail-closed coverage
        // ------------------------------------------------------------------

        [Test]
        public void TryOrderBuild_NeutralBlueprints_RejectedWithoutMutation()
        {
            // The neutral world rows (1/2/10/11, zero cost) are map scenery,
            // not player construction — with AND without a faction table.
            ushort[] neutral = { 1, 2, 10, 11 };
            var tables = new byte[][]
            {
                null,
                new byte[] { FactionId.None, FactionId.USA },
            };

            for (var tableIndex = 0; tableIndex < tables.Length; tableIndex++)
            {
                var server = CreateFundedServer(tables[tableIndex]);
                var builder = SpawnBuilder(server, PlayerOne, 900);
                var creditsBefore = server.Economy.GetCredits(PlayerOne);
                var unitsBefore = server.UnitCount;

                for (var index = 0; index < neutral.Length; index++)
                {
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(PlayerOne, (uint)(index + 1), 1UL),
                            builder, new BlueprintId(neutral[index]), index * 10, 0),
                        Is.EqualTo(MatchCommandRejection.InvalidPayload),
                        $"neutral blueprint {neutral[index]} is not player-buildable");
                }

                Assert.That(
                    server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore),
                    "a refused neutral order debits nothing");
                Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                    "a refused neutral order spawns no frame");
                Assert.That(server.Construction.Count, Is.EqualTo(0));
            }
        }

        [Test]
        public void TryOrderBuild_PlayerOutsideFactionTable_FailsClosed()
        {
            // The table covers PlayerId 1 only; PlayerId 3 cannot prove a
            // faction, so the gate refuses instead of skipping (the old
            // bounds check let the order through).
            var server = CreateFundedServer(new byte[] { FactionId.None, FactionId.USA });
            var builder = SpawnBuilder(server, PlayerThree, 900);
            var creditsBefore = server.Economy.GetCredits(PlayerThree);

            Assert.That(
                server.TryOrderBuild(
                    BuildHeader(PlayerThree, 1, 1UL),
                    builder, new BlueprintId(113), 0, 0),
                Is.EqualTo(MatchCommandRejection.FactionMismatch),
                "an uncovered player fails closed, not bypasses the gate");
            Assert.That(
                server.Economy.GetCredits(PlayerThree), Is.EqualTo(creditsBefore));
            Assert.That(server.Construction.Count, Is.EqualTo(0));

            // A covered player whose slot declares no faction also fails
            // closed against a factioned row. PlayerId 1 reads index 1, so
            // the table must hold None at index 1 (index 0 is the invalid
            // PlayerId 0 and never consulted).
            var noneServer = CreateFundedServer(new byte[] { FactionId.None, FactionId.None });
            var noneBuilder = SpawnBuilder(noneServer, PlayerOne, 950);
            Assert.That(
                noneServer.TryOrderBuild(
                    BuildHeader(PlayerOne, 1, 1UL),
                    noneBuilder, new BlueprintId(113), 10, 0),
                Is.EqualTo(MatchCommandRejection.FactionMismatch),
                "a faction-less slot cannot build a factioned row");
        }

        // ------------------------------------------------------------------
        // SetPlayerFactions: horde presence re-derived
        // ------------------------------------------------------------------

        [Test]
        public void SetPlayerFactions_ReDerivesHordePresence()
        {
            var server = new MatchServer();
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-150_000, 0), 500);

            var horde = new EntityId[5];
            for (var index = 0; index < horde.Length; index++)
            {
                horde[index] = server.SpawnUnitWithEntity(
                    new EntityId(10 + (uint)index), PlayerOne,
                    new CombatStats(100, 20, 7000, 10),
                    new WorldPointMm(index * 1000, 0),
                    500, false, UnitKinds.Infantry);
            }

            // No table yet: the horde walk is off, base speed 500.
            Assert.That(
                MarchOneTick(server, horde[0], sequence: 1), Is.EqualTo(500),
                "a faction-less server grants no horde bonus");

            // Install China for PlayerId 1 pre-start: the flag must appear.
            server.SetPlayerFactions(new byte[] { FactionId.None, FactionId.China });
            Assert.That(
                MarchOneTick(server, horde[0], sequence: 2), Is.EqualTo(550),
                "five clustered China infantry earn the +10% horde march");

            // Replace the table: the flag must be re-derived, not stale.
            server.SetPlayerFactions(new byte[] { FactionId.None, FactionId.USA });
            Assert.That(
                MarchOneTick(server, horde[0], sequence: 3), Is.EqualTo(500),
                "a replaced table without China drops the horde bonus");

            // Clearing the table disables the faction-gated rules again.
            server.SetPlayerFactions(new byte[] { FactionId.None, FactionId.China });
            server.SetPlayerFactions(null);
            Assert.That(
                MarchOneTick(server, horde[0], sequence: 4), Is.EqualTo(500),
                "a cleared table disables the horde walk");
        }

        // ------------------------------------------------------------------
        // BuildFactionsByPlayerId: the re-keying contract
        // ------------------------------------------------------------------

        [Test]
        public void BuildFactionsByPlayerId_MapsSlotsToIds_WithUsaFallback()
        {
            var owners = new[] { PlayerTwo, PlayerThree };

            var map = DedicatedServerRunner.BuildFactionsByPlayerId(
                owners, new byte[] { FactionId.USA, FactionId.China });
            Assert.That(map.Length, Is.EqualTo(4));
            Assert.That(map[0], Is.EqualTo(FactionId.None), "PlayerId 0 is invalid");
            Assert.That(map[1], Is.EqualTo(FactionId.None), "the retired id holds no faction");
            Assert.That(map[2], Is.EqualTo(FactionId.USA));
            Assert.That(map[3], Is.EqualTo(FactionId.China));

            // A short table falls back to USA exactly like the roster
            // provisioning does for a missing slot.
            var shortTable = DedicatedServerRunner.BuildFactionsByPlayerId(
                owners, new byte[] { FactionId.China });
            Assert.That(shortTable[2], Is.EqualTo(FactionId.China));
            Assert.That(shortTable[3], Is.EqualTo(FactionId.USA));

            // An invalid slot value falls back to USA as well.
            var invalidSlot = DedicatedServerRunner.BuildFactionsByPlayerId(
                owners, new byte[] { 99, FactionId.GLA });
            Assert.That(invalidSlot[2], Is.EqualTo(FactionId.USA));
            Assert.That(invalidSlot[3], Is.EqualTo(FactionId.GLA));
        }

        [Test]
        public void BuildFactionsByPlayerId_NullTable_MapsEveryOwnerToUsa()
        {
            // A factions:null RTS lobby provisions USA rows; the map must agree.
            var owners = new[] { PlayerOne, PlayerTwo };
            var map = DedicatedServerRunner.BuildFactionsByPlayerId(owners, null);
            Assert.That(map.Length, Is.EqualTo(3));
            Assert.That(map[1], Is.EqualTo(FactionId.USA));
            Assert.That(map[2], Is.EqualTo(FactionId.USA));
        }

        // ------------------------------------------------------------------
        // RTS factions:null lobby — a USA builder may not raise foreign rows
        // ------------------------------------------------------------------

        [Test]
        public void RunnerRts_FactionsNull_USABuilderCannotBuildForeignFaction()
        {
            // The audit concern: a normal RTS match started WITHOUT an explicit
            // faction table provisions USA HQ + Dozer. That USA builder must not
            // be able to raise China barracks (213) or a Russia factory (414) —
            // FactionMismatch with no debit, no frame, no registry change.
            RunRts1v1(
                lobbyDeparture: false,
                playerFactions: null,
                (runner, pipe, clock, clients) =>
                {
                    var server = runner.Host.Server;
                    var usa = clients[0].Endpoint.Player;
                    AssertFactionBase(server, usa, hqBlueprint: 110, builderBlueprint: 174);
                    var builder = FindUnitByBlueprint(server, usa, 174).Entity;

                    var creditsBefore = server.Economy.GetCredits(usa);
                    var unitsBefore = server.UnitCount;

                    // Foreign builds refused while the builder is still free.
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(usa, 1, server.CurrentTick + 1),
                            builder, new BlueprintId(213), -90, 0),
                        Is.EqualTo(MatchCommandRejection.FactionMismatch),
                        "a factions:null RTS USA builder cannot build China barracks");
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(usa, 2, server.CurrentTick + 1),
                            builder, new BlueprintId(414), -80, 0),
                        Is.EqualTo(MatchCommandRejection.FactionMismatch),
                        "a factions:null RTS USA builder cannot build a Russia factory");

                    Assert.That(server.Economy.GetCredits(usa), Is.EqualTo(creditsBefore),
                        "the refused foreign builds debit nothing");
                    Assert.That(server.UnitCount, Is.EqualTo(unitsBefore),
                        "the refused foreign builds spawn no frame");
                    Assert.That(server.Construction.Count, Is.EqualTo(0),
                        "the refused foreign builds start no site");

                    // The own USA barracks still builds.
                    Assert.That(
                        server.TryOrderBuild(
                            BuildHeader(usa, 3, server.CurrentTick + 1),
                            builder, new BlueprintId(113), -100, 0),
                        Is.EqualTo(MatchCommandRejection.None),
                        "the USA builder still builds USA barracks");
                });
        }

        // ------------------------------------------------------------------
        // SetPlayerFactions: pre-start window, freeze, defensive copy
        // ------------------------------------------------------------------

        [Test]
        public void SetPlayerFactions_AtCurrentTickAboveZero_PreStart_Succeeds()
        {
            // Forming-phase ticks advance CurrentTick before the roster spawns;
            // the map must still be configurable in that window.
            var server = CreateHordeServer();
            server.ExecuteTicks(3);
            Assert.That(server.CurrentTick, Is.GreaterThan(0UL));

            Assert.DoesNotThrow(
                () => server.SetPlayerFactions(new byte[] { FactionId.None, FactionId.China }));
            Assert.That(
                MarchOneTick(server, HordeUnit(server), sequence: 1), Is.EqualTo(550),
                "a pre-start map installed above tick 0 still grants the horde march");
        }

        [Test]
        public void SetPlayerFactions_AfterInitializeMatch_Throws()
        {
            var server = new MatchServer();
            var config = new MatchConfig(
                new CombatStats(100, 1, 0, 1),
                new[] { new UnitSpawnSpec(PlayerOne, new WorldPointMm(0, 0), 350, false) });
            server.InitializeMatch(config);

            Assert.Throws<InvalidOperationException>(
                () => server.SetPlayerFactions(new byte[] { FactionId.None, FactionId.China }),
                "the faction map is frozen once the roster is live");
            Assert.Throws<InvalidOperationException>(
                () => server.SetPlayerFactions(null),
                "clearing the map is also refused after the start");
        }

        [Test]
        public void SetPlayerFactions_ClonesCallerArray()
        {
            var server = CreateHordeServer();
            var table = new byte[] { FactionId.None, FactionId.China };
            server.SetPlayerFactions(table);

            // Mutating the caller's array must not touch the installed map.
            table[1] = FactionId.USA;
            Assert.That(
                MarchOneTick(server, HordeUnit(server), sequence: 1), Is.EqualTo(550),
                "the installed map is a defensive copy, not the caller's array");
        }

        // ------------------------------------------------------------------
        // Harness
        // ------------------------------------------------------------------

        /// <summary>A faction-less server with a passive opponent and five
        /// clustered PlayerOne infantry — the horde-bonus witness.</summary>
        private static MatchServer CreateHordeServer()
        {
            var server = new MatchServer();
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-150_000, 0), 500);
            for (var index = 0; index < 5; index++)
            {
                server.SpawnUnitWithEntity(
                    new EntityId(10 + (uint)index), PlayerOne,
                    new CombatStats(100, 20, 7000, 10),
                    new WorldPointMm(index * 1000, 0),
                    500, false, UnitKinds.Infantry);
            }

            return server;
        }

        private static EntityId HordeUnit(MatchServer server) => new EntityId(10);

        /// <summary>
        /// Boots an RTS-starting-base dedicated runner over the virtual pipe
        /// with the supplied <paramref name="playerFactions"/> lobby table
        /// (null exercises the factions-less RTS lobby). With
        /// <paramref name="lobbyDeparture"/> the first client retires before
        /// the start and two replacements fill the lobby ([2, 3]); otherwise
        /// the first two clients start the match directly ([1, 2]). The body
        /// receives the two LIVE clients in slot order.
        /// </summary>
        private static void RunRts1v1(
            bool lobbyDeparture,
            byte[] playerFactions,
            Action<DedicatedServerRunner, VirtualNetworkPipe, VirtualTransportClock, RemoteSliceSession[]> body)
        {
            var savedTargetFrameRate = Application.targetFrameRate;
            var pipe = new VirtualNetworkPipe(new ImpairmentProfile());
            var clock = new VirtualTransportClock();
            var serverAddress = pipe.CreateEndpoint();
            var serverCarrier = OwnDatagramCarrier.CreateServer(pipe, serverAddress, clock);
            var runnerObject = new GameObject("DedicatedServerRunner_FactionMap");
            DedicatedServerRunner runner = null;
            RemoteSliceSession first = null;
            RemoteSliceSession second = null;
            RemoteSliceSession third = null;

            try
            {
                runner = runnerObject.AddComponent<DedicatedServerRunner>();
                runner.RosterMode = MatchRosterMode.RtsStartingBase;
                runner.PlayerFactions = playerFactions;
                runner.Initialize(serverCarrier, clock);

                RemoteSliceSession usaClient;
                RemoteSliceSession chinaClient;
                if (lobbyDeparture)
                {
                    first = new RemoteSliceSession(
                        OwnDatagramCarrier.CreateClient(
                            pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);
                    first.Connect("virtual", 0);
                    PumpUntil(runner, pipe, clock, () => first.IsConnected,
                        "the first client must complete the handshake", first);
                    Assert.That(runner.JoinedPlayerCount, Is.EqualTo(1));

                    first.Endpoint.GracefulDisconnect();
                    PumpUntil(runner, pipe, clock, () => runner.JoinedPlayerCount == 0,
                        "a player who left before the start must leave the lobby", first);

                    second = new RemoteSliceSession(
                        OwnDatagramCarrier.CreateClient(
                            pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);
                    second.Connect("virtual", 0);
                    PumpUntil(runner, pipe, clock, () => second.IsConnected,
                        "the first replacement must be accepted", first, second);
                    Assert.That(second.Endpoint.Player, Is.EqualTo(PlayerTwo));

                    third = new RemoteSliceSession(
                        OwnDatagramCarrier.CreateClient(
                            pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);
                    third.Connect("virtual", 0);
                    PumpUntil(runner, pipe, clock,
                        () => third.IsConnected && runner.IsMatchActive,
                        "the second replacement must start the 1v1", first, second, third);

                    usaClient = second;
                    chinaClient = third;
                }
                else
                {
                    first = new RemoteSliceSession(
                        OwnDatagramCarrier.CreateClient(
                            pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);
                    second = new RemoteSliceSession(
                        OwnDatagramCarrier.CreateClient(
                            pipe, pipe.CreateEndpoint(), serverAddress, clock), clock);

                    first.Connect("virtual", 0);
                    PumpUntil(runner, pipe, clock, () => first.IsConnected,
                        "the first client must complete the handshake", first);
                    second.Connect("virtual", 0);
                    PumpUntil(runner, pipe, clock,
                        () => second.IsConnected && runner.IsMatchActive,
                        "the second handshake must start the 1v1", first, second);

                    usaClient = first;
                    chinaClient = second;
                }

                Assert.That(runner.Host.UnitCount, Is.EqualTo(4),
                    "the RTS roster provisions HQ + builder per player");
                body(runner, pipe, clock, new[] { usaClient, chinaClient });
            }
            finally
            {
                first?.Dispose();
                second?.Dispose();
                third?.Dispose();
                runner?.Shutdown();
                if (runnerObject != null)
                {
                    UnityEngine.Object.DestroyImmediate(runnerObject);
                }

                Application.targetFrameRate = savedTargetFrameRate;
            }
        }

        private static void PumpUntil(
            DedicatedServerRunner runner,
            VirtualNetworkPipe pipe,
            VirtualTransportClock clock,
            Func<bool> condition,
            string message,
            params RemoteSliceSession[] sessions)
        {
            for (var elapsed = 0; elapsed < 15_000 && !condition(); elapsed += 10)
            {
                pipe.Advance(10);
                clock.Advance(10);
                runner.Update();
                for (var index = 0; index < sessions.Length; index++)
                {
                    sessions[index].Pump(clock.NowMs);
                }
            }

            Assert.That(condition(), Is.True, message);
        }

        private static void AssertFactionBase(
            MatchServer server, PlayerId owner, ushort hqBlueprint, ushort builderBlueprint)
        {
            var hq = FindUnitByBlueprint(server, owner, hqBlueprint);
            Assert.That(hq.UnitKind, Is.EqualTo(UnitKinds.BaseStructure),
                $"player {owner.Value} must own the faction HQ ({hqBlueprint})");
            var builder = FindUnitByBlueprint(server, owner, builderBlueprint);
            Assert.That(builder.UnitKind, Is.EqualTo(UnitKinds.Tank),
                $"player {owner.Value} must own the faction Dozer ({builderBlueprint})");
        }

        private static ServerUnitSnapshot FindUnitByBlueprint(
            MatchServer server, PlayerId owner, ushort blueprintId)
        {
            var snapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
            var count = server.CopySnapshots(snapshots);
            for (var index = 0; index < count; index++)
            {
                if (snapshots[index].Owner == owner &&
                    snapshots[index].BlueprintId == blueprintId)
                {
                    return snapshots[index];
                }
            }

            Assert.Fail($"player {owner.Value} owns no unit of blueprint {blueprintId}");
            return default;
        }

        private static CommandHeader BuildHeader(PlayerId player, uint sequence, ulong tick) =>
            new CommandHeader(player, sequence, tick, GameCommandType.Build);

        private static MatchServer CreateFundedServer(byte[] factions)
        {
            var server = new MatchServer(null, null, factions);
            // A passive far-away opponent keeps the victory gate quiet.
            server.SpawnUnit(
                PlayerTwo, new CombatStats(100, 1, 0, 1),
                new WorldPointMm(-150_000, 0), 500);
            server.Economy.SetCredits(PlayerOne, 1_000_000);
            server.Economy.SetCredits(PlayerThree, 1_000_000);
            return server;
        }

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
        /// Marches one unit east for a single tick and returns the millimetres
        /// covered — the horde-bonus witness (500 base, 550 with the bonus).
        /// </summary>
        private static int MarchOneTick(MatchServer server, EntityId unit, uint sequence)
        {
            Assert.That(server.TryGetUnit(unit, out var before), Is.True);
            Assert.That(
                server.TryEnqueueMove(
                    new CommandHeader(PlayerOne, sequence, server.CurrentTick + 1, GameCommandType.Move),
                    new[] { unit },
                    new WorldPointMm(100_000, 0),
                    new FormationSpec(1, 2000, CardinalFacing.East)),
                Is.EqualTo(MatchCommandRejection.None));
            server.ExecuteTicks(1);
            Assert.That(server.TryGetUnit(unit, out var after), Is.True);
            return after.Position.X - before.Position.X;
        }
    }
}