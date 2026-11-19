using System.Collections;
using System.Collections.Generic;
using GlobalFront.Client;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Model;
using GlobalFront.Core.Movement;
using GlobalFront.DedicatedServer;
using GlobalFront.Server.Sessions;
using GlobalFront.Server.Transport;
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
    /// The slice is stood up the way the menu item stands it up — a dedicated
    /// server on an OS-assigned port, the ordinary dedicated client on it, and a
    /// phantom opponent session — because the loopback slice never receives a
    /// <c>PlayerStateSync</c> and therefore never knows its own balance: its build
    /// menu is permanently disabled, which is not the path a player walks.
    ///
    /// <see cref="InputTestFixture"/> replaces the hardware devices, so
    /// <c>Mouse.current</c> — what <c>RtsInputManager</c> reads — carries the events
    /// this test queues. HUD buttons are clicked through the uGUI pointer chain, at
    /// the point a raycast proves is on the button.
    /// </summary>
    [TestFixture]
    public sealed class PlaytestMechanicsSmokeTests : InputTestFixture
    {
        private const string RuntimeRootName = "[GlobalFront Runtime]";
        private const int PlaytestTickRate = 20;

        private static readonly BlueprintId HqBlueprint = new BlueprintId(110);
        private static readonly BlueprintId SupplyCenterBlueprint = new BlueprintId(112);
        private static readonly BlueprintId BuilderBlueprint = new BlueprintId(174);

        private TacticalVerticalSliceRunner _runner;
        private DedicatedServerRunner _server;
        private GameObject _serverObject;
        private Mouse _mouse;
        private Keyboard _keyboard;

        public override void TearDown()
        {
            if (_runner != null)
            {
                _runner.Shutdown();
                Object.DestroyImmediate(_runner.gameObject);
                _runner = null;
            }

            if (_server != null)
            {
                _server.Shutdown();
                _server = null;
            }

            if (_serverObject != null)
            {
                Object.DestroyImmediate(_serverObject);
                _serverObject = null;
            }

            var rig = Object.FindAnyObjectByType<RtsCameraController>();
            if (rig != null && !rig.enabled)
            {
                rig.enabled = true;
            }

            var input = Object.FindAnyObjectByType<RtsInputManager>();
            if (input != null && input.IsMockMode)
            {
                input.ResetMockInputs();
                input.SetMockMode(false);
            }

            RestoreLegacyPrototype();

            base.TearDown();
        }

        private static void RestoreLegacyPrototype()
        {
            if (Object.FindAnyObjectByType<PrototypeRtsController>() != null)
            {
                return;
            }

            var runtime = GameObject.Find(RuntimeRootName);
            if (runtime == null)
            {
                return;
            }

            runtime.AddComponent<PrototypeWorldBootstrap>();
            runtime.AddComponent<PrototypeRtsController>();
            runtime.AddComponent<PrototypeHud>();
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
            // Update, and the canvas lays them out at the end of that frame.
            yield return null;
            yield return null;

            var slotButton = _runner.BuildMenu.GetSlotButton(slotIndex);
            Assert.That(slotButton.gameObject.activeInHierarchy, Is.True,
                "the offered slot must be an active button, not a hidden placeholder");
            Assert.That(slotButton.interactable, Is.True,
                "the synced balance affords a Supply Center, so the slot must be clickable");

            yield return ClickButton(slotButton);

            Assert.That(_runner.PlacementController.IsPlacing, Is.True,
                "clicking the menu button must arm the placement mode");
            Assert.That(_runner.PlacementController.ActiveBlueprint, Is.EqualTo(SupplyCenterBlueprint));

            // 3. Move the pointer over open ground next to the HQ. The ghost follows
            //    the pointer and the cell is snapped to the 500 mm lattice.
            //
            //    The camera is framed the way the playtest frames it first: the HUD
            //    panels sit at the bottom-left of the screen, and a click that lands
            //    on one is deliberately ignored by the placement mode. Without a
            //    known framing the target point can end up under the build menu and
            //    the confirm click silently does nothing.
            _runner.CameraController.SetFocusPoint(new Vector3(-60f, 0f, 0f), immediate: true);
            _runner.CameraController.SetHeight(90f, immediate: true);
            _runner.CameraController.SnapToTarget();
            yield return null;

            var target = new Vector3(-60f, 0f, 8f);
            yield return MovePointerToWorldPoint(target);
            yield return null;

            Assert.That(_runner.PlacementGhost.IsVisible, Is.True,
                "the ghost must be drawn under the pointer");
            Assert.That(_runner.PlacementController.PointerOverHud, Is.False,
                "the confirm click must land on the battlefield, not on a HUD panel");
            Assert.That(_runner.PlacementController.IsPlacementValid, Is.True,
                "an empty cell next to the HQ with a synced balance is a valid placement");

            // 4. Click to confirm. The order travels the client's own command
            //    channel to the server, and the frame comes back through replication.
            var server = _server.Host.Server;
            var creditsBefore = server.Economy.GetCredits(_runner.LocalPlayer);
            yield return ClickWorldPoint(target);
            yield return null;

            Assert.That(_runner.PlacementController.IsPlacing, Is.False,
                "confirming the placement must end the mode");

            // The order travels the command channel and the frame comes back through
            // replication, so give the round trip a bounded window instead of one frame.
            for (var wait = 0; wait < 240 && server.Construction.Count == 0; wait++)
            {
                yield return null;
            }

            Assert.That(server.Construction.Count, Is.EqualTo(1),
                "the confirmed click must raise a construction frame on the server " +
                $"(credits={server.Economy.GetCredits(_runner.LocalPlayer)}, " +
                $"clientCredits={_runner.LocalCredits}, live={_runner.World.LiveCount})");
            Assert.That(server.Economy.GetCredits(_runner.LocalPlayer),
                Is.EqualTo(creditsBefore - 1500),
                "the Supply Center costs $1500");

            // 5. The building must be presented, not merely simulated: this is the
            //    regression the pool warm-up fix closed. A refused view leaves the
            //    frame invisible while the server happily builds it.
            //
            //    The frame reaches the client through the replication stream, which is
            //    a separate hop from the command that created it: wait for the add
            //    record instead of assuming it landed in the same frame.
            for (var wait = 0; wait < 240 && !FindUnit(SupplyCenterBlueprint).entity.IsValid; wait++)
            {
                yield return null;
            }

            var site = FindUnit(SupplyCenterBlueprint);
            Assert.That(site.entity.IsValid, Is.True,
                $"the frame must replicate to the client world (live={_runner.World.LiveCount})");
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

            // The server ticks at 20 Hz and the client presents the applied tick, so
            // "the match is still running" needs a window of at least one tick, not
            // two frames of a 60 Hz test loop.
            for (var wait = 0; wait < 240 && _runner.CurrentTick <= tickBefore; wait++)
            {
                yield return null;
            }

            Assert.That(PositionOf(hq.slot), Is.EqualTo(hqPosition),
                "a building cannot move, so its position must not change");
            Assert.That(_runner.CurrentTick, Is.GreaterThan(tickBefore),
                "the authoritative tick must keep advancing after the order");
        }

        // ------------------------------------------------------------- harness

        private IEnumerator BootPlayableSlice()
        {
            _mouse = InputSystem.GetDevice<Mouse>() ?? InputSystem.AddDevice<Mouse>();
            _keyboard = InputSystem.GetDevice<Keyboard>() ?? InputSystem.AddDevice<Keyboard>();

            // Stand up the match exactly as GlobalFront/Playtest/Launch Playable RTS
            // Match does: dedicated server on a free port, the ordinary dedicated
            // client on it, and a phantom opponent that never rides a transport.
            _serverObject = new GameObject("PlaytestMechanicsSmokeTests_Server");
            _server = _serverObject.AddComponent<DedicatedServerRunner>();
            _server.AutoStartMatch = false;
            _server.RosterMode = MatchRosterMode.RtsStartingBase;
            _server.Initialize(0, PlaytestTickRate, maxPlayers: 2);

            var carrier = _server.Carrier as LiteNetLibCarrier;
            Assert.That(carrier, Is.Not.Null, "the server must bind a UDP carrier");
            Assert.That(carrier.LocalPort, Is.GreaterThan(0));

            _runner = GlobalFrontRuntimeBootstrap.ActivateDedicatedClient(
                "127.0.0.1",
                carrier.LocalPort,
                createVisuals: true,
                rosterMode: MatchRosterMode.RtsStartingBase);
            Assert.That(_runner, Is.Not.Null);

            // The camera rig pans at the screen edge, and this test parks the pointer
            // wherever a unit happens to be.
            _runner.CameraController.EnableEdgePan = false;

            for (var i = 0; i < 2400 && !(_runner.RemoteSession?.IsConnected ?? false); i++)
            {
                yield return null;
            }

            Assert.That(_runner.RemoteSession.IsConnected, Is.True,
                "the client must connect to the test server");

            var host = _server.Host;
            var opponentSession = host.CreateSession(host.CreateConnectionHandle());
            Assert.That(host.TryJoinMatch(opponentSession, _server.Match, out var opponent),
                Is.EqualTo(JoinResult.Assigned));
            Assert.That(
                host.TryStartSessionMatch(
                    _server.Match,
                    DedicatedServerRunner.BuildRtsStartingRoster(
                        new[] { _runner.LocalPlayer, opponent }, factions: null, MatchTopologyMode.Skirmish1v1),
                    out _),
                Is.True,
                "the RTS starting base must start for the client and the phantom opponent");

            // The starting base has to replicate before there is anything to click.
            for (var i = 0; i < 2400 && _runner.World.LiveCount < 2; i++)
            {
                yield return null;
            }

            Assert.That(_runner.World.LiveCount, Is.GreaterThanOrEqualTo(2),
                "the starting base must replicate to the client");

            // The client is fail-closed on credits: LocalCredits stays 0 until the
            // first 1 Hz PlayerStateSync lands, and the placement mode reads it to
            // decide whether the ghost is valid. A player waits the same second.
            for (var i = 0; i < 600 && _runner.LocalCredits < 1500; i++)
            {
                yield return null;
            }

            Assert.That(_runner.LocalCredits, Is.GreaterThanOrEqualTo(1500),
                "the synced balance must reach the client before the build menu can be used");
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
        /// Clicks a uGUI button. The point is resolved by asking the event system
        /// where the button is, then the click is delivered the way
        /// <c>InputSystemUIInputModule</c> delivers it after its raycast.
        ///
        /// The device layer above that is deliberately not used for HUD buttons: in
        /// the editor the Input System routes pointer devices only into a focused
        /// Game view
        /// (<c>editorInputBehaviorInPlayMode = PointersAndKeyboardsRespectGameViewFocus</c>),
        /// which a test run does not have. Battlefield clicks above do go through the
        /// device, because <c>RtsInputManager</c> reads <c>Mouse.current</c> directly.
        /// </summary>
        private IEnumerator ClickButton(Button button)
        {
            Assert.That(button, Is.Not.Null, "the menu slot must have a button");
            var rect = (RectTransform)button.transform;
            var hint = (Vector2)RectTransformUtility.WorldToScreenPoint(
                null, rect.TransformPoint(rect.rect.center));

            var pointer = new PointerEventData(EventSystem.current);
            var hits = new List<RaycastResult>();
            var chosen = hint;
            var found = false;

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

            if (found)
            {
                // Refine inside the button so the click is not on its very edge.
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
                $"no point near {hint} hits the '{button.name}' button. " +
                $"screen={Screen.width}x{Screen.height} " +
                $"hit={string.Join(",", hits.ConvertAll(h => h.gameObject.name))}");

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
