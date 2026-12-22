using System;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Combat;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Client.Presentation
{
    /// <summary>
    /// One selection-driven RTS request, already reduced to what the authoritative
    /// command layer needs (Phase 3, step 3.5).
    ///
    /// A struct over a span-of-entities rather than three command classes because the
    /// controller is the place that knows what the player asked for, and the
    /// <see cref="Core.Commands.CommandHeader"/> ordering contract
    /// (<c>RequestedTick → PlayerId → Sequence</c>) is not its concern. This is the
    /// client's intent; turning it into a validated
    /// <see cref="MoveCommand"/>/<see cref="AttackCommand"/>/<see cref="StopCommand"/>
    /// is the sink's job, and the authoritative server keeps being the only place that
    /// decides whether it is legal.
    ///
    /// <see cref="GetEntity"/> reads through a shared buffer the controller refills per
    /// request, so a sink that wants to keep a command beyond the call has to copy it.
    /// That is the same lifetime the existing
    /// <see cref="PrototypeCommandQueue"/> gives its callers, and it is what keeps the
    /// selection path allocation-free: a 400-unit drag would otherwise allocate an
    /// array per emitted command.
    /// </summary>
    public readonly struct IssuedCommand
    {
        private readonly EntityId[] _entities;
        private readonly int _entityCount;

        internal IssuedCommand(
            CommandHeader header,
            EntityId[] entities,
            int entityCount,
            WorldPointMm destination,
            EntityId target,
            FormationSpec formation,
            EntityId builder = default,
            BlueprintId blueprint = default,
            int gridCellX = 0,
            int gridCellZ = 0,
            int slotIndex = 0)
        {
            _entities = entities;
            _entityCount = entityCount;
            Header = header;
            Destination = destination;
            Target = target;
            Formation = formation;
            Builder = builder;
            Blueprint = blueprint;
            GridCellX = gridCellX;
            GridCellZ = gridCellZ;
            SlotIndex = slotIndex;
        }

        /// <summary>Player attribution, sequence and requested tick.</summary>
        public CommandHeader Header { get; }

        /// <summary>Move destination; meaningless for attack and stop.</summary>
        public WorldPointMm Destination { get; }

        /// <summary>Attack target; meaningless for move and stop.</summary>
        public EntityId Target { get; }

        /// <summary>Formation the move destination is spread into.</summary>
        public FormationSpec Formation { get; }

        /// <summary>The builder a build command orders around; meaningless otherwise.</summary>
        public EntityId Builder { get; }

        /// <summary>The blueprint a build command places; meaningless otherwise.</summary>
        public BlueprintId Blueprint { get; }

        /// <summary>Grid cell a build command places at; meaningless otherwise.</summary>
        public int GridCellX { get; }

        /// <summary>Grid cell a build command places at; meaningless otherwise.</summary>
        public int GridCellZ { get; }

        /// <summary>Queue slot a cancel targets (−1 = construction frame); meaningless otherwise.</summary>
        public int SlotIndex { get; }

        /// <summary>The request kind, carried by the header.</summary>
        public GameCommandType Kind => Header.Type;

        /// <summary>How many entities this request addresses.</summary>
        public int EntityCount => _entityCount;

        /// <summary>
        /// Entity <paramref name="index"/> of the request, in the canonical ascending
        /// <see cref="EntityId.Value"/> order the controller keeps its selection in.
        /// Out-of-range reads come back invalid instead of throwing, so a sink walking
        /// to <see cref="EntityCount"/> cannot be tripped by a stale count.
        /// </summary>
        public EntityId GetEntity(int index) =>
            _entities != null && (uint)index < (uint)_entityCount
                ? _entities[index]
                : default;
    }

    /// <summary>
    /// Where the selection layer hands its requests to the client loop (step 3.5).
    ///
    /// An interface rather than a direct <see cref="ICommandChannel"/> call because the
    /// two halves of the job differ: selection decides synchronously, on the frame the
    /// player clicked, while submission is owned by the loop, which knows the current
    /// tick window, the session attribution and where the match is actually hosted
    /// (local host today, transport later, per ADR-007/ADR-009). The seam also lets an
    /// EditMode test read exactly what a click decided without standing up a server.
    /// </summary>
    public interface IUnitCommandSink
    {
        /// <summary>
        /// Hands over one request. Implementations must not retain
        /// <see cref="IssuedCommand.GetEntity"/>'s backing buffer past the call.
        /// </summary>
        void Submit(in IssuedCommand command);
    }

    /// <summary>
    /// Sink that forwards selection requests to an <see cref="ICommandChannel"/>
    /// (step 3.5) — the production path.
    ///
    /// It copies each request into an exactly-sized array rather than handing over the
    /// controller's shared buffer, because <see cref="ICommandChannel"/> takes an
    /// <see cref="EntityId"/> array whose length <em>is</em> the count. That is one
    /// small allocation per click, which is the cost the pre-existing
    /// <see cref="PrototypeCommandQueue"/> path already pays and is not on the
    /// per-frame budget: a player cannot generate more than a few commands a second,
    /// whereas the selection maintenance runs every frame for every unit.
    ///
    /// Nothing here re-validates legality. <c>MatchServer</c> already runs
    /// <see cref="MoveCommand.TryCreate"/> and <see cref="AttackCommand.TryCreate"/> on
    /// the authoritative side, and duplicating those rules client-side would give the
    /// two copies room to disagree.
    /// </summary>
    /// <summary>
    /// Honest outcome of the last command attempt (audit subpackage 3A, item 22):
    /// local send, authoritative admission and later execution are distinct.
    /// <list type="bullet">
    /// <item><description><see cref="None"/> — no attempt yet.</description></item>
    /// <item><description><see cref="Sent"/> — handed to the network channel; no
    /// answer from the server yet.</description></item>
    /// <item><description><see cref="Accepted"/> — the authoritative side
    /// accepted the order into its schedule; execution is still a later,
    /// separate event.</description></item>
    /// <item><description><see cref="Rejected"/> — refused locally before
    /// sending or refused by the server's admission ACK.</description></item>
    /// <item><description><see cref="Unknown"/> — timeout, disconnect or ring
    /// eviction closed a pending attempt without an answer. Never counted as
    /// refused.</description></item>
    /// </list>
    /// </summary>
    public enum CommandOutcomeState : byte
    {
        None = 0,
        Sent = 1,
        Accepted = 2,
        Rejected = 3,
        Unknown = 4
    }

    /// <summary>
    /// Sink that forwards selection requests to an <see cref="ICommandChannel"/>
    /// (step 3.5) and tracks the honest result of the last attempt (audit
    /// subpackage 3A, item 22).
    ///
    /// It copies each request into an exactly-sized array rather than handing over the
    /// controller's shared buffer, because <see cref="ICommandChannel"/> takes an
    /// <see cref="EntityId"/> array whose length <em>is</em> the count. That is one
    /// small allocation per click, which is the cost the pre-existing
    /// <see cref="PrototypeCommandQueue"/> path already pays and is not on the
    /// per-frame budget: a player cannot generate more than a few commands a second,
    /// whereas the selection maintenance runs every frame for every unit.
    ///
    /// Nothing here re-validates legality; dynamic checks stay in
    /// <c>ExecuteBuild</c>/<c>ExecuteProduce</c> and are observed separately.
    /// </summary>
    public sealed class UnitCommandChannelSink : IUnitCommandSink, IDisposable
    {
        /// <summary>Bounded preallocated pending-command storage.</summary>
        public const int PendingCapacity = 32;

        /// <summary>Default finite timeout for a pending network ACK.</summary>
        public const long DefaultTimeoutMs = 5_000;

        private struct PendingCommand
        {
            public bool Valid;
            public int AttemptId;
            public uint Sequence;
            public PlayerId Player;
            public SessionId Session;
            public GameCommandType Kind;
            public long DeadlineMs;
        }

        private readonly ICommandChannel _channel;
        private readonly NetworkCommandChannel _network;
        private readonly Action<CommandAckPayload> _ackHandler;
        private readonly Action _lostHandler;
        private readonly PendingCommand[] _pending = new PendingCommand[PendingCapacity];
        private bool _disposed;
        private long _nowMs;
        private int _nextAttemptId;
        private int _lastAttemptId;
        private int _pendingCount;

        public UnitCommandChannelSink(ICommandChannel channel, long timeoutMs = DefaultTimeoutMs)
        {
            _channel = channel ?? throw new ArgumentNullException(nameof(channel));
            if (timeoutMs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            }

            TimeoutMs = timeoutMs;
            _network = channel as NetworkCommandChannel;
            if (_network != null)
            {
                _ackHandler = OnNetworkAck;
                _lostHandler = OnSessionLost;
                _network.CommandResultReceived += _ackHandler;
                _network.SessionLost += _lostHandler;
            }
        }

        /// <summary>Monotonic timeout applied to pending network attempts.</summary>
        public long TimeoutMs { get; }

        /// <summary>Result code of the last rejected (or rejected-ACK) attempt.</summary>
        public MatchCommandRejection LastRejection { get; private set; }

        /// <summary>Exact session-gate reason when the refusal was session-level.</summary>
        public SessionRejection LastSessionRejection { get; private set; }

        /// <summary>Kind of the newer of the attempts seen, so a HUD can name it.</summary>
        public GameCommandType LastKind { get; private set; }

        /// <summary>Five-state outcome of the newest attempt.</summary>
        public CommandOutcomeState LastOutcome { get; private set; }

        /// <summary>
        /// Requests whose hand-off into the channel succeeded (Issued): the
        /// network channel queued them or the local/test channel accepted them.
        /// This is NOT a confirmation of authoritative acceptance.
        /// </summary>
        public int SubmittedCount { get; private set; }

        /// <summary>Requests handed over since construction, accepted or refused.</summary>
        public int AttemptedCount { get; private set; }

        /// <summary>Unique refusals (local pre-flight or negative ACK), counted once per command.</summary>
        public int RejectedCount { get; private set; }

        /// <summary>
        /// Monotonic version of the visible outcome/counters; the HUD updates on
        /// any change (submit, ACK, timeout, disconnect) without needing a new order.
        /// </summary>
        public int OutcomeRevision { get; private set; }

        /// <summary>Pending network attempts currently awaiting an answer.</summary>
        public int PendingCount => _pendingCount;

        public void Submit(in IssuedCommand command)
        {
            if (_disposed)
            {
                return;
            }

            LastKind = command.Kind;
            AttemptedCount++;
            var attemptId = ++_nextAttemptId;
            _lastAttemptId = attemptId;

            var rejection = SubmitToChannel(in command);
            if (rejection != MatchCommandRejection.None)
            {
                LastSessionRejection = (_channel as ICommandChannelDiagnostics)?.LastSessionRejection
                    ?? SessionRejection.None;
                RecordRejected(attemptId, rejection, LastSessionRejection);
                return;
            }

            SubmittedCount++;
            LastSessionRejection = SessionRejection.None;
            if (_network != null)
            {
                RegisterPending(attemptId, in command);
                Publish(attemptId, CommandOutcomeState.Sent, MatchCommandRejection.None, SessionRejection.None);
            }
            else
            {
                // Local and test channels return the authoritative admission
                // result immediately; Accepted still does not mean executed.
                Publish(attemptId, CommandOutcomeState.Accepted, MatchCommandRejection.None, SessionRejection.None);
            }
        }

        private MatchCommandRejection SubmitToChannel(in IssuedCommand command)
        {
            // Audit finding 09: AssignBuilder carries its two ids in Builder and
            // Target, so it never needs the array the legacy multi-entity kinds
            // copy their payload into.
            if (command.Kind == GameCommandType.AssignBuilder)
            {
                return _channel.TrySubmitAssignBuilder(
                    command.Header,
                    command.Builder,
                    command.Target);
            }

            var entities = new EntityId[command.EntityCount];
            for (var index = 0; index < entities.Length; index++)
            {
                entities[index] = command.GetEntity(index);
            }

            return command.Kind switch
            {
                GameCommandType.Move => _channel.TrySubmitMove(
                    command.Header,
                    entities,
                    command.Destination,
                    command.Formation),
                GameCommandType.Attack => _channel.TrySubmitAttack(
                    command.Header,
                    entities,
                    command.Target),
                GameCommandType.Stop => _channel.TrySubmitStop(command.Header, entities),
                GameCommandType.Build => _channel.TrySubmitBuild(
                    command.Header,
                    command.Builder,
                    command.Blueprint,
                    command.GridCellX,
                    command.GridCellZ),
                GameCommandType.Produce => _channel.TrySubmitProduce(
                    command.Header,
                    command.Target,
                    command.Blueprint),
                GameCommandType.Cancel => _channel.TrySubmitCancel(
                    command.Header,
                    command.Target,
                    command.SlotIndex),
                _ => MatchCommandRejection.HeaderRejected,
            };
        }

        private void RegisterPending(int attemptId, in IssuedCommand command)
        {
            var slot = -1;
            for (var index = 0; index < _pending.Length; index++)
            {
                if (!_pending[index].Valid)
                {
                    slot = index;
                    break;
                }
            }

            if (slot < 0)
            {
                // Bounded storage: evict the oldest pending attempt (smallest
                // attempt id) as Unknown. Its late ACK is ignored because the
                // slot no longer exists; the newest attempt remains tracked.
                var oldestSlot = 0;
                var oldestAttempt = int.MaxValue;
                for (var index = 0; index < _pending.Length; index++)
                {
                    if (_pending[index].AttemptId < oldestAttempt)
                    {
                        oldestAttempt = _pending[index].AttemptId;
                        oldestSlot = index;
                    }
                }

                var evicted = _pending[oldestSlot];
                _pending[oldestSlot].Valid = false;
                _pendingCount--;
                if (evicted.AttemptId == _lastAttemptId)
                {
                    LastOutcome = CommandOutcomeState.Unknown;
                    LastRejection = MatchCommandRejection.None;
                    LastSessionRejection = SessionRejection.None;
                }

                OutcomeRevision++;
                slot = oldestSlot;
            }

            var deadline = _nowMs > long.MaxValue - TimeoutMs
                ? long.MaxValue
                : _nowMs + TimeoutMs;
            _pending[slot] = new PendingCommand
            {
                Valid = true,
                AttemptId = attemptId,
                Sequence = command.Header.Sequence,
                Player = command.Header.Player,
                Session = _network.Endpoint.Session,
                Kind = command.Kind,
                DeadlineMs = deadline,
            };
            _pendingCount++;
        }

        /// <summary>
        /// Advances the monotonic clock and expires pending attempts whose
        /// finite deadline passed. Works identically while tactical pause holds
        /// the simulation ticks, because time is supplied by the caller.
        /// </summary>
        public void Pump(long nowMs)
        {
            if (_disposed)
            {
                return;
            }

            if (nowMs > _nowMs)
            {
                _nowMs = nowMs;
            }

            var now = _nowMs;
            for (var index = 0; index < _pending.Length; index++)
            {
                if (!_pending[index].Valid || now < _pending[index].DeadlineMs)
                {
                    continue;
                }

                var expired = _pending[index];
                _pending[index].Valid = false;
                _pendingCount--;
                CloseUnknown(expired.AttemptId);
            }
        }

        private void OnNetworkAck(CommandAckPayload ack)
        {
            if (_disposed || _network == null)
            {
                return;
            }

            var endpoint = _network.Endpoint;
            if (endpoint.State != ClientTransportState.Established ||
                !ack.Player.IsValid ||
                ack.Player != endpoint.Player)
            {
                return;
            }

            // Oldest pending attempt for this sequence/player/session. A
            // duplicate or late ACK finds nothing and is ignored; two commands
            // deliberately sharing a sequence resolve in send order.
            var slot = -1;
            var bestAttempt = int.MaxValue;
            for (var index = 0; index < _pending.Length; index++)
            {
                var entry = _pending[index];
                if (entry.Valid &&
                    entry.Sequence == ack.CommandSequence &&
                    entry.Player == ack.Player &&
                    entry.Session == endpoint.Session &&
                    entry.AttemptId < bestAttempt)
                {
                    bestAttempt = entry.AttemptId;
                    slot = index;
                }
            }

            if (slot < 0)
            {
                return;
            }

            var pending = _pending[slot];
            _pending[slot].Valid = false;
            _pendingCount--;

            // Audit followup 3A P2: an answer that arrives at or after the
            // finite deadline is no longer allowed to turn the attempt into
            // Accepted/Rejected. The caller normally advances Pump before
            // pumping the transport; this check keeps the contract even if an
            // ACK is dispatched first. On now >= deadline the outcome is
            // Unknown and no refusal is counted.
            if (_nowMs >= pending.DeadlineMs)
            {
                CloseUnknown(pending.AttemptId);
                return;
            }

            if (ack.Session != SessionRejection.None)
            {
                RecordRejected(pending.AttemptId, ack.Command, ack.Session);
            }
            else if (ack.Command != MatchCommandRejection.None)
            {
                RecordRejected(pending.AttemptId, ack.Command, SessionRejection.None);
            }
            else
            {
                Publish(pending.AttemptId, CommandOutcomeState.Accepted,
                    MatchCommandRejection.None, SessionRejection.None);
            }
        }

        private void OnSessionLost()
        {
            if (_disposed)
            {
                return;
            }

            CloseAllPendingAsUnknown();
        }

        private void CloseAllPendingAsUnknown()
        {
            for (var index = 0; index < _pending.Length; index++)
            {
                if (!_pending[index].Valid)
                {
                    continue;
                }

                var entry = _pending[index];
                _pending[index].Valid = false;
                _pendingCount--;
                CloseUnknown(entry.AttemptId);
            }
        }

        private void CloseUnknown(int attemptId)
        {
            if (attemptId == _lastAttemptId &&
                LastOutcome == CommandOutcomeState.Sent)
            {
                LastOutcome = CommandOutcomeState.Unknown;
                LastRejection = MatchCommandRejection.None;
                LastSessionRejection = SessionRejection.None;
            }

            OutcomeRevision++;
        }

        private void RecordRejected(
            int attemptId,
            MatchCommandRejection rejection,
            SessionRejection sessionRejection)
        {
            RejectedCount++;
            if (attemptId == _lastAttemptId)
            {
                LastOutcome = CommandOutcomeState.Rejected;
                LastRejection = rejection;
                LastSessionRejection = sessionRejection;
            }

            OutcomeRevision++;
        }

        private void Publish(
            int attemptId,
            CommandOutcomeState outcome,
            MatchCommandRejection rejection,
            SessionRejection sessionRejection)
        {
            if (attemptId == _lastAttemptId)
            {
                LastOutcome = outcome;
                LastRejection = rejection;
                LastSessionRejection = sessionRejection;
            }

            OutcomeRevision++;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            // Audit followup 3A P2: close pending attempts as Unknown before
            // unsubscribing and clearing, so a direct sink Dispose cannot leave
            // LastOutcome stuck at Sent with no pending entry. Completed
            // outcomes stay exactly as they were.
            CloseAllPendingAsUnknown();

            _disposed = true;
            if (_network != null)
            {
                _network.CommandResultReceived -= _ackHandler;
                _network.SessionLost -= _lostHandler;
            }

            for (var index = 0; index < _pending.Length; index++)
            {
                _pending[index].Valid = false;
            }

            _pendingCount = 0;
        }
    }
}
