using GlobalFront.Core.Economy;

namespace GlobalFront.Client.UI
{
    /// <summary>
    /// Isolated display model of the resource and power HUD (Phase 6.1, ТЗ 6.1-A):
    /// the credit ledger and power-grid balance the server publishes once a second
    /// through the replication bridge's <c>TryGetLatestPlayerState</c>.
    ///
    /// <b>The contract this type is the enforcement point for.</b> OD-24 says the HUD
    /// must not format a string or dirty a graphic on a frame where the observed state
    /// did not change. The bridge re-serves the same payload every frame between the
    /// 1 Hz syncs, so this model folds "did anything the player can see differ from
    /// what was drawn last frame" into one boolean: <see cref="UpdateFromPayload"/>
    /// returns true only when at least one displayed value moved, and the presenter
    /// formats and writes on that frame alone.
    ///
    /// A plain class on purpose: it has no Unity lifecycle, holds no Unity objects,
    /// and comparing five ints and a bool allocates nothing, which keeps the whole
    /// unchanged-frame path of the HUD free of GC pressure.
    /// </summary>
    public sealed class ResourceEconomyHudState
    {
        /// <summary>Saturating credit balance as of the latest sync.</summary>
        public int Credits { get; private set; }

        /// <summary>Lifetime income accumulator as of the latest sync.</summary>
        public int TotalHarvestedCredits { get; private set; }

        /// <summary>Power grid output as of the latest sync.</summary>
        public int PowerProduced { get; private set; }

        /// <summary>Power grid demand as of the latest sync.</summary>
        public int PowerConsumed { get; private set; }

        /// <summary>Blackout flag (net power below zero and not exempt).</summary>
        public bool IsLowPower { get; private set; }

        /// <summary>False until the first payload arrives, or again after <see cref="Reset"/>.</summary>
        public bool HasState { get; private set; }

        /// <summary>
        /// Folds the payload into the display state and reports whether anything the
        /// HUD shows changed. The first payload after construction or <see cref="Reset"/>
        /// is always a change — <see cref="HasState"/> turning true is itself something
        /// the panel turns from placeholders into numbers.
        /// </summary>
        public bool UpdateFromPayload(in PlayerStateSyncPayload payload)
        {
            if (HasState &&
                Credits == payload.Credits &&
                TotalHarvestedCredits == payload.TotalHarvestedCredits &&
                PowerProduced == payload.PowerProduced &&
                PowerConsumed == payload.PowerConsumed &&
                IsLowPower == payload.IsLowPower)
            {
                return false;
            }

            Credits = payload.Credits;
            TotalHarvestedCredits = payload.TotalHarvestedCredits;
            PowerProduced = payload.PowerProduced;
            PowerConsumed = payload.PowerConsumed;
            IsLowPower = payload.IsLowPower;
            HasState = true;
            return true;
        }

        /// <summary>Drops the state, so the next payload is published as a change again.</summary>
        public void Reset()
        {
            Credits = 0;
            TotalHarvestedCredits = 0;
            PowerProduced = 0;
            PowerConsumed = 0;
            IsLowPower = false;
            HasState = false;
        }
    }
}
