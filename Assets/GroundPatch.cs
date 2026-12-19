using System;
using System.Collections.Generic;
using UnityEngine;

// A fine-grained heightfield that sits in the flat work area so soil can show a crater and track marks.
public sealed class GroundPatch
{
    public const float Half = 100f;
    const float Step = 0.5f;
    const float TrackDepth = 0.06f;

    readonly int n;
    readonly Vector3[] vertices;
    readonly float[] tracks;
    readonly float[] crater;
    readonly float[] pad;
    readonly Rect[] padRects = new Rect[8];
    readonly float[] padDepths = new float[8];
    readonly Vector2[] padCenters = new Vector2[8];
    readonly float[] padAngles = new float[8];
    readonly Mesh mesh;
    readonly Dictionary<string, int> terrainRevisions = new Dictionary<string, int>();
    bool dirty;
    float lastRebuild;

    Vector2 craterCenter;
    float craterRadius, craterDepth;
    bool hasCrater;

    const int ContactCapacity = 2048;
    readonly Dictionary<string, Vector2> lastStamps = new Dictionary<string, Vector2>();
    readonly Vector3[] contactVertices = new Vector3[ContactCapacity * 4];
    readonly Vector3[] contactNormals = new Vector3[ContactCapacity * 4];
    readonly Vector2[] contactUvs = new Vector2[ContactCapacity * 4];
    readonly int[] contactTriangles = new int[ContactCapacity * 6];
    readonly Mesh contactMesh;
    int contactCursor, contactCount;

    public GroundPatch(Material material)
    {
        n = Mathf.RoundToInt(2f * Half / Step) + 1;
        vertices = new Vector3[n * n];
        tracks = new float[n * n];
        crater = new float[n * n];
        pad = new float[n * n];
        var uvs = new Vector2[n * n];
        var triangles = new int[(n - 1) * (n - 1) * 6];
        for (int iz = 0; iz < n; iz++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                float x = -Half + ix * Step, z = -Half + iz * Step;
                vertices[iz * n + ix] = new Vector3(x, 0f, z);
                uvs[iz * n + ix] = new Vector2(x / 6f, z / 6f);
            }
        }
        int t = 0;
        for (int iz = 0; iz < n - 1; iz++)
        {
            for (int ix = 0; ix < n - 1; ix++)
            {
                int i = iz * n + ix;
                triangles[t++] = i; triangles[t++] = i + n; triangles[t++] = i + 1;
                triangles[t++] = i + 1; triangles[t++] = i + n; triangles[t++] = i + n + 1;
            }
        }
        mesh = new Mesh { name = "Work area ground", indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
        mesh.MarkDynamic();
        mesh.vertices = vertices;
        mesh.uv = uvs;
        mesh.triangles = triangles;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();

        var go = new GameObject("Work area ground");
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        go.AddComponent<MeshRenderer>().sharedMaterial = material;
        var contacts = new GameObject("Bounded visual track and tyre impressions");
        contacts.transform.SetParent(go.transform, false);
        contactMesh = new Mesh { name = "Ground contact patches" };
        contactMesh.MarkDynamic();
        contacts.AddComponent<MeshFilter>().sharedMesh = contactMesh;
        var contactRenderer = contacts.AddComponent<MeshRenderer>();
        contactRenderer.sharedMaterial = new Material(material) { color = material.color * 0.62f };
        contactRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        for (int i = 0; i < ContactCapacity; i++)
        {
            for (int corner = 0; corner < 4; corner++) contactNormals[i * 4 + corner] = Vector3.up;
            int v = i * 4, t0 = i * 6;
            contactTriangles[t0] = v; contactTriangles[t0 + 1] = v + 1; contactTriangles[t0 + 2] = v + 2;
            contactTriangles[t0 + 3] = v + 2; contactTriangles[t0 + 4] = v + 1; contactTriangles[t0 + 5] = v + 3;
        }
    }

    int Index(float world) => Mathf.Clamp(Mathf.RoundToInt((world + Half) / Step), 0, n - 1);

    public float HeightAt(Vector3 point)
    {
        int index = Index(point.z) * n + Index(point.x);
        return pad[index] + crater[index] + tracks[index];
    }

    public float CraterDepthAt(Vector2 point)
    {
        if (!hasCrater) return 0f;
        return Profile(Vector2.Distance(point, craterCenter) / craterRadius) * craterDepth;
    }

    static float Profile(float d)
    {
        float bowl = 1f - Mathf.SmoothStep(0f, 1f, d);
        float lip = 0.16f * Mathf.Exp(-((d - 1.25f) * (d - 1.25f)) / 0.04f);
        return bowl - lip;
    }

    // depth is how far the lowest point of the bowl sits below the original ground.
    public void SetCrater(Vector2 center, float radius, float depth)
    {
        if (depth <= 0.001f && !hasCrater) return;
        if (hasCrater && center == craterCenter && Mathf.Approximately(radius, craterRadius)
            && Mathf.Abs(depth - craterDepth) < 0.004f) return;
        if (hasCrater) ClearCraterRegion();
        craterCenter = center;
        craterRadius = radius;
        craterDepth = depth;
        hasCrater = depth > 0.001f;
        if (!hasCrater) { dirty = true; return; }

        float reach = radius * 1.6f;
        for (int iz = Index(center.y - reach); iz <= Index(center.y + reach); iz++)
        {
            for (int ix = Index(center.x - reach); ix <= Index(center.x + reach); ix++)
            {
                float x = -Half + ix * Step, z = -Half + iz * Step;
                float d = Vector2.Distance(new Vector2(x, z), center) / radius;
                if (d > 1.6f) continue;
                float rough = (Mathf.PerlinNoise(x * 2.3f, z * 2.3f) - 0.5f) * 0.08f * depth / 0.4f;
                crater[iz * n + ix] = -Profile(d) * depth + rough * Mathf.Clamp01(1.4f - d);
            }
        }
        RefreshRegion(center, reach);
    }

    void ClearCraterRegion()
    {
        float reach = craterRadius * 1.6f;
        for (int iz = Index(craterCenter.y - reach); iz <= Index(craterCenter.y + reach); iz++)
            for (int ix = Index(craterCenter.x - reach); ix <= Index(craterCenter.x + reach); ix++)
                crater[iz * n + ix] = 0f;
        RefreshRegion(craterCenter, reach);
        hasCrater = false;
    }

    public void ClearCrater()
    {
        if (hasCrater) ClearCraterRegion();
    }

    // Presses grooves into the soil for each track as the machine moves.
    public void StampTracks(Vector3 position, float yawDegrees)
    {
        StampTracks("demo", position, yawDegrees, 1.15f, 0.34f, TrackDepth);
    }

    public void StampTracks(string unit, Vector3 position, float yawDegrees, float spacing, float width, float depth)
    {
        var current = new Vector2(position.x, position.z);
        Vector2 lastStamp;
        if (!lastStamps.TryGetValue(unit, out lastStamp))
        {
            lastStamps[unit] = current;
            return;
        }
        float moved = Vector2.Distance(current, lastStamp);
        if (moved < 0.35f) return;
        lastStamps[unit] = current;
        if (moved > 6f) return;
        float yaw = yawDegrees * Mathf.Deg2Rad;
        var right = new Vector2(Mathf.Cos(yaw), -Mathf.Sin(yaw));
        var forward = new Vector2(Mathf.Sin(yaw), Mathf.Cos(yaw));
        int steps = Mathf.CeilToInt(moved / 0.35f);
        for (int s = 1; s <= steps; s++)
        {
            var center = Vector2.Lerp(lastStamp, current, (float)s / steps);
            for (int side = -1; side <= 1; side += 2)
            {
                var point = center + right * (side * spacing);
                Stamp(point, width, depth);
                Contact(point, right * width, forward * 0.09f);
            }
        }
        dirty = true;
    }

    void Contact(Vector2 point, Vector2 right, Vector2 forward)
    {
        int start = contactCursor * 4;
        var corners = new[] { point - right + forward, point + right + forward,
            point - right - forward, point + right - forward };
        for (int i = 0; i < 4; i++)
        {
            contactVertices[start + i] = new Vector3(corners[i].x, 0f, corners[i].y);
            contactUvs[start + i] = corners[i] / 6f;
        }
        contactCursor = (contactCursor + 1) % ContactCapacity;
        contactCount = Mathf.Min(ContactCapacity, contactCount + 1);
    }

    void Stamp(Vector2 point, float width, float depth)
    {
        for (int iz = Index(point.y - width); iz <= Index(point.y + width); iz++)
        {
            for (int ix = Index(point.x - width); ix <= Index(point.x + width); ix++)
            {
                float x = -Half + ix * Step, z = -Half + iz * Step;
                float d = Vector2.Distance(new Vector2(x, z), point) / width;
                if (d >= 1f) continue;
                int i = iz * n + ix;
                tracks[i] = Mathf.Min(tracks[i], -depth * (1f - d * d));
            }
        }
    }

    void RefreshRegion(Vector2 center, float reach)
    {
        for (int iz = Index(center.y - reach); iz <= Index(center.y + reach); iz++)
            for (int ix = Index(center.x - reach); ix <= Index(center.x + reach); ix++)
                vertices[iz * n + ix].y = tracks[iz * n + ix] + crater[iz * n + ix] + pad[iz * n + ix];
        dirty = true;
    }

    // Sinks a rectangular foundation pit; two slots let the pad be excavated in halves.
    public void SetPad(int slot, Rect area, float depth, Vector2 center = default(Vector2), float angle = 0f)
    {
        if (Mathf.Approximately(padDepths[slot], depth) && padRects[slot] == area
            && padCenters[slot] == center && Mathf.Approximately(padAngles[slot], angle)) return;
        var old = PadBounds(padRects[slot], padCenters[slot]);
        padRects[slot] = area;
        padDepths[slot] = depth;
        padCenters[slot] = center;
        padAngles[slot] = angle;
        var bounds = PadBounds(area, center);
        var all = Rect.MinMaxRect(Mathf.Min(old.xMin, bounds.xMin), Mathf.Min(old.yMin, bounds.yMin),
            Mathf.Max(old.xMax, bounds.xMax), Mathf.Max(old.yMax, bounds.yMax));
        for (int i = 0; i < padRects.Length; i++)
        {
            if (padDepths[i] <= 0f && i != slot) continue;
            bounds = PadBounds(padRects[i], padCenters[i]);
            all = Rect.MinMaxRect(Mathf.Min(all.xMin, bounds.xMin), Mathf.Min(all.yMin, bounds.yMin),
                Mathf.Max(all.xMax, bounds.xMax), Mathf.Max(all.yMax, bounds.yMax));
        }
        for (int iz = Index(all.yMin - 1f); iz <= Index(all.yMax + 1f); iz++)
        {
            for (int ix = Index(all.xMin - 1f); ix <= Index(all.xMax + 1f); ix++)
            {
                float x = -Half + ix * Step, z = -Half + iz * Step;
                float deepest = 0f;
                for (int k = 0; k < padRects.Length; k++)
                {
                    if (padDepths[k] <= 0f) continue;
                    var r = padRects[k];
                    float radians = padAngles[k] * Mathf.Deg2Rad;
                    float c = Mathf.Cos(radians), s = Mathf.Sin(radians);
                    float dx = x - padCenters[k].x, dz = z - padCenters[k].y;
                    float localX = padCenters[k].x + c * dx - s * dz;
                    float localZ = padCenters[k].y + s * dx + c * dz;
                    float edge = Mathf.Min(Mathf.Min(localX - r.xMin, r.xMax - localX),
                        Mathf.Min(localZ - r.yMin, r.yMax - localZ));
                    float t = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((edge + 0.6f) / 1.2f));
                    deepest = Mathf.Max(deepest, t * padDepths[k]);
                }
                pad[iz * n + ix] = -deepest;
            }
        }
        dirty = true;
    }

    static Rect PadBounds(Rect area, Vector2 center)
    {
        float reach = Mathf.Max(Vector2.Distance(center, area.min), Vector2.Distance(center, area.max),
            Vector2.Distance(center, new Vector2(area.xMin, area.yMax)),
            Vector2.Distance(center, new Vector2(area.xMax, area.yMin)));
        return Rect.MinMaxRect(center.x - reach, center.y - reach, center.x + reach, center.y + reach);
    }

    public void ClearTerrain()
    {
        lastStamps.Clear();
        Array.Clear(tracks, 0, tracks.Length);
        contactCursor = contactCount = 0;
        contactMesh.Clear();
        terrainRevisions.Clear();
        Array.Clear(pad, 0, pad.Length);
        dirty = true;
    }

    public void SetTerrain(FleetSite[] sites, FleetTerrain[] terrain)
    {
        bool changed = terrainRevisions.Count != terrain.Length;
        foreach (var grid in terrain)
        {
            int revision;
            if (!terrainRevisions.TryGetValue(grid.site, out revision) || revision != grid.revision) changed = true;
        }
        if (!changed) return;
        terrainRevisions.Clear();
        Array.Clear(pad, 0, pad.Length);
        Array.Clear(padDepths, 0, padDepths.Length);
        foreach (var grid in terrain)
        {
            var site = Array.Find(sites, value => value.id == grid.site);
            if (site == null) throw new ArgumentException("Terrain has no matching site");
            terrainRevisions[grid.site] = grid.revision;
            float radians = site.rotation * Mathf.Deg2Rad;
            float c = Mathf.Cos(radians), s = Mathf.Sin(radians);
            float reach = Mathf.Sqrt(site.width * site.width + site.length * site.length) / 2f;
            for (int iz = Index(site.z - reach); iz <= Index(site.z + reach); iz++)
                for (int ix = Index(site.x - reach); ix <= Index(site.x + reach); ix++)
                {
                    float dx = -Half + ix * Step - site.x, dz = -Half + iz * Step - site.z;
                    float x = c * dx - s * dz + site.width / 2f;
                    float z = s * dx + c * dz + site.length / 2f;
                    if (x < 0f || x > site.width || z < 0f || z > site.length) continue;
                    int col = Mathf.Clamp(Mathf.FloorToInt(x / site.width * grid.cols), 0, grid.cols - 1);
                    int row = Mathf.Clamp(Mathf.FloorToInt(z / site.length * grid.rows), 0, grid.rows - 1);
                    pad[iz * n + ix] = grid.elevations[row * grid.cols + col];
                }
        }
        dirty = true;
    }

    public void Apply()
    {
        if (!dirty || Time.unscaledTime - lastRebuild < 0.1f) return;
        for (int i = 0; i < vertices.Length; i++) vertices[i].y = tracks[i] + crater[i] + pad[i];
        mesh.vertices = vertices;
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        if (contactCount > 0)
        {
            for (int i = 0; i < contactCount * 4; i++)
                contactVertices[i].y = HeightAt(contactVertices[i]) + 0.012f;
            contactMesh.vertices = contactVertices;
            contactMesh.normals = contactNormals;
            contactMesh.uv = contactUvs;
            contactMesh.SetTriangles(contactTriangles, 0, contactCount * 6, 0);
            contactMesh.RecalculateBounds();
        }
        lastRebuild = Time.unscaledTime;
        dirty = false;
    }
}
