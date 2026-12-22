using System;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Snapshot;
using GlobalFront.Server.Transport;

namespace GlobalFront.Server.Replication
{
    /// <summary>
    /// M2 remediation (P1-03) + audit subpackage 3A: pushes every attached
    /// session its OWN private player-state snapshot (credits, harvested
    /// total, power grid, full production queue digest and active
    /// construction records) through
    /// <see cref="TransportMessageType.PlayerStateSync"/> (opcode 15 v2).
    /// The payload is read from the authoritative ledgers
    /// (<see cref="MatchServer.Economy"/>, <see cref="MatchServer.PowerLedger"/>,
    /// <see cref="MatchServer.Production"/>, <see cref="MatchServer.Construction"/>)
    /// after the tick completed and delivered strictly to the owning session.
    /// </summary>
    /// <remarks>
    /// Zero-GC: every buffer is preallocated once (scratch plus per-session
    /// tracking sized for the simultaneous 128-queue + 128-construction
    /// maximum); the per-tick path allocates nothing. Cadence is periodic every
    /// <see cref="PeriodTicks"/> ticks PLUS an immediate update on the tick
    /// that changed the owner's actual composition (construction ids, freeze
    /// flags or present builders; queue ids/length/head blueprint) or when a
    /// previous delivery failed. Smooth progress / remaining-tick changes are
    /// carried by the periodic snapshot only.
    /// </remarks>
    public sealed class PlayerStateSyncEmitter : IDisposable
    {
        /// <summary>Sync period in ticks: 20 ticks = 1 s at the 20 Hz tick.</summary>
        public const int PeriodTicks = 20;

        /// <summary>
        /// Rate limit for retrying a previously failed delivery while tactical
        /// pause holds TickCompleted silent (audit followup 3A P1).
        /// </summary>
        public const int PausedRetryIntervalMs = 100;

        /// <summary>Queue digest cap: the codec/registry maximum (fragmentation carries it).</summary>
        public const int MaxDigestEntries = PlayerStateSyncCodec.MaxQueueDigestEntries;

        /// <summary>Construction digest cap: the registry maximum.</summary>
        public const int MaxConstructionEntries = PlayerStateSyncCodec.MaxConstructionEntries;

        private const int MaxTrackedSessions = 32;

        private sealed class SessionTrack
        {
            public SessionId Session;
            public PlayerId Player;
            public bool Valid;
            public bool HasSent;
            public bool Dirty;
            public int QueueCount;
            public int ConstructionCount;
            public readonly PlayerQueueDigestEntry[] Digest =
                new PlayerQueueDigestEntry[MaxDigestEntries];
            public readonly PlayerConstructionDigestEntry[] Constructions =
                new PlayerConstructionDigestEntry[MaxConstructionEntries];
        }

        private readonly MatchServer _server;
        private readonly ServerTransportHost _transport;
        private readonly SessionTrack[] _tracks = new SessionTrack[MaxTrackedSessions];
        private readonly PlayerQueueDigestEntry[] _scratchDigest =
            new PlayerQueueDigestEntry[MaxDigestEntries];
        private readonly PlayerConstructionDigestEntry[] _scratchConstructions =
            new PlayerConstructionDigestEntry[MaxConstructionEntries];
        private readonly byte[] _encodeBuffer =
            new byte[PlayerStateSyncCodec.GetEncodedSize(
                MaxDigestEntries, MaxConstructionEntries)];
        private bool _disposed;
        private bool _hasRetried;
        private long _lastRetryMs;

        public PlayerStateSyncEmitter(MatchServer server, ServerTransportHost transport)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            for (var index = 0; index < _tracks.Length; index++)
            {
                _tracks[index] = new SessionTrack();
            }

            _transport.SessionAttached += OnSessionAttached;
            _transport.PostSessionReattached += OnPostSessionReattached;
            _transport.SessionDetached += OnSessionDetached;
            _transport.ReplicationFeedbackReceived += OnReplicationFeedback;
        }

        /// <summary>Largest encoded snapshot body this emitter can produce.</summary>
        public static int MaxEncodedPayloadBytes =>
            PlayerStateSyncCodec.GetEncodedSize(MaxDigestEntries, MaxConstructionEntries);

        /// <summary>
        /// Per-tick hook (wired to <see cref="ServerHost.TickCompleted"/>):
        /// sends an immediate snapshot when the owner's composition, flags or
        /// builder presence changed (or a previous send failed), otherwise the
        /// periodic snapshot every <see cref="PeriodTicks"/> ticks.
        /// </summary>
        public void OnTickCompleted(ulong tick)
        {
            if (_disposed)
            {
                return;
            }

            var targets = _transport.SnapshotTargets;
            var periodic = tick % PeriodTicks == 0;
            for (var index = 0; index < targets.Count; index++)
            {
                if (_transport.TryGetPlayerForSession(targets[index], out var player))
                {
                    Process(targets[index], tick, player, periodic, force: false);
                }
            }
        }

        /// <summary>
        /// Bounded-rate retry for sessions whose last delivery failed while
        /// tactical pause holds ticks stopped. Only dirty tracks of still-lived
        /// bindings are rebuilt from current authoritative data; a successful
        /// send clears dirty, detach removes the track and Dispose stops the
        /// pump. Never ticks the simulation and never resends clean snapshots.
        /// </summary>
        public void RetryFailedSends(long nowMs)
        {
            if (_disposed)
            {
                return;
            }

            if (_hasRetried &&
                nowMs >= _lastRetryMs &&
                nowMs - _lastRetryMs < PausedRetryIntervalMs)
            {
                return;
            }

            _hasRetried = true;
            _lastRetryMs = nowMs;

            var targets = _transport.SnapshotTargets;
            for (var index = 0; index < targets.Count; index++)
            {
                var session = targets[index];
                if (!_transport.TryGetPlayerForSession(session, out var player))
                {
                    continue;
                }

                var track = FindExistingTrack(session);
                if (track == null ||
                    !track.Valid ||
                    !track.Dirty ||
                    track.Player != player)
                {
                    continue;
                }

                Process(session, _server.CurrentTick, player, periodic: false, force: false);
            }
        }

        /// <summary>
        /// Pushes the current private snapshot to one bound session
        /// immediately, independent of the tick cadence. Used by attach,
        /// reattach and resync paths; returns false when the session is not
        /// bound to a player or the transport refused the delivery.
        /// </summary>
        public bool EmitSnapshot(SessionId session, ulong tick)
        {
            if (_disposed || !_transport.TryGetPlayerForSession(session, out var player))
            {
                return false;
            }

            return Process(session, tick, player, periodic: false, force: true);
        }

        private bool Process(SessionId session, ulong tick, PlayerId player, bool periodic, bool force)
        {
            var track = FindOrCreateTrack(session);
            if (track.Player != player)
            {
                ResetTrack(track, session, player);
            }

            var digestCount = PlayerStateSnapshotBuilder.BuildQueueDigest(
                _server.Production, player, _scratchDigest);
            var constructionCount = PlayerStateSnapshotBuilder.BuildConstructionDigest(
                _server.Construction, player, _scratchConstructions);

            var changed = track.HasSent && !SameComposition(
                track, digestCount, constructionCount);

            if (!force && !periodic && !track.Dirty && !changed)
            {
                return true;
            }

            var economy = _server.Economy.GetPlayerState(player);
            var power = _server.PowerLedger.GetPowerState(player);
            var payload = PlayerStateSnapshotBuilder.BuildPayload(tick, player, economy, power);
            var length = PlayerStateSyncCodec.Encode(
                _encodeBuffer,
                payload,
                _scratchDigest.AsSpan(0, digestCount),
                _scratchConstructions.AsSpan(0, constructionCount));
            if (length <= 0)
            {
                track.Dirty = true;
                return false;
            }

            if (_transport.SendPlayerStateSync(session, _encodeBuffer, length))
            {
                CopyScratchToTrack(track, digestCount, constructionCount);
                track.HasSent = true;
                track.Dirty = false;
                return true;
            }

            // The tick advanced but the client did not receive anything: keep
            // the retry pending; the next attempt rebuilds fresh authoritative
            // data rather than replaying this snapshot.
            track.Dirty = true;
            return false;
        }

        private bool SameComposition(SessionTrack track, int digestCount, int constructionCount)
        {
            if (track.QueueCount != digestCount || track.ConstructionCount != constructionCount)
            {
                return false;
            }

            for (var index = 0; index < digestCount; index++)
            {
                var previous = track.Digest[index];
                var current = _scratchDigest[index];
                if (previous.BuildingEntityId != current.BuildingEntityId ||
                    previous.QueueCount != current.QueueCount ||
                    previous.HeadBlueprintId != current.HeadBlueprintId)
                {
                    return false;
                }
            }

            for (var index = 0; index < constructionCount; index++)
            {
                var previous = track.Constructions[index];
                var current = _scratchConstructions[index];
                if (previous.BuildingEntityId != current.BuildingEntityId ||
                    previous.PresentBuilders != current.PresentBuilders ||
                    previous.Flags != current.Flags)
                {
                    return false;
                }
            }

            return true;
        }

        private void CopyScratchToTrack(SessionTrack track, int digestCount, int constructionCount)
        {
            track.QueueCount = digestCount;
            track.ConstructionCount = constructionCount;
            Array.Copy(_scratchDigest, track.Digest, digestCount);
            Array.Copy(_scratchConstructions, track.Constructions, constructionCount);
        }

        private SessionTrack FindExistingTrack(SessionId session)
        {
            for (var index = 0; index < _tracks.Length; index++)
            {
                var track = _tracks[index];
                if (track.Valid && track.Session == session)
                {
                    return track;
                }
            }

            return null;
        }

        private SessionTrack FindOrCreateTrack(SessionId session)
        {
            SessionTrack free = null;
            for (var index = 0; index < _tracks.Length; index++)
            {
                var track = _tracks[index];
                if (track.Valid && track.Session == session)
                {
                    return track;
                }

                if (!track.Valid && free == null)
                {
                    free = track;
                }
            }

            var created = free ?? _tracks[0];
            ResetTrack(created, session, default);
            return created;
        }

        private void ResetTrack(SessionTrack track, SessionId session, PlayerId player)
        {
            track.Session = session;
            track.Player = player;
            track.Valid = true;
            track.HasSent = false;
            track.Dirty = false;
            track.QueueCount = 0;
            track.ConstructionCount = 0;
        }

        private void ReleaseTrack(SessionId session)
        {
            for (var index = 0; index < _tracks.Length; index++)
            {
                if (_tracks[index].Valid && _tracks[index].Session == session)
                {
                    _tracks[index].Valid = false;
                    _tracks[index].HasSent = false;
                    _tracks[index].Dirty = false;
                    return;
                }
            }
        }

        private void OnSessionAttached(SessionId session, MatchId match, PlayerId player)
        {
            if (_disposed)
            {
                return;
            }

            ReleaseTrack(session);
            Process(session, _server.CurrentTick, player, periodic: false, force: true);
        }

        private void OnPostSessionReattached(SessionId session)
        {
            if (_disposed)
            {
                return;
            }

            EmitSnapshot(session, _server.CurrentTick);
        }

        private void OnSessionDetached(SessionId session, TransportDisconnectReason reason)
        {
            ReleaseTrack(session);
        }

        private void OnReplicationFeedback(ReplicationFeedbackMessage message)
        {
            if (_disposed || message.Type != TransportMessageType.ReplicationRequest)
            {
                return;
            }

            if (ReplicationRequestCodec.TryDecode(message.Payload, out _) ==
                ReplicationRequestCodecResult.Ok)
            {
                EmitSnapshot(message.Session, _server.CurrentTick);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _transport.SessionAttached -= OnSessionAttached;
            _transport.PostSessionReattached -= OnPostSessionReattached;
            _transport.SessionDetached -= OnSessionDetached;
            _transport.ReplicationFeedbackReceived -= OnReplicationFeedback;
        }
    }
}
