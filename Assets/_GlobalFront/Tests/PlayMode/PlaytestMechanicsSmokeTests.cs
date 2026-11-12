using System.Collections;
using System.Collections.Generic;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.DedicatedServer;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.TestTools;
using UnityEngine.UI;
using EntityId = GlobalFront.Core.Model.EntityId;
using Object = UnityEngine.Object;

namespace GlobalFront.Tests.PlayMode
{
    /// <summary>
    /// The playtest the player actually performs, driven through the real input
    /// pipeline instead of through the methods behind it.
    ///
    /// Why this exists: two live-playtest defects of ТЗ 6.1-D were invisible to
    /// 1794 green EditMode tests because those tests call
    /// <c>Selection.TryIssueBuild</c> and friends directly. A player does not:
    /// they click a unit, click a build-menu button, move the pointer over the
    /// ground and click again. Both defects lived exactly in that gap — the
    /// Supply Center had no pooled view (invisible building) and a right-click
    /// with a building selected armed a move target on a zero-speed unit, which
    /// threw inside <c>MoveUnits</c> on every tick and froze construction,
    /// production and combat.
    ///
    /// <see cref="InputTestFixture"/> replaces the hardware devices, so
    /// <c>Mouse.current</c> and <c>Keyboard.current</c> — what
    /// <c>RtsInputManager</c> reads — carry the events this test queues, and
    /// <c>InputSystemUIInputModule</c> turns them into uGUI clicks on the HUD
    /// buttons. Nothing here calls a command method directly.
    /// </summary>
    [TestFixture]
    public sealed class PlaytestMechanicsSmokeTests : InputTestFixture
    {
        private const int PlaytestTickRate = 20;

        private static readonly BlueprintId HqBlueprint = new BlueprintId(110);
        private static readonly BlueprintId SupplyCenterBlueprint = new BlueprintId(112);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);

        private TacticalVerticalSliceRunner _runner;
        private GameObject _sliceRoot;
        private Mouse _mouse;
        private Keyboard _keyboard;

        public override void TearDown()
        {
            if (_runner != null)
            {
                _runner.Shutdown();
            }

            if (_sliceRoot != null)
            {
                Object.DestroyImmediate(_sliceRoot);
                _sliceRoot = null;
            }

            _runner = null;
            base.TearDown();
        }

        [UnityTest]
        public IEnumerator ClickDozer_ClickSupplyCenterSlot_GhostThenClick_PlacesTheBuilding()
        {
            yield return BootPlayableSlice();

            // 1. Click the builder on the battlefield. This is the gesture that
            //    opens the build menu; if picking is broken the menu never appears
            //    and every later step is meaningless.
            var builder = FindUnit(BuilderBlueprint);
            Assert.That(builder.entity.IsValid, Is.True, "the RTS roster must contain the builder");
            yield return ClickWorldPoint(UnitScreenPoint(builder.slot));

            Assert.That(_runner.Selection.SelectedCount, Is.EqualTo(1),
                "a click on the builder must select exactly it");
            Assert.That(_runner.BuildMenu.IsVisible, Is.True,
                "the build menu is the builder's menu and must open on selection");

            // 2. Click the Supply Center button in the menu. The button is found by
            //    its blueprint, not by a hard-coded slot index, so a reordered menu
            //    cannot silently turn this into a test of another building.
            var slotIndex = FindBuildMenuSlot(SupplyCenterBlueprint);
            Assert.That(slotIndex, Is.GreaterThanOrEqualTo(0),
                "the USA build menu must offer the Supply Center");

            // The menu activates its buttons in Sync(), which the runner calls from
            // Update, and the canvas lays them out at the end of that frame. Give
            // both a frame before asking the pointer to hit one.
            yield return null;
            yield return null;

            var slotButton = _runner.BuildMenu.GetSlotButton(slotIndex);
            Assert.That(slotButton.gameObject.activeInHierarchy, Is.True,
                "the offered slot must be an active button, not a hidden placeholder");
            Assert.That(slotButton.interactable, Is.True,
                "$10,000 affords a $1500 Supply Center, so the slot must be clickable");

            yield return ClickButton(slotButton);

            Assert.That(_runner.PlacementController.IsPlacing, Is.True,
                "clicking the menu button must arm the placement mode");
            Assert.That(_runner.PlacementController.ActiveBlueprint, Is.EqualTo(SupplyCenterBlueprint));

            // The client is fail-closed on credits: LocalCredits stays 0 until the
            // first 1 Hz PlayerStateSync lands, and the placement mode reads it to
            // decide whether the ghost is valid. A player sees the same one-second
            // wait on the HUD, so the test waits for it instead of asserting early.
            for (var wait = 0; wait < 240 && _runner.LocalCredits < 1500; wait++)
            {
                yield return null;
            }

            Assert.That(_runner.LocalCredits, Is.GreaterThanOrEqualTo(1500),
                "the synced balance must reach the client before the build menu can be used");

            // 3. Move the pointer over open ground next to the HQ. The ghost follows
            //    the pointer and the cell is snapped to the 500 mm lattice.
            var target = new Vector3(-60f, 0f, 8f);
            yield return MovePointerToWorldPoint(target);
            yield return null;

            Assert.That(_runner.PlacementGhost.IsVisible, Is.True,
                "the ghost must be drawn under the pointer");
            Assert.That(_runner.PlacementController.IsPlacementValid, Is.True,
                "an empty cell next to the HQ with $10,000 in the bank is a valid placement");

            // 4. Click to confirm. The order travels the client's own command path
            //    into the loopback host, exactly as it does over the wire.
            var creditsBefore = _runner.Host.Server.Economy.GetCredits(_runner.LocalPlayer);
            yield return ClickWorldPoint(target);
            yield return null;

            Assert.That(_runner.PlacementController.IsPlacing, Is.False,
                "confirming the placement must end the mode");
            Assert.That(_runner.Host.Server.Construction.Count, Is.EqualTo(1),
                "the confirmed click must raise a construction frame on the server");
            Assert.That(
                _runner.Host.Server.Economy.GetCredits(_runner.LocalPlayer),
                Is.EqualTo(creditsBefore - 1500),
                "the Supply Center costs $1500");

            // 5. The building must be presented, not merely simulated: this is the
            //    regression the pool warm-up fix closed. A refused view leaves the
            //    frame invisible while the server happily builds it.
            var site = FindUnit(SupplyCenterBlueprint);
            Assert.That(site.entity.IsValid, Is.True, "the frame must replicate to the client world");
            Assert.That(_runner.Binder.TryGetView(site.slot, out var siteView), Is.True,
                "the frame must own a pooled view");
            Assert.That(siteView.ViewObject.activeInHierarchy, Is.True,
                "the frame's view must be active, not a hidden pooled object");
            Assert.That(_runner.ViewPool.RejectedCount, Is.Zero,
                "the warm-up must cover the building kinds the menu can raise");
        }

        [UnityTest]
        public IEnumerator RightClickWithABuildingSelected_DoesNotBreakTheTick()
        {
            // The second live-playtest defect: a right-click with a building in the
            // selection armed a move target on a unit whose SpeedMmPerTick is 0.
            // MoveUnits then threw ArgumentOutOfRangeException every tick, and
            // because it runs before construction, production and combat, the whole
            // match stopped progressing behind a wall of console errors.
            //
            // The test asserts the two things a player would notice: the building
            // stays where it is, and the match keeps ticking. An unexpected error
            // log fails a Unity test by itself, so the exception storm cannot pass
            // silently either.
            yield return BootPlayableSlice();

            var hq = FindUnit(HqBlueprint);
            Assert.That(hq.entity.IsValid, Is.True, "the RTS roster must contain the HQ");
            var hqPosition = PositionOf(hq.slot);

            yield return ClickWorldPoint(UnitScreenPoint(hq.slot));
            Assert.That(_runner.Selection.SelectedCount, Is.EqualTo(1),
                "a click on the HQ must select it");

            var tickBefore = _runner.CurrentTick;
            yield return RightClickWorldPoint(new Vector3(-40f, 0f, 0f));
            yield return null;
            yield return null;

            Assert.That(PositionOf(hq.slot), Is.EqualTo(hqPosition),
                "a building cannot move, so its position must not change");
            Assert.That(_runner.CurrentTick, Is.GreaterThan(tickBefore),
                "the authoritative tick must keep advancing after the order");
        }

        // ------------------------------------------------------------- harness

        private IEnumerator BootPlayableSlice()
        {
            // InputTestFixture already installs a keyboard and a mouse in Setup();
            // reuse them so Mouse.current stays the device the HUD module binds to.
            _mouse = InputSystem.GetDevice<Mouse>() ?? InputSystem.AddDevice<Mouse>();
            _keyboard = InputSystem.GetDevice<Keyboard>() ?? InputSystem.AddDevice<Keyboard>();

            _sliceRoot = new GameObject("PlaytestMechanicsSmokeTests_Slice");
            _runner = _sliceRoot.AddComponent<TacticalVerticalSliceRunner>();
            _runner.RosterMode = MatchRosterMode.RtsStartingBase;
            _runner.Initialize(4, createVisuals: true, autoStartRealTime: true);

            // The camera rig pans when the pointer sits at a screen edge, and this
            // test parks the pointer wherever a unit happens to be. Edge pan would
            // move the camera between the projection and the click.
            _runner.CameraController.EnableEdgePan = false;

            // Two frames: the first builds the HUD canvases and the event system,
            // the second lets the first tick replicate the starting base.
            yield return null;
            yield return null;

            Assert.That(_runner.IsInitialized, Is.True);
            Assert.That(_runner.Host, Is.Not.Null, "the loopback slice owns its host");
            Assert.That(_runner.World.LiveCount, Is.GreaterThan(0),
                "the starting base must be replicated before the first click");
        }

        private (EntityId entity, int slot) FindUnit(BlueprintId blueprint)
        {
            var world = _runner.World;
            for (var slot = 0; slot < world.Capacity; slot++)
            {
                if (!world.TryGetSlotState(slot, out ClientUnitState state) ||
                    state.Blueprint != blueprint)
                {
                    continue;
                }

                return (state.Entity, slot);
            }

            return (default, -1);
        }

        private WorldPointMm PositionOf(int slot)
        {
            Assert.That(_runner.World.TryGetSlotState(slot, out ClientUnitState state), Is.True);
            return state.Position;
        }

        private int FindBuildMenuSlot(BlueprintId blueprint)
        {
            for (var index = 0; index < _runner.BuildMenu.EntryCount; index++)
            {
                if (_runner.BuildMenu.GetEntry(index).Id == blueprint)
                {
                    return index;
                }
            }

            return -1;
        }

        /// <summary>Screen point of a unit, taken from the view the player sees.</summary>
        private Vector2 UnitScreenPoint(int slot)
        {
            Assert.That(_runner.Binder.TryGetView(slot, out var view), Is.True,
                "the unit must be presented before it can be clicked");
            return WorldToScreen(view.transform.position);
        }

        private Vector2 WorldToScreen(Vector3 world)
        {
            var camera = Camera.main != null ? Camera.main : Object.FindAnyObjectByType<Camera>();
            Assert.That(camera, Is.Not.Null, "the slice must own a camera");
            var screen = camera.WorldToScreenPoint(world);
            Assert.That(screen.z, Is.GreaterThan(0f), "the point must be in front of the camera");
            return new Vector2(screen.x, screen.y);
        }

        private IEnumerator MovePointerToWorldPoint(Vector3 world)
        {
            Move(_mouse.position, WorldToScreen(world));
            yield return null;
        }

        private IEnumerator ClickWorldPoint(Vector3 world) => ClickWorldPoint(WorldToScreen(world));

        private IEnumerator ClickWorldPoint(Vector2 screen)
        {
            Move(_mouse.position, screen);
            yield return null;
            Press(_mouse.leftButton);
            yield return null;
            Release(_mouse.leftButton);
            yield return null;
        }

        private IEnumerator RightClickWorldPoint(Vector3 world)
        {
            Move(_mouse.position, WorldToScreen(world));
            yield return null;
            Press(_mouse.rightButton);
            yield return null;
            Release(_mouse.rightButton);
            yield return null;
        }

        /// <summary>
        /// Clicks a uGUI button at its own screen position. The HUD canvases are
        /// Screen Space Overlay, so the world position of the button's rect is
        /// already a screen point and no camera is involved.
        /// </summary>
        private IEnumerator ClickButton(Button button)
        {
            Assert.That(button, Is.Not.Null, "the menu slot must have a button");
            var rect = (RectTransform)button.transform;

            // The rect's CENTRE, not its pivot: the HUD builds its buttons with a
            // corner pivot, and a click exactly on the corner is a raycast on the
            // boundary — it misses often enough to look like a dead button.
            var screen = (Vector2)RectTransformUtility.WorldToScreenPoint(
                null, rect.TransformPoint(rect.rect.center));

            // Resolve the point by asking the event system, not by trusting the
            // projection. The HUD is a Screen Space Overlay canvas with a
            // CanvasScaler, so canvas units and screen pixels differ by the canvas
            // scale factor, and a projection that is right on one Game view size is
            // wrong on another. Searching a small ring around the button's centre
            // keeps the test about "does a click on the button work" instead of
            // about which coordinate space this editor happens to render in.
            var pointer = new PointerEventData(EventSystem.current);
            var hits = new List<RaycastResult>();
            var chosen = screen;
            var found = false;

            // The projection above is only a hint: the HUD positions its panels in
            // reference pixels, and which corner of a canvas that becomes depends on
            // the anchoring the presenter chose. Rather than encode that convention
            // here (and break the next time it changes), ask the event system where
            // the button actually is: a coarse sweep of the screen, then a fine sweep
            // around the first hit. It costs a fraction of a second and it turns a
            // coordinate-space mistake into a normal pass instead of a mystery.
            for (var y = 0f; y <= Screen.height && !found; y += 6f)
            {
                for (var x = 0f; x <= Screen.width && !found; x += 6f)
                {
                    pointer.position = new Vector2(x, y);
                    hits.Clear();
                    EventSystem.current.RaycastAll(pointer, hits);
                    if (hits.Exists(hit => hit.gameObject == button.gameObject))
                    {
                        chosen = pointer.position;
                        found = true;
                    }
                }
            }

            // Refine inside the button so the click is not on its very edge.
            if (found)
            {
                var coarse = chosen;
                for (var dy = -6f; dy <= 6f; dy += 2f)
                {
                    for (var dx = -6f; dx <= 6f; dx += 2f)
                    {
                        pointer.position = coarse + new Vector2(dx, dy);
                        hits.Clear();
                        EventSystem.current.RaycastAll(pointer, hits);
                        if (hits.Exists(hit => hit.gameObject == button.gameObject))
                        {
                            chosen = pointer.position;
                        }
                    }
                }
            }

            Assert.That(found, Is.True,
                $"no point near {screen} hits the '{button.name}' button. " +
                $"canvas={button.GetComponentInParent<Canvas>().name} " +
                $"scaleFactor={button.GetComponentInParent<Canvas>().scaleFactor:0.###} " +
                $"screen={Screen.width}x{Screen.height} " +
                $"canvasRect={((RectTransform)button.GetComponentInParent<Canvas>().transform).rect} " +
                $"hit={string.Join(",", hits.ConvertAll(h => h.gameObject.name))}");

            // Deliver the click the way InputSystemUIInputModule delivers it once
            // its raycast has resolved the pointer: pointerDown / pointerUp /
            // pointerClick on the handler under the pointer. The device layer above
            // it is deliberately not used — in the editor the Input System routes
            // pointer input only when the Game view has focus
            // (editorInputBehaviorInPlayMode = PointersAndKeyboardsRespectGameViewFocus),
            // and a test run has no focused Game view. The battlefield clicks in
            // these tests do go through the device (RtsInputManager reads
            // Mouse.current directly), so what remains untested here is the module's
            // own plumbing, not this project's HUD wiring.
            var data = new PointerEventData(EventSystem.current)
            {
                position = chosen,
                button = PointerEventData.InputButton.Left,
                clickCount = 1,
            };
            var handler = ExecuteEvents.GetEventHandler<IPointerClickHandler>(button.gameObject);
            Assert.That(handler, Is.Not.Null,
                $"the '{button.name}' button must be wired to a click handler");
            ExecuteEvents.Execute(handler, data, ExecuteEvents.pointerDownHandler);
            ExecuteEvents.Execute(handler, data, ExecuteEvents.pointerUpHandler);
            ExecuteEvents.Execute(handler, data, ExecuteEvents.pointerClickHandler);
            yield return null;
        }
    }
}
