using GlobalFront.Client.Replication;
using GlobalFront.Core.Economy;
using UnityEngine;
using UnityEngine.UI;

namespace GlobalFront.Client.UI
{
    /// <summary>
    /// The resource and power panel (Phase 6.1, ТЗ 6.1-A): the credit balance and the
    /// power-grid ratio the server publishes once a second through the replication
    /// bridge's <c>TryGetLatestPlayerState</c>, plus the blackout warning.
    ///
    /// <b>OD-24 enforcement.</b> The bridge hands back the same payload every frame
    /// between the 1 Hz syncs, so the presenter's one frame entry point —
    /// <see cref="UpdateFromBridge"/> — first folds the payload through
    /// <see cref="ResourceEconomyHudState.UpdateFromPayload"/> and returns without
    /// touching a single <see cref="Text"/> unless something the player can see moved.
    /// Formatting happens on that changed frame alone: two small strings a second is
    /// the whole steady-state cost of this panel, and an unchanged frame allocates
    /// nothing and dirties no graphic.
    ///
    /// <b>Runner-driven on purpose.</b> Like every presenter of this slice it is
    /// disabled at build time and stepped manually by the runner's presentation frame,
    /// so there is no <c>Update</c> here: a component with its own tick would read the
    /// bridge out of step with the frame that presents it.
    ///
    /// Fully programmatic, like its siblings: no prefab, one canvas of its own with
    /// the shared reference resolution, built by <see cref="Build"/>.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class ResourceEconomyHudPresenter : MonoBehaviour
    {
        /// <summary>
        /// Inset of the panel's left edge from the screen's left edge, in pixels — the
        /// same column the permanent HUD's header text starts at, so the two read as
        /// one stack.
        /// </summary>
        public const float PanelLeftInsetPixels = 8f;

        /// <summary>
        /// Inset of the panel's top edge from the screen's top edge, in pixels: the
        /// header's own 8 px inset plus its 26 px row plus a 6 px gap, so the panel
        /// hangs directly under "Player" without covering it.
        ///
        /// Top-left, under the header, on purpose — not top-right. The benchmark
        /// suite's <c>SliceProjector</c> clicks a fixed virtual centre that at this
        /// editor's game view sits in the top-right quadrant, and every right-anchored
        /// panel would plant a blocker rectangle over those certified click pixels.
        /// The left column above the command bar is the one top corner the slice's
        /// pointer geometry leaves alone.
        /// </summary>
        public const float PanelTopInsetPixels = 40f;

        /// <summary>Panel width, in pixels — the widest row plus its inset.</summary>
        public const float PanelWidthPixels = 360f;

        /// <summary>Panel height, in pixels — three rows of 28/24/24 plus padding.</summary>
        public const float PanelHeightPixels = 100f;

        /// <summary>Written before the credit balance. Plain digits after it: a
        /// thousands separator would make the text culture-dependent, and a HUD
        /// number must not change shape between machines.</summary>
        public const string CreditsPrefix = "$";

        /// <summary>
        /// Lightning bolt written before the power ratio. U+26A1; a font without the
        /// glyph shows a fallback box, which is cosmetic — the numbers around it are
        /// what the player reads.
        /// </summary>
        public const string PowerIconGlyph = "⚡";

        /// <summary>Between produced and consumed power.</summary>
        public const string PowerRatioSeparator = " / ";

        public const int CreditsFontSize = 20;
        public const int PowerFontSize = 16;
        public const int LowPowerFontSize = 14;

        [Header("Layout")]
        [SerializeField] private int sortingOrder = PermanentHudPresenter.SelectionCanvasSortingOrder + 1;
        [SerializeField] private Vector2 panelSize = new Vector2(PanelWidthPixels, PanelHeightPixels);

        [Header("Content (optional; assigned by the HUD scene)")]
        [SerializeField] private Font font;
        [SerializeField] private Color panelColor = new Color(0.07f, 0.09f, 0.12f, 0.86f);
        [SerializeField] private Color lowPowerColor = new Color(0.87f, 0.22f, 0.16f, 1f);

        private readonly ResourceEconomyHudState _state = new ResourceEconomyHudState();

        private GameObject _canvasObject;
        private Canvas _canvas;
        private RectTransform _panelRect;
        private Text _creditsText;
        private Text _powerText;
        private Text _lowPowerText;

        private TacticalHudPointerBlocker _blocker;
        private int _blockerHandle = -1;

        private string _cachedCredits;
        private string _cachedPower;
        private bool _lowPowerShown;

        /// <summary>True once the canvas and its rows exist.</summary>
        public bool IsBuilt => _canvas != null;

        /// <summary>The display state this panel mirrors.</summary>
        public ResourceEconomyHudState State => _state;

        /// <summary>The panel's rect transform, for a caller that wants its screen footprint.</summary>
        public RectTransform PanelTransform => _panelRect;

        /// <summary>Credit-balance row, for tests and for a HUD that re-skins the panel.</summary>
        public Text CreditsText => _creditsText;

        /// <summary>Power-ratio row.</summary>
        public Text PowerText => _powerText;

        /// <summary>The blackout warning's object, hidden until the deficit arrives.</summary>
        public GameObject LowPowerIndicator => _lowPowerText != null ? _lowPowerText.gameObject : null;

        /// <summary>The credit string currently displayed.</summary>
        public string DisplayedCredits => _cachedCredits;

        /// <summary>The power-ratio string currently displayed.</summary>
        public string DisplayedPower => _cachedPower;

        /// <summary>Creates the canvas, the panel and its three rows, once. Idempotent,
        /// like every Build in this layer.</summary>
        public bool Build()
        {
            if (_canvas != null)
            {
                return true;
            }

            _canvasObject = new GameObject("ResourceEconomyHudCanvas", typeof(RectTransform));
            _canvasObject.transform.SetParent(transform, false);
            _canvasObject.layer = gameObject.layer;

            _canvas = _canvasObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = sortingOrder;

            // The same reference frame as the other two HUD canvases: a canvas that
            // scaled differently would lay this panel out at a pixel size the rest of
            // the HUD never agrees with.
            var scaler = _canvasObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = PermanentHudPresenter.ReferenceResolutionPixels;
            scaler.matchWidthOrHeight = PermanentHudPresenter.ReferenceMatchWidthOrHeight;

            // ТЗ 6.1-D: a raycaster keeps the canvas reachable by the uGUI event
            // system even though this panel ships no buttons today.
            _canvasObject.AddComponent<GraphicRaycaster>();

            var panelObject = new GameObject("ResourceEconomyPanel", typeof(RectTransform));
            panelObject.transform.SetParent(_canvasObject.transform, false);
            panelObject.layer = _canvasObject.layer;

            var background = panelObject.AddComponent<Image>();
            background.color = panelColor;
            background.raycastTarget = false;

            _panelRect = panelObject.transform as RectTransform;
            _panelRect.anchorMin = new Vector2(0f, 1f);
            _panelRect.anchorMax = new Vector2(0f, 1f);
            _panelRect.pivot = new Vector2(0f, 1f);
            _panelRect.anchoredPosition = new Vector2(PanelLeftInsetPixels, -PanelTopInsetPixels);
            _panelRect.sizeDelta = panelSize;
            _panelRect.localScale = Vector3.one;

            _creditsText = CreateText(
                "Credits", _panelRect,
                new Vector2(12f, -8f), new Vector2(336f, 28f),
                CreditsFontSize, HudStringTable.NotAvailable);
            _powerText = CreateText(
                "Power", _panelRect,
                new Vector2(12f, -44f), new Vector2(336f, 24f),
                PowerFontSize, HudStringTable.NotAvailable);
            _lowPowerText = CreateText(
                "Low Power", _panelRect,
                new Vector2(12f, -72f), new Vector2(336f, 24f),
                LowPowerFontSize, "LOW POWER");
            _lowPowerText.color = lowPowerColor;
            _lowPowerText.gameObject.SetActive(false);

            return true;
        }

        /// <summary>
        /// Reads the bridge's latest player state and writes only what changed. One
        /// call per frame, from whoever owns the frame loop. A null bridge — the
        /// loopback slice has no server — and a bridge that has not received its first
        /// sync yet both leave the panel exactly as it was.
        /// </summary>
        public bool UpdateFromBridge(ClientTransportReplicationBridge bridge)
        {
            if (bridge == null || !bridge.TryGetLatestPlayerState(out var payload, out _))
            {
                return false;
            }

            // OD-24: the unchanged-frame path is this return — no format, no write,
            // no graphic dirtied, no allocation.
            if (!_state.UpdateFromPayload(in payload))
            {
                return false;
            }

            ApplyState();
            return true;
        }

        /// <summary>
        /// Feeds the same private-state contract from the local authoritative
        /// path (audit subpackage 3A): the local slice reads the MatchServer
        /// directly, so its resource panel never depends on a network packet.
        /// </summary>
        public bool UpdateFromPayload(in PlayerStateSyncPayload payload)
        {
            if (!_state.UpdateFromPayload(in payload))
            {
                return false;
            }

            ApplyState();
            return true;
        }

        /// <summary>
        /// Registers the panel as HUD-owned, so a click on it is not also a click on
        /// the terrain. Idempotent: re-registering releases the previous handle first,
        /// or a panel adopted twice would leave an orphaned rectangle over the
        /// battlefield for the rest of the match.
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

        /// <summary>Drops the panel and every row with it.</summary>
        public void Release()
        {
            ReleaseBlockingRect();

            _panelRect = null;
            _creditsText = null;
            _powerText = null;
            _lowPowerText = null;
            _canvas = null;
            _cachedCredits = null;
            _cachedPower = null;
            _lowPowerShown = false;
            _state.Reset();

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

        private void ApplyState()
        {
            var credits = FormatCredits(_state.Credits);
            if (!ReferenceEquals(credits, _cachedCredits))
            {
                _cachedCredits = credits;
                if (_creditsText != null)
                {
                    _creditsText.text = credits;
                }
            }

            var power = FormatPower(_state.PowerProduced, _state.PowerConsumed);
            if (!ReferenceEquals(power, _cachedPower))
            {
                _cachedPower = power;
                if (_powerText != null)
                {
                    _powerText.text = power;
                }
            }

            if (_lowPowerShown != _state.IsLowPower)
            {
                _lowPowerShown = _state.IsLowPower;
                if (_lowPowerText != null)
                {
                    _lowPowerText.gameObject.SetActive(_lowPowerShown);
                }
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

        /// <summary>The credit text the panel shows for a balance. Plain digits: see
        /// <see cref="CreditsPrefix"/> for why there is no separator.</summary>
        private static string FormatCredits(int credits) =>
            CreditsPrefix + credits.ToString();

        /// <summary>The power text the panel shows for a produced/consumed pair.
        /// Every operand is a string already — an interpolated or overloaded form
        /// would box the ints.</summary>
        private static string FormatPower(int produced, int consumed) =>
            PowerIconGlyph + " " + produced.ToString() + PowerRatioSeparator + consumed.ToString();

        private Text CreateText(
            string name,
            RectTransform parent,
            Vector2 positionPx,
            Vector2 sizePx,
            int fontSize,
            string text)
        {
            var textObject = new GameObject(name, typeof(RectTransform));
            textObject.transform.SetParent(parent, false);
            textObject.layer = parent.gameObject.layer;

            var component = textObject.AddComponent<Text>();
            component.fontSize = fontSize;
            component.color = Color.white;
            component.font = PermanentHudPresenter.ResolveFont(font);
            component.text = text;
            component.raycastTarget = false;

            var rect = textObject.transform as RectTransform;
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = positionPx;
            rect.sizeDelta = sizePx;
            rect.localScale = Vector3.one;
            return component;
        }
    }
}
