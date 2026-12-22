using System;
using GlobalFront.Core.Model;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Visibility;
using GlobalFront.Server.Transport;

namespace GlobalFront.Server.Replication
{
    /// <summary>
    /// Protocol-significant configuration of the server replication emitter
    /// (Phase 2.6, step 2.6.4, ADR-010). Every value shapes the wire: changing
    /// one requires a compatibility review, not a code edit.
    /// </summary>
    public readonly struct ServerReplicationEmitterConfig : IEquatable<ServerReplicationEmitterConfig>
    {
        public const int DefaultMaxClients = 10;
        public const int DefaultSnapshotCapacity = 4096;
        public const int DefaultAddCapacity = 512;
        public const int DefaultUpdateCapacity = 4096;
        public const int DefaultRemoveCapacity = 512;

        /// <summary>Per-tick pacing refill, ~40 KB/s (40,960 B/s) at the 20 Hz tick (2048 B × 20 Hz).</summary>
        public const int DefaultPacingRefillBytesPerTick = 2048;

        /// <summary>
        /// Per-tick burst cap, R&amp;D §3.4 (≤ 16 KB per replication tick) scaled
        /// with the Step 5.5.2 42-byte ADD record so a full 400-unit baseline
        /// still leaves the gate in one tick (a part must fit the burst, or the
        /// pacing window can strand its tail forever).
        /// </summary>
        public const int DefaultPacingBurstCapBytes = 17408;

        /// <summary>
        /// Keyframe slice payload budget; R&amp;D §11 recommends 8–16 KB, scaled
        /// with the Step 5.5.2 42-byte ADD record: (17408 − 24) / 42 = 414
        /// records per slice keeps the design's 400-unit baseline in ONE slice
        /// part, which the impairment-parity integration contracts are tuned
        /// against (a multipart baseline loses convergence under burst loss).
        /// </summary>
        public const int DefaultMaxSlicePayloadBytes = 17408;

        /// <summary>0 disables periodic keyframes (ADR-010 leaves the interval to the owner).</summary>
        public const int DefaultPeriodicKeyframeTicks = 0;

        /// <summary>
        /// Idle keep-alive cadence (audit P1-4): when no packet was sent to a
        /// client for this many ticks, the emitter emits a header-only
        /// establishing delta so the client's confirmed tick — and with it the
        /// shared delta base — never drifts out of the 120-tick history window.
        /// 20 ticks = 1 s at the 20 Hz contract.
        /// </summary>
        public const int DefaultIdleKeepAliveTicks = 20;

        /// <summary>
        /// State-checksum cadence (audit P1-2): every delta sent at least this
        /// many ticks after the previous one carries
        /// <see cref="DeltaFlags.HasChecksum"/> with a deterministic fingerprint
        /// of the live world. 20 ticks = 1 Hz at the 20 Hz contract.
        /// </summary>
        public const int DefaultChecksumIntervalTicks = 20;

        public ServerReplicationEmitterConfig(
            int maxClients,
            int snapshotCapacity,
            int addCapacity,
            int updateCapacity,
            int removeCapacity,
            int pacingRefillBytesPerTick,
            int pacingBurstCapBytes,
            int maxSlicePayloadBytes,
            int periodicKeyframeTicks)
        {
            if (maxClients < 1 || maxClients > TransportProtocol.MaxConnections)
            {
                throw new ArgumentOutOfRangeException(nameof(maxClients));
            }

            if (snapshotCapacity < 1 ||
                addCapacity < 1 ||
                updateCapacity < 1 ||
                removeCapacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(snapshotCapacity));
            }

            if (pacingRefillBytesPerTick < 1 ||
                pacingBurstCapBytes < pacingRefillBytesPerTick ||
                maxSlicePayloadBytes < KeyframeSliceCodec.HeaderSizeBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(pacingRefillBytesPerTick));
            }

            if (periodicKeyframeTicks < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(periodicKeyframeTicks));
            }

            MaxClients = maxClients;
            SnapshotCapacity = snapshotCapacity;
            AddCapacity = addCapacity;
            UpdateCapacity = updateCapacity;
            RemoveCapacity = removeCapacity;
            PacingRefillBytesPerTick = pacingRefillBytesPerTick;
            PacingBurstCapBytes = pacingBurstCapBytes;
            MaxSlicePayloadBytes = maxSlicePayloadBytes;
            PeriodicKeyframeTicks = periodicKeyframeTicks;
        }

        public int MaxClients { get; }

        public int SnapshotCapacity { get; }

        public int AddCapacity { get; }

        public int UpdateCapacity { get; }

        public int RemoveCapacity { get; }

        public int PacingRefillBytesPerTick { get; }

        public int PacingBurstCapBytes { get; }

        public int MaxSlicePayloadBytes { get; }

        public int PeriodicKeyframeTicks { get; }

        public static ServerReplicationEmitterConfig Default => new ServerReplicationEmitterConfig(
            DefaultMaxClients,
            DefaultSnapshotCapacity,
            DefaultAddCapacity,
            DefaultUpdateCapacity,
            DefaultRemoveCapacity,
            DefaultPacingRefillBytesPerTick,
            DefaultPacingBurstCapBytes,
            DefaultMaxSlicePayloadBytes,
            DefaultPeriodicKeyframeTicks);

        public bool Equals(ServerReplicationEmitterConfig other) =>
            MaxClients == other.MaxClients &&
            SnapshotCapacity == other.SnapshotCapacity &&
            AddCapacity == other.AddCapacity &&
            UpdateCapacity == other.UpdateCapacity &&
            RemoveCapacity == other.RemoveCapacity &&
            PacingRefillBytesPerTick == other.PacingRefillBytesPerTick &&
            PacingBurstCapBytes == other.PacingBurstCapBytes &&
            MaxSlicePayloadBytes == other.MaxSlicePayloadBytes &&
            PeriodicKeyframeTicks == other.PeriodicKeyframeTicks;

        public override bool Equals(object obj) =>
            obj is ServerReplicationEmitterConfig other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(
            MaxClients, SnapshotCapacity, PacingRefillBytesPerTick, PacingBurstCapBytes,
            MaxSlicePayloadBytes, PeriodicKeyframeTicks, AddCapacity, UpdateCapacity);
    }

    /// <summary>Read-only diagnostic view of one tracked client (tests/telemetry).</summary>
    public readonly struct ServerReplicationClientView
    {
        public ServerReplicationClientView(
            SessionId session,
            bool active,
            bool needsKeyframe,
            bool keyframeInFlight,
            ulong lastAckedTick,
            ulong lastSentTick,
            ulong keyframeTick,
            ushort keyframeSeq,
            int pendingPartCount,
            int pendingNextPart,
            int pacingTokens,
            int stagedUnitCount,
            ushort nextKeyframeSeq = 0)
        {
            Session = session;
            Active = active;
            NeedsKeyframe = needsKeyframe;
            KeyframeInFlight = keyframeInFlight;
            LastAckedTick = lastAckedTick;
            LastSentTick = lastSentTick;
            KeyframeTick = keyframeTick;
            KeyframeSeq = keyframeSeq;
            PendingPartCount = pendingPartCount;
            PendingNextPart = pendingNextPart;
            PacingTokens = pacingTokens;
            StagedUnitCount = stagedUnitCount;
            NextKeyframeSeq = nextKeyframeSeq;
        }

        public SessionId Session { get; }
        public bool Active { get; }
        public bool NeedsKeyframe { get; }
        public bool KeyframeInFlight { get; }
        public ulong LastAckedTick { get; }
        public ulong LastSentTick { get; }
        public ulong KeyframeTick { get; }
        public ushort KeyframeSeq { get; }
        public int PendingPartCount { get; }
        public int PendingNextPart { get; }
        public int PacingTokens { get; }
        public int StagedUnitCount { get; }
        public ushort NextKeyframeSeq { get; }
    }

    /// <summary>
    /// Server-side replication emitter (Phase 2.6, step 2.6.4, ADR-010): the
    /// missing link between the authoritative tick loop, the Phase 2.5
    /// transport and the client receiver of step 2.6.3.
    ///
    /// Per completed tick (<see cref="OnTickCompleted"/>):
    /// <list type="number">
    /// <item>the world is captured into preallocated buffers (zero-GC capture
    /// via <see cref="IServerSnapshotSource"/>) and the diff engine folds it
    /// into a per-tick change-set recorded in the
    /// <see cref="ReplicationHistoryRing"/>;</item>
    /// <item>every tracked client is serviced: an Establishing Delta of
    /// <c>(base, tick]</c> is merged with
    /// <see cref="ReplicationHistoryRing.TryMergeRange"/>, encoded and sent on
    /// C2, where <c>base = max(LastAckedTick, LastSentTick)</c>. The strict
    /// max() tiling never overlaps intervals: replaying an ADD record against
    /// a client that already holds it would fail as a duplicate and force a
    /// needless re-baseline. A lost delta therefore surfaces as a guarded gap
    /// on the client (CATCHING_UP) and is answered by a DeltaResume request —
    /// the cumulative merge is exactly what makes skipped ticks safe;</item>
    /// <item>a quiet world does not stall the stream: when 20 ticks passed
    /// without a sendable packet, the emitter emits a header-only (36 bytes,
    /// zero records) Establishing Delta. The client applies it, advances its
    /// confirmed tick and acks, so the shared base keeps moving and never
    /// falls out of the 120-tick history window — an idle world must never
    /// trigger a re-baseline storm (audit P1-4). The DeltaResume answer for an
    /// empty interval is the same header-only delta, so a repair episode also
    /// ends with a packet the client can ack;</item>
    /// <item>at the 1 Hz cadence a sent delta carries
    /// <see cref="DeltaFlags.HasChecksum"/> with a deterministic FNV-1a
    /// fingerprint over the live units (entity id, owner, position, health,
    /// move target, attack target, auto-acquire),
    /// computed from the latest capture (audit P1-2/F-14);</item>
    /// <item>a keyframe replaces the stream whenever the merge is impossible
    /// (base evicted from the 120-tick window, a change-set overflowed its
    /// buffer, or the merged delta exceeds the 8 KB payload bound). Keyframes
    /// are cut into ≤ 16 KB slices with the
    /// <see cref="KeyframeSliceCodec"/> framing, share one
    /// <c>KeyframeSeq</c> generation and leave through the same token-bucket
    /// pacing as deltas (R&amp;D §3.4/§10: refill ≈ 40 KB/s, burst ≤ 16 KB per
    /// tick) so command traffic is never crowded out.</item>
    /// </list>
    ///
    /// Client feedback arrives on C0 through
    /// <see cref="IReplicationTransport.FeedbackReceived"/>: SnapshotAck
    /// records advance the client's confirmed base (and flag unbased or
    /// evicted clients for a keyframe), while wire requests map to a fresh
    /// keyframe (SnapshotRequest — the receiver FSM of step 2.6.3 opens its
    /// baseline episode with one as its very first action, so the emitter is
    /// deliberately request-driven and does not push keyframes on attach) or
    /// to a merged establishing delta from the client's confirmed tick
    /// (DeltaResume, falling back to a keyframe when the window or the
    /// payload bound is exceeded).
    ///
    /// Composition: construct the emitter (via
    /// <see cref="TransportReplicationAdapter"/>) BEFORE clients connect, and
    /// call <see cref="OnTickCompleted"/> from
    /// <c>LocalMatchHost.TickCompleted</c>. Zero-GC: every buffer is
    /// preallocated; the only allocations happen off the hot path (per-client
    /// keyframe staging on first use, client bookkeeping on attach/detach).
    /// </summary>
    public sealed class ServerReplicationEmitter
    {
        private readonly IServerSnapshotSource _source;
        private readonly IReplicationTransport _transport;
        private readonly IReplicationFilter _filter;
        private readonly IVisibilityEntitySetFilter _entityFilter;
        private readonly EntityId[] _visibleBase =
            new EntityId[VisibilityHistoryRing.SlotOwnerCapacity];
        private readonly EntityId[] _visibleCurrent =
            new EntityId[VisibilityHistoryRing.SlotOwnerCapacity];
        private readonly ServerReplicationEmitterConfig _config;
        private readonly ServerSnapshotDiffEngine _engine;
        private readonly ReplicationHistoryRing _ring;
        private readonly ReplicationChangeSetBuilder _builder;
        private readonly ServerUnitSnapshot[][] _captures;
        private readonly int[] _captureCounts;
        private readonly DeltaAddRecord[] _addScratch;
        private readonly byte[] _deltaBuffer;
        private readonly byte[] _sliceBuffer;
        private readonly ClientState[] _clients;
        private readonly int _recordsPerSlice;
        private readonly int _effectiveBurstBytes;

        private int _captureIndex;
        private bool _hasCapture;
        private ulong _lastCompletedTick;

        // Diagnostics.
        private long _emittedDeltaCount;
        private long _emittedKeyframeCount;
        private long _emittedSliceCount;
        private long _deltaResumeServedCount;
        private long _keyframeFallbackCount;
        private long _keyframeRestartSuppressedCount;
        private long _ackCount;
        private long _requestCount;
        private long _malformedFeedbackCount;
        private long _sendFailureCount;
        private long _snapshotShortfallCount;
        private long _diffFailureCount;
        private long _idleKeepAliveDeltaCount;
        private long _stateChecksumCount;

        /// <summary>Per-client replication bookkeeping. See <see cref="ClientState"/>.</summary>
        private sealed class ClientState
        {
            public SessionId Session;
            public PlayerId Player;
            public bool Active;
            public bool NeedsKeyframe;
            public bool KeyframeInFlight;
            public ulong LastAckedTick;
            public ulong LastSentTick;
            public ushort NextKeyframeSeq;
            public ulong KeyframeTick;
            public ushort KeyframeSeq;
            public int StagedUnitCount;
            public int PendingPartCount;
            public int PendingNextPart;
            public int PacingTokens;
            public ulong LastKeyframeTick;
            public ulong LastChecksumTick;

            /// <summary>
            /// Preallocated staging buffer (SnapshotCapacity 4096 ADD records at
            /// the live <see cref="DeltaSnapshotProtocol.AddRecordSizeBytes"/> —
            /// 172,032 bytes at the Step 5.5.2 record size) for zero-GC keyframe
            /// re-attachment (D6 fix). Sized from the delta ADD record, so it grew
            /// with the OD-29 kind byte and again with the blueprint id.
            /// </summary>
            public const int DefaultKeyframeStagingBytes =
                ServerReplicationEmitterConfig.DefaultSnapshotCapacity *
                DeltaSnapshotProtocol.AddRecordSizeBytes;
            public byte[] KeyframeStaging = new byte[DefaultKeyframeStagingBytes];
        }

        public ServerReplicationEmitter(MatchServer server, IReplicationTransport transport)
            : this(new MatchServerSnapshotSource(server), transport, ServerReplicationEmitterConfig.Default)
        {
        }

        public ServerReplicationEmitter(
            MatchServer server,
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config)
            : this(new MatchServerSnapshotSource(server), transport, config, null)
        {
        }

        public ServerReplicationEmitter(
            MatchServer server,
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config,
            IReplicationFilter filter)
            : this(new MatchServerSnapshotSource(server), transport, config, filter)
        {
        }

        public ServerReplicationEmitter(
            IServerSnapshotSource source,
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config)
            : this(source, transport, config, null)
        {
        }

        /// <summary>
        /// Creates the emitter with an optional per-client view filter
        /// (ADR-014, OD-39). A null filter — or a filter whose
        /// <see cref="IReplicationFilter.IsEnabled"/> is false — keeps the
        /// established global stream.
        /// </summary>
        public ServerReplicationEmitter(
            IServerSnapshotSource source,
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config,
            IReplicationFilter filter)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _filter = filter;
            _entityFilter = filter as IVisibilityEntitySetFilter;
            _config = config;

            _engine = new ServerSnapshotDiffEngine(
                config.AddCapacity, config.UpdateCapacity, config.RemoveCapacity);
            _ring = new ReplicationHistoryRing(
                config.AddCapacity, config.UpdateCapacity, config.RemoveCapacity);
            _builder = new ReplicationChangeSetBuilder(
                config.AddCapacity, config.UpdateCapacity, config.RemoveCapacity);

            _captures = new ServerUnitSnapshot[2][];
            _captures[0] = new ServerUnitSnapshot[config.SnapshotCapacity];
            _captures[1] = new ServerUnitSnapshot[config.SnapshotCapacity];
            _captureCounts = new int[2];
            _addScratch = new DeltaAddRecord[config.SnapshotCapacity];
            _deltaBuffer = new byte[DeltaSnapshotProtocol.MaxPacketBytes];
            _recordsPerSlice = Math.Max(
                1, KeyframeSliceCodec.MaxRecordsForSliceBudget(config.MaxSlicePayloadBytes));
            _sliceBuffer = new byte[KeyframeSliceCodec.GetSliceSize(_recordsPerSlice)];
            _effectiveBurstBytes = Math.Max(
                config.PacingBurstCapBytes, _sliceBuffer.Length);
            _clients = new ClientState[config.MaxClients];
            for (var index = 0; index < _clients.Length; index++)
            {
                _clients[index] = new ClientState();
            }

            _transport.SessionAttached += OnSessionAttached;
            _transport.SessionReattached += OnSessionReattached;
            _transport.PostSessionReattached += OnPostSessionReattached;
            _transport.SessionDetached += OnSessionDetached;
            _transport.FeedbackReceived += OnFeedback;

            if (_transport is TransportReplicationAdapter adapter)
            {
                adapter.KeyframeSeqProvider = GetKeyframeSeq;
            }
        }

        public ServerReplicationEmitterConfig Config => _config;

        /// <summary>The per-client view filter, or null for the global stream.</summary>
        public IReplicationFilter Filter => _filter;

        private bool IsFilterActive => _filter != null && _filter.IsEnabled;

        public ReplicationHistoryRing History => _ring;

        public int TrackedClientCount
        {
            get
            {
                var count = 0;
                for (var index = 0; index < _clients.Length; index++)
                {
                    if (_clients[index] != null && _clients[index].Active)
                    {
                        count++;
                    }
                }

                return count;
            }
        }

        public long EmittedDeltaCount => _emittedDeltaCount;
        public long EmittedKeyframeCount => _emittedKeyframeCount;
        public long EmittedSliceCount => _emittedSliceCount;
        public long DeltaResumeServedCount => _deltaResumeServedCount;
        public long KeyframeFallbackCount => _keyframeFallbackCount;
        public long KeyframeRestartSuppressedCount => _keyframeRestartSuppressedCount;
        public long AckCount => _ackCount;
        public long RequestCount => _requestCount;
        public long MalformedFeedbackCount => _malformedFeedbackCount;
        public long SendFailureCount => _sendFailureCount;
        public long SnapshotShortfallCount => _snapshotShortfallCount;
        public long DiffFailureCount => _diffFailureCount;

        /// <summary>Header-only idle keep-alive deltas sent (audit P1-4).</summary>
        public long IdleKeepAliveDeltaCount => _idleKeepAliveDeltaCount;

        /// <summary>Deltas that carried a <see cref="DeltaFlags.HasChecksum"/> fingerprint (audit P1-2).</summary>
        public long StateChecksumCount => _stateChecksumCount;

        /// <summary>
        /// Advances the replication pipeline for one completed authoritative
        /// tick. Wire it to <c>LocalMatchHost.TickCompleted</c>; call it after
        /// the tick's simulation has run so the capture reflects the tick.
        /// </summary>
        public void OnTickCompleted(ulong tick)
        {
            CaptureAndRecord(tick);

            for (var index = 0; index < _clients.Length; index++)
            {
                var client = _clients[index];
                if (client == null || !client.Active)
                {
                    continue;
                }

                client.PacingTokens = Math.Min(
                    _effectiveBurstBytes, client.PacingTokens + _config.PacingRefillBytesPerTick);

                if (!client.KeyframeInFlight)
                {
                    if (client.NeedsKeyframe ||
                        ShouldSendPeriodicKeyframe(client, tick))
                    {
                        StartKeyframe(client, tick);
                    }
                }

                if (client.KeyframeInFlight)
                {
                    PumpKeyframeSlices(client);
                }
                else
                {
                    StreamDeltas(client, tick);
                }
            }
        }

        /// <summary>Diagnostic view of one tracked client.</summary>
        public bool TryGetClientView(SessionId session, out ServerReplicationClientView view)
        {
            var client = FindClient(session);
            if (client == null)
            {
                view = default;
                return false;
            }

            view = new ServerReplicationClientView(
                client.Session,
                client.Active,
                client.NeedsKeyframe,
                client.KeyframeInFlight,
                client.LastAckedTick,
                client.LastSentTick,
                client.KeyframeTick,
                client.KeyframeSeq,
                client.PendingPartCount,
                client.PendingNextPart,
                client.PacingTokens,
                client.StagedUnitCount,
                client.NextKeyframeSeq);
            return true;
        }

        // ------------------------------------------------------------------
        // Tick pipeline
        // ------------------------------------------------------------------

        private void CaptureAndRecord(ulong tick)
        {
            _lastCompletedTick = tick;

            var next = 1 - _captureIndex;
            var count = _source.CopySnapshots(_captures[next]);
            if (count < 0)
            {
                // The world outgrew the configured capture capacity: keep the
                // last good capture, stop diffing (a missed diff tick makes
                // merges over it fail, which routes clients to a keyframe
                // instead of a silent desync).
                _snapshotShortfallCount++;
                return;
            }

            var previousIndex = _captureIndex;
            var previousCount = _captureCounts[previousIndex];
            var canDiff = _hasCapture;
            _captureIndex = next;
            _captureCounts[next] = count;
            _hasCapture = true;

            // The filter observes exactly the capture the rest of the pipeline
            // diffs, before any early return: a skipped diff tick must not
            // leave a hole in the visibility history as well.
            if (_filter != null)
            {
                _filter.UpdateTick(tick, _captures[next].AsSpan(0, count), count);
            }

            if (!canDiff)
            {
                return;
            }

            var result = _engine.Diff(
                _captures[previousIndex].AsSpan(0, previousCount),
                _captures[next].AsSpan(0, count),
                out var changeSet);
            if (result != ReplicationDiffResult.Ok)
            {
                // The tick has no replayable change-set; merges that would
                // cover it fail and clients re-baseline.
                _diffFailureCount++;
                return;
            }

            _ring.RecordTick(tick, in changeSet);
        }

        /// <summary>Captures the world outside the tick loop (repair path).</summary>
        private void EnsureCapture()
        {
            if (!_hasCapture)
            {
                CaptureAndRecord(_lastCompletedTick);
            }
        }

        private bool ShouldSendPeriodicKeyframe(ClientState client, ulong tick)
        {
            if (_config.PeriodicKeyframeTicks <= 0 ||
                client.LastKeyframeTick == 0 ||
                tick < client.LastKeyframeTick)
            {
                return false;
            }

            return tick - client.LastKeyframeTick >= (ulong)_config.PeriodicKeyframeTicks;
        }

        // ------------------------------------------------------------------
        // Delta stream
        // ------------------------------------------------------------------

        private void StreamDeltas(ClientState client, ulong tick)
        {
            if (client.NeedsKeyframe || client.KeyframeSeq == 0)
            {
                // No served keyframe yet: the request-driven baseline is in
                // flight, and a delta without an anchor would only be dropped.
                return;
            }

            var baseTick = Max(client.LastAckedTick, client.LastSentTick);
            if (baseTick >= tick)
            {
                return;
            }

            var filterActive = IsFilterActive;
            ReplicationChangeSet merged;
            if (filterActive)
            {
                if (!TryBuildFilteredDelta(client, baseTick, tick, out merged))
                {
                    TryQueueFallbackKeyframe(client, tick);
                    return;
                }
            }
            else if (!_ring.TryMergeRange(baseTick, tick, _builder))
            {
                TryQueueFallbackKeyframe(client, tick);
                return;
            }
            else
            {
                merged = _builder.ChangeSet;
            }
            var isIdleKeepAlive = merged.RecordCount == 0;
            if (isIdleKeepAlive &&
                tick - client.LastSentTick <
                (ulong)ServerReplicationEmitterConfig.DefaultIdleKeepAliveTicks)
            {
                // Empty interval inside the keep-alive horizon: nothing to
                // anchor, and the client's confirmed tick is recent enough —
                // the next content delta still covers everything since the
                // shared base. LastSentTick must NOT advance — it is the base
                // the client is trusted to have applied, and it may only move
                // with a packet the client can actually apply.
                return;
            }

            // An empty interval beyond the keep-alive horizon still streams as
            // a header-only (36 bytes, zero records) Establishing Delta: it
            // advances the client's LastAppliedTick — and via its ack the
            // shared base — so a quiet world never lets the base fall out of
            // the 120-tick history ring and turn into a re-baseline storm
            // (audit P1-4). Advancing LastSentTick is safe here because this
            // empty delta IS a packet the client can apply.

            var sizeResult = DeltaSnapshotWireCodec.GetEncodedSize(
                merged.Adds, merged.Updates, merged.Removes, out var encodedSize);
            var payloadLimit = filterActive
                ? DeltaSnapshotProtocol.MaxPayloadBytes
                : DeltaSnapshotProtocol.MaxPacketBytes;
            if (sizeResult != DeltaCodecResult.Ok ||
                encodedSize > payloadLimit)
            {
                // An establishing delta beyond the payload bound means the
                // client drifted too far for one packet: re-baseline instead
                // of splitting (multipart deltas are reserved, not used).
                TryQueueFallbackKeyframe(client, tick);
                return;
            }

            if (client.PacingTokens < encodedSize)
            {
                // Out of budget: retry next tick from the same base.
                return;
            }

            var flags = DeltaFlags.None;
            var stateChecksum = 0u;
            if (tick - client.LastChecksumTick >=
                (ulong)ServerReplicationEmitterConfig.DefaultChecksumIntervalTicks &&
                TryComputeStateChecksumForClient(client, tick, out var clientChecksum))
            {
                stateChecksum = clientChecksum;
                flags |= DeltaFlags.HasChecksum;
                client.LastChecksumTick = tick;
                _stateChecksumCount++;
            }

            var header = DeltaSnapshotHeader.CreateDelta(
                tick,
                baseTick,
                flags,
                stateChecksum,
                (ushort)merged.AddCount,
                (ushort)merged.UpdateCount,
                (ushort)merged.RemoveCount,
                client.KeyframeSeq);
            var encodeResult = DeltaSnapshotWireCodec.TryEncode(
                header,
                merged.Adds,
                merged.Updates,
                merged.Removes,
                _deltaBuffer,
                out var written);
            if (encodeResult != DeltaCodecResult.Ok)
            {
                TryQueueFallbackKeyframe(client, tick);
                return;
            }

            if (!_transport.SendToSession(client.Session, tick, _deltaBuffer, written))
            {
                _sendFailureCount++;
                return;
            }

            client.LastSentTick = tick;
            client.PacingTokens -= written;
            _emittedDeltaCount++;
            if (isIdleKeepAlive)
            {
                _idleKeepAliveDeltaCount++;
            }
        }

        /// <summary>
        /// Builds one client's establishing delta from the visibility sets at
        /// the base and target tick (ADR-014, OD-39):
        /// <list type="bullet">
        /// <item><c>0 → 1</c>: ADD with the entity's absolute current state;</item>
        /// <item><c>1 → 0</c>: REMOVE with <see cref="DeltaRemoveCause.FogOfWarHidden"/>,
        /// or <see cref="DeltaRemoveCause.Destroyed"/> when the entity no longer
        /// exists in the authoritative capture or is a corpse
        /// (<c>CurrentHealth &lt;= 0</c>);</item>
        /// <item><c>1 → 1</c>: the merged changes of <c>(baseTick, tick]</c>, if any;</item>
        /// <item><c>0 → 0</c>: nothing — the client never knew the entity, so
        /// no record may describe it (anti-maphack).</item>
        /// </list>
        ///
        /// Returns false — the receiver needs a keyframe — when a mask is not
        /// retained, the global merge fails, or a section outgrows the scratch
        /// buffer.
        /// </summary>
        private bool TryBuildFilteredDelta(
            ClientState client,
            ulong baseTick,
            ulong tick,
            out ReplicationChangeSet changeSet)
        {
            if (_entityFilter != null)
            {
                return TryBuildEntityFilteredDelta(client, baseTick, tick, out changeSet);
            }

            changeSet = ReplicationChangeSet.Empty;

            if (!_filter.TryGetVisibilityMask(baseTick, client.Player, out var baseMask) ||
                !_filter.TryGetVisibilityMask(tick, client.Player, out var currentMask))
            {
                return false;
            }

            if (!_ring.TryMergeRange(baseTick, tick, _builder))
            {
                return false;
            }

            var merged = _builder.ChangeSet;

            // CaptureAndRecord already folded the diff output into the history
            // ring, so the engine's buffer is free to serve as this client's
            // filtered scratch. Nothing else reads it between capture and the
            // per-client encode below.
            var buffer = _engine.Buffer;
            var capture = _captures[_captureIndex];
            var count = _captureCounts[_captureIndex];
            var adds = buffer.Adds;
            var updates = buffer.Updates;
            var removes = buffer.Removes;
            var addCount = 0;
            var updateCount = 0;
            var removeCount = 0;

            var mergedAdds = merged.Adds;
            var mergedUpdates = merged.Updates;
            var addCursor = 0;
            var updateCursor = 0;

            for (var index = 0; index < count; index++)
            {
                var unit = capture[index];
                var entityValue = unit.Entity.Value;
                if (entityValue == 0 || entityValue > BitMask1024.BitCount)
                {
                    continue;
                }

                var bitIndex = (int)entityValue - 1;
                if (!currentMask.IsSet(bitIndex))
                {
                    continue;
                }

                while (addCursor < mergedAdds.Length &&
                       mergedAdds[addCursor].Entity.Value < entityValue)
                {
                    addCursor++;
                }

                if (!baseMask.IsSet(bitIndex))
                {
                    if (addCount >= adds.Length)
                    {
                        return false;
                    }

                    adds[addCount++] = ServerSnapshotDiffEngine.ToAddRecord(in unit);
                    continue;
                }

                if (addCursor < mergedAdds.Length &&
                    mergedAdds[addCursor].Entity.Value == entityValue)
                {
                    // Visible at both endpoints but "added" inside the window:
                    // the histories disagree, so only a keyframe is trusted.
                    return false;
                }

                while (updateCursor < mergedUpdates.Length &&
                       mergedUpdates[updateCursor].Entity.Value < entityValue)
                {
                    updateCursor++;
                }

                if (updateCursor < mergedUpdates.Length &&
                    mergedUpdates[updateCursor].Entity.Value == entityValue)
                {
                    if (updateCount >= updates.Length)
                    {
                        return false;
                    }

                    updates[updateCount++] = mergedUpdates[updateCursor];
                }
            }

            for (var bit = 0; bit < BitMask1024.BitCount; bit++)
            {
                if (!baseMask.IsSet(bit) || currentMask.IsSet(bit))
                {
                    continue;
                }

                if (removeCount >= removes.Length)
                {
                    return false;
                }

                var entity = new EntityId((ulong)bit + 1);
                removes[removeCount++] = new DeltaRemoveRecord(
                    entity,
                    ResolveRemoveCause(entity));
            }

            changeSet = buffer.AsChangeSet(addCount, updateCount, removeCount);
            return true;
        }

        /// <summary>
        /// Entity-id based establishing delta for a real visibility filter:
        /// the base and target tick visible sets are enumerated as sorted real
        /// entity ids and matched by id, never by mask bit number (slots are
        /// reassigned every tick). ADD/UPDATE/REMOVE sections stay strictly
        /// ascending by id and disjoint; a slot change for an entity visible at
        /// both endpoints still yields an UPDATE when the entity changed.
        /// </summary>
        private bool TryBuildEntityFilteredDelta(
            ClientState client,
            ulong baseTick,
            ulong tick,
            out ReplicationChangeSet changeSet)
        {
            changeSet = ReplicationChangeSet.Empty;

            if (_entityFilter == null ||
                !_entityFilter.TryCopyVisibleEntities(
                    baseTick, client.Player, _visibleBase, out var baseCount) ||
                !_entityFilter.TryCopyVisibleEntities(
                    tick, client.Player, _visibleCurrent, out var currentCount))
            {
                return false;
            }

            if (!_ring.TryMergeRange(baseTick, tick, _builder))
            {
                return false;
            }

            var merged = _builder.ChangeSet;
            var buffer = _engine.Buffer;
            var capture = _captures[_captureIndex];
            var captureCount = _captureCounts[_captureIndex];
            var adds = buffer.Adds;
            var updates = buffer.Updates;
            var removes = buffer.Removes;
            var addCount = 0;
            var updateCount = 0;
            var removeCount = 0;

            var mergedAdds = merged.Adds;
            var mergedUpdates = merged.Updates;
            var mergedRemoves = merged.Removes;
            var mergedAddCursor = 0;
            var mergedUpdateCursor = 0;
            var mergedRemoveCursor = 0;

            var baseCursor = 0;
            var captureCursor = 0;

            for (var currentIndex = 0; currentIndex < currentCount; currentIndex++)
            {
                var entity = _visibleCurrent[currentIndex];
                var entityValue = entity.Value;

                while (captureCursor < captureCount &&
                       capture[captureCursor].Entity.Value < entityValue)
                {
                    captureCursor++;
                }

                if (captureCursor >= captureCount ||
                    capture[captureCursor].Entity.Value != entityValue)
                {
                    // A visible id missing from the target capture means the
                    // histories disagree; only a keyframe is trusted.
                    return false;
                }

                while (baseCursor < baseCount && _visibleBase[baseCursor].Value < entityValue)
                {
                    baseCursor++;
                }

                var visibleAtBase = baseCursor < baseCount &&
                                    _visibleBase[baseCursor].Value == entityValue;

                while (mergedAddCursor < mergedAdds.Length &&
                       mergedAdds[mergedAddCursor].Entity.Value < entityValue)
                {
                    mergedAddCursor++;
                }

                if (!visibleAtBase)
                {
                    if (addCount >= adds.Length)
                    {
                        return false;
                    }

                    adds[addCount++] = ServerSnapshotDiffEngine.ToAddRecord(in capture[captureCursor]);
                    continue;
                }

                if (mergedAddCursor < mergedAdds.Length &&
                    mergedAdds[mergedAddCursor].Entity.Value == entityValue)
                {
                    return false;
                }

                while (mergedUpdateCursor < mergedUpdates.Length &&
                       mergedUpdates[mergedUpdateCursor].Entity.Value < entityValue)
                {
                    mergedUpdateCursor++;
                }

                while (mergedRemoveCursor < mergedRemoves.Length &&
                       mergedRemoves[mergedRemoveCursor].Entity.Value < entityValue)
                {
                    mergedRemoveCursor++;
                }

                if (mergedRemoveCursor < mergedRemoves.Length &&
                    mergedRemoves[mergedRemoveCursor].Entity.Value == entityValue)
                {
                    return false;
                }

                if (mergedUpdateCursor < mergedUpdates.Length &&
                    mergedUpdates[mergedUpdateCursor].Entity.Value == entityValue)
                {
                    if (updateCount >= updates.Length)
                    {
                        return false;
                    }

                    updates[updateCount++] = mergedUpdates[mergedUpdateCursor];
                }
            }

            var currentCursor = 0;
            for (var baseIndex = 0; baseIndex < baseCount; baseIndex++)
            {
                var entity = _visibleBase[baseIndex];
                var entityValue = entity.Value;
                while (currentCursor < currentCount &&
                       _visibleCurrent[currentCursor].Value < entityValue)
                {
                    currentCursor++;
                }

                if (currentCursor < currentCount &&
                    _visibleCurrent[currentCursor].Value == entityValue)
                {
                    continue;
                }

                if (removeCount >= removes.Length)
                {
                    return false;
                }

                removes[removeCount++] = new DeltaRemoveRecord(
                    entity, ResolveRemoveCause(entity));
            }

            changeSet = buffer.AsChangeSet(addCount, updateCount, removeCount);
            return true;
        }

        /// <summary>
        /// Why a <c>1 → 0</c> visibility transition is reported to the client.
        /// An entity that left the authoritative roster is destroyed; one
        /// that is still captured but left the player's view is fog-hidden —
        /// unless it is a corpse, which is a destruction, not a concealment
        /// (M1.1 N-3).
        /// </summary>
        private DeltaRemoveCause ResolveRemoveCause(EntityId entity)
        {
            if (!TryFindCaptureIndex(entity, out var index))
            {
                return DeltaRemoveCause.Destroyed;
            }

            return _captures[_captureIndex][index].CurrentHealth <= 0
                ? DeltaRemoveCause.Destroyed
                : DeltaRemoveCause.FogOfWarHidden;
        }

        /// <summary>Binary search of the current capture (ascending entity ids).</summary>
        private bool TryFindCaptureIndex(EntityId entity, out int index)
        {
            var capture = _captures[_captureIndex];
            var low = 0;
            var high = _captureCounts[_captureIndex] - 1;
            while (low <= high)
            {
                var middle = low + ((high - low) >> 1);
                var value = capture[middle].Entity.Value;
                if (value == entity.Value)
                {
                    index = middle;
                    return true;
                }

                if (value < entity.Value)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            index = -1;
            return false;
        }

        /// <summary>
        /// Deterministic 32-bit fingerprint of the world one client is allowed
        /// to hold at <paramref name="tick"/> (audit P1-2, OD-40): FNV-1a over
        /// the captured units in the capture's deterministic entity-id order,
        /// restricted to the player's current visibility set when a filter is
        /// active. Owner and auto-acquire are gameplay state the delta stream
        /// can change, so leaving them out would hide a real desync (audit
        /// F-14). Pure arithmetic — no allocations, no string or object
        /// hashing, so the value is reproducible across runs and platforms.
        ///
        /// Returns false when the filter cannot supply the tick's visibility
        /// mask: a checksum computed over a guessed set would turn every other
        /// packet into a false desync, so the caller omits the flag instead.
        /// </summary>
        private bool TryComputeStateChecksumForClient(ClientState client, ulong tick, out uint checksum)
        {
            checksum = 0u;
            var filterActive = IsFilterActive;
            var mask = default(BitMask1024);
            if (filterActive && !_filter.TryGetVisibilityMask(tick, client.Player, out mask))
            {
                return false;
            }

            unchecked
            {
                var hash = 2166136261u;
                var capture = _captures[_captureIndex];
                var count = _captureCounts[_captureIndex];
                for (var index = 0; index < count; index++)
                {
                    var unit = capture[index];
                    if (filterActive)
                    {
                        if (_entityFilter != null)
                        {
                            if (!_filter.IsVisible(tick, client.Player, unit.Entity))
                            {
                                continue;
                            }
                        }
                        else
                        {
                            var entityValue = unit.Entity.Value;
                            if (entityValue == 0 || entityValue > BitMask1024.BitCount ||
                                !mask.IsSet((int)entityValue - 1))
                            {
                                continue;
                            }
                        }
                    }

                    hash = MixChecksumUnit(hash, in unit);
                }

                checksum = hash;
                return true;
            }
        }

        private static uint MixChecksumUnit(uint hash, in ServerUnitSnapshot unit)
        {
            unchecked
            {
                hash = MixChecksumByte(hash, unit.Entity.Value);
                hash = MixChecksumByte(hash, (ulong)unit.Owner.Value);
                hash = MixChecksumByte(hash, (ulong)unit.Position.X);
                hash = MixChecksumByte(hash, (ulong)unit.Position.Z);
                hash = MixChecksumByte(hash, (ulong)unit.CurrentHealth);
                hash = MixChecksumByte(hash, unit.HasMoveTarget ? 1UL : 0UL);

                // Exactly the term the client world hashes. The authoritative
                // record keeps its last destination after a unit arrives, but
                // the wire omits the coordinates of a cleared move target, so
                // hashing them here describes state no client could ever hold
                // and turns a completed march into a permanent false desync.
                var moveTargetX = unit.HasMoveTarget ? unit.MoveTarget.X : 0;
                var moveTargetZ = unit.HasMoveTarget ? unit.MoveTarget.Z : 0;
                hash = MixChecksumByte(hash, (ulong)moveTargetX);
                hash = MixChecksumByte(hash, (ulong)moveTargetZ);
                hash = MixChecksumByte(hash, unit.AttackTarget.Value);
                hash = MixChecksumByte(hash, unit.AutoAcquireEnemies ? 1UL : 0UL);
                return hash;
            }
        }

        /// <summary>Folds the little-endian bytes of <paramref name="value"/> into the FNV-1a state.</summary>
        private static uint MixChecksumByte(uint hash, ulong value)
        {
            unchecked
            {
                for (var shift = 0; shift < sizeof(ulong) * 8; shift += 8)
                {
                    hash = (hash ^ (uint)((value >> shift) & 0xFF)) * 16777619u;
                }

                return hash;
            }
        }

        // ------------------------------------------------------------------
        // Keyframe pipeline
        // ------------------------------------------------------------------

        /// <summary>
        /// Flags a keyframe as needed and, unless one is already being paced
        /// out, starts and paces it immediately: a paused tick loop or a
        /// mid-pump request must not stall baseline repair.
        /// </summary>
        private void QueueKeyframe(ClientState client)
        {
            if (client.KeyframeInFlight || client.NeedsKeyframe)
            {
                // A baseline is already being paced out (or is waiting for
                // the next tick to retry a failed staging): duplicate requests
                // must not reset its slices or schedule a second transfer.
                _keyframeRestartSuppressedCount++;
                return;
            }

            client.NeedsKeyframe = true;
            StartKeyframe(client, _lastCompletedTick);
            PumpKeyframeSlices(client);
        }

        /// <summary>
        /// Schedules a fresh baseline when a delta cannot represent the
        /// interval. A request that arrives while a keyframe is already being
        /// transferred is a duplicate: the in-flight transfer is left intact
        /// and counted as suppressed. Once the previous keyframe has finished,
        /// a new delta failure is a new need and starts the next snapshot
        /// immediately, bounded only by the existing pacing/token budget.
        /// </summary>
        private void TryQueueFallbackKeyframe(ClientState client, ulong tick)
        {
            if (client.KeyframeInFlight || client.NeedsKeyframe)
            {
                _keyframeRestartSuppressedCount++;
                return;
            }

            _keyframeFallbackCount++;
            QueueKeyframe(client);
        }

        private void StartKeyframe(ClientState client, ulong tick)
        {
            EnsureCapture();

            var unitCount = _captureCounts[_captureIndex];
            var capture = _captures[_captureIndex];

            // A filtered keyframe carries exactly the units the client is
            // allowed to know at the keyframe tick: every other entity must
            // arrive later as an ADD when it becomes visible. When the mask is
            // unavailable the baseline is empty — the fail-closed direction for
            // an anti-maphack filter (the next tick re-baselines once the mask
            // exists again).
            var filterActive = IsFilterActive;
            var useEntitySet = filterActive && _entityFilter != null;
            var maskAvailable = !filterActive;
            var mask = default(BitMask1024);
            var visibleCount = 0;
            if (filterActive && useEntitySet)
            {
                maskAvailable = _entityFilter.TryCopyVisibleEntities(
                    tick, client.Player, _visibleCurrent, out visibleCount);
            }
            else if (filterActive)
            {
                maskAvailable = _filter.TryGetVisibilityMask(tick, client.Player, out mask);
            }

            var addCount = 0;
            var visibleCursor = 0;
            for (var index = 0; index < unitCount; index++)
            {
                var unit = capture[index];
                if (filterActive)
                {
                    if (useEntitySet)
                    {
                        if (!maskAvailable)
                        {
                            continue;
                        }

                        var entityValue = unit.Entity.Value;
                        while (visibleCursor < visibleCount &&
                               _visibleCurrent[visibleCursor].Value < entityValue)
                        {
                            visibleCursor++;
                        }

                        if (visibleCursor >= visibleCount ||
                            _visibleCurrent[visibleCursor].Value != entityValue)
                        {
                            continue;
                        }
                    }
                    else
                    {
                        var entityValue = unit.Entity.Value;
                        if (!maskAvailable ||
                            entityValue == 0 ||
                            entityValue > BitMask1024.BitCount ||
                            !mask.IsSet((int)entityValue - 1))
                        {
                            continue;
                        }
                    }
                }

                _addScratch[addCount++] = ServerSnapshotDiffEngine.ToAddRecord(in unit);
            }

            var stagingBytes = addCount * DeltaSnapshotProtocol.AddRecordSizeBytes;
            if (client.KeyframeStaging == null || client.KeyframeStaging.Length < stagingBytes)
            {
                client.KeyframeStaging = new byte[Math.Max(stagingBytes, ClientState.DefaultKeyframeStagingBytes)];
            }

            var encodeResult = DeltaSnapshotWireCodec.TryEncodeAddRecords(
                _addScratch.AsSpan(0, addCount),
                client.KeyframeStaging,
                out var staged);
            if (encodeResult != DeltaCodecResult.Ok)
            {
                // Unencodable world state (should be impossible for a capture
                // of the authoritative simulation): retry on a later tick.
                _snapshotShortfallCount++;
                return;
            }

            client.NextKeyframeSeq = (ushort)(client.NextKeyframeSeq + 1);
            client.KeyframeSeq = client.NextKeyframeSeq;
            client.KeyframeTick = tick;
            client.StagedUnitCount = addCount;
            client.PendingPartCount = addCount == 0
                ? 1
                : (addCount + _recordsPerSlice - 1) / _recordsPerSlice;
            client.PendingNextPart = 0;
            client.KeyframeInFlight = true;
            client.NeedsKeyframe = false;
            client.LastSentTick = tick;
            client.LastKeyframeTick = tick;
            _emittedKeyframeCount++;
        }

        private void PumpKeyframeSlices(ClientState client)
        {
            while (client.KeyframeInFlight && client.PendingNextPart < client.PendingPartCount)
            {
                var part = client.PendingNextPart;
                var first = part * _recordsPerSlice;
                var count = Math.Min(_recordsPerSlice, client.StagedUnitCount - first);
                if (count < 0)
                {
                    count = 0;
                }

                var sliceSize = KeyframeSliceCodec.GetSliceSize(count);
                if (client.PacingTokens < sliceSize)
                {
                    // Out of budget: continue with the next slice next tick.
                    return;
                }

                var header = new KeyframeSliceHeader(
                    client.KeyframeTick,
                    client.KeyframeSeq,
                    (ushort)part,
                    (ushort)client.PendingPartCount,
                    (uint)client.StagedUnitCount,
                    (ushort)count);
                var headerSize = KeyframeSliceCodec.TryEncodeHeader(_sliceBuffer, in header);
                if (headerSize != KeyframeSliceCodec.HeaderSizeBytes)
                {
                    client.KeyframeInFlight = false;
                    _keyframeFallbackCount++;
                    client.NeedsKeyframe = true;
                    return;
                }

                if (count > 0)
                {
                    Array.Copy(
                        client.KeyframeStaging,
                        first * DeltaSnapshotProtocol.AddRecordSizeBytes,
                        _sliceBuffer,
                        headerSize,
                        count * DeltaSnapshotProtocol.AddRecordSizeBytes);
                }

                var envelopeTick = (client.KeyframeTick << 8) | (ulong)(uint)part;
                if (!_transport.SendToSession(client.Session, envelopeTick, _sliceBuffer, sliceSize))
                {
                    _sendFailureCount++;
                    return;
                }

                client.PacingTokens -= sliceSize;
                client.PendingNextPart++;
                _emittedSliceCount++;
                if (client.PendingNextPart >= client.PendingPartCount)
                {
                    client.KeyframeInFlight = false;
                }
            }
        }

        // ------------------------------------------------------------------
        // Client feedback (C0)
        // ------------------------------------------------------------------

        private void OnFeedback(ReplicationFeedbackMessage message)
        {
            var client = FindClient(message.Session);
            if (client == null)
            {
                return;
            }

            switch (message.Type)
            {
                case TransportMessageType.SnapshotAck:
                    _ackCount++;
                    HandleAck(client, message.Payload);
                    return;
                case TransportMessageType.ReplicationRequest:
                    _requestCount++;
                    HandleRequest(client, message.Payload);
                    return;
            }
        }

        private void HandleAck(ClientState client, ReadOnlySpan<byte> payload)
        {
            if (SnapshotAckCodec.TryDecode(payload, out var ack) != SnapshotAckCodecResult.Ok)
            {
                _malformedFeedbackCount++;
                return;
            }

            if (ack.LastAppliedTick > client.LastAckedTick)
            {
                client.LastAckedTick = ack.LastAppliedTick;
            }

            if (ack.LastAppliedTick == 0 && ack.BaseKeyframeTick == 0)
            {
                // The client reports no base at all (a tick-0 baseline is
                // reported as unbased too): (re-)send a keyframe. While the
                // send is already running the flag is a no-op.
                QueueKeyframe(client);
                return;
            }

            if (_ring.HasEvicted &&
                client.LastSentTick < _ring.EvictedThroughTick &&
                ack.LastAppliedTick < _ring.EvictedThroughTick)
            {
                // The client's base predates the retained window and no newer
                // baseline is on the wire: only a keyframe can restore it.
                TryQueueFallbackKeyframe(client, _lastCompletedTick);
            }
        }

        private void HandleRequest(ClientState client, ReadOnlySpan<byte> payload)
        {
            if (ReplicationRequestCodec.TryDecode(payload, out var request) !=
                ReplicationRequestCodecResult.Ok)
            {
                _malformedFeedbackCount++;
                return;
            }

            if (request.IsSnapshotRequest)
            {
                QueueKeyframe(client);
                return;
            }

            // DeltaResume: rebuild (LastAppliedTick, last completed tick] as
            // one cumulative Establishing Delta.
            EnsureCapture();
            var target = _lastCompletedTick;
            var baseTick = request.LastAppliedTick;
            if (baseTick >= target)
            {
                // Already caught up (a stale retry): nothing to serve.
                return;
            }

            var filterActive = IsFilterActive;
            ReplicationChangeSet merged;
            if (filterActive)
            {
                if (!TryBuildFilteredDelta(client, baseTick, target, out merged))
                {
                    TryQueueFallbackKeyframe(client, target);
                    return;
                }
            }
            else if (!_ring.TryMergeRange(baseTick, target, _builder))
            {
                TryQueueFallbackKeyframe(client, target);
                return;
            }
            else
            {
                merged = _builder.ChangeSet;
            }
            if (merged.RecordCount == 0)
            {
                // Empty interval: the client's state already equals the target.
                // Answer on the wire instead of advancing silently: the
                // header-only delta is applied and acked, so the repair episode
                // ends with a packet (a silent LastSentTick advance would
                // strand the client in CatchingUp until it escalates).
                var emptyHeader = DeltaSnapshotHeader.CreateDelta(
                    target,
                    baseTick,
                    DeltaFlags.None,
                    0,
                    0,
                    0,
                    0,
                    client.KeyframeSeq);
                var emptyEncode = DeltaSnapshotWireCodec.TryEncode(
                    emptyHeader,
                    ReadOnlySpan<DeltaAddRecord>.Empty,
                    ReadOnlySpan<DeltaUpdateRecord>.Empty,
                    ReadOnlySpan<DeltaRemoveRecord>.Empty,
                    _deltaBuffer,
                    out var emptyWritten);
                if (emptyEncode != DeltaCodecResult.Ok)
                {
                    TryQueueFallbackKeyframe(client, target);
                    return;
                }

                if (!_transport.SendToSession(client.Session, target, _deltaBuffer, emptyWritten))
                {
                    _sendFailureCount++;
                    return;
                }

                if (client.LastSentTick < target)
                {
                    client.LastSentTick = target;
                }

                _deltaResumeServedCount++;
                return;
            }

            var sizeResult = DeltaSnapshotWireCodec.GetEncodedSize(
                merged.Adds, merged.Updates, merged.Removes, out var encodedSize);
            var payloadLimit = filterActive
                ? DeltaSnapshotProtocol.MaxPayloadBytes
                : DeltaSnapshotProtocol.MaxPacketBytes;
            if (sizeResult != DeltaCodecResult.Ok ||
                encodedSize > payloadLimit)
            {
                TryQueueFallbackKeyframe(client, target);
                return;
            }

            var header = DeltaSnapshotHeader.CreateDelta(
                target,
                baseTick,
                DeltaFlags.None,
                0,
                (ushort)merged.AddCount,
                (ushort)merged.UpdateCount,
                (ushort)merged.RemoveCount,
                client.KeyframeSeq);
            var encodeResult = DeltaSnapshotWireCodec.TryEncode(
                header,
                merged.Adds,
                merged.Updates,
                merged.Removes,
                _deltaBuffer,
                out var written);
            if (encodeResult != DeltaCodecResult.Ok)
            {
                TryQueueFallbackKeyframe(client, target);
                return;
            }

            if (!_transport.SendToSession(client.Session, target, _deltaBuffer, written))
            {
                _sendFailureCount++;
                return;
            }

            if (client.LastSentTick < target)
            {
                client.LastSentTick = target;
            }

            _deltaResumeServedCount++;
        }

        // ------------------------------------------------------------------
        // Client registry
        // ------------------------------------------------------------------

        private void OnSessionAttached(SessionId session, MatchId match, PlayerId player)
        {
            var client = FindClient(session);
            if (client != null)
            {
                return;
            }

            client = FindFreeSlot();
            if (client == null)
            {
                // Registry full: the client still streams legacy snapshots;
                // replication simply never starts for it.
                return;
            }

            client.Session = session;
            client.Player = player;
            client.Active = true;
            client.NeedsKeyframe = false;
            client.KeyframeInFlight = false;
            client.LastAckedTick = 0;
            client.LastSentTick = 0;
            client.NextKeyframeSeq = 0;
            client.KeyframeTick = 0;
            client.KeyframeSeq = 0;
            client.StagedUnitCount = 0;
            client.PendingPartCount = 0;
            client.PendingNextPart = 0;
            client.PacingTokens = _effectiveBurstBytes;
            client.LastKeyframeTick = 0;
            client.LastChecksumTick = 0;
        }

        private void OnSessionDetached(SessionId session, TransportDisconnectReason reason)
        {
            var client = FindClient(session);
            if (client == null)
            {
                return;
            }

            client.Active = false;
            client.NeedsKeyframe = false;
            client.KeyframeInFlight = false;
            // D6 fix: retain preallocated client.KeyframeStaging buffer across detachments to eliminate GC allocations
        }

        private void OnSessionReattached(SessionId session, MatchId match, PlayerId player)
        {
            var client = FindClientIncludingInactive(session);
            if (client == null)
            {
                client = FindFreeSlot();
                if (client == null)
                {
                    return;
                }

                client.Session = session;
            }

            client.Player = player;
            client.Active = true;
            client.NeedsKeyframe = false;
            client.KeyframeInFlight = false;
            client.PacingTokens = _effectiveBurstBytes;
            // D2 fix: NextKeyframeSeq monotonically increases (never resets to 0) and fresh Keyframe is staged
            StartKeyframe(client, _lastCompletedTick);
        }

        private void OnPostSessionReattached(SessionId session)
        {
            var client = FindClient(session);
            if (client != null && client.KeyframeInFlight)
            {
                PumpKeyframeSlices(client);
            }
        }

        /// <summary>
        /// Pumps in-flight keyframe slices for active clients during tactical pause (OD-18 / P0-3).
        /// Refills pacing tokens and transmits slices while simulation ticks are halted.
        /// </summary>
        public void PumpPausedSlices()
        {
            for (var index = 0; index < _clients.Length; index++)
            {
                var client = _clients[index];
                if (client != null && client.Active)
                {
                    if (!client.KeyframeInFlight && client.NeedsKeyframe)
                    {
                        StartKeyframe(client, _lastCompletedTick);
                    }

                    if (client.KeyframeInFlight)
                    {
                        client.PacingTokens = Math.Min(
                            _effectiveBurstBytes, client.PacingTokens + _config.PacingRefillBytesPerTick);
                        PumpKeyframeSlices(client);
                    }
                }
            }
        }

        private ClientState FindClient(SessionId session)
        {
            for (var index = 0; index < _clients.Length; index++)
            {
                var client = _clients[index];
                if (client != null && client.Active && client.Session == session)
                {
                    return client;
                }
            }

            return null;
        }

        private ClientState FindClientIncludingInactive(SessionId session)
        {
            for (var index = 0; index < _clients.Length; index++)
            {
                var client = _clients[index];
                if (client != null && client.Session == session)
                {
                    return client;
                }
            }

            return null;
        }

        public ushort GetKeyframeSeq(SessionId session)
        {
            var client = FindClient(session) ?? FindClientIncludingInactive(session);
            return client != null ? client.KeyframeSeq : (ushort)0;
        }

        private ClientState FindFreeSlot()
        {
            for (var index = 0; index < _clients.Length; index++)
            {
                var client = _clients[index];
                if (client == null)
                {
                    client = new ClientState();
                    _clients[index] = client;
                    return client;
                }

                if (!client.Active)
                {
                    return client;
                }
            }

            return null;
        }

        private static ulong Max(ulong left, ulong right) => left >= right ? left : right;
    }
}
