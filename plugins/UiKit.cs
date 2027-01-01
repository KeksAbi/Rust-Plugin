// Requires: UiAssets
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Oxide.Core;
using Oxide.Game.Rust.Cui;
using UnityEngine;

namespace Oxide.Plugins
{
    // The one place that knows how menus look and how they reach the client. Other plugins start with "// Requires: UiKit"
    // and draw with Ui; positions are in units of a 1280 x 720 screen, measured from the top left corner of the parent.
    [Info("UiKit", "Alex", "1.3.0")]
    [Description("Design tokens, components, menu window, side panels and notifications for all server menus")]
    public class UiKit : RustPlugin
    {
        // ---------- design tokens ----------

        public const string Display = "_notosans/notosanscjksc-bold.otf", Body = "_roboto/roboto-regular.ttf", Strong = "robotocondensed-bold.ttf";
        public const float OpenTime = 0.2f, CloseTime = 0.15f, PageTime = 0.18f, CardStep = 0.03f;
        public const int WindowW = 1000, WindowH = 600, NavH = 64, Pad = 28;

        public static readonly string Build = Hex("#007AFF"), Pvp = Hex("#FF375F"), Success = Hex("#34C759"), Purple = Hex("#BF5AF2"), Orange = Hex("#FF6B12"), Warn = Hex("#FF9F0A"), White = "1 1 1 1", Clear = "0 0 0 0";

        public class Theme
        {
            public string Window, Edge, Card, CardHover, CardPressed, Quiet, Fill, FillHover, FillPressed, Line, Text, Muted, Faint, Accent = Build;
            public bool Square;                          // sharp corners, orange switches: the build menu
        }

        // The game blends in linear light and its image material squares the alpha (measured on screenshots), so alphas here are
        // not what a design tool would show: check them with tools/ui/preview.js. Greys for text are opaque for the same reason.
        // dark translucent glass: the blurred game shines through, text stays white
        public static readonly Theme Glass = new Theme
        {
            Window = "0.07 0.08 0.1 0.8", Edge = "1 1 1 0.3",
            Card = "1 1 1 0.13", CardHover = "1 1 1 0.19", CardPressed = "1 1 1 0.24", Quiet = "1 1 1 0.08",
            Fill = "1 1 1 0.2", FillHover = "1 1 1 0.28", FillPressed = "1 1 1 0.34", Line = "1 1 1 0.17",
            Text = White, Muted = "0.72 0.74 0.78 1", Faint = "0.52 0.54 0.58 1",
        };

        // HUD and side panels have no blur, so they are denser: readable against snow and against night
        public static readonly Theme Hud = new Theme
        {
            Window = Hex("#1C1C1E", 0.97f), Edge = "1 1 1 0.24",
            Card = "1 1 1 0.13", CardHover = "1 1 1 0.19", CardPressed = "1 1 1 0.24", Quiet = "1 1 1 0.08",
            Fill = "1 1 1 0.2", FillHover = "1 1 1 0.28", FillPressed = "1 1 1 0.34", Line = "1 1 1 0.17",
            Text = White, Muted = "0.72 0.74 0.78 1", Faint = "0.62 0.64 0.68 1",
        };

        // the build menu: near-black tiles with the game visible between them, opaque greys, one orange accent
        public static readonly Theme Board = new Theme
        {
            Window = Hex("#0B0B0C"), Edge = "1 1 1 0.3",
            Card = Hex("#161618"), CardHover = Hex("#222225"), CardPressed = Hex("#2C2C30"), Quiet = Hex("#111113"),
            Fill = Hex("#212124"), FillHover = Hex("#333338"), FillPressed = Hex("#4A4A50"), Line = Hex("#2E2E32"),
            Text = White, Muted = Hex("#A9A9AE"), Faint = Hex("#77777D"), Accent = Orange, Square = true,
        };

        public static string Hex(string hex, float alpha = 1f)
        {
            int v = int.Parse(hex.Substring(1), NumberStyles.HexNumber);
            return F((v >> 16) / 255f) + " " + F(((v >> 8) & 255) / 255f) + " " + F((v & 255) / 255f) + " " + F(alpha);
        }

        public static string Alpha(string color, float alpha) => color.Substring(0, color.LastIndexOf(' ') + 1) + F(alpha);

        // an accent as text or icon colour on dark glass
        public static string Ink(string color) => Mix(color, 1f, 0.5f);

        private static string Mix(string color, float target, float share)
        {
            var c = color.Split(' ');
            for (int i = 0; i < 3; i++) c[i] = F(Mathf.Lerp(float.Parse(c[i], CultureInfo.InvariantCulture), target, share));
            return string.Join(" ", c);
        }

        private static string F(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        // player names may carry rich text tags
        public static string Plain(string name) => (name ?? "").Replace('<', '‹').Replace('>', '›');

        // ---------- pictures: white shapes, tinted by the component colour; corners stay sharp at every size (9-slice) ----------

        private static readonly Dictionary<string, uint> _png = new Dictionary<string, uint>();
        private static readonly Dictionary<string, byte[]> _pngBytes = new Dictionary<string, byte[]>();

        private static uint Store(string key, Func<byte[]> make)
        {
            uint crc;
            if (_png.TryGetValue(key, out crc)) return crc;
            var bytes = make();
            return _png[key] = Store(_pngBytes[key] = bytes);
        }

        public static uint Store(byte[] bytes) => FileStorage.server.StoreByCrc(CommunityEntity.ServerInstance.net.ID, FileStorage.Type.png, bytes);

        // distance to the edge of a rounded square, negative inside
        private static byte[] Shape(int size, float radius, float inset, Func<float, float> alpha)
        {
            var px = new Color32[size * size];
            float half = size / 2f, straight = half - inset - radius;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Abs(x + 0.5f - half) - straight, dy = Mathf.Abs(y + 0.5f - half) - straight;
                    float d = new Vector2(Mathf.Max(dx, 0f), Mathf.Max(dy, 0f)).magnitude + Mathf.Min(Mathf.Max(dx, dy), 0f) - radius;
                    px[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(255f * Mathf.Clamp01(alpha(d))));
                }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            texture.SetPixels32(px);
            var png = texture.EncodeToPNG();
            UnityEngine.Object.Destroy(texture);
            return png;
        }

        // drawn at twice the size, so it is sharp up to 1440p
        private static uint Round(int r) => Store("round" + r, () => Shape(4 * r + 2, 2 * r, 0f, d => 0.5f - d));
        private static uint Ring(int r, int width) => Store("ring" + r + "." + width, () => Shape(4 * r + 2, 2 * r, 0f, d => Mathf.Min(0.5f - d, 0.5f + d + width * 2)));
        private static uint Shadow(int r, int blur) => Store("shadow" + r + "." + blur, () => Shape(2 * (r + blur) + 2, r, blur, d => { float t = Mathf.Clamp01(0.5f - d / (2f * blur)); return t * t * (3f - 2f * t); }));
        // the title strips of the build menu: slanted stripes, and the slanted end of the title in front of them
        private static uint Hatch() => Store("hatch", () => Picture(300, 24, (x, y) => (x + y) % 24 < 11 ? 1f : 0f));
        private static uint Slant() => Store("slant", () => Picture(24, 24, (x, y) => 24 - y - x));
        private static byte[] Picture(int w, int h, Func<int, int, float> alpha)     // x from the left, y from the bottom
        {
            var texture = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color32[w * h];
            for (int i = 0; i < px.Length; i++) px[i] = new Color32(255, 255, 255, (byte)(255f * Mathf.Clamp01(alpha(i % w, i / w))));
            texture.SetPixels32(px);
            var png = texture.EncodeToPNG();
            UnityEngine.Object.Destroy(texture);
            return png;
        }

        private static uint IconPng(string name)
        {
            string data;
            if (!UiAssets.Icons.TryGetValue(name, out data)) data = UiAssets.Icons["info"];
            return Store("icon " + name, () => Convert.FromBase64String(data));
        }

        private static uint PicturePng(string name)
        {
            string data;
            return UiAssets.Pictures.TryGetValue(name, out data) ? Store("picture " + name, () => Convert.FromBase64String(data)) : 0;
        }

        // ---------- drawing ----------

        public class Ui
        {
            private readonly StringBuilder _json = new StringBuilder("[");
            private readonly string _prefix;
            private int _count;
            public readonly Theme T;
            public readonly bool Motion;
            public bool Entering = true;                 // false = the page changes in place, nothing fades
            public string Root;                          // draw into this one
            internal float PageX, PageY = NavH;          // where the page begins in the window
            internal string ScrollWas, ScrollNow;        // size of the scroll list on screen before and after this page

            public Ui(string prefix, Theme theme, bool motion) { _prefix = prefix; T = theme; Motion = motion; Root = prefix; }

            public string Json => _json + "]";
            private string Id() => _prefix + "." + _count++;

            internal string Add(string name, string parent, string components, float fadeOut = 0f, string destroy = null, bool update = false)
            {
                if (_json.Length > 1) _json.Append(',');
                _json.Append("{\"name\":\"").Append(name).Append("\",\"parent\":\"").Append(parent).Append('"');
                if (destroy != null) _json.Append(",\"destroyUi\":\"").Append(destroy).Append('"');
                if (update) _json.Append(",\"update\":true");
                _json.Append(",\"components\":[").Append(components).Append(']');
                if (fadeOut > 0f) _json.Append(",\"fadeOut\":").Append(F(fadeOut));
                _json.Append('}');
                return name;
            }

            internal static string Rect(float x, float y, float w, float h) =>
                ",{\"type\":\"RectTransform\",\"anchormin\":\"0 1\",\"anchormax\":\"0 1\",\"offsetmin\":\"" + F(x) + " " + F(-y - h) + "\",\"offsetmax\":\"" + F(x + w) + " " + F(-y) + "\"}";

            internal const string Full = ",{\"type\":\"RectTransform\",\"anchormin\":\"0 0\",\"anchormax\":\"1 1\",\"offsetmin\":\"0 0\",\"offsetmax\":\"0 0\"}";

            // listed before the graphic: a fade on the group takes everything inside along
            internal static string Group(float fadeIn) => fadeIn > 0f
                ? "{\"type\":\"UnityEngine.UI.CanvasGroup\",\"alpha\":0,\"fade\":\"" + F(fadeIn) + " 1\"},"
                : "{\"type\":\"UnityEngine.UI.CanvasGroup\",\"alpha\":1},";

            internal static string Sliced(uint png, int border, string color, float ppu, bool catches) =>
                "{\"type\":\"UnityEngine.UI.Image\",\"png\":\"" + png + "\",\"slice\":\"" + border + " " + border + " " + border + " " + border + "\",\"imagetype\":\"Sliced\",\"ppuMultiplier\":" + F(ppu) +
                ",\"color\":\"" + color + "\",\"blocksRaycast\":" + (catches ? "true" : "false") + "}";

            internal static string Rounded(int r, string color, bool catches = false) => r == 0
                ? "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"" + color + "\",\"blocksRaycast\":" + (catches ? "true" : "false") + "}"
                : Sliced(Round(r), 2 * r, color, 2f, catches);

            // an invisible box to group things; with fadeIn it appears as a whole
            public string Box(string parent, float x, float y, float w, float h, float fadeIn = 0f) =>
                Add(Id(), parent, Group(Motion && Entering ? fadeIn : 0f) + "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\",\"blocksRaycast\":false}" + Rect(x, y, w, h));

            public string Panel(string parent, float x, float y, float w, float h, string color, int radius = 0) => Add(Id(), parent, Rounded(T.Square ? 0 : radius, color) + Rect(x, y, w, h));

            public void Outline(string parent, float x, float y, float w, float h, string color, int radius, int width = 1)
            {
                if (!T.Square) { Add(Id(), parent, Sliced(Ring(radius, width), 2 * radius, color, 2f, false) + Rect(x, y, w, h)); return; }
                Panel(parent, x, y, w, width, color);
                Panel(parent, x, y + h - width, w, width, color);
                Panel(parent, x, y + width, width, h - 2 * width, color);
                Panel(parent, x + w - width, y + width, width, h - 2 * width, color);
            }

            public string Glow(string parent, float x, float y, float w, float h, int radius, int blur, string color) =>
                Add(Id(), parent, Sliced(Shadow(radius, blur), radius + blur, color, 1f, false) + Rect(x - blur, y - blur, w + 2 * blur, h + 2 * blur));

            public string Text(string parent, float x, float y, float w, float h, string text, int size, string color, TextAnchor align = TextAnchor.MiddleLeft, string font = Body, string name = null, float fadeIn = 0f, bool update = false) =>
                Add(name ?? Id(), parent, "{\"type\":\"UnityEngine.UI.Text\",\"text\":\"" + Escape(text) + "\",\"fontSize\":" + size + ",\"font\":\"" + font + "\",\"align\":\"" + align + "\",\"color\":\"" + color +
                    "\",\"verticalOverflow\":\"Overflow\",\"blocksRaycast\":false" + (fadeIn > 0f && Motion ? ",\"fadeIn\":" + F(fadeIn) : "") + "}" + Rect(x, y, w, h), 0f, null, update);

            public void Icon(string parent, string icon, float x, float y, float size, string color) =>
                Add(Id(), parent, "{\"type\":\"UnityEngine.UI.Image\",\"png\":\"" + IconPng(icon) + "\",\"color\":\"" + color + "\",\"blocksRaycast\":false}" + Rect(x, y, size, size));

            public void Item(string parent, string shortname, float x, float y, float size, ulong skin = 0)
            {
                var def = ItemManager.FindItemDefinition(shortname);
                if (def != null) Add(Id(), parent, "{\"type\":\"UnityEngine.UI.Image\",\"itemid\":" + def.itemid + (skin != 0 ? ",\"skinid\":" + skin : "") + ",\"blocksRaycast\":false}" + Rect(x, y, size, size));
            }

            // a progress bar; update = only the filled part of one that is already there moves on
            public void Bar(string parent, float x, float y, float w, float share, string color, string name, bool update = false)
            {
                if (!update) Panel(parent, x, y, w, 8, T.Fill, 4);
                Add(name, parent, Rounded(4, color) + Rect(x, y, Mathf.Max(8f, w * Mathf.Clamp01(share)), 8), 0f, null, update);
            }

            // a straight line between two points, turned by the client
            public void Line(string parent, float x1, float y1, float x2, float y2, float width, string color)
            {
                float length = new Vector2(x2 - x1, y2 - y1).magnitude + width, x = (x1 + x2 - length) / 2f, y = (y1 + y2 - width) / 2f;
                Add(Id(), parent, Rounded(0, color) + Rect(x, y, length, width).Replace("}", ",\"rotation\":" + F(Mathf.Atan2(y1 - y2, x2 - x1) * Mathf.Rad2Deg) + "}"));
            }

            // a picture from the file storage with rounded corners
            public void Photo(string parent, uint crc, float x, float y, float w, float h, int radius)
            {
                if (T.Square) { Add(Id(), parent, "{\"type\":\"UnityEngine.UI.RawImage\",\"png\":\"" + crc + "\",\"color\":\"1 1 1 1\",\"blocksRaycast\":false}" + Rect(x, y, w, h)); return; }
                var mask = Add(Id(), parent, Rounded(radius, White) + ",{\"type\":\"UnityEngine.UI.Mask\",\"showMaskGraphic\":false}" + Rect(x, y, w, h));
                Add(Id(), mask, "{\"type\":\"UnityEngine.UI.RawImage\",\"png\":\"" + crc + "\",\"color\":\"1 1 1 1\",\"blocksRaycast\":false}" + Full);
            }

            // one of tools/ui/pictures
            public void Picture(string parent, string name, float x, float y, float w, float h, int radius)
            {
                uint crc = PicturePng(name);
                if (crc != 0) Photo(parent, crc, x, y, w, h, radius);
            }

            // the Steam picture of a player, the client loads it itself; until then a grey tile
            public void Avatar(string parent, ulong steamId, float x, float y, float size, int radius)
            {
                var tile = Panel(parent, x, y, size, size, T.Fill, radius);
                Icon(tile, "user", size * 0.3f, size * 0.3f, size * 0.4f, T.Faint);
                var mask = Add(Id(), parent, Rounded(radius, White) + ",{\"type\":\"UnityEngine.UI.Mask\",\"showMaskGraphic\":false}" + Rect(x, y, size, size));
                Add(Id(), mask, "{\"type\":\"UnityEngine.UI.RawImage\",\"steamid\":\"" + steamId + "\",\"color\":\"1 1 1 1\",\"blocksRaycast\":false}" + Full);
            }

            // A list that scrolls when its content is higher than the view, one per page, on top of everything else. It lives beside the
            // page, not in it: while its size stays the same only the content is swapped, so an update does not jump back to the top.
            public string Scroll(float x, float y, float w, float h, float content, float start = 0f)      // start: how far down it opens
            {
                ScrollNow = F(x) + " " + F(y) + " " + F(w) + " " + F(h) + " " + F(content) + " " + F(start);
                bool same = ScrollNow == ScrollWas;
                if (!same)
                    Add(ScrollBox, Window, Group(Motion && Entering ? PageTime : 0f) + "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\"}," +   // the picture catches the mouse wheel between the cards
                        "{\"type\":\"UnityEngine.UI.ScrollView\",\"vertical\":true,\"horizontal\":false,\"movementType\":\"Clamped\",\"inertia\":true,\"decelerationRate\":0.1,\"scrollSensitivity\":30,\"contentTransform\":{\"anchormin\":\"0 1\",\"anchormax\":\"1 1\",\"pivot\":\"0.5 1\",\"offsetmin\":\"0 " + F(start - content) + "\",\"offsetmax\":\"0 " + F(start) + "\"}" +
                        (content > h ? ",\"verticalScrollbar\":{\"size\":6,\"handleColor\":\"1 1 1 0.5\",\"highlightColor\":\"1 1 1 0.7\",\"pressedColor\":\"1 1 1 0.8\",\"trackColor\":\"1 1 1 0.15\"}" : "") + "}" + Rect(PageX + x, PageY + y, w, h), 0f, ScrollBox);
                return Add(ScrollBox + ".in", ScrollBox, "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\",\"blocksRaycast\":false}" + Full, 0f, same ? ScrollBox + ".in" : null);
            }

            // anything clickable; the client itself fades between the three colours, nothing is sent for hovering
            public string Tap(string parent, float x, float y, float w, float h, string command, string color, string hover, string pressed, int radius)
            {
                if (T.Square) radius = 0;
                string name = Add(Id(), parent, Rounded(radius, White, true) + Rect(x, y, w, h));
                return Add(name, parent, "{\"type\":\"UnityEngine.UI.Button\",\"command\":\"" + Escape(command) + "\",\"normalColor\":\"" + color + "\",\"highlightedColor\":\"" + hover + "\",\"pressedColor\":\"" + pressed +
                    "\",\"selectedColor\":\"" + color + "\",\"colorMultiplier\":1,\"fadeDuration\":0.12}", 0f, null, true);
            }

            public string Card(string parent, float x, float y, float w, float h, int radius = 16) => Panel(parent, x, y, w, h, T.Card, radius);

            public string CardTap(string parent, float x, float y, float w, float h, string command, int radius = 16) => Tap(parent, x, y, w, h, command, T.Card, T.CardHover, T.CardPressed, radius);

            // command null = not available: quiet, not clickable
            public void Primary(string parent, float x, float y, float w, float h, string text, string command, string color, string icon = null, int size = 14) => Button(parent, x, y, w, h, text, command, color, Mix(color, 1f, 0.14f), Mix(color, 0f, 0.14f), White, icon, size);

            public void Secondary(string parent, float x, float y, float w, float h, string text, string command, string icon = null, int size = 13) => Button(parent, x, y, w, h, text, command, T.Fill, T.FillHover, T.FillPressed, T.Text, icon, size);

            public void Danger(string parent, float x, float y, float w, float h, string text, string command, string icon = null, int size = 13)
            {
                if (T.Square) Button(parent, x, y, w, h, text, command, T.Fill, Hex("#4A1620"), Hex("#6A1C2A"), Hex("#FF5B62"), icon, size);
                else Button(parent, x, y, w, h, text, command, Alpha(Pvp, 0.42f), Alpha(Pvp, 0.54f), Alpha(Pvp, 0.64f), Ink(Pvp), icon, size);
            }

            private void Button(string parent, float x, float y, float w, float h, string text, string command, string color, string hover, string pressed, string ink, string icon, int size)
            {
                int radius = Mathf.Min((int)(h / 2f), 18);
                string b = string.IsNullOrEmpty(command) ? Panel(parent, x, y, w, h, T.Fill, radius) : Tap(parent, x, y, w, h, command, color, hover, pressed, radius);
                if (string.IsNullOrEmpty(command)) ink = T.Faint;
                else if (color == Orange) ink = Hex("#160A02");     // white on orange is hard to read
                float pic = size + 2f;
                if (icon != null && string.IsNullOrEmpty(text)) { Icon(b, icon, (w - pic) / 2f, (h - pic) / 2f, pic, ink); return; }
                Text(b, icon != null ? pic + 2f : 0f, 0f, icon != null ? w - pic - 2f : w, h, text, size, ink, TextAnchor.MiddleCenter, Strong);
                if (icon != null) Icon(b, icon, 12f, (h - pic) / 2f, pic, ink);
            }

            public void Toggle(string parent, float x, float y, bool on, string command)
            {
                if (T.Square)
                {
                    string s = string.IsNullOrEmpty(command) ? Panel(parent, x + 10, y + 5, 34, 16, on ? T.Accent : T.FillPressed) : Tap(parent, x + 10, y + 5, 34, 16, command, on ? T.Accent : T.FillPressed, on ? Mix(T.Accent, 1f, 0.2f) : Hex("#606068"), T.Line, 0);
                    Panel(s, on ? 18 : 2, 2, 14, 12, on ? Hex("#160A02") : T.Muted);
                    return;
                }
                string on1 = Success, off = T.Fill;
                string t = string.IsNullOrEmpty(command) ? Panel(parent, x, y, 44, 26, on ? on1 : off, 13) : Tap(parent, x, y, 44, 26, command, on ? on1 : off, on ? Mix(on1, 1f, 0.14f) : T.FillHover, on ? Mix(on1, 0f, 0.14f) : T.FillPressed, 13);
                Panel(t, on ? 20 : 2, 2, 22, 22, White, 11);
            }

            // ---------- the build menu ----------

            // a dark tile with a title; with a command it has a switch in the corner
            public string Tile(string parent, float x, float y, float w, float h, string title, string note = null, string command = null, bool on = false)
            {
                string t = Panel(parent, x, y, w, h, T.Window);
                Outline(t, 0, 0, w, h, T.Edge, 0);
                Text(t, 10, 7, w - 60, 20, title.ToUpperInvariant(), 14, T.Text, TextAnchor.MiddleLeft, Strong);
                if (command != null) Toggle(t, w - 54, 4, on, command);
                if (note != null) Text(t, 90, 7, w - (command != null ? 144 : 100), 20, note, 11, T.Muted, TextAnchor.MiddleRight, Strong);
                return t;
            }

            // a narrow tile whose title sits on a striped strip
            public string Strip(string parent, float x, float y, float w, float h, string title)
            {
                string t = Panel(parent, x, y, w, h, T.Window);
                Add(Id(), t, "{\"type\":\"UnityEngine.UI.Image\",\"png\":\"" + Hatch() + "\",\"color\":\"" + T.Fill + "\",\"blocksRaycast\":false}" + Rect(1, 1, w - 2, 22));
                float tab = Width(title.ToUpperInvariant(), 13) * 0.9f + 18f;
                Panel(t, 1, 1, tab, 22, T.FillHover);
                Add(Id(), t, "{\"type\":\"UnityEngine.UI.Image\",\"png\":\"" + Slant() + "\",\"color\":\"" + T.FillHover + "\",\"blocksRaycast\":false}" + Rect(1 + tab, 1, 22, 22));
                Text(t, 9, 1, w, 22, title.ToUpperInvariant(), 13, T.Text, TextAnchor.MiddleLeft, Strong);
                Outline(t, 0, 0, w, h, T.Edge, 0);
                return t;
            }

            // one of several choices: the chosen one has an orange frame
            public string Pick(string parent, float x, float y, float w, float h, bool on, string command)
            {
                string c = command == null ? Panel(parent, x, y, w, h, T.Fill) : Tap(parent, x, y, w, h, command, T.Fill, T.FillHover, T.FillPressed, 0);
                if (on) Outline(c, 0, 0, w, h, T.Accent, 0);
                return c;
            }

            public void Switch(string parent, float x, float y, float w, string label, bool on, string command)
            {
                Text(parent, x, y, w - 40, 26, label, 13, T.Text, TextAnchor.MiddleLeft, Strong);
                Toggle(parent, x + w - 44, y, on, command);
            }

            // { key, label } pairs; the command gets the key appended
            public void Segments(string parent, float x, float y, float w, float h, IList<string[]> items, string selected, string command, int size = 13)
            {
                int radius = Mathf.Min((int)(h / 2f), 18);
                string track = Panel(parent, x, y, w, h, T.Fill, radius);
                float each = (w - 4f) / items.Count;
                for (int i = 0; i < items.Count; i++)
                {
                    bool on = items[i][0] == selected;
                    string cell = on || command == null ? Panel(track, 2f + i * each, 2f, each, h - 4f, on ? T.FillPressed : Clear, radius - 2) : Tap(track, 2f + i * each, 2f, each, h - 4f, command + " " + items[i][0], Clear, T.FillHover, T.FillPressed, radius - 2);
                    Text(cell, 0f, 0f, each, h - 4f, items[i][1], size, on ? T.Text : T.Muted, TextAnchor.MiddleCenter, Strong);
                }
            }

            public void Stepper(string parent, float x, float y, float w, string label, string value, string minus, string plus)
            {
                Text(parent, x, y, w - 120f, 28f, label, 13, T.Text);
                if (minus == null) { Text(parent, x + w - 120f, y, 120f, 28f, value, 13, T.Muted, TextAnchor.MiddleRight, Strong); return; }
                Secondary(parent, x + w - 108f, y, 28f, 28f, null, minus, "minus", 12);
                Text(parent, x + w - 80f, y, 52f, 28f, value, 13, T.Text, TextAnchor.MiddleCenter, Strong);
                Secondary(parent, x + w - 28f, y, 28f, 28f, null, plus, "plus", 12);
            }

            public void Field(string parent, float x, float y, float w, float h, string text, string command, int limit)
            {
                string box = Panel(parent, x, y, w, h, T.Fill, 10);
                Add(Id(), box, "{\"type\":\"UnityEngine.UI.InputField\",\"text\":\"" + Escape(text) + "\",\"fontSize\":13,\"font\":\"" + Body + "\",\"align\":\"MiddleLeft\",\"color\":\"" + T.Text + "\",\"characterLimit\":" + limit +
                    ",\"command\":\"" + Escape(command) + "\",\"needsKeyboard\":true}" + Rect(12f, 0f, w - 24f, h));
            }

            // Text to copy. A server cannot reach the clipboard: the click draws it again as a field that is marked at once, CTRL + C takes it
            public void Copy(string parent, float x, float y, float w, float h, string text, string command, bool marked)
            {
                string box = marked ? Panel(parent, x, y, w, h, T.FillPressed) : Tap(parent, x, y, w, h, command, T.Fill, T.FillHover, T.FillPressed, 0);
                if (!marked)
                {
                    Text(box, 7f, 0f, w - h - 7f, h, text, 11, T.Text, TextAnchor.MiddleLeft, Strong);
                    Icon(box, "copy", w - h + 2f, 3f, h - 6f, T.Accent);
                    return;
                }
                Outline(box, 0f, 0f, w, h, T.Accent, 0);
                Text(box, w - 76f, 0f, 70f, h, "NOW CTRL + C", 10, T.Accent, TextAnchor.MiddleRight, Strong);
                Add(Id(), box, "{\"type\":\"UnityEngine.UI.InputField\",\"text\":\"" + Escape(text) + "\",\"fontSize\":11,\"font\":\"" + Strong + "\",\"align\":\"MiddleLeft\",\"color\":\"" + T.Text +
                    "\",\"readOnly\":true,\"needsKeyboard\":true,\"autofocus\":true}" + Rect(7f, 0f, w - 84f, h));
            }

            // coloured capsule with a short word, as wide as it needs
            public float Badge(string parent, float x, float y, string text, string color)
            {
                float w = Width(text, 11) * 0.88f + 20f;
                string b = Panel(parent, x, y, w, 20f, Alpha(color, 0.6f), 10);
                Text(b, 0f, 0f, w, 20f, text, 11, White, TextAnchor.MiddleCenter, Strong);
                return w;
            }

            // the window title of a page, with an optional way back
            public void Header(string title, string subtitle, string back = null)
            {
                float x = Pad;
                if (back != null && !T.Square) { Secondary(Root, x, 18f, 36f, 36f, null, back, "chevron-left", 16); x += 50f; }
                Text(Root, x, 14f, 600f, 30f, title, 24, T.Text, TextAnchor.MiddleLeft, Display);
                if (subtitle != null) Text(Root, x, 42f, 640f, 18f, subtitle, 12, T.Muted);
            }

            // cards appear one after the other: the client has no delays, so later ones simply take a little longer
            public float Step(int index) => PageTime + Mathf.Min(index, 12) * CardStep;

            public static float Width(string text, int size)
            {
                float w = 0f;
                foreach (char c in text) w += c == ' ' || "il.,:;|!'I1".IndexOf(c) >= 0 ? 0.28f : char.IsUpper(c) || "mwMW%".IndexOf(c) >= 0 ? 0.62f : 0.5f;
                return w * size;
            }

            private static string Escape(string s)
            {
                if (string.IsNullOrEmpty(s)) return "";
                var b = new StringBuilder(s.Length + 8);
                foreach (char c in s)
                    if (c == '"' || c == '\\') b.Append('\\').Append(c);
                    else if (c == '\n') b.Append("\\n");
                    else if (c >= ' ') b.Append(c);
                return b.ToString();
            }
        }

        // ---------- per player ----------

        public class Prefs
        {
            public bool NoMotion, NoAimStats, NoHint, NoOverlay;
            public bool NoBuildHud, NoBuildCost, NoBuildUpkeep, NoBuildRaid, NoBuildCounts;
            public bool CostPanel;       // the big cost panel with the raid counter (PlotTools) instead of the build HUD
        }

        private static Dictionary<ulong, Prefs> _prefs = new Dictionary<ulong, Prefs>();

        public static Prefs PrefsOf(BasePlayer player)
        {
            Prefs p;
            if (!_prefs.TryGetValue(player.userID, out p)) _prefs[player.userID] = p = new Prefs();
            return p;
        }

        public static void SavePrefs() => Interface.Oxide.DataFileSystem.WriteObject("UiKit_Prefs", _prefs);

        private class Session
        {
            public bool Board;
            public string Page, Nav, Scroll;                                             // the open menu page, null = no menu
            public readonly Dictionary<string, string> Panels = new Dictionary<string, string>();   // side panels: name -> size
            public Timer Toast;
        }

        private static readonly Dictionary<ulong, Session> _sessions = new Dictionary<ulong, Session>();
        private static UiKit _kit;

        private static Session SessionOf(BasePlayer player)
        {
            Session s;
            if (!_sessions.TryGetValue(player.userID, out s)) _sessions[player.userID] = s = new Session();
            return s;
        }

        // ---------- the menu window: one for the whole server, plugins only swap the page inside ----------

        private const string Cursor = "kit.cursor", Menu = "kit.menu", Window = "kit.window", NavBar = "kit.nav", PageBox = "kit.page", ScrollBox = "kit.scroll", ToastUi = "kit.toast";
        private const string Blur = "assets/content/ui/uibackgroundblur.mat";

        public class NavItem { public string Key, Label, Icon, Command; }

        public static string Brand => ConVar.Server.hostname.Split('|')[0].Trim();   // "Name | description": the menu and the lobby sign follow the server name
        public static NavItem[] Navigation = new NavItem[0];       // filled by the lobby; without it the window has no tabs

        public static string PageOf(BasePlayer player)
        {
            Session s;
            return _sessions.TryGetValue(player.userID, out s) ? s.Page : null;
        }

        // Same page key = the content changes in place, other key = crossfade. The frame and the cursor panel stay as long
        // as the menu is open: when the last cursor panel goes away, Rust puts the mouse back to the screen centre.
        public static void Show(BasePlayer player, string page, string nav, Action<Ui> draw) => Show(player, page, nav, draw, false, false);

        // The build menu: dark tiles over the whole screen, tabs at the top. alone = only this tab (the bases in the main menu),
        // tiles = the page draws its own tiles on BoardW x BoardPage, otherwise it gets one panel of the usual size.
        public static void ShowBuild(BasePlayer player, string page, bool alone, bool tiles, Action<Ui> draw) => Show(player, page, page + (alone ? "" : "+"), draw, true, tiles);

        private static void Show(BasePlayer player, string page, string nav, Action<Ui> draw, bool board, bool tiles)
        {
            var s = SessionOf(player);
            var prefs = PrefsOf(player);
            var ui = new Ui(PageBox, board ? Board : Glass, !prefs.NoMotion);
            bool fresh = s.Page == null, opening = fresh || s.Board != board, turning = !opening && s.Page != page;
            ui.Entering = opening || turning;
            ui.ScrollWas = ui.Entering ? null : s.Scroll;
            if (opening) Frame(ui, fresh, player);
            if (opening || s.Nav != nav) { if (board) BoardNav(ui, page, nav.EndsWith("+"), !opening); else DrawNav(ui, nav, !opening); }
            // The box stays where it is and only what is in it is drawn again: a new box would lie above the scroll list and hide it
            if (ui.Entering) ui.Add(PageBox, Window, Ui.Group(turning && ui.Motion ? PageTime : 0f) + "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\",\"blocksRaycast\":false}" + (board ? Ui.Rect(0f, BoardNavH, BoardW, BoardPage) : Ui.Rect(0f, NavH, WindowW, WindowH - NavH)), turning && ui.Motion ? 0.08f : 0f, opening ? null : PageBox);
            ui.Root = ui.Add(PageBox + ".in", PageBox, "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\",\"blocksRaycast\":false}" + Ui.Full, 0f, ui.Entering ? null : PageBox + ".in");
            if (board)
            {
                ui.PageY = BoardNavH;
                if (!tiles)
                {
                    const int w = WindowW, h = WindowH - NavH;
                    float x = (BoardW - w) / 2f, y = (BoardPage - h) / 2f;
                    ui.Root = ui.Panel(ui.Root, x, y, w, h, Board.Window);
                    ui.Outline(ui.Root, 0f, 0f, w, h, Board.Edge, 0);
                    ui.PageX = x;
                    ui.PageY += y;
                }
            }
            draw(ui);
            if (s.Scroll != null && ui.ScrollNow == null) CuiHelper.DestroyUi(player, ScrollBox);
            s.Scroll = ui.ScrollNow;
            s.Page = page;
            s.Nav = nav;
            s.Board = board;
            Send(player, ui.Json);
        }

        private static void Frame(Ui ui, bool cursor, BasePlayer player)
        {
            if (cursor) ui.Add(Cursor, "Overlay", "{\"type\":\"NeedsCursor\"},{\"type\":\"RectTransform\",\"anchormin\":\"0 0\",\"anchormax\":\"0 0\",\"offsetmin\":\"0 0\",\"offsetmax\":\"0 0\"}", 0f, Cursor);
            ui.Add(Menu, "Overlay", Ui.Group(ui.Motion ? OpenTime : 0f) + "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\"}" + Ui.Full, ui.Motion ? CloseTime : 0f, Menu);
            int w = ui.T.Square ? BoardW : WindowW, h = ui.T.Square ? BoardH : WindowH;
            ui.Add(Window, Menu, "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\"},{\"type\":\"RectTransform\",\"anchormin\":\"0.5 0.5\",\"anchormax\":\"0.5 0.5\",\"offsetmin\":\"" + -w / 2 + " " + -h / 2 + "\",\"offsetmax\":\"" + w / 2 + " " + h / 2 + "\"}");
            // one dark ground under all tiles, between them the game was visible
            if (ui.T.Square) ui.Panel(Window, -10f, -10f, BoardW + 20f, BoardH + 20f, Hex("#050506", 0.96f));
            if (ui.T.Square) { BoardKeys(ui, KeysOf?.Invoke(player)); return; }
            // the blur is the first thing drawn: anything below it would cost an extra canvas. It is dark itself, a white one covers the game in grey
            ui.Add("kit.glass", Window, Ui.Rounded(28, White) + ",{\"type\":\"UnityEngine.UI.Mask\",\"showMaskGraphic\":false}" + Ui.Full);
            ui.Add("kit.blur", "kit.glass", "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0.07 0.08 0.1 0.75\",\"material\":\"" + Blur + "\",\"blocksRaycast\":false}" + Ui.Full);
            ui.Glow(Window, 0f, 10f, WindowW, WindowH, 28, 40, "0 0 0 0.5");
            ui.Panel(Window, 0f, 0f, WindowW, WindowH, ui.T.Window, 28);
            ui.Outline(Window, 0f, 0f, WindowW, WindowH, ui.T.Edge, 28);
        }

        private static void DrawNav(Ui ui, string nav, bool replace)
        {
            ui.Add(NavBar, Window, Ui.Group(replace && ui.Motion ? PageTime : 0f) + "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\"}" + Ui.Rect(0f, 0f, WindowW, NavH), replace && ui.Motion ? 0.08f : 0f, replace ? NavBar : null);
            ui.Text(NavBar, Pad, 14f, 200f, 36f, Brand, 18, ui.T.Text, TextAnchor.MiddleLeft, Display);
            float w = Navigation.Sum(n => NavWidth(n)), x = (WindowW - w) / 2f;
            foreach (var item in Navigation)
            {
                bool on = item.Key == nav;
                float each = NavWidth(item);
                string cell = ui.Tap(NavBar, x, 14f, each - 4f, 36f, item.Command, on ? Build : Clear, on ? Build : ui.T.Fill, ui.T.FillPressed, 18);
                ui.Icon(cell, item.Icon, 14f, 10f, 16f, on ? White : ui.T.Muted);
                ui.Text(cell, 37f, 0f, each - 40f, 36f, item.Label, 14, on ? ui.T.Text : ui.T.Muted, TextAnchor.MiddleLeft, Strong);
                x += each;
            }
            ui.Secondary(NavBar, WindowW - Pad - 36f, 14f, 36f, 36f, null, "uikit.close", "x", 15);
            ui.Panel(NavBar, 0f, NavH - 1f, WindowW, 1f, ui.T.Line);
        }

        // ---------- frame of the build menu ----------

        public const int BoardW = 1200, BoardH = 664, BoardNavH = 54, BoardPage = 568;      // the page: BoardW x BoardPage

        private static readonly string[][] BoardTabs =
        {
            new[] { "tools", "Build tools", "wrench" }, new[] { "plot", "Plot", "flag" }, new[] { "bases", "Builds", "box" }, new[] { "modules", "Modules", "hexagon" }, new[] { "footprints", "Footprints", "layers", "new" }, new[] { "biomes", "Biomes", "map" },
            new[] { "environment", "Environment", "sun" }, new[] { "phases", "Phases", "skip-forward" }, new[] { "checklist", "Checklist", "circle-check" },
            new[] { "keybinds", "Keybinds", "mouse" }, new[] { "base.settings", "Settings", "settings" }
        };

        private static void BoardNav(Ui ui, string page, bool all, bool replace)
        {
            ui.Add(NavBar, Window, "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"" + Board.Window + "\"}" + Ui.Rect(0f, 0f, BoardW, 46f), 0f, replace ? NavBar : null);
            ui.Outline(NavBar, 0f, 0f, BoardW, 46f, Board.Edge, 0);
            ui.Icon(NavBar, "hammer", 14f, 12f, 22f, Orange);
            string brand = Plain(Brand).ToUpperInvariant();
            ui.Text(NavBar, 44f, 0f, 120f, 46f, brand.Length > 14 ? brand.Substring(0, 14) : brand, 14, White, TextAnchor.MiddleLeft, Strong);
            float x = 170f;
            foreach (var tab in BoardTabs)
            {
                bool on = tab[0] == page;
                if (!on && !all) continue;
                string label = tab[1].ToUpperInvariant();
                float w = Ui.Width(label, 12) * 0.86f + 31f;
                string t = on ? ui.Panel(NavBar, x, 7f, w, 32f, White) : ui.Tap(NavBar, x, 7f, w, 32f, "base.ui tab " + tab[0], Board.Fill, Board.FillHover, Board.FillPressed, 0);
                string ink = on ? Hex("#111113") : Board.Muted;
                ui.Icon(t, tab[2], 7f, 9f, 14f, ink);
                ui.Text(t, 24f, 0f, w - 24f, 32f, label, 12, ink, TextAnchor.MiddleLeft, Strong);
                // a fourth word marks a new tab on its upper edge; take it out once everybody knows the tab
                if (tab.Length > 3) ui.Text(ui.Panel(NavBar, x + w - 30f, 1f, 28f, 13f, Orange), 0f, 0f, 28f, 13f, tab[3].ToUpperInvariant(), 9, Hex("#160A02"), TextAnchor.MiddleCenter, Strong);
                x += w + 4f;
            }
            if (Navigation.Length > 0) ui.Secondary(NavBar, BoardW - 111f, 7f, 66f, 32f, "LOBBY", "lobby.ui tab build", null, 12);
            ui.Secondary(NavBar, BoardW - 39f, 7f, 32f, 32f, null, "uikit.close", "x", 14);
        }

        // BuildKeys fills this in: the player's own keys for the bar at the bottom, { key, what it does }
        public static Func<BasePlayer, string[][]> KeysOf;

        // the keys changed while the menu is open
        public static void RefreshKeys(BasePlayer player)
        {
            Session s;
            if (!_sessions.TryGetValue(player.userID, out s) || s.Page == null || !s.Board) return;
            var ui = new Ui(PageBox, Board, false);
            BoardKeys(ui, KeysOf?.Invoke(player), true);
            Send(player, ui.Json);
        }

        private static void BoardKeys(Ui ui, string[][] keys, bool replace = false)
        {
            const float h = 34f;
            string bar = ui.Add("kit.keys", Window, Ui.Rounded(0, Board.Window) + Ui.Rect(0f, BoardH - h, BoardW, h), 0f, replace ? "kit.keys" : null);
            ui.Outline(bar, 0f, 0f, BoardW, h, Board.Edge, 0);
            float x = 10f;
            foreach (var key in keys ?? new[] { new[] { "MIDDLE MOUSE", "Open and close" } })
            {
                float w = Ui.Width(key[0], 12) * 0.86f + 14f;
                ui.Text(ui.Panel(bar, x, 8f, w, 18f, White), 0f, 0f, w, 18f, key[0], 12, Hex("#111113"), TextAnchor.MiddleCenter, Strong);
                ui.Text(bar, x + w + 8f, 0f, 300f, h, key[1], 12, Board.Muted, TextAnchor.MiddleLeft, Strong);
                x += w + 8f + Ui.Width(key[1], 12) * 0.9f + 24f;
            }
        }

        // what a plugin answers in the chat while the build menu covers it
        public static void Told(BasePlayer player, string text)
        {
            Session s;
            if (player == null || !_sessions.TryGetValue(player.userID, out s) || s.Page == null || !s.Board) return;
            text = System.Text.RegularExpressions.Regex.Replace(text.Split('\n')[0], "<[^>]*>", "").Trim();
            if (text.Length > 84) { int cut = text.LastIndexOf(' ', 82); text = text.Substring(0, cut > 40 ? cut : 82) + " …"; }
            if (text != "") Toast(player, text, "info", Orange);
        }

        private static float NavWidth(NavItem n) => Ui.Width(n.Label, 14) * 0.9f + 58f;

        public static void Close(BasePlayer player)
        {
            Session s;
            if (!_sessions.TryGetValue(player.userID, out s) || s.Page == null) return;
            s.Page = s.Nav = s.Scroll = null;
            CuiHelper.DestroyUi(player, Cursor);
            CuiHelper.DestroyUi(player, Menu);
        }

        [ConsoleCommand("uikit.close")]
        private void CmdClose(ConsoleSystem.Arg arg)
        {
            var player = arg.Player();
            if (player != null) Close(player);
        }

        // ---------- side panels and HUD pieces ----------

        // Anchored at one point of the screen (0 0 = bottom left, 1 1 = top right), offset away from it; drawing again swaps the content only.
        public static void Panel(BasePlayer player, string name, string layer, float ax, float ay, float dx, float dy, float w, float h, bool cursor, Action<Ui> draw, bool square = false)
        {
            var s = SessionOf(player);
            var prefs = PrefsOf(player);
            string inner = name + ".in", size = w + "x" + h, shown;
            bool fresh = !s.Panels.TryGetValue(name, out shown) || shown != size;
            var ui = new Ui(inner, square ? Board : Hud, !prefs.NoMotion);
            int round = square ? 0 : Mathf.Min(18, (int)(h / 2f));
            if (fresh)
            {
                if (cursor && shown == null) ui.Add(name + ".cursor", "Overlay", "{\"type\":\"NeedsCursor\"},{\"type\":\"RectTransform\",\"anchormin\":\"0 0\",\"anchormax\":\"0 0\",\"offsetmin\":\"0 0\",\"offsetmax\":\"0 0\"}", 0f, name + ".cursor");
                float x0 = dx - ax * w, y0 = dy - ay * h;
                ui.Add(name, layer, Ui.Group(ui.Motion && shown == null ? OpenTime : 0f) + Ui.Rounded(round, ui.T.Window, cursor) +
                    ",{\"type\":\"RectTransform\",\"anchormin\":\"" + F(ax) + " " + F(ay) + "\",\"anchormax\":\"" + F(ax) + " " + F(ay) + "\",\"offsetmin\":\"" + F(x0) + " " + F(y0) + "\",\"offsetmax\":\"" + F(x0 + w) + " " + F(y0 + h) + "\"}", ui.Motion ? CloseTime : 0f, name);
                ui.Outline(name, 0f, 0f, w, h, ui.T.Edge, round);
            }
            ui.Add(inner, name, "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\",\"blocksRaycast\":false}" + Ui.Full, 0f, fresh ? null : inner);
            draw(ui);
            s.Panels[name] = size;
            Send(player, ui.Json);
        }

        public static bool IsShown(BasePlayer player, string name)
        {
            Session s;
            return _sessions.TryGetValue(player.userID, out s) && s.Panels.ContainsKey(name);
        }

        // changes single texts of an open panel, for numbers that count up
        public static void Patch(BasePlayer player, string name, Action<Ui> draw)
        {
            var ui = new Ui(name + ".in", Hud, !PrefsOf(player).NoMotion);
            draw(ui);
            Send(player, ui.Json);
        }

        public static void Hide(BasePlayer player, string name)
        {
            Session s;
            if (!_sessions.TryGetValue(player.userID, out s) || !s.Panels.Remove(name)) return;
            CuiHelper.DestroyUi(player, name + ".cursor");
            CuiHelper.DestroyUi(player, name);
        }

        // ---------- notifications ----------

        public static void Toast(BasePlayer player, string text, string icon = "info", string color = null)
        {
            if (player == null || _kit == null) return;
            var s = SessionOf(player);
            s.Toast?.Destroy();
            float w = Mathf.Clamp(Ui.Width(text, 13) + 64f, 160f, 560f), top = s.Page == null ? 128f : 14f;   // above the window while a menu is open
            var ui = new Ui(ToastUi, Hud, !PrefsOf(player).NoMotion);
            ui.Add(ToastUi, "Overlay", Ui.Group(ui.Motion ? PageTime : 0f) + Ui.Rounded(18, Hex("#1C1C1E", 0.97f)) + ",{\"type\":\"RectTransform\",\"anchormin\":\"0.5 1\",\"anchormax\":\"0.5 1\",\"offsetmin\":\"" + F(-w / 2f) + " " + F(-top - 36f) + "\",\"offsetmax\":\"" + F(w / 2f) + " " + F(-top) + "\"}", ui.Motion ? CloseTime : 0f, ToastUi);
            ui.Outline(ToastUi, 0f, 0f, w, 36f, Hud.Edge, 18);
            ui.Icon(ToastUi, icon, 14f, 10f, 16f, color ?? Build);
            ui.Text(ToastUi, 40f, 0f, w - 54f, 36f, text, 13, White);
            Send(player, ui.Json);
            s.Toast = _kit.timer.Once(Mathf.Clamp(1.8f + text.Length * 0.045f, 2.5f, 6f), () => { if (player != null && player.IsConnected) CuiHelper.DestroyUi(player, ToastUi); });
        }

        // ---------- sending ----------

        private static List<string> _recording;      // offline previews: what a client would have got

        private static void Send(BasePlayer player, string json)
        {
            if (_recording != null && !player.IsConnected) _recording.Add(json);
            else CuiHelper.AddUi(player, json);
        }

        // pictures reach the client before the first menu opens, otherwise it would start with square placeholders
        private void Preload(BasePlayer player)
        {
            if (player == null || !player.IsConnected) return;
            var ui = new Ui("kit.preload", Hud, false);
            ui.Add("kit.preload", "Hud", "{\"type\":\"UnityEngine.UI.Image\",\"color\":\"0 0 0 0\",\"blocksRaycast\":false}" + Ui.Rect(0f, 0f, 1f, 1f), 0f, "kit.preload");
            foreach (var crc in _png.Values) ui.Add("kit.preload." + crc, "kit.preload", "{\"type\":\"UnityEngine.UI.Image\",\"png\":\"" + crc + "\",\"color\":\"0 0 0 0\",\"blocksRaycast\":false}" + Ui.Rect(0f, 0f, 1f, 1f));
            Send(player, ui.Json);
            timer.Once(20f, () => { if (player != null && player.IsConnected) CuiHelper.DestroyUi(player, "kit.preload"); });
        }

        // ---------- lifecycle ----------

        private void Init()
        {
            _kit = this;
            _prefs = Interface.Oxide.DataFileSystem.ReadObject<Dictionary<ulong, Prefs>>("UiKit_Prefs") ?? new Dictionary<ulong, Prefs>();
        }

        private void OnServerInitialized()
        {
            _png.Clear();
            foreach (int r in new[] { 4, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 20, 24, 28 }) Round(r);
            foreach (int r in new[] { 10, 12, 14, 16, 18, 20, 28 }) Ring(r, 1);
            foreach (int r in new[] { 10, 14, 16 }) Ring(r, 2);
            Shadow(28, 40);
            Shadow(20, 24);
            foreach (var icon in UiAssets.Icons.Keys) IconPng(icon);
            Hatch();
            Slant();
            foreach (var picture in UiAssets.Pictures.Keys) PicturePng(picture);
            foreach (var player in BasePlayer.activePlayerList) Preload(player);
        }

        private void OnPlayerConnected(BasePlayer player)
        {
            _sessions.Remove(player.userID);
            timer.Once(2f, () => Preload(player));
        }

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            Session s;
            if (_sessions.TryGetValue(player.userID, out s)) s.Toast?.Destroy();
            _sessions.Remove(player.userID);
        }

        private void Unload()
        {
            foreach (var player in BasePlayer.activePlayerList)
            {
                Session s;
                if (!_sessions.TryGetValue(player.userID, out s)) continue;
                foreach (var name in s.Panels.Keys.ToList()) Hide(player, name);
                Close(player);
                foreach (var name in new[] { ToastUi, "kit.preload" }) CuiHelper.DestroyUi(player, name);
            }
            _sessions.Clear();
            SavePrefs();
            _kit = null;
        }

        // ---------- offline previews (tools/ui/preview.js turns them into pictures) ----------

        // RCON: every plugin with OnUiPreview draws its pages for a throwaway bot, the messages land in data/UiKit_Preview
        [ConsoleCommand("uikit.preview")]
        private void CmdPreview(ConsoleSystem.Arg arg)
        {
            if (arg.Connection != null) return;
            string dir = Path.Combine(Interface.Oxide.DataDirectory, "UiKit_Preview");
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(dir);
            foreach (var png in _png) File.WriteAllBytes(Path.Combine(dir, png.Value + ".png"), _pngBytes[png.Key]);
            var bot = GameManager.server.CreateEntity("assets/prefabs/player/player.prefab", Vector3.up * 500f) as BasePlayer;
            if (bot == null) return;
            bot.enableSaving = false;
            bot.userID = 998;
            bot.UserIDString = "998";
            bot.displayName = "Preview";
            bot.Spawn();
            bot.SetPlayerFlag(BasePlayer.PlayerFlags.IsAdmin, true);
            int pages = 0;
            _recording = new List<string>();
            Action<string> snap = name =>
            {
                // photos and floor plans come from the plugins themselves
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(string.Join("", _recording), "\"png\":\"(\\d+)\""))
                {
                    string file = Path.Combine(dir, m.Groups[1].Value + ".png");
                    if (!File.Exists(file)) File.WriteAllBytes(file, FileStorage.server.GetByCrc(uint.Parse(m.Groups[1].Value), FileStorage.Type.png) ?? new byte[0]);
                }
                File.WriteAllText(Path.Combine(dir, name + ".json"), "[" + string.Join(",", _recording) + "]");
                _recording.Clear();
                Session s;
                if (_sessions.TryGetValue(bot.userID, out s)) s.Toast?.Destroy();
                _sessions.Remove(bot.userID);
                pages++;
            };
            try { Interface.CallHook("OnUiPreview", bot, snap); }
            finally
            {
                _recording = null;
                _sessions.Remove(bot.userID);
                _prefs.Remove(bot.userID);
                bot.Kill();
            }
            Puts(pages + " previews in " + dir);
        }
    }
}
