using GlobalFront.Core.Model;

namespace GlobalFront.Server.Replication
{
    /// <summary>
    /// Optional extension of <see cref="IReplicationFilter"/> for filters that
    /// can enumerate the real entity ids visible to a player at an exact tick
    /// without deriving them from mask bit numbers. The replication emitter
    /// uses this to match base-tick and target-tick visible sets by entity id;
    /// legacy filters that only implement <see cref="IReplicationFilter"/> keep
    /// their bit-indexed path.
    /// </summary>
    public interface IVisibilityEntitySetFilter
    {
        /// <summary>
        /// Copies the visible entity ids at <paramref name="tick"/> in strictly
        /// ascending id order. Returns false when the tick history is missing
        /// or the destination cannot hold the whole set.
        /// </summary>
        bool TryCopyVisibleEntities(
            ulong tick,
            PlayerId player,
            System.Span<EntityId> destination,
            out int count);
    }
}
