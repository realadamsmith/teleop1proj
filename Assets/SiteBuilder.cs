using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

public sealed class ExcavatorRig
{
    public Transform Root, Swing, Boom, Stick, Bucket;
    public Material Beacon;
}

// Draws a hydraulic cylinder between two moving anchors.
public class Strut : MonoBehaviour
{
    public Transform From, To, Barrel, Rod;

    void LateUpdate()
    {
        if (From == null || To == null) return;
        Vector3 a = From.position, b = To.position;
        Vector3 mid = Vector3.Lerp(a, b, 0.55f);
        Segment(Barrel, a, mid, 0.2f);
        Segment(Rod, mid, b, 0.1f);
    }

    static void Segment(Transform part, Vector3 start, Vector3 end, float diameter)
    {
        Vector3 direction = end - start;
        float length = direction.magnitude;
        if (length < 1e-4f) return;
        part.position = (start + end) * 0.5f;
        part.rotation = Quaternion.FromToRotation(Vector3.up, direction / length);
        part.localScale = new Vector3(diameter, length * 0.5f, diameter);
    }
}

public static class SiteBuilder
{
    static readonly Quaternion AlongZ = Quaternion.Euler(90, 0, 0);
    static readonly Quaternion AlongX = Quaternion.Euler(0, 0, 90);
    static Shader standard;

    public static Material Mat(Color color, float metallic = 0f, float smoothness = 0.3f)
    {
        if (standard == null) standard = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
        var material = new Material(standard) { color = color, enableInstancing = true };
        material.SetFloat("_Metallic", metallic);
        material.SetFloat("_Glossiness", smoothness);
        material.SetFloat("_Smoothness", smoothness);
        return material;
    }

    public static Material SoilMaterial()
    {
        var color = Resources.Load<Texture2D>("Visuals/Terrain/Ground048_1K-JPG_Color");
        var normal = Resources.Load<Texture2D>("Visuals/Terrain/Ground048_1K-JPG_NormalGL");
        var occlusion = Resources.Load<Texture2D>("Visuals/Terrain/Ground048_1K-JPG_AmbientOcclusion");
        if (color == null || normal == null || occlusion == null)
            throw new System.InvalidOperationException("TerraOps soil maps are missing; reimport Resources/Visuals");
        var material = Mat(new Color(0.88f, 0.81f, 0.7f), 0f, 0.08f);
        material.name = "Scanned dry soil (CC0 ambientCG Ground048)";
        material.mainTexture = color;
        // Terrain UVs are in six-metre units; the scan covers 1.4 metres.
        material.mainTextureScale = Vector2.one * (6f / 1.4f);
        material.SetTexture("_BumpMap", normal);
        material.SetFloat("_BumpScale", 0.65f);
        material.EnableKeyword("_NORMALMAP");
        material.SetTexture("_OcclusionMap", occlusion);
        material.SetFloat("_OcclusionStrength", 0.65f);
        material.EnableKeyword("_OCCLUSIONMAP");
        return material;
    }

    public static Material Glass()
    {
        var material = Mat(new Color(0.21f, 0.34f, 0.38f, 0.3f), 0.1f, 0.88f);
        material.SetFloat("_Surface", 1f);
        material.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
        material.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        material.SetFloat("_ZWrite", 0f);
        material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        material.SetOverrideTag("RenderType", "Transparent");
        material.renderQueue = (int)RenderQueue.Transparent;
        return material;
    }

    public static void DetailCab(Transform parent, Vector3 center, Vector3 size, Material paint, Material steel)
    {
        for (int x = -1; x <= 1; x += 2)
            for (int z = -1; z <= 1; z += 2)
                Box("ROPS cab pillar", parent, center + new Vector3(x * size.x * 0.48f, 0f, z * size.z * 0.48f),
                    new Vector3(0.065f, size.y, 0.065f), steel);
        Box("Cab lower rail", parent, center + Vector3.down * size.y * 0.45f,
            new Vector3(size.x, 0.12f, size.z), paint);
        Box("Operator seat", parent, center + new Vector3(0f, -0.3f, -size.z * 0.15f),
            new Vector3(size.x * 0.45f, 0.18f, size.z * 0.45f), steel);
        Box("Seat back", parent, center + new Vector3(0f, -0.08f, -size.z * 0.32f),
            new Vector3(size.x * 0.45f, 0.5f, 0.12f), steel);
        for (int side = -1; side <= 1; side += 2)
        {
            Cyl("Control lever", parent, center + new Vector3(side * size.x * 0.26f, -0.05f, size.z * 0.12f),
                0.045f, 0.28f, Quaternion.Euler(12f, 0f, 0f), steel);
            Box("Work lamp housing", parent, center + new Vector3(side * size.x * 0.4f, size.y * 0.5f, size.z * 0.53f),
                new Vector3(0.18f, 0.12f, 0.09f), steel);
        }
        var wiper = Box("Windshield wiper", parent, center + new Vector3(0f, 0.03f, size.z * 0.51f),
            new Vector3(0.025f, size.y * 0.5f, 0.025f), steel);
        wiper.localRotation = Quaternion.Euler(0f, 0f, -25f);
    }

    public static void DetailEngine(Transform parent, Vector3 center, Vector3 size, Material steel)
    {
        for (int i = 0; i < 7; i++)
            Box("Radiator louvre", parent, center + new Vector3(0f, (i - 3) * size.y / 8f, size.z * 0.51f),
                new Vector3(size.x * 0.8f, 0.025f, 0.045f), steel);
        for (int side = -1; side <= 1; side += 2)
        {
            Box("Engine access seam", parent, center + new Vector3(side * size.x * 0.51f, 0f, 0f),
                new Vector3(0.02f, size.y * 0.7f, size.z * 0.8f), steel);
            for (int step = 0; step < 3; step++)
                Box("Anti-slip access step", parent,
                    center + new Vector3(side * (size.x * 0.5f + 0.12f), -size.y * 0.5f - step * 0.2f, -size.z * 0.2f),
                    new Vector3(0.25f, 0.05f, 0.45f), steel);
        }
    }

    static Transform Part(PrimitiveType type, string name, Transform parent, Vector3 position,
        Vector3 scale, Quaternion rotation, Material material)
    {
        var go = GameObject.CreatePrimitive(type);
        go.name = name;
        Object.Destroy(go.GetComponent<Collider>());
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position;
        go.transform.localRotation = rotation;
        go.transform.localScale = scale;
        go.GetComponent<Renderer>().sharedMaterial = material;
        return go.transform;
    }

    public static Transform Box(string name, Transform parent, Vector3 position, Vector3 size, Material material)
    {
        return Part(PrimitiveType.Cube, name, parent, position, size, Quaternion.identity, material);
    }

    static Transform Cyl(string name, Transform parent, Vector3 position, float diameter, float length,
        Quaternion rotation, Material material)
    {
        return Part(PrimitiveType.Cylinder, name, parent, position,
            new Vector3(diameter, length * 0.5f, diameter), rotation, material);
    }

    static Transform Anchor(Transform parent, Vector3 position)
    {
        var anchor = new GameObject("Anchor").transform;
        anchor.SetParent(parent, false);
        anchor.localPosition = position;
        return anchor;
    }

    static Transform Joint(string name, Transform parent, Vector3 position)
    {
        var joint = new GameObject(name).transform;
        joint.SetParent(parent, false);
        joint.localPosition = position;
        return joint;
    }

    static void AddStrut(Transform parent, Transform from, Transform to, Material barrel, Material rod)
    {
        var holder = new GameObject("Hydraulic cylinder").transform;
        holder.SetParent(parent, false);
        var strut = holder.gameObject.AddComponent<Strut>();
        strut.From = from;
        strut.To = to;
        strut.Barrel = Cyl("Barrel", holder, Vector3.zero, 0.2f, 1f, Quaternion.identity, barrel);
        strut.Rod = Cyl("Rod", holder, Vector3.zero, 0.1f, 1f, Quaternion.identity, rod);
    }

    public static ExcavatorRig BuildExcavator()
    {
        var paint = Mat(new Color(0.96f, 0.66f, 0.08f), 0.15f, 0.6f);
        var steel = Mat(new Color(0.16f, 0.17f, 0.18f), 0.6f, 0.4f);
        var rubber = Mat(new Color(0.06f, 0.06f, 0.065f), 0f, 0.12f);
        var glass = Glass();
        var chrome = Mat(new Color(0.8f, 0.8f, 0.83f), 1f, 0.9f);
        var beacon = Mat(new Color(1f, 0.55f, 0.05f), 0f, 0.8f);
        beacon.EnableKeyword("_EMISSION");

        var rig = new ExcavatorRig();
        var root = new GameObject("Simulated Excavator").transform;
        rig.Root = root;
        rig.Beacon = beacon;

        Box("Frame", root, new Vector3(0, 0.55f, 0), new Vector3(1.9f, 0.35f, 2.6f), steel);
        for (int side = -1; side <= 1; side += 2)
        {
            float x = side * 1.15f;
            Box("Track", root, new Vector3(x, 0.42f, 0), new Vector3(0.58f, 0.72f, 3.3f), rubber);
            for (float z = -1.5f; z <= 1.51f; z += 0.2f)
                Box("Shoe", root, new Vector3(x, 0.79f, z), new Vector3(0.62f, 0.03f, 0.07f), steel);
            foreach (float z in new[] { -1.55f, 1.55f })
            {
                Cyl("Track end", root, new Vector3(x, 0.43f, z), 0.86f, 0.58f, AlongX, rubber);
                Cyl("Hub", root, new Vector3(x, 0.43f, z), 0.4f, 0.68f, AlongX, paint);
            }
            for (int i = 0; i < 4; i++)
                Cyl("Roller", root, new Vector3(x, 0.2f, -0.9f + i * 0.6f), 0.34f, 0.64f, AlongX, steel);
        }

        var swing = Joint("Swing", root, new Vector3(0, 0.8f, 0));
        rig.Swing = swing;
        Cyl("Slew ring", swing, new Vector3(0, 0.02f, 0), 2.2f, 0.16f, Quaternion.identity, steel);
        Box("Deck", swing, new Vector3(0, 0.2f, -0.25f), new Vector3(2.4f, 0.18f, 3.1f), steel);
        Box("Engine", swing, new Vector3(0, 0.8f, -0.95f), new Vector3(2.3f, 0.95f, 1.3f), paint);
        Box("Engine vent", swing, new Vector3(0, 0.82f, -1.61f), new Vector3(1.6f, 0.5f, 0.04f), steel);
        Box("Counterweight", swing, new Vector3(0, 0.7f, -1.75f), new Vector3(2.35f, 0.95f, 0.45f), steel);
        Cyl("Exhaust", swing, new Vector3(0.85f, 1.55f, -0.8f), 0.14f, 0.7f, Quaternion.identity, steel);
        var beaconBall = Part(PrimitiveType.Sphere, "Beacon", swing, new Vector3(0.8f, 1.38f, -1.25f),
            Vector3.one * 0.2f, Quaternion.identity, beacon);
        beaconBall.name = "Beacon";

        Box("Cab glass", swing, new Vector3(-0.72f, 1.0f, 0.15f), new Vector3(0.98f, 1.0f, 1.3f), glass);
        for (int sx = -1; sx <= 1; sx += 2)
            for (int sz = -1; sz <= 1; sz += 2)
                Box("Cab pillar", swing, new Vector3(-0.72f + sx * 0.48f, 1.0f, 0.15f + sz * 0.63f),
                    new Vector3(0.07f, 1.05f, 0.07f), steel);
        Box("Cab roof", swing, new Vector3(-0.72f, 1.56f, 0.15f), new Vector3(1.1f, 0.09f, 1.45f), paint);
        DetailCab(swing, new Vector3(-0.72f, 1f, 0.15f), new Vector3(0.98f, 1f, 1.3f), paint, steel);
        DetailEngine(swing, new Vector3(0f, 0.8f, -0.95f), new Vector3(2.3f, 0.95f, 1.3f), steel);
        for (int side = -1; side <= 1; side += 2)
        {
            Cyl("Track tensioner", root, new Vector3(side * 1.15f, 0.43f, 1.55f),
                0.22f, 0.72f, AlongX, chrome);
            for (int bolt = 0; bolt < 6; bolt++)
            {
                float a = bolt * Mathf.PI / 3f;
                Cyl("Sprocket bolt", root, new Vector3(side * 1.51f, 0.43f + Mathf.Cos(a) * 0.15f,
                    -1.55f + Mathf.Sin(a) * 0.15f), 0.045f, 0.04f, AlongX, chrome);
            }
        }
        Box("Boom foot", swing, new Vector3(0, 0.55f, 0.35f), new Vector3(0.9f, 0.7f, 0.9f), paint);

        var boom = Joint("Boom", swing, new Vector3(0, 0.8f, 0.5f));
        rig.Boom = boom;
        Box("Boom heel", boom, new Vector3(0, 0.1f, 0.45f), new Vector3(0.5f, 0.7f, 0.9f), paint);
        Box("Boom beam", boom, new Vector3(0, 0.18f, 1.7f), new Vector3(0.42f, 0.55f, 2.4f), paint);
        Box("Boom spine", boom, new Vector3(0, 0.47f, 1.7f), new Vector3(0.28f, 0.05f, 2.3f), steel);
        Cyl("Boom pin", boom, new Vector3(0, 0, 3f), 0.34f, 0.5f, AlongX, steel);

        var stick = Joint("Stick", boom, new Vector3(0, 0, 3f));
        rig.Stick = stick;
        Box("Stick beam", stick, new Vector3(0, 0.02f, 1f), new Vector3(0.3f, 0.36f, 1.9f), paint);
        Cyl("Stick pin", stick, new Vector3(0, 0, 2f), 0.3f, 0.44f, AlongX, steel);

        var bucket = Joint("Bucket", stick, new Vector3(0, 0, 2f));
        rig.Bucket = bucket;
        Box("Bucket back", bucket, new Vector3(0, 0.08f, 0.5f), new Vector3(0.95f, 0.07f, 1f), steel);
        Box("Bucket heel", bucket, new Vector3(0, -0.18f, 0.05f), new Vector3(0.95f, 0.5f, 0.07f), steel);
        Box("Bucket lip", bucket, new Vector3(0, -0.33f, 0.92f), new Vector3(0.95f, 0.07f, 0.28f), steel);
        for (int sx = -1; sx <= 1; sx += 2)
            Box("Bucket side", bucket, new Vector3(sx * 0.46f, -0.12f, 0.5f), new Vector3(0.06f, 0.4f, 1f), steel);
        for (int i = -2; i <= 2; i++)
            Box("Tooth", bucket, new Vector3(i * 0.19f, -0.36f, 1.1f), new Vector3(0.09f, 0.1f, 0.22f), chrome);

        AddStrut(root, Anchor(swing, new Vector3(0, 0.45f, 0.2f)), Anchor(boom, new Vector3(0, 0.5f, 1.1f)), steel, chrome);
        AddStrut(root, Anchor(boom, new Vector3(0, 0.55f, 2.4f)), Anchor(stick, new Vector3(0, 0.3f, 0.6f)), steel, chrome);
        AddStrut(root, Anchor(stick, new Vector3(0, 0.3f, 1.3f)), Anchor(bucket, new Vector3(0, 0.15f, 0.15f)), steel, chrome);
        return rig;
    }

    public static void ApplyAtmosphere(Light sun)
    {
        var shader = Shader.Find("Skybox/Procedural");
        if (shader != null)
        {
            var sky = new Material(shader);
            sky.SetFloat("_AtmosphereThickness", 0.85f);
            sky.SetFloat("_Exposure", 1.05f);
            sky.SetColor("_SkyTint", new Color(0.5f, 0.57f, 0.67f));
            sky.SetColor("_GroundColor", new Color(0.43f, 0.4f, 0.35f));
            RenderSettings.skybox = sky;
        }
        RenderSettings.sun = sun;
        RenderSettings.ambientMode = AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.55f, 0.65f, 0.78f);
        RenderSettings.ambientEquatorColor = new Color(0.38f, 0.4f, 0.42f);
        RenderSettings.ambientGroundColor = new Color(0.2f, 0.16f, 0.12f);
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.ExponentialSquared;
        RenderSettings.fogDensity = 0.0025f;
        RenderSettings.fogColor = new Color(0.72f, 0.79f, 0.86f);
        DynamicGI.UpdateEnvironment();

        QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
    }

    static float TileNoise(float x, float y, float period, float offset)
    {
        float fx = x * period, fy = y * period;
        float a = Mathf.PerlinNoise(fx + offset, fy + offset);
        float b = Mathf.PerlinNoise(fx - period + offset, fy + offset);
        float c = Mathf.PerlinNoise(fx + offset, fy - period + offset);
        float d = Mathf.PerlinNoise(fx - period + offset, fy - period + offset);
        return Mathf.Lerp(Mathf.Lerp(a, b, x), Mathf.Lerp(c, d, x), y);
    }

    public static Texture2D SoilTexture()
    {
        const int size = 256;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, true, false);
        var pixels = new Color32[size * size];
        var dark = new Color(0.40f, 0.32f, 0.23f);
        var light = new Color(0.64f, 0.53f, 0.39f);
        var random = new System.Random(3);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float u = (float)x / size, v = (float)y / size;
                float n = 0.5f * TileNoise(u, v, 4, 10f) + 0.3f * TileNoise(u, v, 12, 40f)
                          + 0.2f * TileNoise(u, v, 40, 70f);
                float grain = ((float)random.NextDouble() - 0.5f) * 0.07f;
                Color c = Color.Lerp(dark, light, Mathf.Clamp01(n * 1.3f - 0.15f)) + new Color(grain, grain, grain, 0);
                pixels[y * size + x] = c;
            }
        }
        texture.SetPixels32(pixels);
        texture.wrapMode = TextureWrapMode.Repeat;
        texture.filterMode = FilterMode.Trilinear;
        texture.anisoLevel = 8;
        texture.Apply(true);
        return texture;
    }

    public static Texture2D SoftCircle()
    {
        const int size = 64;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float d = Vector2.Distance(new Vector2(x, y), new Vector2(size / 2f, size / 2f)) / (size / 2f);
                texture.SetPixel(x, y, new Color(1, 1, 1, Mathf.Clamp01(1f - d) * Mathf.Clamp01(1f - d)));
            }
        }
        texture.Apply();
        return texture;
    }

    public static float Height(float x, float z)
    {
        float distance = Mathf.Max(Mathf.Abs(x), Mathf.Abs(z)) - GroundPatch.Half;
        float rim = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(distance / 35f));
        float broad = Mathf.PerlinNoise(x * 0.025f + 100f, z * 0.025f + 100f);
        float detail = Mathf.PerlinNoise(x * 0.07f + 7f, z * 0.07f + 7f);
        return rim * (3f + broad * 7f + detail * 1.5f);
    }

    static Mesh TerrainMesh(float half, int segments, float holeHalf)
    {
        int n = segments + 1;
        var vertices = new Vector3[n * n];
        var uvs = new Vector2[n * n];
        var triangles = new List<int>(segments * segments * 6);
        for (int iz = 0; iz < n; iz++)
        {
            for (int ix = 0; ix < n; ix++)
            {
                float x = -half + 2f * half * ix / segments;
                float z = -half + 2f * half * iz / segments;
                vertices[iz * n + ix] = new Vector3(x, Height(x, z), z);
                uvs[iz * n + ix] = new Vector2(x / 6f, z / 6f);
            }
        }
        for (int iz = 0; iz < segments; iz++)
        {
            for (int ix = 0; ix < segments; ix++)
            {
                int i = iz * n + ix;
                // The fine work-area patch covers this square, so leave a hole in the coarse terrain.
                var low = vertices[i];
                var high = vertices[i + n + 1];
                if (low.x >= -holeHalf - 0.01f && high.x <= holeHalf + 0.01f
                    && low.z >= -holeHalf - 0.01f && high.z <= holeHalf + 0.01f) continue;
                triangles.AddRange(new[] { i, i + n, i + 1, i + 1, i + n, i + n + 1 });
            }
        }
        var mesh = new Mesh { name = "Site terrain", indexFormat = IndexFormat.UInt32, vertices = vertices, uv = uvs };
        mesh.SetTriangles(triangles, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    // Unit-radius, unit-height lumpy pile; scale it to show volume.
    static Mesh MoundMesh()
    {
        const int rings = 9, sectors = 28;
        var vertices = new Vector3[1 + rings * sectors];
        var uvs = new Vector2[vertices.Length];
        vertices[0] = new Vector3(0, 1f, 0);
        uvs[0] = new Vector2(0.5f, 0.5f);
        for (int k = 1; k <= rings; k++)
        {
            float r = (float)k / rings;
            for (int s = 0; s < sectors; s++)
            {
                float a = s * Mathf.PI * 2f / sectors;
                float bump = Mathf.PerlinNoise(Mathf.Cos(a) * 1.3f + k * 0.17f + 5f, Mathf.Sin(a) * 1.3f + 5f) - 0.5f;
                float radius = r * (1f + 0.12f * bump);
                float h = Mathf.Pow(1f - r * r, 0.85f) * (1f + 0.35f * bump * (1f - r));
                if (k == rings) h = -0.03f;
                int i = 1 + (k - 1) * sectors + s;
                vertices[i] = new Vector3(Mathf.Cos(a) * radius, h, Mathf.Sin(a) * radius);
                uvs[i] = new Vector2(vertices[i].x * 0.9f + 0.5f, vertices[i].z * 0.9f + 0.5f);
            }
        }
        var triangles = new List<int>();
        for (int s = 0; s < sectors; s++)
        {
            triangles.AddRange(new[] { 0, 1 + (s + 1) % sectors, 1 + s });
        }
        for (int k = 1; k < rings; k++)
        {
            for (int s = 0; s < sectors; s++)
            {
                int a0 = 1 + (k - 1) * sectors + s, a1 = 1 + (k - 1) * sectors + (s + 1) % sectors;
                int b0 = 1 + k * sectors + s, b1 = 1 + k * sectors + (s + 1) % sectors;
                triangles.AddRange(new[] { a0, a1, b0, a1, b1, b0 });
            }
        }
        var mesh = new Mesh { name = "Soil pile", vertices = vertices, uv = uvs };
        mesh.SetTriangles(triangles, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    public static Transform Mound(string name, Material material)
    {
        var go = new GameObject(name);
        go.AddComponent<MeshFilter>().sharedMesh = MoundMesh();
        go.AddComponent<MeshRenderer>().sharedMaterial = material;
        return go.transform;
    }

    public static Transform Crater(Material material)
    {
        return Cyl("Excavation", null, new Vector3(0, 0.012f, 0), 1f, 0.02f, Quaternion.identity, material);
    }

    public static LineRenderer Ring(string name, Transform parent, float radius, Color color, float width)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localRotation = AlongZ;
        var line = go.AddComponent<LineRenderer>();
        line.useWorldSpace = false;
        line.loop = true;
        line.alignment = LineAlignment.TransformZ;
        line.widthMultiplier = width;
        line.shadowCastingMode = ShadowCastingMode.Off;
        line.receiveShadows = false;
        line.sharedMaterial = new Material(Shader.Find("Sprites/Default"));
        line.positionCount = 96;
        for (int i = 0; i < 96; i++)
        {
            float a = i * Mathf.PI * 2f / 96f;
            line.SetPosition(i, new Vector3(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius, 0));
        }
        SetRingColor(line, color);
        return line;
    }

    public static void SetRingColor(LineRenderer line, Color color)
    {
        line.startColor = color;
        line.endColor = color;
    }

    public static Transform BuildEnvironment(Material soil)
    {
        var terrain = new GameObject("Terrain");
        terrain.AddComponent<MeshFilter>().sharedMesh = TerrainMesh(160f, 320, GroundPatch.Half);
        terrain.AddComponent<MeshRenderer>().sharedMaterial = soil;
        var props = new GameObject("Site scenery").transform;

        var concrete = Mat(new Color(0.62f, 0.62f, 0.6f), 0f, 0.15f);
        var rock = Mat(new Color(0.38f, 0.36f, 0.33f), 0f, 0.1f);
        var blue = Mat(new Color(0.14f, 0.32f, 0.55f), 0.3f, 0.5f);
        var orange = Mat(new Color(0.9f, 0.38f, 0.1f), 0.2f, 0.5f);
        var steel = Mat(new Color(0.25f, 0.26f, 0.28f), 0.7f, 0.4f);
        var lamp = Mat(new Color(1f, 1f, 0.9f), 0f, 0.5f);
        lamp.EnableKeyword("_EMISSION");
        lamp.SetColor("_EmissionColor", new Color(1f, 0.95f, 0.8f) * 2.5f);

        var random = new System.Random(11);
        for (int i = 0; i < 24; i++)
        {
            if (random.NextDouble() < 0.4) continue;
            float angle = i * Mathf.PI * 2f / 24f;
            var barrier = Box("Barrier", props, new Vector3(Mathf.Cos(angle) * 24f, 0.4f, Mathf.Sin(angle) * 24f),
                new Vector3(2.4f, 0.8f, 0.6f), concrete);
            barrier.rotation = Quaternion.Euler(0, -angle * Mathf.Rad2Deg + 90f, 0);
        }

        Box("Container", props, new Vector3(-30f, 1.3f, 33f), new Vector3(6f, 2.6f, 2.4f), blue);
        Box("Container", props, new Vector3(-30f, 3.9f, 33f), new Vector3(6f, 2.6f, 2.4f), orange);
        Box("Container", props, new Vector3(-22f, 1.3f, 34f), new Vector3(6f, 2.6f, 2.4f), orange);
        Cyl("Light mast", props, new Vector3(28f, 3f, -24f), 0.2f, 6f, Quaternion.identity, steel);
        Box("Work light", props, new Vector3(28f, 6.2f, -24f), new Vector3(1.6f, 0.5f, 0.3f), lamp);
        for (int i = 0; i < 6; i++)
            Cyl("Barrel", props, new Vector3(27f + (i % 3) * 0.75f, 0.45f, 27f + (i / 3) * 0.75f), 0.6f, 0.9f,
                Quaternion.identity, i % 2 == 0 ? orange : blue);

        for (int i = 0; i < 18; i++)
        {
            float angle = (float)random.NextDouble() * Mathf.PI * 2f;
            float distance = 23f + (float)random.NextDouble() * 22f;
            float size = 1.2f + (float)random.NextDouble() * 2.8f;
            float x = Mathf.Cos(angle) * distance, z = Mathf.Sin(angle) * distance;
            var boulder = Part(PrimitiveType.Sphere, "Boulder", props, new Vector3(x, Height(x, z) + size * 0.15f, z),
                new Vector3(size, size * 0.7f, size * 0.85f), Quaternion.Euler(0, (float)random.NextDouble() * 360f, 0), rock);
            boulder.name = "Boulder";
        }
        return props;
    }

    public static void BuildSiteYard(Transform parent)
    {
        var wood = Mat(new Color(0.48f, 0.33f, 0.18f), 0f, 0.15f);
        var steel = Mat(new Color(0.25f, 0.27f, 0.28f), 0.55f, 0.28f);
        var blue = Mat(new Color(0.18f, 0.32f, 0.43f), 0.2f, 0.3f);
        var concrete = Mat(new Color(0.53f, 0.52f, 0.47f), 0f, 0.1f);
        var tape = Mat(new Color(0.9f, 0.72f, 0.16f), 0f, 0.2f);
        var root = new GameObject("Visual-only perimeter staging yard").transform;
        root.SetParent(parent, false);
        Box("Site office", root, new Vector3(-42f, 1.4f, -95f), new Vector3(7f, 2.8f, 3f), blue);
        Box("Office door", root, new Vector3(-43.8f, 1.1f, -93.47f), new Vector3(1f, 2.2f, 0.06f), steel);
        Box("Office window", root, new Vector3(-40.8f, 1.7f, -93.46f), new Vector3(1.7f, 0.9f, 0.07f), Glass());
        for (int i = 0; i < 10; i++)
            Box("Office corrugation", root, new Vector3(-45f + i * 0.65f, 1.4f, -93.48f),
                new Vector3(0.035f, 2.5f, 0.035f), steel);
        for (int stack = 0; stack < 4; stack++)
        {
            float x = -26f + stack * 4f;
            for (int board = 0; board < 5; board++)
                Box("Material pallet board", root, new Vector3(x, 0.17f, -94.5f + board * 0.28f),
                    new Vector3(2.6f, 0.1f, 0.22f), wood);
            for (int side = -1; side <= 1; side += 2)
                Box("Pallet bearer", root, new Vector3(x + side, 0.07f, -94f), new Vector3(0.15f, 0.14f, 1.6f), wood);
            for (int layer = 0; layer < 3; layer++)
                Box("Stacked form panels", root, new Vector3(x, 0.3f + layer * 0.14f, -94f),
                    new Vector3(2.4f, 0.1f, 1.4f), wood);
        }
        for (int row = 0; row < 3; row++)
            for (int bar = 0; bar < 8; bar++)
                Cyl("Staged rebar bundle", root, new Vector3(5f + bar * 0.1f, 0.15f + row * 0.08f, -94f),
                    0.055f, 5f, AlongZ, steel);
        for (int pipe = 0; pipe < 4; pipe++)
            Cyl("Drainage pipe stock", root, new Vector3(18f + pipe * 0.9f, 0.4f, -94.5f),
                0.75f, 3.5f, AlongZ, concrete);
        for (int sign = 0; sign < 4; sign++)
        {
            float x = 33f + sign * 2.5f;
            Box("Pedestrian barrier foot", root, new Vector3(x, 0.08f, -93f), new Vector3(1.8f, 0.16f, 0.6f), concrete);
            Box("Pedestrian barrier", root, new Vector3(x, 0.8f, -93f), new Vector3(1.7f, 0.22f, 0.08f), tape);
            for (int side = -1; side <= 1; side += 2)
                Cyl("Barrier upright", root, new Vector3(x + side * 0.65f, 0.5f, -93f),
                    0.07f, 0.9f, Quaternion.identity, steel);
        }
    }
}
