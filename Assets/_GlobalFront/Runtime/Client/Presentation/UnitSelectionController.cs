using System;
using GlobalFront.Client.Catalog;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Commands;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.Core.Simulation;
using GlobalFront.Core.Structures;
using UnityEngine;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Client.Presentation
{
    /// <summary>
    /// What a pointer press turned out to be once it released (step 3.5). Both
    /// candidates share the whole first half of their life — press, travel, hover —
    /// and differ only in distance, so the gesture is reported rather than requested.
    /// </summary>
    public enum SelectionGesture : byte
    {
        /// <summary>No press was outstanding.</summary>
        None = 0,

        /// <summary>Released inside the drag threshold: a single-unit click.</summary>
        Click = 1,

        /// <summary>Released past the drag threshold: a screen-space marquee.</summary>
        Marquee = 2,
    }

    /// <summary>
    /// Who the player currently has selected, and what clicking does to that set
    /// (Phase 3, step 3.5, ADR-012).
    ///
    /// A plain class, not a <see cref="UnityEngine.Object"/>, for the same reason
    /// <see cref="UnitViewBinder"/> and <see cref="UnitOverlayBatcher"/> are: it holds
    /// no scene state, its whole input is a slot table plus a projection, and standing
    /// it up in a test must not need a GameObject or a frame boundary.
    ///
    /// Two rules shape everything below.
    ///
    /// <b>No physics.</b> Picking and marquee are arithmetic over the binder's bound
    /// slots — see <see cref="UnitPickMath"/> for why a collider raycast cannot work
    /// against a pooled hull with an instanced overlay ring. Ownership and archetype
    /// come from <see cref="ClientReplicationWorld"/> rather than from the view, which
    /// deliberately caches none of either: <see cref="UnitView"/> is presentation
    /// state, and reading authority off the view would let a client-side guess decide
    /// whose units a command moves.
    ///
    /// <b>Canonical order.</b> The selection is stored sorted ascending by
    /// <see cref="EntityId.Value"/>, so the head of the array <em>is</em> the
    /// server-legal subset when a selection outgrows
    /// <see cref="SimulationConstants.MaxSelectedEntities"/>, and two clients with the
    /// same units selected send the same payload regardless of the order the player
    /// dragged through them.
    /// </summary>
    public sealed class UnitSelectionController
    {
        /// <summary>Pointer travel below which a press-release is a click, not a box.</summary>
        public const float DefaultDragThresholdPixels = 6f;

        /// <summary>
        /// Pick radius floor in metres. The prototype catalogue gives every archetype
        /// a 500 mm footprint, so without a floor a scout at zoomed-out scale is a few
        /// pixels wide and clicking it becomes a test of eyesight rather than of
        /// intent. One metre at the default 25 m camera height is roughly the width a
        /// unit occupies on screen.
        /// </summary>
        public const float DefaultMinimumPickRadiusMetres = 1f;

        /// <summary>
        /// Camera height that widens the pick floor by one copy of itself, so the
        /// clickable circle keeps its size <em>on screen</em> rather than on the ground.
        ///
        /// The pointer's ground point comes from a ray-plane intersection, so a pixel
        /// of mouse travel buys more metres of ground the higher the camera sits: at the
        /// slice's 150 m overview one metre is a couple of pixels, and the floor above
        /// stops being a floor there — the player aims at a unit, clicks half a unit
        /// away, and loses their whole selection to the empty-ground rule. Dividing the
        /// altitude by this keeps one metre of reach per 35 m of height, which is where
        /// the default floor already sat at the low zoom the constant was tuned for.
        /// </summary>
        public const float PickRadiusAltitudeStepMetres = 35f;

        /// <summary>
        /// Ceiling on the altitude-widened pick floor, in metres.
        ///
        /// The widening exists so a unit stays clickable from the slice's 260 m
        /// overview, and it is a <em>selection</em> forgiveness: a player who clicks
        /// beside a tank meant the tank. Kept uncapped it also becomes a targeting
        /// rule, because the same reach is what decides whether a right-click names a
        /// unit or a patch of ground — at 150 m the floor is 4.3 m and at 260 m it is
        /// 7.4 m, while the armies' own formation grid is 8.5 m, so a click on free
        /// ground between two files is inside the reach of whichever unit sits in the
        /// next row and reads as an attack order on an enemy. Capped here, the
        /// forgiveness still covers the pixel a unit occupies on screen at any zoom
        /// without ever claiming ground that is visibly empty.
        /// </summary>
        public const float MaxSelectionPickRadiusMetres = 3.5f;

        /// <summary>Gap between two clicks on one unit that still counts as a double-click.</summary>
        public const double DefaultDoubleClickWindowSeconds = 0.30;

        /// <summary>
        /// Column spacing for a move formation, matching the prototype controller's
        /// <c>FormationSpacingMm</c>. <see cref="FormationSpec"/> requires a positive,
        /// even value, and the authoritative side validates the resulting layout.
        /// </summary>
        public const int DefaultFormationSpacingMillimetres = 3200;

        /// <summary>
        /// Squared compare tolerance for picking. Two units at genuinely identical
        /// positions produce bit-identical distances, so the tie-break has to fire on
        /// exact equality; this only absorbs the last bit of the multiply-add in the
        /// distance, where "closer" and "equidistant" would otherwise flip on noise.
        /// </summary>
        private const float DistanceTieEpsilon = 1e-6f;

        private const int NoSlot = -1;

        private readonly UnitViewBinder _binder;
        private readonly ClientReplicationWorld _world;

        /// <summary>
        /// Blueprint ids with a positive footprint on both axes, pre-indexed once
        /// at construction for the temporary right-click frame heuristic (audit
        /// finding 09) — never rebuilt per click.
        /// </summary>
        private readonly bool[] _positiveFootprintByBlueprint;

        /// <summary>Selected entities, ascending by value; <see cref="_selectedSlots"/> is parallel.</summary>
        private readonly ulong[] _selectedEntities;

        private readonly int[] _selectedSlots;

        /// <summary>
        /// Entity buffer handed to the sink. Sized to the server's ceiling rather than
        /// to the selection because no request may ever carry more, and refilling one
        /// fixed buffer keeps the command path out of the allocation pattern the
        /// pre-existing <see cref="PrototypeCommandQueue"/> has.
        /// </summary>
        private readonly EntityId[] _commandEntities =
            new EntityId[SimulationConstants.MaxSelectedEntities];

        private readonly int _capacity;

        private int _selectedCount;
        private uint _nextSequence = 1;
        private bool _pointerHeld;
        private Vector2 _pressOriginPx;
        private EntityId _hoveredEntity;

        // A resync resets the replicated world before the keyframe arrives, so
        // a frame boundary can observe a completely empty mirror while every
        // selected unit is still alive on the server. Pruning during that gap
        // would drop the whole selection and make the ring repair pointless
        // (audit P2-07).
        private int _observedResetCount;
        private bool _holdSelectionAcrossReset;

        private float _dragThresholdPixels = DefaultDragThresholdPixels;
        private float _minimumPickRadiusMetres = DefaultMinimumPickRadiusMetres;
        private double _doubleClickWindowSeconds = DefaultDoubleClickWindowSeconds;
        private int _formationSpacingMillimetres = DefaultFormationSpacingMillimetres;

        /// <summary>
        /// Identity of the last single-clicked unit, and when it happened. Kept as a
        /// raw entity value plus a caller-supplied clock rather than
        /// <see cref="Time.time"/>: the double-click rule has to be assertable in
        /// EditMode at an exact 0.29/0.31 second boundary, and a test cannot move
        /// <c>Time.time</c>.
        /// </summary>
        private ulong _lastClickEntity;
        private double _lastClickSeconds;

        public UnitSelectionController(
            UnitViewBinder binder,
            ClientReplicationWorld world,
            PlayerId localPlayer,
            int capacity = 0,
            IBlueprintCatalog blueprints = null)
        {
            if (binder == null)
            {
                throw new ArgumentNullException(nameof(binder));
            }

            if (world == null)
            {
                throw new ArgumentNullException(nameof(world));
            }

            _binder = binder;
            _world = world;
            LocalPlayerId = localPlayer;
            _observedResetCount = world.ResetCount;
            BlueprintFootprintTable.Resolve(blueprints, out _positiveFootprintByBlueprint);

            // A selection can never hold more entries than there are slots to bind,
            // so the binder's own walk length is both the default and the hard ceiling.
            var slots = binder.SlotCount;
            _capacity = capacity > 0 && capacity < slots ? capacity : slots;
            _selectedEntities = new ulong[_capacity];
            _selectedSlots = new int[_capacity];
        }

        /// <summary>
        /// The player whose units are selectable and commandable. Assignable because
        /// the client learns it from the server at match start (ADR-008) and may be
        /// handed a different one after a reconnect.
        /// </summary>
        public PlayerId LocalPlayerId { get; set; }

        /// <summary>
        /// Unified owned-building status source (audit subpackage 3A), shared
        /// with <see cref="GlobalFront.Client.UI.ProductionMenuPresenter"/>
        /// and keyed by the real owner EntityId. Right-click never infers a
        /// frame from <c>FrameMaximumHealth</c>; a null source fails closed as
        /// Unknown for builder clicks on own buildings.
        /// </summary>
        public OwnedBuildingStateSource BuildingStates { get; set; }

        /// <summary>
        /// Drag distance in pixels that turns a click into a marquee. A non-finite or
        /// negative value falls back to the default rather than throwing: this is set
        /// from options screen data, and a poisoned field must not take selection down
        /// with it. Zero is legal — it means every pixel of travel is a box.
        /// </summary>
        public float DragThresholdPixels
        {
            get => _dragThresholdPixels;
            set => _dragThresholdPixels = SanitizeNonNegative(value, DefaultDragThresholdPixels);
        }

        /// <summary>
        /// Floor on the pick radius, so small footprints stay clickable. Sanitised like
        /// <see cref="DragThresholdPixels"/>; it is a compare bound, so a NaN would make
        /// every unit unclickable rather than throw.
        ///
        /// A base rather than the whole answer: through a camera projector it is widened
        /// with the camera's altitude, per <see cref="PickRadiusAltitudeStepMetres"/>, and
        /// that widening is bounded by <see cref="MaxSelectionPickRadiusMetres"/>.
        /// </summary>
        public float MinimumPickRadiusMetres
        {
            get => _minimumPickRadiusMetres;
            set => _minimumPickRadiusMetres = SanitizeNonNegative(value, DefaultMinimumPickRadiusMetres);
        }

        /// <summary>
        /// Double-click window in seconds. Sanitised like the others: the window is
        /// compared against a clock delta, so a NaN reads as "never a double-click".
        /// </summary>
        public double DoubleClickWindowSeconds
        {
            get => _doubleClickWindowSeconds;
            set => _doubleClickWindowSeconds = SanitizeNonNegative(value, DefaultDoubleClickWindowSeconds);
        }

        /// <summary>
        /// Column spacing a move formation is laid out with.
        ///
        /// Throws where the others fall back, because an out-of-range spacing is not a
        /// degraded preference but a guarantee <see cref="FormationSpec"/> and
        /// <c>MoveCommand.TryCreate</c> both enforce: a value outside
        /// <c>[2, MaxFormationSpacingMm]</c>, or an odd one, makes every move the server
        /// refuses, silently and for the rest of the match. A caller that sets it from
        /// data has to hear about that at the assignment.
        /// </summary>
        public int FormationSpacingMillimetres
        {
            get => _formationSpacingMillimetres;
            set
            {
                if (value <= 0 ||
                    value > SimulationConstants.MaxFormationSpacingMm ||
                    (value & 1) != 0)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(value),
                        value,
                        $"formation spacing must be an even number of millimetres in " +
                        $"[2, {SimulationConstants.MaxFormationSpacingMm}].");
                }

                _formationSpacingMillimetres = value;
            }
        }

        /// <summary>True while the pointer is past the drag threshold with the button held.</summary>
        public bool IsDragging { get; private set; }

        /// <summary>
        /// The marquee rectangle in screen pixels, normalised so <c>xMin</c>/
        /// <c>yMin</c> are the lower corner. Meaningless while <see cref="IsDragging"/>
        /// is false.
        /// </summary>
        public Rect ScreenRectPx { get; private set; }

        /// <summary>Slot index of the last slot this controller selected into.</summary>
        public int SelectedCount => _selectedCount;

        /// <summary>Selected entity at <paramref name="index"/>, in ascending order.</summary>
        public EntityId GetSelectedEntity(int index) =>
            (uint)index < (uint)_selectedCount
                ? new EntityId(_selectedEntities[index])
                : default;

        /// <summary>Slot the selected entity at <paramref name="index"/> is presented through.</summary>
        public int GetSelectedSlot(int index) =>
            (uint)index < (uint)_selectedCount
                ? _selectedSlots[index]
                : NoSlot;

        /// <summary>Currently hovered friendly unit, or an invalid id.</summary>
        public EntityId HoveredEntity => _hoveredEntity;

        public bool HasHoveredUnit => _hoveredEntity.IsValid;

        /// <summary>True when the entity is part of the selection.</summary>
        public bool IsSelected(EntityId entity) =>
            entity.IsValid && IndexOfSelected(entity.Value) >= 0;

        /// <summary>
        /// Drops selections that no longer describe a live, owned, bound unit and
        /// clears their ring. Call once per frame before the overlay batch is built.
        ///
        /// The predicate is identity-plus-liveness rather than liveness alone: a
        /// replication slot is recycled, so the slot an entry names can come back
        /// holding a different unit. Clearing the flag only when the view still
        /// carries the entry's entity is what stops the new tenant from being switched
        /// off — or, worse, from being left on with a stranger's ring.
        /// </summary>
        public int PruneStaleSelection()
        {
            // PrepareForResync resets the mirror on the C0 Accepted frame, and
            // the C2 keyframe may land a frame later. Hold the identity across
            // that empty window; it is resolved by entity id as soon as the new
            // baseline fills the table again.
            if (_world.ResetCount != _observedResetCount)
            {
                _observedResetCount = _world.ResetCount;
                _holdSelectionAcrossReset = true;
            }

            if (_holdSelectionAcrossReset)
            {
                if (_world.LiveCount == 0)
                {
                    return 0;
                }

                _holdSelectionAcrossReset = false;
            }

            var write = 0;
            for (var index = 0; index < _selectedCount; index++)
            {
                var entity = _selectedEntities[index];
                var slot = _selectedSlots[index];
                if (IsStillSelectable(entity, slot))
                {
                    _selectedEntities[write] = entity;
                    _selectedSlots[write] = slot;
                    write++;
                    continue;
                }

                // The unit may be alive in a compacted slot: a keyframe rebases
                // the table and may move every entity (audit P2-07). Refresh the
                // slot instead of dropping a selection the player still owns.
                if (_world.TryGetSlot(new EntityId(entity), out var currentSlot) &&
                    currentSlot != slot &&
                    IsStillSelectable(entity, currentSlot))
                {
                    _selectedEntities[write] = entity;
                    _selectedSlots[write] = currentSlot;
                    if (_binder.TryGetView(currentSlot, out var rebound))
                    {
                        rebound.SetSelected(true);
                    }

                    write++;
                    continue;
                }

                if (_binder.TryGetView(slot, out var view) && view.EntityValue == entity)
                {
                    view.SetSelected(false);
                }
            }

            var dropped = _selectedCount - write;
            _selectedCount = write;
            return dropped;
        }

        /// <summary>Clears the whole selection and every ring it was drawing.</summary>
        public void ClearSelection()
        {
            for (var index = 0; index < _selectedCount; index++)
            {
                if (_binder.TryGetView(_selectedSlots[index], out var view) &&
                    view.EntityValue == _selectedEntities[index])
                {
                    view.SetSelected(false);
                }
            }

            _selectedCount = 0;
        }

        /// <summary>
        /// Re-applies the selection flag to the currently bound views that present the
        /// selected entities.
        ///
        /// A keyframe wipes the replicated table and releases every view back to the
        /// pool (OD-42), and a pooled view is rebound with the flag cleared. The
        /// controller keeps the entity ids across that rebuild, so without this the HUD
        /// still reports the squad while the battlefield has lost every ring. The
        /// identity check is the same one the prune uses: a recycled slot presenting a
        /// stranger is never switched on. Allocation-free and idempotent.
        /// </summary>
        public void ResyncSelectionViews()
        {
            for (var index = 0; index < _selectedCount; index++)
            {
                var entity = _selectedEntities[index];

                // Never trust the cached slot: the keyframe that triggered this
                // repair may have compacted the table, so the same entity can
                // live in a different slot (audit P2-07). Resolve identity
                // through the world's entity index and repair the cached slot.
                if (!_world.TryGetSlot(new EntityId(entity), out var slot) ||
                    !IsStillSelectable(entity, slot))
                {
                    continue;
                }

                _selectedSlots[index] = slot;
                if (_binder.TryGetView(slot, out var view))
                {
                    view.SetSelected(true);
                }
            }
        }

        /// <summary>
        /// Replaces the selection with the single unit under the pointer, or clears it
        /// when the pointer is on nothing selectable.
        /// </summary>
        public void SelectSingle(EntityId entity, int slot)
        {
            ClearSelection();
            AddSelected(entity, slot);
        }

        /// <summary>
        /// Adds a unit to the selection, leaving the rest of it alone.
        ///
        /// The slot has to be the one actually presenting that entity. Without the
        /// check, a caller working from a slot it captured before a recycling would put
        /// a ring on the stranger that took the slot — which is the exact failure this
        /// whole type is arranged to prevent, arriving through the front door.
        ///
        /// The same is true of everything <see cref="IsStillSelectable"/> states: this
        /// is the one entry point into <c>_selectedEntities</c>, so ownership and
        /// liveness are decided here rather than trusted from the caller. A public
        /// <c>AddSelected</c> that only checked identity would let a HUD button, or a
        /// test, put a ring on another player's tank and then have it ride along in the
        /// next Move payload.
        /// </summary>
        public void AddSelected(EntityId entity, int slot)
        {
            if (!entity.IsValid)
            {
                return;
            }

            if (!_binder.TryGetView(slot, out var view) || view.EntityValue != entity.Value)
            {
                return;
            }

            if (!IsStillSelectable(entity.Value, slot))
            {
                return;
            }

            var at = LowerBound(entity.Value);
            if (at < _selectedCount && _selectedEntities[at] == entity.Value)
            {
                return;
            }

            if (_selectedCount >= _capacity)
            {
                return;
            }

            var tail = _selectedCount - at;
            if (tail > 0)
            {
                Array.Copy(_selectedEntities, at, _selectedEntities, at + 1, tail);
                Array.Copy(_selectedSlots, at, _selectedSlots, at + 1, tail);
            }

            _selectedEntities[at] = entity.Value;
            _selectedSlots[at] = slot;
            _selectedCount++;

            view.SetSelected(true);
        }

        /// <summary>
        /// Removes a unit from the selection, as a shift-click on an already selected
        /// unit does. Returns whether anything was removed.
        /// </summary>
        public bool RemoveSelected(EntityId entity)
        {
            var index = IndexOfSelected(entity.Value);
            if (index < 0)
            {
                return false;
            }

            if (_binder.TryGetView(_selectedSlots[index], out var view) &&
                view.EntityValue == _selectedEntities[index])
            {
                view.SetSelected(false);
            }

            var tail = _selectedCount - index - 1;
            if (tail > 0)
            {
                Array.Copy(_selectedEntities, index + 1, _selectedEntities, index, tail);
                Array.Copy(_selectedSlots, index + 1, _selectedSlots, index, tail);
            }

            _selectedCount--;
            return true;
        }

        /// <summary>
        /// The pointer went down: arms a drag without committing to one. Nothing is
        /// selected here — a press that turns out to be a click is resolved on release,
        /// so a drag that starts on a unit and stays inside the deadzone still reads as
        /// a click on that unit rather than as a one-pixel box.
        /// </summary>
        public void BeginDrag(Vector2 screenPixels)
        {
            // A non-finite press never arms: _pressOriginPx is the reference every later
            // distance is measured from, so one bad pixel would keep the drag threshold
            // from ever resolving and leave the marquee rectangle poisoned for as long
            // as the button stayed down. The release then reads as no outstanding press,
            // which is the same answer as a click that never happened.
            if (!IsFinite(screenPixels))
            {
                _pointerHeld = false;
                IsDragging = false;
                return;
            }

            _pointerHeld = true;
            _pressOriginPx = screenPixels;
            IsDragging = false;
            ScreenRectPx = new Rect(screenPixels.x, screenPixels.y, 0f, 0f);
        }

        /// <summary>
        /// Per-frame pointer query: refreshes the hovered unit and, while the button is
        /// held, the marquee rectangle. Hot path, allocates nothing.
        /// </summary>
        public void UpdatePointer(Vector2 screenPixels, IUnitPointerProjector projector)
        {
            // Neither the hover nor an in-flight drag follows a pointer that has gone
            // non-finite, and the drag keeps whatever rectangle it last had: a HUD that
            // flickered a NaN would otherwise watch the box jump to the origin.
            if (!IsFinite(screenPixels))
            {
                _hoveredEntity = default;
                return;
            }

            if (projector == null)
            {
                _hoveredEntity = default;
                return;
            }

            _hoveredEntity = TryPickUnit(
                screenPixels,
                projector,
                friendlyOnly: true,
                widenForAltitude: true,
                out _);

            if (!_pointerHeld)
            {
                IsDragging = false;
                return;
            }

            if (!IsDragging)
            {
                var deltaX = screenPixels.x - _pressOriginPx.x;
                var deltaY = screenPixels.y - _pressOriginPx.y;
                if (deltaX * deltaX + deltaY * deltaY > DragThresholdPixels * DragThresholdPixels)
                {
                    IsDragging = true;
                }
            }

            if (IsDragging)
            {
                ScreenRectPx = NormalisedRect(_pressOriginPx, screenPixels);
            }
        }

        /// <summary>
        /// Resolves a press-release: a marquee if the pointer travelled past the
        /// threshold, a click on the release position otherwise. Both have to be
        /// decided here rather than by the caller, because the only thing that
        /// distinguishes them is travel the controller has been tracking since the
        /// press — a caller that guessed from <see cref="IsDragging" /> would clear the
        /// flag before the click could still be resolved.
        /// </summary>
        public SelectionGesture ResolveRelease(
            Vector2 screenPixels,
            bool additive,
            double nowSeconds,
            IUnitPointerProjector projector)
        {
            if (!_pointerHeld)
            {
                return SelectionGesture.None;
            }

            _pointerHeld = false;

            if (!IsFinite(screenPixels))
            {
                // A release the controller cannot locate says nothing about intent.
                // Deciding it would be a guess between a click at an invented pixel and
                // a box of NaN extents, and both of those destroy the selection.
                IsDragging = false;
                return SelectionGesture.None;
            }

            // IsDragging is written by UpdatePointer, and a caller that pressed and
            // released inside one frame — a fast click, or a driver that polls the
            // button edges rather than the held state — never gave it the travel to
            // notice. The gesture has to be re-derived from the press origin here, or a
            // 600 pixel drag releases as a click on its ending pixel and wipes the
            // selection the player was drawing a box around.
            if (!IsDragging)
            {
                var deltaX = screenPixels.x - _pressOriginPx.x;
                var deltaY = screenPixels.y - _pressOriginPx.y;
                if (deltaX * deltaX + deltaY * deltaY > DragThresholdPixels * DragThresholdPixels)
                {
                    IsDragging = true;
                }
            }

            if (!IsDragging)
            {
                OnPrimaryClick(screenPixels, additive, nowSeconds, projector);
                return SelectionGesture.Click;
            }

            IsDragging = false;
            ScreenRectPx = NormalisedRect(_pressOriginPx, screenPixels);
            SelectInsideScreenRect(ScreenRectPx, additive, projector);
            return SelectionGesture.Marquee;
        }

        /// <summary>
        /// Forgets the hovered unit without touching anything else.
        ///
        /// For the frames a pointer is not over the battlefield at all. Step 3.6's HUD
        /// gate is the caller: a pointer sitting on the minimap is not hovering the
        /// terrain behind it, and a hover that keeps tracking units the player cannot
        /// see through the panel would be a lie the first hover tooltip ever written
        /// would inherit.
        /// </summary>
        public void ClearHover() => _hoveredEntity = default;

        /// <summary>
        /// Abandons an in-flight press without deciding anything about it: no
        /// selection is cleared, no unit is added, no marquee is resolved.
        ///
        /// Needed because <see cref="ResolveRelease"/> is not the only way a press can
        /// end. A drag that started on the battlefield and travelled into the tactical
        /// HUD has to stop being a battlefield drag — the alternative, from step 3.6's
        /// pointer gate, is either a marquee that clears the squad behind the minimap
        /// or a press that stays armed for ever because nothing will release it.
        ///
        /// Clearing the selection here would be the bug this method exists to avoid:
        /// the player asked for that selection with the clicks they made on the
        /// battlefield, and a pointer that later drifted over a panel says nothing
        /// about wanting it gone.
        /// </summary>
        public void CancelDrag()
        {
            _pointerHeld = false;
            IsDragging = false;
            ScreenRectPx = default;
        }

        /// <summary>
        /// A plain click, with the whole click rule set applied: shift toggles, a
        /// double-click on the same unit takes every friendly unit of that archetype
        /// that is on screen, and a click on empty ground clears the selection.
        /// </summary>
        /// <returns>How many units the selection holds afterwards.</returns>
        public int OnPrimaryClick(
            Vector2 screenPixels,
            bool additive,
            double nowSeconds,
            IUnitPointerProjector projector)
        {
            // A pointer whose ground point cannot be resolved carries no information
            // about intent: the camera may be pitched at the sky, or the coordinates may
            // be NaN. Treating either as "clicked empty ground" would answer a lost
            // frame by wiping a hundred selected units, which is a worse outcome than
            // doing nothing at all.
            if (projector == null || !projector.TryGetGroundPoint(screenPixels, out _))
            {
                return _selectedCount;
            }

            var picked = TryPickUnit(
                screenPixels,
                projector,
                friendlyOnly: true,
                widenForAltitude: true,
                out var slot);
            if (!picked.IsValid)
            {
                // Empty ground. Shift holds the selection together: the modifier is the
                // player saying "keep what I have", so clicking off to the side while
                // holding it must not wipe the squad they are about to add to.
                if (!additive)
                {
                    ClearSelection();
                }

                _lastClickEntity = 0;
                return _selectedCount;
            }

            if (additive)
            {
                if (!RemoveSelected(picked))
                {
                    AddSelected(picked, slot);
                }

                _lastClickEntity = 0;
                return _selectedCount;
            }

            if (IsDoubleClick(picked, nowSeconds) &&
                _world.TryGetSlotState(slot, out var clickedState))
            {
                SelectKindOnScreen(clickedState.UnitKind, additive: false, projector);
                _lastClickEntity = 0;
                return _selectedCount;
            }

            _lastClickEntity = picked.Value;
            _lastClickSeconds = nowSeconds;
            SelectSingle(picked, slot);
            return _selectedCount;
        }

        /// <summary>
        /// Selects every live, friendly unit whose presented position projects inside
        /// the marquee. Enemy units are excluded by design — box selection commands a
        /// group, and the player cannot command another player's units, so including
        /// them would put a ring on units that must never be in a Move payload.
        /// </summary>
        /// <returns>How many units the selection holds afterwards.</returns>
        public int SelectInsideScreenRect(Rect screenRectPx, bool additive, IUnitPointerProjector projector)
        {
            if (projector == null)
            {
                return _selectedCount;
            }

            var minX = screenRectPx.xMin;
            var minY = screenRectPx.yMin;
            var maxX = screenRectPx.xMax;
            var maxY = screenRectPx.yMax;

            // Measured before the selection is dropped, because that order is the whole
            // point: a box the controller cannot describe is not a request to clear, and
            // a player whose drag produced a NaN should still have their squad.
            if (!IsFinite(minX) || !IsFinite(minY) || !IsFinite(maxX) || !IsFinite(maxY) ||
                maxX < minX || maxY < minY)
            {
                return _selectedCount;
            }

            if (!additive)
            {
                ClearSelection();
            }

            for (var slot = 0; slot < _binder.SlotCount; slot++)
            {
                if (!TryGetSelectable(slot, friendlyOnly: true, out var view, out var state))
                {
                    continue;
                }

                var screen = projector.ProjectToScreen(view.Hull.position);

                // Behind the camera is its own rejection rather than a consequence of
                // the rectangle test: WorldToScreenPoint mirrors a point that is behind
                // the lens into a plausible-looking pixel coordinate in front of it.
                if (!(screen.z > 0f))
                {
                    continue;
                }

                if (!UnitPickMath.IsInsideScreenRect(screen, minX, minY, maxX, maxY))
                {
                    continue;
                }

                AddSelected(state.Entity, slot);
            }

            return _selectedCount;
        }

        /// <summary>
        /// Selects every live, friendly unit of one archetype that is currently on
        /// screen — the double-click group select.
        /// </summary>
        /// <returns>How many units the selection holds afterwards.</returns>
        public int SelectKindOnScreen(byte unitKind, bool additive, IUnitPointerProjector projector)
        {
            if (projector == null)
            {
                return _selectedCount;
            }

            var screen = projector.ScreenSizePixels;

            // A projector that cannot state a viewport has no screen to test against, so
            // the select would clear the group and then add nothing back. Same ordering
            // rule as SelectInsideScreenRect: decide before destroying.
            if (!IsFinite(screen.x) || !IsFinite(screen.y) || screen.x <= 0f || screen.y <= 0f)
            {
                return _selectedCount;
            }

            if (!additive)
            {
                ClearSelection();
            }

            for (var slot = 0; slot < _binder.SlotCount; slot++)
            {
                if (!TryGetSelectable(slot, friendlyOnly: true, out var view, out var state))
                {
                    continue;
                }

                if (state.UnitKind != unitKind)
                {
                    continue;
                }

                var projected = projector.ProjectToScreen(view.Hull.position);
                if (!(projected.z > 0f))
                {
                    continue;
                }

                if (!UnitPickMath.IsInsideScreenRect(projected, 0f, 0f, screen.x, screen.y))
                {
                    continue;
                }

                AddSelected(state.Entity, slot);
            }

            return _selectedCount;
        }

        /// <summary>
        /// The secondary (right) button: attack the enemy under the pointer, otherwise
        /// move to the ground under it. Friendly units and empty ground both move, which
        /// is the Generals behaviour — clicking your own tank to move past it should not
        /// do nothing.
        ///
        /// The move is not a suggestion the old order can overrule: a unit that was
        /// fighting holds a combat target and <c>AutoAcquireEnemies</c>, and the server's
        /// <c>MatchServer.ExecuteMove</c> clears both on the way to writing the move
        /// target, so the squad leaves the melee it was drawn into instead of pursuing
        /// its target over the new destination.
        /// </summary>
        /// <returns>True when a command was handed to the sink.</returns>
        public bool TryIssueCommandAtPointer(
            Vector2 screenPixels,
            IUnitPointerProjector projector,
            ulong requestedTick,
            IUnitCommandSink sink)
        {
            // No selection and no sink are both clean no-ops: an RTS that answers a
            // right-click on nothing with a malformed command teaches the player that
            // the click did something when it did nothing at all.
            if (sink == null || _selectedCount == 0 || projector == null || !LocalPlayerId.IsValid)
            {
                return false;
            }

            // Deliberately without the altitude widening that hover and selection use.
            // This pick decides the order's type, so a reach that names an enemy four
            // metres off the cursor is not a forgiving click but an attack order the
            // player never asked for — and it is the one order that cannot be undone by
            // the next click, because it re-arms acquisition for the whole squad.
            var target = TryPickUnit(
                screenPixels,
                projector,
                friendlyOnly: false,
                widenForAltitude: false,
                out var targetSlot);
            if (target.IsValid && IsEnemy(targetSlot))
            {
                return Emit(GameCommandType.Attack, default, target, requestedTick, sink);
            }

            // Audit finding 09 (P1) + audit subpackage 3A: own-building status
            // comes from the unified explicit source keyed by the real EntityId
            // — never from health versus FrameMaximumHealth.
            if (target.IsValid && IsBuildingBlueprint(targetSlot) &&
                _world.TryGetSlotState(targetSlot, out var targetState) &&
                targetState.Owner == LocalPlayerId)
            {
                var info = BuildingStates != null
                    ? BuildingStates.Resolve(target)
                    : default;
                var status = BuildingStates != null
                    ? info.Status
                    : OwnedBuildingStatus.Unknown;

                switch (status)
                {
                    case OwnedBuildingStatus.Construction:
                        if (EmitAssignBuilder(target, requestedTick, sink))
                        {
                            return true;
                        }

                        break;
                    case OwnedBuildingStatus.Unknown:
                        // Status-dependent actions are hidden for Unknown; a
                        // builder click on an unconfirmed own building sends
                        // neither AssignBuilder nor a fallback Move.
                        if (HasLivingOwnBuilderSelected())
                        {
                            return false;
                        }

                        break;
                    case OwnedBuildingStatus.DestroyedOrAbsent:
                        // Dead (HP ≤ 0) own building: no owner action is valid.
                        return false;
                    case OwnedBuildingStatus.Operational:
                        // Confirmed completed building: ordinary right-click
                        // behaviour (Move) even when builders are selected.
                        break;
                }
            }

            if (!projector.TryGetGroundPoint(screenPixels, out var ground) ||
                !UnitPickMath.TryToMillimetrePoint(ground, out var destination))
            {
                return false;
            }

            return Emit(GameCommandType.Move, destination, default, requestedTick, sink);
        }

        private bool IsBuildingBlueprint(int slot)
        {
            if (!_world.TryGetSlotState(slot, out var state))
            {
                return false;
            }

            var blueprint = state.Blueprint.Value;
            return blueprint < _positiveFootprintByBlueprint.Length &&
                   _positiveFootprintByBlueprint[blueprint];
        }

        private bool HasLivingOwnBuilderSelected()
        {
            for (var index = 0; index < _selectedCount; index++)
            {
                if (_world.TryGetSlotState(_selectedSlots[index], out var state) &&
                    state.IsLive &&
                    state.Health > 0 &&
                    state.Owner == LocalPlayerId &&
                    FactionRosterCompletenessValidator.IsBuilderBlueprint(state.Blueprint.Value))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Issues one AssignBuilder per own living selected builder, in the
        /// selection's canonical ascending order, each with its own sequence.
        /// Other units of a mixed selection keep their existing orders (no Move is
        /// emitted). Returns false when the selection holds no living own builder,
        /// which lets the caller fall back to the ordinary Move.
        /// </summary>
        private bool EmitAssignBuilder(EntityId site, ulong requestedTick, IUnitCommandSink sink)
        {
            var issued = false;
            for (var index = 0; index < _selectedCount; index++)
            {
                var slot = _selectedSlots[index];
                if (!_world.TryGetSlotState(slot, out var state) ||
                    !state.IsLive ||
                    state.Health <= 0 ||
                    state.Owner != LocalPlayerId ||
                    state.Entity.Value != _selectedEntities[index] ||
                    !FactionRosterCompletenessValidator.IsBuilderBlueprint(state.Blueprint.Value))
                {
                    continue;
                }

                var header = new CommandHeader(
                    LocalPlayerId, NextCommandSequence(), requestedTick, GameCommandType.AssignBuilder);
                sink.Submit(new IssuedCommand(
                    header,
                    Array.Empty<EntityId>(),
                    0,
                    default,
                    site,
                    default,
                    builder: new EntityId(_selectedEntities[index])));
                issued = true;
            }

            return issued;
        }

        /// <summary>
        /// Issues a stop for the whole selection (the S hotkey, and the API a HUD
        /// button calls).
        /// </summary>
        /// <returns>True when a command was handed to the sink.</returns>
        public bool IssueStop(ulong requestedTick, IUnitCommandSink sink)
        {
            if (sink == null || _selectedCount == 0 || !LocalPlayerId.IsValid)
            {
                return false;
            }

            return Emit(GameCommandType.Stop, default, default, requestedTick, sink);
        }

        /// <summary>
        /// Issues a move to an explicit millimetre destination. Public because the
        /// attack-move and rally-point paths of later steps need the same canonical
        /// payload without going through a pointer.
        /// </summary>
        /// <returns>True when a command was handed to the sink.</returns>
        public bool IssueMove(
            WorldPointMm destination,
            ulong requestedTick,
            IUnitCommandSink sink)
        {
            if (sink == null || _selectedCount == 0 || !LocalPlayerId.IsValid ||
                !destination.IsWithinSimulationBounds)
            {
                return false;
            }

            return Emit(GameCommandType.Move, destination, default, requestedTick, sink);
        }

        /// <summary>
        /// Issues a build order for an explicit builder, blueprint and grid cell
        /// (ТЗ 6.1-B). Explicit arguments on purpose: the placement mode owns the
        /// builder/cell decision, and this method only guarantees that the Build
        /// shares the one per-player sequence this controller mints, so the host's
        /// monotonic watermark never answers a build with <c>DuplicateSequence</c>.
        /// </summary>
        /// <returns>True when a command was handed to the sink.</returns>
        public bool TryIssueBuild(
            EntityId builder,
            BlueprintId blueprint,
            int gridCellX,
            int gridCellZ,
            ulong requestedTick,
            IUnitCommandSink sink)
        {
            if (sink == null || !LocalPlayerId.IsValid || !builder.IsValid || !blueprint.IsValid)
            {
                return false;
            }

            var header = new CommandHeader(
                LocalPlayerId, NextCommandSequence(), requestedTick, GameCommandType.Build);
            sink.Submit(new IssuedCommand(
                header,
                Array.Empty<EntityId>(),
                0,
                default,
                default,
                default,
                builder,
                blueprint,
                gridCellX,
                gridCellZ));
            return true;
        }

        /// <summary>
        /// Mints the next command sequence for the local player, skipping the value
        /// <c>0</c> that <c>CommandHeader.Validate</c> refuses. The one authority for
        /// client-issued sequences: MatchServer answers a sequence that does not beat
        /// the player's last accepted one with <c>DuplicateSequence</c>, so every
        /// command author on the client has to draw from this counter.
        /// </summary>
        public uint NextCommandSequence()
        {
            var sequence = _nextSequence++;
            if (_nextSequence == 0)
            {
                // That wrap takes 4 billion commands from one client, so no match
                // reaches it; 0 is the only value worth guarding.
                _nextSequence = 1;
            }

            return sequence;
        }

        /// <summary>
        /// Issues a production order for an explicit factory and blueprint
        /// (ТЗ 6.1-C). Explicit arguments: the production menu owns the factory
        /// decision, this method only guarantees the shared per-player sequence.
        /// </summary>
        /// <returns>True when a command was handed to the sink.</returns>
        public bool TryIssueProduce(
            EntityId factory,
            BlueprintId blueprint,
            ulong requestedTick,
            IUnitCommandSink sink)
        {
            if (sink == null || !LocalPlayerId.IsValid || !factory.IsValid || !blueprint.IsValid)
            {
                return false;
            }

            var header = new CommandHeader(
                LocalPlayerId, NextCommandSequence(), requestedTick, GameCommandType.Produce);
            sink.Submit(new IssuedCommand(
                header,
                Array.Empty<EntityId>(),
                0,
                default,
                factory,
                default,
                blueprint: blueprint));
            return true;
        }

        /// <summary>
        /// Issues a cancel for an explicit target and queue slot (ТЗ 6.1-C):
        /// <paramref name="slotIndex"/> of −1 cancels a construction frame, 0..8
        /// a production slot.
        /// </summary>
        /// <returns>True when a command was handed to the sink.</returns>
        public bool TryIssueCancel(
            EntityId target,
            int slotIndex,
            ulong requestedTick,
            IUnitCommandSink sink)
        {
            if (sink == null || !LocalPlayerId.IsValid || !target.IsValid ||
                slotIndex < -1 || slotIndex > 8)
            {
                return false;
            }

            var header = new CommandHeader(
                LocalPlayerId, NextCommandSequence(), requestedTick, GameCommandType.Cancel);
            sink.Submit(new IssuedCommand(
                header,
                Array.Empty<EntityId>(),
                0,
                default,
                target,
                default,
                slotIndex: slotIndex));
            return true;
        }

        // ------------------------------------------------------------------- picking

        /// <summary>
        /// Nearest selectable unit whose footprint covers the pointer's ground point.
        /// Ties on distance go to the lower entity id, so two overlapping units resolve
        /// to the same one on every client rather than to whichever the slot table
        /// happened to reach first.
        /// </summary>
        /// <param name="widenForAltitude">
        /// Whether the pick floor follows <see cref="PickRadiusAltitudeStepMetres"/>.
        /// True for hover and selection, where the question is "which unit did the
        /// player aim at"; false for the pick that decides an order's type, where the
        /// question is "is there a unit under this cursor at all" and an answer of yes
        /// about a unit four metres away turns an intended move into an attack. Without
        /// the widening the reach is the unit's own footprint, so clicking a hull always
        /// names it and clicking ground never does.
        /// </param>
        private EntityId TryPickUnit(
            Vector2 screenPixels,
            IUnitPointerProjector projector,
            bool friendlyOnly,
            bool widenForAltitude,
            out int pickedSlot)
        {
            pickedSlot = NoSlot;
            if (projector == null ||
                !projector.TryGetGroundPoint(screenPixels, out var ground))
            {
                return default;
            }

            var bestEntity = 0UL;
            var bestDistance = 0f;
            var bestSlot = NoSlot;

            // Resolved once per query rather than per slot: the walk measures every
            // candidate against the same ground, and a camera cannot move inside it.
            var minReach = widenForAltitude
                ? SelectionPickFloorMetres(projector)
                : MinimumPickRadiusMetres;

            for (var slot = 0; slot < _binder.SlotCount; slot++)
            {
                if (!TryGetSelectable(slot, friendlyOnly, out var view, out var state))
                {
                    continue;
                }

                var position = view.Hull.position;
                var deltaX = position.x - ground.x;
                var deltaZ = position.z - ground.z;
                var distance = deltaX * deltaX + deltaZ * deltaZ;

                var reach = view.RadiusMillimetres * UnitView.MillimetresToMetres;
                if (reach < minReach)
                {
                    reach = minReach;
                }

                if (distance > reach * reach)
                {
                    continue;
                }

                if (bestSlot == NoSlot ||
                    distance < bestDistance - DistanceTieEpsilon ||
                    (distance <= bestDistance + DistanceTieEpsilon && state.Entity.Value < bestEntity))
                {
                    bestSlot = slot;
                    bestDistance = distance;
                    bestEntity = state.Entity.Value;
                }
            }

            pickedSlot = bestSlot;
            return bestSlot == NoSlot ? default : new EntityId(bestEntity);
        }

        /// <summary>
        /// The pick floor this frame's selection queries are measured against: the
        /// configured <see cref="MinimumPickRadiusMetres"/> widened with the camera's
        /// altitude so a unit keeps its size <em>on screen</em>, and capped by
        /// <see cref="MaxSelectionPickRadiusMetres"/> so the widening stays a forgiveness
        /// rather than becoming a claim on visible empty ground.
        ///
        /// A projection the caller supplies by hand (a test, or a future minimap or
        /// replay view) states its own mapping from pixel to ground, so widening its
        /// reach by a camera height it never had would be a rule invented for the wrong
        /// caller. Only the camera-backed projector carries the altitude the pixel-to-metre
        /// scale comes from, and only it gets the compensation.
        /// </summary>
        private float SelectionPickFloorMetres(IUnitPointerProjector projector)
        {
            var floor = MinimumPickRadiusMetres;

            if (!(projector is CameraUnitPointerProjector cameraProjector) ||
                cameraProjector.Camera == null)
            {
                return floor;
            }

            var compensation = cameraProjector.Camera.transform.position.y / PickRadiusAltitudeStepMetres;

            // Below one is a camera closer than the altitude the floor was tuned for, and
            // the floor is the floor. A poisoned transform would hand a NaN to
            // <c>Mathf.Max</c>, which passes it straight through, and every unit on the
            // battlefield would then fail the reach test at once.
            if (!IsFinite(compensation) || compensation <= 1f)
            {
                return floor;
            }

            var widened = floor * compensation;

            // The cap bounds the widening, never a floor the caller asked for on purpose:
            // a hand-set 4 m floor is 4 m whatever the altitude.
            var bounded = widened < MaxSelectionPickRadiusMetres ? widened : MaxSelectionPickRadiusMetres;

            return bounded > floor ? bounded : floor;
        }

        /// <summary>
        /// A unit the pointer can act on right now: presented, alive on both the
        /// presented and the authoritative side, and the same entity in both.
        /// </summary>
        private bool TryGetSelectable(
            int slot,
            bool friendlyOnly,
            out UnitView view,
            out ClientUnitState state)
        {
            view = null;
            state = default;

            if (!_binder.TryGetView(slot, out var candidate) || !candidate.IsBound)
            {
                return false;
            }

            // The view's own readout, not just the authority's: a unit that just died
            // keeps its last interpolated pose for the death animation (OD-25 relies on
            // that), so until the table says otherwise the client is still drawing a
            // unit that is no longer selectable.
            if (candidate.Health <= 0)
            {
                return false;
            }

            if (!_world.TryGetSlotState(slot, out var slotState) ||
                slotState.Entity.Value != candidate.EntityValue ||
                slotState.Health <= 0)
            {
                return false;
            }

            if (friendlyOnly && slotState.Owner != LocalPlayerId)
            {
                return false;
            }

            view = candidate;
            state = slotState;
            return true;
        }

        private bool IsEnemy(int slot) =>
            _world.TryGetSlotState(slot, out var state) && state.Owner != LocalPlayerId;

        private bool IsStillSelectable(ulong entity, int slot)
        {
            if (!_binder.TryGetView(slot, out var view) ||
                !view.IsBound ||
                view.EntityValue != entity ||
                view.Health <= 0)
            {
                return false;
            }

            return _world.TryGetSlotState(slot, out var state) &&
                   state.Entity.Value == entity &&
                   state.Health > 0 &&
                   state.Owner == LocalPlayerId;
        }

        // ------------------------------------------------------------------- commands

        /// <summary>
        /// Freezes the current selection into the requests it needs: an already-sorted
        /// array walked in blocks, so whichever units the server orders first are the
        /// lowest-numbered ones rather than an accident of drag order.
        ///
        /// Pruning is part of this rather than the callers' chore, because every one of
        /// them works from a selection it captured earlier: a unit that died, or whose
        /// slot was recycled since then, would otherwise be named in the payload, and
        /// the stranger's position would be read into the centroid that decides which
        /// way the formation faces.
        ///
        /// <b>A selection bigger than the payload ceiling is several commands.</b>
        /// <see cref="SimulationConstants.MaxSelectedEntities"/> bounds a command, not an
        /// order, so a 200-unit drag used to be truncated to its first hundred: the player
        /// watched a hundred units walk and the other hundred stand still, and nothing on
        /// either side reported the difference. Every block of the selection is now
        /// submitted, each with its own sequence, because the host answers a repeated
        /// sequence with <c>DuplicateSequence</c> rather than ignoring it.
        /// </summary>
        private bool Emit(
            GameCommandType type,
            WorldPointMm destination,
            EntityId target,
            ulong requestedTick,
            IUnitCommandSink sink)
        {
            PruneStaleSelection();

            var totalCount = _selectedCount;
            if (totalCount == 0)
            {
                return false;
            }

            var batchCapacity = _commandEntities.Length;

            // Only a move is laid out into a formation. Attack and Stop ignore both the
            // layout and the destination, so working out a centroid for them means
            // reading every selected unit's position to derive a facing nobody reads.
            var formation = default(FormationSpec);
            var batchFacing = default(CardinalFacing);
            var blockStrideMillimetres = 0L;
            if (type == GameCommandType.Move)
            {
                var centreXMillimetres = 0L;
                var centreZMillimetres = 0L;
                for (var index = 0; index < totalCount; index++)
                {
                    if (_world.TryGetSlotState(_selectedSlots[index], out var state))
                    {
                        centreXMillimetres += state.PosX;
                        centreZMillimetres += state.PosZ;
                    }
                }

                // The centroid is the whole army's and the facing is derived from it once,
                // because which way the formation faces is one decision the player made,
                // not one per block.
                batchFacing = ChooseFacing(
                    (long)destination.X - centreXMillimetres / totalCount,
                    (long)destination.Z - centreZMillimetres / totalCount);
                formation = new FormationSpec(0, FormationSpacingMillimetres, batchFacing);

                // How deep a full block runs along the facing: <see cref="FormationLayout"/>
                // gives a 100-unit payload auto columns, so that is the column count the
                // next block has to clear.
                blockStrideMillimetres =
                    (long)FormationLayout.GetAutoColumnCount(batchCapacity) * FormationSpacingMillimetres;
            }

            for (var start = 0; start < totalCount; start += batchCapacity)
            {
                var count = Math.Min(batchCapacity, totalCount - start);
                for (var index = 0; index < count; index++)
                {
                    _commandEntities[index] = new EntityId(_selectedEntities[start + index]);
                }

                var sequence = NextCommandSequence();

                var header = new CommandHeader(LocalPlayerId, sequence, requestedTick, type);
                sink.Submit(new IssuedCommand(
                    header,
                    _commandEntities,
                    count,
                    type == GameCommandType.Move
                        ? RearwardBatchDestination(
                            destination,
                            batchFacing,
                            start / batchCapacity,
                            blockStrideMillimetres)
                        : destination,
                    target,
                    formation));
            }

            return true;
        }

        /// <summary>
        /// Where one move block is aimed: the clicked point stepped back along the
        /// formation's facing by one block depth per batch.
        ///
        /// <see cref="FormationLayout"/> assigns slots by position in the payload, so two
        /// blocks that share a destination are handed the same positions and the second
        /// hundred files itself into the holes the first is standing in. Stepping backwards
        /// rather than forwards is what keeps the tail on ground the army is already
        /// crossing — an order clicked at the edge of the battlefield would otherwise push
        /// the later blocks off the map. Batch 0 keeps the clicked point exactly, so a
        /// selection that fits one command is unaffected.
        /// </summary>
        private static WorldPointMm RearwardBatchDestination(
            WorldPointMm destination,
            CardinalFacing facing,
            int batchIndex,
            long blockStrideMillimetres)
        {
            if (batchIndex == 0)
            {
                return destination;
            }

            // Bounded by the selection's own ceiling: a destination inside
            // SimulationConstants.MaxWorldCoordinateMm, stepped back by at most a handful
            // of blocks of at most 100 000 mm each, is nowhere near the end of an int.
            var offset = (long)batchIndex * blockStrideMillimetres;
            switch (facing)
            {
                case CardinalFacing.North:
                    return new WorldPointMm(destination.X, checked((int)(destination.Z - offset)));
                case CardinalFacing.East:
                    return new WorldPointMm(checked((int)(destination.X - offset)), destination.Z);
                case CardinalFacing.South:
                    return new WorldPointMm(destination.X, checked((int)(destination.Z + offset)));
                default: // West
                    return new WorldPointMm(checked((int)(destination.X + offset)), destination.Z);
            }
        }

        /// <summary>
        /// Cardinal facing of a move formation, from the centroid towards the
        /// destination. Same dominant-axis rule the prototype queue uses, kept local
        /// because that type is the Phase 2 playtest harness and selection has no
        /// reason to depend on it.
        ///
        /// The magnitudes are compared as unsigned rather than through
        /// <see cref="Math.Abs(int)"/> on the signed value: <c>Abs(long.MinValue)</c>
        /// throws rather than answering, and a centroid summed over
        /// <see cref="SimulationConstants.MaxSelectedEntities"/> millimetre coordinates
        /// is the kind of arithmetic that can reach the ends of the range.
        /// </summary>
        private static CardinalFacing ChooseFacing(long deltaXMillimetres, long deltaZMillimetres)
        {
            var x = UnsignedMagnitude(deltaXMillimetres);
            var z = UnsignedMagnitude(deltaZMillimetres);
            if (x > z)
            {
                return deltaXMillimetres >= 0 ? CardinalFacing.East : CardinalFacing.West;
            }

            return deltaZMillimetres >= 0 ? CardinalFacing.North : CardinalFacing.South;
        }

        /// <summary>
        /// <c>|value|</c> widened to a <c>ulong</c>, which is the one representation
        /// that holds the absolute value of every <see cref="long"/> including
        /// <see cref="long.MinValue"/>.
        /// </summary>
        private static ulong UnsignedMagnitude(long value) =>
            value >= 0 ? (ulong)value : unchecked((ulong)-value);

        // ------------------------------------------------------------------- set order

        /// <summary>First index whose entity is not below <paramref name="entity"/>.</summary>
        private int LowerBound(ulong entity)
        {
            var low = 0;
            var high = _selectedCount;
            while (low < high)
            {
                var middle = (low + high) >> 1;
                if (_selectedEntities[middle] < entity)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            return low;
        }

        private int IndexOfSelected(ulong entity)
        {
            var index = LowerBound(entity);
            return index < _selectedCount && _selectedEntities[index] == entity ? index : -1;
        }

        private static Rect NormalisedRect(Vector2 corner, Vector2 other)
        {
            var minX = Mathf.Min(corner.x, other.x);
            var minY = Mathf.Min(corner.y, other.y);
            return new Rect(minX, minY, Mathf.Abs(corner.x - other.x), Mathf.Abs(corner.y - other.y));
        }

        /// <summary>
        /// Keeps a configurable bound inside the range where comparing against it
        /// means something. NaN is rejected rather than clamped: every clamp,
        /// <c>Mathf.Max</c> and <c>&gt;=</c> compare passes a NaN straight through, so
        /// the value that reaches a hot path would still be the poisoned one.
        /// </summary>
        private static float SanitizeNonNegative(float value, float fallback) =>
            IsFinite(value) && value >= 0f ? value : fallback;

        /// <summary><see cref="SanitizeNonNegative(float,float)"/> for a seconds measure.</summary>
        private static double SanitizeNonNegative(double value, double fallback) =>
            !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0.0 ? value : fallback;

        private static bool IsFinite(Vector2 value) => IsFinite(value.x) && IsFinite(value.y);

        private static bool IsFinite(float value) => UnitPickMath.IsFinite(value);

        private bool IsDoubleClick(EntityId entity, double nowSeconds)
        {
            if (_lastClickEntity == 0 || _lastClickEntity != entity.Value)
            {
                return false;
            }

            var elapsed = nowSeconds - _lastClickSeconds;

            // One-sided rather than |elapsed|: a clock that goes backwards across a
            // reconnect or a paused match (OD-18) must not turn the next click into an
            // instant group select for whoever was clicked last.
            return elapsed >= 0.0 && elapsed <= DoubleClickWindowSeconds;
        }
    }
}
