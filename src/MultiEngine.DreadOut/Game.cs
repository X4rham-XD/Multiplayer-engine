using System;
using System.Reflection;
using UnityEngine;

namespace MultiEngine.DreadOut
{
    /// <summary>
    /// The game's scripts are UnityScript in Assembly-UnityScript.dll. They are reached by reflection so the mod builds
    /// without the game's code and keeps loading if a field moves.
    /// </summary>
    internal static class Game
    {
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

        static Type _linda, _levelStatus, _menu;
        static FieldInfo _lindaPlayer;

        public static Type LindaScript => _linda ?? (_linda = Find("Linda_Script"));
        public static Type LevelStatus => _levelStatus ?? (_levelStatus = Find("Level_Status"));
        public static Type Menu => _menu ?? (_menu = Find("DreadOutMenu"));

        static Type Find(string name)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(name, false);
                if (t != null) return t;
            }
            return null;
        }

        /// <summary>Linda_Script.Player: the visible third-person model, which carries the legacy Animation.</summary>
        public static GameObject LindaModel(Component lindaScript)
        {
            if (lindaScript == null) return null;
            if (_lindaPlayer == null && LindaScript != null) _lindaPlayer = LindaScript.GetField("Player", Any);
            return _lindaPlayer != null ? _lindaPlayer.GetValue(lindaScript) as GameObject : null;
        }

        /// <summary>What the main menu's Start/Continue does besides loading the level: mark the game as playing, hide the menu.</summary>
        public static void EnterGameplay()
        {
            try
            {
                var ls = LevelStatus;
                if (ls != null)
                {
                    var ingame = ls.GetField("STATUS_INGAME", Any);
                    var status = ls.GetField("GameStatus", Any);
                    if (ingame != null && status != null) status.SetValue(null, ingame.GetValue(null));
                }
                var switchScene = Menu != null ? Menu.GetMethod("SwitchScene", Any) : null;
                var main = Menu != null ? Menu.GetField("mainController", Any) : null;
                if (switchScene != null && main != null && main.GetValue(null) != null) switchScene.Invoke(null, new object[] { "Game" });
            }
            catch (Exception e)
            {
                DreadOutPlugin.L.LogWarning("could not switch the menu to gameplay: " + e.Message);
            }
        }
    }
}
