using System;
using GlobalFront.Client.Presentation;
using GlobalFront.Client.Replication;
using GlobalFront.Core.Catalog;
using GlobalFront.Core.Economy;
using UnityEngine;
using UnityEngine.UI;
using EntityId = GlobalFront.Core.Model.EntityId;

namespace GlobalFront.Client.UI
{
    /// <summary>
    /// The production menu (ТЗ 6.1-C): the row of unit buttons and the queue readout
    /// for one selected factory or barracks, plus the construction-cancel button for
    /// a selected frame.
    ///
    /// <b>Placement.</b> The same strip as the build menu (6.1-B) — y 312..356 px —
    /// because the two are mutually exclusive: a selected builder raises the build
    /// menu, a selected factory raises this one, and nothing raises both. The
    /// benchmark suite's projector clicks live above y 400, the resource panel owns
    /// the column above y 363, so the strip stays clear of both.
    ///
    /// <b>Two modes.</b> A completed factory/barracks (blueprint is factory or
    /// barracks, health full) shows up to four unit buttons — infantry for barracks,
    /// vehicles for factories — greyed when the synced credits do not cover the cost
    /// or the queue is full, plus the queue readout: head unit, count, progress and
    /// a Cancel button that cancels the head slot (slot 0; the wire digest carries
    /// only the queue head, so per-slot icons are impossible without a wire change).
    /// A building whose health is below its blueprint maximum is treated as a
    /// construction frame and shows [CANCEL CONSTRUCTION] — best-effort, because
    /// the wire cannot distinguish a frame from a damaged completed building; the
    /// server fail-closes a wrong cancel with <c>InvalidPayload</c> and nothing
    /// happens.
    ///
    /// <b>Zero-GC.</b> A steady frame writes nothing: button sets refresh only when
    /// the selection changes, the count comes out of <see cref="HudStringTable"/>
    /// (one shared instance per value), the progress bar is a float fill write, and
    /// every Text write is guarded by a reference compare.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ProductionMenuPresenter : MonoBehaviour
    {
        /// <summary>Unit buttons the row can show. The largest faction roster per
        /// building role is five; the slice shows four.</summary>
        public const int MaxButtons = 4;

        public const float PanelLeftPixels = 16f;
        public const float PanelBottomPixels = 312f;
        public const float PanelWidthPixels = 288f;
        public const float PanelHeightPixels = 44f;
        public const float ButtonWidthPixels = 44f;
        public const float ButtonHeightPixels = 36f;
        public const float ButtonPitchPixels = 48f;
        public const int ButtonFontSize = 9;

        /// <summary>One step above the build menu canvas (6.1-B).</summary>
        public const int ProductionCanvasSortingOrder = BuildMenuPresenter.BuildMenuCanvasSortingOrder + 1;

        /// <summary>Highest production slot the wire accepts (0..8, −1 = frame).</summary>
        public const int MaxQueueSlots = 9;

        private static readonly Color PanelColor = new Color(0.07f, 0.09f, 0.12f, 0.86f);
        private static readonly Color ButtonColor = new Color(0.16f, 0.20f, 0.26f, 0.95f);
        private static readonly Color CancelColor = new Color(0.62f, 0.18f, 0.14f, 0.95f);
        private static readonly Color ProgressBackColor = new Color(0.05f, 0.06f, 0.08f, 0.9f);
        private static readonly Color ProgressFillColor = new Color(0.25f, 0.65f, 0.95f, 1f);

        private GameObject _canvasObject;
        private Canvas _canvas;
        private GameObject _panelObject;
        private RectTransform _panelRect;

        private GameObject _productionGroup;
        private readonly Button[] _unitButtons = new Button[MaxButtons];
        private readonly Text[] _unitLabels = new Text[MaxButtons];
        private readonly bool[] _unitEnabled = new bool[MaxButtons];
        private Button _cancelQueueButton;
        private Text _headLabel;
        private Text _countLabel;
        private Image _progressFill;

        private GameObject _constructionGroup;
        private Button _cancelConstructionButton;
        private Text _constructionProgressLabel;
        private Image _constructionProgressFill;
        private RectTransform _constructionProgressFillRect;

        private IBlueprintCatalog _catalog;
        private UnitSelectionController _sequences;
        private IUnitCommandSink _sink;
        private TacticalHudPointerBlocker _blocker;
        private int _blockerHandle = -1;

        private readonly ushort[] _idBuffer = new ushort[512];
        private readonly BlueprintDefinition[] _entries = new BlueprintDefinition[MaxButtons];
        private int _entryCount;

        private EntityId _activeSelected;
        private BlueprintId _shownBlueprint;
        private bool _hasShownBlueprint;
        private int _shownSlotCount = -1;
        private string _cachedHeadName;
        private string _cachedCount;
        private float _cachedFill = -1f;
        private string _cachedConstructionProgress;
        private float _cachedConstructionFill = -1f;
        private int _constructionProgressMilli;
        private MenuMode _mode = MenuMode.Hidden;

        /// <summary>Tick the next issued command asks for; assigned by the loop owner
        /// every frame, the same contract the permanent HUD keeps.</summary>
        public ulong RequestedTick { get; set; }

        /// <summary>True once the canvas and its groups exist.</summary>
        public bool IsBuilt => _canvas != null;

        /// <summary>True while the panel is on screen in either mode.</summary>
        public bool IsVisible => _mode != MenuMode.Hidden;

        /// <summary>The panel's display mode, for tests.</summary>
        public MenuMode CurrentMode => _mode;

        /// <summary>What the panel is showing right now.</summary>
        public enum MenuMode
        {
            Hidden = 0,
            Production = 1,
            Construction = 2,
        }

        /// <summary>How many unit buttons the current factory filled.</summary>
        public int EntryCount => _entryCount;

        /// <summary>One slot's unit button, for tests that click it.</summary>
        public Button GetUnitButton(int index) =>
            (uint)index < (uint)_unitButtons.Length ? _unitButtons[index] : null;

        /// <summary>One slot's label, for tests that read name and cost.</summary>
        public Text GetUnitLabel(int index) =>
            (uint)index < (uint)_unitLabels.Length ? _unitLabels[index] : null;

        /// <summary>The blueprint behind one unit slot, for tests.</summary>
        public BlueprintDefinition GetEntry(int index) =>
            (uint)index < (uint)_entryCount ? _entries[index] : default;

        /// <summary>The queue block's cancel button, for tests.</summary>
        public Button CancelQueueButton => _cancelQueueButton;

        /// <summary>The construction-mode cancel button, for tests.</summary>
        public Button CancelConstructionButton => _cancelConstructionButton;

        /// <summary>Construction-mode progress readout (per-mille of the last accepted snapshot).</summary>
        public Text ConstructionProgressLabel => _constructionProgressLabel;

        /// <summary>Construction-mode progress bar fill for the last accepted snapshot.</summary>
        public Image ConstructionProgressFill => _constructionProgressFill;

        /// <summary>Exact per-mille progress currently shown in Construction mode.</summary>
        public int ConstructionProgressMilli => _constructionProgressMilli;

        /// <summary>The queue head's label, for tests.</summary>
        public Text HeadLabel => _headLabel;

        /// <summary>The queue count's label, for tests.</summary>
        public Text CountLabel => _countLabel;

        /// <summary>The progress bar's fill fraction [0..1].</summary>
        public float ProgressFill => _progressFill != null ? _progressFill.fillAmount : 0f;

        /// <summary>Creates the canvas, the panel and both mode groups, once.
        /// Idempotent, like every Build in this layer.</summary>
        public bool Build()
        {
            if (_canvas != null)
            {
                return true;
            }

            _canvasObject = new GameObject("ProductionMenuCanvas", typeof(RectTransform));
            _canvasObject.transform.SetParent(transform, false);
            _canvasObject.layer = gameObject.layer;

            _canvas = _canvasObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = ProductionCanvasSortingOrder;

            // The same reference frame as every other HUD canvas: a canvas that
            // scaled differently would lay this panel out at a pixel size the rest
            // of the HUD never agrees with.
            var scaler = _canvasObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = PermanentHudPresenter.ReferenceResolutionPixels;
            scaler.matchWidthOrHeight = PermanentHudPresenter.ReferenceMatchWidthOrHeight;

            // Clicks on the buttons need a raycaster on this canvas (ТЗ 6.1-D); the
            // pointer blocker is a separate mechanism and does not feed uGUI.
            _canvasObject.AddComponent<GraphicRaycaster>();

            _panelObject = new GameObject("ProductionMenuPanel", typeof(RectTransform));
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

            BuildProductionGroup();
            BuildConstructionGroup();

            _panelObject.SetActive(false);
            _mode = MenuMode.Hidden;
            return true;
        }

        /// <summary>Supplies the catalog, the sequence authority and the sink the
        /// issued Produce/Cancel commands go through.</summary>
        public void Configure(
            IBlueprintCatalog catalog,
            UnitSelectionController sequences,
            IUnitCommandSink sink)
        {
            _catalog = catalog;
            _sequences = sequences;
            _sink = sink;
            _hasShownBlueprint = false;
            _entryCount = 0;
        }

        /// <summary>
        /// Registers the panel as HUD-owned, so a click on it is not also a click on
        /// the terrain. Idempotent, like every presenter's registration.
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
        /// Orders the unit behind one menu slot — the hotkey path (ТЗ 6.1-D, digits
        /// 1..4) and any other caller that does not click the button. Fails closed
        /// outside production mode, on an unknown slot, or without the sequence
        /// authority and sink.
        /// </summary>
        public bool TryOrderUnitBySlot(int slot)
        {
            if (_mode != MenuMode.Production || _sequences == null || _sink == null ||
                (uint)slot >= (uint)_entryCount)
            {
                return false;
            }

            return _sequences.TryIssueProduce(_activeSelected, _entries[slot].Id, RequestedTick, _sink);
        }

        /// <summary>
        /// One presentation frame of the menu. Takes the explicit unified
        /// building status (<see cref="OwnedBuildingStateSource"/>) instead of
        /// inferring a frame from health: Construction → cancel + exact
        /// per-mille progress from the last accepted private snapshot,
        /// Operational factory/barracks → production mode, anything Unknown,
        /// destroyed/absent or non-production → hidden. Refreshes only what
        /// changed; a steady frame writes nothing.
        /// </summary>
        public void Sync(
            bool show,
            EntityId selected,
            BlueprintId blueprint,
            OwnedBuildingStatus status,
            int progressMilli,
            int credits,
            bool hasDigest,
            PlayerQueueDigestEntry digest)
        {
            if (_canvas == null)
            {
                return;
            }

            if (!show || !_catalog.TryGet(blueprint, out var definition) || !definition.IsResolved)
            {
                SetMode(MenuMode.Hidden);
                return;
            }

            var isBuilding = definition.FootprintWidthCells > 0 && definition.FootprintHeightCells > 0;
            var isProductionBuilding =
                FactionRosterCompletenessValidator.IsFactoryOrBarracksBlueprint(blueprint.Value);

            if (!isBuilding ||
                status == OwnedBuildingStatus.Unknown ||
                status == OwnedBuildingStatus.DestroyedOrAbsent)
            {
                SetMode(MenuMode.Hidden);
                return;
            }

            // The click handlers mint commands for whoever is selected right now —
            // both modes, so the assignment happens before the mode branches, not
            // inside the production one.
            _activeSelected = selected;

            if (status == OwnedBuildingStatus.Construction)
            {
                SetMode(MenuMode.Construction);
                SyncConstructionProgress(progressMilli);
                return;
            }

            if (!isProductionBuilding || status != OwnedBuildingStatus.Operational)
            {
                SetMode(MenuMode.Hidden);
                return;
            }

            SetMode(MenuMode.Production);

            // The button set depends only on the building's blueprint (faction and
            // role), not on which instance of it is selected.
            if (!_hasShownBlueprint || _shownBlueprint != blueprint)
            {
                RefreshEntries(blueprint, definition);
            }

            var slotCount = Math.Min(_entryCount, MaxButtons);
            if (slotCount != _shownSlotCount)
            {
                _shownSlotCount = slotCount;
                for (var slot = 0; slot < MaxButtons; slot++)
                {
                    _unitButtons[slot].gameObject.SetActive(slot < slotCount);
                }
            }

            var queueCount = hasDigest ? digest.QueueCount : 0;
            for (var slot = 0; slot < slotCount; slot++)
            {
                var affordable = credits >= _entries[slot].Cost && queueCount < MaxQueueSlots;
                if (_unitEnabled[slot] == affordable)
                {
                    continue;
                }

                _unitEnabled[slot] = affordable;
                _unitButtons[slot].interactable = affordable;
            }

            SyncQueueBlock(hasDigest ? digest : default, queueCount > 0);
        }

        /// <summary>Drops the canvas and every control with it.</summary>
        public void Release()
        {
            ReleaseBlockingRect();

            _panelRect = null;
            _panelObject = null;
            _productionGroup = null;
            _constructionGroup = null;
            for (var slot = 0; slot < MaxButtons; slot++)
            {
                _unitButtons[slot] = null;
                _unitLabels[slot] = null;
            }

            _cancelQueueButton = null;
            _cancelConstructionButton = null;
            _constructionProgressLabel = null;
            _constructionProgressFill = null;
            _constructionProgressFillRect = null;
            _headLabel = null;
            _countLabel = null;
            _progressFill = null;
            _canvas = null;
            _entryCount = 0;
            _mode = MenuMode.Hidden;
            _hasShownBlueprint = false;
            _shownSlotCount = -1;
            _cachedHeadName = null;
            _cachedCount = null;
            _cachedFill = -1f;
            _cachedConstructionProgress = null;
            _cachedConstructionFill = -1f;
            _constructionProgressMilli = 0;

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

        /// <summary>
        /// Finds the queue digest entry of one building in the bridge's latest
        /// player state. The digest carries every production building's head and
        /// count (up to the emitter's clamp); the panel needs exactly one row.
        /// Allocation-free.
        /// </summary>
        public static bool FindDigest(
            ClientTransportReplicationBridge bridge,
            EntityId building,
            out PlayerQueueDigestEntry entry)
        {
            entry = default;
            if (bridge == null || !bridge.TryGetLatestPlayerState(out _, out var digestCount))
            {
                return false;
            }

            for (var index = 0; index < digestCount; index++)
            {
                var candidate = bridge.GetPlayerStateDigest(index);
                if (candidate.BuildingEntityId == building.Value)
                {
                    entry = candidate;
                    return true;
                }
            }

            return false;
        }

        private void SyncConstructionProgress(int progressMilli)
        {
            var clamped = progressMilli < 0
                ? 0
                : (progressMilli > PlayerStateSyncCodec.MaxActiveProgressMilli
                    ? PlayerStateSyncCodec.MaxActiveProgressMilli
                    : progressMilli);
            _constructionProgressMilli = clamped;
            var fill = clamped / 1000f;
            if (_constructionProgressFill != null &&
                !Mathf.Approximately(_cachedConstructionFill, fill))
            {
                _cachedConstructionFill = fill;
                // Audit followup 3A P2: a sprite-less Image renders as a plain
                // rectangle and ignores fillAmount geometry, so the visible
                // width comes from anchorMax.x with zero offsets. fillAmount is
                // still mirrored for the existing property contract.
                _constructionProgressFill.fillAmount = fill;
                if (_constructionProgressFillRect != null)
                {
                    _constructionProgressFillRect.anchorMax = new Vector2(fill, 1f);
                }
            }

            var text = HudStringTable.Progress(clamped);
            if (_constructionProgressLabel != null &&
                !ReferenceEquals(_cachedConstructionProgress, text))
            {
                _cachedConstructionProgress = text;
                _constructionProgressLabel.text = text;
            }
        }

        private void SetMode(MenuMode mode)
        {
            if (_mode == mode)
            {
                return;
            }

            _mode = mode;
            if (_panelObject != null)
            {
                _panelObject.SetActive(mode != MenuMode.Hidden);
            }

            if (_productionGroup != null)
            {
                _productionGroup.SetActive(mode == MenuMode.Production);
            }

            if (_constructionGroup != null)
            {
                _constructionGroup.SetActive(mode == MenuMode.Construction);
            }
        }

        private void SyncQueueBlock(PlayerQueueDigestEntry digest, bool hasQueue)
        {
            string headName;
            float fill = 0f;
            if (hasQueue && _catalog.TryGet(digest.HeadBlueprintId, out var headDefinition) &&
                headDefinition.IsResolved)
            {
                headName = ProductionText.DisplayNameFor(headDefinition);
                if (digest.HeadRemainingTicks > 0 && headDefinition.BuildTimeTicks > 0)
                {
                    // The head ticks down from ITS OWN blueprint's build time — the
                    // building's build time is irrelevant to the unit in its queue.
                    // Clamped — a low-power stall or a sync race must not push the
                    // bar outside [0..1].
                    fill = 1f - Mathf.Clamp01(
                        digest.HeadRemainingTicks / (float)headDefinition.BuildTimeTicks);
                }
            }
            else
            {
                headName = HudStringTable.NotAvailable;
            }

            if (!ReferenceEquals(headName, _cachedHeadName))
            {
                _cachedHeadName = headName;
                if (_headLabel != null)
                {
                    _headLabel.text = headName;
                }
            }

            var count = HudStringTable.Count(digest.QueueCount);
            if (!ReferenceEquals(count, _cachedCount))
            {
                _cachedCount = count;
                if (_countLabel != null)
                {
                    _countLabel.text = count;
                }
            }

            if (_progressFill != null && !Mathf.Approximately(fill, _cachedFill))
            {
                _cachedFill = fill;
                _progressFill.fillAmount = fill;
            }

            if (_cancelQueueButton != null && _cancelQueueButton.interactable != hasQueue)
            {
                _cancelQueueButton.interactable = hasQueue;
            }
        }

        /// <summary>
        /// Collects the factory's or barracks' unit rows — ascending by blueprint
        /// id — and writes the button labels. Runs once per selection change, off
        /// the per-frame allocation budget.
        ///
        /// Audit 8dabda4 finding 01 (P0): the filter is the SAME default-deny
        /// matrix the server gate enforces (<see cref="ProductionRules"/>), not a
        /// client-only rule — every button shown here is an order the server
        /// accepts. The selected building belongs to the local player, so its
        /// faction stands in for the player faction.
        /// </summary>
        private void RefreshEntries(BlueprintId buildingBlueprint, BlueprintDefinition buildingDefinition)
        {
            _hasShownBlueprint = true;
            _shownBlueprint = buildingBlueprint;
            _entryCount = 0;

            var copyCount = _catalog.CopyBlueprintIds(_idBuffer);
            for (var index = 0; index < copyCount && _entryCount < MaxButtons; index++)
            {
                if (!_catalog.TryGet(_idBuffer[index], out var definition))
                {
                    continue;
                }

                if (!ProductionRules.CanProduceBlueprint(
                        buildingDefinition, definition, buildingDefinition.Faction))
                {
                    continue;
                }

                _entries[_entryCount++] = definition;
            }

            for (var slot = 0; slot < _entryCount; slot++)
            {
                var definition = _entries[slot];
                _unitLabels[slot].text =
                    ProductionText.DisplayNameFor(definition) +
                    "\n$" + definition.Cost.ToString();
                // The buttons start disabled — Sync re-enables what the credits and
                // the queue allow. Writing the state here keeps the dirty-check in
                // Sync honest: its cache must match what the button actually holds.
                _unitEnabled[slot] = false;
                _unitButtons[slot].interactable = false;
            }
        }

        private void OnUnitButtonClicked(int slot)
        {
            if (_mode != MenuMode.Production || _sequences == null || _sink == null ||
                (uint)slot >= (uint)_entryCount)
            {
                return;
            }

            _sequences.TryIssueProduce(_activeSelected, _entries[slot].Id, RequestedTick, _sink);
        }

        private void OnCancelQueueClicked()
        {
            if (_mode != MenuMode.Production || _sequences == null || _sink == null)
            {
                return;
            }

            // The wire digest carries only the queue head, so the cancel the panel
            // offers is the head slot.
            _sequences.TryIssueCancel(_activeSelected, 0, RequestedTick, _sink);
        }

        private void OnCancelConstructionClicked()
        {
            if (_mode != MenuMode.Construction || _sequences == null || _sink == null)
            {
                return;
            }

            _sequences.TryIssueCancel(_activeSelected, -1, RequestedTick, _sink);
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

        private void BuildProductionGroup()
        {
            _productionGroup = new GameObject("ProductionGroup", typeof(RectTransform));
            _productionGroup.transform.SetParent(_panelRect, false);
            _productionGroup.layer = _panelRect.gameObject.layer;

            var groupRect = _productionGroup.transform as RectTransform;
            groupRect.anchorMin = Vector2.zero;
            groupRect.anchorMax = Vector2.one;
            groupRect.offsetMin = Vector2.zero;
            groupRect.offsetMax = Vector2.zero;

            for (var slot = 0; slot < MaxButtons; slot++)
            {
                var slotIndex = slot;
                var buttonObject = new GameObject("ProduceButton " + slot, typeof(RectTransform));
                buttonObject.transform.SetParent(groupRect.transform, false);
                buttonObject.layer = groupRect.gameObject.layer;

                var image = buttonObject.AddComponent<Image>();
                image.color = ButtonColor;
                image.raycastTarget = true;

                var button = buttonObject.AddComponent<Button>();
                button.targetGraphic = image;
                button.onClick.AddListener(() => OnUnitButtonClicked(slotIndex));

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

                _unitButtons[slot] = button;
                _unitLabels[slot] = label;
                _unitEnabled[slot] = false;
            }

            var cancelButtonObject = CreateChildButton(
                groupRect.transform, "CancelQueueButton", CancelColor, "CANCEL", 8);
            var cancelButtonRect = cancelButtonObject.transform as RectTransform;
            cancelButtonRect.anchorMin = new Vector2(0f, 0f);
            cancelButtonRect.anchorMax = new Vector2(0f, 0f);
            cancelButtonRect.pivot = new Vector2(0f, 0f);
            cancelButtonRect.anchoredPosition = new Vector2(196f, 4f);
            cancelButtonRect.sizeDelta = new Vector2(ButtonWidthPixels, ButtonHeightPixels);
            cancelButtonObject.onClick.AddListener(OnCancelQueueClicked);
            _cancelQueueButton = cancelButtonObject;

            _headLabel = CreateChildText(groupRect.transform, "HeadLabel", new Rect(244f, 12f, 40f, 30f), 8);
            _countLabel = CreateChildText(groupRect.transform, "CountLabel", new Rect(244f, 0f, 40f, 12f), 9);
            _countLabel.text = HudStringTable.NotAvailable;

            var progressBack = new GameObject("ProgressBack", typeof(RectTransform));
            progressBack.transform.SetParent(groupRect.transform, false);
            progressBack.layer = groupRect.gameObject.layer;
            var progressBackImage = progressBack.AddComponent<Image>();
            progressBackImage.color = ProgressBackColor;
            progressBackImage.raycastTarget = false;
            var progressBackRect = progressBack.transform as RectTransform;
            progressBackRect.anchorMin = new Vector2(0f, 0f);
            progressBackRect.anchorMax = new Vector2(0f, 0f);
            progressBackRect.pivot = new Vector2(0f, 0f);
            progressBackRect.anchoredPosition = new Vector2(244f, 0f);
            progressBackRect.sizeDelta = new Vector2(40f, 3f);
            progressBackRect.localScale = Vector3.one;

            var fillObject = new GameObject("ProgressFill", typeof(RectTransform));
            fillObject.transform.SetParent(progressBackRect, false);
            fillObject.layer = progressBack.layer;
            _progressFill = fillObject.AddComponent<Image>();
            _progressFill.color = ProgressFillColor;
            _progressFill.raycastTarget = false;
            _progressFill.fillMethod = Image.FillMethod.Horizontal;
            _progressFill.fillAmount = 0f;
            var fillRect = fillObject.transform as RectTransform;
            fillRect.anchorMin = Vector2.zero;
            fillRect.anchorMax = Vector2.one;
            fillRect.offsetMin = Vector2.zero;
            fillRect.offsetMax = Vector2.zero;
        }

        private void BuildConstructionGroup()
        {
            _constructionGroup = new GameObject("ConstructionGroup", typeof(RectTransform));
            _constructionGroup.transform.SetParent(_panelRect, false);
            _constructionGroup.layer = _panelRect.gameObject.layer;

            var groupRect = _constructionGroup.transform as RectTransform;
            groupRect.anchorMin = Vector2.zero;
            groupRect.anchorMax = Vector2.one;
            groupRect.offsetMin = Vector2.zero;
            groupRect.offsetMax = Vector2.zero;

            var cancelButtonObject = CreateChildButton(
                groupRect.transform, "CancelConstructionButton", CancelColor, "CANCEL CONSTRUCTION", 12);
            var cancelButtonRect = cancelButtonObject.transform as RectTransform;
            cancelButtonRect.anchorMin = new Vector2(0f, 0f);
            cancelButtonRect.anchorMax = new Vector2(0f, 0f);
            cancelButtonRect.pivot = new Vector2(0f, 0f);
            cancelButtonRect.anchoredPosition = new Vector2(4f, 12f);
            cancelButtonRect.sizeDelta = new Vector2(166f, 28f);
            cancelButtonObject.onClick.AddListener(OnCancelConstructionClicked);
            _cancelConstructionButton = cancelButtonObject;

            var progressBack = new GameObject("ConstructionProgressBack", typeof(RectTransform));
            progressBack.transform.SetParent(groupRect.transform, false);
            progressBack.layer = groupRect.gameObject.layer;
            var backImage = progressBack.AddComponent<Image>();
            backImage.color = ProgressBackColor;
            backImage.raycastTarget = false;
            var backRect = progressBack.transform as RectTransform;
            backRect.anchorMin = new Vector2(0f, 0f);
            backRect.anchorMax = new Vector2(0f, 0f);
            backRect.pivot = new Vector2(0f, 0f);
            backRect.anchoredPosition = new Vector2(176f, 14f);
            backRect.sizeDelta = new Vector2(108f, 6f);
            backRect.localScale = Vector3.one;

            var fillObject = new GameObject("ConstructionProgressFill", typeof(RectTransform));
            fillObject.transform.SetParent(backRect, false);
            fillObject.layer = progressBack.layer;
            _constructionProgressFill = fillObject.AddComponent<Image>();
            _constructionProgressFill.color = ProgressFillColor;
            _constructionProgressFill.raycastTarget = false;
            _constructionProgressFill.fillMethod = Image.FillMethod.Horizontal;
            _constructionProgressFill.fillAmount = 0f;
            var fillRect = fillObject.transform as RectTransform;
            fillRect.anchorMin = new Vector2(0f, 0f);
            fillRect.anchorMax = new Vector2(0f, 1f);
            fillRect.offsetMin = Vector2.zero;
            fillRect.offsetMax = Vector2.zero;
            _constructionProgressFillRect = fillRect;

            _constructionProgressLabel = CreateChildText(
                groupRect.transform, "ConstructionProgressLabel", new Rect(176f, 24f, 108f, 12f), 10);
            _constructionProgressLabel.alignment = TextAnchor.MiddleRight;
            _constructionProgressLabel.text = HudStringTable.Progress(0);
        }

        private Button CreateChildButton(Transform parent, string name, Color color, string label, int fontSize)
        {
            var buttonObject = new GameObject(name, typeof(RectTransform));
            buttonObject.transform.SetParent(parent, false);
            buttonObject.layer = parent.gameObject.layer;

            var image = buttonObject.AddComponent<Image>();
            image.color = color;
            image.raycastTarget = true;

            var button = buttonObject.AddComponent<Button>();
            button.targetGraphic = image;

            var text = CreateChildText(buttonObject.transform, "Label", new Rect(0f, 0f, 1f, 1f), fontSize);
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

        private Text CreateChildText(Transform parent, string name, Rect frame, int fontSize)
        {
            var textObject = new GameObject(name, typeof(RectTransform));
            textObject.transform.SetParent(parent, false);
            textObject.layer = parent.gameObject.layer;

            var text = textObject.AddComponent<Text>();
            text.fontSize = fontSize;
            text.color = Color.white;
            text.alignment = TextAnchor.MiddleLeft;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.font = PermanentHudPresenter.ResolveFont(null);
            text.text = HudStringTable.NotAvailable;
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
    }

    /// <summary>
    /// Display names for the production menu's unit buttons and queue head
    /// (ТЗ 6.1-C). <see cref="BlueprintDefinition"/> carries no name on the wire
    /// or in the catalog, so the canonical unit ids get their names from this
    /// table — the ids <c>DefaultBlueprintCatalog</c> pins, in its own row
    /// order — and anything the table does not know falls back to the category's
    /// own name. A HUD string, not a gameplay fact.
    /// </summary>
    public static class ProductionText
    {
        /// <summary>Display name for one blueprint id, or the category name.</summary>
        public static string DisplayNameFor(BlueprintDefinition definition)
        {
            switch (definition.Id.Value)
            {
                // USA (100..199)
                case 100: return "Ranger";
                case 102: return "Missile Defender";
                case 103: return "Pathfinder";
                case 104: return "Burton";
                case 105: return "Humvee";
                case 101: return "Crusader";
                case 106: return "Paladin";
                case 107: return "Avenger";
                case 108: return "Tomahawk";

                // China (200..299)
                case 200: return "Red Guard";
                case 202: return "Tank Hunter";
                case 203: return "Black Lotus";
                case 219: return "Hacker";
                case 201: return "Battlemaster";
                case 204: return "Gatling Tank";
                case 205: return "Troop Crawler";
                case 206: return "Overlord";
                case 207: return "Dragon Tank";
                case 208: return "Inferno Cannon";
                case 209: return "Nuke Cannon";

                // GLA (300..399)
                case 300: return "Rebel";
                case 302: return "RPG Trooper";
                case 303: return "Terrorist";
                case 304: return "Hijacker";
                case 305: return "Jarmen Kell";
                case 306: return "Technical";
                case 307: return "Rocket Buggy";
                case 301: return "Scorpion";
                case 308: return "Marauder";
                case 309: return "Quad Cannon";
                case 319: return "Toxin Tractor";

                // Russia (400..499)
                case 400: return "Conscript";
                case 402: return "RPG Soldier";
                case 403: return "Flamethrower";
                case 404: return "Marksman";
                case 405: return "Spetsnaz";
                case 401: return "T-90M";
                case 406: return "T-15";
                case 407: return "BMPT";
                case 408: return "TOS-1A";
                case 409: return "2S19 Msta";
                case 425: return "Pantsir-S1";
                case 426: return "Kurganets";

                // NATO (500..599)
                case 500: return "Marine";
                case 502: return "Javelin";
                case 503: return "Sniper";
                case 504: return "Combat Engineer";
                case 505: return "Special Forces";
                case 506: return "Boxer";
                case 501: return "Leopard 3";
                case 507: return "PzH 2000";
                case 508: return "MLRS-E";
                case 509: return "NASAMS Truck";
                case 522: return "Recovery Vehicle";

                default:
                    return CategoryName(definition.Category);
            }
        }

        private static string CategoryName(BlueprintCategory category)
        {
            switch (category)
            {
                case BlueprintCategory.Infantry:
                    return "Infantry";
                case BlueprintCategory.Vehicle:
                    return "Vehicle";
                case BlueprintCategory.Aircraft:
                    return "Aircraft";
                default:
                    return "Unit";
            }
        }
    }
}
