using System;
using GlobalFront.Core.Movement;

namespace GlobalFront.Core.Structures
{
    /// <summary>
    /// Deterministic integer snapping of placement coordinates onto a millimetre
    /// lattice. Snapping is a network-desync guard, not a movement restriction —
    /// buildings may be ordered anywhere on the map (Generals / Contra X style).
    /// Half-away-from-zero rounding keeps positive and negative coordinates
    /// symmetric: 250 lands on 500, -250 lands on -500.
    /// </summary>
    public static class SnapGrid
    {
        public const int DefaultSnapStepMm = 500;

        /// <summary>
        /// Rounds <paramref name="coordMm"/> to the nearest multiple of
        /// <paramref name="stepMm"/>; exact halves round away from zero. The
        /// <c>long</c> intermediates keep the half-step shift exact for every
        /// coordinate inside simulation bounds (|coord| &lt; int.MaxValue - step).
        /// </summary>
        public static int SnapCoordinate(int coordMm, int stepMm = DefaultSnapStepMm)
        {
            if (stepMm <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stepMm), stepMm, "Snap step must be strictly positive.");
            }

            return coordMm >= 0
                ? (int)(((long)coordMm + stepMm / 2) / stepMm * stepMm)
                : (int)(((long)coordMm - stepMm / 2) / stepMm * stepMm);
        }

        /// <summary>Snaps both axes of <paramref name="point"/> onto the lattice.</summary>
        public static WorldPointMm SnapPosition(WorldPointMm point, int stepMm = DefaultSnapStepMm)
        {
            return new WorldPointMm(SnapCoordinate(point.X, stepMm), SnapCoordinate(point.Z, stepMm));
        }

        /// <summary>
        /// Floors <paramref name="coordMm"/> onto the grid cell that contains it
        /// (ТЗ 6.1-B). Cell <c>n</c> covers <c>[n * step, (n + 1) * step)</c> and its
        /// centre sits at <c>n * step + step / 2</c> — the exact mapping
        /// <c>MatchServer.TryOrderBuild</c> applies to wire grid cells, so the client's
        /// ghost and the server's building land on the same lattice. The negative
        /// branch shifts before dividing because C# integer division truncates toward
        /// zero, and a cell floor must not.
        /// </summary>
        public static int WorldMmToGridCell(int coordMm, int stepMm = DefaultSnapStepMm)
        {
            if (stepMm <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stepMm), stepMm, "Snap step must be strictly positive.");
            }

            return coordMm >= 0
                ? coordMm / stepMm
                : (coordMm - stepMm + 1) / stepMm;
        }

        /// <summary>
        /// Audit finding 08 (P1), subpackage 2A: the EXACT centre of one grid
        /// cell on one axis, in millimetres — <c>cell * stepMm + stepMm / 2</c>.
        /// This is the mapping the wire Build gate resolves a cell to and the
        /// client ghost draws; it never re-snaps an already-resolved centre.
        /// The <c>long</c> intermediate keeps the product exact; a result that
        /// cannot fit <see cref="int"/> throws — network callers range-check
        /// the cell BEFORE calling (MatchServer.ValidateBuildGeometry keeps its
        /// MaxGridCellCoordinate refusal ahead of any multiplication).
        /// </summary>
        public static int GridCellToCenterMm(int cell, int stepMm = DefaultSnapStepMm)
        {
            if (stepMm <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(stepMm), stepMm, "Snap step must be strictly positive.");
            }

            long center = (long)cell * stepMm + stepMm / 2;
            if (center < int.MinValue || center > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cell), cell, "The cell centre does not fit a 32-bit millimetre coordinate.");
            }

            return (int)center;
        }

        /// <summary>
        /// Audit finding 08: the exact centre of cell (cellX, cellZ) on both
        /// axes — the single shared mapping for the server geometry gate, the
        /// client placement controller and the ghost view.
        /// </summary>
        public static WorldPointMm GridCellToCenterPointMm(int cellX, int cellZ, int stepMm = DefaultSnapStepMm)
        {
            return new WorldPointMm(GridCellToCenterMm(cellX, stepMm), GridCellToCenterMm(cellZ, stepMm));
        }

        /// <summary>
        /// True when both axes of <paramref name="point"/> sit inside the map
        /// extent. Pure integer bounds test — added in Step 5.3.1 for rally
        /// points; default extent is the OD-27 competitive map.
        /// </summary>
        public static bool ValidateInBounds(WorldPointMm point, int mapHalfExtentMm = BuildingPlacementRegistry.DefaultHalfExtentMm)
        {
            return point.X >= -mapHalfExtentMm && point.X <= mapHalfExtentMm
                && point.Z >= -mapHalfExtentMm && point.Z <= mapHalfExtentMm;
        }
    }
}
