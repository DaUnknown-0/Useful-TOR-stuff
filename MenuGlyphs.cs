// Useful TOR Stuff - Copyright (C) 2026 DaUnknown-0
// Licensed under GPL-3.0-or-later. See LICENSE for details.

/*
 * MenuGlyphs - small white line drawings for the lobby menu's tile layout, one per entry id.
 *
 * Drawn from a few numbers instead of picture files. Grid 24 x 24, y down. Parts are separated by ';':
 *   m x,y x,y ...      a line through the points (round ends)
 *   c x,y,r            a circle line
 *   a x,y,r,from,to    an arc in degrees (0 = right, clockwise)
 *   d x,y,r            a filled dot
 * Entries of other mods without a drawing here get their first letter instead (LobbyMenuUI).
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace UsefulTORStuff {
    internal static class MenuGlyphs {
        private static readonly Dictionary<string, string> Shapes = new Dictionary<string, string> {
            // the layout switch
            ["layout.sections"] = "m 4,5 20,5;m 4,11 10,11;m 14,11 20,11;m 4,18 10,18;m 14,18 20,18",
            ["layout.tabs"] = "m 3,9 3,4 10,4 10,9 21,9 21,20 3,20 3,9;m 13,5 20,5",
            ["layout.tiles"] = "m 4,4 9,4 9,9 4,9 4,4;m 15,4 20,4 20,9 15,9 15,4;m 4,15 9,15 9,20 4,20 4,15;m 15,15 20,15 20,20 15,20 15,15",
            // host
            ["hosttools.panel"] = "c 12,12,3;c 12,12,7;m 12,5 12,2;m 12,19 12,22;m 5,12 2,12;m 19,12 22,12;m 7,7 5,5;m 17,17 19,19;m 7,17 5,19;m 17,7 19,5",
            ["uts.presets"] = "m 3,6 21,6;m 3,12 21,12;m 3,18 21,18;d 8,6,3;d 16,12,3;d 10,18,3",
            ["uts.lastround"] = "a 12,12,9,-140,180;m 5.1,6.2 3,8;m 3,3 3,8 7.6,8;m 12,7 12,12.5 15.5,14.5",
            ["uts.connections"] = "m 4,20 4,17;m 9,20 9,13;m 14,20 14,9;m 19,20 19,4",
            ["uts.newcomershield"] = "m 12,2 20,5 20,12 17,18 12,22 7,18 4,12 4,5 12,2;m 12,8 12,15;m 8.5,11.5 15.5,11.5",
            ["uts.earlydeath"] = "m 12,2 20,5 20,12 17,18 12,22 7,18 4,12 4,5 12,2;m 9.5,9 14.5,14;m 14.5,9 9.5,14",
            ["uts.consent"] = "m 3,4 21,4 21,16 12,16 7,21 7,16 3,16 3,4;m 8.5,10 11,12.5 15.5,7.5",
            // round
            ["uts.settingssearch"] = "c 10,10,6.5;m 15,15 21,21",
            ["uts.sessionstats"] = "m 3,3 3,21 21,21;m 8,17 8,12;m 13,17 13,6;m 18,17 18,9",
            ["uts.replay"] = "a 12,12,9,-140,180;m 5.1,6.2 3,8;m 3,3 3,8 7.6,8;m 10.8,9.8 10.8,15.6 15.6,12.7 10.8,9.8",
            // sound and look
            ["uts.draftmusic"] = "m 9,18 9,5 19,3 19,16;d 6.5,18,3;d 16.5,16,3",
            ["uc.colorgrant"] = "m 12,2 6,10;m 12,2 18,10;a 12,14,7.2,-35,215;d 9.5,15,1.5",
            ["uts.trailer"] = "m 2,5 22,5 22,19 2,19 2,5;m 10,8.5 10,15.5 15.5,12 10,8.5;m 5.5,5 5.5,19;m 18.5,5 18.5,19",
            ["halloween.radiomic"] = "m 9,5.5 9,11.5;m 15,5.5 15,11.5;a 12,5.5,3,180,360;a 12,11.5,3,0,180;a 12,11,7,0,180;m 12,18 12,22;m 8,22 16,22",
            // seasonal
            ["halloween.trickortreat"] = "c 12,12,5;m 7,12 2,7;m 2,7 2,17;m 2,17 7,12;m 17,12 22,7;m 22,7 22,17;m 22,17 17,12;m 10,8 14,16",
            ["halloween.carving"] = "c 12,13.5,8.5;m 12,5 12,2.5 14.5,1.5;m 8,12 9.5,9.5 11,12 8,12;m 13,12 14.5,9.5 16,12 13,12;m 7.5,15.5 9.5,18 11,16.5 12.5,18 14.5,16.5 16.5,15.5",
            ["halloween.omens"] = "m 2,12 7,7 12,5.5 17,7 22,12 17,17 12,18.5 7,17 2,12;c 12,12,3.4;d 12,12,1.4",
            ["halloween.boo"] = "a 12,10,7.5,180,360;m 4.5,10 4.5,21 7,18.5 9.5,21 12,18.5 14.5,21 17,18.5 19.5,21 19.5,10;d 9.5,10.5,1.4;d 14.5,10.5,1.4",
            ["coldcase.cookies"] = "c 12,12,9.5;d 8.5,9,1.4;d 14.5,8,1.4;d 16,14,1.4;d 10.5,15.5,1.4;d 12,11.5,1.1",
        };

        private static readonly Dictionary<string, Sprite> cache = new Dictionary<string, Sprite>();

        /// <summary>The drawing for an entry, null when there is none.</summary>
        internal static Sprite For(string id) {
            if (cache.TryGetValue(id, out var s) && s != null) return s;
            if (!Shapes.TryGetValue(id, out var shape)) return null;
            return cache[id] = Render(shape);
        }

        private const int Size = 72;
        private const float Half = 1.05f;   // half the line width, grid units

        private static Sprite Render(string shape) {
            var segments = new List<(float ax, float ay, float bx, float by, float r)>();   // a dot is a segment of length 0
            foreach (var part in shape.Split(';')) {
                var tok = part.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tok.Length < 2) continue;
                if (tok[0] == "m") {
                    for (int i = 1; i + 1 < tok.Length; i++) {
                        var a = Nums(tok[i]); var b = Nums(tok[i + 1]);
                        segments.Add((a[0], a[1], b[0], b[1], Half));
                    }
                    continue;
                }
                var n = Nums(tok[1]);
                if (tok[0] == "d") { segments.Add((n[0], n[1], n[0], n[1], n[2])); continue; }
                float from = tok[0] == "a" ? n[3] : 0f, to = tok[0] == "a" ? n[4] : 360f;
                const int steps = 40;
                for (int i = 0; i < steps; i++) {
                    float p = (from + (to - from) * i / steps) * Mathf.Deg2Rad, q = (from + (to - from) * (i + 1) / steps) * Mathf.Deg2Rad;
                    segments.Add((n[0] + n[2] * Mathf.Cos(p), n[1] + n[2] * Mathf.Sin(p), n[0] + n[2] * Mathf.Cos(q), n[1] + n[2] * Mathf.Sin(q), Half));
                }
            }
            const float unit = Size / 24f;
            return VanillaUI.Draw(Size, Size, (x, y) => {
                float gx = x / unit, gy = y / unit, best = float.MaxValue;
                foreach (var s in segments) {
                    float dx = s.bx - s.ax, dy = s.by - s.ay, len = dx * dx + dy * dy;
                    float t = len <= 0f ? 0f : Math.Clamp(((gx - s.ax) * dx + (gy - s.ay) * dy) / len, 0f, 1f);
                    float ex = gx - s.ax - t * dx, ey = gy - s.ay - t * dy;
                    best = Math.Min(best, MathF.Sqrt(ex * ex + ey * ey) - s.r);
                }
                return Math.Clamp(0.5f - best * unit, 0f, 1f);
            });
        }

        private static float[] Nums(string s) => Array.ConvertAll(s.Split(','), v => float.Parse(v, CultureInfo.InvariantCulture));
    }
}
