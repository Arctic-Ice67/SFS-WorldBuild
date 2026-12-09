using System;
using System.Collections.Generic;
using System.Linq;
using SFS;
using SFS.Builds;
using SFS.Career;
using SFS.Input;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.UI;
using SFS.UI.ModGUI;
using TMPro;
using UITools;
using UnityEngine;
using UnityEngine.UI;
using ModButton = SFS.UI.ModGUI.Button;
using ModBox = SFS.UI.ModGUI.Box;
using ModLabel = SFS.UI.ModGUI.Label;

namespace WorldBuildMod
{
    /// <summary>
    /// Native SFS UGUI + UITools UI matching the exact reference layout:
    /// - Idle: sleek top-left "Build" button directly below native "Map" button.
    /// - Build Mode: "Build" button hides; left column appears with:
    ///   1) Top dark rounded ≡ menu button (categories + blueprints + transform tools)
    ///   2) Slim sky-blue rounded vertical Parts Bar with transparent PartIconCreator icons
    ///   3) Bottom dark rounded Grid-Align/Camera icon button
    ///   4) Bottom-most dark rounded ✕ close button (commits & triggers circular shrink back into ✕)
    /// </summary>
    internal sealed class WorldBuildUI
    {
        public sealed class CategoryEntry
        {
            public PickCategory Tag;
            public string DisplayName;
            public List<VariantRef> Variants = new List<VariantRef>();
        }

        private sealed class CachedIcon
        {
            public RenderTexture Texture;
            public Vector2 Size;
            public string DisplayName;
        }

        private sealed class PartCellVisual
        {
            public VariantRef Variant;
            public ModButton Button;
            public RectTransform Rect;
            public RawImage IconImage;
            public bool IconApplied;
            public float Height;
        }

        private const float StripWidth = 96f;
        private const float IconBtnHeight = 46f;
        private const float StripGap = 8f;
        private const float BottomMargin = 12f;
        private const float MenuPopupWidth = 216f;

        private static readonly Color SkyBlueBarColor = new Color(0.49f, 0.67f, 0.89f, 0.90f);
        private static readonly Color DangerBarColor = new Color(0.76f, 0.24f, 0.24f, 0.92f);

        private readonly List<CategoryEntry> _categories = new List<CategoryEntry>();
        private readonly Dictionary<VariantRef, CachedIcon> _iconCache = new Dictionary<VariantRef, CachedIcon>();
        private readonly List<PartCellVisual> _activeCells = new List<PartCellVisual>();
        private readonly List<ModButton> _categoryButtons = new List<ModButton>();

        private bool _catalogBuilt;
        private int _selectedCategoryIndex;
        private bool _menuOpen;

        // Native UGUI hierarchy
        private GameObject _uiHolder;
        private RectTransform _holderRect;
        private Canvas _canvas;
        private Camera _canvasCamera;

        private ModButton _buildButton;
        private GameObject _buildColumnObj;
        private RectTransform _buildColumnRect;

        private ModButton _hamburgerBtn;
        private RawImage _hamburgerIconImg;
        private Image _partsBarBgImage;
        private RectTransform _partsBarRect;
        private RectTransform _scrollViewportRect;
        private RectTransform _scrollContentRect;
        private float _scrollY;
        private float _scrollContentHeight;
        private bool _barDangerVisual;

        private ModButton _alignBtn;
        private ModButton _closeBtn;

        private ModBox _menuPopupBox;
        private ModBox _tooltipBox;
        private ModLabel _tooltipLabel;

        // Procedural crisp icons & 9-sliced rounded bar sprite
        private Sprite _roundedBarSprite;
        private Texture2D _roundedBarTex;
        private Texture2D _texHamburger;
        private Texture2D _texAlign;
        private Texture2D _texClose;

        // Anchor coordinates in _holderRect space (top-left origin)
        private float _anchorLeftX = 12f;
        private float _buildTopOffset = 66f;
        private float _buildBtnW = 92f;
        private float _buildBtnH = 38f;

        public bool IsPointerOverUI { get; private set; }
        public bool IsPointerOverPartsBar { get; private set; }
        public VariantRef PendingSpawnVariant { get; private set; }
        public bool PendingSpawnIsClickPick { get; private set; }
        public bool PendingEnterBuild { get; private set; }
        public bool PendingCloseBuild { get; private set; }
        public bool PendingCycleAlign { get; private set; }
        public float PendingRotateDeg { get; private set; }
        public int PendingFlipAxis { get; private set; }
        public bool PendingOpenBlueprints { get; private set; }
        public bool PendingClearAll { get; private set; }

        public void ResetFrameActions()
        {
            PendingSpawnVariant = null;
            PendingSpawnIsClickPick = false;
            PendingEnterBuild = false;
            PendingCloseBuild = false;
            PendingCycleAlign = false;
            PendingRotateDeg = 0f;
            PendingFlipAxis = 0;
            PendingOpenBlueprints = false;
            PendingClearAll = false;
        }

        public Vector2 GetBuildButtonScreenPos()
        {
            if (_buildButton != null && _buildButton.rectTransform != null)
                return GetRectScreenCenter(_buildButton.rectTransform);
            return new Vector2(40f, Screen.height - 60f);
        }

        public Vector2 GetCloseButtonScreenPos()
        {
            if (_closeBtn != null && _closeBtn.rectTransform != null)
                return GetRectScreenCenter(_closeBtn.rectTransform);
            return new Vector2(36f, 30f);
        }

        private Vector2 GetRectScreenCenter(RectTransform rt)
        {
            Vector3[] corners = new Vector3[4];
            rt.GetWorldCorners(corners);
            Vector3 mid = (corners[0] + corners[2]) * 0.5f;
            return RectTransformUtility.WorldToScreenPoint(_canvasCamera, mid);
        }

        public void Sync(bool worldReady, bool buildModeActive, bool gridShrinking, WorldBuildSession session, WorldGridOverlay grid)
        {
            if (!worldReady)
            {
                if (_uiHolder != null && _uiHolder.activeSelf)
                    _uiHolder.SetActive(false);
                IsPointerOverUI = false;
                IsPointerOverPartsBar = false;
                return;
            }

            if (_uiHolder == null)
            {
                CreateNativeUI();
                if (_uiHolder == null) return;
            }

            if (!_uiHolder.activeSelf)
                _uiHolder.SetActive(true);

            // Show Build button ONLY when not in Build Mode and not shrinking
            bool showBuildBtn = !buildModeActive && !gridShrinking;
            if (_buildButton != null && _buildButton.Active != showBuildBtn)
                _buildButton.Active = showBuildBtn;

            // Show left build column ONLY while in Build Mode
            if (_buildColumnObj != null && _buildColumnObj.activeSelf != buildModeActive)
            {
                _buildColumnObj.SetActive(buildModeActive);
                if (!buildModeActive)
                {
                    SetMenuOpen(false);
                    HideTooltip();
                }
            }

            if (buildModeActive)
            {
                if (!_catalogBuilt)
                {
                    BuildCatalog();
                    RebuildMenuPopup();
                    RebuildPartCellsForCurrentCategory();
                }

                GenerateMissingIconsStep();
            }

            UpdatePointerAndHover(buildModeActive, session);
        }

        private void CreateNativeUI()
        {
            _uiHolder = Builder.CreateHolder(Builder.SceneToAttach.CurrentScene, "WorldBuild_NativeUI");
            if (_uiHolder == null || _uiHolder.transform.parent == null)
            {
                if (_uiHolder != null) UnityEngine.Object.Destroy(_uiHolder);
                _uiHolder = null;
                return;
            }

            Canvas parentCanvas = _uiHolder.GetComponentInParent<Canvas>();
            if (parentCanvas == null && _uiHolder.transform.parent != null)
            {
                Canvas[] childCanvases = _uiHolder.transform.parent.GetComponentsInChildren<Canvas>(false);
                for (int i = 0; i < childCanvases.Length; i++)
                {
                    if (childCanvases[i].isRootCanvas)
                    {
                        parentCanvas = childCanvases[i];
                        _uiHolder.transform.SetParent(parentCanvas.transform, false);
                        break;
                    }
                }
            }

            _holderRect = _uiHolder.GetComponent<RectTransform>();
            if (_holderRect == null) _holderRect = _uiHolder.AddComponent<RectTransform>();
            _holderRect.anchorMin = Vector2.zero;
            _holderRect.anchorMax = Vector2.one;
            _holderRect.pivot = new Vector2(0.5f, 0.5f);
            _holderRect.offsetMin = Vector2.zero;
            _holderRect.offsetMax = Vector2.zero;

            Canvas.ForceUpdateCanvases();

            _canvas = parentCanvas != null ? parentCanvas : _uiHolder.GetComponentInParent<Canvas>();
            _canvasCamera = (_canvas != null && _canvas.renderMode != RenderMode.ScreenSpaceOverlay) ? _canvas.worldCamera : null;

            DetectMapButtonAlignment();
            EnsureProceduralAssets();

            // 1. Top-left "Build" button (visible when Build Mode is OFF, disappears when Build Mode opens)
            _buildButton = Builder.CreateButton(
                _uiHolder.transform,
                Mathf.RoundToInt(_buildBtnW),
                Mathf.RoundToInt(_buildBtnH),
                0,
                0,
                () => PendingEnterBuild = true,
                "Build");
            AnchorTopLeft(_buildButton.rectTransform, _anchorLeftX, -_buildTopOffset, _buildBtnW, _buildBtnH);
            StyleCompactButtonText(_buildButton, 20f);

            // 2. Left Build Column Container (replaces Build button from top-left down to bottom-left ✕)
            _buildColumnObj = new GameObject("WorldBuild_LeftColumn", typeof(RectTransform));
            _buildColumnObj.transform.SetParent(_uiHolder.transform, false);
            _buildColumnRect = _buildColumnObj.GetComponent<RectTransform>();
            _buildColumnRect.anchorMin = new Vector2(0f, 0f);
            _buildColumnRect.anchorMax = new Vector2(0f, 1f);
            _buildColumnRect.pivot = new Vector2(0f, 1f);
            _buildColumnRect.offsetMin = new Vector2(_anchorLeftX, BottomMargin);
            _buildColumnRect.offsetMax = new Vector2(_anchorLeftX + StripWidth, -_buildTopOffset);

            // 2a. Top dark rounded ≡ Hamburger Menu button
            _hamburgerBtn = Builder.CreateButton(
                _buildColumnObj.transform,
                Mathf.RoundToInt(StripWidth),
                Mathf.RoundToInt(IconBtnHeight),
                0,
                0,
                () => SetMenuOpen(!_menuOpen),
                "");
            AnchorTopCenter(_hamburgerBtn.rectTransform, 0f, StripWidth, IconBtnHeight);
            _hamburgerIconImg = AddButtonIcon(_hamburgerBtn, _texHamburger, 22f, 10f);

            // 2b. Slim Sky-Blue Rounded Vertical Parts Bar (exact match to screenshot 1!)
            float bottomButtonsTotalH = IconBtnHeight * 2f + StripGap * 2f;
            float topBarOffset = IconBtnHeight + StripGap;

            GameObject barObj = new GameObject("PartsSkyBlueBar", typeof(RectTransform), typeof(Image));
            barObj.transform.SetParent(_buildColumnObj.transform, false);
            _partsBarRect = barObj.GetComponent<RectTransform>();
            _partsBarRect.anchorMin = new Vector2(0f, 0f);
            _partsBarRect.anchorMax = new Vector2(1f, 1f);
            _partsBarRect.pivot = new Vector2(0.5f, 0.5f);
            _partsBarRect.offsetMin = new Vector2(0f, bottomButtonsTotalH);
            _partsBarRect.offsetMax = new Vector2(0f, -topBarOffset);

            _partsBarBgImage = barObj.GetComponent<Image>();
            _partsBarBgImage.sprite = _roundedBarSprite;
            _partsBarBgImage.type = Image.Type.Sliced;
            _partsBarBgImage.color = SkyBlueBarColor;

            // Scroll viewport inside sky-blue bar (RectMask2D + SFS InputMask2D)
            GameObject viewportObj = new GameObject("PartsScrollViewport", typeof(RectTransform), typeof(RectMask2D), typeof(InputMask2D));
            viewportObj.transform.SetParent(barObj.transform, false);
            _scrollViewportRect = viewportObj.GetComponent<RectTransform>();
            _scrollViewportRect.anchorMin = Vector2.zero;
            _scrollViewportRect.anchorMax = Vector2.one;
            _scrollViewportRect.pivot = new Vector2(0.5f, 1f);
            _scrollViewportRect.offsetMin = new Vector2(2f, 6f);
            _scrollViewportRect.offsetMax = new Vector2(-2f, -6f);

            // Invisible SFS.UI.Button so wheel scroll works over gaps between icons
            GameObject bgScrollObj = new GameObject("ScrollWheelCatcher", typeof(RectTransform), typeof(Image), typeof(SFS.UI.Button));
            bgScrollObj.transform.SetParent(viewportObj.transform, false);
            RectTransform bgScrollRt = bgScrollObj.GetComponent<RectTransform>();
            bgScrollRt.anchorMin = Vector2.zero;
            bgScrollRt.anchorMax = Vector2.one;
            bgScrollRt.offsetMin = Vector2.zero;
            bgScrollRt.offsetMax = Vector2.zero;
            bgScrollObj.GetComponent<Image>().color = new Color(0f, 0f, 0f, 0f);
            SFS.UI.Button bgScrollBtn = bgScrollObj.GetComponent<SFS.UI.Button>();
            bgScrollBtn.noClickSound = true;
            bgScrollBtn.onScroll += ScrollPartsList;

            // Scroll content container
            GameObject contentObj = new GameObject("PartsScrollContent", typeof(RectTransform));
            contentObj.transform.SetParent(viewportObj.transform, false);
            _scrollContentRect = contentObj.GetComponent<RectTransform>();
            _scrollContentRect.anchorMin = new Vector2(0f, 1f);
            _scrollContentRect.anchorMax = new Vector2(1f, 1f);
            _scrollContentRect.pivot = new Vector2(0.5f, 1f);
            _scrollContentRect.anchoredPosition = Vector2.zero;
            _scrollContentRect.sizeDelta = new Vector2(0f, 200f);

            // 2c. Bottom-left icon button above ✕: Grid Alignment / Camera Reference toggle
            _alignBtn = Builder.CreateButton(
                _buildColumnObj.transform,
                Mathf.RoundToInt(StripWidth),
                Mathf.RoundToInt(IconBtnHeight),
                0,
                0,
                () => PendingCycleAlign = true,
                "");
            AnchorBottomCenter(_alignBtn.rectTransform, IconBtnHeight + StripGap, StripWidth, IconBtnHeight);
            AddButtonIcon(_alignBtn, _texAlign, 24f, 9f);

            // 2d. Bottom-most dark rounded ✕ Close button (commits & shrinks circular grid back into ✕)
            _closeBtn = Builder.CreateButton(
                _buildColumnObj.transform,
                Mathf.RoundToInt(StripWidth),
                Mathf.RoundToInt(IconBtnHeight),
                0,
                0,
                () => PendingCloseBuild = true,
                "");
            AnchorBottomCenter(_closeBtn.rectTransform, 0f, StripWidth, IconBtnHeight);
            AddButtonIcon(_closeBtn, _texClose, 28f, 9f);

            // 3. Hamburger Popout Menu (Categories + Blueprints + Quick Transform Tools)
            _menuPopupBox = Builder.CreateBox(_uiHolder.transform, Mathf.RoundToInt(MenuPopupWidth), 320, 0, 0, 0.80f);
            AnchorTopLeft(_menuPopupBox.rectTransform, _anchorLeftX + StripWidth + 8f, -_buildTopOffset, MenuPopupWidth, 320f);
            _menuPopupBox.Active = false;

            // 4. Hover Part Name Tooltip
            _tooltipBox = Builder.CreateBox(_uiHolder.transform, 180, 32, 0, 0, 0.78f);
            AnchorTopLeft(_tooltipBox.rectTransform, _anchorLeftX + StripWidth + 10f, -_buildTopOffset, 180f, 32f);
            _tooltipLabel = Builder.CreateLabel(_tooltipBox.gameObject.transform, 170, 28, 0, 0, "");
            _tooltipLabel.rectTransform.anchorMin = Vector2.zero;
            _tooltipLabel.rectTransform.anchorMax = Vector2.one;
            _tooltipLabel.rectTransform.offsetMin = new Vector2(8f, 2f);
            _tooltipLabel.rectTransform.offsetMax = new Vector2(-8f, -2f);
            _tooltipLabel.FontSize = 15;
            _tooltipLabel.TextAlignment = TextAlignmentOptions.MidlineLeft;
            _tooltipBox.Active = false;

            _buildColumnObj.SetActive(false);
            Log.Info($"Created v1.2 native UI (left={_anchorLeftX:0.0}, top={_buildTopOffset:0.0})");
        }

        private void RebuildMenuPopup()
        {
            if (_menuPopupBox == null) return;

            for (int i = 0; i < _categoryButtons.Count; i++)
            {
                if (_categoryButtons[i] != null && _categoryButtons[i].gameObject != null)
                    UnityEngine.Object.Destroy(_categoryButtons[i].gameObject);
            }
            _categoryButtons.Clear();

            float itemH = 36f;
            float gap = 5f;
            float pad = 10f;
            float innerW = MenuPopupWidth - pad * 2f;
            float halfW = (innerW - gap) * 0.5f;
            float y = pad;

            // Part Categories
            for (int i = 0; i < _categories.Count; i++)
            {
                int idx = i;
                CategoryEntry cat = _categories[i];
                ModButton btn = Builder.CreateButton(
                    _menuPopupBox.gameObject.transform,
                    Mathf.RoundToInt(innerW),
                    Mathf.RoundToInt(itemH),
                    0,
                    0,
                    () => SelectCategory(idx),
                    cat.DisplayName);
                AnchorTopCenter(btn.rectTransform, -y, innerW, itemH);
                StyleCompactButtonText(btn, 17f);
                btn.SetSelected(i == _selectedCategoryIndex);
                _categoryButtons.Add(btn);
                y += itemH + gap;
            }

            y += 6f;

            // Blueprints menu shortcut
            ModButton bpBtn = Builder.CreateButton(
                _menuPopupBox.gameObject.transform,
                Mathf.RoundToInt(innerW),
                Mathf.RoundToInt(itemH),
                0,
                0,
                () => { SetMenuOpen(false); PendingOpenBlueprints = true; },
                "Blueprints...");
            AnchorTopCenter(bpBtn.rectTransform, -y, innerW, itemH);
            StyleCompactButtonText(bpBtn, 17f);
            _categoryButtons.Add(bpBtn);
            y += itemH + gap;

            // Rotate CCW / CW (pure ASCII so SFS TMP font renders crisply without missing glyphs!)
            ModButton rotL = Builder.CreateButton(_menuPopupBox.gameObject.transform, Mathf.RoundToInt(halfW), Mathf.RoundToInt(itemH), 0, 0, () => PendingRotateDeg = 90f, "Rot L (Q)");
            AnchorTopLeft(rotL.rectTransform, pad, -y, halfW, itemH);
            StyleCompactButtonText(rotL, 15f);
            _categoryButtons.Add(rotL);

            ModButton rotR = Builder.CreateButton(_menuPopupBox.gameObject.transform, Mathf.RoundToInt(halfW), Mathf.RoundToInt(itemH), 0, 0, () => PendingRotateDeg = -90f, "Rot R (E)");
            AnchorTopLeft(rotR.rectTransform, pad + halfW + gap, -y, halfW, itemH);
            StyleCompactButtonText(rotR, 15f);
            _categoryButtons.Add(rotR);
            y += itemH + gap;

            // Flip X / Flip Y
            ModButton flipX = Builder.CreateButton(_menuPopupBox.gameObject.transform, Mathf.RoundToInt(halfW), Mathf.RoundToInt(itemH), 0, 0, () => PendingFlipAxis = 1, "Flip X (F)");
            AnchorTopLeft(flipX.rectTransform, pad, -y, halfW, itemH);
            StyleCompactButtonText(flipX, 15f);
            _categoryButtons.Add(flipX);

            ModButton flipY = Builder.CreateButton(_menuPopupBox.gameObject.transform, Mathf.RoundToInt(halfW), Mathf.RoundToInt(itemH), 0, 0, () => PendingFlipAxis = 2, "Flip Y (V)");
            AnchorTopLeft(flipY.rectTransform, pad + halfW + gap, -y, halfW, itemH);
            StyleCompactButtonText(flipY, 15f);
            _categoryButtons.Add(flipY);
            y += itemH + gap;

            // Clear All Staged Parts
            ModButton clrBtn = Builder.CreateButton(
                _menuPopupBox.gameObject.transform,
                Mathf.RoundToInt(innerW),
                Mathf.RoundToInt(itemH),
                0,
                0,
                () => { SetMenuOpen(false); PendingClearAll = true; },
                "Clear All");
            AnchorTopCenter(clrBtn.rectTransform, -y, innerW, itemH);
            StyleCompactButtonText(clrBtn, 16f);
            _categoryButtons.Add(clrBtn);
            y += itemH + pad + 8f;

            _menuPopupBox.Size = new Vector2(MenuPopupWidth, y);
        }

        private void SelectCategory(int index)
        {
            if (_categories.Count == 0) return;
            _selectedCategoryIndex = Mathf.Clamp(index, 0, _categories.Count - 1);
            SetMenuOpen(false);

            for (int i = 0; i < _categories.Count && i < _categoryButtons.Count; i++)
                _categoryButtons[i].SetSelected(i == _selectedCategoryIndex);

            RebuildPartCellsForCurrentCategory();
        }

        private void RebuildPartCellsForCurrentCategory()
        {
            for (int i = 0; i < _activeCells.Count; i++)
            {
                if (_activeCells[i].Button != null && _activeCells[i].Button.gameObject != null)
                    UnityEngine.Object.Destroy(_activeCells[i].Button.gameObject);
            }
            _activeCells.Clear();
            _scrollY = 0f;

            if (_categories.Count == 0 || _scrollContentRect == null) return;

            CategoryEntry cat = _categories[Mathf.Clamp(_selectedCategoryIndex, 0, _categories.Count - 1)];
            float cellW = StripWidth - 8f;
            float spacing = 6f;
            float y = 4f;

            for (int i = 0; i < cat.Variants.Count; i++)
            {
                VariantRef vr = cat.Variants[i];
                float cellH = EstimateCellHeight(vr, cellW);

                ModButton btn = Builder.CreateButton(
                    _scrollContentRect,
                    Mathf.RoundToInt(cellW),
                    Mathf.RoundToInt(cellH),
                    0,
                    0,
                    null,
                    "");
                AnchorTopCenter(btn.rectTransform, -y, cellW, cellH);

                // Completely clean transparent idle background so icons sit cleanly on the sky-blue strip
                StripCellChromeForSkyBar(btn);

                GameObject imgObj = new GameObject("PartIcon", typeof(RectTransform), typeof(RawImage));
                imgObj.transform.SetParent(btn.gameObject.transform, false);
                RectTransform imgRt = imgObj.GetComponent<RectTransform>();
                imgRt.anchorMin = Vector2.zero;
                imgRt.anchorMax = Vector2.one;
                imgRt.offsetMin = new Vector2(2f, 2f);
                imgRt.offsetMax = new Vector2(-2f, -2f);
                RawImage rawImg = imgObj.GetComponent<RawImage>();
                rawImg.raycastTarget = false;
                rawImg.color = new Color(1f, 1f, 1f, 0f);

                WirePartCellInput(btn, vr);

                var cell = new PartCellVisual
                {
                    Variant = vr,
                    Button = btn,
                    Rect = btn.rectTransform,
                    IconImage = rawImg,
                    IconApplied = false,
                    Height = cellH
                };
                TryApplyCachedIconToCell(cell);
                _activeCells.Add(cell);

                y += cellH + spacing;
            }

            _scrollContentHeight = y + 4f;
            _scrollContentRect.sizeDelta = new Vector2(0f, _scrollContentHeight);
            ApplyScrollPosition();
        }

        private void WirePartCellInput(ModButton modBtn, VariantRef variant)
        {
            ButtonPC bpc = modBtn.gameObject.GetComponent<ButtonPC>();
            if (bpc == null) return;
            bpc.noClickSound = true;

            Vector2 downPixel = Vector2.zero;
            int mode = -1; // -1 undecided, 0 drag part out, 1 scroll

            bpc.onDown += (OnInputStartData data) =>
            {
                mode = -1;
                downPixel = data.position.pixel;
                SetMenuOpen(false);
            };

            bpc.onHold += (OnInputStayData data) =>
            {
                if (mode == -1)
                {
                    Vector2 diff = data.position.pixel - downPixel;
                    if (diff.magnitude > 14f)
                    {
                        float maxScroll = GetMaxScrollY();
                        if (maxScroll > 1f && Mathf.Abs(diff.y) > Mathf.Abs(diff.x) * 2.2f && IsPointerOverPartsBar)
                        {
                            mode = 1;
                        }
                        else
                        {
                            mode = 0;
                            PendingSpawnVariant = variant;
                            PendingSpawnIsClickPick = false;
                        }
                    }
                }

                if (mode == 1)
                {
                    float scaleFactor = (_canvas != null && _canvas.scaleFactor > 0.01f) ? _canvas.scaleFactor : 1f;
                    _scrollY += data.delta.deltaPixel.y / scaleFactor;
                    ApplyScrollPosition();
                }
            };

            bpc.onUp += (OnInputEndData data) =>
            {
                if (mode == -1 && data.click)
                {
                    PendingSpawnVariant = variant;
                    PendingSpawnIsClickPick = true;
                }
                mode = -1;
            };

            bpc.onScroll += ScrollPartsList;
        }

        private void ScrollPartsList(float delta)
        {
            _scrollY -= delta * 64f;
            ApplyScrollPosition();
        }

        private float GetMaxScrollY()
        {
            if (_scrollViewportRect == null) return 0f;
            return Mathf.Max(0f, _scrollContentHeight - _scrollViewportRect.rect.height);
        }

        private void ApplyScrollPosition()
        {
            if (_scrollContentRect == null) return;
            _scrollY = Mathf.Clamp(_scrollY, 0f, GetMaxScrollY());
            _scrollContentRect.anchoredPosition = new Vector2(0f, _scrollY);
        }

        private void GenerateMissingIconsStep()
        {
            if (_categories.Count == 0 || PartIconCreator.main == null) return;

            CategoryEntry cat = _categories[Mathf.Clamp(_selectedCategoryIndex, 0, _categories.Count - 1)];
            int rendered = 0;
            bool anyUpdated = false;

            for (int i = 0; i < cat.Variants.Count && rendered < 6; i++)
            {
                VariantRef vr = cat.Variants[i];
                if (vr == null || _iconCache.ContainsKey(vr)) continue;
                RenderAndCacheIcon(vr);
                rendered++;
                anyUpdated = true;
            }

            if (anyUpdated)
                RelayoutCellsAfterIconsLoaded();
        }

        private void RelayoutCellsAfterIconsLoaded()
        {
            float cellW = StripWidth - 8f;
            float spacing = 6f;
            float y = 4f;

            for (int i = 0; i < _activeCells.Count; i++)
            {
                PartCellVisual cell = _activeCells[i];
                if (!cell.IconApplied)
                    TryApplyCachedIconToCell(cell);

                float newH = EstimateCellHeight(cell.Variant, cellW);
                cell.Height = newH;
                AnchorTopCenter(cell.Rect, -y, cellW, newH);
                y += newH + spacing;
            }

            _scrollContentHeight = y + 4f;
            if (_scrollContentRect != null)
            {
                _scrollContentRect.sizeDelta = new Vector2(0f, _scrollContentHeight);
                ApplyScrollPosition();
            }
        }

        private void TryApplyCachedIconToCell(PartCellVisual cell)
        {
            if (!_iconCache.TryGetValue(cell.Variant, out CachedIcon cached) || cached == null) return;
            cell.IconApplied = true;
            if (cached.Texture != null && cell.IconImage != null)
            {
                cell.IconImage.texture = cached.Texture;
                cell.IconImage.color = Color.white;
            }
        }

        private float EstimateCellHeight(VariantRef vr, float cellW)
        {
            if (vr != null && _iconCache.TryGetValue(vr, out CachedIcon cached) && cached.Size.x > 1f)
            {
                float aspect = Mathf.Clamp(cached.Size.y / cached.Size.x, 0.55f, 1.85f);
                return Mathf.Clamp(cellW * aspect, 46f, 148f);
            }
            return cellW * 0.85f;
        }

        private void UpdatePointerAndHover(bool buildModeActive, WorldBuildSession session)
        {
            Vector2 screenPos = Input.mousePosition;

            bool overBuild = _buildButton != null && _buildButton.Active &&
                RectTransformUtility.RectangleContainsScreenPoint(_buildButton.rectTransform, screenPos, _canvasCamera);
            bool overColumn = buildModeActive && _buildColumnRect != null && _buildColumnObj.activeSelf &&
                RectTransformUtility.RectangleContainsScreenPoint(_buildColumnRect, screenPos, _canvasCamera);
            bool overPartsBar = buildModeActive && _partsBarRect != null && _buildColumnObj.activeSelf &&
                RectTransformUtility.RectangleContainsScreenPoint(_partsBarRect, screenPos, _canvasCamera);
            bool overPopup = buildModeActive && _menuOpen && _menuPopupBox != null && _menuPopupBox.Active &&
                RectTransformUtility.RectangleContainsScreenPoint(_menuPopupBox.rectTransform, screenPos, _canvasCamera);

            IsPointerOverPartsBar = overPartsBar;
            IsPointerOverUI = overBuild || overColumn || overPopup;

            if (buildModeActive && _partsBarBgImage != null)
            {
                bool showDanger = session.HasHeldPart && overPartsBar;
                if (showDanger != _barDangerVisual)
                {
                    _barDangerVisual = showDanger;
                    _partsBarBgImage.color = showDanger ? DangerBarColor : SkyBlueBarColor;
                }
            }

            if (buildModeActive && overPartsBar && !session.HasHeldPart && !_menuOpen && _scrollViewportRect != null &&
                RectTransformUtility.RectangleContainsScreenPoint(_scrollViewportRect, screenPos, _canvasCamera))
            {
                PartCellVisual hovered = null;
                for (int i = 0; i < _activeCells.Count; i++)
                {
                    if (_activeCells[i].Rect != null &&
                        RectTransformUtility.RectangleContainsScreenPoint(_activeCells[i].Rect, screenPos, _canvasCamera))
                    {
                        hovered = _activeCells[i];
                        break;
                    }
                }

                if (hovered != null)
                {
                    string name = hovered.Variant != null && hovered.Variant.part != null ? hovered.Variant.part.name : "";
                    if (_iconCache.TryGetValue(hovered.Variant, out CachedIcon cached) && !string.IsNullOrEmpty(cached.DisplayName))
                        name = cached.DisplayName;
                    ShowTooltipNear(name, hovered.Rect);
                }
                else
                {
                    HideTooltip();
                }
            }
            else
            {
                HideTooltip();
            }
        }

        private void ShowTooltipNear(string text, RectTransform cellRect)
        {
            if (_tooltipBox == null || _tooltipLabel == null || string.IsNullOrEmpty(text)) return;

            _tooltipLabel.Text = text;
            float approxW = Mathf.Clamp(text.Length * 11f + 26f, 90f, 260f);

            Vector3[] corners = new Vector3[4];
            cellRect.GetWorldCorners(corners);
            Vector3 midWorld = (corners[1] + corners[0]) * 0.5f;
            Vector2 localMid = _holderRect.InverseTransformPoint(midWorld);
            float distFromTop = _holderRect.rect.yMax - localMid.y;

            AnchorTopLeft(_tooltipBox.rectTransform, _anchorLeftX + StripWidth + 10f, -(distFromTop - 16f), approxW, 32f);
            if (!_tooltipBox.Active) _tooltipBox.Active = true;
        }

        private void HideTooltip()
        {
            if (_tooltipBox != null && _tooltipBox.Active)
                _tooltipBox.Active = false;
        }

        public void SetMenuOpen(bool open)
        {
            _menuOpen = open;
            if (_menuPopupBox != null)
                _menuPopupBox.Active = open;
            if (_hamburgerBtn != null)
                _hamburgerBtn.SetSelected(open);
            if (_hamburgerIconImg != null)
                _hamburgerIconImg.color = open ? new Color(0.12f, 0.16f, 0.24f, 1f) : Color.white;
            if (open) HideTooltip();
        }

        private void DetectMapButtonAlignment()
        {
            try
            {
                if (_uiHolder == null || _uiHolder.transform.parent == null) return;
                Transform uiRoot = _uiHolder.transform.parent;
                ButtonPC[] allButtons = uiRoot.GetComponentsInChildren<ButtonPC>(includeInactive: false);

                RectTransform bestMapRt = null;
                float bestScore = float.MaxValue;
                Vector3[] corners = new Vector3[4];

                for (int i = 0; i < allButtons.Length; i++)
                {
                    ButtonPC b = allButtons[i];
                    if (b == null || b.transform.IsChildOf(_uiHolder.transform)) continue;
                    string txt = b.ButtonText != null ? b.ButtonText.text : "";
                    bool nameMatch = b.gameObject.name.IndexOf("Map", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool textMatch = !string.IsNullOrEmpty(txt) &&
                        (txt.Equals("Map", StringComparison.OrdinalIgnoreCase) ||
                         txt.Equals("地图", StringComparison.OrdinalIgnoreCase));
                    if (!nameMatch && !textMatch) continue;

                    RectTransform rt = b.GetComponent<RectTransform>();
                    if (rt == null) continue;
                    rt.GetWorldCorners(corners);
                    Vector2 bottomLeftLocal = _holderRect.InverseTransformPoint(corners[0]);
                    Vector2 topLeftLocal = _holderRect.InverseTransformPoint(corners[1]);
                    Rect holderRect = _holderRect.rect;
                    float distFromLeft = bottomLeftLocal.x - holderRect.xMin;
                    float distFromTop = holderRect.yMax - topLeftLocal.y;

                    if (distFromLeft >= -5f && distFromLeft < 320f && distFromTop >= -5f && distFromTop < 120f)
                    {
                        float score = distFromLeft + distFromTop;
                        if (score < bestScore)
                        {
                            bestScore = score;
                            bestMapRt = rt;
                        }
                    }
                }

                if (bestMapRt != null)
                {
                    bestMapRt.GetWorldCorners(corners);
                    Vector2 bottomLeft = _holderRect.InverseTransformPoint(corners[0]);
                    Vector2 topLeft = _holderRect.InverseTransformPoint(corners[1]);
                    Vector2 bottomRight = _holderRect.InverseTransformPoint(corners[3]);
                    Rect hr = _holderRect.rect;

                    _anchorLeftX = Mathf.Max(6f, bottomLeft.x - hr.xMin);
                    float mapBottomFromTop = hr.yMax - bottomLeft.y;
                    float mapH = Mathf.Abs(topLeft.y - bottomLeft.y);
                    float mapW = Mathf.Abs(bottomRight.x - bottomLeft.x);

                    _buildTopOffset = Mathf.Clamp(mapBottomFromTop + 8f, 44f, 110f);
                    _buildBtnW = Mathf.Clamp(mapW, 82f, 116f);
                    _buildBtnH = Mathf.Clamp(mapH, 34f, 44f);
                }
            }
            catch (Exception e)
            {
                Log.Error("DetectMapButtonAlignment fallback: " + e.Message);
            }
        }

        private void BuildCatalog()
        {
            _catalogBuilt = true;
            _categories.Clear();

            if (Base.partsLoader == null || Base.partsLoader.partVariants == null) return;

            var categoryOrder = new List<PickCategory>();
            var byCategory = new Dictionary<PickCategory, CategoryEntry>();

            foreach (VariantRef vr in Base.partsLoader.partVariants.Values)
            {
                if (vr == null || vr.part == null) continue;

                bool careerAllowed = true;
                try { if (CareerState.main != null) careerAllowed = CareerState.main.HasPart(vr); } catch { }
                if (!careerAllowed) continue;

                List<Variants.PickTag> tags = vr.GetPickTags();
                if (tags == null || tags.Count == 0) continue;

                for (int i = 0; i < tags.Count; i++)
                {
                    PickCategory tag = tags[i].tag;
                    if (tag == null) continue;

                    if (!byCategory.TryGetValue(tag, out CategoryEntry entry))
                    {
                        entry = new CategoryEntry { Tag = tag, DisplayName = ResolveCategoryName(tag) };
                        byCategory[tag] = entry;
                        categoryOrder.Add(tag);
                    }
                    entry.Variants.Add(vr);
                }
            }

            foreach (PickCategory tag in categoryOrder)
            {
                CategoryEntry entry = byCategory[tag];
                entry.Variants = entry.Variants.OrderBy(v => -v.GetPriority(tag)).ToList();
                if (entry.Variants.Count > 0)
                    _categories.Add(entry);
            }

            int basicsIdx = _categories.FindIndex(c =>
                c.Tag != null && (c.Tag.name.IndexOf("Basic", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  c.DisplayName.IndexOf("Basic", StringComparison.OrdinalIgnoreCase) >= 0));
            if (basicsIdx > 0)
            {
                CategoryEntry basics = _categories[basicsIdx];
                _categories.RemoveAt(basicsIdx);
                _categories.Insert(0, basics);
            }

            _selectedCategoryIndex = 0;
            Log.Info("Built parts catalog: " + _categories.Count + " categories");
        }

        private static string ResolveCategoryName(PickCategory tag)
        {
            try
            {
                if (tag.displayName != null)
                {
                    string s = tag.displayName.Field;
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { }
            return tag.name;
        }

        private void RenderAndCacheIcon(VariantRef vr)
        {
            Part tempPart = null;
            try
            {
                tempPart = PartsLoader.CreatePart(vr, updateAdaptation: true);
                if (tempPart == null) return;

                string displayName = vr.part.name;
                try
                {
                    string dn = tempPart.GetDisplayName();
                    if (!string.IsNullOrEmpty(dn)) displayName = dn;
                }
                catch { }

                Collider2D[] cols = tempPart.GetComponentsInChildren<Collider2D>(true);
                for (int i = 0; i < cols.Length; i++)
                    if (cols[i] != null) cols[i].enabled = false;

                RenderTexture rt = PartIconCreator.main.CreatePartIcon_PickGrid(tempPart, out Vector2 size);

                Camera iconCam = PartIconCreator.main.GetComponent<Camera>();
                if (iconCam != null) iconCam.targetTexture = null;

                _iconCache[vr] = new CachedIcon { Texture = rt, Size = size, DisplayName = displayName };
            }
            catch (Exception e)
            {
                Log.Error("RenderAndCacheIcon failed for " + (vr.part != null ? vr.part.name : "?") + ": " + e.Message);
                _iconCache[vr] = new CachedIcon { Texture = null, Size = new Vector2(100f, 100f), DisplayName = vr.part != null ? vr.part.name : "Part" };
            }
            finally
            {
                if (tempPart != null && tempPart.gameObject != null)
                {
                    tempPart.gameObject.SetActive(false);
                    UnityEngine.Object.Destroy(tempPart.gameObject);
                }
            }
        }

        private void EnsureProceduralAssets()
        {
            if (_roundedBarSprite == null)
            {
                _roundedBarTex = CreateRoundedRectTexture(64, 64, 14);
                _roundedBarSprite = Sprite.Create(_roundedBarTex, new Rect(0, 0, 64, 64), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(16, 16, 16, 16));
            }
            if (_texHamburger == null) _texHamburger = CreateHamburgerIcon(64, 48);
            if (_texAlign == null) _texAlign = CreateCameraAlignIcon(64, 48);
            if (_texClose == null) _texClose = CreateCloseIcon(48, 48);
        }

        private static Texture2D CreateRoundedRectTexture(int w, int h, int radius)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            var pixels = new Color32[w * h];
            float r = radius;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float dx = Mathf.Max(0f, Mathf.Max(r - x, x - (w - 1 - r)));
                    float dy = Mathf.Max(0f, Mathf.Max(r - y, y - (h - 1 - r)));
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(r - dist + 0.5f);
                    pixels[y * w + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D CreateHamburgerIcon(int w, int h)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            var pixels = new Color32[w * h];
            int[] ys = { 11, 24, 37 };
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bool hit = false;
                    if (x >= 10 && x <= w - 11)
                    {
                        for (int k = 0; k < ys.Length; k++)
                        {
                            if (Mathf.Abs(y - ys[k]) <= 2) { hit = true; break; }
                        }
                    }
                    pixels[y * w + x] = hit ? new Color32(245, 248, 255, 255) : new Color32(0, 0, 0, 0);
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D CreateCameraAlignIcon(int w, int h)
        {
            // Clean white camera / grid alignment silhouette matching screenshot 1
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            var pixels = new Color32[w * h];
            float cx = w * 0.5f;
            float cy = h * 0.46f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    bool body = (x >= 10 && x <= w - 11 && y >= 8 && y <= h - 14);
                    bool topBump = (x >= 22 && x <= w - 23 && y > h - 14 && y <= h - 7);
                    float dLens = Vector2.Distance(new Vector2(x, y), new Vector2(cx, cy));
                    bool hole = (dLens < 9.5f && dLens > 5.0f);
                    bool solid = (body || topBump) && !hole;
                    pixels[y * w + x] = solid ? new Color32(245, 248, 255, 255) : new Color32(0, 0, 0, 0);
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static Texture2D CreateCloseIcon(int w, int h)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            tex.filterMode = FilterMode.Bilinear;
            var pixels = new Color32[w * h];
            float pad = 11f;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    if (x < pad || x > w - pad || y < pad || y > h - pad)
                    {
                        pixels[y * w + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }
                    float d1 = Mathf.Abs((x - y) * 0.7071f);
                    float d2 = Mathf.Abs(((w - 1 - x) - y) * 0.7071f);
                    float d = Mathf.Min(d1, d2);
                    float a = Mathf.Clamp01(2.8f - d);
                    pixels[y * w + x] = new Color32(245, 248, 255, (byte)Mathf.RoundToInt(a * 255f));
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            return tex;
        }

        private static RawImage AddButtonIcon(ModButton btn, Texture2D tex, float padX, float padY)
        {
            if (btn == null || tex == null) return null;
            GameObject iconObj = new GameObject("Icon", typeof(RectTransform), typeof(RawImage));
            iconObj.transform.SetParent(btn.gameObject.transform, false);
            RectTransform rt = iconObj.GetComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(padX, padY);
            rt.offsetMax = new Vector2(-padX, -padY);
            RawImage img = iconObj.GetComponent<RawImage>();
            img.texture = tex;
            img.color = Color.white;
            img.raycastTarget = false;
            return img;
        }

        private static void StyleCompactButtonText(ModButton btn, float fontSize)
        {
            if (btn == null || btn.gameObject == null) return;
            ButtonPC bpc = btn.gameObject.GetComponent<ButtonPC>();
            if (bpc != null && bpc.ButtonText != null)
            {
                bpc.ButtonText.enableAutoSizing = true;
                bpc.ButtonText.fontSizeMin = 11f;
                bpc.ButtonText.fontSizeMax = fontSize;
                bpc.ButtonText.overflowMode = TextOverflowModes.Ellipsis;
            }
        }

        private static void StripCellChromeForSkyBar(ModButton btn)
        {
            if (btn == null || btn.gameObject == null) return;
            ButtonPC bpc = btn.gameObject.GetComponent<ButtonPC>();
            Image[] imgs = btn.gameObject.GetComponentsInChildren<Image>(true);
            for (int i = 0; i < imgs.Length; i++)
            {
                if (bpc != null && imgs[i] == bpc.ButtonBackOver)
                {
                    Color oc = imgs[i].color;
                    imgs[i].color = new Color(1f, 1f, 1f, Mathf.Min(oc.a, 0.28f));
                    continue;
                }
                Color c = imgs[i].color;
                imgs[i].color = new Color(c.r, c.g, c.b, 0f);
            }
        }

        private static void AnchorTopLeft(RectTransform rt, float x, float y, float w, float h)
        {
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(w, h);
        }

        private static void AnchorTopCenter(RectTransform rt, float y, float w, float h)
        {
            rt.anchorMin = new Vector2(0.5f, 1f);
            rt.anchorMax = new Vector2(0.5f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, y);
            rt.sizeDelta = new Vector2(w, h);
        }

        private static void AnchorBottomCenter(RectTransform rt, float y, float w, float h)
        {
            rt.anchorMin = new Vector2(0.5f, 0f);
            rt.anchorMax = new Vector2(0.5f, 0f);
            rt.pivot = new Vector2(0.5f, 0f);
            rt.anchoredPosition = new Vector2(0f, y);
            rt.sizeDelta = new Vector2(w, h);
        }

        public void DestroySceneUIAndClearIcons()
        {
            if (_uiHolder != null)
            {
                UnityEngine.Object.Destroy(_uiHolder);
                _uiHolder = null;
            }
            _holderRect = null;
            _canvas = null;
            _canvasCamera = null;
            _buildButton = null;
            _buildColumnObj = null;
            _buildColumnRect = null;
            _hamburgerBtn = null;
            _hamburgerIconImg = null;
            _partsBarBgImage = null;
            _partsBarRect = null;
            _scrollViewportRect = null;
            _scrollContentRect = null;
            _alignBtn = null;
            _closeBtn = null;
            _menuPopupBox = null;
            _tooltipBox = null;
            _tooltipLabel = null;
            _activeCells.Clear();
            _categoryButtons.Clear();
            _barDangerVisual = false;
            _menuOpen = false;

            foreach (var kv in _iconCache)
            {
                if (kv.Value != null && kv.Value.Texture != null)
                {
                    kv.Value.Texture.Release();
                    UnityEngine.Object.Destroy(kv.Value.Texture);
                }
            }
            _iconCache.Clear();
            _catalogBuilt = false;
            IsPointerOverUI = false;
            IsPointerOverPartsBar = false;
        }

        public void Dispose()
        {
            DestroySceneUIAndClearIcons();
            if (_roundedBarSprite != null) UnityEngine.Object.Destroy(_roundedBarSprite);
            if (_roundedBarTex != null) UnityEngine.Object.Destroy(_roundedBarTex);
            if (_texHamburger != null) UnityEngine.Object.Destroy(_texHamburger);
            if (_texAlign != null) UnityEngine.Object.Destroy(_texAlign);
            if (_texClose != null) UnityEngine.Object.Destroy(_texClose);
            _roundedBarSprite = null;
            _roundedBarTex = null;
            _texHamburger = null;
            _texAlign = null;
            _texClose = null;
        }
    }
}
