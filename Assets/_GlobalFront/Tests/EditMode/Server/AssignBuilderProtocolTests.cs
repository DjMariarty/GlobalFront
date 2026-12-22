using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Server
{
    /// <summary>
    /// Audit finding 09 (P1), subpackage 2B-1 — protocol, HUD, local and network
    /// channel delivery for AssignBuilder: enum values 0..11 and the first
    /// rejected byte, golden old wire fixtures, round-trip through both decode
    /// overloads, zero/truncated/trailing rejection, receiver field isolation,
    /// HUD wording, real delivery through LocalCommandChannel and
    /// NetworkCommandChannel over VirtualNetworkPipe, the pause policy on both
    /// paths, sequence reuse after Resume, decoder failure not consuming a
    /// sequence, and one accepting ACK without a second ACK on late refusal.
    /// </summary>
    [TestFixture]
    public sealed class AssignBuilderProtocolTests
    {
        private static readonly PlayerId PlayerOne = new PlayerId(1);
        private static readonly PlayerId PlayerTwo = new PlayerId(2);

        private static CommandHeader Header(
            PlayerId player, uint sequence, ulong tick, GameCommandType type) =>
            new CommandHeader(player, sequence, tick, type);

        // ------------------------------------------------------------------
        // Enum and header bounds
        // ------------------------------------------------------------------

        [Test]
        public void Protocol_EnumValues0To10Unchanged_11AssignBuilder_12Rejected()
        {
            Assert.That((byte)GameCommandType.None, Is.EqualTo(0));
            Assert.That((byte)GameCommandType.Move, Is.EqualTo(1));
            Assert.That((byte)GameCommandType.Attack, Is.EqualTo(2));
            Assert.That((byte)GameCommandType.AttackMove, Is.EqualTo(3));
            Assert.That((byte)GameCommandType.Stop, Is.EqualTo(4));
            Assert.That((byte)GameCommandType.Guard, Is.EqualTo(5));
            Assert.That((byte)GameCommandType.Build, Is.EqualTo(6));
            Assert.That((byte)GameCommandType.Produce, Is.EqualTo(7));
            Assert.That((byte)GameCommandType.UseAbility, Is.EqualTo(8));
            Assert.That((byte)GameCommandType.SetRally, Is.EqualTo(9));
            Assert.That((byte)GameCommandType.Cancel, Is.EqualTo(10));
            Assert.That((byte)GameCommandType.AssignBuilder, Is.EqualTo(11));

            var assign = new CommandHeader(
                PlayerOne, 1, 100, GameCommandType.AssignBuilder);
            Assert.That(assign.Validate(100, 2, 5),
                Is.EqualTo(CommandValidationResult.Accepted));

            var beyond = new CommandHeader(
                PlayerOne, 1, 100, (GameCommandType)12);
            Assert.That(beyond.Validate(100, 2, 5),
                Is.EqualTo(CommandValidationResult.UnknownCommand),
                "the first byte past AssignBuilder stays unknown");

            Assert.That(
                new CommandHeader(PlayerOne, 1, 100, GameCommandType.None)
                    .Validate(100, 2, 5),
                Is.EqualTo(CommandValidationResult.UnknownCommand));

            // Unsupported-but-enumerated legacy commands keep the old header
            // answer (the header gate accepts, dispatch/codec refuse them).
            foreach (var legacy in new[]
                     {
                         GameCommandType.AttackMove,
                         GameCommandType.Guard,
                         GameCommandType.UseAbility,
                     })
            {
                Assert.That(
                    new CommandHeader(PlayerOne, 1, 100, legacy).Validate(100, 2, 5),
                    Is.EqualTo(CommandValidationResult.Accepted),
                    $"{legacy} keeps the pre-existing header behaviour");
                var buffer = new byte[64];
                buffer[0] = CommandWireCodec.Version;
                buffer[1] = (byte)legacy;
                buffer[2] = 1;
                Assert.That(
                    CommandWireCodec.TryDecode(
                        buffer, 0, CommandWireCodec.HeaderSizeBytes, out _, out var error),
                    Is.False, $"{legacy} remains unsupported on the wire");
                Assert.That(error, Is.EqualTo(CommandWireError.UnknownCommandType));
            }
        }

        // ------------------------------------------------------------------
        // Wire layout, old fixtures, round-trip
        // ------------------------------------------------------------------

        [Test]
        public void Wire_OldFixtures_Unchanged()
        {
            var cancelHeader = new CommandHeader(
                PlayerOne, 0x01020304, 0x0102030405060708, GameCommandType.Cancel);
            var cancelBuffer = new byte[64];
            var cancelLength = CommandWireCodec.EncodeCancel(
                cancelBuffer, cancelHeader, new EntityId(0x1122334455667788), -1);

            byte[] expectedCancel =
            {
                0x02, 0x0A, 0x01, 0x04, 0x03, 0x02, 0x01,
                0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
                0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
                0xFF, 0xFF, 0xFF, 0xFF,
            };
            Assert.That(cancelLength, Is.EqualTo(CommandWireCodec.GetCancelSize()));
            Assert.That(cancelBuffer[0..cancelLength], Is.EqualTo(expectedCancel),
                "Bind path: Cancel bytes are byte-for-byte the pre-2B-1 fixture");

            var buildHeader = new CommandHeader(
                PlayerOne, 0x01020304, 0x0102030405060708, GameCommandType.Build);
            var buildBuffer = new byte[64];
            var buildLength = CommandWireCodec.EncodeBuild(
                buildBuffer, buildHeader, new BlueprintId(113), 2, 3, new EntityId(0x0102030405060708));
            byte[] expectedBuild =
            {
                0x02, 0x06, 0x01, 0x04, 0x03, 0x02, 0x01,
                0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
                0x71, 0x00,
                0x02, 0x00, 0x00, 0x00,
                0x03, 0x00, 0x00, 0x00,
                0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
            };
            Assert.That(buildLength, Is.EqualTo(CommandWireCodec.GetBuildSize()));
            Assert.That(buildBuffer[0..buildLength], Is.EqualTo(expectedBuild),
                "Build bytes are byte-for-byte the pre-2B-1 fixture");

            var stopHeader = new CommandHeader(
                PlayerOne, 0x01020304, 0x0102030405060708, GameCommandType.Stop);
            var stopBuffer = new byte[64];
            var stopLength = CommandWireCodec.EncodeStop(
                stopBuffer, stopHeader, new[] { new EntityId(0x1122334455667788) });
            byte[] expectedStop =
            {
                0x02, 0x04, 0x01, 0x04, 0x03, 0x02, 0x01,
                0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01,
                0x01,
                0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11,
            };
            Assert.That(stopLength, Is.EqualTo(CommandWireCodec.GetStopSize(1)));
            Assert.That(stopBuffer[0..stopLength], Is.EqualTo(expectedStop));
        }

        [Test]
        public void Wire_AssignBuilder_Layout31Bytes_RoundTrip_Distinct64BitIds()
        {
            Assert.That(CommandWireCodec.GetAssignBuilderSize(), Is.EqualTo(31));

            var header = new CommandHeader(
                PlayerTwo, 0xA1B2C3D4, 0x1122334455667788, GameCommandType.AssignBuilder);
            var pairs = new[]
            {
                (EntityId: new EntityId(ulong.MaxValue), Site: new EntityId(1UL)),
                (EntityId: new EntityId(0x0123456789ABCDEFUL), Site: new EntityId(0xFEDCBA9876543210UL)),
                (EntityId: new EntityId(900UL), Site: new EntityId(800UL)),
            };

            var buffer = new byte[64];
            foreach (var pair in pairs)
            {
                var length = CommandWireCodec.EncodeAssignBuilder(
                    buffer, header, pair.EntityId, pair.Site);
                Assert.That(length, Is.EqualTo(31));

                // Header: version 2, type 11, player 2, sequence LE, tick LE,
                // then builder then site, both little-endian.
                Assert.That(buffer[0], Is.EqualTo(CommandWireCodec.Version));
                Assert.That(buffer[1], Is.EqualTo((byte)GameCommandType.AssignBuilder));
                Assert.That(buffer[2], Is.EqualTo((byte)PlayerTwo.Value));
                Assert.That(buffer[3..7], Is.EqualTo(new[]
                {
                    (byte)0xD4, (byte)0xC3, (byte)0xB2, (byte)0xA1,
                }));
                Assert.That(buffer[15..23], Is.EqualTo(
                    System.BitConverter.GetBytes(pair.EntityId.Value)),
                    "builder rides SubjectEntity first, little-endian");
                Assert.That(buffer[23..31], Is.EqualTo(
                    System.BitConverter.GetBytes(pair.Site.Value)),
                    "site rides Target second, little-endian");

                // Legacy public API round-trip.
                Assert.That(
                    CommandWireCodec.TryDecode(buffer, 0, length, out var wire, out var error),
                    Is.True, $"legacy decode failed: {error}");
                Assert.That(error, Is.EqualTo(CommandWireError.None));
                Assert.That(wire.Header.Type, Is.EqualTo(GameCommandType.AssignBuilder));
                Assert.That(wire.Header.Player, Is.EqualTo(PlayerTwo));
                Assert.That(wire.Header.Sequence, Is.EqualTo(0xA1B2C3D4));
                Assert.That(wire.Header.RequestedTick, Is.EqualTo(0x1122334455667788));
                Assert.That(wire.SubjectEntity, Is.EqualTo(pair.EntityId));
                Assert.That(wire.Target, Is.EqualTo(pair.Site));

                // Receiver overload round-trip.
                var receiver = new WireCommand();
                Assert.That(
                    CommandWireCodec.TryDecode(buffer, 0, length, receiver, out error),
                    Is.True, $"receiver decode failed: {error}");
                Assert.That(receiver.Header.Type, Is.EqualTo(GameCommandType.AssignBuilder));
                Assert.That(receiver.Header.Player, Is.EqualTo(PlayerTwo));
                Assert.That(receiver.Header.Sequence, Is.EqualTo(0xA1B2C3D4));
                Assert.That(receiver.Header.RequestedTick, Is.EqualTo(0x1122334455667788));
                Assert.That(receiver.SubjectEntity, Is.EqualTo(pair.EntityId));
                Assert.That(receiver.Target, Is.EqualTo(pair.Site));
                Assert.That(receiver.Entities, Is.Null);
                Assert.That(receiver.SlotIndex, Is.EqualTo(0));
                Assert.That(receiver.Blueprint, Is.EqualTo(BlueprintId.None));
            }
        }

        [Test]
        public void Wire_AssignBuilder_RejectsZeroIds_Truncated_Trailing_BadVersion()
        {
            var header = Header(PlayerOne, 7, 42, GameCommandType.AssignBuilder);
            var buffer = new byte[64];

            // Zero builder / zero site.
            CommandWireCodec.EncodeAssignBuilder(buffer, header, default, new EntityId(2));
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, 31, out _, out var error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.InvalidEntity));

            CommandWireCodec.EncodeAssignBuilder(buffer, header, new EntityId(1), default);
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, 31, out _, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.InvalidEntity));

            var receiver = new WireCommand();
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, 31, receiver, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.InvalidEntity));

            CommandWireCodec.EncodeAssignBuilder(buffer, header, new EntityId(1), new EntityId(2));

            // Truncated payload.
            foreach (var length in new[] { 15, 16, 22, 30 })
            {
                Assert.That(
                    CommandWireCodec.TryDecode(buffer, 0, length, out _, out error), Is.False);
                Assert.That(error, Is.EqualTo(CommandWireError.TruncatedPayload),
                    $"length {length} is a truncated AssignBuilder payload");
                Assert.That(
                    CommandWireCodec.TryDecode(buffer, 0, length, receiver, out error), Is.False);
                Assert.That(error, Is.EqualTo(CommandWireError.TruncatedPayload));
            }

            // Too short for a header.
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, 14, out _, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.TooShort));
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, 14, receiver, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.TooShort));

            // Trailing byte.
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, 32, out _, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.TrailingBytes));
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, 32, receiver, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.TrailingBytes));

            // Bad version.
            var badVersion = (byte[])buffer.Clone();
            badVersion[0] = 1;
            Assert.That(
                CommandWireCodec.TryDecode(badVersion, 0, 31, out _, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.BadVersion));
            Assert.That(
                CommandWireCodec.TryDecode(badVersion, 0, 31, receiver, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.BadVersion));

            // Invalid player.
            var badPlayer = (byte[])buffer.Clone();
            badPlayer[2] = 0;
            Assert.That(
                CommandWireCodec.TryDecode(badPlayer, 0, 31, out _, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.InvalidPlayer));
            Assert.That(
                CommandWireCodec.TryDecode(badPlayer, 0, 31, receiver, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.InvalidPlayer));

            // Unknown type 12.
            var badType = (byte[])buffer.Clone();
            badType[1] = 12;
            Assert.That(
                CommandWireCodec.TryDecode(badType, 0, 31, out _, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.UnknownCommandType));
            Assert.That(
                CommandWireCodec.TryDecode(badType, 0, 31, receiver, out error), Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.UnknownCommandType));
        }

        [Test]
        public void Wire_ReceiverOverload_ClearsFieldsBetweenPackets()
        {
            var receiver = new WireCommand();
            var buffer = new byte[256];

            // 1) Decode an old multi-field command into the receiver.
            var cancelHeader = Header(PlayerOne, 1, 10, GameCommandType.Cancel);
            var cancelLength = CommandWireCodec.EncodeCancel(
                buffer, cancelHeader, new EntityId(555), -1);
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, cancelLength, receiver, out _), Is.True);
            Assert.That(receiver.SubjectEntity, Is.EqualTo(new EntityId(555)));
            Assert.That(receiver.SlotIndex, Is.EqualTo(-1));

            // 2) The next packet is AssignBuilder: every legacy field is cleared.
            var assignHeader = Header(PlayerOne, 2, 11, GameCommandType.AssignBuilder);
            var assignLength = CommandWireCodec.EncodeAssignBuilder(
                buffer, assignHeader, new EntityId(900), new EntityId(800));
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, assignLength, receiver, out _), Is.True);
            Assert.That(receiver.SubjectEntity, Is.EqualTo(new EntityId(900)));
            Assert.That(receiver.Target, Is.EqualTo(new EntityId(800)));
            Assert.That(receiver.SlotIndex, Is.EqualTo(0), "Cancel's slot must not leak");
            Assert.That(receiver.Entities, Is.Null);
            Assert.That(receiver.Blueprint, Is.EqualTo(BlueprintId.None));
            Assert.That(receiver.Destination, Is.EqualTo(default(WorldPointMm)));

            // 3) Decode Move into the receiver, then AssignBuilder: Move fields
            //    must not leak into the AssignBuilder command.
            var moveHeader = Header(PlayerOne, 3, 12, GameCommandType.Move);
            var moveLength = CommandWireCodec.EncodeMove(
                buffer, moveHeader, new[] { new EntityId(1), new EntityId(2) },
                new WorldPointMm(1234, 5678), new FormationSpec(1, 2000, CardinalFacing.North));
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, moveLength, receiver, out _), Is.True);
            Assert.That(receiver.Entities, Is.Not.Null);
            Assert.That(receiver.Destination.X, Is.EqualTo(1234));

            // Re-encode AssignBuilder because the buffer was overwritten by Move.
            assignLength = CommandWireCodec.EncodeAssignBuilder(
                buffer, assignHeader, new EntityId(901), new EntityId(801));
            Assert.That(
                CommandWireCodec.TryDecode(buffer, 0, assignLength, receiver, out _), Is.True);
            Assert.That(receiver.Entities, Is.Null, "Move entity array must not leak");
            Assert.That(receiver.Destination, Is.EqualTo(default(WorldPointMm)));
            Assert.That(receiver.Formation, Is.EqualTo(default(FormationSpec)));
            Assert.That(receiver.SubjectEntity, Is.EqualTo(new EntityId(901)));
            Assert.That(receiver.Target, Is.EqualTo(new EntityId(801)));

            // 4) A failed decode clears the receiver instead of leaving the
            //    previous packet's values in place.
            var zeroSite = (byte[])buffer[0..assignLength];
            zeroSite[23] = 0;
            zeroSite[24] = 0;
            zeroSite[25] = 0;
            zeroSite[26] = 0;
            zeroSite[27] = 0;
            zeroSite[28] = 0;
            zeroSite[29] = 0;
            zeroSite[30] = 0;
            Assert.That(
                CommandWireCodec.TryDecode(zeroSite, 0, zeroSite.Length, receiver, out var error),
                Is.False);
            Assert.That(error, Is.EqualTo(CommandWireError.InvalidEntity));
            Assert.That(receiver.Header, Is.EqualTo(default(CommandHeader)));
            Assert.That(receiver.SubjectEntity, Is.EqualTo(default(EntityId)));
            Assert.That(receiver.Target, Is.EqualTo(default(EntityId)));
        }

        // ------------------------------------------------------------------
        // HUD wording
        // ------------------------------------------------------------------

        [Test]
        public void Hud_CommandNames_AssignBuilderAt11_ExistingNamesUnchanged()
        {
            Assert.That(TacticalHudText.ForCommand(GameCommandType.None), Is.EqualTo("--"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.Move), Is.EqualTo("Move"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.Attack), Is.EqualTo("Attack"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.AttackMove), Is.EqualTo("Attack move"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.Stop), Is.EqualTo("Stop"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.Guard), Is.EqualTo("Guard"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.Build), Is.EqualTo("Build"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.Produce), Is.EqualTo("Produce"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.UseAbility), Is.EqualTo("Ability"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.SetRally), Is.EqualTo("Set rally"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.Cancel), Is.EqualTo("Cancel"));
            Assert.That(TacticalHudText.ForCommand(GameCommandType.AssignBuilder),
                Is.EqualTo("Assign builder"));
            Assert.That(TacticalHudText.ForCommand((GameCommandType)12),
                Is.EqualTo("Unrecognised"));
        }

        // ------------------------------------------------------------------
        // Local channel delivery and pause policy
        // ------------------------------------------------------------------

        private sealed class LocalFixture
        {
            public MatchServer Server;
            public LocalMatchHost Host;
            public SessionId Session;
            public LocalCommandChannel Channel;
            public EntityId Builder;
            public EntityId Frame;
            public PlayerId Player;
        }

        private static LocalFixture CreateLocalFixture(bool withFrameAndStoppedBuilder = true)
        {
            var server = new MatchServer();
            var host = new LocalMatchHost(server);
            var match = host.CreateSessionMatch(2);
            var s1 = host.CreateSession(host.CreateConnectionHandle());
            var s2 = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(s1, match, out var p1), Is.EqualTo(JoinResult.Assigned));
            Assert.That(host.TryJoinMatch(s2, match, out var p2), Is.EqualTo(JoinResult.Assigned));
            var specs = new[]
            {
                new UnitSpawnSpec(p1, new WorldPointMm(0, -10_000), 500, false, UnitKinds.Tank, 174),
                new UnitSpawnSpec(p2, new WorldPointMm(-150_000, 0), 500, false, UnitKinds.Tank),
            };
            Assert.That(
                host.TryStartSessionMatch(match, new MatchConfig(new CombatStats(100, 1, 0, 1), specs), out var entities),
                Is.True);
            server.Economy.SetCredits(p1, 1_000_000);
            var fixture = new LocalFixture
            {
                Server = server,
                Host = host,
                Session = s1,
                Channel = new LocalCommandChannel(host, s1),
                Builder = entities[0],
                Player = p1,
            };

            if (withFrameAndStoppedBuilder)
            {
                Assert.That(
                    fixture.Channel.TrySubmitBuild(
                        Header(p1, 1, host.CurrentTick + 1, GameCommandType.Build),
                        fixture.Builder, new BlueprintId(113), 0, 0),
                    Is.EqualTo(MatchCommandRejection.None));
                Assert.That(host.TickOnce(), Is.True);
                Assert.That(server.Construction.Count, Is.EqualTo(1));
                fixture.Frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);
                Assert.That(
                    fixture.Channel.TrySubmitStop(
                        Header(p1, 2, host.CurrentTick + 1, GameCommandType.Stop),
                        new[] { fixture.Builder }),
                    Is.EqualTo(MatchCommandRejection.None));
                Assert.That(host.TickOnce(), Is.True);
                Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False);
            }

            return fixture;
        }

        [Test]
        public void LocalChannel_AssignBuilder_DeliversAtExecutionTick()
        {
            var fixture = CreateLocalFixture();
            var host = fixture.Host;
            var server = fixture.Server;
            var header = Header(
                fixture.Player, 3, host.CurrentTick + 2, GameCommandType.AssignBuilder);

            var creditsBefore = server.Economy.GetCredits(fixture.Player);
            var progressBefore = server.Construction.GetAt(0).BuildProgressMilli;

            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(header, fixture.Builder, fixture.Frame),
                Is.EqualTo(MatchCommandRejection.None),
                "the local channel accepts the session-valid assignment");

            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False,
                "receipt does not bind the builder");
            Assert.That(server.Construction.GetAt(0).BuildProgressMilli, Is.EqualTo(progressBefore));
            Assert.That(server.Economy.GetCredits(fixture.Player), Is.EqualTo(creditsBefore));

            // Tick before the execute tick: still unchanged.
            Assert.That(host.TickOnce(), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False,
                "no binding one tick before the requested tick");
            Assert.That(server.Construction.GetAt(0).BuildProgressMilli, Is.EqualTo(progressBefore));

            // Execution tick: bound and driving; no credits spent by the command.
            Assert.That(host.TickOnce(), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.True,
                "the builder is bound on the requested tick");
            Assert.That(server.Economy.GetCredits(fixture.Player), Is.EqualTo(creditsBefore));
            Assert.That(server.Construction.Count, Is.EqualTo(1));
        }

        [Test]
        public void LocalChannel_PauseRejects_ThenSameSequenceAcceptedAfterResume()
        {
            var fixture = CreateLocalFixture();
            var host = fixture.Host;
            var server = fixture.Server;
            host.Pause();
            Assert.That(host.IsPaused, Is.True);

            var header = Header(
                fixture.Player, 3, host.CurrentTick + 1, GameCommandType.AssignBuilder);
            var direct = host.TrySessionAssignBuilder(
                fixture.Session, header, fixture.Builder, fixture.Frame);
            Assert.That(direct.Session, Is.EqualTo(SessionRejection.MatchNotRunning));
            Assert.That(direct.IsAccepted, Is.False);

            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(header, fixture.Builder, fixture.Frame),
                Is.EqualTo(MatchCommandRejection.SessionRejected));

            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False);
            Assert.That(
                server.TryGetLastAcceptedSequence(fixture.Player, out var last) && last == 2,
                Is.True, "the paused request did not consume the sequence watermark");

            host.Resume();
            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(header, fixture.Builder, fixture.Frame),
                Is.EqualTo(MatchCommandRejection.None),
                "the same number is reusable after Resume");
            Assert.That(host.TickOnce(), Is.True);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.True);
        }

        [Test]
        public void LocalChannel_ForeignSessionRejectedBeforePause_KeepsPriority()
        {
            var fixture = CreateLocalFixture();
            var host = fixture.Host;
            var other = host.CreateSession(host.CreateConnectionHandle());
            host.Pause();
            var result = host.TrySessionAssignBuilder(
                other,
                Header(fixture.Player, 99, host.CurrentTick + 1, GameCommandType.AssignBuilder),
                fixture.Builder,
                fixture.Frame);
            Assert.That(result.Session, Is.Not.EqualTo(SessionRejection.MatchNotRunning),
                "the session gate runs before the pause gate");
            Assert.That(result.IsAccepted, Is.False);
        }

        // ------------------------------------------------------------------
        // Network channel delivery, pause, late refusal, decoder rejection
        // ------------------------------------------------------------------

        private sealed class NetworkFixture
        {
            public TransportTestSupport.Rig Rig;
            public ClientTransportEndpoint ClientA;
            public ClientTransportEndpoint ClientB;
            public NetworkCommandChannel Channel;
            public MatchServer Server;
            public EntityId Builder;
            public EntityId Frame;
        }

        private static NetworkFixture CreateNetworkFixture(bool createFrame = true)
        {
            var rig = TransportTestSupport.CreateRig(new ImpairmentProfile());
            var clientA = TransportTestSupport.CreateClient(rig);
            var clientB = TransportTestSupport.CreateClient(rig);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientA), Is.True);
            Assert.That(TransportTestSupport.PumpUntilEstablished(rig, clientB), Is.True);

            var specs = new[]
            {
                new UnitSpawnSpec(PlayerOne, new WorldPointMm(0, -10_000), 500, false, UnitKinds.Tank, 174),
                new UnitSpawnSpec(PlayerTwo, new WorldPointMm(-150_000, 0), 500, false, UnitKinds.Tank),
            };
            Assert.That(
                rig.Host.TryStartSessionMatch(
                    rig.Match, new MatchConfig(new CombatStats(100, 1, 0, 1), specs), out var entities),
                Is.True);
            var server = rig.Host.Server;
            server.Economy.SetCredits(PlayerOne, 1_000_000);

            var fixture = new NetworkFixture
            {
                Rig = rig,
                ClientA = clientA,
                ClientB = clientB,
                Channel = new NetworkCommandChannel(clientA),
                Server = server,
                Builder = entities[0],
            };

            if (createFrame)
            {
                var acks = new List<CommandAckPayload>();
                fixture.Channel.CommandResultReceived += acks.Add;
                Assert.That(
                    fixture.Channel.TrySubmitBuild(
                        Header(PlayerOne, 1, server.CurrentTick + 1, GameCommandType.Build),
                        fixture.Builder, new BlueprintId(113), 0, 0),
                    Is.EqualTo(MatchCommandRejection.None));
                PumpUntilAcks(rig, fixture, clientA, clientB, acks, 1);
                Assert.That(acks[0].IsAccepted, Is.True);
                server.ExecuteTicks(1);
                fixture.Frame = new EntityId(server.Construction.GetAt(0).BuildingEntityId);

                acks.Clear();
                Assert.That(
                    fixture.Channel.TrySubmitStop(
                        Header(PlayerOne, 2, server.CurrentTick + 1, GameCommandType.Stop),
                        new[] { fixture.Builder }),
                    Is.EqualTo(MatchCommandRejection.None));
                PumpUntilAcks(rig, fixture, clientA, clientB, acks, 1);
                Assert.That(acks[0].IsAccepted, Is.True);
                server.ExecuteTicks(1);
                Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False);
                fixture.Channel.CommandResultReceived -= acks.Add;
            }

            return fixture;
        }

        private static void PumpUntilAcks(
            TransportTestSupport.Rig rig,
            NetworkFixture fixture,
            ClientTransportEndpoint clientA,
            ClientTransportEndpoint clientB,
            List<CommandAckPayload> acks,
            int count)
        {
            var elapsed = 0;
            while (acks.Count < count && elapsed < 5000)
            {
                rig.Pump(5);
                clientA.Pump(rig.Clock.NowMs);
                clientB.Pump(rig.Clock.NowMs);
                elapsed += 5;
            }
        }

        [Test]
        public void NetworkChannel_AssignBuilder_DeliversViaPipe_AtExecutionTick_OneAck()
        {
            var fixture = CreateNetworkFixture();
            var rig = fixture.Rig;
            var server = fixture.Server;
            var acks = new List<CommandAckPayload>();
            fixture.Channel.CommandResultReceived += acks.Add;

            var executeTick = server.CurrentTick + 3;
            var header = Header(PlayerOne, 3, executeTick, GameCommandType.AssignBuilder);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            var progressBefore = server.Construction.GetAt(0).BuildProgressMilli;

            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(header, fixture.Builder, fixture.Frame),
                Is.EqualTo(MatchCommandRejection.None));
            PumpUntilAcks(rig, fixture, fixture.ClientA, fixture.ClientB, acks, 1);

            Assert.That(acks.Count, Is.EqualTo(1));
            Assert.That(acks[0].Player, Is.EqualTo(PlayerOne));
            Assert.That(acks[0].CommandSequence, Is.EqualTo(3));
            Assert.That(acks[0].Session, Is.EqualTo(SessionRejection.None));
            Assert.That(acks[0].Command, Is.EqualTo(MatchCommandRejection.None));
            Assert.That(acks[0].IsAccepted, Is.True);

            // World unchanged before the execution tick.
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False);
            Assert.That(server.Construction.GetAt(0).BuildProgressMilli, Is.EqualTo(progressBefore));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));

            server.ExecuteTicks((int)(executeTick - server.CurrentTick) - 1);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False,
                "no binding before the requested tick");
            server.TickOnce();
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.True);
            Assert.That(server.Construction.Count, Is.EqualTo(1));
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));

            // No second ACK after execution.
            for (var i = 0; i < 20; i++)
            {
                rig.Pump(5);
                fixture.ClientA.Pump(rig.Clock.NowMs);
                fixture.ClientB.Pump(rig.Clock.NowMs);
            }

            Assert.That(acks.Count, Is.EqualTo(1), "execution never emits a second ACK");
        }

        [Test]
        public void NetworkChannel_PauseRejects_ThenResumeReusesSameSequence()
        {
            var fixture = CreateNetworkFixture();
            var rig = fixture.Rig;
            var server = fixture.Server;
            rig.Host.Pause();
            Assert.That(rig.Host.IsPaused, Is.True);

            var acks = new List<CommandAckPayload>();
            fixture.Channel.CommandResultReceived += acks.Add;
            var header = Header(
                PlayerOne, 3, server.CurrentTick + 1, GameCommandType.AssignBuilder);

            // Network pre-flight queues; the pause is decided on the authoritative side.
            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(header, fixture.Builder, fixture.Frame),
                Is.EqualTo(MatchCommandRejection.None));
            PumpUntilAcks(rig, fixture, fixture.ClientA, fixture.ClientB, acks, 1);
            Assert.That(acks.Count, Is.EqualTo(1));
            Assert.That(acks[0].Session, Is.EqualTo(SessionRejection.MatchNotRunning));
            Assert.That(acks[0].Command, Is.EqualTo(MatchCommandRejection.SessionRejected));
            Assert.That(acks[0].IsAccepted, Is.False);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False);
            Assert.That(
                server.TryGetLastAcceptedSequence(PlayerOne, out var last) && last == 2,
                Is.True, "paused wire command did not consume the sequence");

            rig.Host.Resume();
            acks.Clear();
            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(header, fixture.Builder, fixture.Frame),
                Is.EqualTo(MatchCommandRejection.None));
            PumpUntilAcks(rig, fixture, fixture.ClientA, fixture.ClientB, acks, 1);
            Assert.That(acks[0].IsAccepted, Is.True,
                "the paused-refused sequence is accepted after Resume");
            server.ExecuteTicks(1);
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.True);
        }

        [Test]
        public void NetworkChannel_DecoderRejectedPacket_DoesNotConsumeSequence()
        {
            var fixture = CreateNetworkFixture();
            var rig = fixture.Rig;
            var server = fixture.Server;
            var buffer = new byte[64];

            // A malformed AssignBuilder (zero site) with sequence 3: the decoder
            // drops it before the session/header gates.
            var malformedLength = CommandWireCodec.EncodeAssignBuilder(
                buffer,
                Header(PlayerOne, 3, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                fixture.Builder,
                default);
            Assert.That(fixture.ClientA.TrySendCommand(buffer, malformedLength), Is.True);
            for (var i = 0; i < 20; i++)
            {
                rig.Pump(5);
                fixture.ClientA.Pump(rig.Clock.NowMs);
                fixture.ClientB.Pump(rig.Clock.NowMs);
            }

            Assert.That(server.TryGetLastAcceptedSequence(PlayerOne, out var last) && last == 2,
                Is.True, "the decoder-rejected packet consumed no sequence");

            var acks = new List<CommandAckPayload>();
            fixture.Channel.CommandResultReceived += acks.Add;
            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(
                    Header(PlayerOne, 3, server.CurrentTick + 1, GameCommandType.AssignBuilder),
                    fixture.Builder,
                    fixture.Frame),
                Is.EqualTo(MatchCommandRejection.None));
            PumpUntilAcks(rig, fixture, fixture.ClientA, fixture.ClientB, acks, 1);
            Assert.That(acks[0].IsAccepted, Is.True, "sequence 3 succeeds after the malformed packet");
        }

        [Test]
        public void NetworkChannel_LateRefusal_OneObserverResult_NoSecondAck_NoMutation()
        {
            var fixture = CreateNetworkFixture();
            var rig = fixture.Rig;
            var server = fixture.Server;
            var acks = new List<CommandAckPayload>();
            fixture.Channel.CommandResultReceived += acks.Add;
            var observer = new RecordingExecutionObserver();
            server.SetExecutionObserver(observer);

            var executeTick = server.CurrentTick + 3;
            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(
                    Header(PlayerOne, 3, executeTick, GameCommandType.AssignBuilder),
                    fixture.Builder, fixture.Frame),
                Is.EqualTo(MatchCommandRejection.None));
            PumpUntilAcks(rig, fixture, fixture.ClientA, fixture.ClientB, acks, 1);
            Assert.That(acks.Count, Is.EqualTo(1));
            Assert.That(acks[0].IsAccepted, Is.True, "receipt accepts the schedule");

            // Invalidate the frame before execution: the ACK already said accepted.
            Assert.That(server.TryCancelBuilding(PlayerOne, fixture.Frame.Value, out _), Is.True);
            var creditsBefore = server.Economy.GetCredits(PlayerOne);
            server.ExecuteTicks((int)(executeTick - server.CurrentTick));

            Assert.That(observer.TryFind(3, out var result), Is.True, "one observer result for the executed command");
            Assert.That(observer.Count, Is.EqualTo(1));
            Assert.That(result.Rejection, Is.EqualTo(MatchCommandRejection.EntityNotAlive),
                "the late refusal reports the exact reason");
            Assert.That(result.Type, Is.EqualTo(GameCommandType.AssignBuilder));
            Assert.That(server.Construction.TryGetBuilderActivity(fixture.Builder.Value, out _), Is.False,
                "the refusal mutated nothing");
            Assert.That(server.TryGetUnit(fixture.Builder, out var builder) && !builder.HasMoveTarget, Is.True);
            Assert.That(server.Economy.GetCredits(PlayerOne), Is.EqualTo(creditsBefore));

            for (var i = 0; i < 20; i++)
            {
                rig.Pump(5);
                fixture.ClientA.Pump(rig.Clock.NowMs);
                fixture.ClientB.Pump(rig.Clock.NowMs);
            }

            Assert.That(acks.Count, Is.EqualTo(1), "there is no second ACK for the late refusal");
            server.SetExecutionObserver(null);
        }

        [Test]
        public void NetworkChannel_Preflight_RejectsInvalidIds_AndUnestablished()
        {
            var fixture = CreateNetworkFixture(createFrame: false);
            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(
                    Header(PlayerOne, 1, 1, GameCommandType.AssignBuilder),
                    default,
                    new EntityId(2)),
                Is.EqualTo(MatchCommandRejection.InvalidPayload));
            Assert.That(
                fixture.Channel.TrySubmitAssignBuilder(
                    Header(PlayerOne, 1, 1, GameCommandType.AssignBuilder),
                    new EntityId(1),
                    default),
                Is.EqualTo(MatchCommandRejection.InvalidPayload));

            var disconnectedRig = TransportTestSupport.CreateRig(new ImpairmentProfile());
            var client = TransportTestSupport.CreateClient(disconnectedRig);
            var channel = new NetworkCommandChannel(client);
            Assert.That(
                channel.TrySubmitAssignBuilder(
                    Header(PlayerOne, 1, 1, GameCommandType.AssignBuilder),
                    new EntityId(1),
                    new EntityId(2)),
                Is.EqualTo(MatchCommandRejection.SessionRejected),
                "an unestablished endpoint refuses locally before encoding");
        }
    }
}
