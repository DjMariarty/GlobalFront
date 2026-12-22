using System;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Server;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;

namespace GlobalFront.Client
{
    /// <summary>
    /// Network implementation of <see cref="ICommandChannel"/> (Phase 2.5,
    /// ADR-009). The interface contract is unchanged:
    /// <c>TrySubmit*</c> return values are LOCAL pre-flight/queued results
    /// ONLY — <see cref="MatchCommandRejection.None"/> means the command was
    /// queued for delivery, NOT that the authoritative server accepted it.
    /// The authoritative result arrives asynchronously through
    /// <see cref="CommandResultReceived"/> carrying both Phase 2.4 rejection
    /// details (<see cref="SessionRejection"/> and
    /// <see cref="MatchCommandRejection"/>), so the reason of a rejection is
    /// never lost.
    /// </summary>
    public sealed class NetworkCommandChannel : ICommandChannel, ICommandChannelDiagnostics, IDisposable
    {
        private readonly ClientTransportEndpoint _endpoint;
        private readonly Action<CommandAckPayload> _ackHandler;
        private readonly Action<TransportDisconnectReason> _lostHandler;
        private readonly Action<TransportDisconnectReason> _terminatedHandler;
        private bool _disposed;
        private readonly byte[] _encodeBuffer =
            new byte[CommandWireCodec.HeaderSizeBytes +
                1 + SimulationConstantsMaxEntities() * 8 + 32];

        /// <summary>
        /// Authoritative command result delivered asynchronously by the
        /// server. A pending (not yet acked) command must never be
        /// interpreted as accepted.
        /// </summary>
        public event Action<CommandAckPayload> CommandResultReceived;

        /// <summary>
        /// Raised once per transport loss/termination so observers can close
        /// pending attempts as Unknown before a new session starts. The sink
        /// subscribes exactly once and releases symmetrically in Dispose.
        /// </summary>
        public event Action SessionLost;

        public NetworkCommandChannel(ClientTransportEndpoint endpoint)
        {
            _endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _ackHandler = OnCommandAck;
            _lostHandler = OnEndpointLost;
            _terminatedHandler = OnEndpointTerminated;
            _endpoint.CommandAckReceived += _ackHandler;
            _endpoint.Lost += _lostHandler;
            _endpoint.Terminated += _terminatedHandler;
        }

        public ClientTransportEndpoint Endpoint => _endpoint;

        /// <summary>Exact session-gate reason of the last local pre-flight refusal.</summary>
        public SessionRejection LastSessionRejection { get; private set; }

        public MatchCommandRejection TrySubmitMove(
            CommandHeader header,
            EntityId[] entities,
            WorldPointMm destination,
            FormationSpec formation)
        {
            if (_disposed || _endpoint.State != ClientTransportState.Established)
            {
                return SessionUnavailable();
            }

            if (entities == null || entities.Length == 0 ||
                entities.Length > SimulationConstantsMaxEntities())
            {
                return InvalidPayloadRefusal();
            }

            var length = CommandWireCodec.EncodeMove(
                _encodeBuffer, header, entities, destination, formation);
            return TrySendCommand(length);
        }

        public MatchCommandRejection TrySubmitAttack(
            CommandHeader header,
            EntityId[] attackers,
            EntityId target)
        {
            if (_disposed || _endpoint.State != ClientTransportState.Established)
            {
                return SessionUnavailable();
            }

            if (attackers == null || attackers.Length == 0 ||
                attackers.Length > SimulationConstantsMaxEntities())
            {
                return InvalidPayloadRefusal();
            }

            var length = CommandWireCodec.EncodeAttack(_encodeBuffer, header, attackers, target);
            return TrySendCommand(length);
        }

        public MatchCommandRejection TrySubmitStop(CommandHeader header, EntityId[] entities)
        {
            if (_disposed || _endpoint.State != ClientTransportState.Established)
            {
                return SessionUnavailable();
            }

            if (entities == null || entities.Length == 0 ||
                entities.Length > SimulationConstantsMaxEntities())
            {
                return InvalidPayloadRefusal();
            }

            var length = CommandWireCodec.EncodeStop(_encodeBuffer, header, entities);
            return TrySendCommand(length);
        }

        public MatchCommandRejection TrySubmitBuild(
            CommandHeader header,
            EntityId builder,
            BlueprintId blueprint,
            int gridCellX,
            int gridCellZ)
        {
            if (_disposed || _endpoint.State != ClientTransportState.Established)
            {
                return SessionUnavailable();
            }

            if (!builder.IsValid || blueprint.Value == 0)
            {
                return InvalidPayloadRefusal();
            }

            var length = CommandWireCodec.EncodeBuild(
                _encodeBuffer, header, blueprint, gridCellX, gridCellZ, builder);
            return TrySendCommand(length);
        }

        public MatchCommandRejection TrySubmitProduce(
            CommandHeader header,
            EntityId factory,
            BlueprintId blueprint)
        {
            if (_disposed || _endpoint.State != ClientTransportState.Established)
            {
                return SessionUnavailable();
            }

            if (!factory.IsValid || blueprint.Value == 0)
            {
                return InvalidPayloadRefusal();
            }

            var length = CommandWireCodec.EncodeProduce(_encodeBuffer, header, factory, blueprint);
            return TrySendCommand(length);
        }

        public MatchCommandRejection TrySubmitCancel(
            CommandHeader header,
            EntityId target,
            int slotIndex)
        {
            if (_disposed || _endpoint.State != ClientTransportState.Established)
            {
                return SessionUnavailable();
            }

            if (!target.IsValid || slotIndex < -1 || slotIndex > 8)
            {
                return InvalidPayloadRefusal();
            }

            var length = CommandWireCodec.EncodeCancel(_encodeBuffer, header, target, slotIndex);
            return TrySendCommand(length);
        }

        public MatchCommandRejection TrySubmitAssignBuilder(
            CommandHeader header,
            EntityId builder,
            EntityId site)
        {
            if (_disposed || _endpoint.State != ClientTransportState.Established)
            {
                return SessionUnavailable();
            }

            if (!builder.IsValid || !site.IsValid)
            {
                return InvalidPayloadRefusal();
            }

            var length = CommandWireCodec.EncodeAssignBuilder(_encodeBuffer, header, builder, site);
            return TrySendCommand(length);
        }

        private MatchCommandRejection TrySendCommand(int length)
        {
            if (_disposed)
            {
                return DisposedRefusal();
            }

            if (_endpoint.TrySendCommand(_encodeBuffer, length))
            {
                LastSessionRejection = SessionRejection.None;
                return MatchCommandRejection.None;
            }

            LastSessionRejection = SessionRejection.SessionNotConnected;
            return MatchCommandRejection.SessionRejected;
        }

        private MatchCommandRejection SessionUnavailable()
        {
            if (_disposed)
            {
                return DisposedRefusal();
            }

            LastSessionRejection = SessionRejection.SessionNotConnected;
            return MatchCommandRejection.SessionRejected;
        }

        private MatchCommandRejection DisposedRefusal()
        {
            LastSessionRejection = SessionRejection.SessionClosed;
            return MatchCommandRejection.SessionRejected;
        }

        private MatchCommandRejection InvalidPayloadRefusal()
        {
            LastSessionRejection = SessionRejection.None;
            return MatchCommandRejection.InvalidPayload;
        }

        private void OnCommandAck(CommandAckPayload ack) => CommandResultReceived?.Invoke(ack);

        private void OnEndpointLost(TransportDisconnectReason reason) => SessionLost?.Invoke();

        private void OnEndpointTerminated(TransportDisconnectReason reason) => SessionLost?.Invoke();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _endpoint.CommandAckReceived -= _ackHandler;
            _endpoint.Lost -= _lostHandler;
            _endpoint.Terminated -= _terminatedHandler;
            SessionLost?.Invoke();
        }

        private static int SimulationConstantsMaxEntities() =>
            GlobalFront.Core.Simulation.SimulationConstants.MaxSelectedEntities;
    }
}
