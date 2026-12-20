using System;
using UnityEngine;

namespace MultiEngine.IL2CPP
{
    /// <summary>Finds the local player. Knows the UHFPS horror kit (The Gassal and many others), then falls back to generic rules.</summary>
    internal static class PlayerFinder
    {
        internal static float ProxyLift = 1f;
        static float _nextSearch;
        static Transform _last;

        /// <summary>True once a player body exists in the loaded scene (i.e. not the main menu).</summary>
        public static bool InGameplay
        {
            get
            {
                if (_last == null) Find();
                return _last != null;
            }
        }

        public static Transform Find()
        {
            if (_last != null) return _last;
            if (Time.unscaledTime < _nextSearch) return null;
            _nextSearch = Time.unscaledTime + 1f; // FindObjectOfType is slow; once a second is plenty while in menus

            try
            {
                var uhfps = UnityEngine.Object.FindObjectOfType<UHFPS.Runtime.PlayerStateMachine>();
                if (uhfps != null && uhfps.isActiveAndEnabled) return Root(uhfps.transform);
            }
            catch (Exception)
            {
                // not a UHFPS game, or the type was stripped
            }

            var cam = Camera.main;
            if (cam == null) return null;
            var cc = cam.GetComponentInParent<CharacterController>();
            if (cc != null) return Root(cc.transform);
            return null;
        }

        static Transform Root(Transform t)
        {
            var cc = t.GetComponent<CharacterController>();
            // CharacterController centre tells us where the body is relative to the transform
            ProxyLift = cc != null ? cc.center.y : 1f;
            _last = t;
            return t;
        }
    }

    internal static class Keys
    {
        public const int Host = 0, Join = 1, Leave = 2, Invite = 3;
        static bool _legacyBroken;

        public static bool Pressed(int which)
        {
            try
            {
                var kb = UnityEngine.InputSystem.Keyboard.current;
                if (kb != null)
                {
                    var key = which switch { Host => kb.f8Key, Join => kb.f9Key, Invite => kb.f7Key, _ => kb.f10Key };
                    return key.wasPressedThisFrame;
                }
            }
            catch (Exception)
            {
                // game doesn't ship the Input System package
            }
            if (_legacyBroken) return false;
            try
            {
                return Input.GetKeyDown(which switch { Host => KeyCode.F8, Join => KeyCode.F9, Invite => KeyCode.F7, _ => KeyCode.F10 });
            }
            catch (Exception)
            {
                _legacyBroken = true; // "Active Input Handling" set to new Input System only
                return false;
            }
        }
    }
}
