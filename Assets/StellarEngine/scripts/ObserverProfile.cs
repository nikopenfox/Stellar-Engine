using System.Collections;
using System.Collections.Generic;
using UnityEngine;

//enum は数値でシリアライズされるので、追加は末尾に行う
public enum PupilShape
{
    [InspectorName("円形(光条なし)")] Round,
    [InspectorName("縦スリット(横に伸びる光条)")] VerticalSlit,
    [InspectorName("横スリット(縦に伸びる光条)")] HorizontalSlit,
    [InspectorName("絞り羽根")] Blades,
}

//enum は数値でシリアライズされるので、追加は末尾に行う
public enum MeteringMode
{
    [InspectorName("全体")] Average,
    [InspectorName("中央重点")] CenterWeighted,
    [InspectorName("スポット")] Spot,
}

[CreateAssetMenu(fileName = "NewObserverProfile", menuName = "StellarEngine/ObserverProfile")]

public class ObserverProfile : ScriptableObject
{
    [Header("分光感度")]
    public float minLength;
    public float maxLength;
    public TempColorRelations[] tempPresets;

    [Header("白の基準")]
    [Tooltip("K・この色温度の光を白と感じる")]
    public float whiteTeff = 5772f;

    [Header("明るさ (明るさの物差し StE lx は人間基準で共通)")]
    [Tooltip("地上・天体・空の明るさに掛ける倍率")]
    [Min(0f)] public float sensitivity = 1f;
    [Tooltip("lx・これより暗いと照度に比例して暗くする")]
    [Min(0f)] public float scotopicLx = 3f;
    [Tooltip("lx・超えると線形に明るくなり白に潰れる(0 で無効)")]
    [Min(0f)] public float photopicLx = 300000f;
    [Tooltip("一度に見分けられる明暗の幅")]
    [Range(-3.0f, 1.0f)] public float dynamicRange = -1f;

    [Header("瞳孔(開口)の形 (回折スパイクと PSF)")]
    [Tooltip("絞り羽根が奇数枚なら光条は 2 倍の本数")]
    public PupilShape pupilShape = PupilShape.Blades;
    [Tooltip("絞り羽根のときだけ使う")]
    [Range(2, 16)] public int bladeCount = 8;
    [Tooltip("度")]
    [Range(0f, 360f)] public float spikeAngle = 0f;
    [Tooltip("画面 px・視直径が解像力以下のときの太さ")]
    [Range(0.1f, 16f)] public float spikeWidthMin = 1.1f;
    [Tooltip("0 で一定・1 で視直径に比例")]
    [Range(0f, 2f)] public float spikeWidthExponent = 1f;
    [Tooltip("分角・これより小さい天体はこの大きさに広がるとみなす")]
    [Range(0.01f, 60f)] public float resolvingPower = 20f;
    [Tooltip("RGB を使う・未設定ならマテリアルのもの")]
    public Texture2D psfTexture;

    [Header("順応の速さ (実時間の秒)")]
    [Tooltip("秒・明るくなるときの時定数")]
    [Min(0f)] public float adaptBrightTime = 1f;
    [Tooltip("秒・暗くなるときの時定数")]
    [Min(0f)] public float adaptDarkTime = 20f;

    [Header("測光の方式")]
    [Tooltip("中央重点・スポットは正面に近い光源の直接光も足す")]
    public MeteringMode meteringMode = MeteringMode.Average;
    [Tooltip("度・中央重点は重みが 1/e、スポットは円錐の半径")]
    [Range(0.5f, 90f)] public float meteringAngle = 30f;
    [Tooltip("地面の照度に対する倍率")]
    [Min(0f)] public float meteringSourceGain = 1f;

    [Header("暗い側: プルキンエ現象")]
    [Tooltip("0 で無効")]
    [Range(0f, 1f)] public float purkinjeStrength = 0.6f;
    [Tooltip("最大成分を 1 に正規化して使う")]
    public Color purkinjeTint = new Color(0.7f, 0.82f, 1f, 1f);
    [Tooltip("暗所視境界から最大の強さまでの桁数")]
    [Range(0.1f, 6f)] public float purkinjeRange = 2f;

    [Header("明るい側: 残像と回復")]
    [Tooltip("0 で無効・1 で真っ暗")]
    [Range(0f, 1f)] public float afterimageDepth = 0.5f;
    [Tooltip("秒・感度の低下が最大になるまで")]
    [Min(0.01f)] public float afterimageBuildTime = 10f;
    [Tooltip("秒・飽和が終わってから戻る時定数")]
    [Min(0.01f)] public float afterimageRecoveryTime = 30f;

    void OnValidate()
    {
        if (tempPresets == null) { return; }
        foreach (TempColorRelations rel in tempPresets)
        {
            if (rel.name == "" || rel.name == null) { continue; }
            rel.teff = float.Parse(rel.name);
        }
    }

    void Update()
    {

    }

    /// <summary>本数 0 は光条なし</summary>
    public void GetSpikeShape(out int count, out float angle)
    {
        angle = spikeAngle;
        switch (pupilShape)
        {
            case PupilShape.Round:
                count = 0;
                break;
            case PupilShape.VerticalSlit:
                count = 2; //光条の角度 0 が横
                break;
            case PupilShape.HorizontalSlit:
                count = 2;
                angle += 90f;
                break;
            default:
                int n = Mathf.Max(bladeCount, 2);
                count = n % 2 == 0 ? n : 2 * n; //奇数枚の羽根は光条が重ならず 2 倍になる
                break;
        }
    }

    [System.Serializable]
    public class TempColorRelations
    {
        public string name;
        public float teff;
        public float visibleLightRatio;
        public Color color;
    }

    public Color TempToColor(TempColorRelations[] presets, float teff, float alpha)
    {
        Color returnColor = new Color(0, 0, 0, 0);
        float lerpFactor;
        //Debug.Log(presets[0].teff);
        for (int i = 1; i < presets.Length; i++)
        {

            //Debug.Log(presets[i].teff);

            if (teff < presets[i].teff)
            {
                lerpFactor = Mathf.InverseLerp(presets[i - 1].teff, presets[i].teff, teff);
                returnColor = Color.Lerp(presets[i - 1].color, presets[i].color, lerpFactor);
                //Debug.Log("temp : " + teff + " color : " + returnColor);
                //Debug.Log("indextemp" + presets[i].teff + "lerpF : " + lerpFactor);
                returnColor = new Color(returnColor.r, returnColor.g, returnColor.b, alpha);
                return returnColor;
            }
        }
        returnColor = presets[presets.Length - 1].color; //最後の温度より上
        Color returnColorWithAlpha = new Color(returnColor.r, returnColor.g, returnColor.b, alpha);
        return returnColorWithAlpha;
    }
}
