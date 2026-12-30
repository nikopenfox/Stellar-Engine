//観測者の見え方を最終的な出力に掛ける共通の処理(未設定なら何もしない)
//詳細: docs/observer.md シェーダーの出力
#ifndef STE_OBSERVER_INCLUDED
#define STE_OBSERVER_INCLUDED

float _UdonStE_ObsEnable;
float _UdonStE_ObsGain;
float _UdonStE_Scotopic; //0〜1
float4 _UdonStE_ScotopicTint; //輝度 1 に正規化
float _UdonStE_WhiteKnee; //最大成分
float _UdonStE_OutputMax; //最終的な明るさの上限
float _UdonStE_WhiteOut; //0〜1・1 で白に潰れる
float _UdonStE_BloomMax; //光芒・PSF・回折スパイク
float4 _UdonStE_Horizon; //x 地平線の仰角の sin・y 1 で有効

//地平線は空と同じ球の地面で、ワールドの上が天頂
//dirW は正規化しなくてよい。fwidth を使うので分岐の外で呼ぶ
float StE_HorizonMask(float3 dirW)
{
    float y = normalize(dirW).y;
    float w = max(fwidth(y), 1e-6);
    float m = saturate((y - _UdonStE_Horizon.x) / w + 0.5);
    return _UdonStE_Horizon.y > 0.5 ? m : 1.0;
}

//angRadius は rad。Manager の CalcExposureness と同じ一次式
float StE_HorizonVisibility(float3 dirW, float angRadius)
{
    if (_UdonStE_Horizon.y < 0.5) { return 1.0; }
    float e = asin(clamp(normalize(dirW).y, -1.0, 1.0));
    float eh = asin(clamp(_UdonStE_Horizon.x, -1.0, 1.0));
    return saturate((e - eh) / max(2.0 * angRadius, 1e-4) + 0.5);
}

//線形の処理なので、加算で重ねても合計に掛けたのと同じ
float3 StE_ObserverColor(float3 c)
{
    if (_UdonStE_ObsEnable < 0.5) { return c; }
    c *= _UdonStE_ObsGain;
    //Manager の ObsPurkinje と式を揃える
    float lum = dot(c, float3(0.2126, 0.7152, 0.0722));
    return lerp(c, lum * _UdonStE_ScotopicTint.rgb, saturate(_UdonStE_Scotopic));
}

//色は保ち、明順応限界を超えた度合いの分だけ白に寄せる(限界の内側で寄せると明るい空の赤みが白く抜ける)
float3 StE_WhiteClip(float3 c, float outMax)
{
    float knee = min(_UdonStE_WhiteKnee, outMax);
    float m = max(c.r, max(c.g, c.b));
    if (!(m > knee)) { return c; }

    float range = outMax - knee;
    if (range <= 1e-5) { return c / m * outMax; }
    float s = 1.0 - exp(-(m - knee) / range); //0 knee・1 上限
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

//雲の出力。白へは寄せない(寄せると光源の色によらず白い光が当たったように見える)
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

//空の出力。上限を超えた所だけ色を保ったまま止める
float3 StE_ObserverSky(float3 c)
{
    if (_UdonStE_ObsEnable < 0.5) { return c; }
    c = max(StE_ObserverColor(c), 0);
    if (_UdonStE_OutputMax <= 0) { return c; }
    float m = max(c.r, max(c.g, c.b));
    if (!(m > _UdonStE_OutputMax)) { return c; }
    return c / m * _UdonStE_OutputMax;
}

//にじみの出力。上限を超えた分は平らにクリップする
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
