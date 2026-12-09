using System;
using System.Collections.Generic;
using System.Linq;
using SFS.Builds;
using SFS.Input;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.UI;
using SFS.World;
using SFS.World.Maps;
using UnityEngine;

namespace WorldBuildMod
{
    /// <summary>
    /// Coordinates WorldBuild across scenes:
    /// - Circular ripple expand from top-left Build button & shrink into bottom-left ✕ button
    /// - Strict vanilla Build input handling: left-click toggle select, double-click group select,
    ///   left-drag move part/group, right-click-drag AreaSelect box, empty click deselect,
    ///   Ctrl+A / Ctrl+C / Ctrl+V / Ctrl+D / Q / E / F / V / Delete / G / B
    /// - Exact vanilla polygon outlines + white magnet dots + area-select box renderer
    /// </summary>
    [DefaultExecutionOrder(1000)]
    internal sealed class WorldBuildController : MonoBehaviour
    {
        public static WorldBuildController Instance { get; private set; }

        private readonly WorldGridOverlay _grid = new WorldGridOverlay();
        private readonly WorldBuildSession _session = new WorldBuildSession();
        private readonly WorldBuildUI _ui = new WorldBuildUI();

        private WorldBuildHighlighter _highlighter;
        private Camera _attachedCamera;

        private bool _wasInWorldScene;
        private bool _clickPickedMode;

        // Left-mouse click vs drag tracking on staged parts & empty space
        private bool _leftMouseDownInWorld;
        private Vector2 _leftDownScreen;
        private Vector2 _leftDownWorld;
        private Part _leftDownHitPart;

        // Right-mouse AreaSelect tracking
        private bool _rightMouseDownInWorld;

        public bool IsBuildModeActive => _session.IsActive;
        internal WorldBuildSession Session => _session;

        private void Awake()
        {
            Instance = this;
        }

        private void OnDestroy()
        {
            if (_session.IsActive)
                _session.Exit(commit: false);
            _grid.Dispose();
            _ui.Dispose();
            DetachHighlighter();
            if (Instance == this) Instance = null;
        }

        public bool ShouldBlockWorldDrag()
        {
            if (!IsWorldReady()) return false;
            if (_ui.IsPointerOverUI) return true;
            if (_session.IsActive && (_session.HasHeldPart || _leftDownHitPart != null || _session.AreaSelecting || _rightMouseDownInWorld))
                return true;
            return false;
        }

        public bool ShouldBlockWorldClick()
        {
            if (!IsWorldReady()) return false;
            if (_ui.IsPointerOverUI) return true;
            if (_session.IsActive || _grid.IsShrinking) return true;
            return false;
        }

        public bool ShouldBlockWorldZoom()
        {
            if (!IsWorldReady()) return false;
            return _ui.IsPointerOverUI;
        }

        public void OnBlueprintLoaded(Blueprint blueprint, bool clearExisting)
        {
            if (!_session.IsActive || blueprint == null) return;

            Vector2 targetWorld = WorldView.main != null && WorldView.main.worldCamera != null
                ? WorldView.main.worldCamera.position.Value
                : Vector2.zero;

            _clickPickedMode = true;
            _leftMouseDownInWorld = false;
            _leftDownHitPart = null;
            _session.BeginHoldBlueprint(blueprint, targetWorld, _grid, clearExisting);
        }

        private bool IsWorldReady()
        {
            if (GameManager.main == null || WorldView.main == null || WorldView.main.worldCamera == null)
                return false;
            if (WorldView.main.worldCamera.camera == null)
                return false;
            if (Map.manager != null && Map.manager.mapMode.Value)
                return false;
            if (WorldView.main.scaledSpace.Value)
                return false;
            return true;
        }

        private bool IsModalMenuOpen()
        {
            if (ScreenManager.main != null && GameManager.main != null)
            {
                Screen_Base cur = ScreenManager.main.CurrentScreen;
                if (cur != null && cur != GameManager.main.world_Input)
                    return true;
            }
            return false;
        }

        private void Update()
        {
            try
            {
                bool inWorldScene = (GameManager.main != null && WorldView.main != null);
                if (!inWorldScene)
                {
                    if (_wasInWorldScene)
                    {
                        if (_session.IsActive)
                            _session.Exit(commit: false);
                        _grid.Dispose();
                        _ui.DestroySceneUIAndClearIcons();
                        DetachHighlighter();
                        _wasInWorldScene = false;
                    }
                    return;
                }
                _wasInWorldScene = true;

                bool worldReady = IsWorldReady();
                if (!worldReady)
                {
                    if (_session.IsActive)
                        _session.Exit(commit: true);
                    _grid.ForceHide();
                    _ui.Sync(false, false, false, _session, _grid);
                    return;
                }

                EnsureHighlighterAttached();

                // Sync native UGUI (Build button / left bar / icons / hover state)
                _ui.Sync(true, _session.IsActive, _grid.IsShrinking, _session, _grid);

                // Process UI button clicks / part drag-out
                ProcessUIActions();

                bool modalOpen = IsModalMenuOpen();

                if (!modalOpen)
                    ProcessHotkeys();

                if (_session.IsActive)
                {
                    _session.TickTracking(_grid);

                    if (!modalOpen)
                        ProcessWorldPointerInput();
                }
            }
            catch (Exception e)
            {
                Log.Error("Update exception: " + e);
            }
        }

        // ExecutionOrder 1000 ensures grid updates strictly AFTER PlayerController.LateUpdate() -> ZERO camera pan lag!
        private void LateUpdate()
        {
            if (!IsWorldReady()) return;
            try
            {
                if (_grid.IsVisibleOrAnimating)
                {
                    _grid.Update(_session.AnchorLocal);
                }
            }
            catch (Exception e)
            {
                Log.Error("LateUpdate exception: " + e);
            }
        }

        private void ProcessUIActions()
        {
            if (_ui.PendingEnterBuild && !_session.IsActive)
            {
                EnterBuildMode();
            }
            else if (_ui.PendingCloseBuild && _session.IsActive)
            {
                CloseBuildMode();
            }

            if (_session.IsActive)
            {
                Vector2 mouseWorld = ScreenToWorldOnZ0(Input.mousePosition);

                if (_ui.PendingSpawnVariant != null)
                {
                    _clickPickedMode = _ui.PendingSpawnIsClickPick || !Input.GetMouseButton(0);
                    _session.BeginDragNewPart(_ui.PendingSpawnVariant, mouseWorld, _grid);
                }

                if (_ui.PendingCycleAlign)
                    _grid.CycleAlignMode();

                if (Mathf.Abs(_ui.PendingRotateDeg) > 0.01f)
                    _session.RotateActive(_ui.PendingRotateDeg, _grid, mouseWorld);

                if (_ui.PendingFlipAxis == 1)
                    _session.FlipActive(horizontal: true, _grid, mouseWorld);
                else if (_ui.PendingFlipAxis == 2)
                    _session.FlipActive(horizontal: false, _grid, mouseWorld);

                if (_ui.PendingOpenBlueprints && Menu.load != null)
                    Menu.load.Open();

                if (_ui.PendingClearAll)
                    _session.ClearAllPlaced();
            }

            _ui.ResetFrameActions();
        }

        private void ProcessHotkeys()
        {
            if (Input.GetKeyDown(KeyCode.B))
            {
                if (_session.IsActive) CloseBuildMode();
                else EnterBuildMode();
                return;
            }

            if (!_session.IsActive) return;

            Vector2 mouseWorld = ScreenToWorldOnZ0(Input.mousePosition);
            bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float step = shift ? 15f : 90f;

            if (ctrl)
            {
                if (Input.GetKeyDown(KeyCode.A))
                {
                    _session.SelectAll();
                    return;
                }
                if (Input.GetKeyDown(KeyCode.C))
                {
                    _session.CopySelected(_grid);
                    return;
                }
                if (Input.GetKeyDown(KeyCode.V))
                {
                    _clickPickedMode = true;
                    _session.PasteClipboard(_grid, mouseWorld);
                    return;
                }
                if (Input.GetKeyDown(KeyCode.D))
                {
                    _clickPickedMode = true;
                    _session.DuplicateSelected(_grid, mouseWorld);
                    return;
                }
            }

            if (Input.GetKeyDown(KeyCode.G))
            {
                _grid.CycleAlignMode();
            }
            else if (Input.GetKeyDown(KeyCode.Q))
            {
                _session.RotateActive(step, _grid, mouseWorld);
            }
            else if (Input.GetKeyDown(KeyCode.E))
            {
                _session.RotateActive(-step, _grid, mouseWorld);
            }
            else if (Input.GetKeyDown(KeyCode.F))
            {
                _session.FlipActive(horizontal: true, _grid, mouseWorld);
            }
            else if (Input.GetKeyDown(KeyCode.V))
            {
                _session.FlipActive(horizontal: false, _grid, mouseWorld);
            }
            else if (Input.GetKeyDown(KeyCode.Delete) || Input.GetKeyDown(KeyCode.Backspace))
            {
                _session.DeleteActive();
                _clickPickedMode = false;
            }
            else if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (_session.HasHeldPart)
                {
                    _session.DropHeldParts(destroy: true);
                    _clickPickedMode = false;
                }
                else if (_session.AreaSelecting)
                {
                    _session.CancelAreaSelect();
                    _rightMouseDownInWorld = false;
                }
            }
        }

        private void ProcessWorldPointerInput()
        {
            Vector2 mouseScreen = Input.mousePosition;
            Vector2 mouseWorld = ScreenToWorldOnZ0(mouseScreen);
            float camAngle = WorldView.main != null && WorldView.main.worldCamera != null
                ? WorldView.main.worldCamera.CameraRotationDegrees
                : 0f;

            // 1. Currently holding part(s) (single part, selected group, duplicate/paste, or Blueprint)
            if (_session.HasHeldPart)
            {
                _session.UpdateHeldParts(mouseWorld, _grid);

                if (Input.GetMouseButtonDown(1))
                {
                    _session.DropHeldParts(destroy: true);
                    _clickPickedMode = false;
                    return;
                }

                if (_clickPickedMode)
                {
                    if (Input.GetMouseButtonDown(0))
                    {
                        bool dropOnBar = _ui.IsPointerOverPartsBar;
                        if (!_ui.IsPointerOverUI || dropOnBar)
                        {
                            _session.DropHeldParts(destroy: dropOnBar);
                            _clickPickedMode = false;
                        }
                    }
                }
                else
                {
                    if (!Input.GetMouseButton(0))
                    {
                        bool dropOnBar = _ui.IsPointerOverPartsBar;
                        _session.DropHeldParts(destroy: dropOnBar);
                    }
                }
                return;
            }

            // 2. Vanilla Right-Click-Drag AreaSelect box (长按右键框选)
            if (Input.GetMouseButtonDown(1) && !_ui.IsPointerOverUI)
            {
                _rightMouseDownInWorld = true;
                _session.BeginAreaSelect(mouseWorld);
                _ui.SetMenuOpen(false);
            }
            else if (_rightMouseDownInWorld)
            {
                if (Input.GetMouseButton(1))
                {
                    _session.UpdateAreaSelect(mouseWorld);
                }
                else
                {
                    _rightMouseDownInWorld = false;
                    _session.EndAreaSelect(camAngle);
                }
            }

            if (_ui.IsPointerOverUI)
            {
                _leftMouseDownInWorld = false;
                _leftDownHitPart = null;
                return;
            }

            // 3. Vanilla Left-Click / Drag on Staged Parts or Empty Space
            if (Input.GetMouseButtonDown(0))
            {
                _leftMouseDownInWorld = true;
                _leftDownScreen = mouseScreen;
                _leftDownWorld = mouseWorld;
                _session.HitTestPlacedPart(mouseWorld, out _leftDownHitPart);
                _ui.SetMenuOpen(false);
            }
            else if (_leftMouseDownInWorld)
            {
                if (Input.GetMouseButton(0))
                {
                    // Drag threshold exceeded on a placed part -> pick up part (or entire selected group!)
                    if (_leftDownHitPart != null && Vector2.Distance(mouseScreen, _leftDownScreen) > 5f)
                    {
                        Part target = _leftDownHitPart;
                        _leftMouseDownInWorld = false;
                        _leftDownHitPart = null;
                        _clickPickedMode = false;
                        _session.BeginDragPlacedPart(target, mouseWorld, _grid);
                    }
                }
                else
                {
                    // Mouse released cleanly as a short click (< 6px)
                    bool wasClick = Vector2.Distance(mouseScreen, _leftDownScreen) <= 6f;
                    Part clickedPart = _leftDownHitPart;
                    _leftMouseDownInWorld = false;
                    _leftDownHitPart = null;

                    if (wasClick)
                    {
                        if (clickedPart != null)
                        {
                            _session.OnPartClicked(clickedPart);
                        }
                        else
                        {
                            _session.DeselectAll();
                        }
                    }
                }
            }
        }

        private void EnterBuildMode()
        {
            Vector2 rippleOrigin = _ui.GetBuildButtonScreenPos();
            _clickPickedMode = false;
            _leftMouseDownInWorld = false;
            _leftDownHitPart = null;
            _rightMouseDownInWorld = false;

            _session.Enter(_grid, this);
            _grid.BeginExpand(rippleOrigin);
        }

        private void CloseBuildMode()
        {
            Vector2 shrinkTarget = _ui.GetCloseButtonScreenPos();
            _clickPickedMode = false;
            _leftMouseDownInWorld = false;
            _leftDownHitPart = null;
            _rightMouseDownInWorld = false;

            _session.Exit(commit: true);
            _grid.BeginShrink(shrinkTarget, null);
        }

        private static Vector2 ScreenToWorldOnZ0(Vector3 screenPos)
        {
            if (WorldView.main == null || WorldView.main.worldCamera == null || WorldView.main.worldCamera.camera == null)
                return Vector2.zero;

            Camera cam = WorldView.main.worldCamera.camera;
            Ray ray = cam.ScreenPointToRay(screenPos);
            if (Mathf.Abs(ray.direction.z) > 1e-5f)
            {
                float t = -ray.origin.z / ray.direction.z;
                Vector3 hit = ray.origin + ray.direction * t;
                return new Vector2(hit.x, hit.y);
            }
            Vector3 pt = cam.ScreenToWorldPoint(new Vector3(screenPos.x, screenPos.y, Mathf.Abs(cam.transform.position.z)));
            return new Vector2(pt.x, pt.y);
        }

        private void EnsureHighlighterAttached()
        {
            Camera cam = WorldView.main.worldCamera.camera;
            if (cam == null || cam == _attachedCamera) return;

            DetachHighlighter();
            _attachedCamera = cam;
            _highlighter = cam.gameObject.AddComponent<WorldBuildHighlighter>();
            _highlighter.Controller = this;
        }

        private void DetachHighlighter()
        {
            if (_highlighter != null)
            {
                UnityEngine.Object.Destroy(_highlighter);
                _highlighter = null;
            }
            _attachedCamera = null;
        }
    }

    /// <summary>
    /// Vanilla-faithful GL renderer attached to World Camera:
    /// 1) Exact clickable PolygonData outlines around selected parts (matches BuildSelector.DrawRegionalOutline)
    /// 2) White circles on unoccupied MagnetModule attachment points while dragging (matches HoldGrid.DrawMagnets)
    /// 3) Right-click-drag AreaSelect rectangle aligned cleanly with screen/camera (matches AreaSelect.Draw)
    /// </summary>
    internal sealed class WorldBuildHighlighter : MonoBehaviour
    {
        public WorldBuildController Controller;
        private Material _lineMat;

        private static readonly Color SelectOutlineColor = new Color(0.95f, 0.98f, 1.0f, 0.92f);
        private static readonly Color AreaSelectColor = new Color(0.55f, 0.85f, 1.0f, 0.95f);
        private static readonly Color AreaFillColor = new Color(0.45f, 0.78f, 1.0f, 0.14f);
        private static readonly Color MagnetDotColor = new Color(1.0f, 1.0f, 1.0f, 0.92f);

        private void EnsureMaterial()
        {
            if (_lineMat != null) return;
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            _lineMat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _lineMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            _lineMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
            _lineMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            _lineMat.SetInt("_ZWrite", 0);
        }

        private void OnDestroy()
        {
            if (_lineMat != null)
                UnityEngine.Object.Destroy(_lineMat);
        }

        private void OnPostRender()
        {
            if (Controller == null || !Controller.IsBuildModeActive) return;
            WorldBuildSession session = Controller.Session;
            if (session == null) return;

            Camera cam = GetComponent<Camera>();
            if (cam == null) return;

            List<Part> selected = session.GetSelectedPartsSnapshot();
            List<Part> held = session.GetHeldPartsSnapshot();
            bool area = session.AreaSelecting;

            if (selected.Count == 0 && held.Count == 0 && !area) return;

            EnsureMaterial();
            _lineMat.SetPass(0);

            GL.PushMatrix();
            GL.LoadProjectionMatrix(cam.projectionMatrix);
            GL.modelview = cam.worldToCameraMatrix;

            float camDist = WorldView.main != null ? WorldView.main.viewDistance.Value : 20f;
            float lineHalfW = Mathf.Clamp(camDist * 0.0022f, 0.025f, 0.25f);

            // 1. Vanilla clickable PolygonData outlines around every selected part
            if (selected.Count > 0)
            {
                for (int i = 0; i < selected.Count; i++)
                {
                    Part p = selected[i];
                    if (p == null) continue;
                    PolygonData[] polys = p.GetModules<PolygonData>();
                    for (int k = 0; k < polys.Length; k++)
                    {
                        if (polys[k] == null || !polys[k].Click) continue;
                        Vector2[] verts = polys[k].polygon.GetVerticesWorld(polys[k].transform);
                        DrawThickPolyOutline(verts, lineHalfW, SelectOutlineColor, -0.04f);
                    }
                }
            }

            // 2. Vanilla white MagnetModule dots while holding part(s) with magnets
            if (held.Count > 0)
            {
                Vector2 refPos = held[0] != null ? (Vector2)held[0].transform.position : Vector2.zero;
                List<Vector2> magnetPts = WorldPartSnapper.CollectUnoccupiedMagnetPoints(session.GetPlacedPartsSnapshot(), held, refPos);
                if (magnetPts.Count > 0)
                {
                    float dotR = Mathf.Clamp(camDist * 0.0055f, 0.07f, 0.28f);
                    for (int i = 0; i < magnetPts.Count; i++)
                        DrawFilledCircle(magnetPts[i], dotR, 12, MagnetDotColor, -0.05f);
                }
            }

            // 3. Vanilla Right-Drag AreaSelect box (camera-aligned upright rectangle)
            if (area)
            {
                float camAngle = WorldView.main != null && WorldView.main.worldCamera != null
                    ? WorldView.main.worldCamera.CameraRotationDegrees
                    : 0f;
                Quaternion invCam = Quaternion.Euler(0f, 0f, -camAngle);
                Quaternion fwdCam = Quaternion.Euler(0f, 0f, camAngle);

                Vector2 s = invCam * session.AreaStartWorld;
                Vector2 e = invCam * session.AreaEndWorld;
                Vector2[] boxCorners = new Vector2[]
                {
                    fwdCam * new Vector2(s.x, s.y),
                    fwdCam * new Vector2(e.x, s.y),
                    fwdCam * new Vector2(e.x, e.y),
                    fwdCam * new Vector2(s.x, e.y)
                };

                GL.Begin(GL.QUADS);
                GL.Color(AreaFillColor);
                for (int i = 0; i < 4; i++)
                    GL.Vertex3(boxCorners[i].x, boxCorners[i].y, -0.05f);
                GL.End();

                DrawThickPolyOutline(boxCorners, lineHalfW * 1.15f, AreaSelectColor, -0.06f);
            }

            GL.PopMatrix();
        }

        private static void DrawThickPolyOutline(Vector2[] verts, float halfWidth, Color color, float z)
        {
            if (verts == null || verts.Length < 2) return;
            GL.Begin(GL.QUADS);
            GL.Color(color);
            for (int i = 0; i < verts.Length; i++)
            {
                Vector2 a = verts[i];
                Vector2 b = verts[(i + 1) % verts.Length];
                Vector2 dir = b - a;
                float len = dir.magnitude;
                if (len < 1e-5f) continue;
                Vector2 n = new Vector2(-dir.y / len, dir.x / len) * halfWidth;

                GL.Vertex3(a.x - n.x, a.y - n.y, z);
                GL.Vertex3(a.x + n.x, a.y + n.y, z);
                GL.Vertex3(b.x + n.x, b.y + n.y, z);
                GL.Vertex3(b.x - n.x, b.y - n.y, z);
            }
            GL.End();
        }

        private static void DrawFilledCircle(Vector2 center, float radius, int segs, Color color, float z)
        {
            GL.Begin(GL.TRIANGLES);
            GL.Color(color);
            for (int i = 0; i < segs; i++)
            {
                float a0 = i * (Mathf.PI * 2f / segs);
                float a1 = (i + 1) * (Mathf.PI * 2f / segs);
                GL.Vertex3(center.x, center.y, z);
                GL.Vertex3(center.x + Mathf.Cos(a0) * radius, center.y + Mathf.Sin(a0) * radius, z);
                GL.Vertex3(center.x + Mathf.Cos(a1) * radius, center.y + Mathf.Sin(a1) * radius, z);
            }
            GL.End();
        }
    }
}
