using System;
using GlobalFront.Client.Placement;
using GlobalFront.Core.Catalog;
using UnityEngine;
using UnityEngine.UI;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Client.UI
{
    /// <summary>
    /// The build menu (ТЗ 6.1-B): one row of building buttons that appears while
    /// exactly one builder is selected and hands its clicks to
    /// <see cref="BuildingPlacementController.StartPlacement"/>.
    ///
    /// <b>Placement.</b> A row directly above the command bar — the one strip the
    /// slice's pointer geometry leaves alone. The benchmark suite's projector clicks
    /// a fixed virtual centre that lands in the upper right quadrant, the resource
    /// panel (6.1-A) already owns the left column under the header, and the command
    /// bar plus selection panel own the bottom; a row at y 312..356 px fits the gap
    /// between the command bar's top and the resource panel's bottom and never meets
    /// a benchmark click.
    ///
    /// <b>Content.</b> The faction's buildable rows — positive footprint, matching
    /// faction — the same discriminator the wire Build gate keeps, ordered supply
    /// first so the four buildings the ТЗ names are always on screen, capped at
    /// <see cref="MaxButtons"/>. Button sets are built once per faction at the frame
    /// the faction first appears (off the per-frame budget) and then only toggled.
    /// Greyed-out means the synced credit balance does not cover the cost; the
    /// authoritative verdict still arrives through the CommandAck.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BuildMenuPresenter : MonoBehaviour
    {
        /// <summary>Buttons the row can show. The largest faction roster is nine
        /// buildable rows; the six the ТЗ's slice names fit, the rest wait for the
        /// build-menu revision that adds scrolling.</summary>
        public const int MaxButtons = 6;

        public const float PanelLeftPixels = 16f;
        public const float PanelBottomPixels = 312f;
        public const float PanelWidthPixels = 288f;
        public const float PanelHeightPixels = 44f;
        public const float ButtonWidthPixels = 44f;
        public const float ButtonHeightPixels = 36f;
        public const float ButtonPitchPixels = 48f;
        public const int ButtonFontSize = 9;

        /// <summary>One step above the resource HUD canvas (6.1-A), two above the selection canvas.</summary>
        public const int BuildMenuCanvasSortingOrder = PermanentHudPresenter.SelectionCanvasSortingOrder + 2;

        private static readonly Color PanelColor = new Color(0.07f, 0.09f, 0.12f, 0.86f);
        private static readonly Color ButtonColor = new Color(0.16f, 0.20f, 0.26f, 0.95f);

        private GameObject _canvasObject;
        private Canvas _canvas;
        private GameObject _panelObject;
        private RectTransform _panelRect;
        private readonly Button[] _slotButtons = new Button[MaxButtons];
        private readonly Text[] _slotLabels = new Text[MaxButtons];
        private readonly bool[] _slotEnabled = new bool[MaxButtons];

        private IBlueprintCatalog _catalog;
        private BuildingPlacementController _controller;
        private TacticalHudPointerBlocker _blocker;
        private int _blockerHandle = -1;

        private readonly ushort[] _idBuffer = new ushort[512];
        private readonly BlueprintDefinition[] _entries = new BlueprintDefinition[64];
        private int _entryCount;

        private EntityId _activeBuilder;
        private byte _shownFaction;
        private bool _hasShownFaction;
        private int _shownSlotCount = -1;
        private bool _visible;

        /// <summary>True once the canvas and its button slots exist.</summary>
        public bool IsBuilt => _canvas != null;

        /// <summary>True while the row is on screen.</summary>
        public bool IsVisible => _visible;

        /// <summary>How many buttons the current faction's menu filled.</summary>
        public int EntryCount => _entryCount;

        /// <summary>One slot's button, for tests that click it.</summary>
        public Button GetSlotButton(int index) =>
            (uint)index < (uint)_slotButtons.Length ? _slotButtons[index] : null;

        /// <summary>One slot's label, for tests that read name and cost.</summary>
        public Text GetSlotLabel(int index) =>
            (uint)index < (uint)_slotLabels.Length ? _slotLabels[index] : null;

        /// <summary>The blueprint behind one slot, for tests.</summary>
        public BlueprintDefinition GetEntry(int index) =>
            (uint)index < (uint)_entryCount ? _entries[index] : default;

        /// <summary>Creates the canvas, the row panel and the button slots, once.
        /// Idempotent, like every Build in this layer.</summary>
        public bool Build()
        {
            if (_canvas != null)
            {
                return true;
            }

            _canvasObject = new GameObject("BuildMenuCanvas", typeof(RectTransform));
            _canvasObject.transform.SetParent(transform, false);
            _canvasObject.layer = gameObject.layer;

            _canvas = _canvasObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = BuildMenuCanvasSortingOrder;

            // The same reference frame as every other HUD canvas: a canvas that
            // scaled differently would lay this row out at a pixel size the rest of
            // the HUD never agrees with.
            var scaler = _canvasObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = PermanentHudPresenter.ReferenceResolutionPixels;
            scaler.matchWidthOrHeight = PermanentHudPresenter.ReferenceMatchWidthOrHeight;

            // Clicks on the buttons need a raycaster on this canvas (ТЗ 6.1-D); the
            // pointer blocker is a separate mechanism and does not feed uGUI.
            _canvasObject.AddComponent<GraphicRaycaster>();

            _panelObject = new GameObject("BuildMenuPanel", typeof(RectTransform));
            _panelObject.transform.SetParent(_canvasObject.transform, false);
            _panelObject.layer = _canvasObject.layer;

            var background = _panelObject.AddComponent<Image>();
            background.color = PanelColor;
            background.raycastTarget = false;

            _panelRect = _panelObject.transform as RectTransform;
            _panelRect.anchorMin = Vector2.zero;
            _panelRect.anchorMax = Vector2.zero;
            _panelRect.pivot = Vector2.zero;
            _panelRect.anchoredPosition = new Vector2(PanelLeftPixels, PanelBottomPixels);
            _panelRect.sizeDelta = new Vector2(PanelWidthPixels, PanelHeightPixels);
            _panelRect.localScale = Vector3.one;

            for (var slot = 0; slot < MaxButtons; slot++)
            {
                var slotIndex = slot;
                var buttonObject = new GameObject("BuildButton " + slot, typeof(RectTransform));
                buttonObject.transform.SetParent(_panelRect, false);
                buttonObject.layer = _panelRect.gameObject.layer;

                var image = buttonObject.AddComponent<Image>();
                image.color = ButtonColor;
                image.raycastTarget = true;

                var button = buttonObject.AddComponent<Button>();
                button.targetGraphic = image;
                button.onClick.AddListener(() => OnSlotClicked(slotIndex));

                var rect = buttonObject.transform as RectTransform;
                rect.anchorMin = new Vector2(0f, 0f);
                rect.anchorMax = new Vector2(0f, 0f);
                rect.pivot = new Vector2(0f, 0f);
                rect.anchoredPosition = new Vector2(4f + slot * ButtonPitchPixels, 4f);
                rect.sizeDelta = new Vector2(ButtonWidthPixels, ButtonHeightPixels);
                rect.localScale = Vector3.one;

                var labelObject = new GameObject("Label", typeof(RectTransform));
                labelObject.transform.SetParent(rect, false);
                labelObject.layer = rect.gameObject.layer;

                var label = labelObject.AddComponent<Text>();
                label.fontSize = ButtonFontSize;
                label.color = Color.white;
                label.alignment = TextAnchor.MiddleCenter;
                label.font = PermanentHudPresenter.ResolveFont(null);
                label.text = string.Empty;
                label.raycastTarget = false;

                var labelRect = labelObject.transform as RectTransform;
                labelRect.anchorMin = Vector2.zero;
                labelRect.anchorMax = Vector2.one;
                labelRect.offsetMin = Vector2.zero;
                labelRect.offsetMax = Vector2.zero;

                _slotButtons[slot] = button;
                _slotLabels[slot] = label;
                _slotEnabled[slot] = false;
            }

            _panelObject.SetActive(false);
            _visible = false;
            _shownSlotCount = -1;
            return true;
        }

        /// <summary>Supplies the catalog the menu lists from and the controller its
        /// clicks start placement on.</summary>
        public void Configure(IBlueprintCatalog catalog, BuildingPlacementController controller)
        {
            _catalog = catalog;
            _controller = controller;
            _hasShownFaction = false;
            _entryCount = 0;
        }

        /// <summary>
        /// Registers the row panel as HUD-owned, so a click on a button is not also
        /// a click on the terrain. Idempotent, like every presenter's registration.
        /// </summary>
        public void RegisterBlockingRects(TacticalHudPointerBlocker blocker)
        {
            if (blocker == null || _panelRect == null)
            {
                return;
            }

            ReleaseBlockingRect();

            _blocker = blocker;
            _blockerHandle = blocker.AddRectTransform(_panelRect);
        }

        /// <summary>
        /// Starts placement of the blueprint behind one menu slot — the hotkey path
        /// (ТЗ 6.1-D, digits 1..4) and any other caller that does not click the
        /// button. Fails closed on an unknown slot or a missing controller.
        /// </summary>
        public bool TryStartPlacementBySlot(int slot)
        {
            if (_controller == null || (uint)slot >= (uint)_entryCount)
            {
                return false;
            }

            return _controller.StartPlacement(_activeBuilder, _entries[slot].Id, _entries[slot]);
        }

        /// <summary>
        /// One presentation frame of the menu: shows the row while exactly one
        /// builder is selected (and placement is not already running), refreshes the
        /// button set when the builder's faction changes, and greys out what the
        /// synced credits do not cover. A steady frame writes nothing.
        /// </summary>
        public void Sync(bool builderSelected, EntityId builder, byte faction, int credits)
        {
            if (_canvas == null)
            {
                return;
            }

            var visible = builderSelected && _controller != null && !_controller.IsPlacing;
            if (visible != _visible)
            {
                _visible = visible;
                if (_panelObject != null)
                {
                    _panelObject.SetActive(visible);
                }
            }

            if (!visible)
            {
                return;
            }

            if (!_hasShownFaction || _shownFaction != faction || _activeBuilder != builder)
            {
                RefreshEntries(faction, builder);
            }

            var slotCount = Math.Min(_entryCount, MaxButtons);
            if (slotCount != _shownSlotCount)
            {
                _shownSlotCount = slotCount;
                for (var slot = 0; slot < MaxButtons; slot++)
                {
                    _slotButtons[slot].gameObject.SetActive(slot < slotCount);
                }
            }

            for (var slot = 0; slot < slotCount; slot++)
            {
                var affordable = credits >= _entries[slot].Cost;
                if (_slotEnabled[slot] == affordable)
                {
                    continue;
                }

                _slotEnabled[slot] = affordable;
                _slotButtons[slot].interactable = affordable;
            }
        }

        /// <summary>Drops the canvas and every button with it.</summary>
        public void Release()
        {
            ReleaseBlockingRect();

            _panelRect = null;
            _panelObject = null;
            for (var slot = 0; slot < MaxButtons; slot++)
            {
                _slotButtons[slot] = null;
                _slotLabels[slot] = null;
            }

            _canvas = null;
            _entryCount = 0;
            _visible = false;
            _shownSlotCount = -1;
            _hasShownFaction = false;

            if (_canvasObject != null)
            {
#if UNITY_EDITOR
                DestroyImmediate(_canvasObject);
#else
                Destroy(_canvasObject);
#endif
                _canvasObject = null;
            }
        }

        private void OnDestroy() => Release();

        private void OnSlotClicked(int slot)
        {
            if (!_visible || _controller == null ||
                (uint)slot >= (uint)_entryCount)
            {
                return;
            }

            _controller.StartPlacement(_activeBuilder, _entries[slot].Id, _entries[slot]);
        }

        /// <summary>
        /// Collects the faction's buildable rows — positive footprint, matching
        /// faction — ordered supply first, then buildings, defenses, superweapons,
        /// each band ascending by blueprint id. Runs once per faction change, off
        /// the per-frame allocation budget.
        /// </summary>
        private void RefreshEntries(byte faction, EntityId builder)
        {
            _hasShownFaction = true;
            _shownFaction = faction;
            _activeBuilder = builder;
            _entryCount = 0;

            var copyCount = _catalog.CopyBlueprintIds(_idBuffer);
            for (var index = 0; index < copyCount; index++)
            {
                if (!_catalog.TryGet(_idBuffer[index], out var definition))
                {
                    continue;
                }

                if (definition.Faction != faction ||
                    definition.FootprintWidthCells <= 0 || definition.FootprintHeightCells <= 0)
                {
                    continue;
                }

                if (_entryCount < _entries.Length)
                {
                    _entries[_entryCount++] = definition;
                }
            }

            for (var index = 1; index < _entryCount; index++)
            {
                var entry = _entries[index];
                var entryKey = EntryKey(entry);
                var hole = index - 1;
                while (hole >= 0 && EntryKey(_entries[hole]) > entryKey)
                {
                    _entries[hole + 1] = _entries[hole];
                    hole--;
                }

                _entries[hole + 1] = entry;
            }

            var slotCount = Math.Min(_entryCount, MaxButtons);
            for (var slot = 0; slot < slotCount; slot++)
            {
                var definition = _entries[slot];
                _slotLabels[slot].text =
                    BuildingPlacementText.DisplayNameFor(definition) +
                    "\n$" + definition.Cost.ToString();
                _slotEnabled[slot] = false;
            }
        }

        private static long EntryKey(in BlueprintDefinition definition) =>
            ((long)CategoryPriority(definition.Category) << 32) | definition.Id.Value;

        private static int CategoryPriority(BlueprintCategory category)
        {
            switch (category)
            {
                case BlueprintCategory.Supply:
                    return 0;
                case BlueprintCategory.Building:
                    return 1;
                case BlueprintCategory.Defense:
                    return 2;
                case BlueprintCategory.Superweapon:
                    return 3;
                default:
                    return 4;
            }
        }

        private void ReleaseBlockingRect()
        {
            if (_blocker == null)
            {
                return;
            }

            if (_blockerHandle >= 0)
            {
                _blocker.Remove(_blockerHandle);
            }

            _blockerHandle = -1;
            _blocker = null;
        }
    }

    /// <summary>
    /// Display names for the build menu's buttons (ТЗ 6.1-B).
    /// <see cref="BlueprintDefinition"/> carries no name on the wire or in the
    /// catalog, so the canonical ids the slice actually offers get their names from
    /// this table — the ids <c>DefaultBlueprintCatalog</c> pins — and anything the
    /// table does not know falls back to the category's own name. A HUD string, not
    /// a gameplay fact: a mod that adds rows keeps working, just generically named.
    /// </summary>
    public static class BuildingPlacementText
    {
        /// <summary>Display name for one blueprint id, or the category name.</summary>
        public static string DisplayNameFor(BlueprintDefinition definition)
        {
            switch (definition.Id.Value)
            {
                // USA (100..199)
                case 110: return "Command Center";
                case 111: return "Power Plant";
                case 112: return "Supply Center";
                case 113: return "Barracks";
                case 114: return "War Factory";
                case 115: return "Airfield";
                case 116: return "Patriot Battery";
                case 117: return "Firebase";
                case 118: return "Particle Cannon";
                case 160: return "Drop Zone";

                // China (200..299)
                case 210: return "Command Center";
                case 211: return "Power Plant";
                case 212: return "Supply Depot";
                case 213: return "Barracks";
                case 214: return "War Factory";
                case 215: return "Internet Center";
                case 216: return "Airfield";
                case 219: return "Nuclear Missile";

                // GLA (300..399)
                case 310: return "Palace";
                case 311: return "Supply Depot";
                case 312: return "Barracks";
                case 313: return "Arms Dealer";
                case 314: return "Tunnel Network";
                case 315: return "Stinger Site";
                case 358: return "Black Market";

                // Russia (400..499)
                case 410: return "Command Bunker";
                case 411: return "Power Plant";
                case 412: return "Supply Depot";
                case 413: return "Barracks";
                case 414: return "War Factory";
                case 415: return "Oil Rig";
                case 416: return "Airfield";
                case 417: return "Radar Station";
                case 418: return "Industrial Plant";

                // NATO (500..599)
                case 510: return "Coalition HQ";
                case 511: return "Gas Power Station";
                case 512: return "Logistics Hub";
                case 513: return "Barracks";
                case 514: return "War Factory";
                case 515: return "Logistics Hub";
                case 516: return "Air Base";

                default:
                    return CategoryName(definition.Category);
            }
        }

        private static string CategoryName(BlueprintCategory category)
        {
            switch (category)
            {
                case BlueprintCategory.Supply:
                    return "Supply";
                case BlueprintCategory.Defense:
                    return "Defense";
                case BlueprintCategory.Superweapon:
                    return "Superweapon";
                case BlueprintCategory.Building:
                    return "Building";
                default:
                    return "Structure";
            }
        }
    }
}
