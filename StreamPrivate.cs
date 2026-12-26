// Forgotten Fixes - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.
// Copy of a file shared by several mods: change the original (Shared/StreamPrivate.cs), not this one.

/*
 * StreamPrivate - what only the local player may see or hear is announced to Unknown's Smokescreen, so the stream
 * window leaves it out. No reference to that mod: it puts three delegates into the AppDomain when it loads. Without
 * Smokescreen (or with one from before 1.1.0) every call here does nothing.
 *
 *   StreamPrivate.Hide(gameObject)   the whole tree below it, also parts added later
 *   StreamPrivate.Hide(renderer)     one renderer
 *   StreamPrivate.MuteSound          true: do not play a sound that only this player hears (it would give the role away)
 *
 * Call Hide once, right after creating the object. Destroyed objects clean themselves up.
 */

using System;
using UnityEngine;

namespace UsefulTORStuff
{
    internal static class StreamPrivate
    {
        private const string TreeKey = "UnknownsSmokescreen.HideTree";             // Action<GameObject>
        private const string RendererKey = "UnknownsSmokescreen.HideRenderer";     // Action<Renderer>
        private const string SoundKey = "UnknownsSmokescreen.MutePrivateSounds";   // Func<bool>

        public static void Hide(GameObject root)
        {
            try { if (AppDomain.CurrentDomain.GetData(TreeKey) is Action<GameObject> hide && root != null) hide(root); }
            catch { }
        }

        public static void Hide(Renderer renderer)
        {
            try { if (AppDomain.CurrentDomain.GetData(RendererKey) is Action<Renderer> hide && renderer != null) hide(renderer); }
            catch { }
        }

        public static bool MuteSound
        {
            get
            {
                try { return AppDomain.CurrentDomain.GetData(SoundKey) is Func<bool> mute && mute(); }
                catch { return false; }
            }
        }
    }
}
