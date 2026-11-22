using System.Collections;
using System.Collections.Generic;
using UnityEngine;

//瞳孔(開口)の形。回折スパイクの本数と向きになる(Importer が spikeCount / spikeAngle に変換する)
//enum は数値でシリアライズされるので、追加は末尾に行う
public enum PupilShape
{
    [InspectorName("円形(光条なし)")] Round,
    [InspectorName("縦スリット(横に伸びる光条)")] VerticalSlit,
    [InspectorName("横スリット(縦に伸びる光条)")] HorizontalSlit,
    [InspectorName("絞り羽根")] Blades,
}

//測光の方式(順応量の決め方)。enum は数値でシリアライズされるので、追加は末尾に行う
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
    [Tooltip("この色温度(K)の光を白と感じる。Manager の isUseWhiteReference が ON のとき、分光感度の色をこの温度の色で割って正規化する")]
    public float whiteTeff = 5772f;

    [Header("明るさ (明るさの物差し StE lx は人間基準で共通)")]
    [Tooltip("感度: 同じ光をどれだけ明るく感じるか(intensityBase と天体・空の描画への倍率)")]
    [Min(0f)] public float sensitivity = 1f;
    [Tooltip("暗所視境界(lx): 順応量がこれより暗いと、明るさを照度に比例して落とす(旧 Manager の thresholdLx)")]
    [Min(0f)] public float scotopicLx = 3f;
    [Tooltip("明順応限界(lx): 順応量がこれより明るいと、超えた分は対数圧縮が効かず線形に明るくなり、白に潰れる。0で無効")]
    [Min(0f)] public float photopicLx = 300000f;
    [Tooltip("ダイナミックレンジ: 一度に見分けられる明暗の幅(旧 Manager の dynamicRange)")]
    [Range(-3.0f, 1.0f)] public float dynamicRange = -1f;

    [Header("瞳孔(開口)の形 (回折スパイクと PSF)")]
    [Tooltip("瞳孔の形。円形は光条なし、縦スリットは横に伸びる光条2本、横スリットは縦に伸びる光条2本、絞り羽根は偶数枚ならその本数、奇数枚なら2倍の本数")]
    public PupilShape pupilShape = PupilShape.Blades;
    [Tooltip("絞り羽根の枚数(絞り羽根のときだけ使う)")]
    [Range(2, 16)] public int bladeCount = 8;
    [Tooltip("光条の回転角(度)")]
    [Range(0f, 360f)] public float spikeAngle = 0f;
    [Tooltip("光条の太さの下限(画面ピクセル)。視直径が解像力以下のときの太さ")]
    [Range(0.1f, 16f)] public float spikeWidthMin = 1.1f;
    [Tooltip("光条の太さの指数: 太さ = spikeWidthMin × (視直径 / 解像力)^この値。0で一定、1で視直径に比例")]
    [Range(0f, 2f)] public float spikeWidthExponent = 1f;
    [Tooltip("解像力(分角)。これより小さい天体は、光がこの大きさの円盤に広がったとみなして面輝度を求める")]
    [Range(0.01f, 60f)] public float resolvingPower = 20f;
    [Tooltip("点広がり関数(PSF)のテクスチャ(RGBを使い、中心が天体の位置)。未設定ならマテリアルのものを使う")]
    public Texture2D psfTexture;

    [Header("順応の速さ (実時間の秒)")]
    [Tooltip("明るさへの慣れ(明順応)の時定数(秒)。順応量が明るくなるとき")]
    [Min(0f)] public float adaptBrightTime = 1f;
    [Tooltip("暗さへの慣れ(暗順応)の時定数(秒)。順応量が暗くなるとき")]
    [Min(0f)] public float adaptDarkTime = 20f;

    [Header("測光の方式")]
    [Tooltip("全体: 地面の全光量 + 空の明るさ。中央重点・スポット: それに、頭の正面に近い光源の直接光を重みを付けて足す")]
    public MeteringMode meteringMode = MeteringMode.Average;
    [Tooltip("測光の角度(度)。中央重点は重みが 1/e になる角度、スポットは測光する円錐の半径")]
    [Range(0.5f, 90f)] public float meteringAngle = 30f;
    [Tooltip("視野に入った光源の直接光を、地面の照度の何倍として順応量に足すか")]
    [Min(0f)] public float meteringSourceGain = 1f;

    [Header("暗い側: プルキンエ現象")]
    [Tooltip("暗所視境界の下で色が抜けて青みがかる強さ(0で無効)")]
    [Range(0f, 1f)] public float purkinjeStrength = 0.6f;
    [Tooltip("暗所視の色(この色に輝度を掛けた色へ寄せる。最大成分を1に正規化して使う)")]
    public Color purkinjeTint = new Color(0.7f, 0.82f, 1f, 1f);
    [Tooltip("暗所視境界から何桁暗くなると最大の強さになるか")]
    [Range(0.1f, 6f)] public float purkinjeRange = 2f;

    [Header("明るい側: 残像と回復")]
    [Tooltip("明順応限界を超えて飽和し続けたときに、感度が最大でどれだけ落ちるか(0で無効、1で真っ暗)")]
    [Range(0f, 1f)] public float afterimageDepth = 0.5f;
    [Tooltip("感度の低下が最大になるまでの飽和の時間(秒)")]
    [Min(0.01f)] public float afterimageBuildTime = 10f;
    [Tooltip("飽和が終わってから感度が戻る時定数(秒)")]
    [Min(0.01f)] public float afterimageRecoveryTime = 30f;

    // Start is called before the first frame update
    void OnValidate()
    {
        if (tempPresets == null) { return; }
        foreach (TempColorRelations rel in tempPresets)
        {
            if (rel.name == "" || rel.name == null) { continue; }
            rel.teff = float.Parse(rel.name);
        }
    }

    // Update is called once per frame
    void Update()
    {

    }

    /// <summary>
    /// 瞳孔の形から回折スパイクの本数と回転角を求める(Importer が使う)。本数0は光条なし
    /// </summary>
    public void GetSpikeShape(out int count, out float angle)
    {
        angle = spikeAngle;
        switch (pupilShape)
        {
            case PupilShape.Round:
                count = 0;
                break;
            case PupilShape.VerticalSlit:
                count = 2; //スリットに垂直な向き(横)に伸びる。光条の角度0が横
                break;
            case PupilShape.HorizontalSlit:
                count = 2;
                angle += 90f;
                break;
            default:
                int n = Mathf.Max(bladeCount, 2);
                count = n % 2 == 0 ? n : 2 * n; //奇数枚の羽根は光条が重ならず2倍になる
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

    public Color TempToColor(TempColorRelations[] presets, float teff, float alpha) //温度を色に変換
    {
        Color returnColor = new Color(0, 0, 0, 0);
        float lerpFactor; //補間係数
        //Debug.Log(presets[0].teff);
        for (int i = 1; i < presets.Length; i++)
        {

            //Debug.Log(presets[i].teff);

            if (teff < presets[i].teff) //どの区間にあるか一つずつ走査する
            {
                lerpFactor = Mathf.InverseLerp(presets[i - 1].teff, presets[i].teff, teff); //現在の区間の温度とその先の温度から補間係数を計算
                returnColor = Color.Lerp(presets[i - 1].color, presets[i].color, lerpFactor); //色を線形補間
                //Debug.Log("temp : " + teff + " color : " + returnColor);
                //Debug.Log("indextemp" + presets[i].teff + "lerpF : " + lerpFactor);
                returnColor = new Color(returnColor.r, returnColor.g, returnColor.b, alpha);
                return returnColor;
            }
        }
        returnColor = presets[presets.Length - 1].color; //どこにも入らなかったら最後の温度より上 = 最後の色を代入
        Color returnColorWithAlpha = new Color(returnColor.r, returnColor.g, returnColor.b, alpha); //アルファをかける
        return returnColorWithAlpha;
    }
}
