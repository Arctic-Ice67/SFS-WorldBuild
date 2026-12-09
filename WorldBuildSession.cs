using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SFS;
using SFS.Audio;
using SFS.Builds;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.UI;
using SFS.World;
using SFS.WorldBase;
using UnityEngine;

namespace WorldBuildMod
{
    /// <summary>
    /// Strictly vanilla SFS Build session running live in World space:
    /// - Multi-part HashSet selection (left-click toggle, double-click connected group, right-drag AreaSelect, empty click deselect)
    /// - Rigid multi-part picking & dragging (selected group, duplicate, paste, blueprint import)
    /// - Vanilla MagnetModule + collision-avoiding 0.5m grid + surface snapping
    /// - Floating-origin & moving-craft tracking
    /// - Exact zero-jump commit to live physics Rockets or merge into existing craft
    /// </summary>
    internal sealed class WorldBuildSession
    {
        private static MethodInfo _createRocketMethod;

        private GameObject _buildRoot;
        private readonly List<Part> _placedParts = new List<Part>();
        private readonly HashSet<Part> _selectedParts = new HashSet<Part>();

        // Held parts group (1 part or N selected/blueprint parts)
        private readonly List<Part> _heldParts = new List<Part>();
        private Vector2[] _heldGroupLocalOffsets = Array.Empty<Vector2>();
        private Orientation[] _heldBaseOrientations = Array.Empty<Orientation>();
        private float _heldUserRotOffset;
        private float _heldFlipX = 1f;
        private float _heldFlipY = 1f;
        private Vector2 _heldGrabOffsetWorld;

        // Vanilla double-click detection (0.3s window)
        private float _lastClickTime = -10f;
        private Part _lastClickedPart;

        // Vanilla Copy/Paste clipboard
        private PartSave[] _clipboard;
        private float _pasteOffset = 0.5f;

        // Vanilla Right-Click-Drag AreaSelect state
        public bool AreaSelecting { get; private set; }
        public Vector2 AreaStartWorld { get; private set; }
        public Vector2 AreaEndWorld { get; private set; }

        // Reference frame tracking
        private Vector2 _anchorLocal;
        private Player _trackedPlayer;
        private Vector2 _lastTrackedPlayerPos;
        private bool _hasTrackedPlayerPos;
        private bool _subscribedOriginOffset;

        private I_SavingBase _savedLoadImplementation;
        private bool _swappedLoadImpl;

        public bool IsActive { get; private set; }
        public bool HasHeldPart => _heldParts.Count > 0;
        public int PlacedPartCount => _placedParts.Count;
        public int SelectedPartCount => _selectedParts.Count;
        public Vector2 AnchorLocal => _anchorLocal;
        public bool LastSnapped { get; private set; }
        public Vector2 LastSnapPoint { get; private set; }

        public List<Part> GetPlacedPartsSnapshot() => new List<Part>(_placedParts);
        public List<Part> GetHeldPartsSnapshot() => new List<Part>(_heldParts);
        public List<Part> GetSelectedPartsSnapshot() => new List<Part>(_selectedParts);

        public void Enter(WorldGridOverlay grid, WorldBuildController controller)
        {
            if (IsActive) return;
            IsActive = true;

            _placedParts.Clear();
            _selectedParts.Clear();
            ClearHeldState();
            AreaSelecting = false;
            LastSnapped = false;

            EnsureBuildRoot();
            InitializeAnchor(grid);
            SubscribeOriginOffset();
            RefreshNearbyRocketMagnets();

            if (Menu.load != null && !_swappedLoadImpl)
            {
                _savedLoadImplementation = Menu.load.implementation;
                Menu.load.implementation = new WorldBlueprintSaving(controller);
                _swappedLoadImpl = true;
            }

            PlayClickSound();
            Log.Info("Entered WorldBuild session, anchor=" + _anchorLocal + ", align=" + grid.AlignMode);
        }

        public void Exit(bool commit)
        {
            if (!IsActive) return;

            if (_heldParts.Count > 0)
                DropHeldParts(destroy: true);

            AreaSelecting = false;
            RestoreLoadImplementation();

            if (commit && _placedParts.Count > 0)
            {
                try
                {
                    CommitPlacedParts();
                }
                catch (Exception e)
                {
                    Log.Error("CommitPlacedParts failed: " + e);
                    if (MsgDrawer.main != null)
                        MsgDrawer.main.Log("Build commit failed (see WorldBuild.log)");
                    DestroyAllStagedParts();
                }
            }
            else
            {
                DestroyAllStagedParts();
            }

            _selectedParts.Clear();
            LastSnapped = false;
            IsActive = false;

            UnsubscribeOriginOffset();

            if (_buildRoot != null)
            {
                UnityEngine.Object.Destroy(_buildRoot);
                _buildRoot = null;
            }

            Log.Info("Exited WorldBuild session (commit=" + commit + ")");
        }

        private void RestoreLoadImplementation()
        {
            if (_swappedLoadImpl)
            {
                if (Menu.load != null && _savedLoadImplementation != null)
                    Menu.load.implementation = _savedLoadImplementation;
                _savedLoadImplementation = null;
                _swappedLoadImpl = false;
            }
        }

        public void TickTracking(WorldGridOverlay grid)
        {
            if (!IsActive || _buildRoot == null) return;

            Player p = PlayerController.main != null ? PlayerController.main.player.Value : null;
            if (p != null && p.location != null && p.location.velocity.Value.sqrMagnitude > 1.0)
            {
                Vector2 curPos = WorldView.ToLocalPosition(p.location.position.Value);
                if (_trackedPlayer == p && _hasTrackedPlayerPos)
                {
                    Vector2 delta = curPos - _lastTrackedPlayerPos;
                    if (delta.sqrMagnitude > 1e-8f && delta.sqrMagnitude < 40000f)
                    {
                        _buildRoot.transform.position += new Vector3(delta.x, delta.y, 0f);
                        _anchorLocal += delta;
                        grid.SetLockedAnchorGlobal(WorldView.ToGlobalPosition(_anchorLocal));
                    }
                }
                _trackedPlayer = p;
                _lastTrackedPlayerPos = curPos;
                _hasTrackedPlayerPos = true;
            }
            else
            {
                _trackedPlayer = p;
                _hasTrackedPlayerPos = false;
            }

            for (int i = _placedParts.Count - 1; i >= 0; i--)
            {
                if (_placedParts[i] == null)
                    _placedParts.RemoveAt(i);
            }
            _selectedParts.RemoveWhere(p0 => p0 == null);
        }

        // ---------- Picking / Dragging / Blueprints ----------

        public void BeginDragNewPart(VariantRef variant, Vector2 worldPos, WorldGridOverlay grid)
        {
            if (!IsActive || variant == null) return;

            if (_heldParts.Count > 0)
                DropHeldParts(destroy: true);

            EnsureBuildRoot();

            Part part = PartsLoader.CreatePart(variant, updateAdaptation: true);
            if (part == null) return;

            PrepareStagedPart(part);

            Vector2 centerLocal = ComputePartLocalCenter(part);
            _heldParts.Clear();
            _heldParts.Add(part);
            _heldGroupLocalOffsets = new Vector2[] { -centerLocal };
            _heldBaseOrientations = new Orientation[] { new Orientation(1f, 1f, 0f) };
            _heldUserRotOffset = 0f;
            _heldFlipX = 1f;
            _heldFlipY = 1f;
            _heldGrabOffsetWorld = Vector2.zero;

            UpdateHeldAdaptation();
            UpdateHeldParts(worldPos, grid);
            PlayPickupSound();
        }

        public void BeginHoldBlueprint(Blueprint blueprint, Vector2 worldPos, WorldGridOverlay grid, bool clearExisting)
        {
            if (!IsActive || blueprint == null || blueprint.parts == null || blueprint.parts.Length == 0)
                return;

            if (_heldParts.Count > 0)
                DropHeldParts(destroy: true);

            if (clearExisting)
            {
                DestroyAllStagedParts();
                _selectedParts.Clear();
            }

            EnsureBuildRoot();

            Part[] created = PartsLoader.CreateParts(blueprint.parts, _buildRoot.transform, "Default", OnPartNotOwned.Allow, out _);
            var valid = new List<Part>();
            for (int i = 0; i < created.Length; i++)
            {
                if (created[i] == null) continue;
                SetPartCollidersEnabled(created[i], false);
                created[i].SetSortingLayer("Default");
                created[i].orientation.ApplyOrientation();
                valid.Add(created[i]);
            }

            if (valid.Count == 0) return;

            SetupHeldGroupFromBlueprintParts(valid, blueprint.rotation);
            _heldGrabOffsetWorld = Vector2.zero;
            UpdatePlacedAdaptation();
            UpdateHeldAdaptation();
            UpdateHeldParts(worldPos, grid);
            PlayPickupSound();
            Log.Info("Loaded blueprint onto WorldBuild grid: " + valid.Count + " parts");
        }

        public bool HitTestPlacedPart(Vector2 worldPos, out Part hitPart)
        {
            hitPart = RaycastPlacedParts(worldPos);
            return hitPart != null;
        }

        public bool BeginDragPlacedPart(Part hitPart, Vector2 mouseWorldPos, WorldGridOverlay grid)
        {
            if (!IsActive || hitPart == null || !_placedParts.Contains(hitPart)) return false;

            // Exact vanilla BuildSelector.GetGroup logic:
            // If hitPart is in _selectedParts, pick up ALL selected parts together; otherwise ONLY hitPart
            List<Part> group;
            if (_selectedParts.Contains(hitPart))
            {
                group = _selectedParts.Where(p => p != null && _placedParts.Contains(p)).ToList();
                group.Remove(hitPart);
                group.Insert(0, hitPart);
            }
            else
            {
                group = new List<Part> { hitPart };
            }

            for (int i = 0; i < group.Count; i++)
                _placedParts.Remove(group[i]);

            SetupHeldGroupFromWorldParts(group, grid.CurrentGridAngleDeg, out Vector2 groupWorldCenter);
            _heldGrabOffsetWorld = groupWorldCenter - mouseWorldPos;

            // Crucial vanilla rule: update placed & held magnet occupancy SEPARATELY so held parts never occlude target magnets!
            UpdatePlacedAdaptation();
            UpdateHeldAdaptation();
            UpdateHeldParts(mouseWorldPos, grid);
            PlayPickupSound();
            return true;
        }

        private void SetupHeldGroupFromWorldParts(List<Part> group, float gridAngleDeg, out Vector2 groupWorldCenter)
        {
            if (Part_Utility.GetBuildColliderBounds_WorldSpace(out Rect b, useLaunchBounds: false, group.ToArray()))
                groupWorldCenter = b.center;
            else
                groupWorldCenter = group[0].transform.position;

            _heldParts.Clear();
            _heldParts.AddRange(group);
            _heldGroupLocalOffsets = new Vector2[group.Count];
            _heldBaseOrientations = new Orientation[group.Count];

            Quaternion invGrid = Quaternion.Euler(0f, 0f, -gridAngleDeg);
            for (int i = 0; i < group.Count; i++)
            {
                Part p = group[i];
                Vector2 relWorld = (Vector2)p.transform.position - groupWorldCenter;
                _heldGroupLocalOffsets[i] = invGrid * relWorld;
                Orientation ori = p.orientation.orientation.Value;
                float relRot = Mathf.DeltaAngle(gridAngleDeg, p.transform.eulerAngles.z);
                _heldBaseOrientations[i] = new Orientation(ori.x < 0f ? -1f : 1f, ori.y < 0f ? -1f : 1f, relRot);
            }

            _heldUserRotOffset = 0f;
            _heldFlipX = 1f;
            _heldFlipY = 1f;
        }

        private void SetupHeldGroupFromBlueprintParts(List<Part> group, float bpRotation)
        {
            Vector2 center = Vector2.zero;
            if (Part_Utility.GetBuildColliderBounds_WorldSpace(out Rect b, useLaunchBounds: true, group.ToArray()))
            {
                Vector3 lc = _buildRoot.transform.InverseTransformPoint(b.center);
                center = new Vector2(lc.x, lc.y);
            }
            else
            {
                for (int i = 0; i < group.Count; i++) center += group[i].Position;
                center /= group.Count;
            }

            _heldParts.Clear();
            _heldParts.AddRange(group);
            _heldGroupLocalOffsets = new Vector2[group.Count];
            _heldBaseOrientations = new Orientation[group.Count];

            for (int i = 0; i < group.Count; i++)
            {
                _heldGroupLocalOffsets[i] = group[i].Position - center;
                _heldBaseOrientations[i] = group[i].orientation.orientation.Value.GetCopy();
            }

            _heldUserRotOffset = bpRotation;
            _heldFlipX = 1f;
            _heldFlipY = 1f;
        }

        public void UpdateHeldParts(Vector2 mouseWorldPos, WorldGridOverlay grid)
        {
            if (!IsActive || _heldParts.Count == 0) return;

            Vector2 desiredCenter = mouseWorldPos + _heldGrabOffsetWorld;
            float groupAngle = grid.CurrentGridAngleDeg + _heldUserRotOffset;

            LastSnapped = WorldPartSnapper.SnapGroup(
                _heldParts,
                _heldGroupLocalOffsets,
                _heldBaseOrientations,
                desiredCenter,
                groupAngle,
                _heldFlipX,
                _heldFlipY,
                grid,
                _placedParts,
                _buildRoot != null ? _buildRoot.transform : null,
                out Vector2 snapPt);
            LastSnapPoint = snapPt;
            // NOTE: Never run MagnetModule.UpdateOccupied(placed + held) while dragging, or held parts mark target magnets occupied and cause 60fps snap/unsnap jitter!
        }

        public void DropHeldParts(bool destroy)
        {
            if (_heldParts.Count == 0) return;

            var parts = new List<Part>(_heldParts);
            ClearHeldState();
            LastSnapped = false;

            if (destroy)
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    _selectedParts.Remove(parts[i]);
                    DestroyPartSafe(parts[i]);
                }
                PlayDenySound();
            }
            else
            {
                for (int i = 0; i < parts.Count; i++)
                {
                    if (parts[i] != null && !_placedParts.Contains(parts[i]))
                        _placedParts.Add(parts[i]);
                }
                PlayDropSound();
            }

            UpdateStagedAdaptation();
        }

        // ---------- Vanilla Selection & Right-Drag AreaSelect ----------

        public void OnPartClicked(Part hitPart)
        {
            if (!IsActive || hitPart == null) return;

            // Exact vanilla BuildMenus.OnPartClick: toggle part in selection + double-click connected JointGroup
            if (_selectedParts.Contains(hitPart))
                _selectedParts.Remove(hitPart);
            else
                _selectedParts.Add(hitPart);

            PlayPickupSound();

            if (_lastClickTime + 0.3f > Time.unscaledTime && _lastClickedPart == hitPart)
            {
                TryToggleConnectedGroup(hitPart);
            }
            _lastClickTime = Time.unscaledTime;
            _lastClickedPart = hitPart;
        }

        private void TryToggleConnectedGroup(Part hitPart)
        {
            Part[] all = _placedParts.Where(p => p != null).ToArray();
            if (all.Length <= 1) return;

            List<PartJoint> joints = BuildJointsWorldSpace(all);
            new JointGroup(joints, all.ToList()).RecreateGroups(out List<JointGroup> groups);

            for (int i = 0; i < groups.Count; i++)
            {
                if (!groups[i].parts.Contains(hitPart)) continue;
                bool allSelected = groups[i].parts.All(p => _selectedParts.Contains(p));
                for (int j = 0; j < groups[i].parts.Count; j++)
                {
                    if (allSelected) _selectedParts.Remove(groups[i].parts[j]);
                    else _selectedParts.Add(groups[i].parts[j]);
                }
                break;
            }
        }

        public void DeselectAll()
        {
            _selectedParts.Clear();
        }

        public void SelectAll()
        {
            for (int i = 0; i < _placedParts.Count; i++)
            {
                if (_placedParts[i] != null)
                    _selectedParts.Add(_placedParts[i]);
            }
            if (_placedParts.Count > 0) PlayClickSound();
        }

        public void BeginAreaSelect(Vector2 worldPos)
        {
            AreaSelecting = true;
            AreaStartWorld = worldPos;
            AreaEndWorld = worldPos;
        }

        public void UpdateAreaSelect(Vector2 worldPos)
        {
            if (!AreaSelecting) return;
            AreaEndWorld = worldPos;
        }

        public void EndAreaSelect(float cameraAngleDeg)
        {
            if (!AreaSelecting) return;
            AreaSelecting = false;

            // Transform into camera-aligned space so right-drag box matches screen rectangle even on rotated Mars horizon
            Quaternion invCam = Quaternion.Euler(0f, 0f, -cameraAngleDeg);
            Vector2 s = invCam * AreaStartWorld;
            Vector2 e = invCam * AreaEndWorld;

            Vector2 min = new Vector2(Mathf.Min(s.x, e.x), Mathf.Min(s.y, e.y));
            Vector2 max = new Vector2(Mathf.Max(s.x, e.x), Mathf.Max(s.y, e.y));
            if ((max - min).sqrMagnitude < 0.04f) return;

            int newlySelected = 0;
            for (int i = 0; i < _placedParts.Count; i++)
            {
                Part p = _placedParts[i];
                if (p == null) continue;

                // Exact vanilla AreaSelect rule: all clickable PolygonData bounds must be inside selection box
                PolygonData[] clickPolys = p.GetModules<PolygonData>().Where(pd => pd.Click).ToArray();
                if (clickPolys.Length == 0) continue;

                bool allInside = true;
                for (int k = 0; k < clickPolys.Length; k++)
                {
                    Vector2[] verts = clickPolys[k].polygon.GetVerticesWorld(clickPolys[k].transform);
                    for (int v = 0; v < verts.Length; v++)
                    {
                        Vector2 rv = invCam * verts[v];
                        if (rv.x < min.x || rv.x > max.x || rv.y < min.y || rv.y > max.y)
                        {
                            allInside = false;
                            break;
                        }
                    }
                    if (!allInside) break;
                }

                if (allInside && _selectedParts.Add(p))
                    newlySelected++;
            }

            if (newlySelected > 0) PlayPickupSound();
        }

        public void CancelAreaSelect()
        {
            AreaSelecting = false;
        }

        // ---------- Vanilla Transform / Copy / Paste / Duplicate / Delete ----------

        public void RotateActive(float deltaDeg, WorldGridOverlay grid, Vector2 currentMouseWorld)
        {
            if (!IsActive) return;

            if (_heldParts.Count > 0)
            {
                _heldUserRotOffset = Mathf.Repeat(_heldUserRotOffset + deltaDeg, 360f);
                UpdateHeldParts(currentMouseWorld, grid);
                PlayClickSound();
                return;
            }

            Part[] sel = GetSelectedPlacedParts();
            if (sel.Length == 0) return;

            TransformSelectedInPlace(sel, grid, deltaDeg, 1f, 1f);
            UpdateStagedAdaptation();
            PlayClickSound();
        }

        public void FlipActive(bool horizontal, WorldGridOverlay grid, Vector2 currentMouseWorld)
        {
            if (!IsActive) return;

            if (_heldParts.Count > 0)
            {
                if (horizontal) _heldFlipX = -_heldFlipX;
                else _heldFlipY = -_heldFlipY;
                UpdateHeldParts(currentMouseWorld, grid);
                PlayClickSound();
                return;
            }

            Part[] sel = GetSelectedPlacedParts();
            if (sel.Length == 0) return;

            TransformSelectedInPlace(sel, grid, 0f, horizontal ? -1f : 1f, horizontal ? 1f : -1f);
            UpdateStagedAdaptation();
            PlayClickSound();
        }

        private void TransformSelectedInPlace(Part[] sel, WorldGridOverlay grid, float deltaDeg, float flipX, float flipY)
        {
            Vector2 pivotWorld;
            if (Part_Utility.GetBuildColliderBounds_WorldSpace(out Rect bounds, useLaunchBounds: false, sel))
            {
                Vector2 pivotGrid = grid.WorldToGridLocal(bounds.center);
                float roundStep = (flipX < 0f || flipY < 0f) ? 0.25f : 0.5f;
                pivotGrid = new Vector2(Mathf.Round(pivotGrid.x / roundStep) * roundStep, Mathf.Round(pivotGrid.y / roundStep) * roundStep);
                pivotWorld = grid.GridLocalToWorld(pivotGrid);
            }
            else
            {
                pivotWorld = sel[0].transform.position;
            }

            float gridAngle = grid.CurrentGridAngleDeg;
            float rad = deltaDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            Quaternion invGrid = Quaternion.Euler(0f, 0f, -gridAngle);
            Quaternion fwdGrid = Quaternion.Euler(0f, 0f, gridAngle);

            for (int i = 0; i < sel.Length; i++)
            {
                Part p = sel[i];
                Vector2 relGrid = invGrid * ((Vector2)p.transform.position - pivotWorld);
                Vector2 flipped = new Vector2(relGrid.x * flipX, relGrid.y * flipY);
                Vector2 rotated = new Vector2(flipped.x * cos - flipped.y * sin, flipped.x * sin + flipped.y * cos);
                Vector2 newWorldPos = pivotWorld + (Vector2)(fwdGrid * rotated);

                Orientation ori = p.orientation.orientation.Value;
                float relRot = Mathf.DeltaAngle(gridAngle, p.transform.eulerAngles.z);
                float newRelRot = ((flipX * flipY < 0f) ? -relRot : relRot) + deltaDeg;
                float newWorldRot = Mathf.Repeat(gridAngle + newRelRot, 360f);

                WorldPartSnapper.ApplyPartTransform(p, newWorldPos, newWorldRot, ori.x * flipX, ori.y * flipY, _buildRoot != null ? _buildRoot.transform : null);
            }
        }

        public void CopySelected(WorldGridOverlay grid)
        {
            if (!IsActive) return;
            Part[] sel = GetSelectedPlacedParts();
            if (sel.Length == 0) return;

            float baseAngle = grid.CurrentGridAngleDeg;
            Vector2 baseOrigin = sel[0].transform.position;
            Quaternion inv = Quaternion.Euler(0f, 0f, -baseAngle);

            _clipboard = new PartSave[sel.Length];
            for (int i = 0; i < sel.Length; i++)
            {
                Part p = sel[i];
                PartSave ps = new PartSave(p);
                ps.burns = null;
                ps.position = inv * ((Vector2)p.transform.position - baseOrigin);
                Orientation ori = p.orientation.orientation.Value;
                ps.orientation = new Orientation(ori.x, ori.y, Mathf.DeltaAngle(baseAngle, p.transform.eulerAngles.z));
                _clipboard[i] = ps;
            }
            _pasteOffset = 0.5f;
            PlayClickSound();
        }

        public void PasteClipboard(WorldGridOverlay grid, Vector2 mouseWorldPos)
        {
            if (!IsActive || _clipboard == null || _clipboard.Length == 0) return;

            if (_heldParts.Count > 0)
                DropHeldParts(destroy: false);

            EnsureBuildRoot();
            Part[] created = PartsLoader.CreateParts(_clipboard, _buildRoot.transform, "Default", OnPartNotOwned.Allow, out _);
            var valid = new List<Part>();
            for (int i = 0; i < created.Length; i++)
            {
                if (created[i] == null) continue;
                SetPartCollidersEnabled(created[i], false);
                created[i].SetSortingLayer("Default");
                created[i].orientation.ApplyOrientation();
                valid.Add(created[i]);
            }
            if (valid.Count == 0) return;

            _selectedParts.Clear();
            SetupHeldGroupFromBlueprintParts(valid, 0f);
            _heldGrabOffsetWorld = Vector2.zero;
            UpdateHeldParts(mouseWorldPos + (Vector2)(Quaternion.Euler(0f, 0f, grid.CurrentGridAngleDeg) * new Vector2(_pasteOffset, _pasteOffset)), grid);
            _pasteOffset += 0.5f;
            PlayPickupSound();
        }

        public void DuplicateSelected(WorldGridOverlay grid, Vector2 mouseWorldPos)
        {
            CopySelected(grid);
            PasteClipboard(grid, mouseWorldPos);
        }

        public void DeleteActive()
        {
            if (!IsActive) return;

            if (_heldParts.Count > 0)
            {
                DropHeldParts(destroy: true);
                return;
            }

            Part[] sel = GetSelectedPlacedParts();
            if (sel.Length == 0) return;

            for (int i = 0; i < sel.Length; i++)
            {
                _placedParts.Remove(sel[i]);
                _selectedParts.Remove(sel[i]);
                DestroyPartSafe(sel[i]);
            }

            UpdateStagedAdaptation();
            PlayDenySound();
        }

        public void ClearAllPlaced()
        {
            if (!IsActive) return;
            if (_heldParts.Count > 0)
                DropHeldParts(destroy: true);
            DestroyAllStagedParts();
            _selectedParts.Clear();
            PlayDenySound();
        }

        // ---------- Blueprint Save Support ----------

        public bool CanCreateBlueprint()
        {
            if (_placedParts.Count > 0) return true;
            if (PlayerController.main != null && PlayerController.main.player.Value is Rocket r && r.partHolder != null && r.partHolder.parts.Count > 0)
                return true;
            return false;
        }

        public Blueprint CreateBlueprintForSave()
        {
            Part[] sourceParts = null;
            float baseAngle = 0f;
            Vector2 baseOrigin = Vector2.zero;

            if (_placedParts.Count > 0)
            {
                sourceParts = _placedParts.Where(p => p != null).ToArray();
                if (sourceParts.Length > 0)
                    baseOrigin = sourceParts[0].transform.position;
            }
            else if (PlayerController.main != null && PlayerController.main.player.Value is Rocket r && r.partHolder != null && r.partHolder.parts.Count > 0)
            {
                sourceParts = r.partHolder.parts.Where(p => p != null).ToArray();
                baseOrigin = r.partHolder.transform.position;
                baseAngle = r.partHolder.transform.eulerAngles.z;
            }

            if (sourceParts == null || sourceParts.Length == 0) return null;

            Quaternion invRot = Quaternion.Euler(0f, 0f, -baseAngle);
            var saves = new PartSave[sourceParts.Length];
            for (int i = 0; i < sourceParts.Length; i++)
            {
                Part p = sourceParts[i];
                PartSave ps = new PartSave(p);
                ps.position = invRot * ((Vector2)p.transform.position - baseOrigin);
                Orientation ori = p.orientation.orientation.Value;
                ps.orientation = new Orientation(ori.x, ori.y, Mathf.DeltaAngle(baseAngle, p.transform.eulerAngles.z));
                saves[i] = ps;
            }

            return new Blueprint(saves, Array.Empty<StageSave>(), 0f, 0f, true);
        }

        // ---------- Commit to Live Rockets ----------

        private void CommitPlacedParts()
        {
            Part[] parts = _placedParts.Where(p => p != null).ToArray();
            _placedParts.Clear();
            if (parts.Length == 0) return;

            for (int i = 0; i < parts.Length; i++)
                SetPartCollidersEnabled(parts[i], true);

            AdaptModule.UpdateAdaptation(parts);

            List<PartJoint> worldJoints = BuildJointsWorldSpace(parts);
            JointGroup allGroup = new JointGroup(worldJoints, parts.ToList());
            allGroup.RecreateGroups(out List<JointGroup> groups);

            Planet spawnPlanet = GetSpawnPlanet();
            Double2 spawnVelocity = GetSpawnVelocity();
            bool realtimePhysics = WorldTime.main != null && WorldTime.main.realtimePhysics.Value;

            int spawnedRockets = 0;
            int mergedGroups = 0;

            for (int g = 0; g < groups.Count; g++)
            {
                JointGroup group = groups[g];
                if (group.parts == null || group.parts.Count == 0) continue;

                if (TryMergeIntoExistingRocket(group))
                {
                    mergedGroups++;
                    continue;
                }

                Rocket spawned = SpawnStandaloneRocket(group, spawnPlanet, spawnVelocity, realtimePhysics);
                if (spawned != null)
                    spawnedRockets++;
            }

            PlayDropSound();
            Log.Info($"Committed {parts.Length} parts -> {spawnedRockets} new rocket(s), {mergedGroups} merged group(s)");
        }

        private bool TryMergeIntoExistingRocket(JointGroup group)
        {
            if (GameManager.main == null || GameManager.main.rockets == null) return false;

            Rocket targetRocket = null;
            List<(Part existingPart, Part newPart)> contacts = new List<(Part, Part)>();

            for (int rIdx = 0; rIdx < GameManager.main.rockets.Count; rIdx++)
            {
                Rocket r = GameManager.main.rockets[rIdx];
                if (r == null || r.partHolder == null || !r.physics.loader.Loaded) continue;

                List<(Part, Part)> found = FindContactsWithRocket(group.parts, r);
                if (found.Count > 0)
                {
                    targetRocket = r;
                    contacts = found;
                    break;
                }
            }

            if (targetRocket == null || contacts.Count == 0) return false;

            Vector2 oldWorldCoM = targetRocket.rb2d.worldCenterOfMass;
            Transform holder = targetRocket.partHolder.transform;
            float rocketAngle = holder.eulerAngles.z;

            for (int i = 0; i < group.parts.Count; i++)
            {
                Part p = group.parts[i];
                Vector2 worldPos = p.transform.position;
                float worldRot = p.transform.eulerAngles.z;
                Orientation oldOri = p.orientation.orientation.Value;

                Vector2 localPos = holder.InverseTransformPoint(worldPos);
                float localRot = Mathf.DeltaAngle(rocketAngle, worldRot);

                p.transform.SetParent(holder, false);
                p.Position = localPos;
                p.orientation.orientation.Value = new Orientation(oldOri.x, oldOri.y, localRot);
                p.orientation.ApplyOrientation();
                p.SetSortingLayer("Default");

                targetRocket.jointsGroup.parts.Add(p);
            }

            for (int i = 0; i < group.joints.Count; i++)
            {
                PartJoint j = group.joints[i];
                targetRocket.jointsGroup.AddJoint(new PartJoint(j.a, j.b, j.b.Position - j.a.Position));
            }

            for (int i = 0; i < contacts.Count; i++)
            {
                Part existing = contacts[i].existingPart;
                Part added = contacts[i].newPart;
                targetRocket.jointsGroup.AddJoint(new PartJoint(existing, added, added.Position - existing.Position));
            }

            targetRocket.SetParts(targetRocket.jointsGroup.parts.ToArray());
            targetRocket.EnableCollisionImmunity(0.25f);
            AdaptModule.UpdateAdaptation(targetRocket.partHolder.GetArray());

            if (targetRocket.isPlayer.Value && PlayerController.main != null)
            {
                PlayerController.main.SetOffset(oldWorldCoM - targetRocket.rb2d.worldCenterOfMass, 0.6f);
            }

            return true;
        }

        private Rocket SpawnStandaloneRocket(JointGroup group, Planet planet, Double2 velocity, bool realtimePhysics)
        {
            if (_createRocketMethod == null)
            {
                _createRocketMethod = AccessTools.Method(typeof(RocketManager), "CreateRocket");
                if (_createRocketMethod == null)
                {
                    Log.Error("Could not find RocketManager.CreateRocket via reflection");
                    return null;
                }
            }

            Vector2 worldCoM = Vector2.zero;
            float totalMass = 0f;
            for (int i = 0; i < group.parts.Count; i++)
            {
                Part p = group.parts[i];
                float m = Mathf.Max(0.001f, p.mass.Value);
                worldCoM += (Vector2)p.transform.TransformPoint(p.centerOfMass.Value) * m;
                totalMass += m;
            }
            worldCoM /= Mathf.Max(0.001f, totalMass);

            Part rootPart = group.parts[0];
            Vector2 rootWorldPos = rootPart.transform.position;
            float rocketAngle = rootPart.transform.eulerAngles.z;
            Quaternion invRot = Quaternion.Euler(0f, 0f, -rocketAngle);

            for (int i = 0; i < group.parts.Count; i++)
            {
                Part p = group.parts[i];
                Vector2 relWorld = (Vector2)p.transform.position - rootWorldPos;
                Vector2 localPos = invRot * relWorld;
                float localRot = Mathf.DeltaAngle(rocketAngle, p.transform.eulerAngles.z);
                Orientation oldOri = p.orientation.orientation.Value;

                p.transform.SetParent(null, false);
                p.Position = localPos;
                p.orientation.orientation.Value = new Orientation(oldOri.x, oldOri.y, localRot);
                p.orientation.ApplyOrientation();
                p.SetSortingLayer("Default");
            }

            var localJoints = new List<PartJoint>(group.joints.Count);
            for (int i = 0; i < group.joints.Count; i++)
            {
                PartJoint j = group.joints[i];
                localJoints.Add(new PartJoint(j.a, j.b, j.b.Position - j.a.Position));
            }
            var finalGroup = new JointGroup(localJoints, new List<Part>(group.parts));

            Location spawnLocation = new Location(planet, WorldView.ToGlobalPosition(worldCoM), velocity);
            Func<Rocket, Location> locGetter = (Rocket _) => spawnLocation;

            Rocket rocket = (Rocket)_createRocketMethod.Invoke(null, new object[]
            {
                finalGroup, "", false, 0.5f, false, rocketAngle, 0f, locGetter, realtimePhysics
            });

            if (rocket != null)
            {
                rocket.stats.Load(-1);
                rocket.EnableCollisionImmunity(0.25f);
            }

            return rocket;
        }

        // ---------- Helpers ----------

        private Part[] GetSelectedPlacedParts()
        {
            return _selectedParts.Where(p => p != null && _placedParts.Contains(p)).ToArray();
        }

        private void ClearHeldState()
        {
            _heldParts.Clear();
            _heldGroupLocalOffsets = Array.Empty<Vector2>();
            _heldBaseOrientations = Array.Empty<Orientation>();
            _heldGrabOffsetWorld = Vector2.zero;
        }

        private static List<PartJoint> BuildJointsWorldSpace(Part[] parts)
        {
            var joints = new List<PartJoint>();
            var surfaces = new Line2[parts.Length][];
            var polys = new ConvexPolygon[parts.Length][];
            var isFront = new bool[parts.Length];

            for (int i = 0; i < parts.Length; i++)
            {
                surfaces[i] = parts[i].GetAttachmentSurfacesWorld();
                polys[i] = parts[i].GetBuildColliderPolygons(forAttach: true).Item1;
                isFront[i] = parts[i].IsFront();
            }

            for (int i = 0; i < parts.Length; i++)
            {
                for (int j = i + 1; j < parts.Length; j++)
                {
                    if (isFront[i] != isFront[j]) continue;

                    bool connected = false;
                    if (surfaces[i] != null && surfaces[j] != null && surfaces[i].Length > 0 && surfaces[j].Length > 0)
                        connected = SurfaceUtility.SurfacesConnect(surfaces[i], surfaces[j], out _, out _);

                    if (!connected && polys[i] != null && polys[j] != null && polys[i].Length > 0 && polys[j].Length > 0)
                        connected = Polygon.Intersect(polys[i], polys[j], -0.08f);

                    if (connected)
                        joints.Add(new PartJoint(parts[i], parts[j], parts[j].Position - parts[i].Position));
                }
            }
            return joints;
        }

        private static List<(Part existingPart, Part newPart)> FindContactsWithRocket(List<Part> newParts, Rocket rocket)
        {
            var contacts = new List<(Part, Part)>();
            var existingParts = rocket.partHolder.parts;
            if (existingParts == null || existingParts.Count == 0) return contacts;

            for (int i = 0; i < newParts.Count; i++)
            {
                Part np = newParts[i];
                Line2[] npSurfaces = np.GetAttachmentSurfacesWorld();
                var npCol = np.GetBuildColliderPolygons(forAttach: true);
                bool npFront = np.IsFront();

                for (int j = 0; j < existingParts.Count; j++)
                {
                    Part ep = existingParts[j];
                    if (ep == null || ep.IsFront() != npFront) continue;
                    if (((Vector2)np.transform.position - (Vector2)ep.transform.position).sqrMagnitude > 400f) continue;

                    bool connected = false;
                    Line2[] epSurfaces = ep.GetAttachmentSurfacesWorld();
                    if (npSurfaces != null && epSurfaces != null && npSurfaces.Length > 0 && epSurfaces.Length > 0)
                        connected = SurfaceUtility.SurfacesConnect(npSurfaces, epSurfaces, out _, out _);

                    if (!connected)
                    {
                        var epCol = ep.GetBuildColliderPolygons(forAttach: true);
                        if (npCol.Item1 != null && epCol.Item1 != null && npCol.Item1.Length > 0 && epCol.Item1.Length > 0)
                            connected = Polygon.Intersect(npCol.Item1, epCol.Item1, -0.08f);
                    }

                    if (connected)
                        contacts.Add((ep, np));
                }
            }
            return contacts;
        }

        private Part RaycastPlacedParts(Vector2 worldPos)
        {
            if (_placedParts.Count == 0) return null;
            Part[] arr = _placedParts.ToArray();
            if (Part_Utility.RaycastParts(arr, worldPos, 0.35f, out PartHit hit) && hit != null && hit.part != null)
                return hit.part;

            for (int i = arr.Length - 1; i >= 0; i--)
            {
                Part p = arr[i];
                if (p == null) continue;
                if (Part_Utility.GetBuildColliderBounds_WorldSpace(out Rect b, useLaunchBounds: false, p))
                {
                    Rect expanded = new Rect(b.x - 0.12f, b.y - 0.12f, b.width + 0.24f, b.height + 0.24f);
                    if (expanded.Contains(worldPos))
                        return p;
                }
            }
            return null;
        }

        private static Vector2 ComputePartLocalCenter(Part part)
        {
            if (Part_Utility.GetBuildColliderBounds_WorldSpace(out Rect b, useLaunchBounds: false, part))
            {
                Vector3 localCenter = part.transform.InverseTransformPoint(b.center);
                return new Vector2(localCenter.x, localCenter.y);
            }
            return Vector2.zero;
        }

        private void PrepareStagedPart(Part part)
        {
            part.transform.SetParent(_buildRoot.transform, false);
            part.transform.localPosition = Vector3.zero;
            part.SetSortingLayer("Default");
            SetPartCollidersEnabled(part, false);
        }

        private static void SetPartCollidersEnabled(Part part, bool enabled)
        {
            if (part == null) return;
            Collider2D[] cols = part.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < cols.Length; i++)
                if (cols[i] != null) cols[i].enabled = enabled;
        }

        private void UpdatePlacedAdaptation()
        {
            if (_placedParts.Count == 0) return;
            try
            {
                Part[] arr = _placedParts.Where(p => p != null).ToArray();
                if (arr.Length == 0) return;
                AdaptModule.UpdateAdaptation(arr);
                MagnetModule.UpdateOccupied(arr);
            }
            catch { }
        }

        private void UpdateHeldAdaptation()
        {
            if (_heldParts.Count == 0) return;
            try
            {
                Part[] arr = _heldParts.Where(p => p != null).ToArray();
                if (arr.Length == 0) return;
                AdaptModule.UpdateAdaptation(arr);
                MagnetModule.UpdateOccupied(arr);
            }
            catch { }
        }

        private static void RefreshNearbyRocketMagnets()
        {
            if (GameManager.main == null || GameManager.main.rockets == null) return;
            try
            {
                for (int i = 0; i < GameManager.main.rockets.Count; i++)
                {
                    Rocket r = GameManager.main.rockets[i];
                    if (r == null || r.partHolder == null || !r.physics.loader.Loaded) continue;
                    MagnetModule.UpdateOccupied(r.partHolder.GetArray());
                }
            }
            catch { }
        }

        private void UpdateStagedAdaptation()
        {
            UpdatePlacedAdaptation();
        }

        private void EnsureBuildRoot()
        {
            if (_buildRoot == null)
            {
                _buildRoot = new GameObject("WorldBuild_StagedRoot");
                _buildRoot.transform.position = Vector3.zero;
            }
        }

        private void InitializeAnchor(WorldGridOverlay grid)
        {
            Player p = PlayerController.main != null ? PlayerController.main.player.Value : null;
            if (p != null && p.location != null)
            {
                _anchorLocal = WorldView.ToLocalPosition(p.location.position.Value);
                _trackedPlayer = p;
                _lastTrackedPlayerPos = _anchorLocal;
                _hasTrackedPlayerPos = true;
            }
            else if (WorldView.main != null && WorldView.main.worldCamera != null)
            {
                _anchorLocal = WorldView.main.worldCamera.position.Value;
                _trackedPlayer = null;
                _hasTrackedPlayerPos = false;
            }
            else
            {
                _anchorLocal = Vector2.zero;
                _trackedPlayer = null;
                _hasTrackedPlayerPos = false;
            }

            if (WorldView.main != null)
                grid.SetLockedAnchorGlobal(WorldView.ToGlobalPosition(_anchorLocal));
        }

        private void SubscribeOriginOffset()
        {
            if (_subscribedOriginOffset || WorldView.main == null) return;
            WorldView.main.onPositionOffset = (Action<Vector2>)Delegate.Combine(
                WorldView.main.onPositionOffset,
                new Action<Vector2>(OnWorldPositionOffset));
            _subscribedOriginOffset = true;
        }

        private void UnsubscribeOriginOffset()
        {
            if (!_subscribedOriginOffset) return;
            if (WorldView.main != null)
            {
                WorldView.main.onPositionOffset = (Action<Vector2>)Delegate.Remove(
                    WorldView.main.onPositionOffset,
                    new Action<Vector2>(OnWorldPositionOffset));
            }
            _subscribedOriginOffset = false;
        }

        private void OnWorldPositionOffset(Vector2 offset)
        {
            if (_buildRoot != null)
                _buildRoot.transform.position += new Vector3(offset.x, offset.y, 0f);
            _anchorLocal += offset;
            if (_hasTrackedPlayerPos)
                _lastTrackedPlayerPos += offset;
        }

        private static Planet GetSpawnPlanet()
        {
            Player p = PlayerController.main != null ? PlayerController.main.player.Value : null;
            if (p != null && p.location != null && p.location.planet.Value != null)
                return p.location.planet.Value;
            if (WorldView.main != null && WorldView.main.ViewLocation != null && WorldView.main.ViewLocation.planet != null)
                return WorldView.main.ViewLocation.planet;
            return Base.planetLoader.spaceCenter.LaunchPadLocation.planet;
        }

        private static Double2 GetSpawnVelocity()
        {
            Player p = PlayerController.main != null ? PlayerController.main.player.Value : null;
            if (p != null && p.location != null)
            {
                Double2 vel = p.location.velocity.Value;
                if (vel.sqrMagnitude < 0.25) return Double2.zero;
                return vel;
            }
            return Double2.zero;
        }

        private void DestroyAllStagedParts()
        {
            for (int i = 0; i < _placedParts.Count; i++)
                DestroyPartSafe(_placedParts[i]);
            _placedParts.Clear();
        }

        private static void DestroyPartSafe(Part part)
        {
            if (part == null) return;
            try
            {
                part.DestroyPart(createExplosion: false, updateJoints: false, DestructionReason.Intentional);
            }
            catch
            {
                if (part != null && part.gameObject != null)
                    UnityEngine.Object.Destroy(part.gameObject);
            }
        }

        private static void PlayClickSound()
        {
            try { if (SoundPlayer.main != null && SoundPlayer.main.clickSound != null) SoundPlayer.main.clickSound.Play(); } catch { }
        }

        private static void PlayPickupSound()
        {
            try { if (SoundPlayer.main != null && SoundPlayer.main.pickupSound != null) SoundPlayer.main.pickupSound.Play(); } catch { }
        }

        private static void PlayDropSound()
        {
            try { if (SoundPlayer.main != null && SoundPlayer.main.dropSound != null) SoundPlayer.main.dropSound.Play(); } catch { }
        }

        private static void PlayDenySound()
        {
            try { if (SoundPlayer.main != null && SoundPlayer.main.denySound != null) SoundPlayer.main.denySound.Play(); } catch { }
        }
    }
}
