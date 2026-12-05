using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using LiteNetLib;

namespace GlobalFront.Server.Transport
{
    /// <summary>
    /// Adopted carrier of Phase 2.5 (ADR-009, OD-1): LiteNetLib 1.3.5 behind
    /// the project's <see cref="INetworkCarrier"/> contract. LiteNetLib
    /// provides the delivery semantics (reliable ordered for C0/C1,
    /// unreliable sequenced for C2, keepalive, retransmission,
    /// fragmentation); its internal ARQ/sequence machinery is NOT required
    /// to match the own-carrier invariants — only the delivery semantics of
    /// the contract are binding. Project message headers
    /// (<see cref="MessageCodec"/>) still ride inside every message for
    /// version/token/attribution validation.
    ///
    /// Concurrency (ADR-009): a dedicated worker thread polls LiteNetLib
    /// events and enqueues them into the bounded event queue; authoritative
    /// processing happens only when the endpoint dequeues on the
    /// host/simulation thread.
    /// </summary>
    public sealed class LiteNetLibCarrier : INetworkCarrier, INetEventListener
    {
        private const string ConnectKey = "GlobalFront-Phase-2.5";

        private readonly ITransportClock _clock;
        private readonly bool _isServer;
        private readonly TransportMetrics _metrics = new TransportMetrics();

        private readonly object _eventGate = new object();
        private readonly Queue<TransportEvent> _events = new Queue<TransportEvent>();

        private readonly object _peerGate = new object();
        private readonly Dictionary<int, NetPeer> _connectionToPeer = new Dictionary<int, NetPeer>();
        private readonly Dictionary<int, int> _peerToConnection = new Dictionary<int, int>();
        private readonly Dictionary<int, RateLimiter> _peerLimiters = new Dictionary<int, RateLimiter>();
        private readonly Dictionary<int, PeerSnapshotState> _snapshotStates =
            new Dictionary<int, PeerSnapshotState>();

        // Fragment send scratch: LiteNetLib's NetPeer.Send copies the caller's
        // bytes into its own pooled NetPacket synchronously, so one buffer can
        // be refilled per fragment. The gate serializes senders (the contract
        // is host-thread-only, but the buffer must stay correct if a caller
        // violates it) and spans write+Send so concurrent messages cannot
        // interleave inside the scratch. Sized for the largest fragment this
        // carrier emits: prefix + FragmentPayloadBytes.
        private readonly object _sendGate = new object();
        private readonly byte[] _sendScratch =
            new byte[PeerSnapshotState.PrefixBytes + TransportProtocol.FragmentPayloadBytes];

        /// <summary>
        /// C2 state of one peer. LiteNetLib's Sequenced channel refuses
        /// payloads above a single packet (TooBigPacketException), so C2
        /// snapshots are fragmented at the application layer with the
        /// ADR-009 reassembly bounds; the 8-byte prefix carries
        /// (MessageId, SnapshotSeq, FragmentIndex, FragmentCount) so the
        /// receiver can reassemble and apply the same latest-wins/stale
        /// policy as the own carrier.
        /// </summary>
        private sealed class PeerSnapshotState
        {
            public const int PrefixBytes = 8;

            public readonly FragmentAssembler Assembler = new FragmentAssembler();
            public readonly Dictionary<ushort, ushort> SeqByMessageId =
                new Dictionary<ushort, ushort>();

            // Latest-wins stale scan scratch, reused per delivered snapshot so
            // the receive path never allocates a List. Only touched while
            // holding _peerGate on the LiteNetLib worker thread.
            public readonly List<ushort> StaleIdsScratch = new List<ushort>();
            public bool HasDeliveredSeq;
            public ushort DeliveredSeq;
            public ushort NextMessageId = 1;
            public ushort NextSeq = 1;
        }

        private NetManager _manager;
        private Thread _worker;
        private volatile bool _running;
        private volatile bool _shutdown;
        private int _nextConnectionId = 1;
        private int _clientConnectionId;

        // Impairment configuration is stored even before the manager exists:
        // clients configure their simulation before Connect, which creates the
        // manager, so applying only to a live manager would silently ignore it.
        private bool _simulatePacketLoss;
        private int _simulationPacketLossChance;
        private bool _simulateLatency;
        private int _simulationMinLatencyMs;
        private int _simulationMaxLatencyMs;

        // Per-peer admission reservations (under _peerGate): peers accepted
        // via OnConnectionRequest whose Connected event has not been
        // dispatched yet. Tracking is keyed by the admitted peer itself, so
        // a disconnect releases ONLY that peer's reservation — an anonymous
        // counter would let churn (connect → deny/close → disconnect) shift
        // capacity accounting and transiently overshoot MaxConnections.
        private readonly HashSet<int> _pendingAdmissions = new HashSet<int>();

        /// <summary>Diagnostics: last worker-thread exception (if any).</summary>
        public string LastWorkerError;

        /// <summary>Diagnostics: last LiteNetLib disconnect reason (if any).</summary>
        public string LastDisconnectReason;

        /// <summary>Diagnostics: stale peer callbacks ignored by generation check (peer.Id reuse).</summary>
        public int StalePeerCallbacksIgnored;

        /// <summary>Diagnostics: ConnectToServer calls that got no peer from LiteNetLib.</summary>
        public int ConnectNullPeers;

        /// <summary>Diagnostics: connection requests observed by the listener.</summary>
        public int ConnectionRequestsSeen;

        /// <summary>Diagnostics: NetManager.Start result.</summary>
        public bool ManagerStarted;

        /// <summary>Diagnostics: last socket error reported by LiteNetLib.</summary>
        public string LastNetworkError;

        /// <summary>Diagnostics: last send-path exception (if any).</summary>
        public string LastSendError;

        /// <summary>Diagnostics: manager runtime state summary.</summary>
        public string ManagerInfo =>
            _manager == null
                ? "null"
                : $"running={_manager.IsRunning} ipv6={_manager.IPv6Enabled} port={_manager.LocalPort}";

        private LiteNetLibCarrier(ITransportClock clock, bool isServer)
        {
            _clock = clock;
            _isServer = isServer;
            TransportBufferPool.Warm();
        }

        /// <summary>Creates the server-side carrier (call StartServer/StartServer(port)).</summary>
        public static LiteNetLibCarrier CreateServer(ITransportClock clock) =>
            new LiteNetLibCarrier(clock, true);

        /// <summary>Creates the client-side carrier (call ConnectToServer).</summary>
        public static LiteNetLibCarrier CreateClient(ITransportClock clock) =>
            new LiteNetLibCarrier(clock, false);

        public TransportMetrics Metrics => _metrics;

        public ITransportClock Clock => _clock;

        public int EventQueueDepth
        {
            get { lock (_eventGate) { return _events.Count; } }
        }

        public void StartServer()
        {
            StartServerInternal(0);
        }

        /// <summary>Starts the server on an explicit UDP port (loopback tests).</summary>
        public void StartServer(int port)
        {
            StartServerInternal(port);
        }

        private void StartServerInternal(int port)
        {
            // Idempotent: ServerTransportHost.StartServer() also calls into
            // the carrier; restarting would orphan the bound socket and its
            // worker, silently breaking every connection to the old port.
            if (_manager != null)
            {
                return;
            }

            _manager = new NetManager(this)
            {
                DisconnectTimeout = (int)TransportProtocol.IdleTimeoutMs,
                // Phase 2.5 scope is IPv4 loopback/LAN; with IPv6 enabled
                // LiteNetLib binds a second socket whose ephemeral port can
                // differ from the ipv4 one, making LocalPort ambiguous.
                IPv6Enabled = false
            };
            ApplySimulation(_manager);
            ManagerStarted = _manager.Start(port);
            StartWorker();
        }

        /// <summary>Port the manager is bound to (for loopback tests).</summary>
        public int LocalPort => _manager?.LocalPort ?? 0;

        /// <summary>
        /// Configures hardware-level packet loss and latency simulation on the
        /// underlying LiteNetLib manager. The configuration is retained and
        /// applied to a manager created later (clients configure before
        /// Connect), and it is off by default so production is unaffected.
        /// Requires a LiteNetLib build with SIMULATE_NETWORK defined.
        /// </summary>
        public void ConfigureSimulation(
            bool packetLoss,
            int lossChancePercent,
            bool latency,
            int minLatencyMs,
            int maxLatencyMs)
        {
            _simulatePacketLoss = packetLoss;
            _simulationPacketLossChance = System.Math.Max(0, System.Math.Min(100, lossChancePercent));
            _simulateLatency = latency;
            _simulationMinLatencyMs = System.Math.Max(0, minLatencyMs);
            _simulationMaxLatencyMs = System.Math.Max(_simulationMinLatencyMs, maxLatencyMs);
            ApplySimulation(_manager);
        }

        /// <summary>Whether packet loss simulation is currently active on this carrier.</summary>
        public bool IsSimulatingPacketLoss =>
            _manager != null ? _manager.SimulatePacketLoss : _simulatePacketLoss;

        private void ApplySimulation(NetManager manager)
        {
            if (manager == null)
            {
                return;
            }

            manager.SimulatePacketLoss = _simulatePacketLoss;
            manager.SimulationPacketLossChance = _simulationPacketLossChance;
            manager.SimulateLatency = _simulateLatency;
            manager.SimulationMinLatency = _simulationMinLatencyMs;
            manager.SimulationMaxLatency = _simulationMaxLatencyMs;
        }

        public int ConnectToServer(string host, int port)
        {
            if (_manager == null)
            {
                _manager = new NetManager(this)
                {
                    DisconnectTimeout = (int)TransportProtocol.IdleTimeoutMs,
                    IPv6Enabled = false
                };
                ApplySimulation(_manager);
                ManagerStarted = _manager.Start();
                StartWorker();
            }

            NetPeer peer = null;
            // LiteNetLib may refuse the connect (dead manager, disposed peer)
            // instead of throwing; the endpoint's connect timeout then owns
            // the retry, so the carrier must still hand out a generation id.
            try
            {
                peer = _manager.Connect(host, port, ConnectKey);
            }
            catch (System.Exception)
            {
                peer = null;
            }

            lock (_peerGate)
            {
                _clientConnectionId = _nextConnectionId++;
                if (peer == null)
                {
                    ConnectNullPeers++;
                    _metrics.DroppedMalformed++;
                    return _clientConnectionId;
                }

                // Peer.Id is reused across generations on one NetManager (a
                // client reconnects with Id 0). A leftover generation for the
                // same Id must not coexist with the fresh one — free its
                // per-connection state (fragment assembly) before the reverse
                // map is overwritten below.
                if (_peerToConnection.TryGetValue(peer.Id, out int staleConnection) &&
                    staleConnection != _clientConnectionId &&
                    _connectionToPeer.ContainsKey(staleConnection))
                {
                    if (_snapshotStates.TryGetValue(staleConnection, out var staleState))
                    {
                        staleState.Assembler.Reset();
                        staleState.SeqByMessageId.Clear();
                        _snapshotStates.Remove(staleConnection);
                    }
                    _connectionToPeer.Remove(staleConnection);
                }

                _connectionToPeer[_clientConnectionId] = peer;
                _peerToConnection[peer.Id] = _clientConnectionId;
                _peerLimiters[peer.Id] = new RateLimiter();
            }

            return _clientConnectionId;
        }

        public bool Send(int connectionId, TransportChannel channel, byte[] data, int offset, int length)
        {
            if (_shutdown)
            {
                return false;
            }

            if (length < 0 || length > TransportProtocol.MaxMessageBytes)
            {
                _metrics.DroppedMalformed++;
                return false;
            }

            NetPeer peer;
            lock (_peerGate)
            {
                if (!_connectionToPeer.TryGetValue(connectionId, out peer))
                {
                    return false;
                }
            }

            if (channel == TransportChannel.Snapshot)
            {
                return SendSnapshotFragmented(connectionId, peer, data, offset, length);
            }

            try
            {
                peer.Send(data, offset, length, DeliveryMethod.ReliableOrdered);
            }
            catch (System.Exception)
            {
                // A send failure must surface as a drop counter, never as an
                // exception in the host/simulation tick loop.
                _metrics.DroppedMalformed++;
                return false;
            }

            _metrics.MessagesSent++;
            _metrics.BytesSent += length;
            return true;
        }

        /// <summary>
        /// Application-level C2 fragmentation: LiteNetLib's Sequenced
        /// channel cannot carry payloads above one packet
        /// (TooBigPacketException), and Phase 2.6 snapshots must not be
        /// capped at MTU. Fragments ride Sequenced packets with the
        /// 8-byte snapshot prefix; reassembly/staleness mirrors the own
        /// carrier policy.
        /// </summary>
        private bool SendSnapshotFragmented(
            int connectionId, NetPeer peer, byte[] data, int offset, int length)
        {
            // Chunk size follows the peer's CURRENT MTU (LiteNetLib starts at
            // 1024 and grows via MTU discovery): Sequenced packets above
            // GetMaxSinglePacketSize throw TooBigPacketException, which must
            // never reach the host/simulation tick loop. The upper clamp is
            // the reassembly-side fragment length validation.
            var maxChunk = System.Math.Min(
                peer.GetMaxSinglePacketSize(DeliveryMethod.Sequenced) -
                    PeerSnapshotState.PrefixBytes,
                TransportProtocol.FragmentPayloadBytes);
            if (maxChunk < 64)
            {
                _metrics.DroppedMalformed++;
                return false;
            }

            var fragmentCount = length <= 0 ? 1 : (length + maxChunk - 1) / maxChunk;
            if (fragmentCount > TransportProtocol.MaxFragmentsPerGroup)
            {
                _metrics.DroppedMalformed++;
                return false;
            }

            ushort messageId;
            ushort sequence;
            lock (_peerGate)
            {
                if (!_snapshotStates.TryGetValue(connectionId, out var state))
                {
                    state = new PeerSnapshotState();
                    _snapshotStates[connectionId] = state;
                }

                messageId = state.NextMessageId++;
                sequence = state.NextSeq++;
            }

            lock (_sendGate)
            {
                for (var index = 0; index < fragmentCount; index++)
                {
                    int fragmentOffset;
                    int fragmentLength;
                    if (length == 0)
                    {
                        fragmentOffset = offset;
                        fragmentLength = 0;
                    }
                    else
                    {
                        fragmentOffset = offset + index * maxChunk;
                        fragmentLength = System.Math.Min(maxChunk, length - index * maxChunk);
                    }

                    var packet = _sendScratch;
                    var packetLength = PeerSnapshotState.PrefixBytes + fragmentLength;
                    WriteUInt16(packet, 0, messageId);
                    WriteUInt16(packet, 2, sequence);
                    WriteUInt16(packet, 4, (ushort)index);
                    WriteUInt16(packet, 6, (ushort)fragmentCount);
                    if (fragmentLength > 0)
                    {
                        System.Array.Copy(
                            data,
                            fragmentOffset,
                            packet,
                            PeerSnapshotState.PrefixBytes,
                            fragmentLength);
                    }

                    try
                    {
                        peer.Send(packet, 0, packetLength, DeliveryMethod.Sequenced);
                    }
                    catch (System.Exception ex)
                    {
                        LastSendError = ex.GetType().Name + ": " + ex.Message;
                        _metrics.DroppedMalformed++;
                        return false;
                    }

                    _metrics.BytesSent += packetLength;
                }
            }

            _metrics.MessagesSent++;
            return true;
        }

        private static void WriteUInt16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value & 0xFF);
            buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static ushort ReadUInt16(byte[] buffer, int offset) =>
            (ushort)(buffer[offset] | (buffer[offset + 1] << 8));

        public void CloseConnection(int connectionId, TransportDisconnectReason reason)
        {
            NetPeer peer;
            lock (_peerGate)
            {
                if (!_connectionToPeer.TryGetValue(connectionId, out peer))
                {
                    return;
                }

                // Remove all per-peer state up front: the worker's
                // OnPeerDisconnected then sees an unknown peer and does not
                // double-report; limiter/snapshot/fragment state is freed.
                RemovePeerState(peer.Id, connectionId);
            }

            peer.Disconnect();
            EnqueueEvent(new TransportEvent
            {
                Type = TransportEventType.Disconnected,
                ConnectionId = connectionId,
                Reason = reason
            });
        }

        /// <summary>Live peer mapping count (bounded; drops to 0 on teardown).</summary>
        public int PeerMappingCount
        {
            get { lock (_peerGate) { return _connectionToPeer.Count; } }
        }

        private void RemovePeerState(int peerId, int connectionId)
        {
            _connectionToPeer.Remove(connectionId);
            // Peer.Id is reused across generations: closing a stale
            // generation must not delete the fresh generation's reverse map
            // or limiter (same Id, different connectionId).
            if (_peerToConnection.TryGetValue(peerId, out int mapped) && mapped == connectionId)
            {
                _peerToConnection.Remove(peerId);
                _peerLimiters.Remove(peerId);
            }
            if (_snapshotStates.TryGetValue(connectionId, out var snapshotState))
            {
                // A partial C2 group holds pooled fragment slices. Dropping the
                // state without Reset would orphan them from the pool until the
                // GC collected them, which is exactly the circulation this pool
                // exists to avoid (audit P2-01).
                snapshotState.Assembler.Reset();
                snapshotState.SeqByMessageId.Clear();
                _snapshotStates.Remove(connectionId);
            }
        }

        public void AssignSessionToken(int connectionId, ulong token)
        {
            // LiteNetLib attribution rides on the message-level header
            // validated by the server transport host; no envelope token.
        }

        public void Shutdown(TransportDisconnectReason reason)
        {
            _shutdown = true;
            _running = false;
            _worker?.Join(1000);
            _worker = null;
            _manager?.Stop();
            lock (_eventGate)
            {
                // Queued messages own pooled buffers. Clearing the queue without
                // handing them back breaks the pool's circulation (audit P2-01).
                while (_events.Count > 0)
                {
                    TransportBufferPool.Return(_events.Dequeue().Data);
                }
            }

            lock (_peerGate)
            {
                foreach (var snapshotState in _snapshotStates.Values)
                {
                    snapshotState.Assembler.Reset();
                    snapshotState.SeqByMessageId.Clear();
                }

                _connectionToPeer.Clear();
                _peerToConnection.Clear();
                _peerLimiters.Clear();
                _snapshotStates.Clear();
                _pendingAdmissions.Clear();
            }
        }

        public void Pump(long nowMs)
        {
            // LiteNetLib keeps its own timers; nothing to advance here.
        }

        public void ReturnEventBuffer(byte[] buffer) => TransportBufferPool.Return(buffer);

        public bool TryDequeueEvent(out TransportEvent transportEvent)
        {
            lock (_eventGate)
            {
                if (_events.Count > 0)
                {
                    transportEvent = _events.Dequeue();
                    _metrics.NoteQueueDepth(_events.Count);
                    return true;
                }

                transportEvent = default;
                return false;
            }
        }

        public void Dispose() => Shutdown(TransportDisconnectReason.TransportLost);

        private void StartWorker()
        {
            _running = true;
            _worker = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "GlobalFront.LiteNetLib.Receive"
            };
            _worker.Start();
        }

        private void WorkerLoop()
        {
            while (_running)
            {
                try
                {
                    _manager?.PollEvents();
                }
                catch (System.Exception ex)
                {
                    // Event processing must never crash the worker; malformed
                    // input surfaces through counters only.
                    _metrics.DroppedMalformed++;
                    LastWorkerError = ex.GetType().Name + ": " + ex.Message;
                }

                Thread.Sleep(1);
            }
        }

        // ------------------------------------------------------------------
        // INetEventListener — LiteNetLib worker-thread callbacks. These only
        // enqueue into the bounded queue; no authoritative calls here.
        // ------------------------------------------------------------------

        public void OnPeerConnected(NetPeer peer)
        {
            int connectionId;
            lock (_peerGate)
            {
                if (_peerToConnection.TryGetValue(peer.Id, out connectionId))
                {
                    // Peer.Id is reused across generations (client Id 0).
                    // A lagging connect for a dead instance must not confirm
                    // the fresh generation.
                    if (!_connectionToPeer.TryGetValue(connectionId, out NetPeer current) ||
                        !object.ReferenceEquals(current, peer))
                    {
                        StalePeerCallbacksIgnored++;
                        return;
                    }

                    // Client-side connection confirmed.
                    _pendingAdmissions.Remove(peer.Id);
                }
                else
                {
                    // The accepted peer materializes: its reservation becomes a
                    // real mapping (released per peer, never by bulk counter).
                    _pendingAdmissions.Remove(peer.Id);
                    connectionId = _nextConnectionId++;
                    _connectionToPeer[connectionId] = peer;
                    _peerToConnection[peer.Id] = connectionId;
                    _peerLimiters[peer.Id] = new RateLimiter();
                }
            }

            EnqueueEvent(new TransportEvent
            {
                Type = TransportEventType.Connected,
                ConnectionId = connectionId
            });
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            LastDisconnectReason = disconnectInfo.Reason.ToString();
            int connectionId;
            lock (_peerGate)
            {
                if (!_peerToConnection.TryGetValue(peer.Id, out connectionId))
                {
                    // Admitted but never fully connected (or already
                    // released): free exactly THIS peer's reservation and
                    // nothing else, so churn cannot shift capacity.
                    _pendingAdmissions.Remove(peer.Id);
                    return;
                }

                // Peer.Id is reused across generations on the same NetManager
                // (client reconnects with Id 0). A lagging disconnect for the
                // dead instance must not delete the fresh generation's maps —
                // that turned Accepted into DroppedBadToken and looped forever.
                if (!_connectionToPeer.TryGetValue(connectionId, out NetPeer current) ||
                    !object.ReferenceEquals(current, peer))
                {
                    StalePeerCallbacksIgnored++;
                    return;
                }

                // Free every per-peer record (mappings, limiter, C2
                // reassembly) as part of the disconnect itself.
                RemovePeerState(peer.Id, connectionId);
            }

            // RemoteConnectionClose/DisconnectPeer are the peer's graceful
            // disconnect notice; only timeout/transport loss feeds grace.
            TransportDisconnectReason reason;
            switch (disconnectInfo.Reason)
            {
                case DisconnectReason.Timeout:
                    reason = TransportDisconnectReason.Timeout;
                    break;
                case DisconnectReason.RemoteConnectionClose:
                case DisconnectReason.DisconnectPeerCalled:
                    reason = TransportDisconnectReason.ClientRequested;
                    break;
                default:
                    reason = TransportDisconnectReason.TransportLost;
                    break;
            }
            EnqueueEvent(new TransportEvent
            {
                Type = TransportEventType.Disconnected,
                ConnectionId = connectionId,
                Reason = reason
            });
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            RateLimiter limiter;
            int connectionId;
            lock (_peerGate)
            {
                if (!_peerToConnection.TryGetValue(peer.Id, out connectionId))
                {
                    _metrics.DroppedBadToken++;
                    reader.Recycle();
                    return;
                }

                // Same generation check as the disconnect path: packets
                // from a dead instance with a reused Id are stale.
                if (!_connectionToPeer.TryGetValue(connectionId, out NetPeer current) ||
                    !object.ReferenceEquals(current, peer))
                {
                    _metrics.DroppedBadToken++;
                    StalePeerCallbacksIgnored++;
                    reader.Recycle();
                    return;
                }

                limiter = _peerLimiters[peer.Id];
            }

            if (deliveryMethod == DeliveryMethod.Sequenced)
            {
                // Parse snapshot datagrams in place: the reader's storage is
                // only valid until Recycle(), and the only owned allocation
                // this path makes is the message handed to the event queue
                // (single fragment payload or the fully assembled message).
                var segment = reader.GetRemainingBytesSegment();
                var length = segment.Count;
                try
                {
                    if (!limiter.TryConsume(length, _clock.NowMs))
                    {
                        _metrics.DroppedRateLimited++;
                        return;
                    }

                    _metrics.DatagramsReceived++;
                    _metrics.BytesReceived += length;

                    // M1.2 P2-01: CloseConnection/OnPeerDisconnected drop the peer
                    // maps on the host thread under this same gate. The mapping
                    // check above and the per-peer state creation inside
                    // HandleSnapshotReceive have to be one critical section:
                    // otherwise a fragment that lands during teardown allocates a
                    // PeerSnapshotState that nothing will ever reset, which strands
                    // its pooled fragment slices and the dictionary entry until
                    // Shutdown.
                    lock (_peerGate)
                    {
                        if (!_connectionToPeer.ContainsKey(connectionId))
                        {
                            _metrics.DroppedBadToken++;
                            return;
                        }

                        HandleSnapshotReceive(connectionId, segment.Array, segment.Offset, length);
                    }
                }
                finally
                {
                    reader.Recycle();
                }

                return;
            }

            // The event queue crosses from the receive worker to the host
            // thread, so the reader's storage cannot be retained. Copy into a
            // pooled buffer instead of GetRemainingBytes' fresh array, and hand
            // it back through ReturnEventBuffer once handled; the event's
            // Length carries the logical size.
            var controlSegment = reader.GetRemainingBytesSegment();
            try
            {
                HandleControlReceive(
                    connectionId,
                    limiter,
                    controlSegment.Array,
                    controlSegment.Offset,
                    controlSegment.Count);
            }
            finally
            {
                reader.Recycle();
            }
        }

        /// <summary>
        /// Owns the control-packet copy: rents the pooled buffer, copies the
        /// reader's storage into it, and either queues it or returns it to the
        /// pool when the limiter rejects the packet. Every early exit here is a
        /// terminal branch that must hand the buffer back (audit P2-01).
        /// </summary>
        private void HandleControlReceive(
            int connectionId,
            RateLimiter limiter,
            byte[] source,
            int offset,
            int length)
        {
            var bytes = TransportBufferPool.Rent(length);
            if (length > 0)
            {
                System.Buffer.BlockCopy(source, offset, bytes, 0, length);
            }

            if (!limiter.TryConsume(length, _clock.NowMs))
            {
                _metrics.DroppedRateLimited++;
                TransportBufferPool.Return(bytes);
                return;
            }

            _metrics.DatagramsReceived++;
            _metrics.BytesReceived += length;

            EnqueueEvent(new TransportEvent
            {
                Type = TransportEventType.Message,
                ConnectionId = connectionId,
                Channel = TransportChannel.Control,
                Data = bytes,
                Length = length
            });
        }

        /// <summary>
        /// Reassembles application-fragmented C2 snapshots with the same
        /// latest-wins/stale policy as the own carrier; only a fully
        /// reassembled logical snapshot is delivered upward (one message,
        /// however many fragments it took). <paramref name="data"/> is the
        /// reader's pooled storage and must not be retained: ownership ends
        /// at the event queue, which receives an owned buffered copy.
        /// </summary>
        private void HandleSnapshotReceive(int connectionId, byte[] data, int offset, int length)
        {
            PeerSnapshotState state;
            lock (_peerGate)
            {
                if (!_snapshotStates.TryGetValue(connectionId, out state))
                {
                    state = new PeerSnapshotState();
                    _snapshotStates[connectionId] = state;
                }
            }

            if (length < PeerSnapshotState.PrefixBytes)
            {
                _metrics.DroppedMalformed++;
                return;
            }

            var messageId = ReadUInt16(data, offset);
            var sequence = ReadUInt16(data, offset + 2);
            var fragmentIndex = ReadUInt16(data, offset + 4);
            var fragmentCount = ReadUInt16(data, offset + 6);
            if (fragmentCount == 0 ||
                fragmentCount > TransportProtocol.MaxFragmentsPerGroup ||
                fragmentIndex >= fragmentCount)
            {
                _metrics.DroppedMalformed++;
                return;
            }

            var payloadOffset = offset + PeerSnapshotState.PrefixBytes;
            var payloadLength = length - PeerSnapshotState.PrefixBytes;

            byte[] message = null;
            var messageLength = 0;
            lock (_peerGate)
            {
                // Hard stale-drop: a strictly newer snapshot was already
                // delivered; late fragments of an older one must not
                // reassemble after it (latest-wins).
                if (state.HasDeliveredSeq &&
                    SerialArithmetic.Diff(sequence, state.DeliveredSeq) < 0)
                {
                    _metrics.DroppedStaleSnapshot++;
                    return;
                }

                if (fragmentCount == 1)
                {
                    // TransportEvent.Data is owned by the consumer after
                    // TryDequeueEvent, so the payload must be an owned copy.
                    // The pool keeps the buffer in circulation instead of
                    // allocating per snapshot; the event's Length is the
                    // logical payload size, which may be smaller than the
                    // rented bucket.
                    message = TransportBufferPool.Rent(payloadLength);
                    messageLength = payloadLength;
                    System.Array.Copy(data, payloadOffset, message, 0, payloadLength);
                }
                else
                {
                    // Bound the tracked-group map: unique incomplete
                    // messageIds must not grow it without limit. Evict the
                    // oldest (lowest sequence) group before admitting a new
                    // one, and discard its partial assembly with it.
                    if (!state.SeqByMessageId.ContainsKey(messageId) &&
                        state.SeqByMessageId.Count >= TransportProtocol.MaxFragmentGroups)
                    {
                        EvictOldestFragmentGroup(state);
                    }

                    state.SeqByMessageId[messageId] = sequence;
                    message = state.Assembler.AddFragmentPooled(
                        messageId,
                        fragmentIndex,
                        fragmentCount,
                        data,
                        payloadOffset,
                        payloadLength,
                        _clock.NowMs,
                        out messageLength);
                    if (message != null)
                    {
                        state.SeqByMessageId.Remove(messageId);
                    }
                }

                if (message != null)
                {
                    if (!state.HasDeliveredSeq ||
                        SerialArithmetic.Diff(sequence, state.DeliveredSeq) > 0)
                    {
                        state.DeliveredSeq = sequence;
                    }

                    state.HasDeliveredSeq = true;

                    // Latest-wins memory policy: with this snapshot
                    // delivered, older incomplete groups are stale and are
                    // discarded safely (collect first — no mutation while
                    // iterating). The scratch list is per peer and reused.
                    var staleIds = state.StaleIdsScratch;
                    staleIds.Clear();
                    foreach (var pair in state.SeqByMessageId)
                    {
                        if (SerialArithmetic.Diff(pair.Value, sequence) < 0)
                        {
                            staleIds.Add(pair.Key);
                        }
                    }

                    for (var index = 0; index < staleIds.Count; index++)
                    {
                        state.Assembler.DiscardGroup(staleIds[index]);
                        state.SeqByMessageId.Remove(staleIds[index]);
                        _metrics.DroppedStaleSnapshot++;
                    }

                    staleIds.Clear();
                }
            }

            if (message != null)
            {
                _metrics.MessagesReceived++;
                EnqueueEvent(new TransportEvent
                {
                    Type = TransportEventType.Message,
                    ConnectionId = connectionId,
                    Channel = TransportChannel.Snapshot,
                    Data = message,
                    Length = messageLength
                });
            }
        }

        /// <summary>
        /// Drops the tracked incomplete group with the lowest snapshot
        /// sequence (serial arithmetic) so a new messageId can take its
        /// place. Must be called while holding <c>_peerGate</c>.
        /// </summary>
        private void EvictOldestFragmentGroup(PeerSnapshotState state)
        {
            var found = false;
            ushort oldestMessageId = 0;
            ushort oldestSequence = 0;
            foreach (var pair in state.SeqByMessageId)
            {
                if (!found || SerialArithmetic.Diff(pair.Value, oldestSequence) < 0)
                {
                    found = true;
                    oldestMessageId = pair.Key;
                    oldestSequence = pair.Value;
                }
            }

            if (!found)
            {
                return;
            }

            state.Assembler.DiscardGroup(oldestMessageId);
            state.SeqByMessageId.Remove(oldestMessageId);
            _metrics.DroppedStaleSnapshot++;
        }

        public void OnNetworkError(System.Net.IPEndPoint endPoint, SocketError socketError)
        {
            LastNetworkError = endPoint + ": " + socketError;
            _metrics.DroppedMalformed++;
        }

        public void OnNetworkReceiveUnconnected(
            System.Net.IPEndPoint remoteEndPoint,
            NetPacketReader reader,
            UnconnectedMessageType messageType)
        {
            reader.Recycle();
            _metrics.DroppedMalformed++;
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            // Latency is tracked by LiteNetLib internally; not consumed.
        }

        public void OnConnectionRequest(ConnectionRequest request)
        {
            ConnectionRequestsSeen++;
            if (!_isServer || _shutdown)
            {
                request.Reject();
                return;
            }

            // Carrier-level admission control (same baseline as
            // OwnDatagramCarrier): the connection table is bounded by
            // MaxConnections; a request beyond the cap is rejected BEFORE
            // any per-peer state exists. The accepted peer's reservation is
            // tracked per peer until it materializes in OnPeerConnected.
            // Session attribution still happens at the message layer;
            // authentication stays deferred (ADR-009).
            lock (_peerGate)
            {
                if (_connectionToPeer.Count + _pendingAdmissions.Count >=
                    TransportProtocol.MaxConnections)
                {
                    _metrics.DroppedConnectionLimit++;
                    request.Reject();
                    return;
                }

                var peer = request.Accept();
                if (peer != null)
                {
                    _pendingAdmissions.Add(peer.Id);
                }
            }
        }

        private void EnqueueEvent(TransportEvent transportEvent)
        {
            lock (_eventGate)
            {
                if (_events.Count >= TransportProtocol.MaxQueuedReceiveEvents)
                {
                    // A dropped Disconnected event leaks the host-side
                    // binding forever, so control events are never shed by
                    // data-queue pressure (their count is bounded by
                    // MaxConnections).
                    if (transportEvent.Type == TransportEventType.Disconnected ||
                        transportEvent.Type == TransportEventType.Connected)
                    {
                        _events.Enqueue(transportEvent);
                        _metrics.NoteQueueDepth(_events.Count);
                        return;
                    }

                    _metrics.DroppedQueueOverflow++;

                    // The dropped event owns a pooled buffer: a message shed by
                    // queue pressure still has to go back to the pool (P2-01).
                    // Control events (Connected/Disconnected) have no payload,
                    // and Return(null) is a no-op.
                    TransportBufferPool.Return(transportEvent.Data);
                    return;
                }

                _events.Enqueue(transportEvent);
                _metrics.NoteQueueDepth(_events.Count);
            }
        }
    }
}
