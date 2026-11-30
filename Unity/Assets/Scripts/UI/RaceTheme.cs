using UnityEngine;

namespace F1Racing.UI
{
    /// <summary>
    /// Shared look for every IMGUI screen: one OS font (Bahnschrift, then Segoe UI, then Unity's default), a broadcast-style
    /// palette and a few drawing helpers. Visual only; no game state.
    /// </summary>
    public static class RaceTheme
    {
        public static readonly Color Bg = new Color(0.055f, 0.06f, 0.075f, 0.92f);
        public static readonly Color BgLight = new Color(0.12f, 0.13f, 0.16f, 0.95f);
        public static readonly Color Row = new Color(1f, 1f, 1f, 0.035f);
        public static readonly Color Accent = new Color(0.88f, 0.03f, 0.02f);
        public static readonly Color AccentDark = new Color(0.55f, 0.02f, 0.02f);
        public static readonly Color Text = new Color(0.96f, 0.96f, 0.97f);
        public static readonly Color Muted = new Color(0.62f, 0.65f, 0.71f);
        public static readonly Color Purple = new Color(0.68f, 0.32f, 1f);
        public static readonly Color Green = new Color(0.2f, 0.85f, 0.45f);
        public static readonly Color Yellow = new Color(1f, 0.82f, 0.1f);
        public static readonly Color Blue = new Color(0.3f, 0.6f, 1f);
        public static readonly Color Gold = new Color(1f, 0.8f, 0.25f), Silver = new Color(0.8f, 0.83f, 0.88f), Bronze = new Color(0.82f, 0.52f, 0.28f);

        public static Font Font { get; private set; }
        public static Texture2D White { get; private set; }
        public static GUIStyle H1, H2, H3, Body, BodyRight, BodyCenter, Small, SmallCenter, Tag, Button, Primary, Chip, ChipOn, Plain;
        private static Texture2D _disc;

        /// <summary>Builds the styles once; must run inside OnGUI (GUI.skin is only valid there).</summary>
        public static void Init()
        {
            if (H1 != null) return;
            Font = Font.CreateDynamicFontFromOSFont(new[] { "Bahnschrift", "Segoe UI", "Arial" }, 16);
            White = Solid(Color.white);

            GUIStyle Label(int size, FontStyle style, TextAnchor anchor, Color c) => new GUIStyle(GUI.skin.label)
            {
                font = Font, fontSize = size, fontStyle = style, alignment = anchor, normal = { textColor = c }, wordWrap = false, clipping = TextClipping.Clip,
            };
            H1 = Label(56, FontStyle.Bold, TextAnchor.MiddleLeft, Text);
            H2 = Label(28, FontStyle.Bold, TextAnchor.MiddleLeft, Text);
            H3 = Label(19, FontStyle.Bold, TextAnchor.MiddleLeft, Text);
            Body = Label(16, FontStyle.Normal, TextAnchor.MiddleLeft, Text);
            BodyRight = Label(16, FontStyle.Normal, TextAnchor.MiddleRight, Text);
            BodyCenter = Label(16, FontStyle.Normal, TextAnchor.MiddleCenter, Text);
            Small = Label(13, FontStyle.Normal, TextAnchor.MiddleLeft, Muted);
            Small.wordWrap = true;
            SmallCenter = Label(13, FontStyle.Normal, TextAnchor.MiddleCenter, Muted);
            Tag = Label(12, FontStyle.Bold, TextAnchor.MiddleCenter, Text);
            Plain = new GUIStyle(GUIStyle.none);

            Button = ButtonStyle(new Color(0.16f, 0.17f, 0.21f, 0.96f), new Color(0.24f, 0.25f, 0.3f, 0.98f), AccentDark, 15);
            Primary = ButtonStyle(Accent, new Color(1f, 0.15f, 0.1f), AccentDark, 20);
            Chip = ButtonStyle(new Color(0.13f, 0.14f, 0.17f, 0.96f), new Color(0.22f, 0.23f, 0.28f, 0.98f), AccentDark, 14);
            ChipOn = ButtonStyle(Accent, new Color(1f, 0.15f, 0.1f), AccentDark, 14);
        }

        private static GUIStyle ButtonStyle(Color normal, Color hover, Color active, int size)
        {
            var s = new GUIStyle(GUI.skin.button)
            {
                font = Font, fontSize = size, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, border = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(10, 10, 4, 4),
            };
            s.normal.background = Solid(normal); s.normal.textColor = Text;
            s.hover.background = Solid(hover); s.hover.textColor = Color.white;
            s.active.background = Solid(active); s.active.textColor = Color.white;
            s.onNormal.background = Solid(Accent); s.onNormal.textColor = Color.white;
            s.onHover.background = Solid(hover); s.onHover.textColor = Color.white;
            s.onActive.background = Solid(active); s.onActive.textColor = Color.white;
            return s;
        }

        public static Texture2D Solid(Color c)
        {
            var t = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        public static Texture2D Disc
        {
            get
            {
                if (_disc != null) return _disc;
                const int size = 64;
                _disc = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                float r = size * 0.5f;
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                        _disc.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(r - Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(r, r)))));
                _disc.Apply();
                return _disc;
            }
        }

        public static void Fill(Rect r, Color c)
        {
            Color prev = GUI.color;
            GUI.color = c * new Color(1f, 1f, 1f, prev.a);
            GUI.DrawTexture(r, White);
            GUI.color = prev;
        }

        /// <summary>Dark panel with a thin red line on top (the broadcast graphics look).</summary>
        public static void Panel(Rect r, bool accent = true)
        {
            Fill(r, Bg);
            if (accent) Fill(new Rect(r.x, r.y, r.width, 3f), Accent);
        }

        /// <summary>Red slanted tab with white text, used for section headers.</summary>
        public static void HeaderTab(Rect r, string text)
        {
            Fill(r, Accent);
            Fill(new Rect(r.xMax, r.y, 6f, r.height), AccentDark);
            GUI.Label(new Rect(r.x + 12f, r.y, r.width - 12f, r.height), text, H3);
        }

        public static void Outline(Rect r, Color c, float t = 1f)
        {
            Fill(new Rect(r.x, r.y, r.width, t), c);
            Fill(new Rect(r.x, r.yMax - t, r.width, t), c);
            Fill(new Rect(r.x, r.y, t, r.height), c);
            Fill(new Rect(r.xMax - t, r.y, t, r.height), c);
        }

        /// <summary>Full-screen dark veil behind menus.</summary>
        public static void Veil(float alpha = 0.55f) => Fill(new Rect(0f, 0f, Screen.width, Screen.height), new Color(0f, 0f, 0f, alpha));

        public static Color PositionColor(int pos) => pos == 1 ? Gold : pos == 2 ? Silver : pos == 3 ? Bronze : Text;

        /// <summary>A label in one colour without touching the shared style.</summary>
        public static void Label(Rect r, string text, GUIStyle style, Color c)
        {
            Color prev = GUI.contentColor;
            GUI.contentColor = c;
            GUI.Label(r, text, style);
            GUI.contentColor = prev;
        }
    }
}
