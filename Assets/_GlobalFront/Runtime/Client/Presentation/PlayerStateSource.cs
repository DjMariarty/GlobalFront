using GlobalFront.Client.Replication;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Server;

namespace GlobalFront.Client.Presentation
{
    /// <summary>
    /// Read-only view of the owner's latest private player state used by the
    /// unified building-status source. Production uses
    /// <see cref="PlayerStateSource"/>; tests inject explicit states through
    /// this seam instead of reconstructing a transport.
    /// </summary>
    public interface IOwnedPlayerStateView
    {
        bool HasState { get; }

        ulong Tick { get; }

        PlayerId Player { get; }

        bool IsFreshAt(ulong worldTick);

        bool TryGetDigest(EntityId entity, out PlayerQueueDigestEntry entry);

        bool TryGetConstruction(EntityId entity, out PlayerConstructionDigestEntry entry);
    }

    /// <summary>
    /// Single client-side access point for the owner's private player state
    /// (audit subpackage 3A). Remote sessions read the validated snapshot held
    /// by <see cref="ClientTransportReplicationBridge"/>; the local vertical
    /// slice reads the same contract directly from the authoritative
    /// <see cref="MatchServer"/> with no network packet involved, so the
    /// production menu, building-status source and LocalCredits never depend
    /// on a transport-only source.
    /// </summary>
    public sealed class PlayerStateSource : IOwnedPlayerStateView
    {
        /// <summary>
        /// Maximum private-snapshot lag behind the world tick accepted for
        /// status decisions. Periodic sync runs every 20 ticks; a snapshot
        /// older than this window is stale (fail-closed: Unknown/hidden).
        /// </summary>
        public const ulong MaxSnapshotLagTicks = 20;

        private ClientTransportReplicationBridge _bridge;
        private MatchServer _localServer;
        private PlayerId _localPlayer;
        private bool _localConfigured;

        private readonly PlayerQueueDigestEntry[] _localDigest =
            new PlayerQueueDigestEntry[PlayerStateSyncCodec.MaxQueueDigestEntries];
        private readonly PlayerConstructionDigestEntry[] _localConstructions =
            new PlayerConstructionDigestEntry[PlayerStateSyncCodec.MaxConstructionEntries];
        private PlayerStateSyncPayload _localPayload;
        private int _localDigestCount;
        private int _localConstructionCount;
        private ulong _localTick;
        private bool _localHasState;
        private int _localGeneration;

        public bool IsLocal => _localConfigured;

        public void ConfigureRemote(ClientTransportReplicationBridge bridge)
        {
            _bridge = bridge;
            _localConfigured = false;
            _localServer = null;
            _localHasState = false;
            _localGeneration++;
        }

        public void ConfigureLocal(MatchServer server, PlayerId player)
        {
            _localServer = server;
            _localPlayer = player;
            _localConfigured = server != null && player.IsValid;
            _bridge = null;
            _localHasState = false;
            _localDigestCount = 0;
            _localConstructionCount = 0;
            _localTick = 0;
            _localGeneration++;
        }

        public void Clear()
        {
            _localHasState = false;
            _localDigestCount = 0;
            _localConstructionCount = 0;
            _localTick = 0;
            _localGeneration++;
        }

        /// <summary>
        /// Refreshes the local snapshot from the authoritative server at its
        /// current tick. No-op (returns false) for a remote source.
        /// </summary>
        public bool RefreshLocal()
        {
            if (!_localConfigured || _localServer == null)
            {
                return false;
            }

            var tick = _localServer.CurrentTick;
            var payload = PlayerStateSnapshotBuilder.BuildPayload(
                tick,
                _localPlayer,
                _localServer.Economy.GetPlayerState(_localPlayer),
                _localServer.PowerLedger.GetPowerState(_localPlayer));
            var digestCount = PlayerStateSnapshotBuilder.BuildQueueDigest(
                _localServer.Production, _localPlayer, _localDigest);
            var constructionCount = PlayerStateSnapshotBuilder.BuildConstructionDigest(
                _localServer.Construction, _localPlayer, _localConstructions);
            _localPayload = payload;
            _localDigestCount = digestCount;
            _localConstructionCount = constructionCount;
            _localTick = tick;
            _localHasState = true;
            return true;
        }

        public bool HasState => _localConfigured
            ? _localHasState
            : _bridge != null && _bridge.HasPlayerState;

        public ulong Tick => _localConfigured
            ? (_localHasState ? _localTick : 0UL)
            : (_bridge != null ? _bridge.PlayerStateTick : 0UL);

        public PlayerId Player => _localConfigured
            ? _localPlayer
            : (_bridge != null ? _bridge.PlayerStatePlayer : default);

        public int Credits
        {
            get
            {
                if (TryGetPayload(out var payload))
                {
                    return payload.Credits;
                }

                return 0;
            }
        }

        public int Generation => _localConfigured ? _localGeneration : 0;

        public bool TryGetLatest(
            out PlayerStateSyncPayload payload,
            out int digestCount,
            out int constructionCount)
        {
            if (_localConfigured)
            {
                payload = _localPayload;
                digestCount = _localDigestCount;
                constructionCount = _localConstructionCount;
                return _localHasState;
            }

            if (_bridge != null)
            {
                return _bridge.TryGetLatestPlayerState(
                    out payload, out digestCount, out constructionCount);
            }

            payload = default;
            digestCount = 0;
            constructionCount = 0;
            return false;
        }

        public bool TryGetPayload(out PlayerStateSyncPayload payload)
        {
            return TryGetLatest(out payload, out _, out _);
        }

        public bool TryGetDigest(EntityId entity, out PlayerQueueDigestEntry entry)
        {
            if (entity.IsValid)
            {
                if (_localConfigured)
                {
                    if (_localHasState)
                    {
                        for (var index = 0; index < _localDigestCount; index++)
                        {
                            if (_localDigest[index].BuildingEntityId == entity.Value)
                            {
                                entry = _localDigest[index];
                                return true;
                            }
                        }
                    }
                }
                else if (_bridge != null && _bridge.TryGetLatestPlayerState(
                    out _, out var count))
                {
                    for (var index = 0; index < count; index++)
                    {
                        var candidate = _bridge.GetPlayerStateDigest(index);
                        if (candidate.BuildingEntityId == entity.Value)
                        {
                            entry = candidate;
                            return true;
                        }
                    }
                }
            }

            entry = default;
            return false;
        }

        public bool TryGetConstruction(EntityId entity, out PlayerConstructionDigestEntry entry)
        {
            if (entity.IsValid)
            {
                if (_localConfigured)
                {
                    if (_localHasState)
                    {
                        for (var index = 0; index < _localConstructionCount; index++)
                        {
                            if (_localConstructions[index].BuildingEntityId == entity.Value)
                            {
                                entry = _localConstructions[index];
                                return true;
                            }
                        }
                    }
                }
                else if (_bridge != null && _bridge.TryGetLatestPlayerState(
                    out _, out _, out var count))
                {
                    for (var index = 0; index < count; index++)
                    {
                        var candidate = _bridge.GetPlayerStateConstruction(index);
                        if (candidate.BuildingEntityId == entity.Value)
                        {
                            entry = candidate;
                            return true;
                        }
                    }
                }
            }

            entry = default;
            return false;
        }

        /// <summary>
        /// Freshness rule for private state at a given world tick: the local
        /// authoritative path is always current; a remote snapshot is usable
        /// when it exists and is no older than
        /// <see cref="MaxSnapshotLagTicks"/>, or when it is tick 0 at the
        /// start of a session. Equality of the two channels' ticks is never
        /// required.
        /// </summary>
        public bool IsFreshAt(ulong worldTick)
        {
            if (!HasState)
            {
                return false;
            }

            if (_localConfigured)
            {
                return true;
            }

            var snapshotTick = Tick;
            if (worldTick <= snapshotTick)
            {
                return true;
            }

            if (snapshotTick == 0)
            {
                return worldTick <= MaxSnapshotLagTicks;
            }

            return worldTick - snapshotTick <= MaxSnapshotLagTicks;
        }
    }
}
