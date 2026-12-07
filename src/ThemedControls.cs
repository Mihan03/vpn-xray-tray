using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Forms;

namespace BssTray
{
    // Вызовы Windows, которых нет в WinForms: тёмный заголовок окна, DPI окна, тёмные полосы прокрутки.
    internal static class Native
    {
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDpiAwarenessContext();

        [DllImport("user32.dll")]
        private static extern bool AreDpiAwarenessContextsEqual(IntPtr first, IntPtr second);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr window, string appName, string idList);

        [DllImport("user32.dll")]
        private static extern bool GetComboBoxInfo(IntPtr combo, ref ComboInfo info);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool RedrawWindow(IntPtr window, IntPtr rect, IntPtr region, uint flags);

        internal static void FreezeRedraw(IntPtr handle, bool freeze)
        {
            if (handle == IntPtr.Zero) return;
            SendMessage(handle, 0x000B, freeze ? IntPtr.Zero : new IntPtr(1), IntPtr.Zero);
            if (!freeze)
                RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0100);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { internal int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ComboInfo
        {
            internal int Size;
            internal Rect Item, Button;
            internal int ButtonState;
            internal IntPtr Combo, Edit, List;
        }

        // Атрибут 20 — Windows 10 2004+ и Windows 11, 19 — ранние сборки Windows 10. Ошибки молча игнорируются.
        internal static void DarkTitleBar(IntPtr handle, bool dark)
        {
            if (handle == IntPtr.Zero) return;
            int value = dark ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(handle, 20, ref value, 4) != 0)
                    DwmSetWindowAttribute(handle, 19, ref value, 4);
                // Заголовок перерисовывается только после смены рамки.
                SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        internal static Rectangle ReadRect(IntPtr pointer)
        {
            var rect = (Rect)Marshal.PtrToStructure(pointer, typeof(Rect));
            return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        // 0, если Windows не умеет отвечать (до Windows 10 1607).
        internal static int WindowDpi(IntPtr handle)
        {
            try { return (int)GetDpiForWindow(handle); }
            catch (EntryPointNotFoundException) { return 0; }
            catch (DllNotFoundException) { return 0; }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(Point point, uint flags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

        // Эффективный DPI монитора, на котором находится точка (ближайшего к ней). 0, если Windows не умеет отвечать.
        internal static int MonitorDpiAt(Point point)
        {
            try
            {
                IntPtr monitor = MonitorFromPoint(point, 2); // MONITOR_DEFAULTTONEAREST
                uint x, y;
                if (monitor == IntPtr.Zero || GetDpiForMonitor(monitor, 0, out x, out y) != 0 || x < 96 || x > 960) return 0;
                return (int)x;
            }
            catch (EntryPointNotFoundException) { return 0; }
            catch (DllNotFoundException) { return 0; }
        }

        // true / false, либо null, если проверить нельзя.
        internal static bool? IsPerMonitorV2()
        {
            try
            {
                return AreDpiAwarenessContextsEqual(GetThreadDpiAwarenessContext(), new IntPtr(-4));
            }
            catch (EntryPointNotFoundException) { return null; }
            catch (DllNotFoundException) { return null; }
        }

        internal static void DarkScrollbars(IntPtr handle, bool dark)
        {
            if (handle == IntPtr.Zero) return;
            try { SetWindowTheme(handle, dark ? "DarkMode_Explorer" : "Explorer", null); }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
        }

        internal static void DarkComboList(ComboBox combo, bool dark)
        {
            try
            {
                var info = new ComboInfo { Size = Marshal.SizeOf(typeof(ComboInfo)) };
                if (GetComboBoxInfo(combo.Handle, ref info) && info.List != IntPtr.Zero)
                    DarkScrollbars(info.List, dark);
            }
            catch (EntryPointNotFoundException) { }
            catch (DllNotFoundException) { }
        }
    }

    // Выпадающий список в цветах темы: в тёмной теме системный список белый.
    internal sealed class ThemedCombo : ComboBox
    {
        internal Color Back, Fore, Border, Hover, Choice, ChoiceFore, Muted;
        internal Color Good, Warn, Bad;
        internal bool Dark;
        internal float Zoom = 1f;
        private bool hovered;
        private readonly UiaProvider uia;

        internal ThemedCombo()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            DrawMode = DrawMode.OwnerDrawFixed;
            DropDownStyle = ComboBoxStyle.DropDownList;
            FlatStyle = FlatStyle.Flat;
            uia = new UiaProvider(this, ControlType.ComboBox)
            {
                GetValue = delegate { return SelectedItem == null ? "" : GetItemText(SelectedItem); },
                Assign = delegate(string text)
                {
                    for (int i = 0; i < Items.Count; i++)
                        if (GetItemText(Items[i]) == text) { SelectedIndex = i; return; }
                    throw new ArgumentException("No such item");
                }
            };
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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.DarkComboList(this, Dark);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
        protected override void OnDropDownClosed(EventArgs e) { base.OnDropDownClosed(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            g.Clear(Parent == null ? Back : Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = Shapes.Rounded(bounds, Math.Max(2, (int)Math.Round(9 * Zoom))))
            using (var fill = new SolidBrush(Enabled && hovered ? Hover : Back))
            using (var pen = new Pen(Focused && ShowFocusCues ? Muted : Border))
            {
                g.FillPath(fill, shape);
                g.DrawPath(pen, shape);
            }
            int pad = (int)Math.Round(12 * Zoom);
            int arrowZone = (int)Math.Round(34 * Zoom);
            string text = SelectedItem == null ? "" : GetItemText(SelectedItem);
            var profile = SelectedItem as ProxyProfile;
            if (profile != null && profile.PingMs != 0)
            {
                int pingW = (int)Math.Round(66 * Zoom);
                int gap = (int)Math.Round(6 * Zoom);
                TextRenderer.DrawText(g, text, Font, new Rectangle(pad, 0, Math.Max(1, Width - pad - arrowZone - pingW - gap), Height),
                    Enabled ? Fore : Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, profile.PingLabel, Font, new Rectangle(Width - arrowZone - pingW, 0, pingW, Height),
                    Enabled ? PingColor(profile.PingMs, false) : Muted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            else
            {
                TextRenderer.DrawText(g, text, Font, new Rectangle(pad, 0, Width - pad - arrowZone, Height),
                    Enabled ? Fore : Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            Shapes.Chevron(g, Width, Height, Zoom, Enabled ? Fore : Muted);
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            using (var fill = new SolidBrush(selected ? Choice : Back))
                e.Graphics.FillRectangle(fill, e.Bounds);
            int pad = (int)Math.Round(10 * Zoom);
            var profile = Items[e.Index] as ProxyProfile;
            if (profile != null && profile.PingMs != 0)
            {
                int pingW = (int)Math.Round(66 * Zoom);
                int gap = (int)Math.Round(6 * Zoom);
                var nameRect = new Rectangle(e.Bounds.X + pad, e.Bounds.Y,
                    Math.Max(1, e.Bounds.Width - pad - pingW - gap - pad), e.Bounds.Height);
                var pingRect = new Rectangle(e.Bounds.Right - pingW - pad, e.Bounds.Y, pingW, e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, nameRect, selected ? ChoiceFore : Fore,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(e.Graphics, profile.PingLabel, Font, pingRect, PingColor(profile.PingMs, selected),
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            else
            {
                var text = new Rectangle(e.Bounds.X + pad, e.Bounds.Y,
                    e.Bounds.Width - (int)Math.Round(14 * Zoom), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, text, selected ? ChoiceFore : Fore,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private Color PingColor(int ms, bool selected)
        {
            if (selected) return ChoiceFore;
            if (ms < 0) return Bad;
            if (ms < 150) return Good;
            return ms < 400 ? Warn : Bad;
        }
    }

    // Поле ввода с подсказкой, цвет которой задаёт тема. EM_SETCUEBANNER цвет менять не позволяет.
    internal sealed class PlaceholderBox : TextBox
    {
        private const int WmPaint = 0x000F, WmPrint = 0x0317, WmPrintClient = 0x0318;
        internal string Placeholder = "";
        internal Color PlaceholderColor = SystemColors.GrayText;
        internal float Zoom = 1f;
        private readonly UiaProvider uia;

        internal PlaceholderBox()
        {
            uia = new UiaProvider(this, ControlType.Edit)
            {
                GetValue = delegate { return Text; },
                Assign = delegate(string text) { Text = text; },
                ReadOnly = delegate { return ReadOnly; }
            };
        }

        protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            uia.Disconnect();
            base.OnHandleDestroyed(e);
        }

        protected override void WndProc(ref Message m)
        {
            if (uia.Answer(ref m)) return;
            base.WndProc(ref m);
            // TextLength сам отправляет сообщения окну, поэтому проверяем его только для перерисовки.
            if (m.Msg != WmPaint && m.Msg != WmPrint && m.Msg != WmPrintClient) return;
            if (Placeholder.Length == 0 || TextLength != 0) return;
            if (m.Msg == WmPaint)
            {
                using (var g = CreateGraphics()) DrawPlaceholder(g);
            }
            else if ((m.Msg == WmPrint || m.Msg == WmPrintClient) && m.WParam != IntPtr.Zero)
            {
                using (var g = Graphics.FromHdc(m.WParam)) DrawPlaceholder(g);
            }
        }

        private void DrawPlaceholder(Graphics g)
        {
            int left = (int)Math.Round(1 * Zoom);
            var area = new Rectangle(left, 0, Math.Max(1, ClientSize.Width - left), Math.Max(1, ClientSize.Height));
            TextRenderer.DrawText(g, Placeholder, Font, area, PlaceholderColor, BackColor,
                TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    // Поле ввода в стиле выпадающего списка: скруглённая рамка цвета темы, отступ слева, акцентная рамка в фокусе.
    // Сам текст редактирует вложенное поле без рамки.
    internal sealed class InputField : Panel
    {
        internal readonly PlaceholderBox Box = new PlaceholderBox();
        internal Color Back, Border, Accent, Muted;
        internal float Zoom = 1f;
        internal int Hairline = 1;
        // Рамка вокруг поля ввода — только оформление: для экранного диктора существует вложенное поле (Edit).
        private readonly UiaProvider uia;

        internal InputField()
        {
            uia = new UiaProvider(this, ControlType.Pane) { Hidden = delegate { return true; } };
            DoubleBuffered = true;
            Box.BorderStyle = BorderStyle.None;
            Box.TextChanged += delegate { OnTextChanged(EventArgs.Empty); };
            Box.KeyDown += delegate(object sender, KeyEventArgs e) { OnKeyDown(e); };
            Box.Leave += delegate(object sender, EventArgs e) { OnLeave(e); };
            Box.GotFocus += delegate { Invalidate(); };
            Box.LostFocus += delegate { Invalidate(); };
            Controls.Add(Box);
        }

        public override string Text { get { return Box.Text; } set { Box.Text = value; } }
        internal new bool Focused { get { return Box.Focused; } }
        internal new bool Focus() { return Box.Focus(); }
        internal int SelectionStart { get { return Box.SelectionStart; } set { Box.SelectionStart = value; } }
        internal int TextLength { get { return Box.TextLength; } }

        // Вызывается после того, как заданы шрифт, масштаб и размер.
        internal void ArrangeBox()
        {
            int pad = (int)Math.Round(10 * Zoom);
            Box.BackColor = Back;
            Box.Left = pad;
            Box.Width = Math.Max(1, Width - 2 * pad);
            Box.Top = Math.Max(0, (Height - Box.Height) / 2);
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

        protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); ArrangeBox(); Invalidate(); }
        protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent == null ? Back : Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = Shapes.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Math.Max(2, (int)Math.Round(9 * Zoom))))
            using (var fill = new SolidBrush(Back))
            using (var pen = new Pen(!Enabled ? Muted : Box.Focused ? Accent : Border, Hairline))
            {
                g.FillPath(fill, shape);
                g.DrawPath(pen, shape);
            }
        }
    }

    // Цвета выпадающих меню в цветах темы.
    internal sealed class MenuColors : ProfessionalColorTable
    {
        private readonly Color back, hover, border;

        internal MenuColors(Color back, Color hover, Color border)
        {
            this.back = back; this.hover = hover; this.border = border;
            UseSystemColors = false;
        }

        public override Color ToolStripDropDownBackground { get { return back; } }
        public override Color ImageMarginGradientBegin { get { return back; } }
        public override Color ImageMarginGradientMiddle { get { return back; } }
        public override Color ImageMarginGradientEnd { get { return back; } }
        public override Color MenuBorder { get { return border; } }
        public override Color MenuItemBorder { get { return hover; } }
        public override Color MenuItemSelected { get { return hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return hover; } }
        public override Color MenuItemPressedGradientBegin { get { return hover; } }
        public override Color MenuItemPressedGradientMiddle { get { return hover; } }
        public override Color MenuItemPressedGradientEnd { get { return hover; } }
        public override Color CheckBackground { get { return hover; } }
        public override Color CheckSelectedBackground { get { return hover; } }
        public override Color CheckPressedBackground { get { return hover; } }
        public override Color SeparatorDark { get { return border; } }
        public override Color SeparatorLight { get { return back; } }
    }

    // Компактный чекбокс в цветах темы для закреплённой шапки выпадающего списка профилей.
    internal sealed class FilterCheck : Control
    {
        internal Color Accent, Fore, Border, CheckInk, Hover;
        internal float Zoom = 1f;
        internal bool Checked;
        private bool hovered;
        private readonly UiaProvider uia;

        internal FilterCheck()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            Cursor = Cursors.Hand;
            TabStop = true;
            uia = new UiaProvider(this, ControlType.CheckBox)
            {
                IsOn = delegate { return Checked; },
                Click = delegate { OnClick(EventArgs.Empty); }
            };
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

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (!Enabled) return;
            if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter)
            {
                OnClick(EventArgs.Empty);
                e.Handled = true;
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); if (Enabled) { hovered = true; Invalidate(); } }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
        protected override void OnClick(EventArgs e)
        {
            if (!Enabled) return;
            Checked = !Checked;
            Invalidate();
            base.OnClick(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent == null ? BackColor : Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int boxSize = Math.Max(12, (int)Math.Round(15 * Zoom));
            int boxX = (int)Math.Round(4 * Zoom);
            int boxY = (Height - boxSize) / 2;
            var boxRect = new Rectangle(boxX, boxY, boxSize, boxSize);
            Color fillCol = Enabled ? Accent : Color.FromArgb(115, Accent);
            using (var shape = Shapes.Rounded(boxRect, Math.Max(2, (int)Math.Round(4 * Zoom))))
            {
                if (Checked)
                    using (var fill = new SolidBrush(fillCol)) g.FillPath(fill, shape);
                else
                {
                    if (Enabled && hovered) using (var fill = new SolidBrush(Hover)) g.FillPath(fill, shape);
                    using (var pen = new Pen(Border, Math.Max(1f, Zoom))) g.DrawPath(pen, shape);
                }
            }
            if (Checked)
            {
                Color checkCol = Enabled ? CheckInk : Color.FromArgb(190, CheckInk);
                using (var pen = new Pen(checkCol, Math.Max(1.6f, 1.8f * Zoom)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                {
                    g.DrawLines(pen, new[] {
                        new PointF(boxX + boxSize * 0.22f, boxY + boxSize * 0.52f),
                        new PointF(boxX + boxSize * 0.43f, boxY + boxSize * 0.72f),
                        new PointF(boxX + boxSize * 0.78f, boxY + boxSize * 0.28f)
                    });
                }
            }
            int textX = boxX + boxSize + (int)Math.Round(7 * Zoom);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(textX, 0, Math.Max(1, Width - textX), Height),
                Fore, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
    }

    // Выпадающий выбор профиля v2rayN с закреплённой шапкой: поиск, «Только рабочие», «Частые» и переключатель сортировки.
    internal sealed class ProfilePicker : Control
    {
        private const string EmptyLabel = "Не выбран";
        private static readonly object NoMatchesSentinel = new object();
        private static readonly object NoUsageSentinel = new object();

        internal Color Back, PopupBack, Fore, Border, Hover, Choice, ChoiceFore, Muted;
        internal Color Good, Warn, Bad;
        internal Font SmallFont;
        internal bool Dark;
        internal float Zoom = 1f;
        internal int Hairline = 1;
        internal Func<bool> GetAliveOnly;
        internal Action<bool> SetAliveOnly;
        internal Func<bool> GetFrequentOnly;
        internal Action<bool> SetFrequentOnly;
        internal Func<ProfileSort> GetSortMode;
        internal Action<ProfileSort> SetSortMode;

        private readonly UiaProvider uia;
        private List<ProxyProfile> allProfiles = new List<ProxyProfile>();
        private ProxyProfile selected;
        private bool hovered;
        private int lastClosedTick;
        private ToolStripDropDown dropDown;
        private InputField searchField;
        private FilterCheck aliveCheck;
        private FilterCheck frequentCheck;
        private SmoothButton sortButton;
        private ListBox listBox;
        private int listHover = -1;

        internal event EventHandler SelectionChanged;

        internal ProfilePicker()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
            TabStop = true;
            Cursor = Cursors.Hand;
            uia = new UiaProvider(this, ControlType.ComboBox)
            {
                GetValue = delegate { return selected == null ? EmptyLabel : selected.ToString(); },
                Assign = delegate(string text)
                {
                    if (text == EmptyLabel) { SelectedProfile = null; return; }
                    var match = allProfiles.FirstOrDefault(x => x.ToString() == text);
                    if (match == null) throw new ArgumentException("No such item");
                    SelectedProfile = match;
                }
            };
        }

        internal ProxyProfile SelectedProfile
        {
            get { return selected; }
            set
            {
                string prevId = selected == null ? null : selected.Id;
                string nextId = value == null ? null : value.Id;
                selected = value;
                Invalidate();
                if (prevId != nextId && SelectionChanged != null)
                    SelectionChanged(this, EventArgs.Empty);
            }
        }

        internal bool IsDropDownOpen { get { return dropDown != null && dropDown.Visible; } }
        internal InputField DropDownSearch { get { return searchField; } }
        internal FilterCheck DropDownAlive { get { return aliveCheck; } }
        internal FilterCheck DropDownFrequent { get { return frequentCheck; } }
        internal SmoothButton DropDownSort { get { return sortButton; } }
        internal ListBox DropDownList { get { return listBox; } }

        internal void SetProfiles(List<ProxyProfile> profiles, string selectedId)
        {
            allProfiles = profiles == null ? new List<ProxyProfile>() : new List<ProxyProfile>(profiles);
            selected = string.IsNullOrEmpty(selectedId) ? null : allProfiles.FirstOrDefault(x => x.Id == selectedId);
            Invalidate();
            if (IsDropDownOpen) RefillList();
        }

        internal void CloseDropDown()
        {
            if (dropDown != null && dropDown.Visible) dropDown.Close();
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

        protected override void Dispose(bool disposing)
        {
            if (disposing && dropDown != null)
            {
                dropDown.Dispose();
                dropDown = null;
            }
            base.Dispose(disposing);
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hovered = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hovered = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override bool IsInputKey(Keys keyData)
        {
            return keyData == Keys.Down || keyData == Keys.Up || keyData == Keys.Enter || keyData == Keys.Space || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space || e.KeyCode == Keys.Down || e.KeyCode == Keys.F4)
            {
                OpenDropDown();
                e.Handled = true;
                e.SuppressKeyPress = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !Enabled) return;
            Focus();
            if (unchecked(Environment.TickCount - lastClosedTick) < 220) return;
            OpenDropDown();
        }

        private int S(int v) { return (int)Math.Round(v * Zoom); }

        internal void OpenDropDown()
        {
            if (IsDisposed || !Enabled) return;
            if (dropDown != null)
            {
                if (dropDown.Visible) { dropDown.Close(); return; }
                dropDown.Dispose();
                dropDown = null;
            }

            int headerH = S(76);
            int itemH = S(30);
            int visibleRows = Math.Min(9, Math.Max(4, allProfiles.Count + 1));
            int listH = visibleRows * itemH + S(4);
            int totalW = Width;
            int totalH = headerH + Hairline + listH + Hairline * 2;

            var panel = new Panel { Size = new Size(totalW, totalH), BackColor = PopupBack };
            panel.Paint += delegate(object s, PaintEventArgs pe)
            {
                using (var pen = new Pen(Border, Hairline))
                    pe.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
            };

            // Строка 1: поле поиска на всю ширину.
            searchField = new InputField
            {
                Bounds = new Rectangle(S(6), S(6), Math.Max(S(120), totalW - S(12)), S(30)),
                Back = Back, Border = Border, Accent = Choice, Muted = Muted,
                Zoom = Zoom, Hairline = Hairline, AccessibleName = "Поиск профиля"
            };
            searchField.Box.ForeColor = Fore;
            searchField.Box.Font = SmallFont ?? Font;
            searchField.Box.AccessibleName = "Поиск профиля";
            searchField.Box.Placeholder = "Поиск сервера…";
            searchField.Box.PlaceholderColor = Muted;
            searchField.Box.Zoom = Zoom;
            panel.Controls.Add(searchField);
            searchField.ArrangeBox();

            // Строка 2: «Только рабочие», «Использованные» и переключатель сортировки.
            int row2Y = S(42);
            int row2H = S(28);
            int aliveW = S(142);
            int freqW = S(154);
            int sortW = S(120);
            var tip = new ToolTip { AutoPopDelay = 7000, InitialDelay = 350 };
            aliveCheck = new FilterCheck
            {
                Bounds = new Rectangle(S(6), row2Y, aliveW, row2H),
                BackColor = PopupBack, Accent = Choice, Fore = Fore, Border = Border,
                CheckInk = ChoiceFore, Hover = Hover, Zoom = Zoom,
                Font = SmallFont ?? Font, Text = "Только рабочие",
                Checked = GetAliveOnly != null && GetAliveOnly()
            };
            tip.SetToolTip(aliveCheck, "Скрыть серверы, через которые не открылся YouTube");
            aliveCheck.Click += delegate
            {
                if (SetAliveOnly != null) SetAliveOnly(aliveCheck.Checked);
                RefillList();
                searchField.Focus();
            };
            panel.Controls.Add(aliveCheck);

            frequentCheck = new FilterCheck
            {
                Bounds = new Rectangle(S(152), row2Y, freqW, row2H),
                BackColor = PopupBack, Accent = Choice, Fore = Fore, Border = Border,
                CheckInk = ChoiceFore, Hover = Hover, Zoom = Zoom,
                Font = SmallFont ?? Font, Text = "Использованные",
                Checked = GetFrequentOnly != null && GetFrequentOnly()
            };
            tip.SetToolTip(frequentCheck, "Только серверы, на которых вы уже работали (от 1 мин)");
            frequentCheck.Click += delegate
            {
                if (SetFrequentOnly != null) SetFrequentOnly(frequentCheck.Checked);
                RefillList();
                searchField.Focus();
            };
            panel.Controls.Add(frequentCheck);

            ProfileSort currentSort = GetSortMode != null ? GetSortMode() : ProfileSort.Ping;
            sortButton = new SmoothButton
            {
                Bounds = new Rectangle(totalW - sortW - S(6), row2Y + S(1), sortW, S(26)),
                Text = SortTitle(currentSort), UseMnemonic = false, FlatStyle = FlatStyle.Flat,
                Font = SmallFont ?? Font, Cursor = Cursors.Hand, Zoom = Zoom, Hairline = Hairline,
                ForeColor = Fore, BackColor = Back, Outline = Border, Hover = Hover,
                AccessibleName = "Сортировка профилей"
            };
            tip.SetToolTip(sortButton, "Сменить сортировку: По пингу → Чаще всего (по времени работы) → По имени");
            sortButton.Click += delegate
            {
                ProfileSort cur = GetSortMode != null ? GetSortMode() : ProfileSort.Ping;
                ProfileSort next = cur == ProfileSort.Ping ? ProfileSort.Usage :
                    cur == ProfileSort.Usage ? ProfileSort.Name : ProfileSort.Ping;
                if (SetSortMode != null) SetSortMode(next);
                sortButton.Text = SortTitle(next);
                RefillList();
                searchField.Focus();
            };
            panel.Controls.Add(sortButton);
            panel.Disposed += delegate { tip.Dispose(); };

            panel.Controls.Add(new Panel { BackColor = Border, Bounds = new Rectangle(Hairline, headerH, totalW - Hairline * 2, Hairline) });

            listHover = -1;
            listBox = new ListBox
            {
                Bounds = new Rectangle(Hairline, headerH + Hairline, totalW - Hairline * 2, listH),
                BorderStyle = BorderStyle.None, IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = itemH, BackColor = PopupBack, ForeColor = Fore, Font = Font
            };
            listBox.HandleCreated += delegate { Native.DarkScrollbars(listBox.Handle, Dark); };
            listBox.DrawItem += DrawListItem;
            listBox.MouseMove += delegate(object s, MouseEventArgs me)
            {
                int idx = listBox.IndexFromPoint(me.Location);
                if (idx != listHover) { listHover = idx; listBox.Invalidate(); }
            };
            listBox.MouseLeave += delegate { if (listHover != -1) { listHover = -1; listBox.Invalidate(); } };
            listBox.MouseClick += delegate(object s, MouseEventArgs me)
            {
                int idx = listBox.IndexFromPoint(me.Location);
                if (idx >= 0) CommitIndex(idx);
            };
            listBox.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.KeyCode == Keys.Enter && listBox.SelectedIndex >= 0) { CommitIndex(listBox.SelectedIndex); ke.Handled = true; }
                else if (ke.KeyCode == Keys.Escape) { CloseDropDown(); ke.Handled = true; }
            };
            panel.Controls.Add(listBox);

            searchField.TextChanged += delegate { RefillList(); };
            searchField.KeyDown += delegate(object s, KeyEventArgs ke)
            {
                if (ke.KeyCode == Keys.Down) { MoveListSelection(1); ke.Handled = true; ke.SuppressKeyPress = true; }
                else if (ke.KeyCode == Keys.Up) { MoveListSelection(-1); ke.Handled = true; ke.SuppressKeyPress = true; }
                else if (ke.KeyCode == Keys.Enter)
                {
                    int idx = listBox.SelectedIndex >= 0 ? listBox.SelectedIndex : 0;
                    if (idx < listBox.Items.Count) CommitIndex(idx);
                    ke.Handled = true; ke.SuppressKeyPress = true;
                }
                else if (ke.KeyCode == Keys.Escape) { CloseDropDown(); ke.Handled = true; ke.SuppressKeyPress = true; }
            };

            RefillList();

            var host = new ToolStripControlHost(panel)
            {
                AutoSize = false, Size = panel.Size, Padding = Padding.Empty, Margin = Padding.Empty
            };
            dropDown = new ToolStripDropDown
            {
                AutoClose = true, Padding = Padding.Empty, Margin = Padding.Empty, DropShadowEnabled = true
            };
            dropDown.Items.Add(host);
            dropDown.Opened += delegate { searchField.Focus(); };
            dropDown.Closed += delegate
            {
                lastClosedTick = Environment.TickCount;
                Invalidate();
            };

            // Если снизу не хватает места на экране, открываем вверх.
            Point below = PointToScreen(new Point(0, Height + S(2)));
            Rectangle work = Screen.FromControl(this).WorkingArea;
            if (below.Y + totalH > work.Bottom && below.Y - Height - totalH - S(4) >= work.Top)
                dropDown.Show(PointToScreen(new Point(0, -totalH - S(2))));
            else
                dropDown.Show(below);
        }

        private static string SortTitle(ProfileSort mode)
        {
            return mode == ProfileSort.Usage ? "↕ Чаще всего" : mode == ProfileSort.Name ? "↕ По имени" : "↕ По пингу";
        }

        private static bool IsSentinel(object item)
        {
            return item == NoMatchesSentinel || item == NoUsageSentinel;
        }

        private void RefillList()
        {
            if (listBox == null || listBox.IsDisposed) return;
            string query = searchField == null ? "" : searchField.Text;
            bool aliveOnly = aliveCheck != null && aliveCheck.Checked;
            bool frequentOnly = frequentCheck != null && frequentCheck.Checked;
            ProfileSort mode = GetSortMode != null ? GetSortMode() : ProfileSort.Ping;
            var filtered = ProxyProfile.Filter(allProfiles, query, aliveOnly, frequentOnly, mode);

            listBox.BeginUpdate();
            try
            {
                listBox.Items.Clear();
                if (string.IsNullOrWhiteSpace(query) && !frequentOnly)
                    listBox.Items.Add(EmptyLabel);
                foreach (var p in filtered)
                    listBox.Items.Add(p);
                if (listBox.Items.Count == 0)
                    listBox.Items.Add(frequentOnly && !allProfiles.Any(x => x.IsFrequent) ? NoUsageSentinel : NoMatchesSentinel);

                int targetIdx = -1;
                if (selected != null)
                {
                    for (int i = 0; i < listBox.Items.Count; i++)
                    {
                        var p = listBox.Items[i] as ProxyProfile;
                        if (p != null && p.Id == selected.Id) { targetIdx = i; break; }
                    }
                }
                if (targetIdx < 0 && listBox.Items.Count > 0 && !IsSentinel(listBox.Items[0]))
                    targetIdx = 0;
                listBox.SelectedIndex = targetIdx;
            }
            finally { listBox.EndUpdate(); }
            listHover = -1;
        }

        private void MoveListSelection(int delta)
        {
            if (listBox == null || listBox.Items.Count == 0) return;
            if (listBox.Items.Count == 1 && IsSentinel(listBox.Items[0])) return;
            int next = listBox.SelectedIndex < 0 ? 0 : Math.Max(0, Math.Min(listBox.Items.Count - 1, listBox.SelectedIndex + delta));
            listBox.SelectedIndex = next;
        }

        private void CommitIndex(int index)
        {
            if (listBox == null || index < 0 || index >= listBox.Items.Count) return;
            object item = listBox.Items[index];
            if (IsSentinel(item)) return;
            SelectedProfile = item as ProxyProfile;
            CloseDropDown();
        }

        private void DrawListItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || listBox == null || e.Index >= listBox.Items.Count) return;
            object item = listBox.Items[e.Index];
            bool isSelected = (e.State & DrawItemState.Selected) != 0 && !IsSentinel(item);
            bool isHovered = e.Index == listHover && !IsSentinel(item);
            Color bg = isSelected ? Choice : isHovered ? Hover : PopupBack;
            using (var fill = new SolidBrush(bg))
                e.Graphics.FillRectangle(fill, e.Bounds);

            int pad = (int)Math.Round(10 * Zoom);
            if (IsSentinel(item))
            {
                string msg = item == NoUsageSentinel
                    ? "Пока пусто — серверы попадут сюда после 1 мин работы"
                    : "Ничего не найдено";
                TextRenderer.DrawText(e.Graphics, msg, SmallFont ?? Font,
                    new Rectangle(e.Bounds.X + pad, e.Bounds.Y, Math.Max(1, e.Bounds.Width - pad * 2), e.Bounds.Height),
                    Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                return;
            }

            var profile = item as ProxyProfile;
            Color textColor = isSelected ? ChoiceFore : Fore;
            bool showUsage = profile != null && profile.IsFrequent &&
                ((frequentCheck != null && frequentCheck.Checked) || (GetSortMode != null && GetSortMode() == ProfileSort.Usage));
            bool showPing = profile != null && profile.PingMs != 0;
            bool showSub = profile != null && !string.IsNullOrEmpty(profile.SubName);

            if (showPing || showUsage || showSub)
            {
                int rightEdge = e.Bounds.Right - pad;
                int gap = (int)Math.Round(6 * Zoom);
                if (showPing)
                {
                    int pingW = (int)Math.Round(58 * Zoom);
                    var pingRect = new Rectangle(rightEdge - pingW, e.Bounds.Y, pingW, e.Bounds.Height);
                    TextRenderer.DrawText(e.Graphics, profile.PingLabel, Font, pingRect, PingColor(profile.PingMs, isSelected),
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    rightEdge -= pingW + gap;
                }
                if (showUsage)
                {
                    int useW = (int)Math.Round(46 * Zoom);
                    var useRect = new Rectangle(rightEdge - useW, e.Bounds.Y, useW, e.Bounds.Height);
                    TextRenderer.DrawText(e.Graphics, profile.UsageLabel, SmallFont ?? Font, useRect,
                        isSelected ? ChoiceFore : Muted,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    rightEdge -= useW + gap;
                }
                if (showSub)
                {
                    int subW = (int)Math.Round(84 * Zoom);
                    var subRect = new Rectangle(rightEdge - subW, e.Bounds.Y, subW, e.Bounds.Height);
                    TextRenderer.DrawText(e.Graphics, profile.SubName, SmallFont ?? Font, subRect,
                        isSelected ? ChoiceFore : Muted,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                    rightEdge -= subW + gap;
                }
                var nameRect = new Rectangle(e.Bounds.X + pad, e.Bounds.Y, Math.Max(1, rightEdge - e.Bounds.X - pad), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, profile.ToString(), Font, nameRect, textColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            else
            {
                string label = profile == null ? Convert.ToString(item) : profile.ToString();
                TextRenderer.DrawText(e.Graphics, label, Font,
                    new Rectangle(e.Bounds.X + pad, e.Bounds.Y, Math.Max(1, e.Bounds.Width - pad * 2), e.Bounds.Height),
                    textColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var bounds = new Rectangle(0, 0, Width - 1, Height - 1);
            g.Clear(Parent == null ? Back : Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var shape = Shapes.Rounded(bounds, Math.Max(2, (int)Math.Round(9 * Zoom))))
            using (var fill = new SolidBrush(Enabled && (hovered || IsDropDownOpen) ? Hover : Back))
            using (var pen = new Pen(IsDropDownOpen ? Choice : (Focused && ShowFocusCues ? Muted : Border), Hairline))
            {
                g.FillPath(fill, shape);
                g.DrawPath(pen, shape);
            }
            int pad = (int)Math.Round(12 * Zoom);
            int arrowZone = (int)Math.Round(34 * Zoom);
            string text = selected == null ? EmptyLabel : selected.ToString();
            if (selected != null && selected.PingMs != 0)
            {
                int pingW = (int)Math.Round(66 * Zoom);
                int gap = (int)Math.Round(6 * Zoom);
                TextRenderer.DrawText(g, text, Font, new Rectangle(pad, 0, Math.Max(1, Width - pad - arrowZone - pingW - gap), Height),
                    Enabled ? Fore : Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, selected.PingLabel, Font, new Rectangle(Width - arrowZone - pingW, 0, pingW, Height),
                    Enabled ? PingColor(selected.PingMs, false) : Muted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            else
            {
                TextRenderer.DrawText(g, text, Font, new Rectangle(pad, 0, Math.Max(1, Width - pad - arrowZone), Height),
                    Enabled ? Fore : Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            Shapes.Chevron(g, Width, Height, Zoom, Enabled ? Fore : Muted);
        }

        private Color PingColor(int ms, bool isSelected)
        {
            if (isSelected) return ChoiceFore;
            if (ms < 0) return Bad;
            if (ms < 150) return Good;
            return ms < 400 ? Warn : Bad;
        }
    }

    // Тонкая декоративная полоса расхода трафика подписки (скрыта от диктора).
    internal sealed class TrafficBar : Control
    {
        internal Color TrackColor;
        internal Color FillColor;
        internal float Ratio;
        private readonly UiaProvider uia;

        internal TrafficBar()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            uia = new UiaProvider(this, ControlType.ProgressBar) { Hidden = delegate { return true; } };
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

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent == null ? BackColor : Parent.BackColor);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int h = Math.Max(2, Height);
            using (var track = Shapes.Rounded(new Rectangle(0, 0, Math.Max(2, Width - 1), Math.Max(2, h - 1)), h))
            using (var tb = new SolidBrush(TrackColor))
                g.FillPath(tb, track);
            float clamped = Math.Max(0f, Math.Min(1f, Ratio));
            int fw = (int)Math.Round((Width - 1) * clamped);
            if (fw >= 2)
            {
                using (var fill = Shapes.Rounded(new Rectangle(0, 0, Math.Max(h, fw), Math.Max(2, h - 1)), h))
                using (var fb = new SolidBrush(FillColor))
                    g.FillPath(fb, fill);
            }
        }
    }
}
