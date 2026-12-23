using System;
using System.Collections.Generic;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Placement;
using GlobalFront.Client.Replication;
using GlobalFront.Client.UI;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Economy;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Snapshot;
using GlobalFront.Core.Structures;
using GlobalFront.DedicatedServer;
using GlobalFront.Server;
using GlobalFront.Server.Replication;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using UnityEngine;
using UnityEngine.Rendering;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Client.Presentation
{
    /// <summary>
    /// In-process replication bridge for the local player of a hosted match
    /// (Phase 3, step 3.7, ADR-012 / OD-23).
    ///
    /// It implements the downlink (<see cref="IReplicationTransport"/>, what
    /// <see cref="ServerReplicationEmitter"/> sends through) and the uplink
    /// (<see cref="IReplicationUplink"/>, what
    /// <see cref="ClientTransportReplicationBridge"/> sends feedback through)
    /// on one object, so a server tick and the packet it produces travel
    /// without a socket, a carrier or a datagram.
    ///
    /// There is no copy and no allocation on either hop. The emitter hands
    /// over the buffer it encoded into and the bridge decodes inside the same
    /// call, so forwarding the reference is safe — the protocol's own contract
    /// is that a payload is only guaranteed for the duration of the handler
    /// (see <see cref="IReplicationUplink.SnapshotPayloadReceived"/>). The
    /// feedback direction is the same story in reverse: the bridge's ack and
    /// request buffers are reused slots.
    ///
    /// Feedback is decoded here before it is routed, which is what the transport
    /// would do on a real connection and what makes "the wire was well formed"
    /// an assertion the slice can count instead of an assumption.
    /// </summary>
    public sealed class LocalReplicationLoopback : IReplicationTransport, IReplicationUplink
    {
        private readonly SessionId _session;
        private readonly MatchId _match;
        private readonly PlayerId _player;

        public LocalReplicationLoopback(SessionId session, MatchId match, PlayerId player)
        {
            if (!session.IsValid)
            {
                throw new ArgumentException("a loopback needs the session it stands for", nameof(session));
            }

            _session = session;
            _match = match;
            _player = player;
        }

        public event Action<SessionId, MatchId, PlayerId> SessionAttached;

        public event Action<SessionId, MatchId, PlayerId> SessionReattached;

        public event Action<SessionId> PostSessionReattached;

        public event Action<SessionId, TransportDisconnectReason> SessionDetached;

        public event Action<ReplicationFeedbackMessage> FeedbackReceived;

        public event Action<ulong, byte[], int> SnapshotPayloadReceived;

        public SessionId Session => _session;

        public MatchId Match => _match;

        public PlayerId Player => _player;

        /// <summary>Keyframe slices handed to the client side.</summary>
        public int ForwardedSliceCount { get; private set; }

        /// <summary>Deltas handed to the client side.</summary>
        public int ForwardedDeltaCount { get; private set; }

        /// <summary>Acknowledgements decoded on the way back to the emitter.</summary>
        public int RoutedAckCount { get; private set; }

        /// <summary>Requests decoded on the way back to the emitter.</summary>
        public int RoutedRequestCount { get; private set; }

        /// <summary>Bytes moved in both directions, for the bandwidth read-out.</summary>
        public int ForwardedPayloadBytes { get; private set; }

        /// <summary>
        /// Anything this bridge could not make sense of. It is the one counter
        /// that must stay at zero for the slice to claim the loop is closed.
        /// </summary>
        public int RejectedMessageCount { get; private set; }

        /// <summary>
        /// Raises <see cref="SessionAttached"/>. Call it after the emitter
        /// exists: the emitter only tracks sessions that attach from the moment
        /// it was constructed, and it is request-driven, so attaching alone
        /// sends nothing until the client asks for a baseline.
        /// </summary>
        public void AttachClient() => SessionAttached?.Invoke(_session, _match, _player);

        /// <summary>
        /// The reconnect path (OD-20 / ADR-011): the emitter answers a
        /// re-attachment with a pushed keyframe rather than waiting for a
        /// request, which is the one behaviour a resyncing client cannot
        /// afford to schedule itself.
        /// </summary>
        public void ReattachClient()
        {
            SessionReattached?.Invoke(_session, _match, _player);
            PostSessionReattached?.Invoke(_session);
        }

        /// <summary>Stops the emitter tracking this session, as a client leaving would.</summary>
        public void DetachClient(TransportDisconnectReason reason) =>
            SessionDetached?.Invoke(_session, reason);

        bool IReplicationTransport.SendToSession(
            SessionId session,
            ulong envelopeTick,
            byte[] buffer,
            int length)
        {
            if (buffer == null || length < 1 || length > buffer.Length || session != _session)
            {
                RejectedMessageCount++;
                return false;
            }

            // Classified on the protocol byte the same way the bridge will read
            // it, so these counters describe what the client side actually saw.
            if (buffer[0] == KeyframeSliceCodec.MessageType)
            {
                ForwardedSliceCount++;
            }
            else if (buffer[0] == DeltaSnapshotProtocol.MessageTypeDelta)
            {
                ForwardedDeltaCount++;
            }

            ForwardedPayloadBytes += length;
            SnapshotPayloadReceived?.Invoke(envelopeTick, buffer, length);
            return true;
        }

        bool IReplicationUplink.TrySendFeedback(
            ReplicationFeedbackKind kind,
            byte[] payload,
            int length)
        {
            if (payload == null || length < 1 || length > payload.Length)
            {
                RejectedMessageCount++;
                return false;
            }

            var source = new ReadOnlySpan<byte>(payload, 0, length);
            TransportMessageType type;
            switch (kind)
            {
                case ReplicationFeedbackKind.Ack:
                    if (SnapshotAckCodec.TryDecode(source, out _) != SnapshotAckCodecResult.Ok)
                    {
                        RejectedMessageCount++;
                        return false;
                    }

                    RoutedAckCount++;
                    type = TransportMessageType.SnapshotAck;
                    break;

                case ReplicationFeedbackKind.Request:
                    if (ReplicationRequestCodec.TryDecode(source, out _) != ReplicationRequestCodecResult.Ok)
                    {
                        RejectedMessageCount++;
                        return false;
                    }

                    RoutedRequestCount++;
                    type = TransportMessageType.ReplicationRequest;
                    break;

                default:
                    RejectedMessageCount++;
                    return false;
            }

            FeedbackReceived?.Invoke(
                new ReplicationFeedbackMessage(_session, type, payload, 0, length));
            return true;
        }
    }

    /// <summary>
    /// A snapshot source that stops describing units once they have stayed dead
    /// long enough (Phase 3, step 3.7).
    ///
    /// The reason this exists is a gap the vertical slice cannot route around:
    /// <see cref="MatchServer"/> never evicts a destroyed unit from the roster
    /// it copies into snapshots, so a real battle produces an unbounded stream
    /// of health-zero records and <see cref="ServerSnapshotDiffEngine"/> never
    /// sees an entity disappear. Without that disappearance there is no
    /// <see cref="DeltaRemoveRecord"/>, no view returns to the pool and the
    /// replicated world only ever grows.
    ///
    /// Replication is the layer that already owns "this is no longer part of
    /// the world I describe" — that is what <see cref="DeltaRemoveCause"/>
    /// models — so the reap lives here rather than in the simulation, which
    /// keeps the authoritative rules and the PlayMode contracts on
    /// <see cref="MatchServer"/> untouched.
    ///
    /// The fatal hit is still described: a unit is dropped one capture after it
    /// is first seen dead, so the client receives health zero, suppresses the
    /// bar, prunes the selection, and only then removes the entity.
    /// </summary>
    public sealed class CorpseReapSnapshotSource : IServerSnapshotSource
    {
        private readonly IServerSnapshotSource _inner;
        private readonly uint[] _deadSinceCapture;
        private readonly int _graceCaptures;
        private uint _capture;

        public CorpseReapSnapshotSource(
            IServerSnapshotSource inner,
            int trackedEntities,
            int graceCaptures = DefaultGraceCaptures)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (trackedEntities < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(trackedEntities));
            }

            if (graceCaptures < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(graceCaptures));
            }

            _deadSinceCapture = new uint[trackedEntities];
            _graceCaptures = graceCaptures;
        }

        /// <summary>
        /// Two captures: one to report the hit that killed the unit, one to let
        /// anything that reads health (bar, HUD, attrition) see it before the
        /// entity leaves the world.
        /// </summary>
        public const int DefaultGraceCaptures = 2;

        /// <summary>
        /// Marks a slot as already reaped. Without it the grace window keeps
        /// expiring on every later capture and the count reports how many times a
        /// corpse was left out rather than how many units this source removed.
        /// </summary>
        private const uint ReapedSentinel = uint.MaxValue;

        /// <summary>Units removed from the described roster by this source.</summary>
        public int ReapedCount { get; private set; }

        /// <summary>Captures taken through this source, one per replication tick.</summary>
        public uint CaptureCount => _capture;

        public int CopySnapshots(Span<ServerUnitSnapshot> destination)
        {
            var count = _inner.CopySnapshots(destination);
            if (count < 0)
            {
                return count;
            }

            _capture++;
            var written = 0;
            for (var index = 0; index < count; index++)
            {
                var snapshot = destination[index];
                var slot = EntitySlot(snapshot.Entity);
                if (slot < 0)
                {
                    // An entity id this source cannot track is described rather
                    // than dropped: guessing at the lifetime of something outside
                    // the tracked range is how a reap becomes a silent disappearance.
                    destination[written++] = snapshot;
                    continue;
                }

                if (snapshot.CurrentHealth > 0)
                {
                    _deadSinceCapture[slot] = 0;
                    destination[written++] = snapshot;
                    continue;
                }

                if (_deadSinceCapture[slot] == ReapedSentinel)
                {
                    continue;
                }

                if (_deadSinceCapture[slot] == 0)
                {
                    _deadSinceCapture[slot] = _capture;
                    destination[written++] = snapshot;
                    continue;
                }

                if (_capture - _deadSinceCapture[slot] < (uint)_graceCaptures)
                {
                    destination[written++] = snapshot;
                    continue;
                }

                _deadSinceCapture[slot] = ReapedSentinel;
                ReapedCount++;
            }

            return written;
        }

        private int EntitySlot(EntityId entity)
        {
            // EntityIds are assigned sequentially from 1 by the server, so the
            // id is the index. Anything else is refused rather than wrapped.
            var value = entity.Value;
            if (value == 0 || value > (uint)_deadSinceCapture.Length)
            {
                return -1;
            }

            return (int)value - 1;
        }
    }

    /// <summary>
    /// The 400-unit tactical vertical slice (Phase 3, step 3.7, ADR-012 /
    /// OD-23..OD-29): every accepted Phase 3 layer wired into one running
    /// client, from the authoritative tick to the pixels.
    ///
    /// What it owns, in the order the data moves:
    /// a <see cref="LocalMatchHost"/> pacing an authoritative
    /// <see cref="MatchServer"/>, a <see cref="LocalReplicationLoopback"/>
    /// carrying that host's packets to a
    /// <see cref="ClientReplicationReceiver"/> through a
    /// <see cref="ClientTransportReplicationBridge"/>, the
    /// <see cref="ClientReplicationWorld"/> the receiver applies into, and the
    /// presentation stack that reads it — <see cref="UnitViewTickBuffer"/>,
    /// <see cref="UnitViewPool"/>, <see cref="UnitViewBinder"/>,
    /// <see cref="UnitOverlayBatcher"/>, selection, commands, minimap radar and
    /// both tactical HUD canvases.
    ///
    /// Two design rules make it testable rather than merely runnable.
    /// <list type="number">
    /// <item><description>
    /// <b>One frame loop.</b> Every wired component that would drive itself from
    /// Unity's <c>Update</c> is left disabled and stepped through
    /// <see cref="StepSimulationTick"/> and <see cref="StepPresentationFrame"/>.
    /// A driver, a camera rig and a HUD presenter that each poll the same mouse
    /// and the same clock double-step it, and an EditMode proof of a
    /// self-stepping stack proves nothing about the frame the player gets.
    /// </description></item>
    /// <item><description>
    /// <b>Nothing allocates after <see cref="Initialize"/>.</b> The scenario is
    /// built once, the pool is warmed to the exact per-archetype counts, the
    /// bridge's decode sinks are pre-sized past a full-roster packet, and every
    /// steady-state method here works on pre-allocated arrays.
    /// </description></item>
    /// </list>
    ///
    /// Headless safety: <c>-batchmode -nographics</c> is a supported target. The
    /// HUD stack, the pool and the replication pipeline all run without a GPU;
    /// only <see cref="DrawOverlaysDirect"/> needs one, and it is gated on
    /// <c>createVisuals</c>.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class TacticalVerticalSliceRunner : MonoBehaviour
    {
        /// <summary>The OD-28 profile: 400 units on one battlefield.</summary>
        public const int DefaultUnitCount = 400;

        /// <summary>
        /// Two units is the smallest honest slice: one army on each side, so a
        /// match can reach a terminal outcome and a command can have an owner
        /// and a target.
        /// </summary>
        public const int MinUnitCount = 2;

        /// <summary>
        /// The battlefield is OD-27's 400 × 400 m, and the two armies start in
        /// opposite quadrants of it, in millimetres: southwest for the local
        /// player, northeast for the enemy.
        /// </summary>
        public const int FriendlyQuadrantMinMillimetres = -160_000;
        public const int FriendlyQuadrantMaxMillimetres = -40_000;
        public const int EnemyQuadrantMinMillimetres = 40_000;
        public const int EnemyQuadrantMaxMillimetres = 160_000;

        /// <summary>Prototype balance, duplicated from the legacy controller so the slice fights with the same numbers.</summary>
        public static readonly CombatStats DefaultUnitStats =
            new CombatStats(maximumHealth: 100, damage: 25, rangeMm: 7000, cooldownTicks: 10);

        /// <summary>Movement per authoritative tick, equal to the tick buffer's extrapolation ceiling.</summary>
        public const int MovementPerTickMillimetres = UnitViewTickBuffer.DefaultMaxStepPerTickMm;

        /// <summary>
        /// Where each army converges when the slice is told to march. The two
        /// points are fourteen metres apart because that is what puts the
        /// formations inside <see cref="SimulationConstants.AutoAcquireRangeMm"/>:
        /// armies ordered to the same quadrant corner would park both sides just
        /// out of contact and the battle would never start.
        /// </summary>
        private static readonly WorldPointMm FriendlyMarchDestination = new WorldPointMm(5_000, 5_000);
        private static readonly WorldPointMm EnemyMarchDestination = new WorldPointMm(-5_000, -5_000);

        /// <summary>
        /// OD-27's half-extent in metres, derived by an exact division rather
        /// than by multiplying millimetres by 0.001f: this number is compared for
        /// equality against the camera's map bounds and the ground mesh, and a
        /// float that is 199.99999 fails an equality nobody can read off the
        /// two-decimal report.
        /// </summary>
        private const float MapHalfExtentMetres = MinimapBounds.DefaultHalfExtentMillimetres / 1000f;

        private const int FormationColumns = 10;
        private const int FormationSpacingMillimetres = 3200;
        private const int MaxOrderBatch = SimulationConstants.MaxSelectedEntities;
        private const int CameraOverviewHeightMetres = 150;
        private const int GroundTiles = 8;

        /// <summary>
        /// How long the slice will wait for the baseline keyframe: enough ticks
        /// for the request, the paced slices of the largest legal roster and the
        /// acknowledgement, in exchange for a few tens of milliseconds of
        /// initialization in a full-capacity match.
        /// </summary>
        private const int BaselineConvergenceTicks = 256;

        // Wiring the runner owns.
        private LocalMatchHost _host;
        private ServerReplicationEmitter _emitter;
        private FogOfWarReplicationFilter _visibilityFilter;
        private CorpseReapSnapshotSource _snapshotSource;
        private LocalReplicationLoopback _loopback;
        private RemoteSliceSession _remoteSession;
        private NetworkHudPresenter _networkHud;

        // The seams the replication loop actually runs on. With no injection they are the
        // loopback itself; with one they are whatever the caller supplied, and every wire
        // below keeps addressing the interfaces rather than the in-process shortcut.
        private IReplicationTransport _transport;
        private IReplicationUplink _uplink;

        private ClientReplicationReceiver _receiver;
        private ClientTransportReplicationBridge _bridge;
        private PlayerStateSource _playerState;
        private OwnedBuildingStateSource _buildingStates;
        private SupplyDockStateSource _dockState;
        private ClientReplicationWorld _world;
        private IBlueprintCatalog _blueprints;
        private UnitCatalog _catalog;
        private UnitViewTickBuffer _tickBuffer;
        private UnitViewPool _viewPool;
        private UnitViewBinder _binder;
        private UnitOverlayBatcher _overlayBatcher;
        private UnitSelectionController _selection;
        private UnitCommandChannelSink _commandSink;
        private ICommandChannel _commandChannel;
        private TacticalHudPointerBlocker _pointerBlocker;
        private MinimapRadarModel _radarModel;
        private SelectionHudState _selectionHudModel;
        private BuildingPlacementController _placementController;
        private BuildingPlacementGhostView _ghostView;
        private BuildMenuPresenter _buildMenu;
        private ProductionMenuPresenter _productionMenu;

        // Components: the runner steps all of these itself.
        private UnitSelectionDriver _selectionDriver;
        private SelectionMarqueePresenter _marqueePresenter;
        private MinimapInteractionController _minimapInteraction;
        private PermanentHudPresenter _permanentHud;
        private SelectionHudPresenter _selectionHud;
        private ResourceEconomyHudPresenter _resourceHud;
        private RtsCameraController _cameraController;
        private RtsInputManager _inputManager;
        private Camera _viewportCamera;

        // A rig and a pointer the slice borrows from the scene are not the slice's to
        // leave rewired, so their pre-slice state is captured before it is overwritten.
        private bool _ownsInputManager;
        private bool _savedCameraEnabled;
        private Rect _savedMapBounds;
        private float _savedMinHeight;
        private float _savedMaxHeight;
        private float _savedMinPitch;
        private float _savedMaxPitch;
        private bool _savedInputMockMode;

        // Content created for visuals, tracked so teardown releases native objects.
        private GameObject _ownedCameraObject;
        private GameObject _contentRoot;
        private GameObject _prototypeRoot;
        private Mesh _groundMesh;
        private Material _groundMaterial;
        private Mesh _dockPlatformMesh;
        private Mesh _dockContainerMesh;
        private Material[] _dockMaterials;
        private sbyte[] _dockVisualStates;
        private Mesh[] _unitMeshes;
        private Material[] _unitMaterials;
        private int _nextMeshSlot;
        private Material _overlayMaterial;
        private bool _ownsOverlayMaterial;
        private Mesh _overlayRingMesh;
        private Mesh _overlayBarMesh;
        private int _overlayRingPassIndex = -1;
        private int _overlayBarPassIndex = -1;
        private bool _overlayResourcesUsable;
        private CommandBuffer _overlayCommandBuffer;
        private UnitOverlayRenderPass.OverlayChunkBuffers[] _ringChunks;
        private UnitOverlayRenderPass.OverlayChunkBuffers[] _barChunks;

        // Match identity and roster, resolved once at initialization.
        private MatchRosterMode _rosterMode = MatchRosterMode.PrototypeArmies;
        private MatchTopologyMode _topologyMode = MatchTopologyMode.Skirmish1v1;
        private MatchId _match;
        private SessionId _localSession;
        private SessionId _enemySession;
        private PlayerId _localPlayer;
        private PlayerId _enemyPlayer;
        private ClientSession _clientSession;
        private EntityId[] _friendlyEntities = Array.Empty<EntityId>();
        private EntityId[] _enemyEntities = Array.Empty<EntityId>();
        private int[] _entityCountByKind = new int[UnitKinds.Count];
        private uint[] _nextSequenceByPlayer = new uint[SimulationConstants.MaxPlayers + 1];

        private double _clockSeconds;
        private ulong _lastCapturedTick;
        private int _friendlyAliveCount;
        private int _enemyAliveCount;
        private bool _isInitialized;
        private bool _createVisuals;
        private bool _autoStartRealTime = true;
        private bool _remotePoolWarmed;
        private bool _selectionResyncPending;
        private int _unitCount;

        /// <summary>
        /// Which authority this slice runs against (Phase 4, step 4.2). The
        /// default is the in-process loopback every earlier step ran.
        /// </summary>
        public SliceNetworkMode NetworkMode { get; private set; } = SliceNetworkMode.LocalLoopback;

        /// <summary>
        /// Which starting roster this slice plays (ТЗ 6.1-D): for the loopback
        /// host it decides what gets provisioned, and for a dedicated client it
        /// decides how the view pool is planned. <c>RtsStartingBase</c> plays the
        /// real RTS match: faction HQ, builder, starting cash.
        ///
        /// Enforced set-before-initialize. This is not a style rule: the warm-up inside
        /// <see cref="Initialize"/> and <see cref="InitializeDedicatedClient"/> reads
        /// this value to decide whether to pre-create views for the archetypes the
        /// starting roster does not carry yet (buildings from the build menu). Setting
        /// it afterwards succeeded silently and left the pool empty for unit kind 5,
        /// so the first Supply Center the player placed was refused by OD-26 and
        /// stayed invisible — the live-playtest report of ТЗ 6.1-D.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The slice is already initialized: the pool was planned from the previous
        /// value and cannot be re-planned without a <see cref="Shutdown"/>.
        /// </exception>
        public MatchRosterMode RosterMode
        {
            get => _rosterMode;
            set
            {
                if (_isInitialized)
                {
                    throw new InvalidOperationException(
                        $"{nameof(RosterMode)} must be set before {nameof(Initialize)} or " +
                        $"{nameof(InitializeDedicatedClient)}: the view pool is planned from it. " +
                        $"Call {nameof(Shutdown)} first to re-arm the slice with another roster.");
                }

                _rosterMode = value;
            }
        }

        /// <summary>
        /// Match topology the client presents (review follow-up 3B-2 P1): a
        /// dedicated client must be told whether it joined the 1v1 skirmish or
        /// the 2v2 team match, because starting docks exist exclusively in
        /// <see cref="MatchRosterMode.RtsStartingBase"/> +
        /// <see cref="MatchTopologyMode.Skirmish1v1"/>. Enforced
        /// set-before-initialize like <see cref="RosterMode"/>: dock visuals
        /// and placement footprints are created during presentation setup.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// The slice is already initialized; call <see cref="Shutdown"/> first.
        /// </exception>
        public MatchTopologyMode TopologyMode
        {
            get => _topologyMode;
            set
            {
                if (_isInitialized)
                {
                    throw new InvalidOperationException(
                        $"{nameof(TopologyMode)} must be set before {nameof(Initialize)} or " +
                        $"{nameof(InitializeDedicatedClient)}: dock presentation is configured " +
                        $"from it. Call {nameof(Shutdown)} first to re-arm the slice.");
                }

                _topologyMode = value;
            }
        }

        /// <summary>
        /// True only for the exact configuration that provisions starting
        /// SupplyDocks on the server: <see cref="MatchRosterMode.RtsStartingBase"/>
        /// combined with <see cref="MatchTopologyMode.Skirmish1v1"/>. Both dock
        /// visuals and placement blocking are gated on this single predicate;
        /// the client never infers docks from packet traffic.
        /// </summary>
        public bool SupplyDocksEnabled =>
            _rosterMode == MatchRosterMode.RtsStartingBase &&
            _topologyMode == MatchTopologyMode.Skirmish1v1;

        /// <summary>Remote session in <see cref="SliceNetworkMode.DedicatedClient"/>, otherwise null.</summary>
        public RemoteSliceSession RemoteSession => _remoteSession;

        /// <summary>Network slot model fed with the session's RTT and connection status.</summary>
        public NetworkHudPresenter NetworkHud => _networkHud;

        /// <summary>Null in <see cref="SliceNetworkMode.DedicatedClient"/>: there is no local server.</summary>
        public LocalMatchHost Host => _host;

        public ServerReplicationEmitter Emitter => _emitter;

        public LocalReplicationLoopback Loopback => _loopback;

        /// <summary>
        /// The downlink the host's emitter sends through. This is the loopback unless
        /// <see cref="Initialize"/> was handed an external seam, and it is null before
        /// initialization and after <see cref="Shutdown"/>.
        /// </summary>
        public IReplicationTransport Transport => _transport;

        /// <summary>The uplink the replication bridge sends feedback through.</summary>
        public IReplicationUplink Uplink => _uplink;

        public ClientReplicationReceiver Receiver => _receiver;

        public ClientTransportReplicationBridge Bridge => _bridge;

        /// <summary>
        /// The synced credit balance the placement mode and build menu gate on.
        /// Fail-closed: until the first valid snapshot lands, the client
        /// assumes it cannot afford anything. The local slice reads the same
        /// contract straight from the authoritative MatchServer, so its
        /// buttons never stay grey from a missing network-only source.
        /// </summary>
        public int LocalCredits =>
            _playerState != null && _playerState.HasState ? _playerState.Credits : 0;

        public ClientReplicationWorld World => _world;

        public UnitCatalog Catalog => _catalog;

        public UnitViewTickBuffer TickBuffer => _tickBuffer;

        public UnitViewPool ViewPool => _viewPool;

        public UnitViewBinder Binder => _binder;

        public UnitOverlayBatcher OverlayBatcher => _overlayBatcher;

        public UnitSelectionController Selection => _selection;

        public UnitCommandChannelSink CommandSink => _commandSink;

        public ICommandChannel CommandChannel => _commandChannel;

        public UnitSelectionDriver SelectionDriver => _selectionDriver;

        public SelectionMarqueePresenter MarqueePresenter => _marqueePresenter;

        public TacticalHudPointerBlocker PointerBlocker => _pointerBlocker;

        public MinimapRadarModel RadarModel => _radarModel;

        public MinimapInteractionController MinimapInteraction => _minimapInteraction;

        public PermanentHudPresenter PermanentHud => _permanentHud;

        public SelectionHudState SelectionHudModel => _selectionHudModel;

        public SelectionHudPresenter SelectionHud => _selectionHud;

        public ResourceEconomyHudPresenter ResourceHud => _resourceHud;

        /// <summary>The blueprint catalog the placement mode and build menu list from.</summary>
        public IBlueprintCatalog Blueprints => _blueprints;

        public BuildingPlacementController PlacementController => _placementController;

        public BuildingPlacementGhostView PlacementGhost => _ghostView;

        public BuildMenuPresenter BuildMenu => _buildMenu;

        public ProductionMenuPresenter ProductionMenu => _productionMenu;

        public RtsCameraController CameraController => _cameraController;

        public RtsInputManager InputManager => _inputManager;

        public Camera ViewportCamera => _viewportCamera;

        public ClientSession LocalSession => _clientSession;

        public PlayerId LocalPlayer => _localPlayer;

        public PlayerId EnemyPlayer => _enemyPlayer;

        public SessionId EnemySession => _enemySession;

        public MatchId Match => _match;

        /// <summary>The roster size the slice was initialized with.</summary>
        public int UnitCount => _unitCount;

        /// <summary>Live units this side of the battle, read from the replicated world.</summary>
        public int FriendlyAliveCount => _friendlyAliveCount;

        /// <summary>
        /// Live units on the other side. Every owner that is not the local
        /// player counts: on a two-army slice that is the enemy, and ownership
        /// comes from the replicated record rather than from a view guess.
        /// </summary>
        public int EnemyAliveCount => _enemyAliveCount;

        public int ReapedCorpseCount => _snapshotSource?.ReapedCount ?? 0;

        /// <summary>
        /// Authoritative tick the presentation should act on: the local
        /// host's tick, or in a dedicated client the tick of the last applied
        /// replication packet (there is no local server to ask).
        /// </summary>
        public ulong CurrentTick => _host != null ? _host.CurrentTick : _receiver?.LastAppliedTick ?? 0ul;

        public double RenderTick => _tickBuffer?.RenderTick ?? 0.0;

        /// <summary>Unified owner private-state source (remote bridge or local server).</summary>
        public PlayerStateSource PlayerState => _playerState;

        /// <summary>Authoritative supply-dock depletion source (local or remote).</summary>
        public SupplyDockStateSource DockState => _dockState;

        /// <summary>Number of procedural starting-dock visuals built (0 outside RTS visuals).</summary>
        public int SupplyDockVisualCount => _dockMaterials?.Length ?? 0;

        /// <summary>Unified owned-building status source shared by menu and controller.</summary>
        public OwnedBuildingStateSource BuildingStates => _buildingStates;

        public bool IsInitialized => _isInitialized;

        public bool CreatesVisuals => _createVisuals;

        /// <summary>
        /// Builds and runs the whole slice: scenario, host, replication loop,
        /// presentation and HUD, then advances ticks until the baseline
        /// keyframe has installed every unit in the client world.
        /// </summary>
        /// <param name="unitCount">Units in the match, split between the two armies.</param>
        /// <param name="createVisuals">
        /// Build procedural hull, turret and ground meshes. Off, the pool creates
        /// its placeholder views and the slice runs headless with nothing to see;
        /// the overlays, the radar and the HUD are still wired either way.
        /// </param>
        /// <param name="autoStartRealTime">
        /// Hand the authoritative tick schedule to the host's
        /// <see cref="TickDriver"/>. Off leaves it manual, which is what
        /// <see cref="StepSimulationTick"/> requires.
        /// </param>
        /// <param name="enemyAutoAcquire">
        /// Whether the enemy army picks its own targets inside
        /// <see cref="SimulationConstants.AutoAcquireRangeMm"/>. The local army is
        /// always player-driven, so this is what makes the slice defensive or inert.
        /// </param>
        /// <param name="transport">
        /// The downlink the host's emitter sends through. Supplying a seam together
        /// with <paramref name="uplink"/> replaces the in-process
        /// <see cref="LocalReplicationLoopback"/>; supplying neither keeps it. The
        /// pair is all-or-nothing because one half of the loop without the other
        /// leaves the slice holding a bridge it cannot feed.
        /// </param>
        /// <param name="uplink">
        /// The uplink the replication bridge sends feedback through. It belongs to
        /// the same transport as <paramref name="transport"/>: the seam that owns
        /// the connection is the one that raises the session-attachment events and
        /// accepts the acknowledgements on the way back.
        /// </param>
        public void Initialize(
            int unitCount = DefaultUnitCount,
            bool createVisuals = true,
            bool autoStartRealTime = true,
            bool enemyAutoAcquire = true,
            IReplicationTransport transport = null,
            IReplicationUplink uplink = null)
        {
            if (_isInitialized)
            {
                throw new InvalidOperationException(
                    "the tactical vertical slice is already initialized; call Shutdown first");
            }

            // The replication world is provisioned for 4096, but the server refuses a
            // roster above SimulationConstants.MaxUnitsPerMatch, so the slice must not
            // advertise a ceiling it cannot start: an over-capacity request has to fail
            // here as ArgumentOutOfRangeException rather than escape InitializeMatch as an
            // InvalidOperationException through SessionManager's Try-shaped API.
            var maxCapacity = Math.Min(
                ClientReplicationWorld.DefaultCapacity,
                SimulationConstants.MaxUnitsPerMatch);
            if (unitCount < MinUnitCount || unitCount > maxCapacity)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(unitCount),
                    $"a tactical vertical slice needs between {MinUnitCount} and {maxCapacity} units.");
            }

            if ((transport == null) != (uplink == null))
            {
                throw new ArgumentException(
                    "an external replication seam needs both a transport and an uplink: " +
                    "one without the other leaves half of the loop unwired.");
            }

            NetworkMode = SliceNetworkMode.LocalLoopback;
            _autoStartRealTime = autoStartRealTime;
            _transport = transport;
            _uplink = uplink;
            _unitCount = unitCount;
            _createVisuals = createVisuals;

            var friendlyCount = (unitCount + 1) / 2;
            var enemyCount = unitCount - friendlyCount;

            BuildHost(friendlyCount, enemyCount);
            AttachReplication();
            BuildPresentation();
            StartMatch(friendlyCount, enemyCount, enemyAutoAcquire);
            BuildInterface();
            ReplicateUntilBaseline(unitCount);

            if (autoStartRealTime)
            {
                _host.StartRealTime();
            }

            _isInitialized = true;
        }

        /// <summary>
        /// Builds a slice whose authority is a dedicated server (Phase 4, step
        /// 4.2, OD-38). No local <see cref="LocalMatchHost"/> exists: the
        /// receiver, world, bridge and command channel all belong to
        /// <paramref name="session"/>, and every position and tick comes from
        /// its replication stream.
        ///
        /// The session may already be established or still be connecting; in
        /// the latter case identity and the selection's local player are bound
        /// when the server's accept arrives.
        /// </summary>
        public void InitializeDedicatedClient(
            RemoteSliceSession session,
            bool createVisuals = true,
            bool autoStartRealTime = true)
        {
            if (_isInitialized)
            {
                throw new InvalidOperationException(
                    "the tactical vertical slice is already initialized; call Shutdown first");
            }

            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            NetworkMode = SliceNetworkMode.DedicatedClient;
            _autoStartRealTime = autoStartRealTime;
            _createVisuals = createVisuals;
            _unitCount = 0;

            _remoteSession = session;
            _uplink = session.Uplink;
            _receiver = session.Receiver;
            _world = session.World;
            _bridge = session.Bridge;
            _commandChannel = session.CommandChannel;
            _commandSink = new UnitCommandChannelSink(_commandChannel);

            // The whole point of the mode: nothing local to simulate against.
            _host = null;
            _loopback = null;
            _transport = null;

            _networkHud = new NetworkHudPresenter();
            _networkHud.BindCoordinator(_remoteSession.ReconnectCoordinator);

            var pauseOverlayGo = CreateWiredGameObject("Tactical Pause Overlay");
            var pauseOverlay = pauseOverlayGo.AddComponent<TacticalPauseOverlay>();
            _networkHud.BindView(pauseOverlay);

            _remoteSession.RttUpdated += HandleRemoteRttUpdated;
            _remoteSession.Connected += HandleRemoteConnected;
            _remoteSession.Disconnected += HandleRemoteDisconnected;

            BuildPresentation();
            BuildInterface();

            // The session may already hold a baseline (a runner attached to a
            // live match): the roster is known now, so warm before the first
            // Render instead of waiting for a capture that already happened.
            if (_world.LiveCount > 0)
            {
                _remotePoolWarmed = true;
                WarmReplicatedPool();
            }

            if (_remoteSession.Endpoint.State == ClientTransportState.Established)
            {
                HandleRemoteConnected();
            }

            _isInitialized = true;
        }

        /// <summary>
        /// One dedicated-client network frame: pump the session (endpoint,
        /// replication bridge, feedback and the 1 Hz ping), then capture the
        /// applied tick into the presentation buffer exactly like the local
        /// loopback path does after its host tick.
        /// </summary>
        public void PumpNetwork(long nowMs)
        {
            EnsureInitialized();
            if (NetworkMode != SliceNetworkMode.DedicatedClient || _remoteSession == null)
            {
                throw new InvalidOperationException(
                    "PumpNetwork needs a slice initialized in DedicatedClient mode");
            }

            // Audit followup 3A P2: advance the sink's monotonic deadline
            // before the session pumps incoming ACKs, so an answer that arrives
            // at or after the deadline cannot be accepted by the old ordering.
            _commandSink?.Pump(nowMs);
            _remoteSession.Pump(nowMs);
            CaptureReplicatedTick();
        }

        /// <summary>
        /// Advances exactly one authoritative tick and the replication it
        /// produces: the host simulates, the emitter streams, the loopback
        /// delivers, the receiver applies, and the tick buffer captures the
        /// world when the applied tick moved.
        /// </summary>
        public void StepSimulationTick()
        {
            EnsureInitialized();
            if (NetworkMode == SliceNetworkMode.DedicatedClient)
            {
                throw new InvalidOperationException(
                    "a dedicated client has no local tick to advance; its authority is the server");
            }

            EnsureManualTickDriver();
            AdvanceOneTick();
        }

        /// <summary>
        /// The tick itself: simulate, then move the packets the tick produced.
        /// Kept apart from the public entry point because initializing the slice
        /// runs ticks before the slice counts as initialized — asking a runner
        /// to assert its own readiness mid-construction is how a constructor
        /// throws at the thing it is trying to build.
        /// </summary>
        private void AdvanceOneTick()
        {
            _clockSeconds += SimulationConstants.ServerTickDurationSeconds;
            _host.TickOnce();
            PumpReplication();
        }

        private void EnsureManualTickDriver()
        {
            if (_host.TickDriverMode != TickDriverMode.Manual)
            {
                throw new InvalidOperationException(
                    "the host is pacing its own ticks; StepSimulationTick needs a manual TickDriver");
            }
        }

        /// <summary>
        /// One presentation frame for the whole slice, in the order the layers
        /// require: the pointer is sampled, the camera settles, views sample the tick
        /// buffer, the driver reads the pointer against the settled camera, the overlay
        /// batch is built from the positions that sampling just wrote, and only then do
        /// the two HUD canvases refresh.
        ///
        /// The input manager steps first because everything below reads the state it
        /// produces: a rig and a driver that consume last frame's pointer sample the mouse
        /// one frame behind wherever the player actually moved it, and a drag started this
        /// frame is not visible to the gate deciding it.
        ///
        /// There is no render-tick argument because there is nothing to pass:
        /// the render clock belongs to <see cref="UnitViewTickBuffer"/> and is
        /// advanced by <see cref="UnitViewBinder.Render"/>, which reads
        /// <see cref="TickBuffer"/> afterwards.
        /// </summary>
        public void StepPresentationFrame(float deltaTimeSeconds, double unscaledTimeSeconds)
        {
            EnsureInitialized();

            // Keep the command sink on the same monotonic timeline before input
            // can submit a new attempt this frame (audit followup 3A P2).
            _commandSink?.Pump(ClockMilliseconds);

            // Mock mode short-circuits this, so a headless slice steps nothing it is not
            // told to; a played one reads the hardware once, before its readers run.
            _inputManager.ManualUpdate(deltaTimeSeconds);

            _cameraController.ManualUpdate(deltaTimeSeconds);
            _binder.Render(deltaTimeSeconds);
            RefreshPlayerState();

            // Only now can the rings be restored: the keyframe handler released every
            // view, and this Render is the first call that rebinds them from the pool.
            if (_selectionResyncPending)
            {
                _selectionResyncPending = false;
                _selection?.ResyncSelectionViews();
            }

            // Commands land on the next tick, the same contract the legacy
            // controller keeps (ADR-007), and both pointer paths read it here.
            // A dedicated client is behind the server by its RTT and applies
            // ticks later still, so it asks for a tick far enough ahead that
            // the command is not stale on arrival (OD-47).
            var requestedTick = CurrentTick + 1ul + CalculateLeadTicks();
            _selectionDriver.RequestedTick = requestedTick;
            _minimapInteraction.RequestedTick = requestedTick;
            _permanentHud.RequestedTick = requestedTick;

            if (_permanentHud.TryGetMinimapScreenRect(out var minimapRectPx))
            {
                _minimapInteraction.SetMinimapScreenRect(minimapRectPx);
            }

            _selectionDriver.ManualUpdate(unscaledTimeSeconds);

            // The placement mode reads the pointer the driver just sampled and, while
            // it owns the battlefield click, the driver is told to stand down from
            // issuing orders — a right click cancels the ghost, it does not also
            // march the builder. The build menu mirrors the single-selected-builder
            // state, its buttons greyed by the synced credit balance.
            if (_placementController != null)
            {
                _placementController.SetProjector(_selectionDriver.PointerProjector);
                _placementController.ManualUpdate(requestedTick, LocalCredits);
                _selectionDriver.IsPointerInputOwnedByModalMode = _placementController.IsPlacing;

                var hasBuilder = BuildingPlacementController.TryGetSingleSelectedBuilder(
                    _selection, _world, out var placementBuilder, out var placementBlueprint);
                _buildMenu?.Sync(
                    hasBuilder, placementBuilder,
                    placementBlueprint.DeduceFaction(), LocalCredits);
            }

            // The production menu mirrors the single selected unit: a completed
            // factory or barracks raises the unit buttons and queue readout, a
            // building frame raises the construction cancel. The queue state comes
            // out of the bridge's latest player-state digest.
            if (_productionMenu != null)
            {
                _productionMenu.RequestedTick = requestedTick;
                ClientUnitState selectedState = default;
                var hasSingle = _selection.SelectedCount == 1 &&
                    _world.TryGetSlotState(_selection.GetSelectedSlot(0), out selectedState) &&
                    selectedState.Owner == _localPlayer && selectedState.Health > 0;
                var info = hasSingle && _buildingStates != null
                    ? _buildingStates.Resolve(selectedState.Entity)
                    : default;
                var status = hasSingle
                    ? info.Status
                    : OwnedBuildingStatus.DestroyedOrAbsent;
                PlayerQueueDigestEntry digest = default;
                var hasDigest = hasSingle &&
                    _playerState != null &&
                    _playerState.TryGetDigest(selectedState.Entity, out digest);
                _productionMenu.Sync(
                    hasSingle, selectedState.Entity, selectedState.Blueprint,
                    status, info.ProgressMilli, LocalCredits, hasDigest, digest);
            }

            _overlayBatcher.BuildBatches(_binder, _cameraController.transform.rotation);
            _permanentHud.ManualUpdate(unscaledTimeSeconds);
            _selectionHud.ManualUpdate();
            if (_resourceHud != null)
            {
                if (_playerState != null && _playerState.IsLocal &&
                    _playerState.TryGetPayload(out var localPayload))
                {
                    _resourceHud.UpdateFromPayload(localPayload);
                }
                else
                {
                    _resourceHud.UpdateFromBridge(_bridge);
                }
            }

            _networkHud?.AdvanceRealTime(deltaTimeSeconds);
        }

        private void RefreshPlayerState()
        {
            if (_playerState == null)
            {
                return;
            }

            if (_playerState.IsLocal)
            {
                _playerState.RefreshLocal();
            }

            SyncSupplyDockVisuals();

            if (_buildingStates != null)
            {
                _buildingStates.LocalPlayerId = _localPlayer;
                _buildingStates.WorldTick = CurrentTick;
            }
        }

        /// <summary>
        /// Draws the built overlay batches into the frame of the camera they are seen
        /// through, for a Play Mode session whose active URP asset has no
        /// <see cref="UnitOverlayRendererFeature"/> on its renderer. When the feature is
        /// live it owns these batches and drawing here too would be the double-draw the
        /// legacy prototype bars still suffer from, so this returns without touching them.
        ///
        /// It reuses the render pass's own chunking: an instanced draw reads the
        /// first <c>count</c> entries of the array it is handed, so a batch past
        /// the shader's instance ceiling has to be copied down per draw.
        ///
        /// <b>Why the pipeline's camera-end callback rather than <c>LateUpdate</c>.</b>
        /// <c>LateUpdate</c> runs before the camera renders, and the camera opens its own
        /// frame by clearing it, so a command buffer executed from there is wiped a few
        /// hundred microseconds after it was submitted — the rings and bars are built,
        /// drawn and never seen. <see cref="RenderPipelineManager.endCameraRendering"/>
        /// fires once the camera has finished with its context, onto the target that is
        /// about to be shown. This is the same slot URP's own
        /// <c>PixelPerfectCamera</c> uses.
        /// </summary>
        public void DrawOverlaysDirect()
        {
            if (!FillOverlayCommandBuffer())
            {
                return;
            }

            Graphics.ExecuteCommandBuffer(_overlayCommandBuffer);
        }

        /// <summary>
        /// <see cref="DrawOverlaysDirect()"/> for the render context that is presenting the
        /// camera right now: the commands go into that context and are submitted with it,
        /// which is what puts them in the frame rather than in front of it.
        /// </summary>
        private void DrawOverlaysDirect(ScriptableRenderContext context)
        {
            if (!FillOverlayCommandBuffer())
            {
                return;
            }

            context.ExecuteCommandBuffer(_overlayCommandBuffer);
            context.Submit();
        }

        /// <summary>
        /// Records the ring and bar chunks, and reports whether there was anything to
        /// record. False leaves the command buffer untouched — the passes that draw the
        /// overlays of a camera that is not this one's have to leave the previous
        /// camera's work alone rather than clear it.
        /// </summary>
        private bool FillOverlayCommandBuffer()
        {
            if (!_overlayResourcesUsable || _createVisuals == false || _overlayCommandBuffer == null)
            {
                return false;
            }

            var feature = UnitOverlayRendererFeature.Active;
            if (feature != null && feature.IsReady)
            {
                return false;
            }

            var ringCount = _overlayBatcher.SelectionRingCount;
            var barCount = _overlayBatcher.HealthBarCount;
            if (ringCount == 0 && barCount == 0)
            {
                return false;
            }

            var cmd = _overlayCommandBuffer;
            cmd.Clear();
            if (ringCount > 0)
            {
                DrawOverlayChunk(
                    cmd,
                    _overlayRingMesh,
                    _overlayRingPassIndex,
                    _overlayBatcher.SelectionRingMatrixBuffer,
                    _overlayBatcher.SelectionRingPropertyBuffer,
                    ringCount,
                    UnitOverlayGeometry.RingColorProperty,
                    _ringChunks);
            }

            if (barCount > 0)
            {
                DrawOverlayChunk(
                    cmd,
                    _overlayBarMesh,
                    _overlayBarPassIndex,
                    _overlayBatcher.HealthBarMatrixBuffer,
                    _overlayBatcher.HealthBarPropertyBuffer,
                    barCount,
                    UnitOverlayGeometry.HealthBarParamsProperty,
                    _barChunks);
            }

            return true;
        }

        /// <summary>
        /// Orders both armies to converge on the centre, in batches of
        /// <see cref="SimulationConstants.MaxSelectedEntities"/> per order.
        ///
        /// It goes through the host's session command path rather than through
        /// the selection and the command sink, because the enemy army is owned by
        /// a different player and the selection controller would refuse to order
        /// units it does not own. That refusal is a rule, not an obstacle: an
        /// autonomous enemy has to be commanded by its own session, which a
        /// hosted local match happens to have.
        /// </summary>
        /// <returns>The number of move orders the host accepted.</returns>
        public int IssueConvergenceMarch()
        {
            EnsureInitialized();
            EnsureLocalArmies();

            return IssueArmyOrders(
                       _localSession, _localPlayer, _friendlyEntities, GameCommandType.Move,
                       FriendlyMarchDestination, default) +
                   IssueArmyOrders(
                       _enemySession, _enemyPlayer, _enemyEntities, GameCommandType.Move,
                       EnemyMarchDestination, default);
        }

        /// <summary>
        /// Orders each army to attack a unit of the other, which is what actually
        /// starts the battle — and the reason it has to be said out loud is a rule
        /// in <see cref="MatchServer"/>: applying a move order clears the unit's
        /// automatic acquisition and its current target, so two armies that were
        /// only marched together stand fourteen metres apart and never fire.
        /// An attack order re-arms acquisition, so the melee keeps fighting after
        /// the named target dies.
        /// </summary>
        /// <param name="forLocalArmy">Order the player's units to fight.</param>
        /// <param name="forEnemyArmy">Order the autonomous army to fight.</param>
        /// <returns>The number of attack orders the host accepted.</returns>
        public int IssueEngagementOrders(
            bool forLocalArmy = true,
            bool forEnemyArmy = true)
        {
            EnsureInitialized();
            EnsureLocalArmies();

            var accepted = 0;
            if (forLocalArmy)
            {
                accepted += IssueArmyOrders(
                    _localSession, _localPlayer, _friendlyEntities, GameCommandType.Attack,
                    default, _enemyEntities[0]);
            }

            if (forEnemyArmy)
            {
                accepted += IssueArmyOrders(
                    _enemySession, _enemyPlayer, _enemyEntities, GameCommandType.Attack,
                    default, _friendlyEntities[0]);
            }

            return accepted;
        }

        /// <summary>
        /// Releases everything the slice owns: the pool's views, the meshes and
        /// materials it created, the command buffer, the HUD canvases and the
        /// camera it created. Safe to call twice, and safe to call never —
        /// <see cref="OnDestroy"/> calls it.
        /// </summary>
        public void Shutdown()
        {
            if (_remoteSession != null)
            {
                // The session is caller-owned (the runner was handed it), so it
                // is unsubscribed and forgotten, never disconnected here.
                _remoteSession.RttUpdated -= HandleRemoteRttUpdated;
                _remoteSession.Connected -= HandleRemoteConnected;
                _remoteSession.Disconnected -= HandleRemoteDisconnected;
            }

            _networkHud?.Dispose();
            _networkHud = null;

            if (_host != null)
            {
                _host.StopRealTime();
                if (_loopback != null)
                {
                    // Stops the emitter tracking this session, the same signal a
                    // client leaving a real match raises. An injected transport owns
                    // its own disconnect: this runner never opened its connection and
                    // has no interface to close it.
                    _loopback.DetachClient(TransportDisconnectReason.ClientRequested);
                }
            }

            // The receiver outlives this presentation (a dedicated client's session
            // is caller-owned): unsubscribe before Detach so a later keyframe cannot
            // reach a binder whose pool is about to be disposed.
            if (_receiver != null && _binder != null)
            {
                _receiver.KeyframeInstalled -= _binder.HandleResync;
                _receiver.KeyframeInstalled -= HandleRemoteKeyframeInstalled;
                _receiver.KeyframeInstalled -= HandleSelectionResyncRequested;
            }

            _binder?.Detach();
            _viewPool?.Dispose();
            _overlayCommandBuffer?.Dispose();
            _overlayCommandBuffer = null;

            ReleaseOverlayResources();
            ReleaseContent();

            if (_minimapInteraction != null)
            {
                _minimapInteraction.CancelDrag();
            }

            DestroyWiredComponent(_marqueePresenter);
            DestroyWiredComponent(_permanentHud);
            DestroyWiredComponent(_selectionHud);
            DestroyWiredComponent(_resourceHud);
            DestroyWiredComponent(_ghostView);
            DestroyWiredComponent(_buildMenu);
            DestroyWiredComponent(_productionMenu);
            DestroyWiredComponent(_selectionDriver);
            DestroyWiredComponent(_minimapInteraction);

            RestoreBorrowedRig();

            _binder = null;
            _viewPool = null;
            _tickBuffer = null;
            _catalog = null;
            _overlayBatcher = null;
            _selection = null;
            _selectionHudModel = null;
            _radarModel = null;
            _pointerBlocker = null;
            _marqueePresenter = null;
            _permanentHud = null;
            _selectionHud = null;
            _resourceHud = null;
            _placementController = null;
            _ghostView = null;
            _buildMenu = null;
            _productionMenu = null;
            _blueprints = null;
            _selectionDriver = null;
            _minimapInteraction = null;
            _cameraController = null;
            _viewportCamera = null;
            _inputManager = null;
            _ownsInputManager = false;
            // Symmetric release: the sink unsubscribes from CommandResultReceived
            // and SessionLost before the runner forgets the channel/session.
            _commandSink?.Dispose();
            _commandSink = null;
            _commandChannel = null;
            _bridge = null;
            _playerState = null;
            _buildingStates = null;
            _dockState = null;
            _receiver = null;
            _world = null;
            _emitter = null;
            _visibilityFilter = null;
            _snapshotSource = null;
            _host = null;
            _loopback = null;
            _remoteSession = null;
            _transport = null;
            _uplink = null;
            _clientSession = null;
            _unitCount = 0;
            _friendlyAliveCount = 0;
            _enemyAliveCount = 0;
            _lastCapturedTick = 0;
            _remotePoolWarmed = false;
            _selectionResyncPending = false;
            _clockSeconds = 0.0;
            _createVisuals = false;
            _autoStartRealTime = true;
            NetworkMode = SliceNetworkMode.LocalLoopback;
            _isInitialized = false;
        }

        /// <summary>
        /// Hands back the camera rig and the pointer this slice did not build. A rig the
        /// runner created goes to the axe with the rest of its content, so only the
        /// adopted one has a state to return; an input manager the runner added to its own
        /// root is destroyed with the component list rather than rewired.
        /// </summary>
        private void RestoreBorrowedRig()
        {
            if (_cameraController != null && _ownedCameraObject == null)
            {
                // The height and pitch setters clamp against each other, so the wide
                // end of each pair goes back first: a minimum restored while the
                // slice's maximum still stands would be clipped and the original lost.
                _cameraController.MaxHeight = _savedMaxHeight;
                _cameraController.MinHeight = _savedMinHeight;
                _cameraController.MaxPitch = _savedMaxPitch;
                _cameraController.MinPitch = _savedMinPitch;
                _cameraController.MapBounds = _savedMapBounds;
                _cameraController.enabled = _savedCameraEnabled;
            }

            if (_inputManager != null)
            {
                if (_ownsInputManager)
                {
                    DestroyContentObject(_inputManager);
                }
                else
                {
                    // Mock inputs the driver last set would otherwise steer the next
                    // reader of the same shared manager.
                    _inputManager.ResetMockInputs();
                    _inputManager.SetMockMode(_savedInputMockMode);
                }
            }
        }

        private void Update()
        {
#if !UNITY_SERVER
            if (!_isInitialized)
            {
                return;
            }

            if (NetworkMode == SliceNetworkMode.DedicatedClient)
            {
                // The session owns the connection; this loop only pumps it and
                // presents what the server already decided. A manual-testing
                // slice (autoStartRealTime false) is stepped by its caller.
                if (!_autoStartRealTime || _remoteSession == null)
                {
                    return;
                }

                _clockSeconds = _remoteSession.Clock.NowMs / 1000.0;

                // RemoteSliceSession.Pump owns the OD-20 countdown clock.
                PumpNetwork(_remoteSession.Clock.NowMs);
                StepPresentationFrame(Time.unscaledDeltaTime, Time.unscaledTimeAsDouble);
                HandleDigitHotkeys();
                return;
            }

            if (_host.TickDriverMode != TickDriverMode.RealTime)
            {
                return;
            }

            // [M] is the sandbox's single key for "start the battle": it sends both armies
            // to the centre and re-arms acquisition on each other, which is the one input a
            // tester needs, because the slice opens on 400 units standing still — the march
            // points are 14 m apart inside an 18 m auto-acquire range, so a slice that
            // opened fighting would end before anyone could give an order.
            //
            // Mock mode gates it rather than the null check alone: a slice whose pointer is
            // pinned by a test stays pinned, so a measured frame is still decided by what the
            // test sets and not by whatever someone types into the editor meanwhile. A
            // dedicated client has no local armies to command, so [M] is loopback-only.
            if (!_inputManager.IsMockMode)
            {
                var keyboard = UnityEngine.InputSystem.Keyboard.current;
                if (keyboard != null && keyboard.mKey.wasPressedThisFrame)
                {
                    IssueConvergenceMarch();
                    IssueEngagementOrders();
                }
            }

            _clockSeconds += Time.unscaledDeltaTime;
            _host.AdvanceRealTime(Time.unscaledDeltaTime);
            PumpReplication();
            StepPresentationFrame(Time.unscaledDeltaTime, Time.unscaledTimeAsDouble);
            HandleDigitHotkeys();
#endif
        }

        /// <summary>
        /// Digits 1..4 fire the slot of whichever menu is up (ТЗ 6.1-D): the build
        /// menu starts placement of that building, the production menu orders that
        /// unit. Same mock-mode gate as the [M] hotkey above — a test-pinned slice
        /// stays pinned. The keyboard read is here; the decision logic lives in the
        /// presenters' Try*BySlot methods, which the tests exercise directly.
        /// </summary>
        private void HandleDigitHotkeys()
        {
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            if (keyboard == null)
            {
                return;
            }

            var buildVisible = _buildMenu != null && _buildMenu.IsVisible;
            var productionVisible = _productionMenu != null && _productionMenu.IsVisible;
            for (var slot = 0; slot < 6; slot++)
            {
                var pressed = slot switch
                {
                    0 => keyboard.digit1Key.wasPressedThisFrame,
                    1 => keyboard.digit2Key.wasPressedThisFrame,
                    2 => keyboard.digit3Key.wasPressedThisFrame,
                    3 => keyboard.digit4Key.wasPressedThisFrame,
                    4 => keyboard.digit5Key.wasPressedThisFrame,
                    _ => keyboard.digit6Key.wasPressedThisFrame,
                };

                if (!pressed)
                {
                    continue;
                }

                if (buildVisible)
                {
                    // Build menu pages hold six slots (1-6), current page.
                    _buildMenu.TryStartPlacementBySlot(slot);
                }
                else if (productionVisible && slot < 4)
                {
                    // Production pages hold four slots (1-4), current page.
                    _productionMenu.TryOrderUnitBySlot(slot);
                }
            }
        }

        /// <summary>
        /// Subscribes to the pipeline's camera-end callback, which is where the overlays
        /// have to be drawn: see <see cref="DrawOverlaysDirect()"/>.
        ///
        /// Declared rather than inferred from <c>LateUpdate</c> because a frame that runs
        /// before the camera renders is a frame that gets cleared by it.
        /// </summary>
        private void OnEnable()
        {
            RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
        }

        private void OnDisable()
        {
            // The callback is a static one, so a slice that unsubscribed on nothing would
            // leave this handler in the pipeline's list: the next camera frame would call
            // into a runner that has already shut its match down.
            RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
        }

        /// <summary>
        /// Draws this slice's overlays onto the camera they were built for. Every other
        /// camera in the frame — a reflection probe, a second view, the scene view — gets
        /// left alone, because the batches describe what <see cref="ViewportCamera"/>
        /// looks at and drawing them twice would stack a second set of rings on the first.
        /// </summary>
        private void OnEndCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            if (camera != _viewportCamera)
            {
                return;
            }

            DrawOverlaysDirect(context);
        }

        private void OnDestroy() => Shutdown();

        private void EnsureInitialized()
        {
            if (!_isInitialized)
            {
                throw new InvalidOperationException(
                    "the tactical vertical slice has not been initialized");
            }
        }

        private void EnsureLocalArmies()
        {
            if (NetworkMode == SliceNetworkMode.DedicatedClient)
            {
                throw new InvalidOperationException(
                    "a dedicated client has no local armies to order; commands go through the selection");
            }
        }

        /// <summary>
        /// How many ticks ahead of the last applied tick a command should be
        /// requested for, accounting for the presentation's play-out delay,
        /// network transit and input frame quantization (ADR-014, OD-41).
        /// The caller adds the usual one-tick lead on top.
        /// </summary>
        private ulong CalculateLeadTicks()
        {
            if (NetworkMode != SliceNetworkMode.DedicatedClient || _remoteSession == null)
            {
                return 0ul;
            }

            var tickMilliseconds = SimulationConstants.ServerTickDurationSeconds * 1000.0;
            var oneWayMilliseconds = _remoteSession.SmoothedRttMs * 0.5;
            var oneWayTicks = (ulong)Math.Ceiling(oneWayMilliseconds / tickMilliseconds);
            var renderDelayTicks = (ulong)Math.Ceiling(_tickBuffer?.RenderDelayTicks ?? 0.0);

            // +2 safety margin for input frame quantization and one tick race
            return renderDelayTicks + oneWayTicks + 2ul;
        }

        /// <summary>
        /// Warms the view pool on the first baseline of a dedicated client.
        /// The bootstrap attaches the runner before the handshake, so the
        /// initialization-time roster is empty; without this the 400-unit
        /// visuals would instantiate lazily on the keyframe.
        /// </summary>
        private void HandleRemoteKeyframeInstalled(ulong tick)
        {
            if (NetworkMode != SliceNetworkMode.DedicatedClient ||
                _remotePoolWarmed ||
                _world == null ||
                _world.LiveCount == 0)
            {
                return;
            }

            _remotePoolWarmed = true;
            WarmReplicatedPool();
        }

        /// <summary>
        /// Arms the selection repair for the next presentation frame. The keyframe
        /// event runs while <see cref="UnitViewBinder.HandleResync" /> has just
        /// released every view, so the flags cannot be restored here — there is
        /// nothing bound to restore them on until the next <c>Render</c>.
        /// </summary>
        private void HandleSelectionResyncRequested(ulong tick)
        {
            _selectionResyncPending = true;
        }

        private void HandleRemoteConnected()
        {            var endpoint = _remoteSession.Endpoint;
            _localSession = endpoint.Session;
            _match = endpoint.Match;
            _localPlayer = endpoint.Player;
            _clientSession = _localPlayer.IsValid
                ? new ClientSession(_localSession, _match, _localPlayer)
                : null;

            // The selection is built before the handshake can complete, so
            // its owner is assigned here rather than at construction.
            if (_selection != null)
            {
                _selection.LocalPlayerId = _localPlayer;
            }

            if (_buildingStates != null)
            {
                _buildingStates.LocalPlayerId = _localPlayer;
                _buildingStates.WorldTick = CurrentTick;
            }

            _playerState?.Clear();

            _networkHud?.SetSlotStatus(_localPlayer, SlotStatus.Connected);
            if (_networkHud != null && _remoteSession.RttSampleCount > 0)
            {
                _networkHud.UpdatePing(_localPlayer, _remoteSession.SmoothedRttMs);
            }
        }

        private void HandleRemoteDisconnected(TransportDisconnectReason reason)
        {
            if (_localPlayer.IsValid)
            {
                _networkHud?.SetSlotStatus(_localPlayer, SlotStatus.Disconnected);
            }
        }

        private void HandleRemoteRttUpdated(int rttMs)
        {
            // Slot model only; a player the 2v2 layout does not describe is
            // silently ignored by TryGetSlot, which is the HUD's contract.
            _networkHud?.UpdatePing(_localPlayer, rttMs);
        }

        /// <summary>
        /// Routes the feedback the receiver queued and captures the world when
        /// an applied packet moved it. Capture is gated on the applied tick
        /// changing because the tick buffer counts a repeat as a stale packet,
        /// and a slice that lies about its own cadence cannot claim a steady state.
        /// </summary>
        private void PumpReplication()
        {
            _bridge.Pump(ClockMilliseconds);
            CaptureReplicatedTick();
        }

        /// <summary>
        /// Turns one applied replication packet into a presentation sample.
        /// Shared by the loopback pump and the dedicated-client pump: whichever
        /// authority produced the packet, the tick buffer only advances when
        /// the receiver's applied tick moved.
        /// </summary>
        private void CaptureReplicatedTick()
        {
            var applied = _receiver.LastAppliedTick;
            if (applied == 0ul || applied <= _lastCapturedTick)
            {
                return;
            }

            _tickBuffer.CaptureTick(applied, _world);
            _lastCapturedTick = applied;

            // The dedicated client learns its roster from the baseline, so
            // this is the first moment it can warm the pool to the exact
            // archetype counts. Warming later would be an allocation in a
            // frame; warming never, an un-presented army.
            if (NetworkMode == SliceNetworkMode.DedicatedClient && !_remotePoolWarmed)
            {
                _remotePoolWarmed = true;
                WarmReplicatedPool();
            }

            ComputeAliveCounts();
        }

        private void WarmReplicatedPool()
        {
            Array.Clear(_entityCountByKind, 0, _entityCountByKind.Length);
            for (var slot = 0; slot < _world.Capacity; slot++)
            {
                if (!_world.TryGetSlotState(slot, out var state))
                {
                    continue;
                }

                if ((uint)state.UnitKind < (uint)_entityCountByKind.Length)
                {
                    _entityCountByKind[state.UnitKind]++;
                }
            }

            WarmupPool();
        }

        private long ClockMilliseconds => (long)(_clockSeconds * 1000.0 + 0.5);

        private void BuildHost(int friendlyCount, int enemyCount)
        {
            _host = new LocalMatchHost();
            _match = _host.CreateSessionMatch(2);

            // Join order decides identity: the local army joins first and is
            // assigned the lower PlayerId, which is the ADR-008 rule the legacy
            // prototype already depends on. The client never chooses a PlayerId.
            _localSession = _host.CreateSession(_host.CreateConnectionHandle());
            if (_host.TryJoinMatch(_localSession, _match, out _localPlayer) != JoinResult.Assigned)
            {
                throw new InvalidOperationException("the tactical slice could not join its local session.");
            }

            _enemySession = _host.CreateSession(_host.CreateConnectionHandle());
            if (_host.TryJoinMatch(_enemySession, _match, out _enemyPlayer) != JoinResult.Assigned)
            {
                throw new InvalidOperationException("the tactical slice could not join its enemy session.");
            }

            _clientSession = new ClientSession(_localSession, _match, _localPlayer);
            _commandChannel = new LocalCommandChannel(_host, _localSession);
            _commandSink = new UnitCommandChannelSink(_commandChannel);
            _entityCountByKind = new int[UnitKinds.Count];
            _friendlyEntities = new EntityId[friendlyCount];
            _enemyEntities = new EntityId[enemyCount];
        }

        private void AttachReplication()
        {
            // No injected seam means the slice still closes its loop in process. The
            // loopback is remembered separately from the interfaces it is stored in,
            // because it is the only seam whose session is this runner's to attach and
            // detach; a network transport owns that life cycle itself.
            if (_transport == null)
            {
                _loopback = new LocalReplicationLoopback(_localSession, _match, _localPlayer);
                _transport = _loopback;
                _uplink = _loopback;
            }

            // The emitter has to exist before the session attaches: it only
            // tracks attachments that arrive after it was constructed.
            _snapshotSource = new CorpseReapSnapshotSource(
                new MatchServerSnapshotSource(_host.Server),
                ClientReplicationWorld.DefaultCapacity);

            // Fog of war is installed but starts disabled here. The slice's
            // armies spawn 80 m apart (quadrants -160..-40 m and +40..+160 m)
            // against a 20 m sight radius, so an active filter would replicate
            // only the friendly half at boot: ReplicateUntilBaseline would
            // exhaust its ticks waiting for 400 units, and the Phase 3.7
            // 400-view benchmark would collapse to 200. Enabling it is a
            // scenario/product decision (spawn layout or sight radius), not a
            // wiring detail; the dedicated server runs the filter enabled.
            _visibilityFilter = new FogOfWarReplicationFilter(enabled: false);
            _emitter = _host.AttachReplication(
                _transport,
                ServerReplicationEmitterConfig.Default,
                _snapshotSource,
                _visibilityFilter);

            _receiver = new ClientReplicationReceiver(ClientReplicationWorld.DefaultCapacity);
            _world = _receiver.World;

            // The default sinks are sized for an ordinary packet. This slice can
            // put a whole roster in one: 400 units reaped, spawned or repaired
            // inside a single tick would overflow a 256-entry remove sink, the
            // bridge would call the payload malformed, and the client would
            // quietly stop following the match.
            var bridgeConfig = new ClientTransportReplicationBridgeConfig(
                ClientTransportReplicationBridgeConfig.DefaultMaxKeyframeUnits,
                ClientTransportReplicationBridgeConfig.DefaultMaxParts,
                ClientTransportReplicationBridgeConfig.DefaultMaxSlicePayloadBytes,
                addSink: ClientReplicationWorld.DefaultCapacity,
                updateSink: ClientReplicationWorld.DefaultCapacity,
                removeSink: ClientReplicationWorld.DefaultCapacity);
            _bridge = new ClientTransportReplicationBridge(_uplink, _receiver, in bridgeConfig);

            _loopback?.AttachClient();
        }

        private void BuildPresentation()
        {
            // The blueprint table must exist before the presentation catalog: the
            // slice catalog derives every RTS row (names, hull sizes, health) from
            // the authoritative blueprint definitions.
            _blueprints = DefaultBlueprintCatalog.Create();
            _catalog = CreateSliceCatalog(_blueprints);

            _tickBuffer = new UnitViewTickBuffer(
                ClientReplicationWorld.DefaultCapacity,
                SimulationConstants.ServerTickDurationSeconds,
                _catalog,
                _blueprints);

            var poolRoot = transform;
            _viewPool = new UnitViewPool(poolRoot);
            _binder = new UnitViewBinder(_viewPool, _world, _tickBuffer, _catalog, _blueprints);

            // OD-42: a keyframe wipes and rebuilds the replicated table, so the
            // binder has to drop every stale slot binding and re-prime the ring
            // before the next Render acquires views for the new roster.
            if (_receiver != null)
            {
                _receiver.KeyframeInstalled += _binder.HandleResync;
                _receiver.KeyframeInstalled += HandleRemoteKeyframeInstalled;
                _receiver.KeyframeInstalled += HandleSelectionResyncRequested;
            }

            _overlayBatcher = new UnitOverlayBatcher(
                Mathf.Max(UnitOverlayBatcher.DefaultCapacity, _unitCount));
            _selection = new UnitSelectionController(
                _binder, _world, _localPlayer, blueprints: _blueprints);

            // Audit subpackage 3A: one private-state source and one building
            // status source feed both the production menu and the selection
            // controller. The local slice reads the authoritative MatchServer
            // directly; a dedicated client reads the validated remote snapshot.
            _playerState = new PlayerStateSource();
            if (_host != null)
            {
                _playerState.ConfigureLocal(_host.Server, _localPlayer);
            }
            else
            {
                _playerState.ConfigureRemote(_bridge);
            }

            _buildingStates = new OwnedBuildingStateSource(
                _playerState, _world, _blueprints, _localPlayer);
            _selection.BuildingStates = _buildingStates;

            // Audit subpackage 3B-2: authoritative dock depletion source.
            // Local loopback reads the server directly; a remote client reads
            // the validated public broadcast.
            _dockState = new SupplyDockStateSource();
            if (_host != null)
            {
                _dockState.ConfigureLocal(_host.Server);
            }
            else
            {
                _dockState.ConfigureRemote(_bridge);
            }
        }

        /// <summary>
        /// The presentation catalog for every archetype the RTS slice can put on the
        /// field (ТЗ 6.1-D): the roster's three — byte-for-byte the legacy values
        /// the benchmark suite pins — plus the kinds the player can raise from the
        /// build menu or queue in a factory, derived from the blueprint table (a
        /// placed Supply Center or a produced Ranger needs a view, and a catalog
        /// row is what sizes its hull and health bar).
        /// </summary>
        private UnitCatalog CreateSliceCatalog(IBlueprintCatalog blueprints)
        {
            // The three the slice has always carried, untouched: the benchmark
            // suite pins these names, health baselines and pick radii.
            var rows = new List<UnitDefinition>
            {
                new(UnitKinds.Scout, "Scout", UnitCatalog.PrototypeMaximumHealth, 1500),
                new(UnitKinds.Tank, "Tank", UnitCatalog.PrototypeMaximumHealth, 2100),
                new(UnitKinds.BaseStructure, "Base structure", UnitCatalog.PrototypeMaximumHealth, 2700),
            };

            // Per kind beyond the three: the blueprint with the largest footprint
            // represents the kind's hull for sizing, and its stats carry the health
            // bar maximum.
            var blueprintIds = new ushort[512];
            var blueprintCount = blueprints.CopyBlueprintIds(blueprintIds);
            var representatives = new Dictionary<byte, BlueprintDefinition>();
            for (var index = 0; index < blueprintCount; index++)
            {
                if (!blueprints.TryGet(blueprintIds[index], out var definition) || !definition.IsResolved ||
                    definition.LegacyKind < UnitKinds.Infantry)
                {
                    continue;
                }

                if (representatives.TryGetValue(definition.LegacyKind, out var current) &&
                    current.FootprintWidthCells >= definition.FootprintWidthCells &&
                    current.FootprintHeightCells >= definition.FootprintHeightCells)
                {
                    continue;
                }

                representatives[definition.LegacyKind] = definition;
            }

            for (var kind = UnitKinds.Infantry; kind < UnitKinds.Count; kind++)
            {
                if (!representatives.TryGetValue((byte)kind, out var definition))
                {
                    continue;
                }

                string displayName;
                int radiusMillimetres;
                switch ((byte)kind)
                {
                    case UnitKinds.Infantry:
                        displayName = "Infantry";
                        radiusMillimetres = 1100;
                        break;
                    case UnitKinds.SupplyCenter:
                        displayName = "Supply center";
                        radiusMillimetres = BuildingPickRadius(definition);
                        break;
                    case UnitKinds.Harvester:
                        displayName = "Harvester";
                        radiusMillimetres = 1900;
                        break;
                    case UnitKinds.Hacker:
                        displayName = "Hacker";
                        radiusMillimetres = 1100;
                        break;
                    case UnitKinds.DropZone:
                        displayName = "Drop zone";
                        radiusMillimetres = BuildingPickRadius(definition);
                        break;
                    case UnitKinds.BlackMarket:
                        displayName = "Black market";
                        radiusMillimetres = BuildingPickRadius(definition);
                        break;
                    case UnitKinds.OilRig:
                        displayName = "Oil rig";
                        radiusMillimetres = BuildingPickRadius(definition);
                        break;
                    case UnitKinds.InternetCenter:
                        displayName = "Internet center";
                        radiusMillimetres = BuildingPickRadius(definition);
                        break;
                    case UnitKinds.LogisticsHub:
                        displayName = "Logistics hub";
                        radiusMillimetres = BuildingPickRadius(definition);
                        break;
                    default:
                        continue;
                }

                rows.Add(new UnitDefinition(
                    (byte)kind, displayName, definition.Stats.MaximumHealth, radiusMillimetres));
            }

            return new UnitCatalog(rows.ToArray());
        }

        /// <summary>Half-diagonal of the blueprint footprint in millimetres, padded
        /// a little so a pick inside the walls still selects the building.</summary>
        private static int BuildingPickRadius(BlueprintDefinition definition) =>
            (int)(0.5f * Mathf.Sqrt(
                definition.FootprintWidthCells * (float)definition.FootprintWidthCells +
                definition.FootprintHeightCells * (float)definition.FootprintHeightCells) *
                BuildingFootprint.SnapStepMm * 1.15f);

        private void StartMatch(int friendlyCount, int enemyCount, bool enemyAutoAcquire)
        {
            if (RosterMode == MatchRosterMode.RtsStartingBase)
            {
                StartRtsStartingBaseMatch();
                return;
            }

            var specs = new UnitSpawnSpec[_unitCount];
            for (var index = 0; index < _unitCount; index++)
            {
                var friendly = index < friendlyCount;
                var ordinal = friendly ? index : index - friendlyCount;
                var kind = KindAtOrdinal(ordinal);
                var owner = friendly ? _localPlayer : _enemyPlayer;

                specs[index] = new UnitSpawnSpec(
                    owner,
                    ScenarioPosition(friendly, ordinal, friendly ? friendlyCount : enemyCount),
                    MovementPerTickMillimetres,
                    // The local army is player-driven; the enemy is autonomous
                    // only as far as the slice was told to make it.
                    autoAcquireEnemies: !friendly && enemyAutoAcquire,
                    kind);

                _entityCountByKind[kind]++;
            }

            if (!_host.TryStartSessionMatch(_match, new MatchConfig(DefaultUnitStats, specs), out var entityIds) ||
                entityIds.Length != _unitCount)
            {
                throw new InvalidOperationException("the tactical slice match failed to start.");
            }

            // The server hands out EntityIds in template order, so the first
            // friendlyCount are the local army and the rest are the enemy's.
            for (var index = 0; index < _unitCount; index++)
            {
                if (index < friendlyCount)
                {
                    _friendlyEntities[index] = entityIds[index];
                }
                else
                {
                    _enemyEntities[index - friendlyCount] = entityIds[index];
                }
            }
        }

        /// <summary>
        /// Starts the RTS starting-base roster (ТЗ 6.1-D): each side gets its
        /// faction HQ, a builder and the starting cash, provisioned by the same
        /// static the dedicated server uses — the loopback slice plays exactly the
        /// match a networked client would join. The caller must have sized the
        /// roster at two units per player (HQ + builder).
        /// </summary>
        private void StartRtsStartingBaseMatch()
        {
            if (_topologyMode != MatchTopologyMode.Skirmish1v1)
            {
                throw new InvalidOperationException(
                    "the local RTS slice supports only the 1v1 skirmish topology; " +
                    "use a dedicated client for Team2v2.");
            }

            var owners = new[] { _localPlayer, _enemyPlayer };
            var config = DedicatedServerRunner.BuildRtsStartingRoster(
                owners,
                factions: null,
                MatchTopologyMode.Skirmish1v1);

            // Audit 8dabda4 finding 05: the loopback slice plays the same match
            // a networked client joins, so it installs the same PlayerId-keyed
            // faction map before the start — a factions:null RTS lobby is USA
            // on both sides, and the build/produce gates must enforce it.
            _host.SetPlayerFactions(
                DedicatedServerRunner.BuildFactionsByPlayerId(owners, slotFactions: null));

            if (!_host.TryStartSessionMatch(_match, config, out var entityIds) ||
                entityIds.Length != _unitCount)
            {
                throw new InvalidOperationException("the tactical slice RTS match failed to start.");
            }

            // Template order: per player, HQ then builder — local first. The kind
            // tally the pool warmup reads is taken from the facts, not assumed.
            for (var index = 0; index < _unitCount; index++)
            {
                if (index < _friendlyEntities.Length)
                {
                    _friendlyEntities[index] = entityIds[index];
                }
                else
                {
                    _enemyEntities[index - _friendlyEntities.Length] = entityIds[index];
                }
            }

            var snapshots = new ServerUnitSnapshot[SimulationConstants.MaxUnitsPerMatch];
            var snapshotCount = _host.CopySnapshots(snapshots);
            for (var index = 0; index < snapshotCount; index++)
            {
                _entityCountByKind[snapshots[index].UnitKind]++;
            }
        }

        /// <summary>
        /// Deterministic cycle across the three archetypes: every third ordinal
        /// is the same kind in both armies, so both sides field all three and the
        /// radar palette, the pool's per-kind free lists and the HUD's archetype
        /// rows are all exercised from the first frame.
        /// </summary>
        private static byte KindAtOrdinal(int ordinal)
        {
            switch (ordinal % 3)
            {
                case 0:
                    return UnitKinds.Scout;
                case 1:
                    return UnitKinds.Tank;
                default:
                    return UnitKinds.BaseStructure;
            }
        }

        /// <summary>
        /// A grid inside the army's own quadrant, spaced from that army's size so
        /// the whole roster fits its 120 m of ground whatever count was asked for.
        /// Ordinal order makes the layout the same run after run, which is what
        /// makes a benchmark comparable and a march reproducible.
        /// </summary>
        private static WorldPointMm ScenarioPosition(bool friendly, int ordinal, int armyCount)
        {
            var min = friendly ? FriendlyQuadrantMinMillimetres : EnemyQuadrantMinMillimetres;
            var max = friendly ? FriendlyQuadrantMaxMillimetres : EnemyQuadrantMaxMillimetres;
            var columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Math.Max(1, armyCount))));
            var spacing = columns > 1 ? (max - min) / (columns - 1) : 0;
            var column = ordinal % columns;
            var row = ordinal / columns;
            return new WorldPointMm(min + column * spacing, min + row * spacing);
        }

        private void BuildInterface()
        {
            ResolveCameraRig();

            // ТЗ 6.1-D: clicks on the HUD buttons need the uGUI event system; every
            // canvas this runner builds gets its GraphicRaycaster in its own Build.
            EventSystemHelper.EnsureEventSystem();

            if (_createVisuals)
            {
                BuildGround();
                BuildUnitPrototypes();
                TryBuildOverlayResources();
            }

            WarmupPool();

            _pointerBlocker = new TacticalHudPointerBlocker();
            _radarModel = new MinimapRadarModel(_world, _selection, MinimapBounds.Default);
            _selectionHudModel = new SelectionHudState(_selection, _world, _catalog, _blueprints)
            {
                // The panel reports refusals as well as orders, because an order
                // the server rejected is the thing a player needs to see.
                CommandFeedback = _commandSink,
            };

            BuildMarqueeCanvas();
            BuildPermanentHudCanvas();
            BuildSelectionHudCanvas();
            BuildResourceEconomyHudCanvas();
            BuildSelectionDriver();
            BuildBuildingPlacement();
            BuildProductionMenu();
        }

        private void ResolveCameraRig()
        {
            // Reuse the rig the bootstrap already put on the scene camera: a
            // second camera would render the same battlefield twice, and
            // RtsCameraController provisions its own input manager when it wakes,
            // which is the instance the driver has to read.
            _cameraController = FindAnyObjectByType<RtsCameraController>();
            if (_cameraController == null)
            {
                var cameraObject = new GameObject("Tactical View Camera");
                _ownedCameraObject = cameraObject;
                cameraObject.transform.SetParent(transform, false);
                cameraObject.tag = "MainCamera";
                _viewportCamera = cameraObject.AddComponent<Camera>();
                _viewportCamera.nearClipPlane = 0.3f;
                _viewportCamera.farClipPlane = 900f;
                _cameraController = cameraObject.AddComponent<RtsCameraController>();
            }
            else
            {
                // Adopted rather than built: everything below is a rewrite of someone
                // else's serialized camera, so what it said first is kept for Shutdown.
                _savedCameraEnabled = _cameraController.enabled;
                _savedMapBounds = _cameraController.MapBounds;
                _savedMinHeight = _cameraController.MinHeight;
                _savedMaxHeight = _cameraController.MaxHeight;
                _savedMinPitch = _cameraController.MinPitch;
                _savedMaxPitch = _cameraController.MaxPitch;
                _viewportCamera = _cameraController.GetComponent<Camera>();
            }

            _cameraController.MapBounds = new Rect(
                -MapHalfExtentMetres,
                -MapHalfExtentMetres,
                MapHalfExtentMetres * 2f,
                MapHalfExtentMetres * 2f);
            _cameraController.MinHeight = 20f;
            _cameraController.MaxHeight = 260f;

            // The pitch band is what keeps the whole frustum on the ground. The
            // rig derives pitch from height, and MinimapProjection.TryCameraGroundRect
            // needs all four viewport corners to hit Y = 0; a shallower pitch
            // lets the top corners read sky, and the radar then has no viewport
            // indicator to draw at all.
            _cameraController.MinPitch = 55f;
            _cameraController.MaxPitch = 70f;

            // Overlooking the whole battlefield is the point of the slice: at the
            // rig's 80 m ceiling neither army fits on screen.
            _cameraController.SetFocusPoint(Vector3.zero, immediate: true);
            _cameraController.SetHeight(CameraOverviewHeightMetres, immediate: true);

            // Not ??: a destroyed RtsInputManager left behind by a previous
            // slice is fake-null, and the null-coalescing operator compares the
            // reference, not the object, so it would hand the driver a manager
            // that throws on its first property read.
            _inputManager = _cameraController.GetComponentInChildren<RtsInputManager>();
            if (_inputManager == null)
            {
                _inputManager = RtsInputManager.Instance;
            }

            if (_inputManager == null)
            {
                _inputManager = FindAnyObjectByType<RtsInputManager>();
            }

            if (_inputManager == null)
            {
                _inputManager = gameObject.AddComponent<RtsInputManager>();
                _ownsInputManager = true;
            }

            // Bound by hand rather than left to the rig's own discovery. An adopted rig
            // latches its manager in Awake, and every path above can hand this slice a
            // different one — a manager that has since been destroyed reads as null to the
            // controller, which then swallows pan, zoom and rotation input without a word.
            // The runner steps the rig, so the rig has to read the manager the runner holds.
            //
            // Deliberately not part of the borrowed-rig lease in RestoreBorrowedRig: the
            // only manager a rig can have been holding that differs from this one is a dead
            // or a missing one, so handing the old binding back would return a camera that
            // answers nothing and would benefit nobody.
            _cameraController.SetInputManager(_inputManager);

            // The runner owns the frame loop, so the rig does not step itself.
            _cameraController.enabled = false;

            _savedInputMockMode = _inputManager.IsMockMode;

            // A slice with no battlefield has no player either: pin the manager to its
            // mock inputs so a measured frame is decided by what the test sets rather
            // than by where the editor's mouse happens to be. Hardware edges also make
            // a measured zero-GC window non-reproducible, which is the one thing it
            // must not be. A slice with visuals is played by someone holding that
            // mouse, so the same switch hands the hardware back to them; either way
            // Shutdown restores whatever this found.
            _inputManager.SetMockMode(!_createVisuals);
        }

        private void BuildMarqueeCanvas()
        {
            var go = CreateWiredGameObject("Selection Marquee");
            _marqueePresenter = go.AddComponent<SelectionMarqueePresenter>();
            _marqueePresenter.Build();
        }

        private void BuildPermanentHudCanvas()
        {
            var go = CreateWiredGameObject("Permanent Tactical HUD");
            _permanentHud = go.AddComponent<PermanentHudPresenter>();
            _permanentHud.SetViewportCamera(_viewportCamera);
            _permanentHud.Build();
            _permanentHud.Configure(_radarModel, _selection, _commandSink);
            _permanentHud.RegisterBlockingRects(_pointerBlocker);
            _permanentHud.enabled = false;
        }

        private void BuildSelectionHudCanvas()
        {
            var go = CreateWiredGameObject("Selection Detail HUD");
            _selectionHud = go.AddComponent<SelectionHudPresenter>();
            _selectionHud.Build();
            _selectionHud.Configure(_selectionHudModel);
            _selectionHud.RegisterBlockingRects(_pointerBlocker);
            _selectionHud.enabled = false;
        }

        private void BuildResourceEconomyHudCanvas()
        {
            var go = CreateWiredGameObject("Resource Economy HUD");
            _resourceHud = go.AddComponent<ResourceEconomyHudPresenter>();
            _resourceHud.Build();
            _resourceHud.RegisterBlockingRects(_pointerBlocker);
            _resourceHud.enabled = false;
        }

        /// <summary>
        /// Wires the building placement mode (ТЗ 6.1-B): the controller over the
        /// replicated world and the authoritative blueprint table, the ghost quad it
        /// keeps informed, and the build menu row its buttons start placement from.
        /// The projector is re-pushed from the selection driver every frame, so a
        /// test that swaps the driver's mapping is picked up live.
        /// </summary>
        private void BuildBuildingPlacement()
        {
            _placementController = new BuildingPlacementController(
                _world, _blueprints, _inputManager, _pointerBlocker, _selection, _commandSink);
            if (SupplyDocksEnabled)
            {
                // Same shared descriptors the server provisions (1v1 RTS):
                // the ghost turns red over a dock and agrees on edge contact.
                // 2v2 RTS and PrototypeArmies must stay completely free of
                // dock footprints.
                _placementController.ConfigureSupplyDocks(
                    RtsSupplyDockLayout.CreateSpecs());
            }

            var ghostGo = CreateWiredGameObject("Building Placement Ghost");
            _ghostView = ghostGo.AddComponent<BuildingPlacementGhostView>();
            _ghostView.Build();
            _placementController.AttachView(_ghostView);

            var menuGo = CreateWiredGameObject("Building Placement Menu");
            _buildMenu = menuGo.AddComponent<BuildMenuPresenter>();
            _buildMenu.Build();
            _buildMenu.Configure(_blueprints, _placementController);
            _buildMenu.RegisterBlockingRects(_pointerBlocker);
        }

        /// <summary>
        /// Wires the production menu (ТЗ 6.1-C): the row of unit buttons and the
        /// queue readout for a selected factory or barracks, plus the
        /// construction-cancel button for a selected frame. Commands go through
        /// the selection controller so the per-player sequence stays shared with
        /// every other command author.
        /// </summary>
        private void BuildProductionMenu()
        {
            var go = CreateWiredGameObject("Production Menu");
            _productionMenu = go.AddComponent<ProductionMenuPresenter>();
            _productionMenu.Build();
            _productionMenu.Configure(_blueprints, _selection, _commandSink);
            _productionMenu.RegisterBlockingRects(_pointerBlocker);
        }

        private void BuildSelectionDriver()
        {
            var go = CreateWiredGameObject("Unit Selection Driver");
            _selectionDriver = go.AddComponent<UnitSelectionDriver>();
            _selectionDriver.SetInputManager(_inputManager);
            _selectionDriver.SetCamera(_viewportCamera);
            _selectionDriver.Configure(_selection, _commandSink);
            _selectionDriver.SetMarqueePresenter(_marqueePresenter);
            _selectionDriver.SetHudBlocker(_pointerBlocker);

            var minimapGo = CreateWiredGameObject("Minimap Interaction");
            _minimapInteraction = minimapGo.AddComponent<MinimapInteractionController>();
            _minimapInteraction.Configure(_radarModel, _cameraController, _selection, _commandSink);
            _minimapInteraction.enabled = false;

            _selectionDriver.SetMinimapInteraction(_minimapInteraction);

            // One mouse, one owner. The driver's own Update would step the same
            // pointer edges the runner steps, which would issue a command twice
            // and make the EditMode proof describe a frame nobody renders.
            _selectionDriver.enabled = false;
        }

        private GameObject CreateWiredGameObject(string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(transform, false);
            return go;
        }

        /// <summary>
        /// Creates exactly the views the roster needs, per archetype, so no
        /// steady-state tick ever instantiates (OD-26).
        /// </summary>
        private void WarmupPool()
        {
            // Kind 0 is UnitKinds.Unknown, which a legacy or foreign roster can
            // legally carry; a dedicated client cannot refuse to present a
            // record the server actually sent.
            for (var kind = 0; kind < _entityCountByKind.Length; kind++)
            {
                var count = _entityCountByKind[kind];
                if (count > 0)
                {
                    _viewPool.Warmup((byte)kind, count);
                }
            }

            // ТЗ 6.1-D: the RTS match grows its roster in play — buildings raised
            // from the build menu and units queued in a factory arrive as kinds the
            // starting roster never carried, so every defined archetype gets a
            // floor. Without it the pool refuses the first Supply Center (or the
            // first produced Ranger) and the unit stays un-presented.
            if (RosterMode == MatchRosterMode.RtsStartingBase)
            {
                for (var kind = 1; kind < UnitKinds.Count; kind++)
                {
                    var floor = kind == UnitKinds.Infantry || kind == UnitKinds.Tank || kind == UnitKinds.Scout
                        ? 16
                        : 6;
                    var warmed = Math.Max(_entityCountByKind[kind], floor);
                    if (warmed > 0)
                    {
                        _viewPool.Warmup((byte)kind, warmed);
                    }
                }
            }
        }

        private void ReplicateUntilBaseline(int unitCount)
        {
            // The emitter is request-driven, so the baseline only arrives after
            // the receiver has asked for it, the host has paced the slices out
            // against its pacing window, and the client has acknowledged them.
            // Ticking until the world is full is how the slice gets a first
            // frame that already describes the whole battlefield.
            var limit = BaselineConvergenceTicks;
            for (var attempt = 0; attempt < limit && _world.LiveCount < unitCount; attempt++)
            {
                AdvanceOneTick();
            }

            if (_world.LiveCount != unitCount)
            {
                // Naming what each half of the loop reported is the difference
                // between a failure a reader can diagnose and a number.
                // An injected seam has no loopback counters to quote: saying so is more
                // useful than reporting three zeroes as if they were measurements.
                var seamReport = _loopback != null
                    ? $"loopback forwarded {_loopback.ForwardedSliceCount} slices and " +
                      $"{_loopback.ForwardedDeltaCount} deltas, rejected {_loopback.RejectedMessageCount}"
                    : "the replication seam is injected, so no loopback counters exist";
                throw new InvalidOperationException(
                    $"the replicated world holds {_world.LiveCount} of {unitCount} units after {limit} ticks " +
                    $"(receiver state {_receiver.State}, failure {_receiver.FailureReason}, " +
                    $"last applied tick {_receiver.LastAppliedTick}, baseline {_receiver.BaseKeyframeTick}; " +
                    $"{seamReport}).");
            }

            // Binding happens in Render, and a zero delta is the documented
            // freeze: every view is acquired and snapped to authority before the
            // first frame rather than trickling in over the next few.
            _binder.Render(0.0);
        }

        private void ComputeAliveCounts()
        {
            var friendly = 0;
            var enemy = 0;
            var capacity = _world.Capacity;
            for (var slot = 0; slot < capacity; slot++)
            {
                if (!_world.TryGetSlotState(slot, out var state) || state.Health <= 0)
                {
                    continue;
                }

                if (state.Owner == _localPlayer)
                {
                    friendly++;
                }
                else
                {
                    enemy++;
                }
            }

            _friendlyAliveCount = friendly;
            _enemyAliveCount = enemy;
        }

        /// <summary>
        /// Issues one kind of order for a whole army in batches of
        /// <see cref="SimulationConstants.MaxSelectedEntities"/>, the ceiling the
        /// authoritative command payload carries. Sequence numbers advance per
        /// player, because the host rejects a replayed sequence rather than
        /// ignoring it.
        ///
        /// Each batch carries exactly its own units, and a move batch is aimed at
        /// its own block: <see cref="FormationLayout"/> assigns slots by position in
        /// the payload, so a shared buffer whose tail still holds the previous
        /// chunk would order those units a second time, and one destination for
        /// every chunk would bury each hundred in the one before it.
        /// </summary>
        private int IssueArmyOrders(
            SessionId session,
            PlayerId player,
            EntityId[] entities,
            GameCommandType kind,
            WorldPointMm destination,
            EntityId target)
        {
            var formation = new FormationSpec(
                FormationColumns,
                FormationSpacingMillimetres,
                CardinalFacing.North);
            var accepted = 0;
            var batchIndex = 0;

            for (var start = 0; start < entities.Length; start += MaxOrderBatch, batchIndex++)
            {
                var length = Math.Min(MaxOrderBatch, entities.Length - start);
                var batch = new EntityId[length];
                Array.Copy(entities, start, batch, 0, length);

                var sequence = ++_nextSequenceByPlayer[player.Value];
                var header = new CommandHeader(player, sequence, _host.CurrentTick + 1ul, kind);
                var result = kind == GameCommandType.Attack
                    ? _host.TrySessionAttack(session, header, batch, target)
                    : _host.TrySessionMove(
                        session,
                        header,
                        batch,
                        BatchDestination(destination, batchIndex),
                        formation);
                if (result.IsAccepted)
                {
                    accepted++;
                }
            }

            return accepted;
        }

        /// <summary>
        /// The destination of one order batch, offset from the army's aim point by a
        /// whole formation block per batch. The block is <see cref="FormationColumns"/>
        /// rows of <see cref="FormationSpacingMillimetres"/>, so the next batch forms up
        /// behind the first instead of on top of it. Formations in this slice face north,
        /// where the layout's forward axis is +Z.
        /// </summary>
        private static WorldPointMm BatchDestination(WorldPointMm destination, int batchIndex)
        {
            if (batchIndex == 0)
            {
                return destination;
            }

            var stride = (long)FormationColumns * FormationSpacingMillimetres;
            return new WorldPointMm(destination.X, checked((int)(destination.Z + batchIndex * stride)));
        }

        private void DrawOverlayChunk(
            CommandBuffer cmd,
            Mesh mesh,
            int passIndex,
            Matrix4x4[] matrices,
            Vector4[] properties,
            int count,
            int propertyId,
            UnitOverlayRenderPass.OverlayChunkBuffers[] chunks)
        {
            var chunkCount = UnitOverlayRenderPass.PrepareChunks(matrices, properties, count, propertyId, chunks);
            for (var index = 0; index < chunkCount; index++)
            {
                var chunk = chunks[index];
                cmd.DrawMeshInstanced(mesh, 0, _overlayMaterial, passIndex, chunk.Matrices, chunk.Count, chunk.Block);
            }
        }

        // ---------------------------------------------------------------- content

        private void BuildGround()
        {
            var root = new GameObject("Tactical Slice Content");
            root.transform.SetParent(transform, false);
            _contentRoot = root;

            _groundMesh = CreateGroundMesh("GlobalFront Tactical Ground 400x400");
            var ground = new GameObject("Tactical Ground 400x400");
            ground.transform.SetParent(root.transform, false);
            ground.transform.position = new Vector3(0f, UnitPickMath.GroundHeightMetres, 0f);
            var filter = ground.AddComponent<MeshFilter>();
            filter.sharedMesh = _groundMesh;

            // No collider: picking and marquee are arithmetic on the binder's
            // slots (OD-25), and a 400 m physics mesh would only add raycasts
            // nothing performs.
            var renderer = ground.AddComponent<MeshRenderer>();
            _groundMaterial = CreateContentMaterial("Tactical Ground", new Color(0.17f, 0.21f, 0.17f, 1f));
            renderer.sharedMaterial = _groundMaterial;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;

            if (SupplyDocksEnabled)
            {
                BuildSupplyDockVisuals(root.transform);
            }
        }

        private static readonly Color SupplyDockUnknownColor = new Color(0.52f, 0.48f, 0.34f, 1f);
        private static readonly Color SupplyDockActiveColor = new Color(0.92f, 0.74f, 0.18f, 1f);
        private static readonly Color SupplyDockDepletedColor = new Color(0.32f, 0.31f, 0.29f, 1f);

        /// <summary>
        /// Audit subpackage 3B-2: procedural starting-dock visual (golden
        /// platform with a container stack), distinct from building/unit
        /// cubes and outside the UnitViewPool. Uses the shared descriptors so
        /// the visual footprint matches the server placement exactly.
        /// </summary>
        private void BuildSupplyDockVisuals(Transform parent)
        {
            var count = RtsSupplyDockLayout.MaxDocks;
            _dockPlatformMesh = CreateBoxMesh("Supply Dock Platform", 2.4f, 0.35f, 2.4f);
            _dockContainerMesh = CreateBoxMesh("Supply Dock Container", 0.7f, 0.55f, 0.7f);
            _dockMaterials = new Material[count];
            _dockVisualStates = new sbyte[count];
            for (var index = 0; index < count; index++)
            {
                _dockVisualStates[index] = -1;
                var spec = RtsSupplyDockLayout.GetDock(index);
                var material = CreateContentMaterial(
                    $"Supply Dock {index}", SupplyDockUnknownColor);
                _dockMaterials[index] = material;

                var dock = new GameObject($"Supply Dock {index}");
                dock.transform.SetParent(parent, false);
                dock.transform.position = new Vector3(
                    spec.Position.X / 1000f,
                    UnitPickMath.GroundHeightMetres,
                    spec.Position.Z / 1000f);

                var platform = new GameObject("Platform");
                platform.transform.SetParent(dock.transform, false);
                var platformFilter = platform.AddComponent<MeshFilter>();
                platformFilter.sharedMesh = _dockPlatformMesh;
                var platformRenderer = platform.AddComponent<MeshRenderer>();
                platformRenderer.sharedMaterial = material;
                platformRenderer.shadowCastingMode = ShadowCastingMode.Off;
                platformRenderer.receiveShadows = false;

                var offsets = new[]
                {
                    new Vector3(-0.65f, 0.35f, -0.55f),
                    new Vector3(0.05f, 0.35f, -0.55f),
                    new Vector3(-0.3f, 0.9f, -0.55f),
                };
                for (var stack = 0; stack < offsets.Length; stack++)
                {
                    var container = new GameObject($"Container {stack}");
                    container.transform.SetParent(dock.transform, false);
                    container.transform.localPosition = offsets[stack];
                    var filter = container.AddComponent<MeshFilter>();
                    filter.sharedMesh = _dockContainerMesh;
                    var containerRenderer = container.AddComponent<MeshRenderer>();
                    containerRenderer.sharedMaterial = material;
                    containerRenderer.shadowCastingMode = ShadowCastingMode.Off;
                    containerRenderer.receiveShadows = false;
                }
            }
        }

        private void SyncSupplyDockVisuals()
        {
            if (_dockMaterials == null || _dockVisualStates == null || _dockState == null)
            {
                return;
            }

            for (var index = 0; index < _dockMaterials.Length; index++)
            {
                sbyte state = -1;
                if (_dockState.TryGetDepleted(index, out var depleted))
                {
                    state = depleted ? (sbyte)1 : (sbyte)0;
                }

                if (_dockVisualStates[index] == state)
                {
                    continue;
                }

                _dockVisualStates[index] = state;
                var material = _dockMaterials[index];
                if (material != null)
                {
                    material.color = state < 0
                        ? SupplyDockUnknownColor
                        : (state == 1 ? SupplyDockDepletedColor : SupplyDockActiveColor);
                }
            }
        }

        /// <summary>Current visual colour of fixed dock <paramref name="index"/> (tests).</summary>
        public Color GetSupplyDockVisualColor(int index)
        {
            if (_dockMaterials == null || index < 0 || index >= _dockMaterials.Length ||
                _dockMaterials[index] == null)
            {
                return default;
            }

            return _dockMaterials[index].color;
        }

        /// <summary>
        /// One procedural hull and turret per archetype, registered as the
        /// pool's prototype for that kind. The catalog carries stats and ring
        /// radii only, so the geometry has to come from here — and it has to come
        /// from a prototype, because OD-26 bans creating a silhouette per unit.
        ///
        /// Hulls are authored with their base on y = 0: the binder pins every
        /// hull's position to the ground plane, so a centred mesh would arrive
        /// half buried.
        /// </summary>
        private void BuildUnitPrototypes()
        {
            var root = new GameObject("Unit Prototypes");
            root.transform.SetParent(transform, false);
            _prototypeRoot = root;
            _unitMeshes = new Mesh[UnitKinds.Count * 2];
            _unitMaterials = new Material[UnitKinds.Count];
            _nextMeshSlot = 0;

            // Deactivated before anything is instantiated from it: the pool
            // clones the prototype, so an active template would be a 401st unit
            // sitting at the origin for the whole match.
            root.SetActive(false);
            AddPrototype(UnitKinds.Scout, 2.6f, 2.2f, 3.4f, 1.6f, new Color(0.20f, 0.45f, 0.85f, 1f));
            AddPrototype(UnitKinds.Tank, 3.6f, 2.6f, 4.6f, 1.4f, new Color(0.42f, 0.46f, 0.34f, 1f));
            AddPrototype(UnitKinds.BaseStructure, 5.5f, 6.5f, 5.5f, 0.0f, new Color(0.72f, 0.55f, 0.22f, 1f));
            AddPrototype(UnitKinds.Infantry, 1.2f, 1.8f, 1.2f, 0.0f, new Color(0.20f, 0.65f, 0.35f, 1f));

            // ТЗ 6.1-D: the RTS match grows its roster in play — buildings raised
            // from the build menu and units queued in a factory arrive as kinds the
            // starting roster never carried. Placeholder hulls, distinct per kind.
            AddPrototype(UnitKinds.SupplyCenter, 3.0f, 2.4f, 3.0f, 0.0f, new Color(0.30f, 0.60f, 0.70f, 1f));
            AddPrototype(UnitKinds.Harvester, 3.2f, 2.4f, 4.4f, 0.0f, new Color(0.80f, 0.55f, 0.20f, 1f));
            AddPrototype(UnitKinds.Hacker, 1.4f, 1.8f, 1.4f, 0.0f, new Color(0.60f, 0.35f, 0.75f, 1f));
            AddPrototype(UnitKinds.DropZone, 3.0f, 1.8f, 3.0f, 0.0f, new Color(0.55f, 0.58f, 0.62f, 1f));
            AddPrototype(UnitKinds.BlackMarket, 2.8f, 2.2f, 2.8f, 0.0f, new Color(0.55f, 0.25f, 0.22f, 1f));
            AddPrototype(UnitKinds.OilRig, 3.0f, 3.0f, 3.0f, 0.0f, new Color(0.45f, 0.38f, 0.28f, 1f));
            AddPrototype(UnitKinds.InternetCenter, 2.6f, 2.6f, 2.6f, 0.0f, new Color(0.25f, 0.60f, 0.55f, 1f));
            AddPrototype(UnitKinds.LogisticsHub, 3.0f, 2.4f, 3.2f, 0.0f, new Color(0.50f, 0.52f, 0.30f, 1f));
        }

        private void AddPrototype(byte kind, float width, float height, float depth, float turretSize, Color color)
        {
            if (!_catalog.TryGet(kind, out var definition))
            {
                return;
            }

            var material = CreateContentMaterial($"Unit {definition.DisplayName}", color);
            _unitMaterials[kind] = material;

            var prototype = new GameObject($"Unit Prototype {definition.DisplayName}");
            prototype.transform.SetParent(_prototypeRoot.transform, false);
            var hull = prototype.AddComponent<MeshFilter>();
            hull.sharedMesh = CreateBoxMesh($"GlobalFront Hull {definition.DisplayName}", width, height, depth);
            TrackMesh(hull.sharedMesh);
            var renderer = prototype.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;

            var view = prototype.AddComponent<UnitView>();
            if (turretSize > 0f)
            {
                var turret = new GameObject("Turret");
                turret.transform.SetParent(prototype.transform, false);
                turret.transform.localPosition = new Vector3(0f, height, 0f);
                var turretFilter = turret.AddComponent<MeshFilter>();
                turretFilter.sharedMesh = CreateBoxMesh(
                    $"GlobalFront Turret {definition.DisplayName}", turretSize, turretSize * 0.5f, turretSize);
                TrackMesh(turretFilter.sharedMesh);
                var turretRenderer = turret.AddComponent<MeshRenderer>();
                turretRenderer.sharedMaterial = material;
                turretRenderer.shadowCastingMode = ShadowCastingMode.Off;
                turretRenderer.receiveShadows = false;

                // A turret node is part of the budget, not a decoration: the tick
                // buffer writes a separate turret heading and Apply only touches a
                // rotation it has somewhere to put.
                view.AssignTurret(turret.transform);
            }

            if (!_viewPool.SetPrototype(kind, prototype))
            {
                DestroyContentObject(prototype);
            }
        }

        private void TrackMesh(Mesh mesh)
        {
            if (mesh == null || _unitMeshes == null || _nextMeshSlot >= _unitMeshes.Length)
            {
                return;
            }

            _unitMeshes[_nextMeshSlot++] = mesh;
        }

        private void TryBuildOverlayResources()
        {
            _overlayResourcesUsable = UnitOverlayGeometry.TryCreateResources(
                null,
                out _overlayMaterial,
                out _ownsOverlayMaterial,
                out _overlayRingMesh,
                out _overlayBarMesh,
                out _overlayRingPassIndex,
                out _overlayBarPassIndex);

            if (!_overlayResourcesUsable)
            {
                return;
            }

            _ringChunks = CreateOverlayChunks();
            _barChunks = CreateOverlayChunks();
            _overlayCommandBuffer = new CommandBuffer { name = "GlobalFront Tactical Overlays" };

            // A renderer feature already in the active URP asset owns these
            // batches; attaching here is the seam step 3.4 left for adoption.
            UnitOverlayRendererFeature.Active?.Attach(_binder);
        }

        private static UnitOverlayRenderPass.OverlayChunkBuffers[] CreateOverlayChunks()
        {
            var chunks = new UnitOverlayRenderPass.OverlayChunkBuffers[UnitOverlayRenderPass.MaxChunksPerBatch];
            for (var index = 0; index < chunks.Length; index++)
            {
                chunks[index] = new UnitOverlayRenderPass.OverlayChunkBuffers();
            }

            return chunks;
        }

        private void ReleaseOverlayResources()
        {
            if (_ownsOverlayMaterial && _overlayMaterial != null)
            {
                DestroyContentObject(_overlayMaterial);
            }

            _overlayMaterial = null;
            _ownsOverlayMaterial = false;
            DestroyContentObject(_overlayRingMesh);
            DestroyContentObject(_overlayBarMesh);
            _overlayRingMesh = null;
            _overlayBarMesh = null;
            _overlayRingPassIndex = -1;
            _overlayBarPassIndex = -1;
            _ringChunks = null;
            _barChunks = null;
            _overlayResourcesUsable = false;
        }

        private void ReleaseContent()
        {
            // The GameObjects first. Their renderers hold the meshes and materials
            // destroyed below, and a component left pointing at a freed native object
            // is a leak the pool cannot hand back and an error the next frame would
            // report, so teardown takes away the holders before the assets.
            DestroyContentObject(_prototypeRoot);
            _prototypeRoot = null;
            DestroyContentObject(_contentRoot);
            _contentRoot = null;
            DestroyContentObject(_ownedCameraObject);
            _ownedCameraObject = null;

            if (_unitMeshes != null)
            {
                for (var index = 0; index < _nextMeshSlot; index++)
                {
                    DestroyContentObject(_unitMeshes[index]);
                }

                _unitMeshes = null;
                _nextMeshSlot = 0;
            }

            if (_unitMaterials != null)
            {
                for (var index = 0; index < _unitMaterials.Length; index++)
                {
                    DestroyContentObject(_unitMaterials[index]);
                }

                _unitMaterials = null;
            }

            if (_dockMaterials != null)
            {
                for (var index = 0; index < _dockMaterials.Length; index++)
                {
                    DestroyContentObject(_dockMaterials[index]);
                }

                _dockMaterials = null;
            }

            _dockVisualStates = null;
            DestroyContentObject(_dockPlatformMesh);
            _dockPlatformMesh = null;
            DestroyContentObject(_dockContainerMesh);
            _dockContainerMesh = null;

            DestroyContentObject(_groundMaterial);
            _groundMaterial = null;
            DestroyContentObject(_groundMesh);
            _groundMesh = null;
        }

        private void DestroyWiredComponent(MonoBehaviour component)
        {
            if (component != null)
            {
                DestroyContentObject(component.gameObject);
            }
        }

        private Material CreateContentMaterial(string name, Color color)
        {
            // The prototype's shader choice, kept identical so the slice and the
            // legacy battlefield light the same way. A build with neither shader
            // gets no material rather than an exception in the render loop:
            // nothing here needs a texture to be correct.
            var shader = Shader.Find("Universal Render Pipeline/Lit");
            if (shader == null)
            {
                shader = Shader.Find("Standard");
            }

            if (shader == null)
            {
                return null;
            }

            return new Material(shader)
            {
                name = name,
                color = color,
                hideFlags = HideFlags.DontSave,
            };
        }

        private static void DestroyContentObject(UnityEngine.Object content)
        {
            if (content == null)
            {
                return;
            }

#if UNITY_EDITOR
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(content);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(content);
            }
#else
            UnityEngine.Object.Destroy(content);
#endif
        }

        // ------------------------------------------------------------------ meshes

        /// <summary>
        /// A flat grid over OD-27's battlefield: one mesh, <see cref="GroundTiles"/>
        /// × <see cref="GroundTiles"/> tiles, so the 400 m square still has
        /// bounds a renderer can cull against instead of one 160 000-triangle slab.
        /// </summary>
        private static Mesh CreateGroundMesh(string name)
        {
            var halfExtent = MapHalfExtentMetres;
            var tiles = GroundTiles;
            var cells = tiles + 1;
            var step = halfExtent * 2f / tiles;
            var vertexCount = cells * cells;
            var vertices = new Vector3[vertexCount];
            var normals = new Vector3[vertexCount];
            var uvs = new Vector2[vertexCount];
            for (var row = 0; row < cells; row++)
            {
                for (var column = 0; column < cells; column++)
                {
                    var index = row * cells + column;
                    vertices[index] = new Vector3(
                        -halfExtent + column * step,
                        0f,
                        -halfExtent + row * step);
                    normals[index] = Vector3.up;
                    uvs[index] = new Vector2(column, row);
                }
            }

            var triangles = new int[tiles * tiles * 6];
            var write = 0;
            for (var row = 0; row < tiles; row++)
            {
                for (var column = 0; column < tiles; column++)
                {
                    var corner = row * cells + column;
                    var opposite = corner + cells + 1;
                    triangles[write++] = corner;
                    triangles[write++] = opposite;
                    triangles[write++] = corner + 1;
                    triangles[write++] = corner;
                    triangles[write++] = corner + cells;
                    triangles[write++] = opposite;
                }
            }

            return new Mesh
            {
                name = name,
                hideFlags = HideFlags.DontSave,
                vertices = vertices,
                normals = normals,
                uv = uvs,
                triangles = triangles,
            };
        }

        /// <summary>
        /// A box with its base on the ground plane and flat per-face normals.
        ///
        /// Shared vertices would average the corner normals and render a hard
        /// edged hull as an inflated bag under URP/Lit, so each face carries its
        /// own four corners.
        /// </summary>
        private static Mesh CreateBoxMesh(string name, float width, float height, float depth)
        {
            var halfWidth = width * 0.5f;
            var halfDepth = depth * 0.5f;
            var corners = new[]
            {
                new Vector3(-halfWidth, 0f, -halfDepth),
                new Vector3(halfWidth, 0f, -halfDepth),
                new Vector3(halfWidth, 0f, halfDepth),
                new Vector3(-halfWidth, 0f, halfDepth),
                new Vector3(-halfWidth, height, -halfDepth),
                new Vector3(halfWidth, height, -halfDepth),
                new Vector3(halfWidth, height, halfDepth),
                new Vector3(-halfWidth, height, halfDepth),
            };

            // Four corner indices and the normal that face points along.
            var faces = new[]
            {
                new Face(new[] { 0, 3, 2, 1 }, new Vector3(0f, -1f, 0f)),
                new Face(new[] { 4, 5, 6, 7 }, Vector3.up),
                new Face(new[] { 0, 1, 5, 4 }, new Vector3(0f, 0f, -1f)),
                new Face(new[] { 2, 3, 7, 6 }, new Vector3(0f, 0f, 1f)),
                new Face(new[] { 0, 4, 7, 3 }, new Vector3(-1f, 0f, 0f)),
                new Face(new[] { 1, 2, 6, 5 }, new Vector3(1f, 0f, 0f)),
            };

            var vertexCount = faces.Length * 4;
            var vertices = new Vector3[vertexCount];
            var normals = new Vector3[vertexCount];
            var uvs = new Vector2[vertexCount];
            var triangles = new int[faces.Length * 6];
            for (var face = 0; face < faces.Length; face++)
            {
                var first = face * 4;
                for (var corner = 0; corner < 4; corner++)
                {
                    var index = first + corner;
                    vertices[index] = corners[faces[face].Corners[corner]];
                    normals[index] = faces[face].Normal;
                    uvs[index] = CornerUv[corner];
                }

                var tri = face * 6;
                triangles[tri] = first;
                triangles[tri + 1] = first + 1;
                triangles[tri + 2] = first + 2;
                triangles[tri + 3] = first;
                triangles[tri + 4] = first + 2;
                triangles[tri + 5] = first + 3;
            }

            var mesh = new Mesh
            {
                name = name,
                hideFlags = HideFlags.DontSave,
                vertices = vertices,
                normals = normals,
                uv = uvs,
                triangles = triangles,
            };
            mesh.RecalculateBounds();
            return mesh;
        }

        private static readonly Vector2[] CornerUv =
        {
            new Vector2(0f, 0f),
            new Vector2(1f, 0f),
            new Vector2(1f, 1f),
            new Vector2(0f, 1f),
        };

        private readonly struct Face
        {
            public Face(int[] corners, Vector3 normal)
            {
                Corners = corners;
                Normal = normal;
            }

            public int[] Corners { get; }

            public Vector3 Normal { get; }
        }
    }
}
