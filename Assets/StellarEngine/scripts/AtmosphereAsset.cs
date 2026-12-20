using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

/// <summary>
/// StEAtmosphere の大気の設定。エディタ専用のデータ定義で、ランタイムでは参照しない。
/// StarSystemImporter の atmosphereOverride に設定すると、Importer が StarSystemManager に値を書き込む
/// (将来の天体ごとの大気プリセットより優先する)。
/// LUT はこの Asset の値から焼き込む(インスペクタの右上のメニュー「LUT を焼き込む」)。LUT はこの Asset のサブアセットとして保存する。
/// 焼き込みの式は AtmosphereLUTBaker(物理パラメータから焼くモード)・StEAtmosphere.shader と揃える
/// </summary>
[CreateAssetMenu(fileName = "Atmosphere", menuName = "StellarEngine/Atmosphere")]
public class AtmosphereAsset : ScriptableObject
{
    private const float MAX_EXPONENT = 80f; //StEAtmosphere.shader の MAX_EXPONENT と揃える

    [Header("大気の形")]
    [Tooltip("スケールハイト(km)。密度が 1/e になる高さ")] public float scaleHeight = 8f; //km
    [Tooltip("天体の半径(km)。大気の球の曲がり方に使う")] public float planetRadius = 6371f; //km

    [Header("散乱")]
    [Tooltip("海抜0から天頂方向の光学的厚さ(RGB)。Rayleigh + Mie の散乱の強さと色")] public Vector3 zenithOpticalDepth = new Vector3(0.06f, 0.12f, 0.25f);
    [Range(0f, 1f), Tooltip("位相関数に占める Mie 散乱の割合")] public float mieRatio = 0.1f;
    [Range(0f, 0.99f), Tooltip("Mie 散乱の非対称係数 g(大きいほど前方に強く散乱する)")] public float mieG = 0.76f;

    [Header("密度")]
    [Range(0f, 10f), Tooltip("大気密度の倍率(StarSystemManager の atmOpacity の初期値。実行中は同期・デバッグ UI で変わる)")] public float density = 1f;

    [Header("吸収層(最大4層。StarSystemManager.MAX_ABSORB_LAYER と揃える)")]
    [Tooltip("吸収層。空の要素は無視する")] public List<AbsorbLayerAsset> absorbLayers = new List<AbsorbLayerAsset>();
    [Tooltip("ON: 吸収層を消散層(吸収 + 散乱)として扱い、層自身の散乱光を描く(アルベド・g を使う。負荷が増える)。OFF: 吸収だけ")] public bool isUseLayerScatter = false;
    [Tooltip("層の散乱光の明るさ(LUT の明るさに対する倍率)")] public float layerScatterBrightness = 1f;

    [Header("LUT(物理パラメータから焼き込む)")]
    [Tooltip("視線経路の色 = 明るさ × (1 - e^(-τ × 視線の空気の量))。地平線の色がほぼこの値になる")] public float lutBrightness = 1f;
    [Range(16, 1024), Tooltip("LUT の幅(天頂角の分割数)")] public int lutWidth = 128;
    [Tooltip("焼き込んだ LUT(このアセットのサブアセット)。メニュー「LUT を焼き込む」で作る")] public Texture2D lut;

    //焼き込んだときの値(LUT が今の値と揃っているかの確認用)
    [SerializeField, HideInInspector] private Vector3 baked_zenithOpticalDepth;
    [SerializeField, HideInInspector] private float baked_scaleHeight, baked_planetRadius, baked_lutBrightness;
    [SerializeField, HideInInspector] private int baked_lutWidth;
    [SerializeField, HideInInspector] private int baked_version; //焼き込みの式の版(LUT_BAKE_VERSION)

    //焼き込みの式の版。式を変えたら上げる(古い版で焼いた LUT は IsLUTUpToDate が false になり、Importer が焼き直しを促す)
    //2：Chapman 関数を erfcx による近似に変更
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

        //吸収のない単一散乱の視線経路の色 = 明るさ × (1 - e^(-τ × 視線の空気の量))(AtmosphereLUTBaker と同じ)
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

        //サブアセットの LUT を作り直す(幅が変わることがあるので、同じオブジェクトの中身を入れ替える)
        Texture2D tex = new Texture2D(width, 1, TextureFormat.RGBAFloat, false, true);
        tex.name = name + "_LUT";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;
        tex.SetPixels(pixels);
        tex.Apply(false, false);

        if (lut != null && AssetDatabase.GetAssetPath(lut) == path)
        {
            EditorUtility.CopySerialized(tex, lut); //参照を保つため上書きする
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

    //半径 x(/H)の点から cosChi ≥ 0 の向きの空気の量(その点の密度 × H を1とした値)。Chapman 関数 √(πx/2)・erfcx(√(x/2)・cosχ)
    private static float ChapmanUp(float x, float cosChi)
    {
        float s = Mathf.Sqrt(x);
        return 1.2533141f * s * Erfcx(0.70710678f * s * cosChi);
    }

    //高さ h から天頂角 χ の向きに大気の外までの空気の柱の量(海抜0の密度 × H を1とした値。StEAtmosphereCommon.cginc と同じ式)
    private static float ChapmanColumn(float X, float h, float cosChi)
    {
        if (cosChi >= 0) { return ChapmanUp(X + h, cosChi) * Mathf.Exp(-h); }

        float x0 = Mathf.Sqrt(Mathf.Clamp01(1f - cosChi * cosChi)) * (X + h);
        return 2.5066283f * Mathf.Sqrt(x0) * Mathf.Exp(Mathf.Min(X - x0, MAX_EXPONENT)) - ChapmanUp(X + h, -cosChi) * Mathf.Exp(-h); //2√(π x0 / 2)
    }
#endif
}
