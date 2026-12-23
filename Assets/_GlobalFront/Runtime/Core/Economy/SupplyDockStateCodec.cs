using System;

namespace GlobalFront.Core.Economy
{
    /// <summary>
    /// Authoritative depletion state of the fixed starting supply docks.
    /// Shared broadcast to every bound session (the docks are neutral world
    /// objects; no owner-private data is carried).
    /// </summary>
    public readonly struct SupplyDockStatePayload
    {
        public SupplyDockStatePayload(byte version, byte dockCount, byte depletedFlags)
        {
            Version = version;
            DockCount = dockCount;
            DepletedFlags = depletedFlags;
        }

        public byte Version { get; }

        /// <summary>Number of fixed docks the flags describe (0..MaxDocks).</summary>
        public byte DockCount { get; }

        /// <summary>Bit i set means stable dock index i is depleted.</summary>
        public byte DepletedFlags { get; }

        public bool IsValid =>
            Version == SupplyDockStateCodec.Version &&
            DockCount <= SupplyDockStateCodec.MaxDocks &&
            (DepletedFlags & ~((1 << DockCount) - 1)) == 0;

        public bool IsDepleted(int dockIndex) =>
            IsValid && dockIndex >= 0 && dockIndex < DockCount &&
            (DepletedFlags & (1 << dockIndex)) != 0;
    }

    /// <summary>
    /// Wire codec for the public supply-dock depletion broadcast (audit
    /// subpackage 3B-2). Fixed 3-byte body on the framed Control envelope,
    /// <c>TransportMessageType.SupplyDockState</c> (opcode 16):
    /// <code>
    /// [0] version      = 1
    /// [1] dockCount    = 0..MaxDocks (2 for the 1v1 layout)
    /// [2] depletedFlags bit i = stable dock index i has RemainingDollars == 0
    /// </code>
    /// Version 1 is additive: PlayerStateSync (opcode 15 v2, owner-private)
    /// is untouched. Unknown version/count or stray high bits are rejected by
    /// the receiver and never mutate displayed dock state.
    /// </summary>
    public static class SupplyDockStateCodec
    {
        public const byte Opcode = 16;

        public const byte Version = 1;

        public const int MaxDocks = 8;

        public const int BodySizeBytes = 3;

        public static int Encode(byte[] buffer, int offset, SupplyDockStatePayload payload)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }

            if (offset < 0 || offset + BodySizeBytes > buffer.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            if (!payload.IsValid)
            {
                return 0;
            }

            buffer[offset] = payload.Version;
            buffer[offset + 1] = payload.DockCount;
            buffer[offset + 2] = payload.DepletedFlags;
            return BodySizeBytes;
        }

        public static bool TryDecode(
            ReadOnlySpan<byte> body,
            out SupplyDockStatePayload payload)
        {
            payload = default;
            if (body.Length != BodySizeBytes)
            {
                return false;
            }

            var candidate = new SupplyDockStatePayload(body[0], body[1], body[2]);
            if (!candidate.IsValid)
            {
                return false;
            }

            payload = candidate;
            return true;
        }
    }
}
