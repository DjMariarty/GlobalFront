using System;
using System.Collections.Generic;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Reconnect;
using GlobalFront.Core.Simulation;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Snapshot;

namespace GlobalFront.Server.Transport
{
    /// <summary>
    /// Server-side transport orchestrator of Phase 2.5 (ADR-009). Connects
    /// the carrier to the existing authoritative boundary WITHOUT owning any
    /// simulation: commands flow through the unchanged Phase 2.4 session
    /// gate into the unchanged <see cref="MatchServer"/>; snapshots flow out
    /// as opaque Snapshot Protocol v1 payloads. Host/simulation thread only
    /// (concurrency invariant) — call <see cref="Pump"/> from the host pump.
    /// </summary>
    public sealed class ServerTransportHost
    {
        private readonly INetworkCarrier _carrier;
        private readonly SessionManager _sessions;
        private readonly MatchServer _server;
        private readonly TransportSessionBinder _binder = new TransportSessionBinder();
        private readonly byte[] _messageBuffer =
            new byte[TransportProtocol.MaxMessageBytes];

        /// <summary>
        /// Caller-owned decode receiver (audit finding 09): AssignBuilder decodes
        /// into this instance without allocating. One per transport host, never a
        /// global mutable; cleared at the start of every decode so fields cannot
        /// leak between packets.
        /// </summary>
        private readonly WireCommand _wireCommand = new WireCommand();
        private ulong _currentDrainTick;
        private struct PendingCommandAck
        {
            public int ConnectionId;
            public byte[] Buffer;
            public int Length;
        }
        private readonly List<PendingCommandAck> _pendingAcks = new List<PendingCommandAck>();
        private readonly Dictionary<int, RateLimiter> _rateLimiters = new Dictionary<int, RateLimiter>();

        /// <summary>
        /// Optional match every accepted session auto-joins during handshake
        /// (prototype/vertical-slice mode; lobby/matchmaking stay out of
        /// scope for Phase 2.5).
        /// </summary>
        public MatchId AutoJoinMatch;

        /// <summary>Raised on the host thread when a session finishes handshake.</summary>
        public event Action<SessionId, MatchId, PlayerId> SessionAttached;

        /// <summary>Raised on the host thread when a session successfully re-attaches (Phase 2.7, ADR-011).</summary>
        public event Action<SessionId, MatchId, PlayerId> SessionReattached;

        /// <summary>Raised on the host thread after ReconnectResponse has been sent to client (Phase 2.7, ADR-011).</summary>
        public event Action<SessionId> PostSessionReattached;

        /// <summary>Optional provider for active keyframe sequence generation on reconnect response.</summary>
        public Func<SessionId, ushort> KeyframeSeqProvider { get; set; }

        /// <summary>
        /// Audit finding 03 (P0), subpackage 1B: minimal dependency giving the
        /// transport the host's live tactical-pause state. The composition root
        /// wires it to <c>ServerHost.IsPaused</c>; while it returns true, an
        /// otherwise-valid session's command is refused with
        /// <see cref="SessionRejection.MatchNotRunning"/> /
        /// <see cref="MatchCommandRejection.SessionRejected"/> before it enters
        /// <see cref="MatchServer"/> (no schedule mutation, no sequence spent).
        /// Null means "never paused" — only for harnesses with no real host.
        /// </summary>
        public Func<bool> MatchPausedProvider { get; set; }

        /// <summary>Raised on the host thread when a session is lost/closed.</summary>
        public event Action<SessionId, TransportDisconnectReason> SessionDetached;

        /// <summary>
        /// Raised on the host thread for every valid client→server replication
        /// feedback message (SnapshotAck / ReplicationRequest, Phase 2.6 step
        /// 2.6.4). The payload slice is valid only inside the handler call.
        /// </summary>
        public event Action<ReplicationFeedbackMessage> ReplicationFeedbackReceived;

        /// <summary>
        /// Raised on the host thread when a connection bound to the payload
        /// session sends the standalone C0 ClientReadyToResume signal
        /// (opcode 14, OD-20). Frames whose SessionId does not match the
        /// socket's binding are dropped.
        /// </summary>
        public event Action<SessionId> ClientReadyToResumeReceived;

        public ServerTransportHost(
            INetworkCarrier carrier,
            SessionManager sessions,
            MatchServer server)
        {
            _carrier = carrier ?? throw new ArgumentNullException(nameof(carrier));
            _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
            _server = server ?? throw new ArgumentNullException(nameof(server));
        }

        public INetworkCarrier Carrier => _carrier;

        public TransportSessionBinder Binder => _binder;

        public TransportMetrics Metrics => _carrier.Metrics;

        private int _droppedPackets;
        public int DroppedPackets => _droppedPackets;

        public int AttachedCount => _binder.BoundCount;

        /// <summary>Per-connection rate limiters currently tracked (diagnostics).</summary>
        public int RateLimiterCount => _rateLimiters.Count;

        /// <summary>CommandAcks awaiting a successful transport send (diagnostics).</summary>
        public int PendingAckCount => _pendingAcks.Count;

        public void StartServer() => _carrier.StartServer();

        /// <summary>
        /// Advances carrier timers and processes queued receive events.
        /// Host/simulation thread only.
        /// </summary>
        public void Pump(long nowMs) => Pump(nowMs, _server.CurrentTick);

        /// <summary>
        /// Advances carrier timers and processes queued receive events with explicit drain-tick (D1 fix).
        /// Host/simulation thread only.
        /// </summary>
        public void Pump(long nowMs, ulong drainTick)
        {
            _currentDrainTick = drainTick;
            _carrier.Pump(nowMs);
            while (_carrier.TryDequeueEvent(out var transportEvent))
            {
                try
                {
                    HandleEvent(transportEvent);
                }
                catch (Exception)
                {
                    // One malformed message must never abort the drain and
                    // strand the remaining events in the carrier queue.
                    _carrier.Metrics.DroppedMalformed++;
                }
                finally
                {
                    _carrier.ReturnEventBuffer(transportEvent.Data);
                }
            }
            DrainPendingAcks();
        }

        private void DrainPendingAcks()
        {
            for (var i = _pendingAcks.Count - 1; i >= 0; i--)
            {
                var ack = _pendingAcks[i];
                if (_carrier.Send(ack.ConnectionId, TransportChannel.Control, ack.Buffer, 0, ack.Length))
                {
                    _pendingAcks.RemoveAt(i);
                }
            }
        }

        /// <summary>
        /// Sends one Snapshot Protocol v1 payload (opaque to the transport)
        /// to the attached session, carried in the C2 envelope with the
        /// SnapshotTick ordering key.
        /// </summary>
        public bool SendSnapshot(SessionId session, ulong snapshotTick, byte[] snapshotBytes, int length)
        {
            if (!_binder.TryGetTokenBySession(session, out var token))
            {
                return false;
            }

            if (!_binder.TryGetByToken(token, out var binding))
            {
                return false;
            }

            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.Snapshot, token, snapshotTick);
            Array.Copy(snapshotBytes, 0, _messageBuffer, offset, length);
            return _carrier.Send(
                binding.ConnectionId,
                TransportChannel.Snapshot,
                _messageBuffer,
                0,
                offset + length);
        }

        /// <summary>
        /// M2 remediation (P1-03): the sessions currently bound for snapshot
        /// delivery — the PlayerStateSync emitter walks them to push each
        /// session its own private economy digest. Resolve a session's owner
        /// through <see cref="TryGetPlayerForSession"/>.
        /// </summary>
        public System.Collections.Generic.IReadOnlyList<SessionId> SnapshotTargets =>
            _binder.SnapshotTargets;

        /// <summary>Broadcasts a snapshot to every attached session.</summary>
        public void BroadcastSnapshot(ulong snapshotTick, byte[] snapshotBytes, int length)
        {
            var targets = _binder.SnapshotTargets;
            for (var i = 0; i < targets.Count; i++)
            {
                SendSnapshot(targets[i], snapshotTick, snapshotBytes, length);
            }
        }

        /// <summary>
        /// M2 remediation (P1-03): sends one <see cref="TransportMessageType.PlayerStateSync"/>
        /// payload (the owner's private economy digest — credits, power grid,
        /// production queue heads) to exactly the owning session. The message
        /// rides the framed envelope on the reliable Control channel; only the
        /// bound connection of <paramref name="session"/> can ever observe it,
        /// so a rival client cannot learn another player's balance.
        /// </summary>
        public bool SendPlayerStateSync(SessionId session, byte[] payloadBytes, int length)
        {
            if (!_binder.TryGetTokenBySession(session, out var token))
            {
                return false;
            }

            if (!_binder.TryGetByToken(token, out var binding))
            {
                return false;
            }

            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.PlayerStateSync, token, 0);
            Array.Copy(payloadBytes, 0, _messageBuffer, offset, length);
            return _carrier.Send(
                binding.ConnectionId,
                TransportChannel.Control,
                _messageBuffer,
                0,
                offset + length);
        }

        /// <summary>
        /// Audit subpackage 3B-2: sends one public
        /// <see cref="TransportMessageType.SupplyDockState"/> broadcast body
        /// to one bound session on the reliable Control channel. The payload
        /// contains only stable dock-index depletion flags — no owner-private
        /// economy or queue data.
        /// </summary>
        public bool SendSupplyDockState(SessionId session, byte[] payloadBytes, int length)
        {
            if (!_binder.TryGetTokenBySession(session, out var token))
            {
                return false;
            }

            if (!_binder.TryGetByToken(token, out var binding))
            {
                return false;
            }

            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.SupplyDockState, token, 0);
            Array.Copy(payloadBytes, 0, _messageBuffer, offset, length);
            return _carrier.Send(
                binding.ConnectionId,
                TransportChannel.Control,
                _messageBuffer,
                0,
                offset + length);
        }

        /// <summary>
        /// M2 remediation (P1-03): the player a session is bound to — the
        /// owner whose private state the PlayerStateSync emitter reads.
        /// Returns false for sessions without a match binding (pre-join
        /// handshakes, terminated sessions).
        /// </summary>
        public bool TryGetPlayerForSession(SessionId session, out PlayerId player)
        {
            if (_binder.TryGetTokenBySession(session, out var token) &&
                _binder.TryGetByToken(token, out var binding))
            {
                player = binding.Player;
                return player.IsValid;
            }

            player = default;
            return false;
        }

        /// <summary>
        /// Force-terminates one attached session (M1.1 F3): the client first
        /// receives the terminal <see cref="TransportMessageType.Disconnect"/>
        /// status carrying <paramref name="reason"/>, then the token binding
        /// is released and the socket is closed. Without this the ready
        /// deadline closed the session server-side while the socket lived on,
        /// leaving the client stuck in Resyncing.
        /// </summary>
        public bool DetachSession(SessionId session, TransportDisconnectReason reason)
        {
            if (!_binder.TryGetTokenBySession(session, out var token) ||
                !_binder.TryGetByToken(token, out var binding))
            {
                return false;
            }

            SendDisconnect(session, reason);
            _binder.Release(session);
            _carrier.CloseConnection(binding.ConnectionId, reason);
            return true;
        }

        /// <summary>Graceful server shutdown: best-effort notice, then close.</summary>
        public void Shutdown()
        {
            var targets = _binder.SnapshotTargets;
            for (var i = 0; i < targets.Count; i++)
            {
                SendDisconnect(targets[i], TransportDisconnectReason.ServerShutdown);
            }

            _carrier.Shutdown(TransportDisconnectReason.ServerShutdown);
            _binder.ReleaseAll();

            // Abandoned host state must not survive a restart of the host.
            _rateLimiters.Clear();
            _pendingAcks.Clear();
        }

        // ------------------------------------------------------------------
        // Event handling (host thread)
        // ------------------------------------------------------------------

        private void HandleEvent(TransportEvent transportEvent)
        {
            switch (transportEvent.Type)
            {
                case TransportEventType.Connected:
                    // Await the ConnectRequest message for validation.
                    return;

                case TransportEventType.Disconnected:
                    HandleConnectionLost(transportEvent);
                    return;

                case TransportEventType.Message:
                    HandleMessage(transportEvent);
                    return;
            }
        }

        private void HandleConnectionLost(TransportEvent transportEvent)
        {
            // Per-peer state must be freed even when the socket never bound a
            // session; otherwise monotonic connection ids leak limiters.
            _rateLimiters.Remove(transportEvent.ConnectionId);

            // Acks queued for this socket can never be delivered: purge them
            // instead of retrying forever in DrainPendingAcks.
            for (var i = _pendingAcks.Count - 1; i >= 0; i--)
            {
                if (_pendingAcks[i].ConnectionId == transportEvent.ConnectionId)
                {
                    _pendingAcks.RemoveAt(i);
                }
            }

            if (!_binder.TryGetByConnection(transportEvent.ConnectionId, out var binding))
            {
                return;
            }

            if (transportEvent.Reason == TransportDisconnectReason.ClientRequested)
            {
                // Graceful remote close (carrier-level notice): terminates the
                // session exactly like the Disconnect message path.
                _sessions.CloseSession(binding.Session);
            }
            else
            {
                // Transport loss feeds the existing Phase 2.4 grace machinery
                // with the current authoritative tick; the binder releases only
                // when the session is closed (grace may still allow reconnect in
                // Phase 2.7).
                var atTick = _currentDrainTick > 0 ? _currentDrainTick : _server.CurrentTick;
                _sessions.NotifyConnectionLost(binding.Session, atTick);
            }

            _binder.Release(binding.Session);
            SessionDetached?.Invoke(binding.Session, transportEvent.Reason);
        }

        public void HandleMessage(TransportEvent transportEvent)
        {
            if (!_rateLimiters.TryGetValue(transportEvent.ConnectionId, out var limiter))
            {
                limiter = new RateLimiter();
                _rateLimiters[transportEvent.ConnectionId] = limiter;
            }

            if (!limiter.TryConsume(transportEvent.Length, _carrier.Clock.NowMs))
            {
                _droppedPackets++;
                _carrier.Metrics.DroppedRateLimited++;
                return;
            }

            // Direct C0 opcode check for ReconnectRequest (opcode 12, size 64)
            if (transportEvent.Length >= ReconnectWireCodec.RequestSizeBytes &&
                transportEvent.Data != null &&
                transportEvent.Data[0] == ReconnectWireCodec.RequestOpcode)
            {
                HandleReconnectRequest(transportEvent, 0, transportEvent.Length);
                return;
            }

            // Standalone C0 ClientReadyToResume (opcode 14, fixed 25 bytes).
            if (transportEvent.Data != null &&
                transportEvent.Data[0] == ClientReadyToResumeCodec.Opcode)
            {
                HandleClientReadyToResume(transportEvent);
                return;
            }

            var error = MessageCodec.TryDecodeHeader(
                transportEvent.Data, 0, transportEvent.Length, out var header);
            switch (error)
            {
                case MessageError.None:
                    break;
                case MessageError.BadMessageVersion:
                    _carrier.Metrics.DroppedBadVersion++;
                    return;
                default:
                    _carrier.Metrics.DroppedMalformed++;
                    return;
            }

            switch (header.Type)
            {
                case (TransportMessageType)ReconnectWireCodec.RequestOpcode:
                    HandleReconnectRequest(transportEvent, header.PayloadOffset, header.PayloadLength);
                    return;

                case TransportMessageType.ConnectRequest:
                    HandleConnectRequest(transportEvent, header);
                    return;

                case TransportMessageType.Command:
                    HandleCommand(transportEvent, header);
                    return;

                case TransportMessageType.Disconnect:
                    HandleGracefulDisconnect(transportEvent, header);
                    return;

                case TransportMessageType.Ping:
                    HandlePing(transportEvent, header);
                    return;

                case TransportMessageType.SnapshotAck:
                    HandleReplicationFeedback(
                        transportEvent, header, TransportMessageType.SnapshotAck,
                        GlobalFront.Core.Snapshot.SnapshotAckCodec.SizeBytes);
                    return;

                case TransportMessageType.ReplicationRequest:
                    HandleReplicationFeedback(
                        transportEvent, header, TransportMessageType.ReplicationRequest,
                        GlobalFront.Core.Snapshot.ReplicationRequestCodec.SizeBytes);
                    return;

                case TransportMessageType.PlayerStateSync:
                    // M2 remediation (P1-03): PlayerStateSync is a server→
                    // client private channel — a client naming it is a protocol
                    // violation (a forged attempt to learn another player's
                    // economy). Dropped and counted, no state is touched.
                    _carrier.Metrics.DroppedMalformed++;
                    return;

                case TransportMessageType.SupplyDockState:
                    // Audit subpackage 3B-2: server→client broadcast only — a
                    // client naming it is a protocol violation.
                    _carrier.Metrics.DroppedMalformed++;
                    return;

                default:
                    // Snapshots from clients are protocol violations.
                    _carrier.Metrics.DroppedMalformed++;
                    return;
            }
        }

        private void HandleReconnectRequest(TransportEvent transportEvent, int offset, int length)
        {
            var span = new ReadOnlySpan<byte>(transportEvent.Data, offset, length);
            if (!ReconnectWireCodec.TryDecodeRequest(span, out var request))
            {
                _carrier.Metrics.DroppedMalformed++;
                return;
            }

            var currentTick = _currentDrainTick > 0 ? _currentDrainTick : _server.CurrentTick;

            // One socket owns exactly one session. A retransmitted request for
            // its own session may re-attach, but naming a different session
            // would orphan the live binding and overwrite the inverse index.
            if (_binder.TryGetByConnection(transportEvent.ConnectionId, out var bound) &&
                bound.Session != request.SessionId)
            {
                _carrier.Metrics.DroppedBadToken++;
                var denied = new ReconnectResponse(
                    GlobalFront.Core.Reconnect.ReconnectResult.Denied,
                    default(PlayerId),
                    default(MatchId),
                    currentTick,
                    0);
                if (ReconnectWireCodec.TryEncodeResponse(denied, _messageBuffer, out var deniedWritten))
                {
                    _carrier.Send(
                        transportEvent.ConnectionId,
                        TransportChannel.Control,
                        _messageBuffer,
                        0,
                        deniedWritten);
                }

                return;
            }

            var handle = _sessions.CreateConnectionHandle();
            var result = _sessions.TryRebindSession(
                request.SessionId, request.Secret, handle, currentTick, out var session);

            ushort activeKeyframeSeq = 0;
            ulong reboundToken = 0;
            if (result == RebindResult.Accepted)
            {
                _binder.Release(session.Id);
                var token = _binder.Bind(session.Id, handle, session.Match, session.Player, transportEvent.ConnectionId);
                reboundToken = token;
                _carrier.AssignSessionToken(transportEvent.ConnectionId, token);

                SessionReattached?.Invoke(session.Id, session.Match, session.Player);

                if (KeyframeSeqProvider != null)
                {
                    activeKeyframeSeq = KeyframeSeqProvider(session.Id);
                }
            }

            var reconnectResult = (GlobalFront.Core.Reconnect.ReconnectResult)result;
            var response = new ReconnectResponse(
                reconnectResult,
                session?.Player ?? default,
                session?.Match ?? default,
                currentTick,
                activeKeyframeSeq,
                reboundToken);

            if (ReconnectWireCodec.TryEncodeResponse(response, _messageBuffer, out var written))
            {
                _carrier.Send(
                    transportEvent.ConnectionId, TransportChannel.Control, _messageBuffer, 0, written);
            }

            if (result == RebindResult.Accepted)
            {
                PostSessionReattached?.Invoke(session.Id);
            }
        }

        private void HandleClientReadyToResume(TransportEvent transportEvent)
        {
            if (transportEvent.Channel != TransportChannel.Control ||
                transportEvent.Data == null ||
                transportEvent.Length != ClientReadyToResumeCodec.SizeBytes ||
                !ClientReadyToResumeCodec.TryDecode(
                    new ReadOnlySpan<byte>(transportEvent.Data, 0, transportEvent.Length),
                    out var session))
            {
                _carrier.Metrics.DroppedMalformed++;
                return;
            }

            // One socket owns exactly one session: a frame naming any other
            // session is a spoof and must not resume the match.
            if (!_binder.TryGetByConnection(transportEvent.ConnectionId, out var bound) ||
                bound.Session != session)
            {
                _carrier.Metrics.DroppedBadToken++;
                return;
            }

            ClientReadyToResumeReceived?.Invoke(session);
        }

        private void HandleConnectRequest(TransportEvent transportEvent, TransportMessageHeader header)
        {
            if (header.SessionToken != TransportProtocol.HandshakeToken)
            {
                _carrier.Metrics.DroppedBadToken++;
                return;
            }

            if (!MessageCodec.TryDecodeConnectRequest(
                    transportEvent.Data,
                    header.PayloadOffset,
                    transportEvent.Length,
                    out var snapshotVersion,
                    out var resumeSession))
            {
                _carrier.Metrics.DroppedMalformed++;
                return;
            }

            if (resumeSession != Guid.Empty)
            {
                // D4: Reject legacy resumeSession without valid C0 reconnect
                SendConnectDenied(transportEvent.ConnectionId, ConnectDenyReason.SessionResumeRejected);
                return;
            }

            if (snapshotVersion != SnapshotProtocol.Version)
            {
                SendConnectDenied(transportEvent.ConnectionId, ConnectDenyReason.SnapshotVersionMismatch);
                return;
            }

            // Socket hijack guard: one connection may own exactly one
            // session. A repeated handshake is denied before any SessionId,
            // PlayerId or roster slot is consumed. The version check stays
            // ahead of this guard so an invalid handshake keeps reporting
            // SnapshotVersionMismatch (Phase 2.5 contract).
            if (_binder.TryGetByConnection(transportEvent.ConnectionId, out _))
            {
                SendConnectDenied(transportEvent.ConnectionId, ConnectDenyReason.SessionResumeRejected);
                return;
            }

            if (_binder.BoundCount >= SimulationConstants.MaxPlayers)
            {
                SendConnectDenied(transportEvent.ConnectionId, ConnectDenyReason.ServerFull);
                return;
            }

            var handle = _sessions.CreateConnectionHandle();
            var session = _sessions.CreateSession(handle, out var secret);

            var match = AutoJoinMatch;
            var player = default(PlayerId);
            if (match.IsValid)
            {
                var join = _sessions.TryJoinMatch(session, match, out player);
                if (join != JoinResult.Assigned)
                {
                    _sessions.CloseSession(session);
                    SendConnectDenied(transportEvent.ConnectionId, ConnectDenyReason.Internal);
                    return;
                }
            }

            var token = _binder.Bind(session, handle, match, player, transportEvent.ConnectionId);
            _carrier.AssignSessionToken(transportEvent.ConnectionId, token);

            var accept = new ConnectAcceptPayload
            {
                SessionToken = token,
                Session = session,
                Match = match,
                Player = player
            };
            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.ConnectAccept, token, 0);
            offset = MessageCodec.EncodeConnectAccept(_messageBuffer, offset, accept);
            _carrier.Send(
                transportEvent.ConnectionId, TransportChannel.Control, _messageBuffer, 0, offset);

            // Transmit 33-byte SessionSecretMessage (opcode 9) on C0 with the issued secret (ADR-011)
            var secretMessage = new SessionSecretMessage(secret);
            if (ReconnectWireCodec.TryEncodeSecretMessage(secretMessage, _messageBuffer, out var secretWritten))
            {
                _carrier.Send(
                    transportEvent.ConnectionId, TransportChannel.Control, _messageBuffer, 0, secretWritten);
            }

            SessionAttached?.Invoke(session, match, player);
        }

        private void HandleCommand(TransportEvent transportEvent, TransportMessageHeader header)
        {
            if (!_binder.TryGetByToken(header.SessionToken, out var binding) ||
                binding.ConnectionId != transportEvent.ConnectionId)
            {
                _carrier.Metrics.DroppedBadToken++;
                return;
            }

            // Audit finding 09 (2B-1): decode into this host's own receiver so
            // AssignBuilder decodes without allocating; the receiver is cleared
            // on every call, so no field leaks between packets.
            if (!CommandWireCodec.TryDecode(
                    transportEvent.Data,
                    header.PayloadOffset,
                    header.PayloadLength,
                    _wireCommand,
                    out var wireError))
            {
                _carrier.Metrics.DroppedMalformed++;
                _ = wireError;
                return;
            }

            var wire = _wireCommand;

            var gate = _sessions.ValidateCommand(binding.Session, wire.Header);
            if (gate != SessionRejection.None)
            {
                SendCommandAck(
                    binding,
                    wire.Header.Player,
                    wire.Header.Sequence,
                    gate,
                    MatchCommandRejection.SessionRejected);
                return;
            }

            // Audit finding 03 (P0): the same tactical-pause policy as the local
            // ServerHost.TrySession* gates, applied to all wire command branches
            // (including AssignBuilder, audit finding 09). An otherwise-valid session is refused before
            // entering MatchServer while the host is paused — no schedule
            // mutation, no sequence consumed. Runs after the session gate so a
            // fake/foreign session keeps its original rejection priority.
            if (MatchPausedProvider != null && MatchPausedProvider())
            {
                SendCommandAck(
                    binding,
                    wire.Header.Player,
                    wire.Header.Sequence,
                    SessionRejection.MatchNotRunning,
                    MatchCommandRejection.SessionRejected);
                return;
            }

            MatchCommandRejection result;
            switch (wire.Header.Type)
            {
                case GameCommandType.Move:
                    result = _server.TryEnqueueMove(
                        wire.Header, wire.Entities, wire.Destination, wire.Formation);
                    break;
                case GameCommandType.Attack:
                    result = _server.TryEnqueueAttack(
                        wire.Header, wire.Entities, wire.Target);
                    break;
                case GameCommandType.Stop:
                    result = _server.TryEnqueueStop(wire.Header, wire.Entities);
                    break;
                case GameCommandType.Build:
                    result = _server.TryOrderBuild(
                        wire.Header, wire.SubjectEntity, wire.Blueprint,
                        wire.GridCellX, wire.GridCellZ);
                    break;
                case GameCommandType.Produce:
                    result = _server.TryScheduleProduction(
                        wire.Header, wire.SubjectEntity, wire.Blueprint);
                    break;
        case GameCommandType.SetRally:
            result = _server.TryOrderSetRally(
                wire.Header, wire.SubjectEntity, wire.RallyPoint);
            break;
        case GameCommandType.Cancel:
            result = _server.TryOrderCancel(
                wire.Header, wire.SubjectEntity, wire.SlotIndex);
            break;
        case GameCommandType.AssignBuilder:
            result = _server.TryOrderAssignBuilder(
                wire.Header, wire.SubjectEntity, wire.Target);
            break;
                default:
                    _carrier.Metrics.DroppedMalformed++;
                    return;
            }

            SendCommandAck(
                binding,
                wire.Header.Player,
                wire.Header.Sequence,
                SessionRejection.None,
                result);
        }

        private void HandleGracefulDisconnect(TransportEvent transportEvent, TransportMessageHeader header)
        {
            if (!_binder.TryGetByToken(header.SessionToken, out var binding) ||
                binding.ConnectionId != transportEvent.ConnectionId)
            {
                _carrier.Metrics.DroppedBadToken++;
                return;
            }

            _sessions.CloseSession(binding.Session);
            _binder.Release(binding.Session);
            SessionDetached?.Invoke(binding.Session, TransportDisconnectReason.ClientRequested);
        }

        private void HandlePing(TransportEvent transportEvent, TransportMessageHeader header)
        {
            if (!MessageCodec.TryDecodePingPong(
                    transportEvent.Data, header.PayloadOffset, transportEvent.Length, out var timestamp))
            {
                _carrier.Metrics.DroppedMalformed++;
                return;
            }

            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.Pong, header.SessionToken, 0);
            offset = MessageCodec.EncodePingPong(_messageBuffer, offset, timestamp);
            _carrier.Send(
                transportEvent.ConnectionId, TransportChannel.Control, _messageBuffer, 0, offset);
        }

        /// <summary>
        /// Validates one client→server replication feedback message (session
        /// token plus minimum payload size) and forwards the payload slice to
        /// the replication layer (step 2.6.4). The buffer is owned by the
        /// transport event; handlers decode immediately and never retain it.
        /// </summary>
        private void HandleReplicationFeedback(
            TransportEvent transportEvent,
            TransportMessageHeader header,
            TransportMessageType expectedType,
            int minimumPayloadBytes)
        {
            if (!_binder.TryGetByToken(header.SessionToken, out var binding) ||
                binding.ConnectionId != transportEvent.ConnectionId)
            {
                _carrier.Metrics.DroppedBadToken++;
                return;
            }

            if (header.PayloadLength < minimumPayloadBytes)
            {
                _carrier.Metrics.DroppedMalformed++;
                return;
            }

            ReplicationFeedbackReceived?.Invoke(new ReplicationFeedbackMessage(
                binding.Session,
                expectedType,
                transportEvent.Data,
                header.PayloadOffset,
                header.PayloadLength));
        }

        private void SendConnectDenied(int connectionId, ConnectDenyReason reason)
        {
            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.ConnectDenied, TransportProtocol.HandshakeToken, 0);
            offset = MessageCodec.EncodeConnectDenied(_messageBuffer, offset, reason);
            _carrier.Send(connectionId, TransportChannel.Control, _messageBuffer, 0, offset);
            _carrier.CloseConnection(connectionId, TransportDisconnectReason.Rejected);
        }

        private void SendCommandAck(
            TransportSessionBinder.Binding binding,
            PlayerId player,
            uint sequence,
            SessionRejection sessionRejection,
            MatchCommandRejection commandRejection)
        {
            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.CommandAck, binding.Token, 0);
            offset = MessageCodec.EncodeCommandAck(
                _messageBuffer,
                offset,
                new CommandAckPayload
                {
                    Player = player,
                    CommandSequence = sequence,
                    Session = sessionRejection,
                    Command = commandRejection
                });
            if (!_carrier.Send(
                    binding.ConnectionId, TransportChannel.Control, _messageBuffer, 0, offset))
            {
                var copy = new byte[offset];
                Array.Copy(_messageBuffer, 0, copy, 0, offset);
                _pendingAcks.Add(new PendingCommandAck
                {
                    ConnectionId = binding.ConnectionId,
                    Buffer = copy,
                    Length = offset
                });
            }
        }

        private void SendDisconnect(SessionId session, TransportDisconnectReason reason)
        {
            if (!_binder.TryGetTokenBySession(session, out var token) ||
                !_binder.TryGetByToken(token, out var binding))
            {
                return;
            }

            var offset = MessageCodec.WriteHeader(
                _messageBuffer, 0, TransportMessageType.Disconnect, token, 0);
            offset = MessageCodec.EncodeDisconnect(_messageBuffer, offset, reason);
            _carrier.Send(
                binding.ConnectionId, TransportChannel.Control, _messageBuffer, 0, offset);
        }
    }
}
