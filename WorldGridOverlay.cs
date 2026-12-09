using System;
using SFS.Cameras;
using SFS.UI;
using SFS.World;
using UnityEngine;

namespace WorldBuildMod
{
    public enum GridAlignMode
    {
        Horizon = 0,
        Craft = 1,
        World = 2
    }

    /// <summary>
    /// Renders an infinite SFS-style semi-transparent blueprint grid with:
    /// - Zero camera-pan drift (Z = +0.004f behind terrain/rockets, Horizon angle locked to fixed anchor)
    /// - Smooth circular ripple expand (from Build button) & shrink (into Close X button) with glowing soft edge
    /// - Horizon / Craft / World alignment modes
    /// </summary>
    internal sealed class WorldGridOverlay
    {
        private const float TileMeters = 4.0f; // 8 cells of 0.5m per tile (512px = 64px/0.5m)
        private const float GridZ = 0.004f;    // 4mm behind Z=0: behind terrain/parts, mathematically zero parallax drift
        private const float RingZ = 0.003f;
        private const int CircleSegments = 96;

        private const float ExpandDuration = 0.42f;
        private const float ShrinkDuration = 0.34f;

        private GameObject _gridObj;
        private MeshFilter _gridFilter;
        private MeshRenderer _gridRenderer;
        private Mesh _gridMesh;
        private Material _gridMat;
        private Texture2D _gridTex;

        private GameObject _ringObj;
        private MeshFilter _ringFilter;
        private MeshRenderer _ringRenderer;
        private Mesh _ringMesh;
        private Material _ringMat;
        private Texture2D _whiteTex;

        private float _lastFullQuadSize = -1f;
        private bool _usingFullQuad;

        // Animation state
        private enum AnimState { Hidden, Expanding, Open, Shrinking }
        private AnimState _animState = AnimState.Hidden;
        private float _animProgress; // 0 = closed, 1 = fully open
        private Vector2 _rippleScreenOrigin;
        private Action _onShrinkCompleted;

        // Stable horizon angle locked to session anchor global position (prevents rotation drift while panning)
        private Double2 _lockedAnchorGlobal;
        private bool _hasLockedAnchor;

        public GridAlignMode AlignMode { get; private set; } = GridAlignMode.Horizon;
        public float CurrentGridAngleDeg { get; private set; }
        public Vector2 CurrentGridOriginLocal { get; private set; }
        public bool IsVisibleOrAnimating => _animState != AnimState.Hidden;
        public bool IsShrinking => _animState == AnimState.Shrinking;

        public void SetLockedAnchorGlobal(Double2 globalPos)
        {
            _lockedAnchorGlobal = globalPos;
            _hasLockedAnchor = true;
        }

        public void SetAlignMode(GridAlignMode mode, bool showToast)
        {
            AlignMode = mode;
            if (showToast && MsgDrawer.main != null)
            {
                MsgDrawer.main.Log(GetAlignToastText(mode));
            }
        }

        public void CycleAlignMode()
        {
            var next = (GridAlignMode)(((int)AlignMode + 1) % 3);
            if (next == GridAlignMode.Craft && GetActiveRocket() == null)
            {
                next = GridAlignMode.World;
            }
            SetAlignMode(next, showToast: true);
        }

        public static string GetAlignToastText(GridAlignMode mode)
        {
            switch (mode)
            {
                case GridAlignMode.Craft:
                    return "Build grid: aligned to the craft";
                case GridAlignMode.World:
                    return "Build grid: aligned to world";
                default:
                    return "Build grid: aligned to the horizon";
            }
        }

        public static string GetAlignShortLabel(GridAlignMode mode)
        {
            switch (mode)
            {
                case GridAlignMode.Craft: return "Craft";
                case GridAlignMode.World: return "World";
                default: return "Horizon";
            }
        }

        public void BeginExpand(Vector2 originScreenPos)
        {
            _rippleScreenOrigin = originScreenPos;
            _onShrinkCompleted = null;
            if (_animState == AnimState.Hidden)
                _animProgress = 0f;
            _animState = AnimState.Expanding;
            _usingFullQuad = false;
        }

        public void BeginShrink(Vector2 originScreenPos, Action onCompleted)
        {
            _rippleScreenOrigin = originScreenPos;
            _onShrinkCompleted = onCompleted;
            if (_animState == AnimState.Hidden)
            {
                onCompleted?.Invoke();
                return;
            }
            if (_animState == AnimState.Open)
                _animProgress = 1f;
            _animState = AnimState.Shrinking;
            _usingFullQuad = false;
        }

        public void ForceHide()
        {
            _animState = AnimState.Hidden;
            _animProgress = 0f;
            _onShrinkCompleted = null;
            SetActive(false);
        }

        public void Update(Vector2 fallbackAnchorLocal)
        {
            if (_animState == AnimState.Hidden || WorldView.main == null || WorldView.main.worldCamera == null || WorldView.main.worldCamera.camera == null)
            {
                SetActive(false);
                return;
            }

            // Advance ripple animation
            if (_animState == AnimState.Expanding)
            {
                _animProgress += Time.unscaledDeltaTime / ExpandDuration;
                if (_animProgress >= 1f)
                {
                    _animProgress = 1f;
                    _animState = AnimState.Open;
                }
            }
            else if (_animState == AnimState.Shrinking)
            {
                _animProgress -= Time.unscaledDeltaTime / ShrinkDuration;
                if (_animProgress <= 0f)
                {
                    _animProgress = 0f;
                    _animState = AnimState.Hidden;
                    SetActive(false);
                    Action cb = _onShrinkCompleted;
                    _onShrinkCompleted = null;
                    cb?.Invoke();
                    return;
                }
            }

            EnsureCreated();

            // 1. Compute stable alignment angle & origin
            CurrentGridAngleDeg = ComputeTargetAngle();
            CurrentGridOriginLocal = ComputeTargetOrigin(fallbackAnchorLocal);

            CameraManager camMgr = WorldView.main.worldCamera;
            Camera cam = camMgr.camera;

            if (_animState == AnimState.Open)
            {
                // Full infinite camera-tracking snapped quad (2 triangles, zero shimmer)
                if (_ringObj != null && _ringObj.activeSelf) _ringObj.SetActive(false);
                if (!_gridObj.activeSelf) _gridObj.SetActive(true);

                Vector2 camPos = camMgr.position.Value;
                float camDist = Mathf.Max(8f, camMgr.distance.Value);
                float neededSize = Mathf.Clamp(camDist * 6.5f, 64f, 6400f);
                float step = TileMeters * 2f;
                float quadSize = Mathf.Ceil(neededSize / step) * step;

                if (!_usingFullQuad || Mathf.Abs(quadSize - _lastFullQuadSize) > 0.01f)
                {
                    BuildFullQuadMesh(quadSize);
                    _lastFullQuadSize = quadSize;
                    _usingFullQuad = true;
                }

                float rad = CurrentGridAngleDeg * Mathf.Deg2Rad;
                float cos = Mathf.Cos(rad);
                float sin = Mathf.Sin(rad);
                Vector2 right = new Vector2(cos, sin);
                Vector2 up = new Vector2(-sin, cos);

                Vector2 delta = camPos - CurrentGridOriginLocal;
                float localX = Vector2.Dot(delta, right);
                float localY = Vector2.Dot(delta, up);

                float snappedX = Mathf.Round(localX / TileMeters) * TileMeters;
                float snappedY = Mathf.Round(localY / TileMeters) * TileMeters;

                Vector2 worldCenter = CurrentGridOriginLocal + right * snappedX + up * snappedY;
                _gridObj.transform.position = new Vector3(worldCenter.x, worldCenter.y, GridZ);
                _gridObj.transform.eulerAngles = new Vector3(0f, 0f, CurrentGridAngleDeg);
            }
            else
            {
                // Circular ripple disk + luminous soft wave edge!
                _usingFullQuad = false;
                if (!_gridObj.activeSelf) _gridObj.SetActive(true);
                if (!_ringObj.activeSelf) _ringObj.SetActive(true);

                float t = Mathf.Clamp01(_animProgress);
                float eased = (_animState == AnimState.Expanding)
                    ? (1f - Mathf.Pow(1f - t, 3f))          // crisp ease-out expand
                    : (t * t * (3f - 2f * t));              // smooth ease-in-out shrink

                Vector2 centerWorld = ScreenToWorldOnZ0(cam, _rippleScreenOrigin);
                float maxR = ComputeMaxViewportRadius(cam, centerWorld) * 1.15f;
                float curR = Mathf.Max(0.05f, maxR * eased);
                float glowWidth = Mathf.Clamp(maxR * 0.09f, 0.5f, maxR * 0.18f);

                BuildRippleDiskMesh(centerWorld, curR, glowWidth * 0.55f);
                BuildGlowRingMesh(centerWorld, curR, glowWidth, Mathf.Clamp01(Mathf.Sin(t * Mathf.PI) * 1.35f + 0.25f));

                _gridObj.transform.position = new Vector3(0f, 0f, GridZ);
                _gridObj.transform.eulerAngles = Vector3.zero;
                _ringObj.transform.position = new Vector3(0f, 0f, RingZ);
                _ringObj.transform.eulerAngles = Vector3.zero;
            }
        }

        public Vector2 WorldToGridLocal(Vector2 worldPos)
        {
            Vector2 delta = worldPos - CurrentGridOriginLocal;
            float rad = -CurrentGridAngleDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            return new Vector2(delta.x * cos - delta.y * sin, delta.x * sin + delta.y * cos);
        }

        public Vector2 GridLocalToWorld(Vector2 gridLocal)
        {
            float rad = CurrentGridAngleDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            return CurrentGridOriginLocal + new Vector2(
                gridLocal.x * cos - gridLocal.y * sin,
                gridLocal.x * sin + gridLocal.y * cos);
        }

        private float ComputeTargetAngle()
        {
            if (AlignMode == GridAlignMode.World)
                return 0f;

            if (AlignMode == GridAlignMode.Craft)
            {
                Rocket r = GetActiveRocket();
                if (r != null && r.partHolder != null)
                    return r.partHolder.transform.eulerAngles.z;
            }

            // Horizon alignment: locked to fixed anchor's planet radial angle so panning NEVER rotates or shifts the grid
            if (_hasLockedAnchor && _lockedAnchorGlobal.sqrMagnitude > 1.0)
            {
                return (float)_lockedAnchorGlobal.AngleDegrees - 90f;
            }

            if (WorldView.main != null && WorldView.main.ViewLocation != null && WorldView.main.ViewLocation.position.sqrMagnitude > 1.0)
            {
                return (float)WorldView.main.ViewLocation.position.AngleDegrees - 90f;
            }

            return 0f;
        }

        private Vector2 ComputeTargetOrigin(Vector2 fallbackAnchorLocal)
        {
            if (AlignMode == GridAlignMode.Craft)
            {
                Rocket r = GetActiveRocket();
                if (r != null && r.partHolder != null)
                    return r.partHolder.transform.position;
            }
            return fallbackAnchorLocal;
        }

        private static Rocket GetActiveRocket()
        {
            if (PlayerController.main == null) return null;
            return PlayerController.main.player.Value as Rocket;
        }

        private void BuildFullQuadMesh(float size)
        {
            float half = size * 0.5f;
            float uvHalf = (size / TileMeters) * 0.5f;

            _gridMesh.Clear();
            _gridMesh.vertices = new Vector3[]
            {
                new Vector3(-half, -half, 0f),
                new Vector3( half, -half, 0f),
                new Vector3( half,  half, 0f),
                new Vector3(-half,  half, 0f)
            };
            _gridMesh.uv = new Vector2[]
            {
                new Vector2(-uvHalf, -uvHalf),
                new Vector2( uvHalf, -uvHalf),
                new Vector2( uvHalf,  uvHalf),
                new Vector2(-uvHalf,  uvHalf)
            };
            _gridMesh.colors32 = new Color32[]
            {
                new Color32(255, 255, 255, 255),
                new Color32(255, 255, 255, 255),
                new Color32(255, 255, 255, 255),
                new Color32(255, 255, 255, 255)
            };
            _gridMesh.triangles = new int[] { 0, 2, 1, 0, 3, 2 };
            _gridMesh.RecalculateBounds();
        }

        private void BuildRippleDiskMesh(Vector2 centerWorld, float radius, float feather)
        {
            // 3 concentric vertices per ray: center (idx 0), inner solid ring (1..N), outer faded edge (N+1..2N)
            float innerR = Mathf.Max(0.01f, radius - feather);
            int vertCount = 1 + CircleSegments * 2;
            var verts = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var cols = new Color32[vertCount];

            Color32 solid = new Color32(255, 255, 255, 255);
            Color32 faded = new Color32(255, 255, 255, 0);

            verts[0] = new Vector3(centerWorld.x, centerWorld.y, 0f);
            uvs[0] = WorldToGridLocal(centerWorld) / TileMeters;
            cols[0] = solid;

            for (int i = 0; i < CircleSegments; i++)
            {
                float a = i * (Mathf.PI * 2f / CircleSegments);
                Vector2 dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a));

                Vector2 pIn = centerWorld + dir * innerR;
                int idxIn = 1 + i;
                verts[idxIn] = new Vector3(pIn.x, pIn.y, 0f);
                uvs[idxIn] = WorldToGridLocal(pIn) / TileMeters;
                cols[idxIn] = solid;

                Vector2 pOut = centerWorld + dir * radius;
                int idxOut = 1 + CircleSegments + i;
                verts[idxOut] = new Vector3(pOut.x, pOut.y, 0f);
                uvs[idxOut] = WorldToGridLocal(pOut) / TileMeters;
                cols[idxOut] = faded;
            }

            // Inner fan (N tris) + outer feather strip (2N tris)
            var tris = new int[CircleSegments * 9];
            int t = 0;
            for (int i = 0; i < CircleSegments; i++)
            {
                int next = (i + 1) % CircleSegments;
                int in0 = 1 + i;
                int in1 = 1 + next;
                int out0 = 1 + CircleSegments + i;
                int out1 = 1 + CircleSegments + next;

                // Fan
                tris[t++] = 0;
                tris[t++] = in1;
                tris[t++] = in0;

                // Outer feather quad
                tris[t++] = in0;
                tris[t++] = in1;
                tris[t++] = out1;

                tris[t++] = in0;
                tris[t++] = out1;
                tris[t++] = out0;
            }

            _gridMesh.Clear();
            _gridMesh.vertices = verts;
            _gridMesh.uv = uvs;
            _gridMesh.colors32 = cols;
            _gridMesh.triangles = tris;
            _gridMesh.RecalculateBounds();
        }

        private void BuildGlowRingMesh(Vector2 centerWorld, float radius, float width, float intensity)
        {
            // 3 concentric rings: innerFade (a=0), peakGlow (bright pale blue-white), outerFade (a=0)
            float rIn = Mathf.Max(0.01f, radius - width * 0.85f);
            float rMid = radius;
            float rOut = radius + width * 0.45f;

            byte peakA = (byte)Mathf.Clamp(Mathf.RoundToInt(175f * intensity), 0, 220);
            Color32 cZero = new Color32(155, 205, 255, 0);
            Color32 cPeak = new Color32(196, 228, 255, peakA);

            var verts = new Vector3[CircleSegments * 3];
            var uvs = new Vector2[CircleSegments * 3];
            var cols = new Color32[CircleSegments * 3];

            for (int i = 0; i < CircleSegments; i++)
            {
                float a = i * (Mathf.PI * 2f / CircleSegments);
                Vector2 dir = new Vector2(Mathf.Cos(a), Mathf.Sin(a));

                Vector2 p0 = centerWorld + dir * rIn;
                Vector2 p1 = centerWorld + dir * rMid;
                Vector2 p2 = centerWorld + dir * rOut;

                int i0 = i;
                int i1 = CircleSegments + i;
                int i2 = CircleSegments * 2 + i;

                verts[i0] = new Vector3(p0.x, p0.y, 0f);
                verts[i1] = new Vector3(p1.x, p1.y, 0f);
                verts[i2] = new Vector3(p2.x, p2.y, 0f);

                uvs[i0] = uvs[i1] = uvs[i2] = Vector2.zero;
                cols[i0] = cZero;
                cols[i1] = cPeak;
                cols[i2] = cZero;
            }

            var tris = new int[CircleSegments * 12];
            int t = 0;
            for (int i = 0; i < CircleSegments; i++)
            {
                int next = (i + 1) % CircleSegments;
                int a0 = i, a1 = next;
                int b0 = CircleSegments + i, b1 = CircleSegments + next;
                int c0 = CircleSegments * 2 + i, c1 = CircleSegments * 2 + next;

                tris[t++] = a0; tris[t++] = a1; tris[t++] = b1;
                tris[t++] = a0; tris[t++] = b1; tris[t++] = b0;

                tris[t++] = b0; tris[t++] = b1; tris[t++] = c1;
                tris[t++] = b0; tris[t++] = c1; tris[t++] = c0;
            }

            _ringMesh.Clear();
            _ringMesh.vertices = verts;
            _ringMesh.uv = uvs;
            _ringMesh.colors32 = cols;
            _ringMesh.triangles = tris;
            _ringMesh.RecalculateBounds();
        }

        private static float ComputeMaxViewportRadius(Camera cam, Vector2 centerWorld)
        {
            Vector2 c0 = ScreenToWorldOnZ0(cam, new Vector2(0f, 0f));
            Vector2 c1 = ScreenToWorldOnZ0(cam, new Vector2(Screen.width, 0f));
            Vector2 c2 = ScreenToWorldOnZ0(cam, new Vector2(Screen.width, Screen.height));
            Vector2 c3 = ScreenToWorldOnZ0(cam, new Vector2(0f, Screen.height));

            float d0 = Vector2.Distance(centerWorld, c0);
            float d1 = Vector2.Distance(centerWorld, c1);
            float d2 = Vector2.Distance(centerWorld, c2);
            float d3 = Vector2.Distance(centerWorld, c3);
            return Mathf.Max(Mathf.Max(d0, d1), Mathf.Max(d2, d3));
        }

        private static Vector2 ScreenToWorldOnZ0(Camera cam, Vector2 screenPos)
        {
            Ray ray = cam.ScreenPointToRay(new Vector3(screenPos.x, screenPos.y, 0f));
            if (Mathf.Abs(ray.direction.z) > 1e-5f)
            {
                float t = -ray.origin.z / ray.direction.z;
                Vector3 hit = ray.origin + ray.direction * t;
                return new Vector2(hit.x, hit.y);
            }
            Vector3 pt = cam.ScreenToWorldPoint(new Vector3(screenPos.x, screenPos.y, Mathf.Abs(cam.transform.position.z)));
            return new Vector2(pt.x, pt.y);
        }

        private void EnsureCreated()
        {
            if (_gridObj != null) return;

            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null) shader = Shader.Find("Unlit/Transparent");
            if (shader == null) shader = Shader.Find("Legacy Shaders/Transparent/Diffuse");

            _gridObj = new GameObject("WorldBuild_GridOverlay");
            _gridFilter = _gridObj.AddComponent<MeshFilter>();
            _gridRenderer = _gridObj.AddComponent<MeshRenderer>();

            _gridTex = CreateGridTexture();
            _gridMat = new Material(shader);
            _gridMat.mainTexture = _gridTex;
            _gridMat.color = Color.white;

            _gridRenderer.sharedMaterial = _gridMat;
            _gridRenderer.sortingLayerName = "Default";
            _gridRenderer.sortingOrder = -100;
            _gridRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _gridRenderer.receiveShadows = false;

            _gridMesh = new Mesh { name = "WorldBuild_GridMesh" };
            _gridMesh.MarkDynamic();
            _gridFilter.sharedMesh = _gridMesh;

            // Luminous ripple edge ring object
            _ringObj = new GameObject("WorldBuild_RippleRing");
            _ringFilter = _ringObj.AddComponent<MeshFilter>();
            _ringRenderer = _ringObj.AddComponent<MeshRenderer>();

            _whiteTex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            _whiteTex.SetPixels(new Color[] { Color.white, Color.white, Color.white, Color.white });
            _whiteTex.Apply();

            _ringMat = new Material(shader);
            _ringMat.mainTexture = _whiteTex;
            _ringMat.color = Color.white;

            _ringRenderer.sharedMaterial = _ringMat;
            _ringRenderer.sortingLayerName = "Default";
            _ringRenderer.sortingOrder = -99;
            _ringRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _ringRenderer.receiveShadows = false;

            _ringMesh = new Mesh { name = "WorldBuild_RippleRingMesh" };
            _ringMesh.MarkDynamic();
            _ringFilter.sharedMesh = _ringMesh;

            _lastFullQuadSize = -1f;
            _usingFullQuad = false;
        }

        private static Texture2D CreateGridTexture()
        {
            const int res = 512; // 8 cells of 0.5m = 64px per 0.5m
            var tex = new Texture2D(res, res, TextureFormat.RGBA32, true);
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.filterMode = FilterMode.Bilinear;
            tex.anisoLevel = 8;

            // Semi-transparent SFS blueprint blue so background sky/stars/celestial bodies clearly show through
            Color32 bg = new Color32(58, 92, 162, 148);
            Color32 lineHalfM = new Color32(110, 148, 215, 178);
            Color32 lineOneM = new Color32(138, 176, 236, 198);
            Color32 lineMajor = new Color32(174, 206, 252, 222);

            var pixels = new Color32[res * res];
            for (int y = 0; y < res; y++)
            {
                bool yMajor = (y <= 1 || y >= res - 2);
                bool yOneM = ((y % 128) <= 1 || (y % 128) == 127);
                bool yHalfM = ((y % 64) == 0 || (y % 64) == 63);

                int row = y * res;
                for (int x = 0; x < res; x++)
                {
                    bool xMajor = (x <= 1 || x >= res - 2);
                    bool xOneM = ((x % 128) <= 1 || (x % 128) == 127);
                    bool xHalfM = ((x % 64) == 0 || (x % 64) == 63);

                    if (xMajor || yMajor)
                        pixels[row + x] = lineMajor;
                    else if (xOneM || yOneM)
                        pixels[row + x] = lineOneM;
                    else if (xHalfM || yHalfM)
                        pixels[row + x] = lineHalfM;
                    else
                        pixels[row + x] = bg;
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(true, false);
            return tex;
        }

        public void SetActive(bool active)
        {
            if (_gridObj != null && _gridObj.activeSelf != active)
                _gridObj.SetActive(active);
            if (!active && _ringObj != null && _ringObj.activeSelf)
                _ringObj.SetActive(false);
        }

        public void Dispose()
        {
            if (_gridObj != null) UnityEngine.Object.Destroy(_gridObj);
            if (_gridMesh != null) UnityEngine.Object.Destroy(_gridMesh);
            if (_gridMat != null) UnityEngine.Object.Destroy(_gridMat);
            if (_gridTex != null) UnityEngine.Object.Destroy(_gridTex);
            if (_ringObj != null) UnityEngine.Object.Destroy(_ringObj);
            if (_ringMesh != null) UnityEngine.Object.Destroy(_ringMesh);
            if (_ringMat != null) UnityEngine.Object.Destroy(_ringMat);
            if (_whiteTex != null) UnityEngine.Object.Destroy(_whiteTex);
            _gridObj = null;
            _gridMesh = null;
            _gridMat = null;
            _gridTex = null;
            _ringObj = null;
            _ringMesh = null;
            _ringMat = null;
            _whiteTex = null;
            _animState = AnimState.Hidden;
            _animProgress = 0f;
            _onShrinkCompleted = null;
        }
    }
}
