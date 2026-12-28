using UnityEditor;
using UnityEngine;

/// <summary>
/// 雲(StECloud)の縁の侵食に使う、タイル状の 3D ノイズ(64³、R8、ミップ付き)を作り、アセットとして保存する
/// (StarSystemManager の cloudDetailNoise に設定する)。
/// 値は反転した Worley ノイズ(1 - 最も近い特徴点までの距離)を 3 オクターブ重ねたもの(もこもこの形)で、全体を 0〜1 に引き伸ばす。
/// ・各オクターブは 1 辺を CELLS 個の格子に分け、格子ごとに 1 つの特徴点を置く(上下左右前後につながる。タイルの継ぎ目が出ない)
/// ・ミップは 2×2×2 の平均で自分で作る(遠くでノイズが平均に寄る)
/// ・繰り返し・トライリニア
/// </summary>
public static class WorleyNoise3DGenerator
{
    private const int SIZE = 64;
    private static readonly int[] CELLS = { 4, 8, 16 }; //オクターブごとの格子の数(1 辺)
    private static readonly float[] WEIGHTS = { 0.625f, 0.25f, 0.125f };
    private const int SEED = 24680;
    private const string ASSET_PATH = "Assets/StellarEngine/sky/Cloud/WorleyNoise64.asset";

    [MenuItem("StellarEngine/Generate Worley Noise 3D")]
    public static void Generate()
    {
        int n = SIZE * SIZE * SIZE;
        float[] v = new float[n];
        for (int o = 0; o < CELLS.Length; o++)
        {
            int cells = CELLS[o];
            Vector3[] points = BuildPoints(cells, SEED + o * 7919);
            float cellSize = (float)SIZE / cells;
            for (int z = 0; z < SIZE; z++)
            {
                for (int y = 0; y < SIZE; y++)
                {
                    for (int x = 0; x < SIZE; x++)
                    {
                        //格子の単位での位置(ボクセルの中心)
                        Vector3 p = new Vector3((x + 0.5f) / cellSize, (y + 0.5f) / cellSize, (z + 0.5f) / cellSize);
                        int cx = Mathf.FloorToInt(p.x), cy = Mathf.FloorToInt(p.y), cz = Mathf.FloorToInt(p.z);
                        float best = float.MaxValue;
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            for (int dy = -1; dy <= 1; dy++)
                            {
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    int ix = cx + dx, iy = cy + dy, iz = cz + dz;
                                    int wx = Wrap(ix, cells), wy = Wrap(iy, cells), wz = Wrap(iz, cells);
                                    Vector3 f = points[(wz * cells + wy) * cells + wx];
                                    Vector3 q = new Vector3(ix + f.x, iy + f.y, iz + f.z);
                                    float d = (q - p).sqrMagnitude;
                                    if (d < best) { best = d; }
                                }
                            }
                        }
                        //最も近い特徴点までの距離は格子の単位で概ね 0〜1。反転してもこもこの形にする
                        float w = 1f - Mathf.Clamp01(Mathf.Sqrt(best));
                        v[(z * SIZE + y) * SIZE + x] += WEIGHTS[o] * w;
                    }
                }
            }
        }

        //0〜1 に引き伸ばす
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < n; i++) { lo = Mathf.Min(lo, v[i]); hi = Mathf.Max(hi, v[i]); }
        float inv = hi > lo ? 1f / (hi - lo) : 1f;
        for (int i = 0; i < n; i++) { v[i] = (v[i] - lo) * inv; }

        Texture3D tex = new Texture3D(SIZE, SIZE, SIZE, TextureFormat.R8, true);
        tex.name = "WorleyNoise64";
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.filterMode = FilterMode.Trilinear;

        //ミップ(2×2×2 の平均)
        float[] level = v;
        int size = SIZE;
        for (int mip = 0; mip < tex.mipmapCount; mip++)
        {
            Color[] cols = new Color[size * size * size];
            for (int i = 0; i < cols.Length; i++) { cols[i] = new Color(level[i], 0f, 0f, 1f); }
            tex.SetPixels(cols, mip);
            if (size == 1) { break; }
            int half = Mathf.Max(size / 2, 1);
            float[] next = new float[half * half * half];
            for (int z = 0; z < half; z++)
            {
                for (int y = 0; y < half; y++)
                {
                    for (int x = 0; x < half; x++)
                    {
                        float s = 0f;
                        for (int k = 0; k < 8; k++)
                        {
                            int sx = 2 * x + (k & 1), sy = 2 * y + ((k >> 1) & 1), sz = 2 * z + ((k >> 2) & 1);
                            s += level[(sz * size + sy) * size + sx];
                        }
                        next[(z * half + y) * half + x] = s * 0.125f;
                    }
                }
            }
            level = next;
            size = half;
        }
        tex.Apply(false, false);

        Texture3D existing = AssetDatabase.LoadAssetAtPath<Texture3D>(ASSET_PATH);
        if (existing != null)
        {
            EditorUtility.CopySerialized(tex, existing);
            Object.DestroyImmediate(tex);
            EditorUtility.SetDirty(existing);
            tex = existing;
        }
        else
        {
            AssetDatabase.CreateAsset(tex, ASSET_PATH);
        }
        AssetDatabase.SaveAssets();
        EditorGUIUtility.PingObject(tex);
        Debug.Log("StE_WorleyNoise3D: " + ASSET_PATH + " を作りました(" + SIZE + "³)。StarSystemManager の cloudDetailNoise に設定してください");
    }

    //格子ごとの特徴点(格子の中の 0〜1 の位置)
    private static Vector3[] BuildPoints(int cells, int seed)
    {
        System.Random rng = new System.Random(seed);
        Vector3[] pts = new Vector3[cells * cells * cells];
        for (int i = 0; i < pts.Length; i++)
        {
            pts[i] = new Vector3((float)rng.NextDouble(), (float)rng.NextDouble(), (float)rng.NextDouble());
        }
        return pts;
    }

    private static int Wrap(int i, int n)
    {
        int r = i % n;
        return r < 0 ? r + n : r;
    }
}
