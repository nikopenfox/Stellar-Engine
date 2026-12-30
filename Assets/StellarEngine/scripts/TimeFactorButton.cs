using UdonSharp;
using UnityEngine;

//倍率をここに持たせるのは、ボタンの OnClick から引数を渡せないため
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class TimeFactorButton : UdonSharpBehaviour
{
    [SerializeField] private StarSystemManager mn;
    [SerializeField, Tooltip("ON で今の倍率に掛ける・OFF で置き換える")] private bool isMultiply = true;
    [SerializeField, Tooltip("掛ける倍率、または置き換える時間倍率")] private double value = 10d;

    public void OnClick()
    {
        if (mn == null) { Debug.Log("StE_TimeFactorButton: StarSystemManager が未設定です"); return; }

        if (isMultiply)
        {
            mn.MultiplyTimeFactor(value);
        }
        else
        {
            mn.SetTimeFactor(value);
        }
    }
}
