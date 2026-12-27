using EasyCoop;
using UnityEngine;

namespace DiceParty
{
    /// <summary>
    /// The turn-based sample's scene: put it on an empty object, with "sync": "turns" and "layout": "choices" in the config. All the
    /// game is in DiceRules. This only makes it and draws it.
    /// </summary>
    public sealed class DiceTable : MonoBehaviour
    {
        DiceRules rules;
        GUIStyle big;

        void Awake()
        {
            rules = new DiceRules(Coop.Session);
            gameObject.AddComponent<CoopTurnPanel>();
        }

        void OnGUI()
        {
            if (!Coop.Playing) return;
            if (big == null) big = new GUIStyle(GUI.skin.label) { fontSize = 28, alignment = TextAnchor.UpperCenter };
            float scale = Screen.height / 720f, width = Screen.width / scale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            string dice = "";
            if (!rules.Over)
                for (int i = 0; i < DiceRules.Dice; i++) dice += rules.Current.Kept[i] ? "[" + rules.Current.Faces[i] + "] " : rules.Current.Faces[i] + "  ";
            GUI.Label(new Rect(width / 2 - 500, 80, 1000, 400), $"GIANT {rules.GiantHealth}/{rules.GiantMax}    PARTY {rules.PartyHealth}/{rules.PartyMax}\n\n{rules.Last}\n\n{dice}", big);
        }
    }
}
