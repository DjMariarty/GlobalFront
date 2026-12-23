namespace GlobalFront.Core.Catalog
{
    /// <summary>
    /// Audit 8dabda4 finding 01 (P0): the single default-deny production
    /// matrix shared by the authoritative server gate
    /// (<c>MatchServer.TryScheduleProduction</c>) and the production menu
    /// (<c>ProductionMenuPresenter.RefreshEntries</c>). Before this rule the
    /// server accepted any non-Building blueprint from any registered
    /// production building — a USA barracks queued Chinese infantry, tanks,
    /// defenses and superweapons — while the real role/faction filter lived
    /// only in the client. Both sides now consult this one function, so a
    /// button the menu shows is exactly an order the server accepts.
    ///
    /// Default-deny: everything not explicitly allowed is refused. Pure and
    /// allocation-free (no LINQ, no boxing) — safe on the command hot path.
    /// </summary>
    public static class ProductionRules
    {
        /// <summary>
        /// True when <paramref name="producer"/> may queue
        /// <paramref name="product"/> for a player of
        /// <paramref name="playerFaction"/> (<see cref="FactionId.None"/> when
        /// the host runs without a faction map).
        ///
        /// Rules: both rows carry a real non-neutral faction; the product's
        /// faction equals the producer's; with a declared player faction both
        /// also equal it; a zero footprint guards against a stationary row
        /// slipping through a catalog category error. The producer's canonical
        /// role admits: barracks → Infantry, war factory → Vehicle, HQ →
        /// strictly its own faction's builder (audit subpackage 3B-2). Every
        /// other producer (Supply, Airfield, Defense, Superweapon, unknown
        /// ids) produces nothing, and Aircraft stay denied until an airfield
        /// role exists.
        /// </summary>
        public static bool CanProduceBlueprint(
            in BlueprintDefinition producer,
            in BlueprintDefinition product,
            byte playerFaction)
        {
            if (producer.Faction == FactionId.None ||
                product.Faction == FactionId.None)
            {
                return false;
            }

            if (product.Faction != producer.Faction)
            {
                return false;
            }

            if (playerFaction != FactionId.None &&
                (producer.Faction != playerFaction ||
                 product.Faction != playerFaction))
            {
                return false;
            }

            // Stationary rows must never queue, even if a catalog error put a
            // building in a mobile category: mobile rows have no footprint.
            if (product.FootprintWidthCells != 0 ||
                product.FootprintHeightCells != 0)
            {
                return false;
            }

            if (FactionRosterCompletenessValidator.IsHqBlueprint(producer.Id.Value))
            {
                // Audit subpackage 3B-2: an HQ produces strictly its own
                // faction's builder — no combat infantry/vehicles, no
                // harvesters, no foreign builders and no structures.
                return FactionRosterCompletenessValidator.IsBuilderBlueprint(product.Id.Value) &&
                       product.Id.Value ==
                       FactionRosterCompletenessValidator.GetBuilderBlueprintId(producer.Faction);
            }

            if (FactionRosterCompletenessValidator.IsBarracksBlueprint(producer.Id.Value))
            {
                return product.Category == BlueprintCategory.Infantry;
            }

            if (FactionRosterCompletenessValidator.IsFactoryBlueprint(producer.Id.Value))
            {
                return product.Category == BlueprintCategory.Vehicle;
            }

            return false;
        }
    }
}