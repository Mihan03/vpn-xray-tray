using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

namespace BssTray
{
    internal sealed partial class TrayWindow
    {
        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        private bool IsDark { get { return settings.Dark; } }
        private Color Surface { get { return ColorOf("#f1f1f1", "#252525"); } }
        private Color Card { get { return ColorOf("#fdfdfd", "#303030"); } }
        private Color Ink { get { return ColorOf("#1c1d1e", "#f7f7f7"); } }
        private Color Quiet { get { return ColorOf("#616161", "#c5c5c5"); } }
        private Color BorderColor { get { return ColorOf("#e0e0e0", "#414141"); } }
        private Color Field { get { return ColorOf("#f8f8f8", "#383838"); } }
        private Color FieldBorder { get { return ColorOf("#c6c6c6", "#545454"); } }
        private Color Accent { get { return ColorOf("#005db5", "#60cdf5"); } }
        private Color AccentInk { get { return IsDark ? Color.Black : Color.White; } }
        private Color Good { get { return ColorOf("#107c10", "#6acc55"); } }
        private Color Warning { get { return ColorOf("#8a5200", "#ffcb68"); } }
        private Color Bad { get { return ColorOf("#b42318", "#ff8f85"); } }
        private Color Hover { get { return ColorOf("#e9edf0", "#464646"); } }
        private Color ColorOf(string light, string dark) { return ColorTranslator.FromHtml(IsDark ? dark : light); }

        // Все размеры в коде заданы для 96 DPI (100 %). Масштаб применяется только здесь.
        private int S(int value) { return (int)Math.Round(value * scale); }
        // Края считаются от масштабированных координат, чтобы вложенные элементы не вылезали за рамку родителя из-за округления.
        private Rectangle R(int x, int y, int width, int height) { return Rectangle.FromLTRB(S(x), S(y), S(x + width), S(y + height)); }

        // Один пиксель при 100 %, на высоких масштабах чуть толще, но целым числом пикселей.
        private int Hairline { get { return Math.Max(1, (int)Math.Floor(scale + 0.25)); } }

        // Размер шрифта задан в пунктах для 96 DPI; шрифт создаётся в пикселях, поэтому второй раз Windows его не масштабирует.
        private Font Typeface(float size, bool bold = false)
        {
            return CachedFont("Segoe UI", size, bold);
        }

        private Font IconFont(float size) { return CachedFont("Segoe MDL2 Assets", size, false); }

        private Font CachedFont(string family, float size, bool bold)
        {
            string key = family + size.ToString(CultureInfo.InvariantCulture) + (bold ? "b" : "") + "@" + scale.ToString("0.###", CultureInfo.InvariantCulture);
            Font font;
            if (!fonts.TryGetValue(key, out font))
                fonts.Add(key, font = new Font(family, size * 96f / 72f * scale, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel));
            return font;
        }

        private void AccentTheme()
        {
            if (menuRenderer == null || menuRendererDark != IsDark)
            {
                menuRenderer = new ToolStripProfessionalRenderer(new MenuColors(Card, ColorOf("#e3edf8", "#454545"), BorderColor))
                    { RoundedEdges = false };
                menuRendererDark = IsDark;
            }
            foreach (var menu in new[] { tray.ContextMenuStrip, vpnMenu, rayMenu })
            {
                menu.Renderer = menuRenderer;
                menu.BackColor = Card;
                menu.ForeColor = Ink;
                menu.Font = Typeface(9);
                foreach (ToolStripItem item in menu.Items) item.ForeColor = Ink;
            }
        }

        // Порядок Tab совпадает с порядком чтения: сверху вниз, слева направо (элементы в одной строке отличаются по Top на пиксель-другой).
        // Иначе он зависит от порядка, в котором элементы создаются в коде.
        private void AssignTabOrder(Control parent)
        {
            var children = parent.Controls.Cast<Control>().OrderBy(c => c.Top).ThenBy(c => c.Left).ToList();
            var ordered = new System.Collections.Generic.List<Control>();
            for (int i = 0; i < children.Count; )
            {
                int rowTop = children[i].Top, end = i;
                while (end < children.Count && children[end].Top - rowTop <= S(8)) end++;
                ordered.AddRange(children.Skip(i).Take(end - i).OrderBy(c => c.Left));
                i = end;
            }
            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].TabIndex = i;
                AssignTabOrder(ordered[i]);
            }
        }
        private void Header(string title, Page back)
        {
            var button = ButtonAt(canvas, "←", 15, 16, 42, 37, delegate { Navigate(back); }, false, true, 15);
            button.AccessibleName = "Назад";
            TextAt(canvas, title, 60, 16, 395, 36, 15, Ink, true);
        }

        private TextLabel TextAt(Control parent, string text, int x, int y, int width, int height, float size, Color color, bool bold = false)
        {
            var label = new TextLabel
            {
                Text = text, AutoEllipsis = true, AutoSize = false, BackColor = Color.Transparent, ForeColor = color,
                Font = Typeface(size, bold), UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft,
                Bounds = R(x, y, width, height)
            };
            parent.Controls.Add(label);
            return label;
        }

        private void OverlayText(Button parent, string text, int x, int y, int width, int height, float size, Color color)
        {
            var label = TextAt(parent, text, x, y, width, height, size, color);
            label.Decor = true;
            if (text.Length == 1) label.AutoEllipsis = false;
            label.MouseDown += delegate { parent.PerformClick(); };
        }

        private void OverlayGlyph(Button parent, string glyph, int x, int y, int width, int height)
        {
            var label = TextAt(parent, glyph, x, y, width, height, 13, Ink);
            label.Font = IconFont(13);
            label.AutoEllipsis = false;
            label.Decor = true;
            label.MouseDown += delegate { parent.PerformClick(); };
        }

        private InputField InputAt(Control parent, int x, int y, int width, string placeholder, string accessible, int height = 34)
        {
            var field = new InputField
            {
                Bounds = R(x, y, width, height), Back = Field, Border = FieldBorder, Accent = Accent, Muted = Quiet,
                Zoom = scale, Hairline = Hairline, AccessibleName = accessible
            };
            field.Box.ForeColor = Ink;
            field.Box.Font = Typeface(12);
            field.Box.AccessibleName = accessible;
            field.Box.Placeholder = placeholder;
            field.Box.PlaceholderColor = Quiet;
            field.Box.Zoom = scale;
            parent.Controls.Add(field);
            field.ArrangeBox();
            return field;
        }

        private ProfilePicker ProfilePickerAt(Control parent, int x, int y, int width, List<ProxyProfile> profiles, string selectedId)
        {
            var picker = new ProfilePicker
            {
                Bounds = R(x, y, width, 34), Font = Typeface(12), SmallFont = Typeface(9.5f),
                Back = Field, PopupBack = Card, Fore = Ink, Border = FieldBorder, Hover = Hover,
                Choice = Accent, ChoiceFore = AccentInk, Muted = Quiet,
                Good = Good, Warn = Warning, Bad = Bad, Dark = IsDark, Zoom = scale, Hairline = Hairline
            };
            picker.SetProfiles(profiles, selectedId);
            parent.Controls.Add(picker);
            return picker;
        }

        private ThemedCombo ComboAt(Control parent, int x, int y, int width, object[] options)
        {
            var box = new ThemedCombo
            {
                Font = Typeface(12), BackColor = Field, ForeColor = Ink, Back = Field, Fore = Ink, Border = FieldBorder,
                Hover = Hover, Choice = Accent, ChoiceFore = AccentInk, Muted = Quiet,
                Good = Good, Warn = Warning, Bad = Bad, Dark = IsDark, Zoom = scale,
                IntegralHeight = true, MaxDropDownItems = 14
            };
            parent.Controls.Add(box);
            // Высота закрытого списка складывается из высоты строки и рамки: подгоняем под 34 пункта.
            box.ItemHeight = S(26);
            int frame = box.Height - box.ItemHeight;
            box.ItemHeight = Math.Max(S(20), S(34) - frame);
            box.Location = new Point(S(x), S(y));
            box.Width = S(width);
            box.Items.AddRange(options);
            box.SelectedIndex = 0;
            return box;
        }

        private Button ButtonAt(Control parent, string label, int x, int y, int width, int height,
            Action action, bool primary = false, bool plain = false, float size = 11)
        {
            var button = new SmoothButton
            {
                Text = label, UseMnemonic = false, FlatStyle = FlatStyle.Flat, Font = Typeface(size, primary),
                Bounds = R(x, y, width, height), Cursor = Cursors.Hand, Zoom = scale, Hairline = Hairline,
                ForeColor = primary ? AccentInk : Ink,
                BackColor = plain ? parent.BackColor : primary ? Accent : Field,
                Outline = plain || primary ? Color.Transparent : FieldBorder,
                Hover = primary ? ColorOf("#076dc7", "#7ed9f6") : Hover
            };
            button.Click += delegate { action(); };
            parent.Controls.Add(button);
            return button;
        }

        private Panel CardAt(Control parent, int x, int y, int width, int height, Color? fill = null, Color? outline = null)
        {
            var panel = new RoundedPanel
            {
                Bounds = R(x, y, width, height), BackColor = fill ?? Card, Outline = outline ?? BorderColor,
                Zoom = scale, Hairline = Hairline
            };
            parent.Controls.Add(panel);
            return panel;
        }

        private void Line(Control parent, int x, int y, int width, Color color)
        {
            parent.Controls.Add(new Separator
            {
                BackColor = color, Bounds = new Rectangle(S(x), S(y), S(width), Hairline)
            });
        }

        private void StatusAt(Control parent, string text, Color color, string glyph, int x, int y)
        {
            var marker = new StatusMarker
            {
                Bounds = R(x, y + 3, 23, 23), BackColor = parent.BackColor,
                ForeColor = color, GlyphColor = IsDark ? Color.Black : Color.White,
                Font = Typeface(12, true), Text = glyph, Filled = glyph == "✓" || glyph == "×",
                Animate = !Silent && glyph == "◌"
            };
            parent.Controls.Add(marker);
            TextAt(parent, text, x + 32, y, 160, 30, text.Length > 13 ? 12.5f : 15, color, true);
        }

        private void ToggleAt(Control parent, int x, int y, bool on, string name, Action action, bool enabled, bool? previousOn = null)
        {
            var toggle = new ToggleButton
            {
                Bounds = R(x, y, 110, 31), BackColor = parent.BackColor, Zoom = scale,
                ForeColor = Ink, Font = Typeface(11), Accent = Accent, Muted = Quiet,
                Indicator = IsDark ? Color.Black : Color.White, On = on,
                Text = on ? "Вкл" : "Выкл", AccessibleName = name + (on ? ": включён — выключить" : ": выключен — включить"),
                Enabled = enabled, Cursor = Cursors.Hand
            };
            if (!Silent && previousOn.HasValue && previousOn.Value != on)
                toggle.AnimateFrom(previousOn.Value);
            toggle.Click += delegate { action(); };
            parent.Controls.Add(toggle);
        }

        private void UpdateTray()
        {
            string summary;
            Color color;
            Overall(out summary, out color);
            string tooltip = "VPN и Xray\n" + summary;
            tray.Text = tooltip.Substring(0, Math.Min(62, tooltip.Length));
            // Значок рисуется в системном размере трея (16 px при 100 %, больше при 125–200 %).
            int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var bmp = new Bitmap(size, size))
            using (var graphics = Graphics.FromImage(bmp))
            using (var brush = new SolidBrush(color))
            using (var pen = new Pen(Color.White, 2.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.ScaleTransform(size / 32f, size / 32f);
                graphics.FillEllipse(brush, 2, 2, 28, 28);
                if (color == Good) graphics.DrawLines(pen, new[] { new Point(9, 16), new Point(14, 21), new Point(23, 11) });
                else if (color == Warning) { graphics.DrawLine(pen, 16, 8, 16, 17); graphics.DrawLine(pen, 16, 22, 16, 23); }
                else graphics.DrawLine(pen, 10, 16, 22, 16);
                IntPtr handle = bmp.GetHicon();
                try
                {
                    Icon next = (Icon)Icon.FromHandle(handle).Clone();
                    tray.Icon = next;
                    if (trayIcon != null) trayIcon.Dispose();
                    trayIcon = next;
                }
                finally { DestroyIcon(handle); }
            }
        }
    }

    internal static class Shapes
    {
        // Стрелка выпадающего списка у правого края элемента заданной ширины и высоты.
        internal static void Chevron(Graphics g, int width, int height, float zoom, Color color)
        {
            int arrowZone = (int)Math.Round(34 * zoom);
            float cx = width - arrowZone / 2f - 2 * zoom, cy = height / 2f, half = 4.5f * zoom;
            var previous = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var pen = new Pen(color, Math.Max(1.4f, 1.6f * zoom)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(pen, new[] { new PointF(cx - half, cy - half / 2), new PointF(cx, cy + half / 2), new PointF(cx + half, cy - half / 2) });
            g.SmoothingMode = previous;
        }

        internal static Color Blend(Color from, Color to, float t)
        {
            if (t <= 0f) return from;
            if (t >= 1f) return to;
            return Color.FromArgb(
                (int)Math.Round(from.A + (to.A - from.A) * t),
                (int)Math.Round(from.R + (to.R - from.R) * t),
                (int)Math.Round(from.G + (to.G - from.G) * t),
                (int)Math.Round(from.B + (to.B - from.B) * t));
        }

        internal static GraphicsPath Rounded(Rectangle bounds, int diameter)
        {
            var path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    // Буферизованный холст, чтобы при перерисовке и прокрутке не было вспышек фона.
    internal sealed class CanvasPanel : Panel
    {
        internal CanvasPanel() { DoubleBuffered = true; }
    }

    internal sealed class RoundedPanel : Panel
    {
        internal Color Outline;
        internal float Zoom = 1f;
        internal int Hairline = 1;
        private readonly UiaProvider uia;

        internal RoundedPanel()
        {
            DoubleBuffered = true;
            uia = new UiaProvider(this, ControlType.Group);
        }

        protected override void WndProc(ref Message m)
        {
            if (uia.Answer(ref m)) return;
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            uia.Disconnect();
            base.OnHandleDestroyed(e);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? BackColor : Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var region = Shapes.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), (int)Math.Round(18 * Zoom)))
            using (var brush = new SolidBrush(BackColor))
            using (var pen = new Pen(Outline, Hairline))
            {
                e.Graphics.FillPath(brush, region);
                e.Graphics.DrawPath(pen, region);
            }
        }
    }

    internal sealed class SmoothButton : Button
    {
        internal Color Outline;
        internal Color Hover;
        internal float Zoom = 1f;
        internal int Hairline = 1;
        internal bool Chevron;
        private bool hovered;
        private bool pressed;
        private float hoverMix;
        private Timer anim;
        private readonly UiaProvider uia;

        internal SmoothButton()
        {
            DoubleBuffered = true;
            uia = new UiaProvider(this, ControlType.Button) { Click = delegate { PerformClick(); } };
        }

        protected override void WndProc(ref Message m)
        {
            if (uia.Answer(ref m)) return;
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            StopAnim();
            uia.Disconnect();
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) StopAnim();
            base.Dispose(disposing);
        }

        private void StopAnim()
        {
            if (anim != null) { anim.Stop(); anim.Dispose(); anim = null; }
        }

        private void EnsureAnim()
        {
            if (anim == null)
            {
                anim = new Timer { Interval = 16 };
                anim.Tick += delegate
                {
                    float target = Enabled && hovered ? 1f : 0f;
                    float step = 0.22f;
                    if (Math.Abs(hoverMix - target) <= step)
                    {
                        hoverMix = target;
                        StopAnim();
                    }
                    else
                        hoverMix += target > hoverMix ? step : -step;
                    Invalidate();
                };
            }
            if (!anim.Enabled) anim.Start();
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; EnsureAnim(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; pressed = false; EnsureAnim(); }
        protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) { pressed = true; Invalidate(); } }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); if (pressed) { pressed = false; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? BackColor : Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color fill = Enabled ? Shapes.Blend(BackColor, Hover, hoverMix) : BackColor;
            if (Enabled && pressed) fill = Shapes.Blend(fill, ForeColor, 0.08f);
            using (var shape = Shapes.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), (int)Math.Round(9 * Zoom)))
            using (var brush = new SolidBrush(fill))
            using (var pen = new Pen(Outline, Hairline))
            {
                e.Graphics.FillPath(brush, shape);
                if (Outline.A > 0) e.Graphics.DrawPath(pen, shape);
            }
            if (Chevron)
            {
                // Как в выпадающем списке: текст слева, стрелка справа.
                int pad = (int)Math.Round(12 * Zoom), arrowZone = (int)Math.Round(34 * Zoom);
                TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle(pad, 0, Math.Max(1, Width - pad - arrowZone), Height),
                    Enabled ? ForeColor : SystemColors.GrayText,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                Shapes.Chevron(e.Graphics, Width, Height, Zoom, Enabled ? ForeColor : SystemColors.GrayText);
            }
            else
            {
                var format = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
                format |= Text.Length <= 1 ? TextFormatFlags.NoPadding : TextFormatFlags.EndEllipsis;
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle,
                    Enabled ? ForeColor : SystemColors.GrayText, format);
            }
            if (Focused && ShowFocusCues)
            {
                var bounds = ClientRectangle;
                int inset = (int)Math.Round(3 * Zoom);
                bounds.Inflate(-inset, -inset);
                ControlPaint.DrawFocusRectangle(e.Graphics, bounds);
            }
        }
    }

    internal sealed class StatusMarker : Control
    {
        internal Color GlyphColor;
        internal bool Filled;
        internal bool Square;
        internal bool Animate;
        private float spinAngle;
        private Timer spinTimer;
        // Значок с подписью (AccessibleName) виден диктору как картинка, без подписи — только оформление рядом с текстом.
        private readonly UiaProvider uia;

        internal StatusMarker()
        {
            // Рисунок не получает фокус: иначе Tab останавливался бы на каждом значке.
            DoubleBuffered = true;
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            uia = new UiaProvider(this, ControlType.Image) { Hidden = delegate { return string.IsNullOrEmpty(AccessibleName); } };
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (Animate && Text == "◌" && spinTimer == null)
            {
                spinTimer = new Timer { Interval = 25 };
                spinTimer.Tick += delegate
                {
                    spinAngle = (spinAngle + 15f) % 360f;
                    Invalidate();
                };
                spinTimer.Start();
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (uia.Answer(ref m)) return;
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (spinTimer != null) { spinTimer.Stop(); spinTimer.Dispose(); spinTimer = null; }
            uia.Disconnect();
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && spinTimer != null) { spinTimer.Stop(); spinTimer.Dispose(); spinTimer = null; }
            base.Dispose(disposing);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var graphics = e.Graphics;
            graphics.Clear(BackColor);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;

            float size = Math.Min(Width, Height) * (Square ? 0.75f : 0.83f);
            float left = (Width - size) / 2;
            float top = (Height - size) / 2;

            using (var shape = new GraphicsPath())
            {
                var bounds = new RectangleF(left, top, size, size);
                if (Square) shape.AddRectangle(bounds);
                else shape.AddEllipse(bounds);

                if (Filled)
                    using (var fill = new SolidBrush(ForeColor)) graphics.FillPath(fill, shape);
                else
                    using (var outline = new Pen(ForeColor, size * 0.09f)) graphics.DrawPath(outline, shape);
            }

            using (var stroke = new Pen(Filled ? GlyphColor : ForeColor, size * 0.1f))
            {
                stroke.StartCap = stroke.EndCap = LineCap.Round;
                stroke.LineJoin = LineJoin.Round;
                float centerX = Width / 2f, centerY = Height / 2f;
                if (Text == "✓")
                    graphics.DrawLines(stroke, new[] {
                        new PointF(centerX - size * 0.25f, centerY),
                        new PointF(centerX - size * 0.08f, centerY + size * 0.17f),
                        new PointF(centerX + size * 0.25f, centerY - size * 0.19f)
                    });
                else if (Text == "×")
                {
                    float d = size * 0.18f;
                    graphics.DrawLine(stroke, centerX - d, centerY - d, centerX + d, centerY + d);
                    graphics.DrawLine(stroke, centerX + d, centerY - d, centerX - d, centerY + d);
                }
                else if (Text == "−")
                    graphics.DrawLine(stroke, centerX - size * 0.19f, centerY, centerX + size * 0.19f, centerY);
                else if (Text == "◌")
                    graphics.DrawArc(stroke, left + size / 3, top + size / 3, size / 3, size / 3, spinAngle, 250);
            }
        }
    }

    internal sealed class ToggleButton : Button
    {
        internal Color Accent;
        internal Color Indicator;
        internal Color Muted;
        internal bool On;
        internal float Zoom = 1f;
        private float progress = -1f;
        private float animFrom;
        private int animTick;
        private bool hovered;
        private Timer anim;
        private readonly UiaProvider uia;

        // Кнопка с состоянием: диктор видит кнопку с TogglePattern (и InvokePattern), имя говорит, что она переключает.
        internal ToggleButton()
        {
            DoubleBuffered = true;
            uia = new UiaProvider(this, ControlType.Button) { Click = delegate { PerformClick(); }, IsOn = delegate { return On; } };
        }

        internal void AnimateFrom(bool wasOn)
        {
            animFrom = wasOn ? 1f : 0f;
            progress = animFrom;
            animTick = 0;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (progress >= 0f && anim == null)
            {
                anim = new Timer { Interval = 16 };
                anim.Tick += delegate
                {
                    animTick++;
                    float t = Math.Min(1f, animTick / 9f);
                    float ease = 1f - (1f - t) * (1f - t) * (1f - t);
                    float target = On ? 1f : 0f;
                    progress = animFrom + (target - animFrom) * ease;
                    if (t >= 1f) { progress = -1f; anim.Stop(); anim.Dispose(); anim = null; }
                    Invalidate();
                };
                anim.Start();
            }
        }

        protected override void WndProc(ref Message m)
        {
            if (uia.Answer(ref m)) return;
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (anim != null) { anim.Stop(); anim.Dispose(); anim = null; }
            uia.Disconnect();
            base.OnHandleDestroyed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && anim != null) { anim.Stop(); anim.Dispose(); anim = null; }
            base.Dispose(disposing);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            float pos = progress >= 0f ? progress : (On ? 1f : 0f);
            // Дорожка и ползунок нарисованы в координатах 96 DPI и растягиваются на нужный масштаб.
            e.Graphics.ScaleTransform(Zoom, Zoom);
            using (var track = Shapes.Rounded(new Rectangle(1, 4, 47, 23), 22))
            {
                if (Enabled && pos > 0.01f)
                {
                    Color activeFill = hovered ? Shapes.Blend(Accent, ForeColor, 0.08f) : Accent;
                    Color fill = Color.FromArgb((int)Math.Round(255 * pos), activeFill);
                    using (var paint = new SolidBrush(fill)) e.Graphics.FillPath(paint, track);
                }
                if (!Enabled || pos < 0.99f)
                {
                    Color borderColor = Enabled && hovered ? Shapes.Blend(Muted, ForeColor, 0.35f) : Muted;
                    using (var border = new Pen(borderColor)) e.Graphics.DrawPath(border, track);
                }
                Color knobColor = Enabled ? Shapes.Blend(Muted, Indicator, pos) : Muted;
                float knobX = 6f + 23f * pos;
                using (var knob = new SolidBrush(knobColor))
                    e.Graphics.FillEllipse(knob, knobX, 8f, 15f, 15f);
            }
            e.Graphics.ResetTransform();
            TextRenderer.DrawText(e.Graphics, Text, Font, new Rectangle((int)Math.Round(57 * Zoom), 0, (int)Math.Round(52 * Zoom), Height),
                Enabled ? ForeColor : Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics, ClientRectangle);
        }
    }

    // Подпись. Decor — часть кнопки или значок: экранному диктору хватает имени самой кнопки.
    internal sealed class TextLabel : Label
    {
        internal bool Decor;
        private readonly UiaProvider uia;

        internal TextLabel()
        {
            uia = new UiaProvider(this, ControlType.Text) { Hidden = delegate { return Decor || Text.Trim().Length == 0; } };
        }

        protected override void WndProc(ref Message m)
        {
            if (uia.Answer(ref m)) return;
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            uia.Disconnect();
            base.OnHandleDestroyed(e);
        }
    }

    // Тонкая линия между блоками: только оформление, диктору не показывается.
    internal sealed class Separator : Panel
    {
        private readonly UiaProvider uia;

        internal Separator()
        {
            uia = new UiaProvider(this, ControlType.Separator) { Hidden = delegate { return true; } };
        }

        protected override void WndProc(ref Message m)
        {
            if (uia.Answer(ref m)) return;
            base.WndProc(ref m);
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            uia.Disconnect();
            base.OnHandleDestroyed(e);
        }
    }
}
