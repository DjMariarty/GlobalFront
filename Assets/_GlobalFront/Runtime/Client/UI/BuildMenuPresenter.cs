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
        /// <summary>Building buttons one page can show; further entries are
        /// reached through the &lt; / &gt; page controls (audit finding 10).</summary>
        public const int MaxButtons = 6;

        public const int MaxPages = 16;

        public const float PanelLeftPixels = 16f;
        public const float PanelBottomPixels = 312f;
        public const float PanelWidthPixels = 372f;
        public const float PanelHeightPixels = 44f;
        public const float ButtonWidthPixels = 44f;
        public const float ButtonHeightPixels = 36f;
        public const float ButtonPitchPixels = 48f;
        public const float PageButtonWidthPixels = 24f;
        public const int ButtonFontSize = 9;

        private static readonly string[] PageIndicatorLabels = CreatePageIndicatorLabels();

        private static string[] CreatePageIndicatorLabels()
        {
            var stride = MaxPages + 1;
            var labels = new string[stride * stride];
            for (var pages = 1; pages <= MaxPages; pages++)
            {
                for (var page = 0; page < pages; page++)
                {
                    labels[page * stride + pages] = (page + 1) + "/" + pages;
                }
            }

            return labels;
        }

        private static string PageIndicatorLabel(int page, int pages)
        {
            var stride = MaxPages + 1;
            if (page < 0 || pages < 1 || pages > MaxPages)
            {
                return PageIndicatorLabels[1];
            }

            return PageIndicatorLabels[page * stride + pages];
        }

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
        private readonly int[] _slotEntryIndex = new int[MaxButtons];
        private readonly Text[] _entryLabelViews = new Text[64];
        private readonly Text[] _pageIndicatorViews = new Text[MaxPages];
        private Button _previousPageButton;
        private Button _nextPageButton;

        private IBlueprintCatalog _catalog;
        private BuildingPlacementController _controller;
        private TacticalHudPointerBlocker _blocker;
        private int _blockerHandle = -1;

        private readonly ushort[] _idBuffer = new ushort[512];
        private readonly BlueprintDefinition[] _entries = new BlueprintDefinition[64];
        private readonly string[] _entryLabels = new string[64];
        private int _entryCount;
        private int _currentPage;
        private int _pageCount = 1;
        private int _shownPage = -1;
        private int _shownPageCount = -1;
        private int _lastCredits;

        private EntityId _activeBuilder;
        private EntityId _lastSyncedBuilder;
        private bool _hasLastSyncedBuilder;
        private byte _shownFaction;
        private bool _hasShownFaction;
        private int _shownSlotCount = -1;
        private bool _visible;

        /// <summary>True once the canvas and its button slots exist.</summary>
        public bool IsBuilt => _canvas != null;

        /// <summary>True while the row is on screen.</summary>
        public bool IsVisible => _visible;

        /// <summary>How many building buttons the current page filled (0..MaxButtons).</summary>
        public int EntryCount => VisibleSlotCount;

        /// <summary>All buildable entries of the current faction across pages.</summary>
        public int TotalEntryCount => _entryCount;

        /// <summary>Zero-based current page index.</summary>
        public int CurrentPage => _currentPage;

        /// <summary>Total pages for the current faction (at least one).</summary>
        public int PageCount => _pageCount;

        /// <summary>Number of active slots on the current page.</summary>
        public int VisibleSlotCount
        {
            get
            {
                var remaining = _entryCount - _currentPage * MaxButtons;
                return remaining < 0 ? 0 : (remaining > MaxButtons ? MaxButtons : remaining);
            }
        }

        /// <summary>One visible slot's button, for tests that click it.</summary>
        public Button GetSlotButton(int index) =>
            (uint)index < (uint)_slotButtons.Length ? _slotButtons[index] : null;

        /// <summary>One visible slot's label, for tests that read name and cost.</summary>
        public Text GetSlotLabel(int index)
        {
            if ((uint)index >= (uint)MaxButtons)
            {
                return null;
            }

            var entryIndex = _slotEntryIndex[index];
            if ((uint)entryIndex < (uint)_entryLabelViews.Length &&
                _entryLabelViews[entryIndex] != null)
            {
                return _entryLabelViews[entryIndex];
            }

            return _slotLabels[index];
        }

        /// <summary>The blueprint behind one absolute entry index (all pages).</summary>
        public BlueprintDefinition GetEntry(int index) =>
            (uint)index < (uint)_entryCount ? _entries[index] : default;

        /// <summary>The blueprint shown in one visible slot of the current page.</summary>
        public BlueprintDefinition GetVisibleEntry(int slot)
        {
            if ((uint)slot >= (uint)MaxButtons || slot >= VisibleSlotCount)
            {
                return default;
            }

            return _entries[_currentPage * MaxButtons + slot];
        }

        /// <summary>The cached label string behind one absolute entry index.</summary>
        public string GetEntryLabel(int index) =>
            (uint)index < (uint)_entryCount ? _entryLabels[index] : null;

        /// <summary>Previous-page control, for tests that click it.</summary>
        public Button PreviousPageButton => _previousPageButton;

        /// <summary>Next-page control, for tests that click it.</summary>
        public Button NextPageButton => _nextPageButton;

        /// <summary>Page indicator ("page/pages"), for tests.</summary>
        public Text PageIndicator
        {
            get
            {
                if (_pageIndicatorViews[_currentPage] != null)
                {
                    return _pageIndicatorViews[_currentPage];
                }

                for (var page = 0; page < _pageIndicatorViews.Length; page++)
                {
                    if (_pageIndicatorViews[page] != null)
                    {
                        return _pageIndicatorViews[page];
                    }
                }

                return null;
            }
        }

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
                _slotEntryIndex[slot] = -1;
                label.gameObject.SetActive(false);
            }

            // Audit finding 10: page controls beside the row, children of the
            // registered panel rect so their clicks never reach the terrain.
            _previousPageButton = CreatePageButton(
                _panelRect, "PreviousPageButton", "<", 290f, OnPreviousPageClicked);
            _previousPageButton.gameObject.SetActive(false);
            var indicator = CreatePageText(
                _panelRect, "PageIndicator0", new Rect(316f, 8f, 28f, 28f));
            indicator.alignment = TextAnchor.MiddleCenter;
            indicator.text = PageIndicatorLabel(0, 1);
            _pageIndicatorViews[0] = indicator;
            _nextPageButton = CreatePageButton(
                _panelRect, "NextPageButton", ">", 346f, OnNextPageClicked);
            _nextPageButton.gameObject.SetActive(false);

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
            _currentPage = 0;
            _pageCount = 1;
            _shownPage = -1;
            _shownPageCount = -1;
            _hasLastSyncedBuilder = false;
            for (var slot = 0; slot < MaxButtons; slot++)
            {
                _slotEntryIndex[slot] = -1;
            }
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
            if (!TryResolveAvailableSlot(slot, out var entryIndex))
            {
                return false;
            }

            return _controller.StartPlacement(
                _activeBuilder, _entries[entryIndex].Id, _entries[entryIndex]);
        }

        /// <summary>
        /// Review follow-up 3B-2 P2: one availability gate shared by button
        /// state, mouse clicks and hot keys. Hidden/empty slots and insufficient
        /// credits fail closed before placement mode can start.
        /// </summary>
        private bool TryResolveAvailableSlot(int slot, out int entryIndex)
        {
            entryIndex = -1;
            if (!_visible || _controller == null || (uint)slot >= (uint)MaxButtons ||
                slot >= VisibleSlotCount)
            {
                return false;
            }

            entryIndex = _currentPage * MaxButtons + slot;
            return _lastCredits >= _entries[entryIndex].Cost;
        }

        /// <summary>Switches to another page of the current builder's menu.</summary>
        public bool TryChangePage(int page)
        {
            if (page < 0 || page >= _pageCount || page == _currentPage)
            {
                return false;
            }

            _currentPage = page;
            ApplyPage();
            return true;
        }

        public bool PreviousPage() => TryChangePage(_currentPage - 1);

        public bool NextPage() => TryChangePage(_currentPage + 1);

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

            // Audit finding 10: a different builder EntityId resets the page
            // (even between two identical BlueprintIds); ordinary credit
            // updates for the same builder keep the current page.
            if (!_hasLastSyncedBuilder || builder != _lastSyncedBuilder)
            {
                _hasLastSyncedBuilder = true;
                _lastSyncedBuilder = builder;
                _currentPage = 0;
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
                _currentPage = 0;
            }

            _lastCredits = credits;
            ApplyPage();
        }

        /// <summary>Drops the canvas and every button with it.</summary>
        public void Release()
        {
            ReleaseBlockingRect();

            for (var index = 0; index < _entryLabels.Length; index++)
            {
                _entryLabels[index] = null;
                _entryLabelViews[index] = null;
            }

            _panelRect = null;
            _panelObject = null;
            for (var slot = 0; slot < MaxButtons; slot++)
            {
                _slotButtons[slot] = null;
                _slotLabels[slot] = null;
                _slotEntryIndex[slot] = -1;
            }

            for (var index = 0; index < _entryLabelViews.Length; index++)
            {
                _entryLabelViews[index] = null;
            }

            for (var page = 0; page < _pageIndicatorViews.Length; page++)
            {
                _pageIndicatorViews[page] = null;
            }

            _previousPageButton = null;
            _nextPageButton = null;
            _canvas = null;
            _entryCount = 0;
            _currentPage = 0;
            _pageCount = 1;
            _shownPage = -1;
            _shownPageCount = -1;
            _hasLastSyncedBuilder = false;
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
            if (!_visible)
            {
                return;
            }

            TryStartPlacementBySlot(slot);
        }

        private void OnPreviousPageClicked()
        {
            PreviousPage();
        }

        private void OnNextPageClicked()
        {
            NextPage();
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

            for (var index = 0; index < _entryCount; index++)
            {
                var definition = _entries[index];
                // Cached once per faction/builder change; page switches only
                // assign these prebuilt strings (zero-GC after warm-up).
                _entryLabels[index] =
                    BuildingPlacementText.DisplayNameFor(definition) +
                    "\n$" + definition.Cost.ToString();
            }

            _pageCount = _entryCount <= 0
                ? 1
                : (_entryCount + MaxButtons - 1) / MaxButtons;
            if (_pageCount > MaxPages)
            {
                _pageCount = MaxPages;
            }

            // Per-entry labels and per-page indicator views are created once
            // here. Page switches only toggle active states — zero GC after
            // warm-up (no Text.text / Selectable.interactable writes).
            for (var index = 0; index < _entryCount; index++)
            {
                EnsureEntryLabelView(index);
                _entryLabelViews[index].gameObject.SetActive(false);
            }

            for (var page = 0; page < _pageCount; page++)
            {
                EnsurePageIndicatorView(page, _pageCount);
                _pageIndicatorViews[page].gameObject.SetActive(false);
            }

            for (var page = _pageCount; page < MaxPages; page++)
            {
                if (_pageIndicatorViews[page] != null)
                {
                    _pageIndicatorViews[page].gameObject.SetActive(false);
                }
            }

            var multiplePages = _pageCount > 1;
            if (_previousPageButton != null)
            {
                _previousPageButton.gameObject.SetActive(multiplePages);
                _previousPageButton.interactable = multiplePages;
            }

            if (_nextPageButton != null)
            {
                _nextPageButton.gameObject.SetActive(multiplePages);
                _nextPageButton.interactable = multiplePages;
            }

            _currentPage = 0;
            _shownPage = -1;
            _shownPageCount = -1;
            _shownSlotCount = -1;
            for (var slot = 0; slot < MaxButtons; slot++)
            {
                var oldEntry = _slotEntryIndex[slot];
                if ((uint)oldEntry < (uint)_entryLabelViews.Length &&
                    _entryLabelViews[oldEntry] != null)
                {
                    _entryLabelViews[oldEntry].gameObject.SetActive(false);
                }

                _slotEntryIndex[slot] = -1;
                _slotEnabled[slot] = false;
                _slotButtons[slot].interactable = false;
            }
        }

        private void ApplyPage()
        {
            var visible = VisibleSlotCount;
            var baseIndex = _currentPage * MaxButtons;
            for (var slot = 0; slot < MaxButtons; slot++)
            {
                var entryIndex = slot < visible ? baseIndex + slot : -1;
                if (_slotEntryIndex[slot] != entryIndex)
                {
                    var oldEntry = _slotEntryIndex[slot];
                    if ((uint)oldEntry < (uint)_entryLabelViews.Length &&
                        _entryLabelViews[oldEntry] != null)
                    {
                        _entryLabelViews[oldEntry].gameObject.SetActive(false);
                    }

                    _slotEntryIndex[slot] = entryIndex;
                    if (entryIndex >= 0)
                    {
                        _slotButtons[slot].gameObject.SetActive(true);
                        if (_entryLabelViews[entryIndex] != null)
                        {
                            _entryLabelViews[entryIndex].gameObject.SetActive(true);
                        }
                    }
                    else
                    {
                        _slotButtons[slot].gameObject.SetActive(false);
                    }
                }

                if (entryIndex < 0)
                {
                    if (_slotButtons[slot].gameObject.activeSelf)
                    {
                        _slotButtons[slot].gameObject.SetActive(false);
                    }

                    continue;
                }

                var enabled = _lastCredits >= _entries[entryIndex].Cost;
                if (_slotEnabled[slot] != enabled)
                {
                    _slotEnabled[slot] = enabled;
                    _slotButtons[slot].interactable = enabled;
                }
            }

            if (_shownPage != _currentPage || _shownPageCount != _pageCount)
            {
                if (_shownPage >= 0 && _shownPage < MaxPages &&
                    _pageIndicatorViews[_shownPage] != null)
                {
                    _pageIndicatorViews[_shownPage].gameObject.SetActive(false);
                }

                _shownPage = _currentPage;
                _shownPageCount = _pageCount;
                if (_currentPage >= 0 && _currentPage < MaxPages &&
                    _pageIndicatorViews[_currentPage] != null)
                {
                    _pageIndicatorViews[_currentPage].gameObject.SetActive(true);
                }
            }

            _shownSlotCount = visible;
        }

        private void EnsureEntryLabelView(int entryIndex)
        {
            if (_entryLabelViews[entryIndex] == null)
            {
                var slot = entryIndex % MaxButtons;
                var view = CreatePageText(
                    _panelRect, "EntryLabel" + entryIndex,
                    new Rect(
                        4f + slot * ButtonPitchPixels, 4f,
                        ButtonWidthPixels, ButtonHeightPixels));
                view.text = _entryLabels[entryIndex];
                HudButtonLabelFit.Apply(view, _entryLabels[entryIndex], ButtonFontSize);
                view.gameObject.SetActive(false);
                _entryLabelViews[entryIndex] = view;
                return;
            }

            var existing = _entryLabelViews[entryIndex];
            if (!string.Equals(existing.text, _entryLabels[entryIndex]))
            {
                existing.text = _entryLabels[entryIndex];
                HudButtonLabelFit.Apply(existing, _entryLabels[entryIndex], ButtonFontSize);
            }
        }

        private void EnsurePageIndicatorView(int page, int pages)
        {
            if (_pageIndicatorViews[page] == null)
            {
                var view = CreatePageText(
                    _panelRect, "PageIndicator" + page,
                    new Rect(316f, 8f, 28f, 28f));
                view.alignment = TextAnchor.MiddleCenter;
                view.text = PageIndicatorLabel(page, pages);
                view.gameObject.SetActive(false);
                _pageIndicatorViews[page] = view;
                return;
            }

            var existing = _pageIndicatorViews[page];
            var label = PageIndicatorLabel(page, pages);
            if (!string.Equals(existing.text, label))
            {
                existing.text = label;
            }
        }

        private Button CreatePageButton(
            Transform parent, string name, string label, float left, Action onClick)
        {
            var buttonObject = new GameObject(name, typeof(RectTransform));
            buttonObject.transform.SetParent(parent, false);
            buttonObject.layer = parent.gameObject.layer;
            var image = buttonObject.AddComponent<Image>();
            image.color = ButtonColor;
            image.raycastTarget = true;

            var button = buttonObject.AddComponent<Button>();
            button.targetGraphic = image;
            button.onClick.AddListener(() => onClick());
            button.interactable = false;

            var rect = buttonObject.transform as RectTransform;
            rect.anchorMin = new Vector2(0f, 0f);
            rect.anchorMax = new Vector2(0f, 0f);
            rect.pivot = new Vector2(0f, 0f);
            rect.anchoredPosition = new Vector2(left, 4f);
            rect.sizeDelta = new Vector2(PageButtonWidthPixels, ButtonHeightPixels);
            rect.localScale = Vector3.one;

            var text = CreatePageText(buttonObject.transform, "Label", new Rect(0f, 0f, 0f, 0f));
            text.fontSize = 12;
            text.alignment = TextAnchor.MiddleCenter;
            text.text = label;
            var labelRect = text.rectTransform;
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.pivot = new Vector2(0.5f, 0.5f);
            labelRect.offsetMin = Vector2.zero;
            labelRect.offsetMax = Vector2.zero;
            return button;
        }

        private Text CreatePageText(Transform parent, string name, Rect frame)
        {
            var textObject = new GameObject(name, typeof(RectTransform));
            textObject.transform.SetParent(parent, false);
            textObject.layer = parent.gameObject.layer;
            var text = textObject.AddComponent<Text>();
            text.fontSize = ButtonFontSize;
            text.color = Color.white;
            text.alignment = TextAnchor.MiddleCenter;
            text.font = PermanentHudPresenter.ResolveFont(null);
            text.text = string.Empty;
            text.raycastTarget = false;
            var rect = textObject.transform as RectTransform;
            rect.anchorMin = new Vector2(0f, 0f);
            rect.anchorMax = new Vector2(0f, 0f);
            rect.pivot = new Vector2(0f, 0f);
            rect.anchoredPosition = new Vector2(frame.x, frame.y);
            rect.sizeDelta = new Vector2(frame.width, frame.height);
            rect.localScale = Vector3.one;
            return text;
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
                case 217: return "Bunker";
                case 218: return "Propaganda Tower";
                case 223: return "Gatling Cannon";
                case 226: return "Nuclear Missile";

                // GLA (300..399)
                case 310: return "Command Center";
                case 311: return "Supply Depot";
                case 312: return "Barracks";
                case 313: return "Arms Dealer";
                case 314: return "Palace";
                case 315: return "Tunnel Entrance";
                case 316: return "Stinger Site";
                case 317: return "Demo Trap";
                case 318: return "Scud Storm";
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
                case 419: return "Bastion";
                case 421: return "Perimeter";
                case 423: return "Pantsir Battery";

                // NATO (500..599)
                case 510: return "Coalition HQ";
                case 511: return "Gas Power Station";
                case 512: return "Logistics Hub";
                case 513: return "Barracks";
                case 514: return "War Factory";
                case 515: return "Coalition Logistics Hub";
                case 516: return "Air Base";
                case 517: return "Satellite Uplink";
                case 518: return "Sensor Array";
                case 519: return "Gun Turret";
                case 521: return "Kinetic Strike";
                case 523: return "NASAMS Battery";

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
