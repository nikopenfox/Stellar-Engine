using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using StellarEngine_Bodys;
using System;

[CreateAssetMenu(fileName = "NewStarSystem", menuName = "StellarEngine/StarSystem")]
public class StarSystemAsset : ScriptableObject
{
    public List<StarData> starDatas = new List<StarData>();
    public List<PlanetData> planetDatas = new List<PlanetData>();
    [Tooltip("天体 A・B の parentBody と軌道要素は無視される")] public List<BaryCenterData> baryCenterDatas = new List<BaryCenterData>();
    public List<DiskData> diskDatas = new List<DiskData>();

    //kg・StarSystemImporter と値を揃える
    public const double MASS_SOLAR = 1.9884E+30d;
    public const double MASS_JUPITER = 1.8981E+27d;
    public const double MASS_EARTH = 5.9722E+24d;
    public const double MASS_MOON = 7.346E+22d;


    public float testFloat;
    void OnValidate()
    {
        foreach (var planet in planetDatas)
        {
        }
    }

    /// <summary>kg・スケーリング前。見つからなければ 0</summary>
    public double GetBodyMass(string bodyName)
    {
        return GetBodyMass(bodyName, 0);
    }

    private double GetBodyMass(string bodyName, int depth)
    {
        if (string.IsNullOrEmpty(bodyName)) { return 0; }

        foreach (var star in starDatas)
        {
            if (star.name == bodyName) { return star.isUseSolarUnit ? star.mass * MASS_SOLAR : star.mass; }
        }

        foreach (var planet in planetDatas)
        {
            if (planet.name == bodyName) { return GetPlanetMass(planet); }
        }

        //共通重心どうしの循環参照で無限に再帰しないよう、重心の数で打ち切る
        if (depth > baryCenterDatas.Count) { return 0; }
        foreach (var bary in baryCenterDatas)
        {
            if (bary.name == bodyName) { return GetBodyMass(bary.bodyA, depth + 1) + GetBodyMass(bary.bodyB, depth + 1); }
        }
        return 0;
    }

    public static double GetPlanetMass(PlanetData planet)
    {
        switch (planet.mrInputType)
        {
            case MassRadiusType.sun: return planet.mass * MASS_SOLAR;
            case MassRadiusType.jupiter: return planet.mass * MASS_JUPITER;
            case MassRadiusType.earth: return planet.mass * MASS_EARTH;
            case MassRadiusType.moon: return planet.mass * MASS_MOON;
            default: return planet.mass;
        }
    }

    /// <summary>重心からの軌道長半径 = 相対軌道長半径 × 相手の質量 / 合計</summary>
    [System.Serializable]
    public class BaryCenterData
    {
        public string name;
        [Tooltip("恒星・惑星・共通重心の名前")] public string bodyA;
        [Tooltip("恒星・惑星・共通重心の名前")] public string bodyB;
        [Tooltip("空なら星系の原点")] public string parentBody;

        [Header("連星の軌道 (天体Aと天体Bの相対軌道)")]
        public SMAType smaInputType;
        [Tooltip("天体 A・B の間")] public double relativeSemiMajorAxis;
        [Tooltip("共通重心から")] public double semiMajorAxisA;
        [Tooltip("共通重心から")] public double semiMajorAxisB;
        public double eccentricity;
        [Tooltip("度"), Range(0, 360)] public double argOfPeri;

        [Header("親天体の周りの軌道 (親天体を指定したときだけ使う)")]
        public SMAType parentSmaInputType;
        public double parentSemiMajorAxis;
        public double parentEccentricity;
        [Tooltip("度"), Range(0, 360)] public double parentArgOfPeri;
        public PeriodType parentPeriodInputType = PeriodType.day;
        [Tooltip("0 なら軌道長半径と質量から計算")] public double parentOrbitalPeriod;
    }

    /// <summary>塵円盤を中心天体に紐付ける</summary>
    [System.Serializable]
    public class DiskData
    {
        [Tooltip("オブジェクト名・ログ用")] public string name;
        [Tooltip("恒星・惑星の名前")] public string hostBody;
        public DiskAsset disk;
        [Tooltip("度・惑星は赤道面、恒星は軌道面に対して"), Range(-180, 180)] public float inclination;
        [Tooltip("度・傾ける軸の向き"), Range(0, 360)] public float ascendingNode;
    }

    [System.Serializable]
    public class StarData
    {
        public string name, nameJP;
        [Header("パラメータ")]
        public string specClass;
        [Tooltip("isUseSolarUnit が ON なら太陽比・OFF なら kg")] public double mass;
        [Tooltip("isUseSolarUnit が ON なら太陽比・OFF なら km")] public double rad;
        [Tooltip("K")] public double teff;
        [Tooltip("太陽比")] public double lum;
        [Tooltip("高度 0 の面・恒星は τ = 2/3(光球)")] public ReferenceSurface referenceSurface = ReferenceSurface.opticalDepth;
        [Header("インポート設定")]
        [Tooltip("ON で質量・半径を太陽比で入力")] public bool isUseSolarUnit;
        [Tooltip("OFF ならスパイク・PSF のオブジェクトを作らない")] public bool isUseSpike = true;
        [Tooltip("OFF なら PSF なしのマテリアルを割り当てる")] public bool isUsePSF = true;
    }

    [System.Serializable]
    public class PlanetData
    {
        public string name, nameJP;
        [Header("天体の種類")]
        [Tooltip("暫定")] public BodyType bodyType = BodyType.terrestrial;
        [Tooltip("高度 0 の面・固体表面以外は下にも大気が続く")] public ReferenceSurface referenceSurface = ReferenceSurface.solid;
        [Header("設定")]
        [Tooltip("宇宙から見たメッシュ用・未設定なら groundTex")] public Texture2D tex;
        public Color texMeanColor = Color.white;
        public SMAType smaInputType;
        public MassRadiusType mrInputType = MassRadiusType.earth;
        public bool isUseLight = true;
        [Tooltip("OFF ならスパイク・PSF のオブジェクトを作らない")] public bool isUseSpike;
        [Tooltip("OFF なら PSF なしのマテリアルを割り当てる")] public bool isUsePSF;

        [Header("軌道特性")]
        public string parentBody;
        [Tooltip("未設定なら親をたどって決める")] public string[] lightReferenceBodys;
        public bool isUseOcclusion = true;
        [Tooltip("未設定なら衛星は主星・惑星は最大の衛星")] public string[] occluderBodys;
        [Tooltip("単位は入力タイプによる")] public double semiMajorAxis;
        public double eccentricity;
        [Tooltip("度")] public double inclination;
        [Tooltip("度"), Range(0, 360)] public double argOfPeri;
        public PeriodType periodInputType = PeriodType.day;
        [Tooltip("0 なら軌道長半径と質量から計算")] public double orbitalPeriod;



        [Header("物理特性")]
        [Tooltip("単位は入力タイプによる")] public double mass;
        [Tooltip("単位は入力タイプによる")] public double rad;
        [Tooltip("可視光"), Range(0, 1)] public double albedoGeom;
        [Tooltip("全波長"), Range(0, 1)] public double albedoBond;
        public PeriodType rotationPeriodInputType = PeriodType.hour;
        [Tooltip("単位は入力タイプによる・負で逆行")] public double rotationPeriod;
        [Tooltip("ON なら自転周期の入力は無視")] public bool isTidalLock;
        [Tooltip("度"), Range(-180, 180)] public double obliquity = 0;


        [Header("表面の特性")]
        [Tooltip("塵の量"), Range(0,1)] public double hapke;
        [Tooltip("正距円筒図法(中心が緯度 0 経度 0)・未設定なら描かない")] public Texture2D groundTex;

        [Header("大気")]
        [Tooltip("未設定なら Importer の atmosphereOverride")] public AtmosphereAsset atmosphere;
        [Tooltip("未設定なら雲なし")] public CloudAsset cloud;



    }

    public enum SMAType
    {
        [InspectorName("天文単位:AU")] au,
        [InspectorName("キロメートル:km")] km
    }

    //数値でシリアライズされるので、追加は末尾に行う
    public enum PeriodType
    {
        [InspectorName("時")] hour,
        [InspectorName("日")] day,
        [InspectorName("年(365.25日)")] year
    }

    public enum MassRadiusType
    {
        [InspectorName("kg,km")] dontUse,
        [InspectorName("太陽比:☉")] sun,
        [InspectorName("木星比:♃")] jupiter,
        [InspectorName("地球比:🜨")] earth,
        [InspectorName("月比:☾")] moon,
    }

    //数値でシリアライズされるので、追加は末尾に行う
    public enum BodyType
    {
        [InspectorName("地球型惑星")] terrestrial,
        [InspectorName("木星型惑星")] jovian,
        [InspectorName("海王星型惑星")] neptunian,
    }

    //値は StarSystemManager の REF_SURFACE_* と揃える・追加は末尾に行う
    public enum ReferenceSurface
    {
        [InspectorName("固体表面")] solid,
        [InspectorName("気圧(1 bar)")] pressure,
        [InspectorName("光学的厚さ(τ = 2/3)")] opticalDepth,
    }

}
