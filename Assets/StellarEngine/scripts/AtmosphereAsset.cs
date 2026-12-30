using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>StEAtmosphere の大気の設定(エディタ専用。ランタイムでは参照しない)</summary>
//焼き込みの式は AtmosphereLUTBaker の物理モード・StEAtmosphere.shader と揃える
[CreateAssetMenu(fileName = "Atmosphere", menuName = "StellarEngine/Atmosphere")]
public class AtmosphereAsset : ScriptableObject
{
    private const float MAX_EXPONENT = 80f; //StEAtmosphere.shader の MAX_EXPONENT と揃える

    [Header("大気の形")]
    [Tooltip("km・密度が 1/e になる高さ")] public float scaleHeight = 8f; //km
    [Tooltip("km")] public float planetRadius = 6371f; //km

    [Header("散乱")]
    [Tooltip("RGB・海抜 0 から天頂までの Rayleigh と Mie の分")] public Vector3 zenithOpticalDepth = new Vector3(0.06f, 0.12f, 0.25f);
    [Range(0f, 1f), Tooltip("位相関数に占める Mie の割合")] public float mieRatio = 0.1f;
    [Range(0f, 0.99f), Tooltip("HG の g・大きいほど前方に散乱")] public float mieG = 0.76f;

    [Header("密度")]
    [Range(0f, 10f), Tooltip("Manager の atmOpacity の初期値")] public float density = 1f;

    [Header("吸収層(最大4層。StarSystemManager.MAX_ABSORB_LAYER と揃える)")]
    [Tooltip("吸収層。空の要素は無視する")] public List<AbsorbLayerAsset> absorbLayers = new List<AbsorbLayerAsset>();
    [Tooltip("ON で層自身の散乱光も描く(負荷が増える)")] public bool isUseLayerScatter = false;
    [Tooltip("LUT の明るさに対する倍率")] public float layerScatterBrightness = 1f;

    [Header("LUT(物理パラメータから焼き込む)")]
    [Tooltip("地平線の色がほぼこの値になる")] public float lutBrightness = 1f;
    [Range(16, 1024), Tooltip("天頂角の分割数")] public int lutWidth = 128;
    [Tooltip("右上のメニュー「LUT を焼き込む」で作る")] public Texture2D lut;

    //焼き込んだときの値(LUT が今の値と揃っているかの確認用)
    [SerializeField, HideInInspector] private Vector3 baked_zenithOpticalDepth;
    [SerializeField, HideInInspector] private float baked_scaleHeight, baked_planetRadius, baked_lutBrightness;
    [SerializeField, HideInInspector] private int baked_lutWidth;
    [SerializeField, HideInInspector] private int baked_version; //焼き込みの式の版(LUT_BAKE_VERSION)

    //焼き込みの式を変えたら上げる(古い版の LUT は焼き直しを促される)
    private const int LUT_BAKE_VERSION = 2;

    /// <summary>LUT が今の値で焼き込まれているか(Mie の値は LUT に入らないので比べない)</summary>
    public bool IsLUTUpToDate()
    {
        return lut != null
            && baked_zenithOpticalDepth == zenithOpticalDepth
            && baked_scaleHeight == scaleHeight
            && baked_planetRadius == planetRadius
            && baked_lutBrightness == lutBrightness
            && baked_lutWidth == lutWidth
            && baked_version == LUT_BAKE_VERSION;
    }

#if UNITY_EDITOR
    [ContextMenu("LUT を焼き込む")]
    public void BakeLUT()
    {
        if (scaleHeight <= 0f || planetRadius <= 0f)
        {
            Debug.LogError("StE_AtmosphereAsset: スケールハイト・天体の半径は正の値にしてください (" + name + ")");
            return;
        }
        string path = AssetDatabase.GetAssetPath(this);
        if (string.IsNullOrEmpty(path))
        {
            Debug.LogError("StE_AtmosphereAsset: アセットとして保存してから焼き込んでください (" + name + ")");
            return;
        }

        //式は AtmosphereLUTBaker の物理モードと揃える
        int width = Mathf.Clamp(lutWidth, 16, 1024);
        float X = planetRadius / scaleHeight;
        float[] tau = { zenithOpticalDepth.x, zenithOpticalDepth.y, zenithOpticalDepth.z };
        Color[] pixels = new Color[width];
        for (int x = 0; x < width; x++)
        {
            float zenith = (x + 0.5f) / width * 90f;
            float viewColumn = ChapmanColumn(X, 0f, Mathf.Cos(zenith * Mathf.Deg2Rad));
            Color result = Color.white;
            for (int c = 0; c < 3; c++)
            {
                result[c] = lutBrightness * (1f - Mathf.Exp(-Mathf.Min(Mathf.Max(tau[c], 0f) * viewColumn, MAX_EXPONENT)));
            }
            pixels[x] = result;
        }

        Undo.RecordObject(this, "Bake Atmosphere LUT");

        //幅が変わっても参照を保つため、同じオブジェクトの中身を入れ替える
        Texture2D tex = new Texture2D(width, 1, TextureFormat.RGBAFloat, false, true);
        tex.name = name + "_LUT";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;
        tex.SetPixels(pixels);
        tex.Apply(false, false);

        if (lut != null && AssetDatabase.GetAssetPath(lut) == path)
        {
            EditorUtility.CopySerialized(tex, lut);
            DestroyImmediate(tex);
            EditorUtility.SetDirty(lut);
        }
        else
        {
            AssetDatabase.AddObjectToAsset(tex, this);
            lut = tex;
        }

        baked_zenithOpticalDepth = zenithOpticalDepth;
        baked_scaleHeight = scaleHeight;
        baked_planetRadius = planetRadius;
        baked_lutBrightness = lutBrightness;
        baked_lutWidth = lutWidth;
        baked_version = LUT_BAKE_VERSION;

        EditorUtility.SetDirty(this);
        AssetDatabase.SaveAssets();
        AssetDatabase.ImportAsset(path);
        Debug.Log(string.Format("StE_AtmosphereAsset: LUT を焼き込みました ({0})\n天頂 {1} / 地平線 {2}", name, pixels[0], pixels[width - 1]));
    }

    //erfcx(y) = e^(y²) erfc(y) の有理近似(y ≥ 0。相対誤差 0.06% 以下)。StEAtmosphereCommon.cginc の StE_Erfcx と係数を揃える
    private static float Erfcx(float y)
    {
        return (1f + y * (1.2206704f + y * 0.5619321f)) / (1f + y * (2.3612200f + y * (2.1489556f + y * 0.9959987f)));
    }

    //x は H 単位の半径・cosChi ≥ 0。Chapman 関数 √(πx/2)·erfcx(√(x/2)·cosχ)
    private static float ChapmanUp(float x, float cosChi)
    {
        float s = Mathf.Sqrt(x);
        return 1.2533141f * s * Erfcx(0.70710678f * s * cosChi);
    }

    //海抜 0 の密度 × H を 1 とした値。StEAtmosphereCommon.cginc と式を揃える
    private static float ChapmanColumn(float X, float h, float cosChi)
    {
        if (cosChi >= 0) { return ChapmanUp(X + h, cosChi) * Mathf.Exp(-h); }

        float x0 = Mathf.Sqrt(Mathf.Clamp01(1f - cosChi * cosChi)) * (X + h);
        return 2.5066283f * Mathf.Sqrt(x0) * Mathf.Exp(Mathf.Min(X - x0, MAX_EXPONENT)) - ChapmanUp(X + h, -cosChi) * Mathf.Exp(-h); //2√(π x0 / 2)
    }
#endif
}
