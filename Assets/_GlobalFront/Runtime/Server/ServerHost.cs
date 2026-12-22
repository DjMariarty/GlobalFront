using System;
using System.Collections.Generic;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Server.Replication;
using GlobalFront.Server.Sessions;

namespace GlobalFront.Server
{
    /// <summary>
    /// Authoritative host core (ADR-007, OD-36). Owns the authoritative
    /// <see cref="MatchServer"/> and the <see cref="TickDriver"/> that
    /// schedules its ticks, forwarding client commands and exposing
    /// <see cref="ServerUnitSnapshot"/> arrays so any hosting layer can
    /// synchronize from authoritative state:
    /// <code>
    /// TickDriver  →  ServerHost  →  MatchServer
    /// </code>
    ///
    /// The host owns the server lifecycle. Per authoritative tick the host
    /// runs the established two-phase contract:
    ///   1. <see cref="TickStarting"/> — client commands requested for this
    ///      tick are forwarded to the server (server still at tick N-1), so a
    ///      command requested for tick N is applied during tick N;
    ///   2. <see cref="MatchServer.TickOnce"/> — the authoritative simulation;
    ///   3. <see cref="TickCompleted"/> — presentation consumes the tick N
    ///      snapshots.
    ///
    /// The driver starts in manual mode: deterministic tests advance ticks
    /// through <see cref="TickOnce"/>. A runtime switches the driver to
    /// real-time mode (<see cref="StartRealTime"/> +
    /// <see cref="AdvanceRealTime"/>), pacing the same simulation core at the
    /// 20 Hz contract with bounded catch-up. This type carries no engine
    /// dependency and no client dependency: the local client host derives
    /// from it, and the dedicated server composes it directly.
    /// </summary>
    public class ServerHost
    {
        /// <summary>
        /// Default disconnect grace for session-managed matches, in server
        /// ticks (200 seconds at the 20 Hz contract, Phase 2.7 / OD-18).
        /// </summary>
        public const int DefaultDisconnectGraceTicks = 4000;

        /// <summary>
        /// Default deadline for a reattached session to send its
        /// <c>ClientReadyToResume</c> signal, in paused ticks (20 seconds at
        /// the 20 Hz contract). A client whose baseline resync failed never
        /// sends the signal, so without this the pause would last until the
        /// process ends (audit P1-05, Block 3.2).
        /// </summary>
        public const int DefaultResumeReadyTimeoutTicks = 400;

        private const double NanosecondsPerSecond = 1_000_000_000.0;

        // Well below long.MaxValue/1e9: the conversion must saturate rather
        // than overflow for a debugger-recovery frame such as 1e300 seconds.
        private const double MaxPauseFrameSeconds = 9_000_000_000.0;

        private readonly MatchServer _server;
        private readonly TickDriver _tickDriver;
        private readonly SessionManager _sessions;
        private readonly long _tickNanoseconds;

        /// <summary>
        /// The session-managed match started through
        /// <see cref="TryStartSessionMatch"/>, if any. The host runs exactly
        /// one session-managed match at a time.
        /// </summary>
        private MatchId _activeSessionMatch;

        // Sessions accepted by SessionReattached during the current pause, with
        // the paused-tick value at which they were admitted. The host lifts the
        // pause only after every one of them has sent ClientReadyToResume and
        // no session remains in reconnect grace; a session that stays silent
        // past ResumeReadyTimeoutTicks is force-closed and the pause continues
        // for whoever is left.
        private readonly Dictionary<SessionId, ulong> _awaitingResume =
            new Dictionary<SessionId, ulong>();

        // Snapshot of the waiters whose deadline elapsed, reused so the expiry
        // scan never allocates on the paused tick path.
        private readonly List<SessionId> _expiredResumeWaiters = new List<SessionId>();

        // Snapshot of the sessions of a match that just reached its terminal
        // outcome, reused so match teardown allocates nothing per tick.
        private readonly List<SessionId> _terminatedSessionBuffer = new List<SessionId>();

        // Pause bookkeeping is whole nanoseconds rather than a double: the
        // architecture gate forbids floating-point instance fields in the
        // server assembly, and this value only elapses the disconnect grace
        // window — it never decides simulated state.
        private long _pausedAccumulatorNanoseconds;
        protected ulong _pausedGraceTicks;
        private bool _isAdvancingRealTime;

        /// <summary>
        /// Creates a host around an externally-constructed server. Intended
        /// for tests and parity integrations where unit registration must be
        /// controlled by the caller. The tick driver starts in manual mode.
        /// </summary>
        public ServerHost(MatchServer server)
            : this(server, new TickDriver(), DefaultDisconnectGraceTicks)
        {
        }

        /// <summary>
        /// Creates a host around an externally-constructed server with an
        /// explicit session disconnect grace in server ticks (Phase 2.4,
        /// OD-2). The tick driver starts in manual mode.
        /// </summary>
        public ServerHost(MatchServer server, int disconnectGraceTicks)
            : this(server, new TickDriver(), disconnectGraceTicks)
        {
        }

        /// <summary>
        /// Creates a host with a fresh empty server and a driver for the
        /// canonical 20 Hz contract. The tick driver starts in manual mode.
        /// </summary>
        public ServerHost() : this(new MatchServer(), new TickDriver(), DefaultDisconnectGraceTicks)
        {
        }

        /// <summary>
        /// Creates a headless host whose tick driver is configured for an
        /// explicit server tick rate. The driver starts in manual mode.
        /// </summary>
        public ServerHost(int tickRate)
            : this(new MatchServer(), new TickDriver(tickRate), DefaultDisconnectGraceTicks)
        {
        }

        /// <summary>
        /// Creates a headless host whose server runs under the given hostility
        /// policy (Step 5.6.1): the dedicated host passes
        /// Team2v2CombatRelation.Instance for a team match and keeps the null
        /// skirmish default otherwise.
        /// </summary>
        public ServerHost(int tickRate, ICombatRelation combatRelation)
            : this(new MatchServer(combatRelation), new TickDriver(tickRate), DefaultDisconnectGraceTicks)
        {
        }

        /// <summary>
        /// N-02 (ТЗ 6.0-C): headless host whose server knows the players'
        /// factions — the dedicated host passes the lobby's faction table so
        /// faction-gated rules (Horde Bonus, GLA power exemption) and the
        /// RTS starting provisioning resolve per player.
        /// </summary>
        public ServerHost(int tickRate, ICombatRelation combatRelation, byte[] playerFactionsByPlayerId)
            : this(
                new MatchServer(combatRelation, null, playerFactionsByPlayerId),
                new TickDriver(tickRate),
                DefaultDisconnectGraceTicks)
        {
        }

        protected ServerHost(MatchServer server, TickDriver tickDriver, int disconnectGraceTicks)
        {
            _server = server ?? throw new ArgumentNullException(nameof(server));
            _tickDriver = tickDriver ?? throw new ArgumentNullException(nameof(tickDriver));
            _sessions = new SessionManager(disconnectGraceTicks);
            _tickNanoseconds = Math.Max(
                1L,
                (long)Math.Round(_tickDriver.TickDurationSeconds * NanosecondsPerSecond));
            _tickDriver.TickDue += OnDriverTickDue;
            _sessions.SessionDisconnected += (session, tick) =>
            {
                _awaitingResume.Remove(session);
                if (AutoPauseOnDisconnect)
                {
                    Pause();
                }
            };
            _sessions.SessionGraceExpired += OnSessionGraceExpired;
            _sessions.SessionClosed += OnSessionClosed;
        }

        /// <summary>
        /// Continuous session clock: simulation ticks plus the pause ticks
        /// accumulated while the simulation was frozen. Disconnect stamps and
        /// grace deadlines must use it, otherwise a link lost deep inside a
        /// tactical pause is dated before the pause started and consumes the
        /// grace budget that already elapsed (M1.1 F4).
        /// </summary>
        public ulong SessionGraceClock => _server.CurrentTick + _pausedGraceTicks;

        /// <summary>
        /// Raised when the host force-terminates a session outside the normal
        /// loss/grace path: the ready-to-resume deadline expired, or the match
        /// reached its terminal outcome. The hosting layer must deliver the
        /// terminal status to the client and detach the socket (M1.1 F3/F5).
        /// </summary>
        public event Action<SessionId, GlobalFront.Server.Transport.TransportDisconnectReason> SessionTerminated;

        /// <summary>
        /// Raised before the server simulates tick N, while the server is
        /// still at tick N-1. The client uses this to forward pending
        /// commands requested for tick N, preserving the contract that a
        /// command requested for tick N is applied during tick N.
        /// </summary>
        public event Action<ulong> TickStarting;

        /// <summary>
        /// Raised after the server has fully simulated tick N. The client
        /// presentation layer consumes <see cref="GetAllSnapshots"/> from
        /// this point, and the replication emitter attached through
        /// <see cref="AttachReplication"/> streams its deltas from here.
        /// </summary>
        public event Action<ulong> TickCompleted;

        /// <summary>
        /// Raised when tactical pause is activated (Phase 2.8, Step 2.8.2).
        /// </summary>
        public event Action Paused;

        /// <summary>
        /// Raised when simulation resumes from tactical pause (Phase 2.8, Step 2.8.2).
        /// </summary>
        public event Action Resumed;

        /// <summary>
        /// Raised when pause ticks advance directly outside of AdvanceRealTime.
        /// </summary>
        public event Action<ulong> PauseTicksAdvanced;

        /// <summary>Underlying authoritative server, exposed for diagnostics.</summary>
        public MatchServer Server => _server;

        /// <summary>
        /// The replication emitter attached through
        /// <see cref="AttachReplication"/>, or null while replication is off.
        /// </summary>
        public ServerReplicationEmitter Replication { get; private set; }

        /// <summary>
        /// The fog-of-war view installed on the authoritative server by
        /// <see cref="AttachReplication"/>, or null while none is attached.
        /// This is the same instance the OD-41 command gate consults, exposed
        /// for diagnostics and test witnesses.
        /// </summary>
        public IReplicationFilter VisibilityFilter => _server.VisibilityFilter;

        /// <summary>Underlying tick driver, exposed for diagnostics.</summary>
        public TickDriver TickDriver => _tickDriver;

        /// <summary>
        /// Session / player identity authority (Phase 2.4, ADR-008). The
        /// host owns this manager alongside the MatchServer and TickDriver;
        /// it is the sole source of authoritative PlayerId assignment.
        /// </summary>
        public SessionManager Sessions => _sessions;

        /// <summary>The session-managed match started by this host, if any.</summary>
        public MatchId ActiveSessionMatch => _activeSessionMatch;

        /// <summary>Sessions that must still signal readiness before the pause lifts.</summary>
        public int AwaitingResumeCount => _awaitingResume.Count;

        /// <summary>
        /// Paused-tick deadline for a reattached session to signal
        /// <c>ClientReadyToResume</c>. Zero or negative disables the deadline.
        /// </summary>
        public int ResumeReadyTimeoutTicks { get; set; } = DefaultResumeReadyTimeoutTicks;

        public ulong CurrentTick => _server.CurrentTick;

        public BattleOutcome Outcome => _server.Outcome;

        public int UnitCount => _server.UnitCount;

        public bool IsActive => _server != null;

        /// <summary>Driver scheduling mode (manual or real-time).</summary>
        public TickDriverMode TickDriverMode => _tickDriver.Mode;

        /// <summary>Queued (not yet simulated) time on the driver, in seconds.</summary>
        public double TickBacklogSeconds => _tickDriver.BacklogSeconds;

        /// <summary>
        /// Switches the driver to real-time pacing at the 20 Hz contract with
        /// bounded catch-up. Ticks are then scheduled by
        /// <see cref="AdvanceRealTime"/>; manual <see cref="TickOnce"/> calls
        /// are rejected until <see cref="StopRealTime"/>.
        /// </summary>
        public void StartRealTime() => _tickDriver.StartRealTime();

        /// <summary>
        /// Stops real-time pacing and returns the driver to manual mode. The
        /// tick index and backlog are preserved.
        /// </summary>
        public void StopRealTime() => _tickDriver.StopRealTime();

        /// <summary>
        /// Feeds elapsed wall time into the driver in real-time mode. Each
        /// scheduled tick runs the full two-phase host lifecycle
        /// (<see cref="TickStarting"/> → server tick →
        /// <see cref="TickCompleted"/>). Returns the number of ticks
        /// executed; returns 0 when the driver is in manual mode.
        /// When tactical pause is active, pumps in-flight keyframe slices (OD-18 / P0-3).
        /// Non-finite and negative elapsed time is rejected outright (Phase 1.0,
        /// P0-1): an infinite delta would spin the pause drain forever, and a NaN
        /// would poison the accumulators for the rest of the match.
        /// </summary>
        public int AdvanceRealTime(double elapsedSeconds)
        {
            // Zero is still a valid frame: the driver drains whatever backlog the
            // bounded catch-up left queued.
            if (double.IsNaN(elapsedSeconds) ||
                double.IsInfinity(elapsedSeconds) ||
                elapsedSeconds < 0.0)
            {
                return 0;
            }

            if (IsPaused)
            {
                PumpPausedSlices();

                _pausedAccumulatorNanoseconds = AddSaturating(
                    _pausedAccumulatorNanoseconds,
                    SecondsToNanoseconds(elapsedSeconds));
                _isAdvancingRealTime = true;
                try
                {
                    // A sleep or debugger hitch can deliver hours of wall time in one
                    // frame. Pause accounting only ever exists to elapse the disconnect
                    // grace window — the host resumes on the tick past it — so the drain
                    // stops one catch-up unit beyond that window and the remainder stays
                    // queued instead of freezing the frame (P0-1). The sum is widened
                    // before it is clamped, because a configured grace near int.MaxValue
                    // would otherwise wrap negative and drain nothing at all (P1-5).
                    var totalGraceBudget = (long)_sessions.DisconnectGraceTicks +
                                           SimulationConstants.MaxCatchUpTicksPerFrame;
                    var pauseBudget = (int)Math.Clamp(
                        totalGraceBudget, 0L, (long)int.MaxValue);
                    while (_pausedAccumulatorNanoseconds >= _tickNanoseconds &&
                           pauseBudget-- > 0)
                    {
                        _pausedAccumulatorNanoseconds -= _tickNanoseconds;
                        AdvancePauseTicks(1);
                    }
                }
                finally
                {
                    _isAdvancingRealTime = false;
                }
            }

            var executed = _tickDriver.AdvanceRealTime(elapsedSeconds);
            OnRealTimeAdvanced(elapsedSeconds);
            return executed;
        }

        /// <summary>
        /// Per-frame real-time notification hook. It lives outside the
        /// authoritative state and carries no float-typed field: the client
        /// wrapper turns it into its public <c>RealTimeAdvanced</c> event.
        /// </summary>
        protected virtual void OnRealTimeAdvanced(double elapsedSeconds)
        {
        }

        /// <summary>
        /// Advances elapsed grace ticks during tactical pause, pumping session grace expiry (Phase 2.8, P2-1).
        /// </summary>
        public void AdvancePauseTicks(ulong ticks = 1)
        {
            _pausedGraceTicks += ticks;
            _sessions.OnTickCompleted(_server.CurrentTick + _pausedGraceTicks);
            ExpireOverdueResumeWaiters();
            if (!_isAdvancingRealTime)
            {
                PauseTicksAdvanced?.Invoke(ticks);
            }
        }

        /// <summary>
        /// Force-closes reattached sessions that have not signalled readiness
        /// within <see cref="ResumeReadyTimeoutTicks"/> of paused time. Each
        /// close runs through <see cref="SessionManager.CloseSession"/>, so the
        /// normal session-closed path decides whether the pause can lift for
        /// the remaining participants.
        /// </summary>
        private void ExpireOverdueResumeWaiters()
        {
            if (!IsPaused || _awaitingResume.Count == 0 || ResumeReadyTimeoutTicks <= 0)
            {
                return;
            }

            _expiredResumeWaiters.Clear();
            foreach (var pair in _awaitingResume)
            {
                if (_pausedGraceTicks >= pair.Value + (ulong)ResumeReadyTimeoutTicks)
                {
                    _expiredResumeWaiters.Add(pair.Key);
                }
            }

            for (var index = 0; index < _expiredResumeWaiters.Count; index++)
            {
                var session = _expiredResumeWaiters[index];
                _awaitingResume.Remove(session);
                _sessions.CloseSession(session);

                // The socket must not outlive the closed session: the client
                // would otherwise stay in Resyncing forever, retrying into a
                // session the server already forgot (M1.1 F3).
                SessionTerminated?.Invoke(
                    session, GlobalFront.Server.Transport.TransportDisconnectReason.ReadyTimeout);
            }

            _expiredResumeWaiters.Clear();
        }

        /// <summary>
        /// True when tick calculation is suspended for tactical pause (Phase 2.7, OD-18).
        /// </summary>
        public bool IsPaused => _tickDriver.IsPaused;

        /// <summary>Halts tick calculation for tactical pause (OD-18).</summary>
        public void Pause()
        {
            _tickDriver.Pause();
            Paused?.Invoke();
        }

        /// <summary>Resumes tick calculation after tactical pause (OD-18/OD-20/P2-1).</summary>
        public void Resume()
        {
            _awaitingResume.Clear();
            _pausedAccumulatorNanoseconds = 0;
            _pausedGraceTicks = 0;
            _tickDriver.Resume();
            Resumed?.Invoke();
        }

        /// <summary>
        /// Lifts the tactical pause after a bound client's post-reconnect
        /// countdown completed (OD-20). Only a session marked by
        /// <c>SessionReattached</c> may complete a resume; the pause stays
        /// while any session of the active match is still inside its grace
        /// window or another reattached session has not signaled yet.
        /// </summary>
        public void OnClientReadyToResume(SessionId session)
        {
            if (!session.IsValid || !_awaitingResume.Remove(session))
            {
                return;
            }

            if (IsPaused &&
                _awaitingResume.Count == 0 &&
                !_sessions.HasDisconnectedSessionsInGrace(_activeSessionMatch))
            {
                Resume();
            }
        }

        /// <summary>
        /// When true, the host automatically halts tick scheduling via <see cref="Pause"/>
        /// whenever an active session disconnects. Defaults to true (OD-18 / P0-1).
        /// </summary>
        public bool AutoPauseOnDisconnect { get; set; } = true;

        /// <summary>
        /// Pumps keyframe slices for reconnecting clients during tactical pause (OD-18 / P0-3).
        /// </summary>
        public void PumpPausedSlices()
        {
            if (IsPaused && Replication != null)
            {
                Replication.PumpPausedSlices();
            }
        }

        /// <summary>
        /// Handles player disconnection notice, halting ticks if <see cref="AutoPauseOnDisconnect"/> is enabled (OD-18).
        /// Deprecated under P2-2: <see cref="SessionManager.SessionDisconnected"/> is the single canonical pause source.
        /// </summary>
        [Obsolete("Deprecated under P2-2. SessionManager.SessionDisconnected is the single canonical pause source.", false)]
        public void OnPlayerDisconnected(SessionId session)
        {
            if (AutoPauseOnDisconnect)
            {
                Pause();
            }
        }

        private static long SecondsToNanoseconds(double seconds)
        {
            if (seconds >= MaxPauseFrameSeconds)
            {
                return long.MaxValue / 2;
            }

            return (long)(seconds * NanosecondsPerSecond);
        }

        private static long AddSaturating(long left, long right) =>
            left > long.MaxValue - right ? long.MaxValue : left + right;

        private void OnSessionGraceExpired(SessionId session)
        {
            _awaitingResume.Remove(session);
            CheckAutoResumeAfterSessionChange();
        }

        private void OnSessionClosed(SessionId session)
        {
            _awaitingResume.Remove(session);
            CheckAutoResumeAfterSessionChange();
        }

        private void CheckAutoResumeAfterSessionChange()
        {
            // A session closing or losing its grace is not, by itself, the last
            // obligation: another reattached session may still owe its ready
            // signal. Resuming on the count alone used to lift the pause before
            // that client had resynced (audit P2-06, Block 3.3).
            if (IsPaused &&
                _awaitingResume.Count == 0 &&
                !_sessions.HasDisconnectedSessionsInGrace(_activeSessionMatch))
            {
                Resume();
            }
        }

        /// <summary>
        /// Audit 8dabda4 finding 05 (P1): pre-start pass-through to
        /// <see cref="MatchServer.SetPlayerFactions"/>. The hosting layer
        /// re-keys its lobby's slot-indexed faction table by PlayerId and
        /// installs it here before <see cref="TryStartSessionMatch"/>; the
        /// constructor overload keeps working for hosts that already own a
        /// PlayerId-keyed table.
        /// </summary>
        public void SetPlayerFactions(byte[] playerFactionsByPlayerId) =>
            _server.SetPlayerFactions(playerFactionsByPlayerId);

        /// <summary>
        /// Initializes the match from a <see cref="MatchConfig"/>, delegating
        /// to <see cref="MatchServer.InitializeMatch"/>. The server creates
        /// all units and assigns EntityIds authoritatively. Returns the
        /// server-assigned EntityIds in the same order as the config.
        /// </summary>
        public EntityId[] InitializeMatch(MatchConfig config) =>
            _server.InitializeMatch(config);

        public EntityId SpawnUnitWithEntity(
            EntityId entity,
            PlayerId owner,
            CombatStats stats,
            WorldPointMm position,
            int speedMmPerTick,
            bool autoAcquire = false,
            byte unitKind = UnitKinds.Unknown) =>
            _server.SpawnUnitWithEntity(
                entity, owner, stats, position, speedMmPerTick, autoAcquire, unitKind);

        // -----------------------------------------------------------------
        // Replication pipeline (Phase 2.6, step 2.6.4, audit P1-5). The host
        // owns the emitter lifecycle: it creates the emitter over the given
        // transport seam and drives it from TickCompleted, so every host
        // runtime (local prototype, dedicated server, integration rig) uses
        // the same replication pipeline instead of wiring it by hand.
        // -----------------------------------------------------------------

        /// <summary>
        /// Creates the <see cref="ServerReplicationEmitter"/> over
        /// <paramref name="transport"/> and hooks it to
        /// <see cref="TickCompleted"/>: from the next completed tick on, the
        /// host streams deltas and keyframes through the Phase 2.6 pipeline.
        ///
        /// Call BEFORE clients connect — session attachments are only tracked
        /// from the moment the emitter exists (the emitter is request-driven:
        /// clients pull their baseline with a SnapshotRequest). Attaching
        /// twice is an error; the config overload selects non-default
        /// protocol pacing/capacity values.
        /// </summary>
        public ServerReplicationEmitter AttachReplication(IReplicationTransport transport) =>
            AttachReplication(transport, ServerReplicationEmitterConfig.Default);

        public ServerReplicationEmitter AttachReplication(
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config) =>
            AttachReplication(transport, config, (IServerSnapshotSource)null);

        /// <summary>
        /// Attaches the emitter with a per-client view filter (ADR-014,
        /// OD-39). A null filter keeps the global stream. The filter must be
        /// composed before clients connect, like the emitter itself.
        /// </summary>
        public ServerReplicationEmitter AttachReplication(
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config,
            IReplicationFilter filter) =>
            AttachReplication(transport, config, null, filter);

        public ServerReplicationEmitter AttachReplication(
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config,
            IServerSnapshotSource snapshotSource) =>
            AttachReplication(transport, config, snapshotSource, null);

        /// <summary>
        /// The same attach, with the roster the emitter describes supplied by
        /// the caller and an optional per-client view filter. Null keeps the
        /// default <see cref="MatchServerSnapshotSource"/> and the global
        /// stream, so this overload adds seams rather than changing what the
        /// host streams: it exists because a snapshot source is the only place
        /// a consumer can decide that a unit has stopped being part of the
        /// world it replicates (a corpse leaving the roster is what makes the
        /// diff engine emit <c>DeltaRemoveRecord</c>; the server itself keeps
        /// simulating a roster it never shrinks).
        /// </summary>
        public ServerReplicationEmitter AttachReplication(
            IReplicationTransport transport,
            in ServerReplicationEmitterConfig config,
            IServerSnapshotSource snapshotSource,
            IReplicationFilter filter)
        {
            if (transport == null)
            {
                throw new ArgumentNullException(nameof(transport));
            }

            if (Replication != null)
            {
                throw new InvalidOperationException(
                    "the replication emitter is already attached to this host");
            }

            var source = snapshotSource ?? new MatchServerSnapshotSource(_server);
            var emitter = new ServerReplicationEmitter(source, transport, config, filter);
            Replication = emitter;

            // Phase 4 (OD-41): the same view that filters the stream is what
            // decides whether an attack target is hidden from its commander.
            if (filter != null)
            {
                _server.SetVisibilityFilter(filter);
            }

            TickCompleted += emitter.OnTickCompleted;
            transport.SessionReattached += OnSessionReattached;
            transport.SessionDetached += (session, reason) =>
            {
                _awaitingResume.Remove(session);
                if (reason != GlobalFront.Server.Transport.TransportDisconnectReason.ClientRequested && AutoPauseOnDisconnect)
                {
                    Pause();
                }

                CheckAutoResumeAfterSessionChange();
            };
            return emitter;
        }

        private void OnSessionReattached(SessionId session, MatchId match, PlayerId player)
        {
            if (IsPaused)
            {
                // The deadline runs on the same paused tick clock as the
                // disconnect grace, so a stalled resync cannot pin the match.
                _awaitingResume[session] = _pausedGraceTicks;
            }
        }

        public MatchCommandRejection TryEnqueueMove(
            CommandHeader header,
            EntityId[] entities,
            WorldPointMm destination,
            FormationSpec formation) =>
            _server.TryEnqueueMove(header, entities, destination, formation);

        public MatchCommandRejection TryEnqueueAttack(
            CommandHeader header,
            EntityId[] attackers,
            EntityId target) =>
            _server.TryEnqueueAttack(header, attackers, target);

        public MatchCommandRejection TryEnqueueStop(CommandHeader header, EntityId[] entities) =>
            _server.TryEnqueueStop(header, entities);

        // -----------------------------------------------------------------
        // Session / Player Identity (Phase 2.4, ADR-008). Server-authoritative
        // identity APIs delegated to the owned SessionManager, plus the
        // session gate every external command submission passes through.
        // -----------------------------------------------------------------

        /// <summary>Creates a session-managed match accepting up to <paramref name="capacity"/> players.</summary>
        public MatchId CreateSessionMatch(int capacity) => _sessions.CreateMatch(capacity);

        /// <summary>Registers a session attached through the given transport-agnostic handle.</summary>
        public SessionId CreateSession(ConnectionHandle connection) => _sessions.CreateSession(connection);

        /// <summary>Issues the next monotonic transport-agnostic connection handle.</summary>
        public ConnectionHandle CreateConnectionHandle() => _sessions.CreateConnectionHandle();

        /// <summary>
        /// Binds a session to a forming match. The server assigns the
        /// PlayerId; clients never choose it.
        /// </summary>
        public JoinResult TryJoinMatch(SessionId session, MatchId match, out PlayerId assigned) =>
            _sessions.TryJoinMatch(session, match, out assigned);

        /// <summary>
        /// Frees a forming match's player slot for a session that detached
        /// before the start (M1.1 P2-2). No-op once the match is running.
        /// </summary>
        public bool ReleaseFormingSlot(SessionId session) =>
            _sessions.ReleaseFormingSlot(session);

        /// <summary>
        /// Session-aware match start (OD-6): maps the host-supplied template
        /// onto the assigned PlayerIds deterministically and initializes the
        /// authoritative server. Returns false — leaving the match forming —
        /// when the roster does not exactly cover the template slots.
        /// </summary>
        public bool TryStartSessionMatch(MatchId match, MatchConfig template, out EntityId[] entityIds)
        {
            if (!_sessions.TryStartMatch(match, template, _server, out entityIds))
            {
                return false;
            }

            _activeSessionMatch = match;
            _awaitingResume.Clear();
            return true;
        }

        /// <summary>Explicitly retires a running session-managed match (terminal outcomes are detected per tick).</summary>
        public bool NotifySessionMatchFinished(MatchId match) => _sessions.NotifyMatchFinished(match);

        /// <summary>Reports a lost connection for a connected session, starting the grace window.</summary>
        public bool NotifyConnectionLost(SessionId session, ulong atTick) =>
            _sessions.NotifyConnectionLost(session, atTick);

        /// <summary>Rebinds a disconnected session within the grace window and issues the reconnect receipt.</summary>
        public ReconnectResult TryReconnectSession(
            SessionId session,
            ConnectionHandle newConnection,
            ulong atTick,
            out ReconnectReceipt receipt) =>
            _sessions.TryReconnect(session, newConnection, atTick, out receipt);

        /// <summary>Terminates a session; its slot (if any) is abandoned and the PlayerId retired.</summary>
        public bool CloseSession(SessionId session) => _sessions.CloseSession(session);

        /// <summary>Read-only view of one session, for tests and diagnostics.</summary>
        public bool TryGetSession(SessionId session, out SessionRecord record) =>
            _sessions.TryGetSession(session, out record);

        /// <summary>
        /// Session-gated move submission (Phase 2.4). The session gate
        /// decides attribution and binding first; only a command from a
        /// connected session whose bound PlayerId equals
        /// <c>header.Player</c> reaches the unchanged MatchServer validation.
        /// </summary>
        public SessionCommandResult TrySessionMove(
            SessionId session,
            CommandHeader header,
            EntityId[] entities,
            WorldPointMm destination,
            FormationSpec formation)
        {
            var rejection = _sessions.ValidateCommand(session, header);
            if (rejection != SessionRejection.None)
            {
                return SessionCommandResult.Rejected(rejection);
            }

            // Audit finding 03 (P0): a tactical pause refuses an otherwise-valid
            // session's command BEFORE it enters MatchServer — no schedule
            // mutation and no sequence consumed. The local channel collapses
            // this session refusal to MatchCommandRejection.SessionRejected.
            // The check sits after the session gate so a fake/foreign session
            // keeps its original rejection priority.
            if (IsPaused)
            {
                return SessionCommandResult.Rejected(SessionRejection.MatchNotRunning);
            }

            return SessionCommandResult.FromMatch(
                _server.TryEnqueueMove(header, entities, destination, formation));
        }

        /// <summary>Session-gated attack submission (Phase 2.4). See <see cref="TrySessionMove"/>.</summary>
        public SessionCommandResult TrySessionAttack(
            SessionId session,
            CommandHeader header,
            EntityId[] attackers,
            EntityId target)
        {
            var rejection = _sessions.ValidateCommand(session, header);
            if (rejection != SessionRejection.None)
            {
                return SessionCommandResult.Rejected(rejection);
            }

            // Audit finding 03 (P0): a tactical pause refuses an otherwise-valid
            // session's command BEFORE it enters MatchServer — no schedule
            // mutation and no sequence consumed. The local channel collapses
            // this session refusal to MatchCommandRejection.SessionRejected.
            // The check sits after the session gate so a fake/foreign session
            // keeps its original rejection priority.
            if (IsPaused)
            {
                return SessionCommandResult.Rejected(SessionRejection.MatchNotRunning);
            }

            return SessionCommandResult.FromMatch(
                _server.TryEnqueueAttack(header, attackers, target));
        }

        /// <summary>Session-gated stop submission (Phase 2.4). See <see cref="TrySessionMove"/>.</summary>
        public SessionCommandResult TrySessionStop(SessionId session, CommandHeader header, EntityId[] entities)
        {
            var rejection = _sessions.ValidateCommand(session, header);
            if (rejection != SessionRejection.None)
            {
                return SessionCommandResult.Rejected(rejection);
            }

            // Audit finding 03 (P0): a tactical pause refuses an otherwise-valid
            // session's command BEFORE it enters MatchServer — no schedule
            // mutation and no sequence consumed. The local channel collapses
            // this session refusal to MatchCommandRejection.SessionRejected.
            // The check sits after the session gate so a fake/foreign session
            // keeps its original rejection priority.
            if (IsPaused)
            {
                return SessionCommandResult.Rejected(SessionRejection.MatchNotRunning);
            }

            return SessionCommandResult.FromMatch(_server.TryEnqueueStop(header, entities));
        }

        /// <summary>Session-gated build submission (ТЗ 6.1-B). See <see cref="TrySessionMove"/>:
        /// the session gate decides attribution first; only a command from a
        /// connected session whose bound PlayerId equals <c>header.Player</c>
        /// reaches the unchanged <see cref="MatchServer.TryOrderBuild"/> validation.</summary>
        public SessionCommandResult TrySessionBuild(
            SessionId session,
            CommandHeader header,
            EntityId builder,
            BlueprintId blueprint,
            int gridCellX,
            int gridCellZ)
        {
            var rejection = _sessions.ValidateCommand(session, header);
            if (rejection != SessionRejection.None)
            {
                return SessionCommandResult.Rejected(rejection);
            }

            // Audit finding 03 (P0): a tactical pause refuses an otherwise-valid
            // session's command BEFORE it enters MatchServer — no schedule
            // mutation and no sequence consumed. The local channel collapses
            // this session refusal to MatchCommandRejection.SessionRejected.
            // The check sits after the session gate so a fake/foreign session
            // keeps its original rejection priority.
            if (IsPaused)
            {
                return SessionCommandResult.Rejected(SessionRejection.MatchNotRunning);
            }

            return SessionCommandResult.FromMatch(
                _server.TryOrderBuild(header, builder, blueprint, gridCellX, gridCellZ));
        }

        /// <summary>Session-gated production submission (ТЗ 6.1-C). See <see cref="TrySessionBuild"/>:
        /// the session gate decides attribution first; only a command from a
        /// connected session whose bound PlayerId equals <c>header.Player</c>
        /// reaches the unchanged <see cref="MatchServer.TryScheduleProduction"/>.</summary>
        public SessionCommandResult TrySessionProduce(
            SessionId session,
            CommandHeader header,
            EntityId factory,
            BlueprintId blueprint)
        {
            var rejection = _sessions.ValidateCommand(session, header);
            if (rejection != SessionRejection.None)
            {
                return SessionCommandResult.Rejected(rejection);
            }

            // Audit finding 03 (P0): a tactical pause refuses an otherwise-valid
            // session's command BEFORE it enters MatchServer — no schedule
            // mutation and no sequence consumed. The local channel collapses
            // this session refusal to MatchCommandRejection.SessionRejected.
            // The check sits after the session gate so a fake/foreign session
            // keeps its original rejection priority.
            if (IsPaused)
            {
                return SessionCommandResult.Rejected(SessionRejection.MatchNotRunning);
            }

            return SessionCommandResult.FromMatch(
                _server.TryScheduleProduction(header, factory, blueprint));
        }

        /// <summary>Session-gated cancel submission (ТЗ 6.1-C). See <see cref="TrySessionBuild"/>:
        /// slotIndex −1 cancels a construction frame, 0..8 a production slot.</summary>
        public SessionCommandResult TrySessionCancel(
            SessionId session,
            CommandHeader header,
            EntityId target,
            int slotIndex)
        {
            var rejection = _sessions.ValidateCommand(session, header);
            if (rejection != SessionRejection.None)
            {
                return SessionCommandResult.Rejected(rejection);
            }

            // Audit finding 03 (P0): a tactical pause refuses an otherwise-valid
            // session's command BEFORE it enters MatchServer — no schedule
            // mutation and no sequence consumed. The local channel collapses
            // this session refusal to MatchCommandRejection.SessionRejected.
            // The check sits after the session gate so a fake/foreign session
            // keeps its original rejection priority.
            if (IsPaused)
            {
                return SessionCommandResult.Rejected(SessionRejection.MatchNotRunning);
            }

            return SessionCommandResult.FromMatch(
                _server.TryOrderCancel(header, target, slotIndex));
        }

        /// <summary>
        /// Session-gated AssignBuilder submission (audit finding 09, subpackage
        /// 2B-1). See <see cref="TrySessionBuild"/>: the session gate runs first,
        /// then the tactical-pause policy (MatchNotRunning), then the unchanged
        /// <see cref="MatchServer.TryOrderAssignBuilder"/>.
        /// </summary>
        public SessionCommandResult TrySessionAssignBuilder(
            SessionId session,
            CommandHeader header,
            EntityId builder,
            EntityId site)
        {
            var rejection = _sessions.ValidateCommand(session, header);
            if (rejection != SessionRejection.None)
            {
                return SessionCommandResult.Rejected(rejection);
            }

            // Audit finding 03 policy preserved: a tactical pause refuses an
            // otherwise-valid session's command BEFORE it enters MatchServer —
            // no schedule mutation and no sequence consumed. The local channel
            // collapses this session refusal to MatchCommandRejection.SessionRejected.
            // The check sits after the session gate so a fake/foreign session
            // keeps its original rejection priority.
            if (IsPaused)
            {
                return SessionCommandResult.Rejected(SessionRejection.MatchNotRunning);
            }

            return SessionCommandResult.FromMatch(
                _server.TryOrderAssignBuilder(header, builder, site));
        }

        /// <summary>
        /// Deterministically executes exactly one authoritative tick in
        /// manual driver mode, running the two-phase host lifecycle. Returns
        /// false when the driver is in real-time mode, where the schedule is
        /// owned by <see cref="AdvanceRealTime"/>.
        /// </summary>
        public bool TickOnce() => _tickDriver.AdvanceManualTick();

        /// <summary>
        /// Returns a snapshot of every unit in deterministic entity-id order.
        /// The presentation layer calls this after <see cref="TickCompleted"/>
        /// to synchronize its view objects from authoritative state.
        /// </summary>
#pragma warning disable CS0618
        public ServerUnitSnapshot[] GetAllSnapshots() => _server.GetAllSnapshots();
#pragma warning restore CS0618

        /// <summary>
        /// Allocation-free presentation snapshot read (Phase 1.0 sprint 5): copies
        /// every unit into the caller-owned buffer and returns how many were
        /// written, or -1 when the buffer cannot hold the whole roster. The
        /// presentation layer sizes its buffer from
        /// <see cref="SimulationConstants.MaxUnitsPerMatch"/>, which is what the
        /// server's spawn cap enforces, so -1 is unreachable from a live match.
        /// </summary>
        public int CopySnapshots(Span<ServerUnitSnapshot> destination) =>
            _server.CopySnapshots(destination);

        public bool TryGetUnit(EntityId entity, out ServerUnitSnapshot snapshot) =>
            _server.TryGetUnit(entity, out snapshot);

        private void OnDriverTickDue(ulong tick)
        {
            TickStarting?.Invoke(tick);
            _server.TickOnce();
            TickCompleted?.Invoke(tick);

            // Phase 2.4 (ADR-008): grace expiry is tick-based (OD-2) and runs
            // after the tick contract; it never blocks or reorders ticks.
            _sessions.OnTickCompleted(tick);

            // A terminal authoritative outcome retires the session-managed
            // match: a finished match accepts no joins and no commands.
            if (_activeSessionMatch.IsValid && _server.Outcome.IsTerminal &&
                _sessions.NotifyMatchFinished(_activeSessionMatch))
            {
                // Every attached client must learn the outcome once: commands
                // are refused from now on, and a silent socket would leave the
                // client in Established or in an endless reconnect loop
                // (M1.1 F5).
                _sessions.CopyMatchSessions(_activeSessionMatch, _terminatedSessionBuffer);
                for (var index = 0; index < _terminatedSessionBuffer.Count; index++)
                {
                    SessionTerminated?.Invoke(
                        _terminatedSessionBuffer[index],
                        GlobalFront.Server.Transport.TransportDisconnectReason.MatchFinished);
                }

                _terminatedSessionBuffer.Clear();
            }
        }
    }
}
