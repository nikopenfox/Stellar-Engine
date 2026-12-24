using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>
/// 空光ライトマップ(StE ライトベイク)の記録(エディタ専用。ランタイムでは参照しない)。
/// StESkyLightmapBaker が出力フォルダに作り、マテリアルを元に戻す・ベイクし直さずに Off から戻すときに使う
/// </summary>
public class StESkyLightmapBakeData : ScriptableObject
{
    [System.Serializable]
    public class SampleInfo
    {
        public string label; //朝・昼・夕
        public int slot; //0: 朝 1: 昼 2: 夕(シェーダーの _SkyLM0〜2、StarSystemManager.skyLM_sunDir の番号)
        public long sDate; //ベイクしたシミュレーション時刻(StarSystemManager の sDate)
        public float sunAltitude; //主星の高度(度)
        public Vector3 sunDir; //主星の向き(ワールド)
        public Color ambient; //ベイクしたときの環境光(StarSystemManager の空の環境光。確認用)
        public Vector3 openSky; //開けた場所の空光(遮るもののない上向きの面が受ける空の光。線形、SkyLM と同じ単位)。SkyLM をこれで割って使う
        public List<Texture2D> lightmaps = new List<Texture2D>(); //lightmapIndex 順の SkyLM
    }

    [System.Serializable]
    public class RendererRecord
    {
        public string objectId; //GlobalObjectId の文字列
        public int lightmapIndex; //ベイクしたときの lightmapIndex
        public List<Material> originalMaterials = new List<Material>();
    }

    public int mode; //今の状態(StarSystemManager.SKYLM_*)。Off にしても下のベイク結果は残す
    public LightingDataAsset lightingData; //ベイク結果(室内照明のライトマップと配置)。Off では null にして外し、戻すときに付け直す
    public List<Texture2D> indoorLightmaps = new List<Texture2D>(); //標準のライトマップ(室内照明だけ)
    public List<string> indoorHashes = new List<string>(); //そのファイルの MD5(Lighting ウィンドウなど、別のベイクで上書きされたか調べる)
    public string settings; //ベイクしたときの設定(ウィンドウの設定と違えば知らせる)
    public string sceneName;
    public List<SampleInfo> samples = new List<SampleInfo>(); //ベイクした空。Medium：昼だけ、High：朝・昼・夕(Medium にも使える)
    public List<RendererRecord> renderers = new List<RendererRecord>(); //マテリアルを差し替える Renderer と元のマテリアル
}
