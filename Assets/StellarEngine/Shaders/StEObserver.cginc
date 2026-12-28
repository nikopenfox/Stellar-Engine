//観測者の見え方(ObserverProfile)を最終的な出力に掛ける共通の処理
//値は StarSystemManager の UpdateObserverShaderGlobals が VRCShader.SetGlobal* で設定するグローバル変数
//(Udon から設定できるのは _Udon で始まる名前だけ。マテリアルの値で上書きされないよう、Properties には書かない)
//未設定(_UdonStE_ObsEnable = 0)なら何もしない(従来どおりの出力)
//ポストプロセス・GrabPass は使わず、各パスの出力ごとに掛ける(加算で重なった分の合計は上限を超えることがある)
#ifndef STE_OBSERVER_INCLUDED
#define STE_OBSERVER_INCLUDED

float _UdonStE_ObsEnable; //1: 有効
float _UdonStE_ObsGain; //感度 × 残像による低下
float _UdonStE_Scotopic; //プルキンエ現象の強さ(0〜1)
float4 _UdonStE_ScotopicTint; //暗所視の色(輝度1に正規化)
float _UdonStE_WhiteKnee; //上限へ圧縮し始める明るさ(最大成分)
float _UdonStE_OutputMax; //最終的な明るさの上限
float _UdonStE_WhiteOut; //明順応限界を超えた度合い(0〜1)。0なら色を保ったまま上限へ圧縮し、1で白に潰れる
float _UdonStE_BloomMax; //にじみ(光芒・PSF・回折スパイク)の明るさの上限
float4 _UdonStE_Horizon; //地平線：x 地平線の仰角の sin(観測者が高いほど負)、y 1 で有効(Manager の UpdateHorizonGlobal)

//地平線より下(視線が地面・見えない底に当たる所)の天体を隠す。地平線は空(StEAtmosphere)と同じ球の地面で、ワールドの上が天頂
//視線の向き dirW(ワールド。正規化しなくてよい)が地平線より上にある割合。境目は画素の幅でぼかす(フラグメント用。fwidth を使うので分岐の外で呼ぶ)
float StE_HorizonMask(float3 dirW)
{
    float y = normalize(dirW).y;
    float w = max(fwidth(y), 1e-6);
    float m = saturate((y - _UdonStE_Horizon.x) / w + 0.5);
    return _UdonStE_Horizon.y > 0.5 ? m : 1.0;
}

//中心の向き dirW・角半径 angRadius(rad)の円盤が地平線より上に出ている割合の近似(頂点シェーダー用。Manager の CalcExposureness と同じ一次式)
float StE_HorizonVisibility(float3 dirW, float angRadius)
{
    if (_UdonStE_Horizon.y < 0.5) { return 1.0; }
    float e = asin(clamp(normalize(dirW).y, -1.0, 1.0));
    float eh = asin(clamp(_UdonStE_Horizon.x, -1.0, 1.0));
    return saturate((e - eh) / max(2.0 * angRadius, 1e-4) + 0.5);
}

//感度とプルキンエ現象(線形の処理なので、加算で重ねても合計に掛けたのと同じ)
float3 StE_ObserverColor(float3 c)
{
    if (_UdonStE_ObsEnable < 0.5) { return c; }
    c *= _UdonStE_ObsGain;
    //暗所視境界の下で、輝度を保ったまま色を抜いて暗所視の色に寄せる(Manager の ObsPurkinje と同じ式)
    float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
    return lerp(c, lum * _UdonStE_ScotopicTint.rgb, saturate(_UdonStE_Scotopic));
}

//最終的な明るさの上限と白への飽和。最大成分が knee を超えると上限へなめらかに近づく(knee で値と傾きが連続)。
//色(成分の比)は保ち、明順応限界を超えた度合い(_UdonStE_WhiteOut)の分だけ白に寄せる
//(限界の内側で白に寄せると、低高度の太陽の周りなど明るい空の赤みが白く抜けてしまう)
float3 StE_WhiteClip(float3 c, float outMax)
{
    float knee = min(_UdonStE_WhiteKnee, outMax);
    float m = max(c.r, max(c.g, c.b));
    if (!(m > knee)) { return c; }

    float range = outMax - knee;
    if (range <= 1e-5) { return c / m * outMax; }
    float s = 1.0 - exp(-(m - knee) / range); //0: knee 1: 上限
    float mOut = knee + range * s;
    return lerp(c / m, float3(1, 1, 1), s * saturate(_UdonStE_WhiteOut)) * mOut;
}

//天体・空・円盤などの出力
float3 StE_ObserverOutput(float3 c)
{
    if (_UdonStE_ObsEnable < 0.5) { return c; }
    c = max(StE_ObserverColor(c), 0);
    if (_UdonStE_OutputMax <= 0) { return c; }
    return StE_WhiteClip(c, _UdonStE_OutputMax);
}

//雲の出力。StE_ObserverOutput と同じく WhiteKnee から上限へなめらかに圧縮するが、白へは寄せない(色を保つ)
//(雲は空より明るく明順応限界を超えやすいので、白へ寄せると光源の色によらず白い光が当たったように見える)
float3 StE_ObserverCompress(float3 c)
{
    if (_UdonStE_ObsEnable < 0.5) { return c; }
    c = max(StE_ObserverColor(c), 0);
    if (_UdonStE_OutputMax <= 0) { return c; }
    float outMax = _UdonStE_OutputMax;
    float knee = min(_UdonStE_WhiteKnee, outMax);
    float m = max(c.r, max(c.g, c.b));
    if (!(m > knee)) { return c; }
    float range = outMax - knee;
    if (range <= 1e-5) { return c / m * outMax; }
    float s = 1.0 - exp(-(m - knee) / range);
    return c / m * (knee + range * s);
}

//空の出力。WhiteKnee による圧縮も白への飽和もせず、最終的な上限を超えた所だけ色を保ったまま上限で止める
//(白に寄せると、明るい空が白飛びしたままになる)
float3 StE_ObserverSky(float3 c)
{
    if (_UdonStE_ObsEnable < 0.5) { return c; }
    c = max(StE_ObserverColor(c), 0);
    if (_UdonStE_OutputMax <= 0) { return c; }
    float m = max(c.r, max(c.g, c.b));
    if (!(m > _UdonStE_OutputMax)) { return c; }
    return c / m * _UdonStE_OutputMax;
}

//にじみ(光芒・PSF・回折スパイク)の出力。上限を超えた分は平らにクリップし(情報が失われる)、最終的な上限も掛ける
float3 StE_ObserverBloom(float3 c)
{
    if (_UdonStE_ObsEnable < 0.5) { return c; }
    c = max(StE_ObserverColor(c), 0);
    float m = max(c.r, max(c.g, c.b));
    if (_UdonStE_BloomMax > 0 && m > _UdonStE_BloomMax) { c *= _UdonStE_BloomMax / m; }
    if (_UdonStE_OutputMax <= 0) { return c; }
    return StE_WhiteClip(c, _UdonStE_OutputMax);
}

#endif
