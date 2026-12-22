using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Server;

namespace GlobalFront.Client
{
    /// <summary>
    /// Optional diagnostics surface for channels that can report the exact
    /// session-gate refusal behind <see cref="MatchCommandRejection.SessionRejected"/>
    /// (audit subpackage 3A, item 22). Channels that collapse the session
    /// reason keep working: the sink falls back to
    /// <see cref="GlobalFront.Server.Sessions.SessionRejection.None"/>.
    /// </summary>
    public interface ICommandChannelDiagnostics
    {
        GlobalFront.Server.Sessions.SessionRejection LastSessionRejection { get; }
    }

    /// <summary>
    /// Abstraction that decouples the client-side command queue from a
    /// specific authoritative backend. Implementations forward validated
    /// commands to either a local <see cref="LocalMatchHost"/> or a future
    /// network transport without changing gameplay logic.
    ///
    /// This is the Command Channel Abstraction described in Phase 2:
    /// <code>
    /// PrototypeCommandQueue
    ///         ↓
    /// ICommandChannel
    ///         ├── LocalCommandChannel   (wraps LocalMatchHost)
    ///         └── NetworkCommandChannel (future)
    /// </code>
    ///
    /// All methods return <see cref="MatchCommandRejection"/> so the caller
    /// can surface server-side validation failures to the player HUD.
    /// </summary>
    public interface ICommandChannel
    {
        /// <summary>
        /// Submits a move command to the authoritative backend. The backend
        /// validates ownership, entity liveness and formation bounds before
        /// scheduling the command for execution.
        /// </summary>
        MatchCommandRejection TrySubmitMove(
            CommandHeader header,
            EntityId[] entities,
            WorldPointMm destination,
            FormationSpec formation);

        /// <summary>
        /// Submits an attack command to the authoritative backend. The
        /// backend validates attacker ownership, target existence and target
        /// liveness before scheduling the command.
        /// </summary>
        MatchCommandRejection TrySubmitAttack(
            CommandHeader header,
            EntityId[] attackers,
            EntityId target);

        /// <summary>
        /// Submits a stop command to the authoritative backend. The backend
        /// validates entity ownership and liveness before clearing movement
        /// and attack targets for the specified entities.
        /// </summary>
        MatchCommandRejection TrySubmitStop(
            CommandHeader header,
            EntityId[] entities);

        /// <summary>
        /// Submits a build command (ТЗ 6.1-B) to the authoritative backend. The
        /// backend resolves the blueprint, validates the builder and checks the
        /// grid cell against the placement registry before spending credits.
        /// </summary>
        MatchCommandRejection TrySubmitBuild(
            CommandHeader header,
            EntityId builder,
            BlueprintId blueprint,
            int gridCellX,
            int gridCellZ);

        /// <summary>
        /// Submits a production order (ТЗ 6.1-C) to the authoritative backend. The
        /// backend resolves the blueprint, validates the factory and debits the
        /// cost before enqueuing the unit.
        /// </summary>
        MatchCommandRejection TrySubmitProduce(
            CommandHeader header,
            EntityId factory,
            BlueprintId blueprint);

        /// <summary>
        /// Submits a cancel (ТЗ 6.1-C) to the authoritative backend.
        /// <paramref name="slotIndex"/> of -1 cancels a construction frame (full
        /// refund, grid cells freed); 0..8 cancels one production queue slot
        /// (full refund).
        /// </summary>
        MatchCommandRejection TrySubmitCancel(
            CommandHeader header,
            EntityId target,
            int slotIndex);

        /// <summary>
        /// Submits an AssignBuilder (audit finding 09): assign
        /// <paramref name="builder"/> to the existing construction frame
        /// <paramref name="site"/>. The backend re-validates ownership, kind and
        /// liveness at execution; the builder kind is derived from the player's
        /// faction on the server and never travels on the wire.
        /// </summary>
        MatchCommandRejection TrySubmitAssignBuilder(
            CommandHeader header,
            EntityId builder,
            EntityId site);
    }
}