using System;
using GlobalFront.Core.Movement;

namespace GlobalFront.Core.Economy
{
    /// <summary>
    /// Immutable placement/economy description of one neutral supply dock.
    /// Shared by the server (economy/placement registration) and the client
    /// (placement ghost and procedural visual), so both sides can never
    /// disagree about where a starting dock sits or how large it is.
    /// </summary>
    public readonly struct SupplyDockSpec : IEquatable<SupplyDockSpec>
    {
        public SupplyDockSpec(
            int index,
            ulong entityId,
            WorldPointMm position,
            int footprintWidthCells,
            int footprintHeightCells,
            int initialDollars)
        {
            if (index < 0 || index >= RtsSupplyDockLayout.MaxDocks)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            if (entityId == 0UL)
            {
                throw new ArgumentOutOfRangeException(nameof(entityId));
            }

            if (!position.IsWithinSimulationBounds)
            {
                throw new ArgumentOutOfRangeException(nameof(position));
            }

            if (footprintWidthCells <= 0 || footprintHeightCells <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(footprintWidthCells));
            }

            if (initialDollars <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(initialDollars));
            }

            Index = index;
            EntityId = entityId;
            Position = position;
            FootprintWidthCells = footprintWidthCells;
            FootprintHeightCells = footprintHeightCells;
            InitialDollars = initialDollars;
        }

        /// <summary>Stable index on the wire (depletion flag bit).</summary>
        public int Index { get; }

        /// <summary>
        /// Non-zero world-object id outside the unit id range: docks are not
        /// roster units and never consume an auto-assigned EntityId.
        /// </summary>
        public ulong EntityId { get; }

        public WorldPointMm Position { get; }

        public int FootprintWidthCells { get; }

        public int FootprintHeightCells { get; }

        public int InitialDollars { get; }

        public bool Equals(SupplyDockSpec other) =>
            Index == other.Index &&
            EntityId == other.EntityId &&
            Position == other.Position &&
            FootprintWidthCells == other.FootprintWidthCells &&
            FootprintHeightCells == other.FootprintHeightCells &&
            InitialDollars == other.InitialDollars;

        public override bool Equals(object obj) =>
            obj is SupplyDockSpec other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Index, EntityId, Position, FootprintWidthCells, FootprintHeightCells, InitialDollars);
    }

    /// <summary>
    /// Single source of truth for the symmetric starting supply docks of the
    /// 1v1 RTS skirmish (<c>MatchRosterMode.RtsStartingBase</c> +
    /// <c>MatchTopologyMode.Skirmish1v1</c>). Both the dedicated/loopback
    /// roster builder and the client presentation read the same descriptors:
    /// two neutral docks mirrored at X ±68 000 mm — clear of the starting HQ
    /// (centred at ±60 000 mm, 8x8 cells) and the starting builder (±55 000 mm).
    /// </summary>
    public static class RtsSupplyDockLayout
    {
        /// <summary>Fixed dock count for the 1v1 skirmish layout.</summary>
        public const int MaxDocks = 2;

        public const int FootprintWidthCells = 4;
        public const int FootprintHeightCells = 4;

        /// <summary>
        /// Starting reserve: comfortably covers the 17 full loads of the USA
        /// payback scenario and a full match; finite so depletion exists.
        /// </summary>
        public const int InitialDollars = 30_000;

        // High-bit ids cannot collide with the auto-issued 63-bit unit ids
        // (MatchServer.MaxEncodableEntityValue) and are never encodable as
        // roster entities, so the liveness cleanup never touches a dock.
        public const ulong FirstDockEntityId = 0x8000_0000_0000_0001UL;
        public const ulong SecondDockEntityId = 0x8000_0000_0000_0002UL;

        public const int FirstDockXmm = -68_000;
        public const int SecondDockXmm = 68_000;

        public static SupplyDockSpec GetDock(int index)
        {
            switch (index)
            {
                case 0:
                    return new SupplyDockSpec(
                        0, FirstDockEntityId, new WorldPointMm(FirstDockXmm, 0),
                        FootprintWidthCells, FootprintHeightCells, InitialDollars);
                case 1:
                    return new SupplyDockSpec(
                        1, SecondDockEntityId, new WorldPointMm(SecondDockXmm, 0),
                        FootprintWidthCells, FootprintHeightCells, InitialDollars);
                default:
                    throw new ArgumentOutOfRangeException(nameof(index));
            }
        }

        public static SupplyDockSpec[] CreateSpecs()
        {
            var specs = new SupplyDockSpec[MaxDocks];
            for (var index = 0; index < MaxDocks; index++)
            {
                specs[index] = GetDock(index);
            }

            return specs;
        }
    }
}
