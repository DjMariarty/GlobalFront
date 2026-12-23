using System;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Server.Transport;

namespace GlobalFront.Server.Replication
{
    /// <summary>
    /// Audit subpackage 3B-2: broadcasts the authoritative depletion flags of
    /// the fixed starting supply docks to every bound session
    /// (<see cref="TransportMessageType.SupplyDockState"/>, opcode 16 v1).
    /// The message is public world state — it never carries owner credits,
    /// queues or hidden entities; rivals therefore see the same neutral dock
    /// state, including when the other player drains the final dollars.
    /// </summary>
    /// <remarks>
    /// Sends on attach/reattach (late joiner and reconnect while paused), on
    /// the tick the flags actually change, and retries a refused send on the
    /// next tick or through <see cref="RetryFailedSends"/> while paused.
    /// Zero-GC hot path: preallocated body buffer; tracks are preallocated.
    /// </remarks>
    public sealed class SupplyDockStateSyncEmitter : IDisposable
    {
        /// <summary>Rate limit for paused retries of a failed broadcast.</summary>
        public const int PausedRetryIntervalMs = 100;

        private const int MaxTrackedSessions = 32;

        private sealed class SessionTrack
        {
            public SessionId Session;
            public bool Valid;
            public bool HasSent;
            public bool Dirty;
            public byte DockCount;
            public byte DepletedFlags;
        }

        private readonly MatchServer _server;
        private readonly ServerTransportHost _transport;
        private readonly SessionTrack[] _tracks = new SessionTrack[MaxTrackedSessions];
        private readonly byte[] _encodeBuffer = new byte[SupplyDockStateCodec.BodySizeBytes];
        private bool _disposed;
        private bool _hasRetried;
        private long _lastRetryMs;

        public SupplyDockStateSyncEmitter(MatchServer server, ServerTransportHost transport)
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
        }

        /// <summary>
        /// Per-tick hook: broadcasts only when at least one configured dock
        /// exists and the authoritative depletion flags changed (or a previous
        /// delivery failed).
        /// </summary>
        public void OnTickCompleted(ulong tick)
        {
            if (_disposed || _server.SupplyDockCount == 0)
            {
                return;
            }

            var payload = _server.BuildSupplyDockStatePayload();
            var targets = _transport.SnapshotTargets;
            for (var index = 0; index < targets.Count; index++)
            {
                Process(targets[index], payload, force: false);
            }
        }

        /// <summary>
        /// Pushes the current depletion flags to one bound session
        /// immediately (attach/reattach/resync paths).
        /// </summary>
        public bool EmitState(SessionId session)
        {
            if (_disposed || _server.SupplyDockCount == 0)
            {
                return false;
            }

            return Process(session, _server.BuildSupplyDockStatePayload(), force: true);
        }

        /// <summary>
        /// Bounded-rate retry of dirty tracks while tactical pause stops ticks.
        /// </summary>
        public void RetryFailedSends(long nowMs)
        {
            if (_disposed || _server.SupplyDockCount == 0)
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

            var payload = _server.BuildSupplyDockStatePayload();
            var targets = _transport.SnapshotTargets;
            for (var index = 0; index < targets.Count; index++)
            {
                var session = targets[index];
                var track = FindExistingTrack(session);
                if (track == null || !track.Valid || !track.Dirty)
                {
                    continue;
                }

                Process(session, payload, force: false);
            }
        }

        private bool Process(SessionId session, in SupplyDockStatePayload payload, bool force)
        {
            var track = FindOrCreateTrack(session);
            var changed = !track.HasSent ||
                          track.DockCount != payload.DockCount ||
                          track.DepletedFlags != payload.DepletedFlags;
            if (!force && !track.Dirty && !changed)
            {
                return true;
            }

            var length = SupplyDockStateCodec.Encode(_encodeBuffer, 0, payload);
            if (length <= 0)
            {
                track.Dirty = true;
                return false;
            }

            if (_transport.SendSupplyDockState(session, _encodeBuffer, length))
            {
                track.DockCount = payload.DockCount;
                track.DepletedFlags = payload.DepletedFlags;
                track.HasSent = true;
                track.Dirty = false;
                return true;
            }

            track.Dirty = true;
            return false;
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
            ResetTrack(created, session);
            return created;
        }

        private static void ResetTrack(SessionTrack track, SessionId session)
        {
            track.Session = session;
            track.Valid = true;
            track.HasSent = false;
            track.Dirty = false;
            track.DockCount = 0;
            track.DepletedFlags = 0;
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
            EmitState(session);
        }

        private void OnPostSessionReattached(SessionId session)
        {
            if (_disposed)
            {
                return;
            }

            // A reconnected client cleared its dock state locally; push the
            // authoritative flags even while the simulation stays paused.
            EmitState(session);
        }

        private void OnSessionDetached(SessionId session, TransportDisconnectReason reason)
        {
            ReleaseTrack(session);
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
        }
    }
}
