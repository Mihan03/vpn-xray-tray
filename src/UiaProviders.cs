using System;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using System.Windows.Automation.Provider;
using System.Windows.Forms;

namespace BssTray
{
    // Windows Forms 4.8 отдаёт UI Automation готовые провайдеры только у части элементов (ComboBox, Label, ToolStrip…),
    // а Button, TextBox и Panel остаются на старом MSAA. Клиент UI Automation в другом процессе (например, скрипт на
    // System.Windows.Automation) такой MSAA не использует и видит обычные безымянные «Pane» с текстом окна вместо AccessibleName,
    // без InvokePattern и без поля ввода. Поэтому у собственных элементов управления окна свой маленький провайдер:
    // тип элемента, имя из AccessibleName, нужные шаблоны (Invoke, Toggle, Value) или «скрыт» для декора.
    internal sealed class UiaProvider : IRawElementProviderSimple, IInvokeProvider, IToggleProvider, IValueProvider
    {
        private const int WmGetObject = 0x003D, UiaRootObjectId = -25;

        [DllImport("UIAutomationCore.dll")]
        private static extern IntPtr UiaReturnRawElementProvider(IntPtr window, IntPtr wParam, IntPtr lParam,
            [MarshalAs(UnmanagedType.Interface)] IRawElementProviderSimple provider);

        [DllImport("UIAutomationCore.dll")]
        private static extern int UiaHostProviderFromHwnd(IntPtr window, [MarshalAs(UnmanagedType.Interface)] out IRawElementProviderSimple provider);

        [DllImport("UIAutomationCore.dll")]
        private static extern int UiaDisconnectProvider([MarshalAs(UnmanagedType.Interface)] IRawElementProviderSimple provider);

        private readonly Control owner;
        private readonly ControlType type;
        private IntPtr window;

        // Скрытый элемент (декор: значки, разделители, части кнопки) не попадает в представление элементов управления.
        internal Func<bool> Hidden = delegate { return false; };
        // Какие шаблоны поддерживает элемент: Invoke, Toggle, Value.
        internal Action Click;
        internal Func<bool> IsOn;
        internal Func<string> GetValue;
        internal Action<string> Assign;
        internal Func<bool> ReadOnly = delegate { return false; };

        internal UiaProvider(Control owner, ControlType type)
        {
            this.owner = owner;
            this.type = type;
        }

        // Вызывается из WndProc элемента. true — сообщение обработано (результат уже в m.Result).
        internal bool Answer(ref Message m)
        {
            if (m.Msg != WmGetObject || m.LParam.ToInt64() != UiaRootObjectId) return false;
            window = m.HWnd;
            try
            {
                m.Result = UiaReturnRawElementProvider(m.HWnd, m.WParam, m.LParam, this);
                return true;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }

        internal void Disconnect()
        {
            if (window == IntPtr.Zero) return;
            window = IntPtr.Zero;
            try { UiaDisconnectProvider(this); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            catch (COMException) { }
        }

        // Клиент вызывает провайдер из своего потока: всё, что читает или меняет элемент управления, выполняется в потоке окна.
        private T OnWindowThread<T>(Func<T> read, T fallback)
        {
            try
            {
                if (owner.IsDisposed || !owner.IsHandleCreated) return fallback;
                if (!owner.InvokeRequired) return read();
                return (T)owner.Invoke(read);
            }
            catch (ObjectDisposedException) { return fallback; }
            catch (InvalidOperationException) { return fallback; }
        }

        private void Later(Action action)
        {
            // Нажатие может открыть окно сообщения и надолго задержать ответ, поэтому клиента не ждём.
            try { owner.BeginInvoke(action); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        public ProviderOptions ProviderOptions { get { return ProviderOptions.ServerSideProvider; } }

        public IRawElementProviderSimple HostRawElementProvider
        {
            get
            {
                if (window == IntPtr.Zero) return null;
                IRawElementProviderSimple host;
                try { return UiaHostProviderFromHwnd(window, out host) == 0 ? host : null; }
                catch (DllNotFoundException) { return null; }
                catch (EntryPointNotFoundException) { return null; }
            }
        }

        public object GetPatternProvider(int patternId)
        {
            if (patternId == InvokePatternIdentifiers.Pattern.Id && Click != null && type != ControlType.CheckBox) return this;
            if (patternId == TogglePatternIdentifiers.Pattern.Id && IsOn != null) return this;
            if (patternId == ValuePatternIdentifiers.Pattern.Id && GetValue != null) return this;
            return null;
        }

        public object GetPropertyValue(int propertyId)
        {
            if (propertyId == AutomationElementIdentifiers.ControlTypeProperty.Id) return type.Id;
            if (propertyId == AutomationElementIdentifiers.FrameworkIdProperty.Id) return "WinForm";
            bool hidden = OnWindowThread(Hidden, true);
            if (propertyId == AutomationElementIdentifiers.IsControlElementProperty.Id || propertyId == AutomationElementIdentifiers.IsContentElementProperty.Id)
                return !hidden;
            if (propertyId == AutomationElementIdentifiers.NameProperty.Id)
                return hidden ? "" : OnWindowThread(delegate { return string.IsNullOrEmpty(owner.AccessibleName) ? owner.Text : owner.AccessibleName; }, "");
            if (propertyId == AutomationElementIdentifiers.HelpTextProperty.Id)
                return OnWindowThread(delegate { return owner.AccessibleDescription ?? ""; }, "");
            if (propertyId == AutomationElementIdentifiers.IsEnabledProperty.Id)
                return OnWindowThread(delegate { return owner.Enabled; }, false);
            if (propertyId == AutomationElementIdentifiers.IsKeyboardFocusableProperty.Id)
                return !hidden && OnWindowThread(delegate { return owner.CanFocus; }, false);
            if (propertyId == AutomationElementIdentifiers.HasKeyboardFocusProperty.Id)
                return OnWindowThread(delegate { return owner.Focused; }, false);
            return null;
        }

        public void Invoke()
        {
            if (!OnWindowThread(delegate { return owner.Enabled; }, false)) throw new ElementNotEnabledException();
            Later(Click);
        }

        public ToggleState ToggleState
        {
            get { return OnWindowThread(IsOn, false) ? ToggleState.On : ToggleState.Off; }
        }

        public void Toggle()
        {
            if (!OnWindowThread(delegate { return owner.Enabled; }, false)) throw new ElementNotEnabledException();
            Later(Click);
        }

        public string Value { get { return OnWindowThread(GetValue, ""); } }

        public bool IsReadOnly { get { return OnWindowThread(ReadOnly, true); } }

        void IValueProvider.SetValue(string value)
        {
            if (Assign == null || IsReadOnly) throw new ElementNotEnabledException();
            OnWindowThread(delegate { Assign(value); return true; }, false);
        }
    }
}
