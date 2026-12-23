using System;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Snapshot;
using GlobalFront.Server.Transport;

namespace GlobalFront.Client.Replication
{
    /// <summary>
    /// Kind of the feedback record the bridge sends on C0. Maps onto the
    /// transport message types <see cref="TransportMessageType.SnapshotAck"/>
    /// and <see cref="TransportMessageType.ReplicationRequest"/>.
    /// </summary>
    public enum ReplicationFeedbackKind : byte
    {
        Ack = 1,
        Request = 2
    }

    /// <summary>
    /// Uplink seam between the replication bridge and the transport endpoint
    /// (Phase 2.6, step 2.6.4). Production wraps
    /// <see cref="ClientTransportEndpoint"/>; tests substitute a
    /// non-allocating fake so the hot path can be proven zero-GC.
    /// </summary>
    public interface IReplicationUplink
    {
        /// <summary>
        /// Queues one encoded feedback record for delivery on the reliable
        /// control channel. The payload buffer is caller-owned and reused.
        /// </summary>
        bool TrySendFeedback(ReplicationFeedbackKind kind, byte[] payload, int length);

        /// <summary>
        /// Raised for every C2 snapshot payload with its envelope tick. The
        /// buffer may be a transport-owned reusable slot: only the
        /// <paramref name="length"/>-prefixed bytes are the payload, and the
        /// content is only guaranteed for the duration of the handler call.
        /// </summary>
        event Action<ulong, byte[], int> SnapshotPayloadReceived;
    }

    /// <summary>Production uplink over the client transport endpoint.</summary>
    public sealed class ClientTransportUplink : IReplicationUplink
    {
        private readonly ClientTransportEndpoint _endpoint;
        private readonly Action<ulong, byte[], int> _onSnapshot;

        public ClientTransportUplink(ClientTransportEndpoint endpoint)
        {
            _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _onSnapshot = OnSnapshot;
            _endpoint.SnapshotReceived += _onSnapshot;
        }

        public event Action<ulong, byte[], int> SnapshotPayloadReceived;

        public bool TrySendFeedback(ReplicationFeedbackKind kind, byte[] payload, int length)
        {
            var type = kind == ReplicationFeedbackKind.Ack
                ? TransportMessageType.SnapshotAck
                : TransportMessageType.ReplicationRequest;
            return _endpoint.TrySendReplicationFeedback(type, payload, length);
        }

        private void OnSnapshot(ulong tick, byte[] buffer, int length) =>
            SnapshotPayloadReceived?.Invoke(tick, buffer, length);
    }

    /// <summary>
    /// Protocol-significant configuration of the client replication bridge
    /// (Phase 2.6, step 2.6.4). Decode sinks must never be smaller than the
    /// sender's budgets: a legal single-part delta never exceeds the 8 KB
    /// payload bound, and slices must fit the slice budget the server uses.
    /// </summary>
    public readonly struct ClientTransportReplicationBridgeConfig
        : IEquatable<ClientTransportReplicationBridgeConfig>
    {
        public const int DefaultMaxKeyframeUnits = ClientReplicationWorld.DefaultCapacity;
        public const int DefaultMaxParts = 256;

        /// <summary>
        /// Mirrors the server's slice budget
        /// (<see cref="ServerReplicationEmitterConfig.DefaultMaxSlicePayloadBytes"/>):
        /// both sides scale with the Step 5.5.2 42-byte ADD record so the
        /// 400-unit baseline stays a single part.
        /// </summary>
        public const int DefaultMaxSlicePayloadBytes = 17408;

        // Must match the server's merged-delta capacities: a legal establishing
        // delta can declare up to ServerReplicationEmitterConfig.DefaultAddCapacity
        // ADDs and DefaultRemoveCapacity REMOVEs, and a smaller sink turns that
        // packet into a decode failure (audit N-03).
        public const int DefaultAddSink = 512;
        public const int DefaultUpdateSink = 4096;
        public const int DefaultRemoveSink = 512;

        public ClientTransportReplicationBridgeConfig(
            int maxKeyframeUnits,
            int maxParts,
            int maxSlicePayloadBytes,
            int addSink,
            int updateSink,
            int removeSink)
        {
            if (maxKeyframeUnits < 1 || maxParts < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(maxKeyframeUnits));
            }

            if (maxSlicePayloadBytes < KeyframeSliceCodec.HeaderSizeBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(maxSlicePayloadBytes));
            }

            if (addSink < 1 || updateSink < 1 || removeSink < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(addSink));
            }

            MaxKeyframeUnits = maxKeyframeUnits;
            MaxParts = maxParts;
            MaxSlicePayloadBytes = maxSlicePayloadBytes;
            AddSink = addSink;
            UpdateSink = updateSink;
            RemoveSink = removeSink;
        }

        /// <summary>Largest keyframe the assembly buffer can hold.</summary>
        public int MaxKeyframeUnits { get; }

        /// <summary>Largest part count the assembly tracker can address.</summary>
        public int MaxParts { get; }

        /// <summary>Slice payload budget the decoder accepts (must be ≥ the sender's).</summary>
        public int MaxSlicePayloadBytes { get; }

        public int AddSink { get; }

        public int UpdateSink { get; }

        public int RemoveSink { get; }

        public static ClientTransportReplicationBridgeConfig Default =>
            new ClientTransportReplicationBridgeConfig(
                DefaultMaxKeyframeUnits,
                DefaultMaxParts,
                DefaultMaxSlicePayloadBytes,
                DefaultAddSink,
                DefaultUpdateSink,
                DefaultRemoveSink);

        public bool Equals(ClientTransportReplicationBridgeConfig other) =>
            MaxKeyframeUnits == other.MaxKeyframeUnits &&
            MaxParts == other.MaxParts &&
            MaxSlicePayloadBytes == other.MaxSlicePayloadBytes &&
            AddSink == other.AddSink &&
            UpdateSink == other.UpdateSink &&
            RemoveSink == other.RemoveSink;

        public override bool Equals(object obj) =>
            obj is ClientTransportReplicationBridgeConfig other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            MaxKeyframeUnits, MaxParts, MaxSlicePayloadBytes, AddSink, UpdateSink, RemoveSink);
    }

    /// <summary>
    /// Client-side network bridge of the replication stream (Phase 2.6, step
    /// 2.6.4, ADR-010): the missing link between the transport endpoint and
    /// the <see cref="ClientReplicationReceiver"/>.
    ///
    /// Inbound (C2 payloads surfaced by the endpoint): the first payload byte
    /// classifies the packet — a keyframe slice (0x02) is assembled with its
    /// <c>(KeyframeSeq, PartIndex)</c> peers into the full unit set and then
    /// handed to <see cref="ClientReplicationReceiver.ReceiveKeyframe"/>, a
    /// delta packet (0x03) is decoded into preallocated sinks and handed to
    /// <see cref="ClientReplicationReceiver.ReceiveDelta"/> with the keyframe
    /// generation the delta header carries (<c>KeyframeRef</c> — since the
    /// 2.6.4 wire revision the reference travels on the wire, so the guard
    /// sees exactly the generation the sender used), and the legacy full
    /// snapshot (0x01) is ignored.
    ///
    /// Outbound (C0): every pump drains the receiver's cadence-gated
    /// acknowledgement into a 34-byte <see cref="SnapshotAck"/> record and the
    /// FSM's repair schedule into wire requests
    /// (<see cref="ReplicationRequestWire"/>), keeping the uplink at 34 B ×
    /// 10 Hz plus rare requests.
    ///
    /// Timing is injected as a monotonic <c>nowMs</c> per pump, exactly like
    /// <c>ClientTransportEndpoint.Pump(long)</c>; payloads dispatched between
    /// pumps are stamped with the last pumped time. Zero-GC: all buffers are
    /// preallocated, assembly state lives in fixed arrays, and only the
    /// transport carrier itself (outside this layer) allocates per datagram.
    /// </summary>
    public sealed class ClientTransportReplicationBridge
    {
        /// <summary>
        /// How long one keyframe generation may stay incomplete before its
        /// partial assembly is discarded. A lost slice would otherwise pin the
        /// assembly state forever; aging it out lets the next keyframe (the
        /// FSM's re-baseline answer) start from a clean slate. At 20 Hz a full
        /// 1024-unit keyframe is one 16 KB burst seed plus two slices paced at
        /// 2 KB/tick, completing in ~650 ms from a full token bucket and
        /// ~1.05 s from a drained one: the window leaves margin for jitter
        /// without ever cutting a healthy transfer.
        /// </summary>
        public const long AssemblyTimeoutMs = 1500;

        private IReplicationUplink _uplink;
        private readonly ClientReplicationReceiver _receiver;
        private readonly ClientTransportReplicationBridgeConfig _config;
        private readonly DeltaAddRecord[] _addSink;
        private readonly DeltaUpdateRecord[] _updateSink;
        private readonly DeltaRemoveRecord[] _removeSink;
        private readonly DeltaAddRecord[] _sliceScratch;

        /// <summary>Staging in arrival order; parts are shuffled into place at completion.</summary>
        private readonly DeltaAddRecord[] _assemblyUnits;

        /// <summary>Final buffer: records in strict ascending PartIndex order.</summary>
        private readonly DeltaAddRecord[] _keyframeUnits;

        private readonly int[] _partOffsets;
        private readonly int[] _partLengths;
        private readonly bool[] _receivedParts;
        private readonly byte[] _ackBuffer = new byte[SnapshotAckCodec.SizeBytes];
        private readonly byte[] _requestBuffer = new byte[ReplicationRequestCodec.SizeBytes];

        private long _lastPumpMs;
        private bool _assemblyActive;
        private long _assemblyStartedMs;
        private ushort _assemblySeq;
        private ulong _assemblyTick;
        private int _assemblyPartCount;
        private int _assemblyReceivedCount;
        private int _assemblyUnitCount;
        private ushort _assembledKeyframeSeq;

        // Diagnostics.
        private int _assembledKeyframeCount;
        private int _assembledSliceCount;
        private int _droppedStaleSliceCount;
        private int _droppedDuplicateSliceCount;
        private int _malformedPayloadCount;
        private long _bufferTooSmallCount;
        private int _ignoredLegacySnapshotCount;
        private int _forwardedDeltaCount;
        private int _multipartDeltaCount;
        private int _sentAckCount;
        private int _sentRequestCount;
        private int _assemblyTimeoutCount;

        // M2 remediation (P1-03): the owner's private economy digest (opcode
        // 15). The payload and its digest entries live in preallocated
        // storage — the channel arrives at 1 Hz and drives HUD display only,
        // never simulation.
        private readonly PlayerQueueDigestEntry[] _playerStateDigest =
            new PlayerQueueDigestEntry[PlayerStateSyncCodec.MaxQueueDigestEntries];
        private readonly PlayerConstructionDigestEntry[] _playerStateConstructions =
            new PlayerConstructionDigestEntry[PlayerStateSyncCodec.MaxConstructionEntries];
        private readonly PlayerQueueDigestEntry[] _playerStateScratchDigest =
            new PlayerQueueDigestEntry[PlayerStateSyncCodec.MaxQueueDigestEntries];
        private readonly PlayerConstructionDigestEntry[] _playerStateScratchConstructions =
            new PlayerConstructionDigestEntry[PlayerStateSyncCodec.MaxConstructionEntries];
        private PlayerStateSyncPayload _latestPlayerState;
        private int _latestPlayerStateDigestCount;
        private int _latestPlayerStateConstructionCount;
        private bool _hasPlayerState;
        private SessionId _playerStateSession;
        private int _playerStateSyncCount;
        private int _playerStateSyncRejectedCount;
        private int _playerStateSessionResetCount;

        // Audit subpackage 3B-2: public authoritative depletion state of the
        // fixed starting supply docks (opcode 16). Never carries owner-private
        // data; cleared at every session boundary with the private snapshot.
        private SupplyDockStatePayload _latestSupplyDockState;
        private bool _hasSupplyDockState;
        private SessionId _supplyDockSession;
        private int _supplyDockStateCount;
        private int _supplyDockStateRejectedCount;

        public ClientTransportReplicationBridge(IReplicationUplink uplink, ClientReplicationReceiver receiver)
            : this(uplink, receiver, ClientTransportReplicationBridgeConfig.Default)
        {
        }

        public ClientTransportReplicationBridge(
            IReplicationUplink uplink,
            ClientReplicationReceiver receiver,
            in ClientTransportReplicationBridgeConfig config)
        {
            _receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));
            _config = config;

            _addSink = new DeltaAddRecord[config.AddSink];
            _updateSink = new DeltaUpdateRecord[config.UpdateSink];
            _removeSink = new DeltaRemoveRecord[config.RemoveSink];
            _sliceScratch = new DeltaAddRecord[Math.Max(1,
                KeyframeSliceCodec.MaxRecordsForSliceBudget(config.MaxSlicePayloadBytes))];
            _assemblyUnits = new DeltaAddRecord[config.MaxKeyframeUnits];
            _keyframeUnits = new DeltaAddRecord[config.MaxKeyframeUnits];
            _partOffsets = new int[config.MaxParts];
            _partLengths = new int[config.MaxParts];
            _receivedParts = new bool[config.MaxParts];

            BindUplink(uplink);
        }

        /// <summary>
        /// Rebinds the bridge to a new transport uplink (e.g. after a carrier reconnect).
        /// Safely unwires from previous uplink and wires snapshot events to the new one.
        /// </summary>
        public void BindUplink(IReplicationUplink uplink)
        {
            if (_uplink != null)
            {
                _uplink.SnapshotPayloadReceived -= OnSnapshotPayload;
            }
            _uplink = uplink ?? throw new ArgumentNullException(nameof(uplink));
            _uplink.SnapshotPayloadReceived += OnSnapshotPayload;
        }

        public ClientReplicationReceiver Receiver => _receiver;

        public ClientTransportReplicationBridgeConfig Config => _config;

        /// <summary>
        /// Keyframe generation of the last assembled baseline; gates the
        /// staleness of a completed slice assembly. Delta forwarding no longer
        /// uses it — the generation rides the delta header's
        /// <c>KeyframeRef</c> (audit P1-1).
        /// </summary>
        public ushort AssembledKeyframeSeq => _assembledKeyframeSeq;

        public int AssembledKeyframeCount => _assembledKeyframeCount;
        public int AssembledSliceCount => _assembledSliceCount;
        public int DroppedStaleSliceCount => _droppedStaleSliceCount;
        public int DroppedDuplicateSliceCount => _droppedDuplicateSliceCount;
        public int MalformedPayloadCount => _malformedPayloadCount;

        /// <summary>
        /// Deltas the local decode sinks could not hold. Counted apart from
        /// <see cref="MalformedPayloadCount"/>: an undersized sink is a local
        /// capacity shortfall, not a corrupt packet (audit N-03).
        /// </summary>
        public long BufferTooSmallCount => _bufferTooSmallCount;
        public int IgnoredLegacySnapshotCount => _ignoredLegacySnapshotCount;
        public int ForwardedDeltaCount => _forwardedDeltaCount;
        public int MultipartDeltaCount => _multipartDeltaCount;
        public int SentAckCount => _sentAckCount;
        public int SentRequestCount => _sentRequestCount;

        /// <summary>Incomplete assemblies discarded after <see cref="AssemblyTimeoutMs"/>.</summary>
        public int AssemblyTimeoutCount => _assemblyTimeoutCount;

        /// <summary>Accepted PlayerStateSync messages (M2 remediation P1-03).</summary>
        public int PlayerStateSyncCount => _playerStateSyncCount;

        /// <summary>PlayerStateSync messages refused by the local shape check.</summary>
        public int PlayerStateSyncRejectedCount => _playerStateSyncRejectedCount;

        /// <summary>Session-boundary resets of the stored private state.</summary>
        public int PlayerStateSessionResetCount => _playerStateSessionResetCount;

        /// <summary>Accepted SupplyDockState broadcasts (audit subpackage 3B-2).</summary>
        public int SupplyDockStateCount => _supplyDockStateCount;

        /// <summary>SupplyDockState broadcasts refused by the local shape check.</summary>
        public int SupplyDockStateRejectedCount => _supplyDockStateRejectedCount;

        /// <summary>True once a valid SupplyDockState arrived for this session.</summary>
        public bool HasSupplyDockState => _hasSupplyDockState;

        /// <summary>
        /// Authoritative depletion query for stable dock index. Returns false
        /// while the state is unknown (before the first broadcast, after a
        /// session reset, or for an index outside the reported count), so the
        /// presentation never claims a dock is depleted or full without
        /// authoritative confirmation.
        /// </summary>
        public bool TryGetSupplyDockDepleted(int dockIndex, out bool depleted)
        {
            depleted = false;
            if (!_hasSupplyDockState ||
                dockIndex < 0 ||
                dockIndex >= _latestSupplyDockState.DockCount)
            {
                return false;
            }

            depleted = _latestSupplyDockState.IsDepleted(dockIndex);
            return true;
        }

        /// <summary>
        /// Audit subpackage 3B-2: stores a validated public supply-dock
        /// depletion broadcast. Never touches the owner's private digest and
        /// never crosses sessions: a stale-session or malformed packet is
        /// refused and counted instead of overwriting displayed state.
        /// </summary>
        public void HandleSupplyDockState(
            ClientTransportEndpoint source,
            SupplyDockStatePayload payload)
        {
            if (source == null || !payload.IsValid)
            {
                _supplyDockStateRejectedCount++;
                return;
            }

            if (source.State != ClientTransportState.Idle &&
                source.State != ClientTransportState.Established)
            {
                _supplyDockStateRejectedCount++;
                return;
            }

            if (_hasSupplyDockState && source.Session != _supplyDockSession)
            {
                _supplyDockStateRejectedCount++;
                return;
            }

            _latestSupplyDockState = payload;
            _supplyDockSession = source.Session;
            _hasSupplyDockState = true;
            _supplyDockStateCount++;
        }

        /// <summary>True once a valid v2 snapshot has been accepted for the current session.</summary>
        public bool HasPlayerState => _hasPlayerState;

        /// <summary>Tick of the latest accepted snapshot, or 0 when none is held.</summary>
        public ulong PlayerStateTick => _hasPlayerState ? _latestPlayerState.Tick : 0UL;

        /// <summary>Owner of the latest accepted snapshot, or an invalid id.</summary>
        public PlayerId PlayerStatePlayer => _hasPlayerState ? _latestPlayerState.Player : default;

        /// <summary>
        /// M2 remediation (P1-03) + audit subpackage 3A: stores the latest
        /// owner-only state snapshot (opcode 15 v2). One update replaces the
        /// previous construction list entirely (including an empty list) and
        /// applies atomically: every structural/ownership/freshness check runs
        /// before the first destination write, so a refused packet leaves the
        /// previous state untouched. Entry 0 is the queue digest head.
        /// </summary>
        public void HandlePlayerStateSync(
            ClientTransportEndpoint source,
            PlayerStateSyncPayload payload,
            int digestCount,
            int constructionCount)
        {
            if (source == null ||
                digestCount < 0 ||
                digestCount > PlayerStateSyncCodec.MaxQueueDigestEntries ||
                constructionCount < 0 ||
                constructionCount > PlayerStateSyncCodec.MaxConstructionEntries)
            {
                _playerStateSyncRejectedCount++;
                return;
            }

            if (!payload.Player.IsValid || payload.Version != PlayerStateSyncCodec.Version)
            {
                _playerStateSyncRejectedCount++;
                return;
            }

            // Messages only apply to an idle (direct-test) or established
            // endpoint; an in-flight reconnect must not surface old-session
            // data. On an established endpoint the owner must match the
            // session's assigned player.
            if (source.State != ClientTransportState.Idle &&
                source.State != ClientTransportState.Established)
            {
                _playerStateSyncRejectedCount++;
                return;
            }

            if (source.State == ClientTransportState.Established &&
                source.Player != payload.Player)
            {
                _playerStateSyncRejectedCount++;
                return;
            }

            if (_hasPlayerState)
            {
                if (source.Session != _playerStateSession)
                {
                    _playerStateSyncRejectedCount++;
                    return;
                }

                if (payload.Tick < _latestPlayerState.Tick ||
                    (payload.Tick == 0 && _latestPlayerState.Tick > 0))
                {
                    _playerStateSyncRejectedCount++;
                    return;
                }
            }

            for (var index = 0; index < digestCount; index++)
            {
                _playerStateScratchDigest[index] = source.GetPlayerStateSyncDigest(index);
            }

            for (var index = 0; index < constructionCount; index++)
            {
                _playerStateScratchConstructions[index] = source.GetPlayerStateSyncConstruction(index);
            }

            if (PlayerStateSyncCodec.ValidateSnapshot(
                    _playerStateScratchDigest.AsSpan(0, digestCount),
                    _playerStateScratchConstructions.AsSpan(0, constructionCount)) !=
                PlayerStateSyncError.None)
            {
                _playerStateSyncRejectedCount++;
                return;
            }

            Array.Copy(_playerStateScratchDigest, _playerStateDigest, digestCount);
            Array.Copy(_playerStateScratchConstructions, _playerStateConstructions, constructionCount);
            _latestPlayerState = payload;
            _latestPlayerStateDigestCount = digestCount;
            _latestPlayerStateConstructionCount = constructionCount;
            _playerStateSession = source.Session;
            _hasPlayerState = true;
            _playerStateSyncCount++;
        }

        /// <summary>Compatibility overload for queue-only direct callers.</summary>
        public void HandlePlayerStateSync(
            ClientTransportEndpoint source,
            PlayerStateSyncPayload payload,
            int digestCount)
        {
            HandlePlayerStateSync(source, payload, digestCount, 0);
        }

        /// <summary>
        /// Clears the stored private state at a session boundary (disconnect,
        /// reconnect/resync, player or match change). After this call the next
        /// snapshot is accepted from scratch and can never be masked by old
        /// data, even at the same paused tick.
        /// </summary>
        public void ClearPlayerState()
        {
            _hasPlayerState = false;
            _latestPlayerState = default;
            _latestPlayerStateDigestCount = 0;
            _latestPlayerStateConstructionCount = 0;
            _playerStateSession = default;
            _playerStateSessionResetCount++;

            _latestSupplyDockState = default;
            _hasSupplyDockState = false;
            _supplyDockSession = default;
        }

        /// <summary>
        /// M2 remediation (P1-03): the latest private economy digest — credits,
        /// power grid and production queue heads — plus its digest entry count.
        /// Returns false before the first PlayerStateSync arrives.
        /// </summary>
        public bool TryGetLatestPlayerState(out PlayerStateSyncPayload payload, out int digestCount)
        {
            payload = _latestPlayerState;
            digestCount = _latestPlayerStateDigestCount;
            return _hasPlayerState;
        }

        /// <summary>Latest private snapshot plus both section counts.</summary>
        public bool TryGetLatestPlayerState(
            out PlayerStateSyncPayload payload,
            out int digestCount,
            out int constructionCount)
        {
            payload = _latestPlayerState;
            digestCount = _latestPlayerStateDigestCount;
            constructionCount = _latestPlayerStateConstructionCount;
            return _hasPlayerState;
        }

        /// <summary>
        /// M2 remediation (P1-03): digest entry <paramref name="index"/> of the
        /// latest PlayerStateSync (see <see cref="TryGetLatestPlayerState"/>).
        /// </summary>
        public PlayerQueueDigestEntry GetPlayerStateDigest(int index) =>
            _playerStateDigest[index];

        /// <summary>Construction entry <paramref name="index"/> of the latest v2 snapshot.</summary>
        public PlayerConstructionDigestEntry GetPlayerStateConstruction(int index) =>
            _playerStateConstructions[index];

        /// <summary>
        /// Drives the receiver's repair schedule and drains its feedback:
        /// call once per pump with the transport clock value.
        /// </summary>
        public void Pump(long nowMs)
        {
            _lastPumpMs = nowMs;
            AgeAssembly(nowMs);
            _receiver.Update(nowMs);

            while (_receiver.TryTakeAck(nowMs, out var ack))
            {
                if (SnapshotAckCodec.TryEncode(ack, _ackBuffer, out var written) ==
                    SnapshotAckCodecResult.Ok &&
                    _uplink.TrySendFeedback(ReplicationFeedbackKind.Ack, _ackBuffer, written))
                {
                    _sentAckCount++;
                }
            }

            while (_receiver.TryTakeRequest(out var request))
            {
                var kind = request.Kind == ReplicationRequestKind.SnapshotRequest
                    ? ReplicationRequestWireKind.SnapshotRequest
                    : ReplicationRequestWireKind.DeltaResume;
                var wire = new ReplicationRequestWire(
                    kind,
                    (byte)Math.Min(request.Attempt, byte.MaxValue),
                    request.LastAppliedTick,
                    request.BaseKeyframeTick,
                    request.KeyframeTick);
                if (ReplicationRequestCodec.TryEncode(wire, _requestBuffer, out var written) ==
                    ReplicationRequestCodecResult.Ok &&
                    _uplink.TrySendFeedback(ReplicationFeedbackKind.Request, _requestBuffer, written))
                {
                    _sentRequestCount++;
                }
            }
        }

        /// <summary>
        /// Feeds one C2 snapshot payload to the replication pipeline. Also the
        /// direct entry point for tests; the transport path goes through
        /// <see cref="IReplicationUplink.SnapshotPayloadReceived"/>, which
        /// stamps <see cref="Pump"/>'s time.
        /// </summary>
        public void HandleSnapshotPayload(ulong envelopeTick, byte[] payload, int length, long nowMs)
        {
            if (payload == null || length < 1 || length > payload.Length)
            {
                _malformedPayloadCount++;
                return;
            }

            switch (payload[0])
            {
                case KeyframeSliceCodec.MessageType:
                    HandleKeyframeSlice(payload, length, nowMs);
                    return;
                case DeltaSnapshotProtocol.MessageTypeDelta:
                    HandleDelta(payload, length, nowMs);
                    return;
                default:
                    // Legacy full snapshots (0x01) and everything unknown are
                    // not part of the 2.6 stream.
                    _ignoredLegacySnapshotCount++;
                    return;
            }
        }

        private void OnSnapshotPayload(ulong envelopeTick, byte[] buffer, int length) =>
            HandleSnapshotPayload(envelopeTick, buffer, length, _lastPumpMs);

        // ------------------------------------------------------------------
        // Delta path
        // ------------------------------------------------------------------

        private void HandleDelta(byte[] payload, int length, long nowMs)
        {
            var result = DeltaSnapshotWireCodec.TryDecode(
                payload.AsSpan(0, length),
                out var header,
                _addSink,
                _updateSink,
                _removeSink);
            if (result != DeltaCodecResult.Ok)
            {
                if (result == DeltaCodecResult.BufferTooSmall)
                {
                    _bufferTooSmallCount++;
                }
                else
                {
                    _malformedPayloadCount++;
                }

                return;
            }

            if (header.PartCount > 1)
            {
                // The emitter never splits deltas (an oversized merge falls
                // back to a keyframe); the receiver's documented multipart
                // report keeps the contract visible either way.
                _multipartDeltaCount++;
            }

            _forwardedDeltaCount++;
            _ = _receiver.ReceiveDelta(
                nowMs,
                in header,
                header.KeyframeRef,
                _addSink,
                _updateSink,
                _removeSink);
        }

        // ------------------------------------------------------------------
        // Keyframe slice assembly
        // ------------------------------------------------------------------

        private void HandleKeyframeSlice(byte[] payload, int length, long nowMs)
        {
            var result = KeyframeSliceCodec.TryDecodeSlice(
                payload.AsSpan(0, length),
                _sliceScratch,
                out var header,
                out var recordsRead);
            if (result != KeyframeSliceCodecResult.Ok)
            {
                _malformedPayloadCount++;
                return;
            }

            // A late slice must not revive an assembly whose window already
            // closed: age it out first, so this packet starts a new one.
            AgeAssembly(nowMs);

            if (_assemblyActive && header.KeyframeSeq != _assemblySeq)
            {
                if (IsNewerSeq(header.KeyframeSeq, _assemblySeq))
                {
                    ResetAssembly();
                }
                else
                {
                    _droppedStaleSliceCount++;
                    return;
                }
            }

            if (!_assemblyActive)
            {
                if (header.PartCount > _config.MaxParts ||
                    header.TotalUnitCount > (uint)_config.MaxKeyframeUnits)
                {
                    _malformedPayloadCount++;
                    return;
                }

                _assemblyActive = true;
                _assemblySeq = header.KeyframeSeq;
                _assemblyTick = header.Tick;
                _assemblyPartCount = header.PartCount;
                _assemblyReceivedCount = 0;
                _assemblyUnitCount = 0;
                _assemblyStartedMs = nowMs;
                Array.Clear(_receivedParts, 0, _receivedParts.Length);
            }

            if (header.Tick != _assemblyTick ||
                header.PartIndex >= _assemblyPartCount ||
                _assemblyUnitCount + recordsRead > _assemblyUnits.Length)
            {
                _malformedPayloadCount++;
                ResetAssembly();
                return;
            }

            if (_receivedParts[header.PartIndex])
            {
                _droppedDuplicateSliceCount++;
                return;
            }

            var stagedAt = _assemblyUnitCount;
            for (var index = 0; index < recordsRead; index++)
            {
                _assemblyUnits[_assemblyUnitCount++] = _sliceScratch[index];
            }

            _partOffsets[header.PartIndex] = stagedAt;
            _partLengths[header.PartIndex] = recordsRead;
            _receivedParts[header.PartIndex] = true;
            _assemblyReceivedCount++;
            _assembledSliceCount++;

            if (_assemblyReceivedCount < _assemblyPartCount)
            {
                return;
            }

            // UDP arrival order is arbitrary: replay the staged runs by
            // ascending PartIndex so the receiver sees the keyframe in the
            // sender's canonical order regardless of packet reordering.
            var orderedCount = 0;
            for (var part = 0; part < _assemblyPartCount; part++)
            {
                var partLength = _partLengths[part];
                if (partLength > 0)
                {
                    Array.Copy(_assemblyUnits, _partOffsets[part], _keyframeUnits, orderedCount, partLength);
                }

                orderedCount += partLength;
            }

            if (orderedCount != (int)header.TotalUnitCount)
            {
                // The parts disagree with the declared total: the assembly is
                // corrupt and must never reach the receiver.
                _malformedPayloadCount++;
                ResetAssembly();
                return;
            }

            if (!IsNewerSeq(_assemblySeq, _assembledKeyframeSeq))
            {
                // A completed assembly at or behind the installed baseline is
                // a late duplicate: installing it would rewind the client.
                _droppedStaleSliceCount++;
                ResetAssembly();
                return;
            }

            var outcome = _receiver.ReceiveKeyframe(
                nowMs,
                _assemblySeq,
                _assemblyTick,
                _keyframeUnits.AsSpan(0, orderedCount));
            if (outcome == ClientReplicationOutcome.BaselineInstalled)
            {
                _assembledKeyframeSeq = _assemblySeq;
                _assembledKeyframeCount++;
            }

            ResetAssembly();
        }

        private void ResetAssembly()
        {
            _assemblyActive = false;
            _assemblyStartedMs = 0;
            _assemblySeq = 0;
            _assemblyTick = 0;
            _assemblyPartCount = 0;
            _assemblyReceivedCount = 0;
            _assemblyUnitCount = 0;
        }

        /// <summary>
        /// Drops an assembly that has been incomplete for
        /// <see cref="AssemblyTimeoutMs"/>: the missing slice is not going to
        /// arrive, and keeping the partial state would pin the buffers and the
        /// generation until some future keyframe resets them.
        /// </summary>
        private void AgeAssembly(long nowMs)
        {
            if (!_assemblyActive || nowMs - _assemblyStartedMs < AssemblyTimeoutMs)
            {
                return;
            }

            _assemblyTimeoutCount++;
            ResetAssembly();
        }

        /// <summary>
        /// Prepares the bridge for a Phase 2.7 resync: discards any active
        /// slice assembly, sets the assembled keyframe sequence below the incoming
        /// generation, and primes the replication receiver.
        /// </summary>
        public void PrepareForResync(ushort activeKeyframeSeq)
        {
            // The keyframe rides Snapshot (sequenced) while Accepted rides
            // Control (reliable-ordered): fragments can land before Accepted.
            // A fully assembled early keyframe must survive Prepare —
            // resetting here wiped the world the coordinator is waiting for.
            if (_assembledKeyframeSeq == activeKeyframeSeq &&
                _receiver.CurrentKeyframeSeq == activeKeyframeSeq &&
                _receiver.IsWorldUsable)
            {
                ResetAssembly();
                return;
            }

            // A partial (incomplete) early assembly is discarded unconditionally:
            // keeping it would let a resent first slice be dropped as a duplicate
            // and the group could never complete. If this early keyframe is
            // truly lost, ReplicationReceiverFSM will re-request it via
            // SnapshotRequest, so resetting here is always safe.
            ResetAssembly();
            _assembledKeyframeSeq = (ushort)(activeKeyframeSeq == 0 ? 0 : activeKeyframeSeq - 1);
            _receiver.PrepareForResync(activeKeyframeSeq);
        }

        /// <summary>Serial-number comparison with wrap-around at 0x8000.</summary>
        private static bool IsNewerSeq(ushort candidate, ushort current) =>
            candidate != current && (ushort)(candidate - current) < 0x8000;
    }
}
