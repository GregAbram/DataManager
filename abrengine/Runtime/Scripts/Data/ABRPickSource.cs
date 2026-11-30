// ABR as a pick source shared with other renderers (SPEC.md 17.6): a ray to a
// data address in the KeyData's stored indices, and highlights by address.
// ABREngine adds it to its own GameObject, where DMPicker finds it.
using System;
using System.Collections.Generic;
using DataManager;
using UnityEngine;

namespace IVLab.ABREngine
{
    public class ABRPickSource : MonoBehaviour, IDMPickSource
    {
        public bool PickingEnabled => ABREngine.Instance != null && ABREngine.Instance.Picking;

        /// <summary>
        /// The nearest ABR data along a ray: a glyph (its point), a ribbon (its
        /// line and the line's point nearest the hit) or a surface cell (the
        /// triangle's points and the hit's weights). Hits either side of a
        /// surface; other colliders and hidden impressions don't stop the ray.
        /// </summary>
        public bool Raycast(Ray ray, out DMPick pick)
        {
            pick = default;
            if (!PickingEnabled) return false;
            bool backfaces = Physics.queriesHitBackfaces;
            Physics.queriesHitBackfaces = true;
            RaycastHit[] hits;
            try { hits = Physics.RaycastAll(ray, Mathf.Infinity); }
            finally { Physics.queriesHitBackfaces = backfaces; }
            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            foreach (var hit in hits)
                if (AddressOf(hit, out pick)) return true;
            return false;
        }

        public void SetHighlight(DMDataAddress a, bool on)
        {
            if (!Current(a)) return;
            foreach (var (idi, ego) in Impressions(a.Key))
            {
                if (a.Kind == DMPickKind.Point && idi is SimpleGlyphDataImpression g)
                {
                    if (on) g.setHilite(ego, a.Point); else g.clearHilite(ego, a.Point);
                }
                else if (a.Kind == DMPickKind.Line && idi is SimpleLineDataImpression l)
                {
                    if (on) l.setHilite(ego, a.Cell); else l.clearHilite(ego, a.Cell);
                }
                else if (a.Kind == DMPickKind.Cell && idi is SimpleSurfaceDataImpression s)
                {
                    if (on) s.setHilite(); else s.clearHilite();
                }
            }
            ABREngine.Instance.Render();
        }

        public bool IsHighlighted(DMDataAddress a)
        {
            if (!Current(a)) return false;
            foreach (var (idi, _) in Impressions(a.Key))
            {
                if (a.Kind == DMPickKind.Point && idi is SimpleGlyphDataImpression g && g.isHilited(a.Point)) return true;
                if (a.Kind == DMPickKind.Line && idi is SimpleLineDataImpression l && l.isHilited(a.Cell)) return true;
                if (a.Kind == DMPickKind.Cell && idi is SimpleSurfaceDataImpression s && s.hilite) return true;
            }
            return false;
        }

        public void ClearHighlights()
        {
            if (ABREngine.Instance == null) return;
            foreach (var ego in FindObjectsByType<EncodedGameObject>(FindObjectsSortMode.None))
            {
                var idi = ABREngine.Instance.GetDataImpression(ego.Uuid);
                if (idi is SimpleGlyphDataImpression g) g.clearAllHilites(ego);
                else if (idi is SimpleLineDataImpression l) l.clearAllHilites();
                else if (idi is SimpleSurfaceDataImpression s) s.clearHilite();
            }
            ABREngine.Instance.Render();
        }

        // An address names the version shown: highlights of another would
        // mark different points (SPEC.md 17.2).
        private static bool Current(DMDataAddress a)
        {
            var source = ABREngine.Instance?.DataSource;
            return source != null && !string.IsNullOrEmpty(a.Key) && source.VersionOf(a.Key) == a.Hash;
        }

        // The impressions showing an item, with their GameObjects.
        private static IEnumerable<(IDataImpression, EncodedGameObject)> Impressions(string key)
        {
            foreach (var ego in FindObjectsByType<EncodedGameObject>(FindObjectsSortMode.None))
            {
                var idi = ABREngine.Instance.GetDataImpression(ego.Uuid);
                if (idi != null && idi.GetKeyData()?.Path == key) yield return (idi, ego);
            }
        }

        private bool AddressOf(RaycastHit hit, out DMPick pick)
        {
            pick = default;
            GameObject go = hit.collider.gameObject;
            if (!go.TryGetComponent<InstanceId>(out var instance)) return false;
            // Colliders: on a surface's own object; for glyphs and ribbons, one
            // each under the impression's object (ABR Glyph/Line Collider ...).
            GameObject owner;
            if (go.name.Contains("ABR Surface")) owner = go;
            else if (go.name.Contains("ABR Glyph") || go.name.Contains("ABR Line")) owner = go.transform.parent?.parent?.gameObject;
            else return false;
            if (owner == null || !owner.activeInHierarchy || !owner.TryGetComponent<EncodedGameObject>(out var ego)) return false;
            var idi = ABREngine.Instance.GetDataImpression(ego.Uuid);
            string key = idi?.GetKeyData()?.Path;
            if (key == null || !ABREngine.Instance.Data.TryGetRawDataset(key, out RawDataset ds)) return false;
            var source = ABREngine.Instance.DataSource;
            // Meshes and colliders are in the impression object's space, where a
            // stored point is GroupToDataMatrix × its position.
            Matrix4x4 toLocal = ABREngine.Instance.GetGroupFromImpression(idi).GroupToDataMatrix;
            Vector3 local = owner.transform.InverseTransformPoint(hit.point);
            var a = new DMDataAddress { Key = key, Time = source?.CurrentTime ?? double.NaN, Hash = source?.VersionOf(key) ?? default, Cell = -1 };

            if (idi is SimpleGlyphDataImpression)
            {
                a.Kind = DMPickKind.Point;
                a.Point = instance.id;   // a glyph's id is its point
            }
            else if (idi is SimpleLineDataImpression)
            {
                a.Kind = DMPickKind.Line;
                a.Cell = instance.id;    // a ribbon's id is its cell
                if (a.Cell < 0 || a.Cell >= ds.cellIndexCounts.Length) return false;
                int first = ds.cellIndexOffsets[a.Cell], count = ds.cellIndexCounts[a.Cell];
                float best = float.PositiveInfinity;
                for (int k = first; k < first + count; k++)
                {
                    int p = ds.indexArray[k];
                    float d = (toLocal.MultiplyPoint3x4(ds.vertexArray[p]) - local).sqrMagnitude;
                    if (d < best) { best = d; a.Point = p; }
                }
            }
            else if (idi is SimpleSurfaceDataImpression)
            {
                if (!SurfaceCell(ds, toLocal, local, hit.triangleIndex, out a.Cell, out a.Points, out a.Weights)) return false;
                a.Kind = DMPickKind.Cell;
                int m = a.Weights[0] >= a.Weights[1] && a.Weights[0] >= a.Weights[2] ? 0 : a.Weights[1] >= a.Weights[2] ? 1 : 2;
                a.Point = a.Points[m];
            }
            else return false;

            pick = new DMPick
            {
                Address = a,
                WorldPoint = hit.point,
                Distance = hit.distance,
                Client = source?.Client,
                Source = this,
            };
            return true;
        }

        // The surface cell a hit is in, its triangle's stored points and the
        // hit's weights on them. ABR's surface mesh is the stored cells in
        // order (quads as two triangles each for the collider); the triangle
        // the collider reports is checked against the stored positions, and
        // the cells are searched if it doesn't hold the hit (PhysX's mesh
        // cleaning can renumber triangles).
        private static bool SurfaceCell(RawDataset ds, Matrix4x4 toLocal, Vector3 local, int triangle,
                                        out int cell, out int[] points, out float[] weights)
        {
            cell = -1; points = null; weights = null;
            int cells = ds.cellIndexCounts.Length;
            bool quads = ds.info.meshTopology == DataTopology.Quads;
            int guess = quads ? triangle / 2 : triangle;

            bool Try(int c, out int[] pts, out float[] w)
            {
                pts = null; w = null;
                if (c < 0 || c >= cells) return false;
                int first = ds.cellIndexOffsets[c], n = ds.cellIndexCounts[c];
                // A fan over the cell's points (a triangle, or a quad's two halves).
                for (int j = 1; j + 1 < n; j++)
                {
                    int i0 = ds.indexArray[first], i1 = ds.indexArray[first + j], i2 = ds.indexArray[first + j + 1];
                    Vector3 a = toLocal.MultiplyPoint3x4(ds.vertexArray[i0]), b = toLocal.MultiplyPoint3x4(ds.vertexArray[i1]),
                            d = toLocal.MultiplyPoint3x4(ds.vertexArray[i2]);
                    Vector3 bw = Barycentric(local, a, b, d);
                    if (bw.x < -1e-3f || bw.y < -1e-3f || bw.z < -1e-3f) continue;
                    Vector3 on = bw.x * a + bw.y * b + bw.z * d;
                    float size = (a - b).magnitude + (b - d).magnitude + (d - a).magnitude;
                    if ((on - local).magnitude > 0.01f * size + 1e-6f) continue;
                    pts = new[] { i0, i1, i2 };
                    w = new[] { bw.x, bw.y, bw.z };
                    return true;
                }
                return false;
            }

            if (Try(guess, out points, out weights)) { cell = guess; return true; }
            for (int c = 0; c < cells; c++)
                if (Try(c, out points, out weights)) { cell = c; return true; }
            return false;
        }

        private static Vector3 Barycentric(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 v0 = b - a, v1 = c - a, v2 = p - a;
            float d00 = Vector3.Dot(v0, v0), d01 = Vector3.Dot(v0, v1), d11 = Vector3.Dot(v1, v1);
            float d20 = Vector3.Dot(v2, v0), d21 = Vector3.Dot(v2, v1);
            float den = d00 * d11 - d01 * d01;
            if (Mathf.Abs(den) < 1e-30f) return new Vector3(-1, 0, 0);
            float v = (d11 * d20 - d01 * d21) / den, u = (d00 * d21 - d01 * d20) / den;
            return new Vector3(1 - v - u, v, u);
        }
    }
}
