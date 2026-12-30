using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>StECloud の雲の層 1 つ分(エディタ専用。ランタイムでは参照しない)</summary>
//詳細: docs/cloud.md
[CreateAssetMenu(fileName = "Cloud", menuName = "StellarEngine/Cloud")]
public class CloudAsset : ScriptableObject
{
    [Header("形")]
    [Tooltip("A を雲の濃さに使う・Wrap Mode は Repeat")] public Texture2D map;
    [Tooltip("km・雲マップ 1 枚が覆う大きさ")] public float tileSize = 40f; //km

    [Header("高さ(km、海抜0基準)")]
    public float bottom = 1.5f; //km
    public float top = 4f; //km
    [Tooltip("km・層の厚さの半分まで")] public float softBottom = 0.3f; //km
    [Tooltip("km・層の厚さの半分まで")] public float softTop = 1f; //km

    [Header("被覆")]
    [Range(0f, 1f), Tooltip("0 で雲なし・1 で全天")] public float coverage = 0.5f;
    [Range(0.001f, 1f), Tooltip("雲マップの値の幅・小さいほど輪郭がくっきり")] public float edgeWidth = 0.2f;
    [Tooltip("鉛直の τ・積雲は 10〜50 程度")] public float opticalDepth = 20f;

    [Header("雲頂の形")]
    [Range(0f, 1f), Tooltip("0 で鉛直な柱・大きいほど丸く低い")] public float roundness = 0.6f;
    [Range(0f, 1f), Tooltip("0 でノイズなし・1 で雲頂の高さが 0〜2 倍")] public float topNoise = 0.5f;
    [Tooltip("km・マップの大きさを割り切れる数に丸める")] public float topNoiseSize = 4f; //km
    [Tooltip("km・0 でぼかさない")] public float shapeSize = 2f; //km

    [Header("縁の侵食(3D ノイズ)")]
    [Tooltip("km・マップを割り切れる数に丸める、0 で使わない")] public float detailNoiseSize = 1f; //km
    [Range(0f, 1f), Tooltip("雲マップの値から引く量の倍率")] public float detailStrength = 0.5f;
    [Tooltip("大きいほど縁だけを削る")] public float erosionEdge = 2f;

    [Header("散乱")]
    [Tooltip("RGB 0〜1・水の雲はほぼ 1")] public Vector3 albedo = new Vector3(0.99f, 0.99f, 0.99f);
    [Range(-0.99f, 0.99f), Tooltip("HG の g・水の雲は 0.85 程度")] public float phaseG = 0.8f;
    [Range(0f, 1f), Tooltip("位相関数のうち等方散乱にする割合")] public float isotropicRatio = 0.3f;
    public float ambientScale = 1f;

    [Header("風")]
    [Tooltip("度・吹いていく向き(北から東回り)")] public float windDirection = 90f; //deg
    [Tooltip("km/h・時間倍率で速くなる")] public float windSpeed = 30f; //km/h

    [Header("描画")]
    [Tooltip("km・観測者から")] public float maxDistance = 200f; //km

    [Header("焼き込み")]
    [Tooltip("右上のメニュー「雲マップを焼き込む」で作る")]
    public Texture2D bakedMap;

    //焼き込んだときの値(焼き込みが今の雲マップと揃っているかの確認用)
    [SerializeField, HideInInspector] private Texture2D baked_map;
    [SerializeField, HideInInspector] private string baked_hash;
    [SerializeField, HideInInspector] private int baked_version;
    [SerializeField, HideInInspector] private float baked_tileSize;
    [SerializeField, HideInInspector] private float baked_noiseSize;

    //焼き込みの形式を変えたら上げる(古い版は焼き直しを促される)
    private const int BAKE_VERSION = 3;
    private const int NOISE_OCTAVES = 4; //StECloud.shader の CLOUD_NOISE_OCTAVES と揃える
    //1 だと横もぼける(詳細: docs/cloud.md 焼き込んだ雲マップ)
    //品質設定の Anisotropic Textures が Disabled だと効かない
    private const int BAKE_ANISO_LEVEL = 16;

#if UNITY_EDITOR
    /// <summary>焼き込んだ雲マップが今の雲マップ・焼き込みの形式と揃っているか</summary>
    public bool IsMapBakeUpToDate()
    {
        return bakedMap != null && map != null
            && baked_version == BAKE_VERSION
            && baked_map == map
            && baked_hash == map.imageContentsHash.ToString()
            && Mathf.Approximately(baked_tileSize, tileSize)
            && Mathf.Approximately(baked_noiseSize, topNoiseSize);
    }

    [ContextMenu("雲マップを焼き込む")]
    public void BakeMap()
    {
        if (map == null)
        {
            Debug.LogError("StE_CloudAsset: 雲マップを設定してください (" + name + ")");
            return;
        }
        string path = AssetDatabase.GetAssetPath(this);
        if (string.IsNullOrEmpty(path))
        {
            Debug.LogError("StE_CloudAsset: アセットとして保存してから焼き込んでください (" + name + ")");
            return;
        }

        //読み込み不可のテクスチャも読めるよう RenderTexture を通す(A は sRGB の変換を受けない)
        int w = map.width;
        int h = map.height;
        RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
        RenderTexture prev = RenderTexture.active;
        Graphics.Blit(map, rt);
        RenderTexture.active = rt;
        Texture2D tmp = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
        tmp.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tmp.Apply(false, false);
        RenderTexture.active = prev;
        RenderTexture.ReleaseTemporary(rt);
        Color[] src = tmp.GetPixels();
        DestroyImmediate(tmp);

        int n0 = w * h;
        float[] lr = new float[n0], lg = new float[n0], la = new float[n0], lmax = new float[n0];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                float m = Mathf.Clamp01(src[i].a);
                lr[i] = CloudFbm((x + 0.5f) / w, (y + 0.5f) / h, Mathf.Max(w, h));
                lg[i] = m * m;
                la[i] = m;
                lmax[i] = m;
            }
        }

        Undo.RecordObject(this, "Bake Cloud Map");

        //詳細: docs/cloud.md 焼き込んだ雲マップ
        Texture2D tex = new Texture2D(w, h, TextureFormat.RGBAHalf, true, true);
        tex.name = name + "_BakedMap";
        tex.wrapMode = TextureWrapMode.Repeat;
        tex.filterMode = FilterMode.Trilinear;
        tex.anisoLevel = BAKE_ANISO_LEVEL;
        int lw = w, lh = h;
        for (int mip = 0; mip < tex.mipmapCount; mip++)
        {
            Color[] cols = new Color[lw * lh];
            for (int y = 0; y < lh; y++)
            {
                for (int x = 0; x < lw; x++)
                {
                    float mx = 0f;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int sx = (x + dx + lw) % lw, sy = (y + dy + lh) % lh;
                            mx = Mathf.Max(mx, lmax[sy * lw + sx]);
                        }
                    }
                    int i = y * lw + x;
                    cols[i] = new Color(lr[i], lg[i], mx, la[i]);
                }
            }
            tex.SetPixels(cols, mip);
            if (lw == 1 && lh == 1) { break; }
            int nw = Mathf.Max(lw / 2, 1), nh = Mathf.Max(lh / 2, 1);
            float[] nr = new float[nw * nh], ng = new float[nw * nh], na = new float[nw * nh], nmax = new float[nw * nh];
            for (int y = 0; y < nh; y++)
            {
                for (int x = 0; x < nw; x++)
                {
                    float sr = 0f, sg = 0f, sa = 0f, smax = 0f;
                    for (int k = 0; k < 4; k++)
                    {
                        int sx = Mathf.Min(2 * x + (k & 1), lw - 1), sy = Mathf.Min(2 * y + (k >> 1), lh - 1);
                        int j = sy * lw + sx;
                        sr += lr[j]; sg += lg[j]; sa += la[j]; smax = Mathf.Max(smax, lmax[j]);
                    }
                    int i = y * nw + x;
                    nr[i] = sr * 0.25f; ng[i] = sg * 0.25f; na[i] = sa * 0.25f; nmax[i] = smax;
                }
            }
            lr = nr; lg = ng; la = na; lmax = nmax;
            lw = nw; lh = nh;
        }
        tex.Apply(false, false);

        if (bakedMap != null && AssetDatabase.GetAssetPath(bakedMap) == path)
        {
            EditorUtility.CopySerialized(tex, bakedMap); //参照を保つため
            DestroyImmediate(tex);
            EditorUtility.SetDirty(bakedMap);
        }
        else
        {
            AssetDatabase.AddObjectToAsset(tex, this);
            bakedMap = tex;
        }

        baked_map = map;
        baked_hash = map.imageContentsHash.ToString();
        baked_version = BAKE_VERSION;
        baked_tileSize = tileSize;
        baked_noiseSize = topNoiseSize;

        EditorUtility.SetDirty(this);
        AssetDatabase.SaveAssets();
        AssetDatabase.ImportAsset(path);
        Debug.Log("StE_CloudAsset: 雲マップを焼き込みました (" + name + ", " + w + " × " + h + ")");
    }

    //StECloud.shader の CloudFbm と式を揃える(詳細: docs/cloud.md 焼き込んだ雲マップ)
    private float CloudFbm(float u, float v, int texSize)
    {
        float period = Mathf.Max(Mathf.Round(Mathf.Max(tileSize, 1e-3f) / Mathf.Max(topNoiseSize, 1e-3f)), 1f);
        float x = u * period, y = v * period;
        float sum = 0f, amp = 0.5f, ampSum = 0f;
        for (int o = 0; o < NOISE_OCTAVES; o++)
        {
            float wgt = Mathf.Clamp01(Mathf.Log(Mathf.Max(texSize / period, 1e-3f), 2f));
            sum += amp * Mathf.Lerp(0.5f, CloudValueNoise(x, y, period), wgt);
            ampSum += amp;
            x *= 2f; y *= 2f; period *= 2f; amp *= 0.5f;
        }
        return sum / ampSum;
    }

    private static float CloudValueNoise(float x, float y, float period)
    {
        float ix = Mathf.Floor(x), iy = Mathf.Floor(y);
        float fx = x - ix, fy = y - iy;
        float ux = fx * fx * (3f - 2f * fx), uy = fy * fy * (3f - 2f * fy);
        float x0 = ix - period * Mathf.Floor(ix / period), y0 = iy - period * Mathf.Floor(iy / period);
        float x1 = x0 + 1f, y1 = y0 + 1f;
        x1 -= period * Mathf.Floor(x1 / period);
        y1 -= period * Mathf.Floor(y1 / period);
        float v00 = CloudHash((uint)x0, (uint)y0), v10 = CloudHash((uint)x1, (uint)y0);
        float v01 = CloudHash((uint)x0, (uint)y1), v11 = CloudHash((uint)x1, (uint)y1);
        return Mathf.Lerp(Mathf.Lerp(v00, v10, ux), Mathf.Lerp(v01, v11, ux), uy);
    }

    //0〜1・StECloud.shader の CloudHash と揃える
    private static float CloudHash(uint px, uint py)
    {
        unchecked
        {
            uint hh = (px * 0x8da6b343u) ^ (py * 0xd8163841u);
            hh ^= hh >> 13;
            hh *= 0x5bd1e995u;
            hh ^= hh >> 15;
            return (hh & 0x00FFFFFFu) / 16777215f;
        }
    }
#endif
}
