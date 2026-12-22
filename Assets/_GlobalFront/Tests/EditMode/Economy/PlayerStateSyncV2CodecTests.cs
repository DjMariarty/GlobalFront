using System;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Server.Transport;
using NUnit.Framework;
using UnityEngine.TestTools.Constraints;
using Is = NUnit.Framework.Is;

namespace GlobalFront.Tests.EditMode.Economy
{
    /// <summary>
    /// Audit subpackage 3A (item 20): v2 private player-state wire contract.
    /// Covers both sections at their simultaneous maximum (128 queue digest
    /// entries + 128 construction records = 3229 bytes, requiring reliable
    /// fragmentation), explicit refusal of v1/unknown versions, structural
    /// validation and zero-GC encode/decode.
    /// </summary>
    [TestFixture]
    public sealed class PlayerStateSyncV2CodecTests
    {
        private static readonly PlayerId Player = new PlayerId(2);

        private static PlayerStateSyncPayload Payload(ulong tick, int credits = 4321)
        {
            return new PlayerStateSyncPayload(
                PlayerStateSyncCodec.Version, tick, Player, credits, 900, 120, 40, false);
        }

        private static PlayerQueueDigestEntry QueueEntry(ulong id, byte queueCount = 0)
        {
            return queueCount == 0
                ? new PlayerQueueDigestEntry(id, 0, 0, 0)
                : new PlayerQueueDigestEntry(id, queueCount, 211, 17);
        }

        private static PlayerConstructionDigestEntry SiteEntry(ulong id, ushort progress = 250)
        {
            return new PlayerConstructionDigestEntry(
                id,
                progress,
                1,
                PlayerConstructionDigestEntry.FlagPowered |
                PlayerConstructionDigestEntry.FlagModular);
        }

        [Test]
        public void MaximumBothSections_RoundTripsExactly_At3229Bytes()
        {
            var digest = new PlayerQueueDigestEntry[PlayerStateSyncCodec.MaxQueueDigestEntries];
            var sites = new PlayerConstructionDigestEntry[PlayerStateSyncCodec.MaxConstructionEntries];
            for (var index = 0; index < digest.Length; index++)
            {
                digest[index] = new PlayerQueueDigestEntry(
                    (ulong)(9000 + index), (byte)(index % 3), index % 3 == 0 ? (ushort)0 : (ushort)211,
                    index % 3 == 0 ? (ushort)0 : (ushort)(index + 1));
            }

            for (var index = 0; index < sites.Length; index++)
            {
                var modular = (index & 1) == 0;
                var powered = modular ? (index % 4 != 0) : true;
                var present = (byte)(index % 4);
                var frozen = modular ? !powered : present == 0;
                var flags = (byte)0;
                if (powered)
                {
                    flags |= PlayerConstructionDigestEntry.FlagPowered;
                }

                if (modular)
                {
                    flags |= PlayerConstructionDigestEntry.FlagModular;
                }

                if (frozen)
                {
                    flags |= PlayerConstructionDigestEntry.FlagFrozen;
                }

                sites[index] = new PlayerConstructionDigestEntry(
                    (ulong)(50_000 + index),
                    (ushort)(index * 7 % 1000),
                    present,
                    flags);
            }

            var expectedSize = PlayerStateSyncCodec.GetEncodedSize(128, 128);
            Assert.That(expectedSize, Is.EqualTo(3229));
            var buffer = new byte[expectedSize];
            var written = PlayerStateSyncCodec.Encode(buffer, Payload(123456), digest, sites);
            Assert.That(written, Is.EqualTo(expectedSize));

            var decodedDigest = new PlayerQueueDigestEntry[128];
            var decodedSites = new PlayerConstructionDigestEntry[128];
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer, decodedDigest, decodedSites,
                    out var digestCount, out var constructionCount,
                    out var payload, out var error),
                Is.True);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.None));
            Assert.That(digestCount, Is.EqualTo(128));
            Assert.That(constructionCount, Is.EqualTo(128));
            Assert.That(payload.Version, Is.EqualTo(2));
            Assert.That(payload.Tick, Is.EqualTo(123456UL));
            Assert.That(payload.Credits, Is.EqualTo(4321));
            for (var index = 0; index < 128; index++)
            {
                Assert.That(decodedDigest[index].BuildingEntityId, Is.EqualTo(digest[index].BuildingEntityId));
                Assert.That(decodedDigest[index].QueueCount, Is.EqualTo(digest[index].QueueCount));
                Assert.That(decodedDigest[index].HeadBlueprintId, Is.EqualTo(digest[index].HeadBlueprintId));
                Assert.That(decodedDigest[index].HeadRemainingTicks, Is.EqualTo(digest[index].HeadRemainingTicks));

                Assert.That(decodedSites[index].BuildingEntityId, Is.EqualTo(sites[index].BuildingEntityId));
                Assert.That(decodedSites[index].ProgressMilli, Is.EqualTo(sites[index].ProgressMilli));
                Assert.That(decodedSites[index].PresentBuilders, Is.EqualTo(sites[index].PresentBuilders));
                Assert.That(decodedSites[index].Flags, Is.EqualTo(sites[index].Flags));
            }
        }

        [Test]
        public void AcceptanceLayout_EightyQueuesAnd128Sites_Is2618Bytes()
        {
            var digest = new PlayerQueueDigestEntry[80];
            var sites = new PlayerConstructionDigestEntry[128];
            for (var index = 0; index < digest.Length; index++)
            {
                digest[index] = QueueEntry((ulong)(index + 1));
            }

            for (var index = 0; index < sites.Length; index++)
            {
                sites[index] = SiteEntry((ulong)(1000 + index));
            }

            var size = PlayerStateSyncCodec.GetEncodedSize(80, 128);
            Assert.That(size, Is.EqualTo(28 + 80 * 13 + 1 + 128 * 12));
            var framedSize = size + MessageCodec.GetHeaderSize(TransportMessageType.PlayerStateSync);
            Assert.That(size, Is.EqualTo(2605));
            Assert.That(framedSize, Is.EqualTo(2618));
            var buffer = new byte[size];
            Assert.That(PlayerStateSyncCodec.Encode(buffer, Payload(7), digest, sites), Is.EqualTo(2605));

            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer, new PlayerQueueDigestEntry[80],
                    new PlayerConstructionDigestEntry[128],
                    out var queues, out var constructions, out _, out var error),
                Is.True);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.None));
            Assert.That(queues, Is.EqualTo(80));
            Assert.That(constructions, Is.EqualTo(128));
        }

        [Test]
        public void Version1_AndUnknownVersions_AreRefusedExplicitly()
        {
            var buffer = new byte[PlayerStateSyncCodec.GetEncodedSize(0, 0)];
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, Payload(1), Array.Empty<PlayerQueueDigestEntry>(), Array.Empty<PlayerConstructionDigestEntry>()),
                Is.GreaterThan(0));

            var digest = new PlayerQueueDigestEntry[1];
            var sites = new PlayerConstructionDigestEntry[1];
            foreach (var version in new byte[] { 0, 1, 3, 255 })
            {
                buffer[0] = version;
                Assert.That(
                    PlayerStateSyncCodec.TryDecode(
                        buffer, digest, sites,
                        out var digestCount, out var constructionCount,
                        out var payload, out var error),
                    Is.False,
                    $"version {version} must not decode");
                Assert.That(error, Is.EqualTo(PlayerStateSyncError.BadVersion));
                Assert.That(digestCount, Is.EqualTo(0));
                Assert.That(constructionCount, Is.EqualTo(0));
                Assert.That(payload.Player.Value, Is.EqualTo(0), "no partial payload on refusal");
            }

            buffer[0] = PlayerStateSyncCodec.Version;
            var legacy = new PlayerStateSyncPayload(1, 1, Player, 10, 0, 0, 0, false);
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, legacy, Array.Empty<PlayerQueueDigestEntry>()),
                Is.EqualTo(-1), "a v1 payload must never be emitted by the v2 encoder");
        }

        [Test]
        public void Truncation_TrailingBytes_AndUndersizedDestinations_AreRefused()
        {
            var sites = new[] { SiteEntry(500) };
            var buffer = new byte[PlayerStateSyncCodec.GetEncodedSize(0, 1)];
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, Payload(1), Array.Empty<PlayerQueueDigestEntry>(), sites),
                Is.EqualTo(buffer.Length));

            var digestDest = new PlayerQueueDigestEntry[1];
            var siteDest = new PlayerConstructionDigestEntry[1];

            // Missing construction-count byte (header only).
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer.AsSpan(0, PlayerStateSyncCodec.HeaderSizeBytes),
                    digestDest, siteDest, out _, out _, out _, out var error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.TruncatedPayload));

            // Construction body truncated by one byte.
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer.AsSpan(0, buffer.Length - 1),
                    digestDest, siteDest, out _, out _, out _, out error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.TruncatedPayload));

            // Trailing byte.
            var plusOne = new byte[buffer.Length + 1];
            buffer.CopyTo(plusOne, 0);
            Assert.That(
                PlayerStateSyncCodec.TryDecode(plusOne, digestDest, siteDest, out _, out _, out _, out error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.TrailingBytes));

            // Too short header.
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    new byte[10], digestDest, siteDest, out _, out _, out _, out error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.TooShort));

            // Destination too small for the construction section.
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer, digestDest, Span<PlayerConstructionDigestEntry>.Empty,
                    out _, out _, out _, out error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.DestinationTooSmall));

            // Queue-only overload must refuse a payload with sites.
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer, digestDest, out _, out _, out error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.DestinationTooSmall));
        }

        [Test]
        public void CountsAboveTheirCaps_AreRefused()
        {
            var buffer = new byte[PlayerStateSyncCodec.GetEncodedSize(0, 0)];
            PlayerStateSyncCodec.Encode(buffer, Payload(1), Array.Empty<PlayerQueueDigestEntry>());
            buffer[27] = 129;
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer, new PlayerQueueDigestEntry[128], new PlayerConstructionDigestEntry[128],
                    out _, out _, out _, out var error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.TooManyEntries));

            buffer[27] = 0;
            buffer[28] = 129;
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer, new PlayerQueueDigestEntry[128], new PlayerConstructionDigestEntry[128],
                    out _, out _, out _, out error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.TooManyEntries));
        }

        [Test]
        public void InvalidEntries_AreRefusedOnEncode_AndNeverReachDestinationOnDecode()
        {
            var payload = Payload(1);
            var buffer = new byte[PlayerStateSyncCodec.GetEncodedSize(1, 1)];

            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, payload, new[] { QueueEntry(0) }),
                Is.EqualTo(-1), "zero entity id");
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, payload, new[] { new PlayerQueueDigestEntry(1, 10, 2, 3) }),
                Is.EqualTo(-1), "queue count beyond nine slots");
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, payload, new[] { new PlayerQueueDigestEntry(1, 0, 2, 0) }),
                Is.EqualTo(-1), "empty queue with head blueprint");
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, payload, new[] { new PlayerQueueDigestEntry(1, 1, 0, 0) }),
                Is.EqualTo(-1), "non-empty queue without head blueprint");
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, payload, new[] { QueueEntry(1), QueueEntry(1) }),
                Is.EqualTo(-1), "duplicate queue id");
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    buffer, payload, Array.Empty<PlayerQueueDigestEntry>(),
                    new[] { SiteEntry(1), SiteEntry(1) }),
                Is.EqualTo(-1), "duplicate construction id");
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, payload, new[] { QueueEntry(1) }, new[] { SiteEntry(1) }),
                Is.EqualTo(-1), "same id in both sections is contradictory");
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    buffer, payload, Array.Empty<PlayerQueueDigestEntry>(),
                    new[] { SiteEntry(1, 1000) }),
                Is.EqualTo(-1), "1000‰ is not an active construction record");
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    buffer, payload, Array.Empty<PlayerQueueDigestEntry>(),
                    new[] { new PlayerConstructionDigestEntry(1, 10, 4, PlayerConstructionDigestEntry.FlagPowered) }),
                Is.EqualTo(-1), "present builders above the GLA cap");
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    buffer, payload, Array.Empty<PlayerQueueDigestEntry>(),
                    new[] { new PlayerConstructionDigestEntry(1, 10, 1, 0x08) }),
                Is.EqualTo(-1), "unknown flag bits");
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    buffer, payload, Array.Empty<PlayerQueueDigestEntry>(),
                    new[] { new PlayerConstructionDigestEntry(1, 10, 1, PlayerConstructionDigestEntry.FlagModular) }),
                Is.EqualTo(-1), "unpowered dozer site is contradictory");
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    buffer, payload, Array.Empty<PlayerQueueDigestEntry>(),
                    new[]
                    {
                        new PlayerConstructionDigestEntry(
                            1, 10, 1,
                            PlayerConstructionDigestEntry.FlagPowered |
                            PlayerConstructionDigestEntry.FlagFrozen)
                    }),
                Is.EqualTo(-1), "powered dozer work is never frozen");
            Assert.That(
                PlayerStateSyncCodec.Encode(
                    buffer, payload, Array.Empty<PlayerQueueDigestEntry>(),
                    new[]
                    {
                        new PlayerConstructionDigestEntry(
                            1, 10, 1,
                            PlayerConstructionDigestEntry.FlagPowered |
                            PlayerConstructionDigestEntry.FlagModular |
                            PlayerConstructionDigestEntry.FlagFrozen)
                    }),
                Is.EqualTo(-1), "powered modular site is not frozen");

            // Wire-level duplicate detection and atomic destination contract.
            var valid = new byte[PlayerStateSyncCodec.GetEncodedSize(2, 1)];
            var digest = new[] { QueueEntry(10, 1), QueueEntry(11, 0) };
            var sites = new[] { SiteEntry(20) };
            Assert.That(PlayerStateSyncCodec.Encode(valid, payload, digest, sites), Is.EqualTo(valid.Length));

            // Duplicate the first queue id into the second entry.
            Buffer.BlockCopy(valid, PlayerStateSyncCodec.HeaderSizeBytes,
                valid, PlayerStateSyncCodec.HeaderSizeBytes + PlayerStateSyncCodec.EntrySizeBytes, 8);
            var destDigest = new[] { QueueEntry(777), QueueEntry(888) };
            var destSites = new[] { SiteEntry(999, 5) };
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    valid, destDigest, destSites,
                    out var digestCount, out var constructionCount, out _, out var error),
                Is.False);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.DuplicateEntity));
            Assert.That(digestCount, Is.EqualTo(0));
            Assert.That(constructionCount, Is.EqualTo(0));
            Assert.That(destDigest[0].BuildingEntityId, Is.EqualTo(777UL), "failed decode must not write destinations");
            Assert.That(destDigest[1].BuildingEntityId, Is.EqualTo(888UL));
            Assert.That(destSites[0].BuildingEntityId, Is.EqualTo(999UL));
        }

        [Test]
        public void ZeroTick_IsAccepted_AndRoundTrips()
        {
            var buffer = new byte[PlayerStateSyncCodec.GetEncodedSize(0, 1)];
            var sites = new[] { SiteEntry(42, 500) };
            Assert.That(
                PlayerStateSyncCodec.Encode(buffer, Payload(0), Array.Empty<PlayerQueueDigestEntry>(), sites),
                Is.GreaterThan(0));
            Assert.That(
                PlayerStateSyncCodec.TryDecode(
                    buffer, Array.Empty<PlayerQueueDigestEntry>(),
                    new PlayerConstructionDigestEntry[1],
                    out _, out var constructionCount, out var payload, out var error),
                Is.True);
            Assert.That(error, Is.EqualTo(PlayerStateSyncError.None));
            Assert.That(payload.Tick, Is.EqualTo(0UL));
            Assert.That(constructionCount, Is.EqualTo(1));
        }

        [Test]
        public void MaximumEncodeAndDecode_AllocateNothing()
        {
            var digest = new PlayerQueueDigestEntry[128];
            var sites = new PlayerConstructionDigestEntry[128];
            for (var index = 0; index < 128; index++)
            {
                digest[index] = QueueEntry((ulong)(index + 1));
                sites[index] = SiteEntry((ulong)(5000 + index));
            }

            var buffer = new byte[PlayerStateSyncCodec.GetEncodedSize(128, 128)];
            var outDigest = new PlayerQueueDigestEntry[128];
            var outSites = new PlayerConstructionDigestEntry[128];
            var payload = Payload(99);
            // Warm up code paths / JIT before measuring.
            PlayerStateSyncCodec.Encode(buffer, payload, digest, sites);
            PlayerStateSyncCodec.TryDecode(
                buffer, outDigest, outSites, out _, out _, out _, out _);

            Assert.That(
                () =>
                {
                    PlayerStateSyncCodec.Encode(buffer, payload, digest, sites);
                    PlayerStateSyncCodec.TryDecode(
                        buffer, outDigest, outSites, out _, out _, out _, out _);
                },
                Is.Not.AllocatingGCMemory());
        }
    }
}
