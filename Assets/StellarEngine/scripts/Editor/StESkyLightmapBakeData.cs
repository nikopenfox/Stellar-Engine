using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

/// <summary>空光ライトマップの記録(エディタ専用・ランタイムでは参照しない)</summary>
public class StESkyLightmapBakeData : ScriptableObject
{
    [System.Serializable]
    public class SampleInfo
    {
        public string label; //朝・昼・夕
        public int slot; //0 朝 1 昼 2 夕(_SkyLM0〜2 の番号)
        public long sDate; //ベイクしたシミュレーション時刻(StarSystemManager の sDate)
        public float sunAltitude; //主星の高度(度)
        public Vector3 sunDir; //ワールド
        public Color ambient; //確認用
        public Vector3 openSky; //線形・SkyLM をこれで割って使う
        public List<Texture2D> lightmaps = new List<Texture2D>(); //lightmapIndex 順の SkyLM
    }

    [System.Serializable]
    public class RendererRecord
    {
        public string objectId; //GlobalObjectId の文字列
        public int lightmapIndex; //ベイクしたときの lightmapIndex
        public List<Material> originalMaterials = new List<Material>();
    }

    public int mode; //SKYLM_*・Off にしてもベイク結果は残す
    public LightingDataAsset lightingData; //Off では null にして外し、戻すときに付け直す
    public List<Texture2D> indoorLightmaps = new List<Texture2D>(); //標準のライトマップ(室内照明だけ)
    public List<string> indoorHashes = new List<string>(); //別のベイクで上書きされたか調べる MD5
    public string settings; //ウィンドウの設定と違えば知らせる
    public string sceneName;
    public List<SampleInfo> samples = new List<SampleInfo>(); //Medium は昼だけ・High は朝・昼・夕
    public List<RendererRecord> renderers = new List<RendererRecord>(); //マテリアルを差し替える Renderer と元のマテリアル
}
