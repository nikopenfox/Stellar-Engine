#ifndef STE_BILLBOARD_INCLUDED
#define STE_BILLBOARD_INCLUDED

//天体に重ねるビルボードの共通処理(UnityCG.cginc の後に include する)
//詳細: docs/rendering.md 基底と引き寄せ

//ビュー空間・right と up は単位ベクトル。VR はワールドの上方向に合わせる
void StE_BillboardBasis(float3 center, out float3 right, out float3 up)
{
#if defined(USING_STEREO_MATRICES)
    float3 f = normalize(center);
    float3 r = cross(f, mul((float3x3)UNITY_MATRIX_V, float3(0, 1, 0)));
    if (dot(r, r) < 1e-6) { r = cross(f, mul((float3x3)UNITY_MATRIX_V, float3(0, 0, 1))); }
    right = normalize(r);
    up = cross(right, f);
#else
    right = float3(1, 0, 0);
    up = float3(0, 1, 0);
#endif
}

//カメラからの向きを変えずに距離 dist まで引き寄せ、掛けた倍率 s(0〜1)を返す
//補間する値には s を掛けて渡し、フラグメントで s の補間値で割る
float StE_PullToDistance(inout float3 p, float dist)
{
    float len = length(p);
    float s = len > dist ? dist / len : 1.0;
    p *= s;
    return s;
}

//投影できなければ 0
float3 StE_ProjectToBillboard(float3 dirWorld, float3 right, float3 up)
{
    float3 d = mul((float3x3)UNITY_MATRIX_V, dirWorld);
    float3 p = right * dot(d, right) + up * dot(d, up);
    float len = length(p);
    return len > 1e-5 ? p / len : float3(0, 0, 0);
}

#endif
