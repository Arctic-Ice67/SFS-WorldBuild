using System.Collections.Generic;
using System.Linq;
using SFS;
using SFS.Parts;
using SFS.Parts.Modules;
using SFS.World;
using UnityEngine;

namespace WorldBuildMod
{
    /// <summary>
    /// Strictly follows vanilla SFS HoldGrid snapping rules:
    /// 1) MagnetModule.GetAllSnapOffsets (0.75m radius) with collision testing (-0.08f margin)
    /// 2) Attachment surface alignment snap (0.25m increments) for tilted crafts / non-magnet parts
    /// 3) Collision-avoiding 0.5m grid snap with 4-way cardinal fallback (exact HoldGrid.GetSnapPosition_Old)
    /// </summary>
    internal static class WorldPartSnapper
    {
        private const float GridStep = 0.5f;
        private const float SurfaceStep = 0.25f;
        private const float MagnetSnapDistance = 0.75f;
        private const float MaxSurfaceSnapDist = 0.65f;
        private const float MaxSurfaceSnapDistSqr = MaxSurfaceSnapDist * MaxSurfaceSnapDist;
        private const float NearbyRocketSearchDist = 60f;

        private struct SurfaceSnapCandidate
        {
            public float Score;
            public Vector2 TargetPoint;
            public Vector2 AnchorPoint;
            public float DeltaAngleDeg;
        }

        public static bool SnapGroup(
            List<Part> heldParts,
            Vector2[] groupLocalOffsets,
            Orientation[] baseOrientations,
            Vector2 rawGroupCenterWorld,
            float groupAngleDeg,
            float groupFlipX,
            float groupFlipY,
            WorldGridOverlay grid,
            List<Part> stagedParts,
            Transform buildRoot,
            out Vector2 snapHighlightPos)
        {
            snapHighlightPos = Vector2.zero;
            if (heldParts == null || heldParts.Count == 0) return false;

            // 1. Place held group at raw (unrounded) world center first
            ApplyGroupTransform(heldParts, groupLocalOffsets, baseOrientations, rawGroupCenterWorld, groupAngleDeg, groupFlipX, groupFlipY, buildRoot);

            // Collect target parts (other staged parts + nearby loaded rockets)
            List<Part> targetParts = CollectTargetParts(heldParts, rawGroupCenterWorld, stagedParts);
            bool allowClipping = SandboxSettings.main != null && SandboxSettings.main.settings.partClipping;
            ConvexPolygon[] targetColliders = (!allowClipping && targetParts.Count > 0)
                ? Part_Utility.GetBuildColliderPolygons(targetParts.ToArray()).normal
                : null;

            // 2. Vanilla Stage 1: MagnetModule.GetAllSnapOffsets (exact HoldGrid.GetSnapPosition_Old lines 332-348)
            if (targetParts.Count > 0)
            {
                MagnetModule[] heldMagnets = CollectMagnets(heldParts);
                if (heldMagnets.Length > 0 && heldMagnets.Length <= 8)
                {
                    MagnetModule[] targetMagnets = CollectMagnets(targetParts);
                    if (targetMagnets.Length > 0)
                    {
                        List<Vector2> offsets = MagnetModule.GetAllSnapOffsets(heldMagnets, targetMagnets, MagnetSnapDistance);
                        if (offsets != null && offsets.Count > 0)
                        {
                            offsets.Sort((a, b) => a.sqrMagnitude.CompareTo(b.sqrMagnitude));
                            for (int i = 0; i < offsets.Count; i++)
                            {
                                Vector2 candidateCenter = rawGroupCenterWorld + offsets[i];
                                ApplyGroupTransform(heldParts, groupLocalOffsets, baseOrientations, candidateCenter, groupAngleDeg, groupFlipX, groupFlipY, buildRoot);
                                if (allowClipping || !TestGroupCollision(heldParts, targetColliders))
                                {
                                    snapHighlightPos = candidateCenter;
                                    return true;
                                }
                            }
                            // Restore raw if all magnet candidates collided
                            ApplyGroupTransform(heldParts, groupLocalOffsets, baseOrientations, rawGroupCenterWorld, groupAngleDeg, groupFlipX, groupFlipY, buildRoot);
                        }
                    }
                }
            }

            // 3. Stage 2: Surface snap ONLY against differently-rotated targets (e.g. tilted rockets)
            // so it never fights vanilla MagnetModule + 0.5m grid snap on aligned parts
            if (heldParts.Count == 1 && targetParts.Count > 0)
            {
                Part held = heldParts[0];
                if (TrySurfaceSnapRotatedOnly(held, groupAngleDeg, groupFlipX, groupFlipY, targetParts, targetColliders, allowClipping, buildRoot, out Vector2 surfPt))
                {
                    snapHighlightPos = surfPt;
                    return true;
                }
            }

            // 4. Vanilla Stage 3: Collision-avoiding 0.5m Grid Snap (exact HoldGrid.GetSnapPosition_Old lines 349-378)
            Vector2 rawGridLocal = grid.WorldToGridLocal(rawGroupCenterWorld);
            Vector2 snappedLocal = RoundToHalf(rawGridLocal);
            Vector2 snappedWorld = grid.GridLocalToWorld(snappedLocal);

            ApplyGroupTransform(heldParts, groupLocalOffsets, baseOrientations, snappedWorld, groupAngleDeg, groupFlipX, groupFlipY, buildRoot);
            if (allowClipping || targetColliders == null || targetColliders.Length == 0 || !TestGroupCollision(heldParts, targetColliders))
            {
                return false;
            }

            // Try 4 cardinal neighbors in grid space (0.4m nudge rounded to 0.5m, exact vanilla logic)
            Vector2[] candidatesLocal = new Vector2[]
            {
                RoundToHalf(rawGridLocal + Vector2.left * 0.4f),
                RoundToHalf(rawGridLocal + Vector2.right * 0.4f),
                RoundToHalf(rawGridLocal + Vector2.up * 0.4f),
                RoundToHalf(rawGridLocal + Vector2.down * 0.4f)
            };

            Vector2 bestWorld = snappedWorld;
            float bestDistSqr = float.PositiveInfinity;
            for (int i = 0; i < candidatesLocal.Length; i++)
            {
                Vector2 cw = grid.GridLocalToWorld(candidatesLocal[i]);
                float dSqr = (cw - rawGroupCenterWorld).sqrMagnitude;
                if (dSqr >= bestDistSqr) continue;

                ApplyGroupTransform(heldParts, groupLocalOffsets, baseOrientations, cw, groupAngleDeg, groupFlipX, groupFlipY, buildRoot);
                if (!TestGroupCollision(heldParts, targetColliders))
                {
                    bestDistSqr = dSqr;
                    bestWorld = cw;
                }
            }

            ApplyGroupTransform(heldParts, groupLocalOffsets, baseOrientations, bestWorld, groupAngleDeg, groupFlipX, groupFlipY, buildRoot);
            return false;
        }

        public static List<Vector2> CollectUnoccupiedMagnetPoints(List<Part> stagedParts, List<Part> heldParts, Vector2 centerWorld)
        {
            var pts = new List<Vector2>();
            if (heldParts == null || heldParts.Count == 0) return pts;

            // Only show magnets when held parts actually have MagnetModule (exact vanilla HoldGrid.Draw line 397)
            MagnetModule[] heldMagnets = CollectMagnets(heldParts);
            if (heldMagnets.Length == 0) return pts;

            AddPoints(heldMagnets, pts);

            List<Part> targets = CollectTargetParts(heldParts, centerWorld, stagedParts);
            MagnetModule[] targetMagnets = CollectMagnets(targets);
            AddPoints(targetMagnets, pts);
            return pts;
        }

        private static void AddPoints(MagnetModule[] modules, List<Vector2> output)
        {
            for (int i = 0; i < modules.Length; i++)
            {
                MagnetModule m = modules[i];
                if (m == null || m.points == null) continue;
                for (int j = 0; j < m.points.Length; j++)
                {
                    MagnetModule.Point pt = m.points[j];
                    if (pt != null && !pt.occupied)
                    {
                        output.Add(m.transform.TransformPoint(pt.position.Value));
                    }
                }
            }
        }

        private static bool TrySurfaceSnapRotatedOnly(
            Part heldPart,
            float baseAngleDeg,
            float flipX,
            float flipY,
            List<Part> targetParts,
            ConvexPolygon[] targetColliders,
            bool allowClipping,
            Transform buildRoot,
            out Vector2 snapPt)
        {
            snapPt = Vector2.zero;
            Line2[] heldSurfaces = heldPart.GetAttachmentSurfacesWorld();
            if (heldSurfaces == null || heldSurfaces.Length == 0) return false;

            var candidates = new List<SurfaceSnapCandidate>();
            for (int t = 0; t < targetParts.Count; t++)
            {
                Part tp = targetParts[t];
                if (tp == null) continue;

                // Only engage surface-rotation snap for targets tilted relative to current build grid (mod 90 deg)
                float modDiff = Mathf.Abs(Mathf.DeltaAngle(baseAngleDeg, tp.transform.eulerAngles.z)) % 90f;
                if (modDiff > 45f) modDiff = 90f - modDiff;
                if (modDiff < 2.0f) continue;

                Line2[] targetSurfaces = tp.GetAttachmentSurfacesWorld();
                if (targetSurfaces == null || targetSurfaces.Length == 0) continue;

                for (int h = 0; h < heldSurfaces.Length; h++)
                {
                    Line2 heldLine = heldSurfaces[h];
                    heldLine.Flip();
                    for (int s = 0; s < targetSurfaces.Length; s++)
                        ProcessSurfacePair(candidates, targetSurfaces[s], heldLine);
                }
            }

            if (candidates.Count == 0) return false;
            candidates.Sort((a, b) => a.Score.CompareTo(b.Score));

            Vector2 savedPos = heldPart.transform.position;
            float savedAngle = baseAngleDeg;

            for (int i = 0; i < candidates.Count; i++)
            {
                SurfaceSnapCandidate cand = candidates[i];
                float newAngle = savedAngle + cand.DeltaAngleDeg;
                Vector2 relFromAnchor = savedPos - cand.AnchorPoint;
                Vector2 newOrigin = cand.TargetPoint + Rotate2D(relFromAnchor, cand.DeltaAngleDeg);

                ApplyPartTransform(heldPart, newOrigin, newAngle, flipX, flipY, buildRoot);
                if (allowClipping || targetColliders == null || targetColliders.Length == 0)
                {
                    snapPt = cand.TargetPoint;
                    return true;
                }

                ConvexPolygon[] heldPolys = heldPart.GetBuildColliderPolygons().Item1;
                if (heldPolys == null || heldPolys.Length == 0 || !Polygon.Intersect(heldPolys, targetColliders, -0.08f))
                {
                    snapPt = cand.TargetPoint;
                    return true;
                }
            }

            ApplyPartTransform(heldPart, savedPos, savedAngle, flipX, flipY, buildRoot);
            return false;
        }

        private static bool TestGroupCollision(List<Part> heldParts, ConvexPolygon[] targetColliders)
        {
            if (targetColliders == null || targetColliders.Length == 0) return false;
            ConvexPolygon[] heldPolys = Part_Utility.GetBuildColliderPolygons(heldParts.ToArray()).normal;
            if (heldPolys == null || heldPolys.Length == 0) return false;
            return Polygon.Intersect(heldPolys, targetColliders, -0.08f);
        }

        private static MagnetModule[] CollectMagnets(List<Part> parts)
        {
            var list = new List<MagnetModule>();
            for (int i = 0; i < parts.Count; i++)
            {
                Part p = parts[i];
                if (p == null) continue;
                MagnetModule[] mods = p.GetModules<MagnetModule>();
                if (mods != null && mods.Length > 0)
                    list.AddRange(mods);
            }
            return list.ToArray();
        }

        private static List<Part> CollectTargetParts(List<Part> excludeList, Vector2 centerWorld, List<Part> stagedParts)
        {
            var exclude = new HashSet<Part>(excludeList);
            var result = new List<Part>();
            float maxSqr = NearbyRocketSearchDist * NearbyRocketSearchDist;

            if (stagedParts != null)
            {
                for (int i = 0; i < stagedParts.Count; i++)
                {
                    Part p = stagedParts[i];
                    if (p == null || exclude.Contains(p)) continue;
                    if (((Vector2)p.transform.position - centerWorld).sqrMagnitude <= maxSqr)
                        result.Add(p);
                }
            }

            if (GameManager.main != null && GameManager.main.rockets != null)
            {
                for (int i = 0; i < GameManager.main.rockets.Count; i++)
                {
                    Rocket r = GameManager.main.rockets[i];
                    if (r == null || r.partHolder == null || !r.physics.loader.Loaded) continue;
                    if (((Vector2)r.partHolder.transform.position - centerWorld).sqrMagnitude > maxSqr * 4f) continue;

                    var parts = r.partHolder.parts;
                    for (int j = 0; j < parts.Count; j++)
                    {
                        Part p = parts[j];
                        if (p == null || exclude.Contains(p)) continue;
                        if (((Vector2)p.transform.position - centerWorld).sqrMagnitude <= maxSqr)
                            result.Add(p);
                    }
                }
            }

            return result;
        }

        private static void ProcessSurfacePair(List<SurfaceSnapCandidate> moves, Line2 lineBuild, Line2 lineHold)
        {
            Vector2 dirBuild = lineBuild.Size;
            Vector2 dirHold = lineHold.Size;
            float magBuild = dirBuild.magnitude;
            float magHold = dirHold.magnitude;
            if (magBuild < 0.01f || magHold < 0.01f) return;

            Vector2 normBuild = dirBuild / magBuild;
            Vector2 normHold = dirHold / magHold;
            if (Vector2.Dot(normBuild, normHold) < 0.85f) return;

            Line spanBuild = new Line(0f, magBuild);
            float tStart = Math_Utility.GetClosestPointOnLine(lineBuild.start, lineBuild.end, lineHold.start) * magBuild;
            float tEnd = Math_Utility.GetClosestPointOnLine(lineBuild.start, lineBuild.end, lineHold.end) * magBuild;
            Line spanHold = new Line(tStart, tEnd);

            float overlapStart = Mathf.Max(Mathf.Min(spanHold.start, spanHold.end), spanBuild.start);
            float overlapEnd = Mathf.Min(Mathf.Max(spanHold.start, spanHold.end), spanBuild.end);
            if (overlapEnd - overlapStart <= 0.10f) return;

            float overlapCenter = (overlapStart + overlapEnd) * 0.5f;
            Vector2 ptOnBuild = lineBuild.start + normBuild * overlapCenter;
            float u = Mathf.Abs(spanHold.end - spanHold.start) > 1e-4f
                ? (overlapCenter - spanHold.start) / (spanHold.end - spanHold.start)
                : 0.5f;
            Vector2 ptOnHold = Vector2.LerpUnclamped(lineHold.start, lineHold.end, u);

            if ((ptOnBuild - ptOnHold).sqrMagnitude > MaxSurfaceSnapDistSqr) return;

            float centerDiff = spanBuild.Center - spanHold.Center;
            bool flag = centerDiff > 0f;
            bool holdLonger = magHold > magBuild;
            bool useStart = holdLonger ? !flag : flag;

            float rawOffset = useStart ? (spanHold.start - spanBuild.start) : (spanHold.end - spanBuild.end);
            float maxSlide = Mathf.Round((Mathf.Min(magBuild, magHold) - 0.15f) / SurfaceStep) * SurfaceStep;
            float sign = (useStart == holdLonger) ? 1f : -1f;
            float clampedOffset = Mathf.Min(rawOffset * sign, Mathf.Max(0f, maxSlide)) * sign;
            float snappedOffset = Mathf.Round(clampedOffset / SurfaceStep) * SurfaceStep;

            Vector2 targetPt = (useStart ? lineBuild.start : lineBuild.end) + normBuild * snappedOffset;
            Vector2 anchorPt = useStart ? lineHold.start : lineHold.end;
            float deltaAngle = Mathf.DeltaAngle(dirHold.AngleDegrees(), dirBuild.AngleDegrees());

            moves.Add(new SurfaceSnapCandidate
            {
                Score = (targetPt - anchorPt).sqrMagnitude,
                TargetPoint = targetPt,
                AnchorPoint = anchorPt,
                DeltaAngleDeg = deltaAngle
            });
        }

        public static void ApplyGroupTransform(
            List<Part> heldParts,
            Vector2[] groupLocalOffsets,
            Orientation[] baseOrientations,
            Vector2 groupWorldCenter,
            float groupAngleDeg,
            float groupFlipX,
            float groupFlipY,
            Transform buildRoot)
        {
            float rad = groupAngleDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);

            for (int i = 0; i < heldParts.Count; i++)
            {
                Part p = heldParts[i];
                if (p == null) continue;

                Vector2 loc = groupLocalOffsets[i];
                Vector2 flipped = new Vector2(loc.x * groupFlipX, loc.y * groupFlipY);
                Vector2 worldOffset = new Vector2(flipped.x * cos - flipped.y * sin, flipped.x * sin + flipped.y * cos);

                Orientation bo = baseOrientations[i];
                float px = bo.x * groupFlipX;
                float py = bo.y * groupFlipY;
                float mz = (groupFlipX * groupFlipY < 0f) ? -bo.z : bo.z;
                float worldAngle = groupAngleDeg + mz;

                ApplyPartTransform(p, groupWorldCenter + worldOffset, worldAngle, px, py, buildRoot);
            }
        }

        public static void ApplyPartTransform(Part part, Vector2 worldPos, float worldAngleDeg, float flipX, float flipY, Transform buildRoot)
        {
            if (buildRoot != null)
            {
                part.transform.SetParent(buildRoot, false);
                part.transform.localPosition = new Vector3(
                    worldPos.x - buildRoot.position.x,
                    worldPos.y - buildRoot.position.y,
                    0f);
            }
            else
            {
                part.transform.position = new Vector3(worldPos.x, worldPos.y, 0f);
            }

            part.orientation.orientation.Value = new Orientation(flipX, flipY, worldAngleDeg);
            part.orientation.ApplyOrientation();
        }

        private static Vector2 RoundToHalf(Vector2 v)
        {
            return new Vector2(
                Mathf.Round(v.x / GridStep) * GridStep,
                Mathf.Round(v.y / GridStep) * GridStep);
        }

        private static Vector2 Rotate2D(Vector2 v, float degrees)
        {
            float rad = degrees * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            return new Vector2(v.x * cos - v.y * sin, v.x * sin + v.y * cos);
        }
    }
}
