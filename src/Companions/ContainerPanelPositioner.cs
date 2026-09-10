using System.Globalization;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace LostScrollsII.Companions
{
    // Owns the on-screen position of the shared chest/storage panel
    // (InventoryGui.m_container) — the panel every container uses, vanilla chests
    // and the companion pack alike.
    //
    // Two things live here:
    //   * a DEFAULT offset — the panel sits two inventory rows below its vanilla
    //     spot, so a mod-grown player inventory (extra rows extend downward) can't
    //     end up hidden behind it;
    //   * DRAG-TO-MOVE — grab any empty part of the panel with the left mouse
    //     button and drop it wherever you like. The position is written back to
    //     the config (Interface/ContainerPanelOffset), so it survives a relog.
    //
    // This replaces the old "measure the player inventory height and shift by the
    // extra rows" fix, which inferred what other slot mods (ComfyQuickSlots etc.)
    // had done. Nothing is inferred now: the panel goes where the config says, and
    // the player can move it.
    //
    // The one mod we still detect is BiomeLords, which ships the same feature for
    // the same panel. When it's loaded we disable ourselves entirely — no default
    // offset, no drag surface — and leave the panel to it.
    //
    // Vanilla-assets-only: the drag surface is a bare transparent uGUI Image, no
    // authored art.
    public class ContainerPanelPositioner : MonoBehaviour
    {
        // How far below the vanilla position the panel sits by default, in player
        // inventory rows. Two rows clears the extra row(s) slot mods add and then
        // some.
        private const float DefaultRowsBelow = 2f;
        // Fallback row height if the player grid isn't readable (vanilla spacing).
        private const float FallbackRowHeight = 68f;
        // Keep at least this many pixels of the panel on screen, so it can never be
        // dragged somewhere it can't be grabbed back from.
        private const float ScreenMargin = 48f;

        private const string AutoValue = "auto";

        private RectTransform _panel;      // the m_container we're tracking
        private Vector2 _basePos;          // its vanilla anchoredPosition
        private Vector2 _offset;           // current offset from _basePos, canvas units
        private bool _applied;             // we've moved the panel and owe a restore
        private bool _dragging;
        private string _lastConfigValue;   // so external config edits are picked up
        private bool _parseWarned;
        private bool _clampLogged;
        private Vector2 _dragStartOffset;   // offset when the grab began
        private Vector2 _dragStartLocal;    // cursor in parent-local units at grab
        private Vector2 _dragStartPointer;  // cursor in screen px at grab (fallback)
        private bool _dragPointerValid;

        private ContainerDragSurface _surface;

        // BiomeLords repositions this exact panel (its "move chest UI" setting) and
        // now offers the same drag-to-move we do, so the two would fight. Detected
        // once — the plugin set is fixed for the session. (-1 unknown, 0 absent,
        // 1 present.)
        private static int _biomeLords = -1;
        public static bool BiomeLordsLoaded()
        {
            if (_biomeLords < 0)
            {
                _biomeLords = 0;
                foreach (var kv in BepInEx.Bootstrap.Chainloader.PluginInfos)
                {
                    var key = kv.Key ?? string.Empty;
                    var name = kv.Value?.Metadata?.Name ?? string.Empty;
                    if (key.IndexOf("biomelord", System.StringComparison.OrdinalIgnoreCase) >= 0
                        || name.IndexOf("biomelord", System.StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _biomeLords = 1;
                        break;
                    }
                }
            }
            return _biomeLords == 1;
        }

        // Whether we manage the panel at all. Off when the player disabled it, or
        // when BiomeLords is present. Logged once so a reported conflict can be
        // read straight out of the BepInEx log.
        private static bool _decisionLogged;
        public static bool Enabled
        {
            get
            {
                bool cfgOn = Plugin.MoveContainerPanel == null || Plugin.MoveContainerPanel.Value;
                bool biome = BiomeLordsLoaded();
                bool on = cfgOn && !biome;
                if (!_decisionLogged)
                {
                    _decisionLogged = true;
                    Plugin.Log.LogInfo($"[inventory] container-panel positioning: {(on ? "ON" : "OFF")} " +
                        $"(config={cfgOn}, BiomeLords={biome}). BiomeLords ⇒ we leave the chest UI position to it.");
                }
                return on;
            }
        }

        private void Update()
        {
            if (!Enabled) { Release(); return; }

            var gui = InventoryGui.instance;
            var container = gui != null ? gui.m_container : null;
            // Only while a container is actually open — the panel is deactivated
            // otherwise, and its position means nothing.
            if (container == null || !container.gameObject.activeInHierarchy) return;

            Track(container);
            EnsureSurface();
            SyncFromConfig(gui);
            if (!_dragging) Apply();
        }

        // A new InventoryGui (world load) means a new panel object: capture its
        // untouched position as our baseline before we move anything.
        private void Track(RectTransform container)
        {
            if (_panel == container) return;
            _panel = container;
            _basePos = container.anchoredPosition;
            _applied = false;
            _dragging = false;
            _surface = null;
            _lastConfigValue = null;
        }

        private void SyncFromConfig(InventoryGui gui)
        {
            string raw = Plugin.ContainerPanelOffset != null ? Plugin.ContainerPanelOffset.Value : AutoValue;
            if (raw == _lastConfigValue) return;
            _lastConfigValue = raw;
            _offset = ParseOffset(raw, gui);
            // A value from another resolution (or a hand-edited one) can be off
            // screen. Correct it once, here, rather than every frame in Apply().
            _panel.anchoredPosition = _basePos + _offset;
            ClampToScreen();
        }

        private Vector2 ParseOffset(string raw, InventoryGui gui)
        {
            raw = (raw ?? string.Empty).Trim();
            if (raw.Length == 0 || raw.Equals(AutoValue, System.StringComparison.OrdinalIgnoreCase))
                return DefaultOffset(gui);

            var parts = raw.Split(new[] { ',', ';', ' ' }, System.StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2
                && float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x)
                && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
                return new Vector2(x, y);

            if (!_parseWarned)
            {
                _parseWarned = true;
                Plugin.Log.LogWarning($"[inventory] ContainerPanelOffset '{raw}' isn't 'auto' or 'x,y' — using the default position.");
            }
            return DefaultOffset(gui);
        }

        // Two inventory rows below the vanilla spot (-y is downward in anchored
        // space). Measured off the live grid so it tracks the game's own spacing.
        private static Vector2 DefaultOffset(InventoryGui gui)
        {
            float row = gui != null && gui.m_playerGrid != null && gui.m_playerGrid.m_elementSpace > 0f
                ? gui.m_playerGrid.m_elementSpace
                : FallbackRowHeight;
            return new Vector2(0f, -DefaultRowsBelow * row);
        }

        private void Apply()
        {
            if (_panel == null) return;
            _panel.anchoredPosition = _basePos + _offset;
            _applied = true;
        }

        // The canvas the panel lives under, and the camera to resolve screen points
        // against. Overlay canvases take a null camera; every other render mode needs
        // the canvas's own. Getting this wrong is what made the panel un-draggable.
        private Canvas Canvas()
        {
            return _panel != null ? _panel.GetComponentInParent<Canvas>() : null;
        }

        private Camera UiCamera()
        {
            var canvas = Canvas();
            if (canvas == null) return null;
            return canvas.renderMode == RenderMode.ScreenSpaceOverlay ? null : canvas.worldCamera;
        }

        // The panel's rectangle in SCREEN PIXELS.
        //
        // The old code read RectTransform.GetWorldCorners() and used the numbers as
        // pixels directly, on the assumption that the panel hangs off a Screen Space
        // Overlay canvas — the one render mode where world space happens to equal
        // screen space. Under any other mode those are small world units (single
        // digits), so every corner tested as "off the bottom of the screen" and the
        // clamp shoved the panel upward on every frame and every drag event. That is
        // the whole bug: it was not that the lower half was forbidden, it was that
        // the panel was being pushed up faster than it could be dragged down.
        //
        // WorldToScreenPoint with the right camera is correct for all render modes,
        // so no assumption is left to be wrong.
        private bool TryGetScreenRect(out Rect rect)
        {
            rect = default;
            if (_panel == null) return false;

            var cam = UiCamera();
            var corners = new Vector3[4];
            _panel.GetWorldCorners(corners);

            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = new Vector2(float.MinValue, float.MinValue);
            for (int i = 0; i < 4; i++)
            {
                var sp = RectTransformUtility.WorldToScreenPoint(cam, corners[i]);
                if (float.IsNaN(sp.x) || float.IsNaN(sp.y)
                    || float.IsInfinity(sp.x) || float.IsInfinity(sp.y)) return false;
                min = Vector2.Min(min, sp);
                max = Vector2.Max(max, sp);
            }

            var size = max - min;
            // A degenerate rect means we are measuring something we don't understand.
            // Refuse to clamp rather than shove the panel somewhere on bad numbers.
            if (size.x < 1f || size.y < 1f) return false;

            rect = new Rect(min, size);
            return true;
        }

        // Where a screen point lands in the panel's parent, in anchoredPosition units.
        private bool TryScreenPointToLocal(Vector2 screenPos, Camera pressCamera, out Vector2 local)
        {
            local = Vector2.zero;
            var parent = _panel != null ? _panel.parent as RectTransform : null;
            if (parent == null) return false;
            var cam = pressCamera != null ? pressCamera : UiCamera();
            return RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, screenPos, cam, out local);
        }

        // Convert a screen-pixel delta into the panel's own anchoredPosition units,
        // by asking the parent rect where two screen points land. Exact under every
        // render mode and canvas scale — no scaleFactor arithmetic to get wrong.
        private bool TryScreenDeltaToLocal(Vector2 screenDelta, out Vector2 local)
        {
            local = Vector2.zero;
            var parent = _panel != null ? _panel.parent as RectTransform : null;
            if (parent == null) return false;

            var cam = UiCamera();
            var origin = new Vector2(Screen.width, Screen.height) * 0.5f;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, origin, cam, out var a)) return false;
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(parent, origin + screenDelta, cam, out var b)) return false;

            local = b - a;
            return true;
        }

        // Nudge the panel back only if it is genuinely off screen.
        //
        // This runs when the offset changes (config load / edit) and once when a drag
        // ENDS — never per-frame and never mid-drag. While the pointer is down the
        // player is in charge; a clamp that argues with every drag event cannot be
        // out-dragged, which is exactly how a wrong measurement became "the panel is
        // stuck in the top half".
        private void ClampToScreen()
        {
            if (_panel == null) return;
            if (!TryGetScreenRect(out var r)) return;

            // Keep this much of the panel reachable on each axis — but never demand
            // more than the panel actually measures, or a small panel can't settle.
            float needX = Mathf.Min(ScreenMargin, r.width);
            float needY = Mathf.Min(ScreenMargin, r.height);

            float dx = 0f, dy = 0f;
            if (r.xMax < needX) dx = needX - r.xMax;
            else if (r.xMin > Screen.width - needX) dx = Screen.width - needX - r.xMin;
            if (r.yMax < needY) dy = needY - r.yMax;
            else if (r.yMin > Screen.height - needY) dy = Screen.height - needY - r.yMin;
            if (dx == 0f && dy == 0f) return;

            if (!TryScreenDeltaToLocal(new Vector2(dx, dy), out var push)) return;
            _offset += push;
            _panel.anchoredPosition = _basePos + _offset;

            if (!_clampLogged)
            {
                _clampLogged = true;
                var canvas = Canvas();
                Plugin.Log.LogInfo($"[inventory] container panel pulled back on screen: " +
                    $"rect={r} screen={Screen.width}x{Screen.height} " +
                    $"canvas={(canvas != null ? canvas.renderMode.ToString() : "none")} push={dx},{dy}");
            }
        }

        // Put the panel back where the game had it (feature turned off mid-session,
        // or BiomeLords-style hand-off).
        private void Release()
        {
            if (_panel != null && _applied)
            {
                _panel.anchoredPosition = _basePos;
                _applied = false;
            }
            if (_surface != null) Destroy(_surface.gameObject);
            _surface = null;
            _dragging = false;
        }

        // ---- drag surface ------------------------------------------------------

        // A transparent Image stretched over the whole panel, inserted as the FIRST
        // child so every real widget (item slots, Take All, the companion pack's
        // name field) sits in front of it and keeps its own clicks. What's left for
        // us is the panel's empty background — the grab area.
        private void EnsureSurface()
        {
            if (_surface != null) return;
            if (_panel == null) return;

            var go = new GameObject("LSII_ContainerDragSurface", typeof(RectTransform));
            var rt = (RectTransform)go.transform;
            rt.SetParent(_panel, false);
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            var img = go.AddComponent<Image>();
            img.color = Color.clear;      // invisible, but still a raycast target
            img.raycastTarget = true;

            rt.SetAsFirstSibling();

            _surface = go.AddComponent<ContainerDragSurface>();
            _surface.Bind(this, img);
        }

        // ---- called by the drag surface ---------------------------------------

        // Drag tracks the POINTER rather than accumulating deltas: we remember where
        // the panel and the cursor were when the grab started, and each move sets the
        // panel to start + (cursor now - cursor then), resolved through the parent
        // rect. Accumulated deltas drift when the clamp (or anything else) adjusts the
        // offset underneath them; an absolute anchor cannot.
        internal void BeginDrag(Vector2 screenPos, Camera pressCamera)
        {
            if (_panel == null) return;
            _dragging = true;
            _dragStartOffset = _offset;
            _dragStartPointer = screenPos;
            _dragPointerValid = TryScreenPointToLocal(screenPos, pressCamera, out _dragStartLocal);
        }

        internal void DragTo(Vector2 screenPos, Camera pressCamera)
        {
            if (_panel == null || !_dragging) return;

            if (_dragPointerValid && TryScreenPointToLocal(screenPos, pressCamera, out var now))
                _offset = _dragStartOffset + (now - _dragStartLocal);
            else if (TryScreenDeltaToLocal(screenPos - _dragStartPointer, out var moved))
                _offset = _dragStartOffset + moved;      // fallback: same maths, via a delta
            else
                return;

            // NO clamp here. The player is holding the panel — let them put it where
            // they want and tidy up once, on release.
            _panel.anchoredPosition = _basePos + _offset;
            _applied = true;
        }

        internal void EndDrag()
        {
            _dragging = false;
            ClampToScreen();          // the one place a drag gets corrected
            if (Plugin.ContainerPanelOffset == null) return;
            string value = string.Format(CultureInfo.InvariantCulture, "{0:0.##},{1:0.##}", _offset.x, _offset.y);
            _lastConfigValue = value;                    // our own write, don't re-parse it
            Plugin.ContainerPanelOffset.Value = value;   // BepInEx persists this for us
        }
    }

    // Pointer plumbing for the grab area. Kept separate so the positioner stays a
    // plain plugin-lifetime component while this one lives and dies with the panel.
    public class ContainerDragSurface : MonoBehaviour,
        IBeginDragHandler, IDragHandler, IEndDragHandler, IPointerEnterHandler, IPointerExitHandler
    {
        // Faint wash while the cursor is over grabbable space — the only hint that
        // the panel can be moved.
        private static readonly Color Hover = new Color(1f, 1f, 1f, 0.05f);

        private ContainerPanelPositioner _owner;
        private Image _image;

        internal void Bind(ContainerPanelPositioner owner, Image image)
        {
            _owner = owner;
            _image = image;
        }

        public void OnBeginDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            _owner?.BeginDrag(eventData.position, eventData.pressEventCamera);
        }

        public void OnDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            _owner?.DragTo(eventData.position, eventData.pressEventCamera);
        }

        public void OnEndDrag(PointerEventData eventData)
        {
            if (eventData.button != PointerEventData.InputButton.Left) return;
            _owner?.EndDrag();
        }

        public void OnPointerEnter(PointerEventData eventData)
        {
            if (_image != null) _image.color = Hover;
        }

        public void OnPointerExit(PointerEventData eventData)
        {
            if (_image != null) _image.color = Color.clear;
        }
    }
}
