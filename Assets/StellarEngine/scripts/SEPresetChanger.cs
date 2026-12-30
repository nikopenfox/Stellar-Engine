
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;

public class SEPresetChanger : UdonSharpBehaviour
{
    [SerializeField] StarSystemManager pref;
    [SerializeField] int targetIndex = 0;
    public override void Interact()
    {
        base.Interact();
        pref.currentPresetIndex = targetIndex;
    }
}
