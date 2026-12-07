using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Automation;

namespace BssTray
{
    // Проверка доступности (экранные дикторы, UI Automation) на настоящем окне. Клиент UI Automation работает не в потоке окна:
    // окно за это время обрабатывает сообщения (см. TrayWindow.InspectLive). Дерево читается дважды: клиентом внутри процесса
    // (фоновый поток) и клиентом в другом процессе (Windows PowerShell, только System.Windows.Automation, как у обычного скрипта).
    internal static partial class Diagnostics
    {
        private static readonly string[] AccessPages = { "home-readme", "blocks", "apps", "vpn", "newvpn", "raysettings", "addsub" };

        private sealed class AccessNode
        {
            internal int Depth;
            internal string Type, Name, Class;
            internal HashSet<string> Patterns = new HashSet<string>(StringComparer.Ordinal);
            internal bool Leaf;
            internal AutomationElement Element;

            public override string ToString()
            {
                return new string(' ', Depth * 2) + Type + " \"" + Name + "\" [" + Class.Replace("WindowsForms10.", "WF.") + "]" +
                    (Patterns.Count == 0 ? "" : " {" + string.Join(",", Patterns.OrderBy(x => x, StringComparer.Ordinal).ToArray()) + "}");
            }
        }

        private static void CheckAccessibility(string path)
        {
            foreach (string pageId in AccessPages)
            {
                var problems = TrayWindow.InspectLive(new SettingsStore(Path.Combine(path, "access-" + pageId)), pageId,
                    delegate(IntPtr handle)
                    {
                        var found = new List<string>();
                        found.AddRange(AccessProblems("in process", ReadInProcess(handle), pageId));
                        found.AddRange(AccessProblems("other process", ReadOtherProcess(handle), pageId));
                        return found;
                    });
                Need(problems.Count == 0, "accessibility (" + pageId + "):" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", problems.ToArray()));
                string order;
                var tabs = TrayWindow.TabOrderProblems(new SettingsStore(Path.Combine(path, "tab-" + pageId)), pageId, out order);
                Need(tabs.Count == 0, "tab order (" + pageId + "): " + string.Join("; ", tabs.ToArray()) + " | order: " + order);
            }
            string minimize = TrayWindow.CheckMinimizeToTray(new SettingsStore(Path.Combine(path, "minimize")));
            Need(minimize == null, "minimize to tray: " + minimize);
        }

        private static string PatternName(AutomationPattern pattern)
        {
            return pattern.ProgrammaticName.Replace("PatternIdentifiers.Pattern", "");
        }

        // Клиент внутри процесса: вызывается из фонового потока (не из потока окна).
        private static List<AccessNode> ReadInProcess(IntPtr handle)
        {
            var nodes = new List<AccessNode>();
            var walker = TreeWalker.ControlViewWalker;
            Action<AutomationElement, int> walk = null;
            walk = delegate(AutomationElement parent, int depth)
            {
                for (var child = walker.GetFirstChild(parent); child != null; child = walker.GetNextSibling(child))
                {
                    var node = new AccessNode
                    {
                        Depth = depth, Element = child, Type = child.Current.ControlType.ProgrammaticName.Replace("ControlType.", ""),
                        Name = child.Current.Name ?? "", Class = child.Current.ClassName ?? ""
                    };
                    foreach (var pattern in child.GetSupportedPatterns()) node.Patterns.Add(PatternName(pattern));
                    nodes.Add(node);
                    walk(child, depth + 1);
                }
            };
            walk(AutomationElement.FromHandle(handle), 0);
            MarkLeaves(nodes);
            return nodes;
        }

        private static void MarkLeaves(List<AccessNode> nodes)
        {
            for (int i = 0; i < nodes.Count; i++)
                nodes[i].Leaf = i + 1 >= nodes.Count || nodes[i + 1].Depth <= nodes[i].Depth;
        }

        private const string OtherProcessScript = @"
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$walker = [Windows.Automation.TreeWalker]::ControlViewWalker
function Walk($parent, $depth) {
    for ($child = $walker.GetFirstChild($parent); $child -ne $null; $child = $walker.GetNextSibling($child)) {
        $patterns = @()
        foreach ($pattern in $child.GetSupportedPatterns()) { $patterns += $pattern.ProgrammaticName.Replace('PatternIdentifiers.Pattern', '') }
        $fields = @($depth, $child.Current.ControlType.ProgrammaticName.Replace('ControlType.', ''), $child.Current.Name, $child.Current.ClassName, ($patterns -join ','))
        [Console]::Out.WriteLine(($fields -join [string][char]9))
        Walk $child ($depth + 1)
    }
}
Walk ([Windows.Automation.AutomationElement]::FromHandle([IntPtr][int64]$env:BSS_TEST_HWND)) 0
";

        // Клиент в другом процессе: скрипт Windows PowerShell печатает дерево построчно, строки разбираются здесь.
        // Сборка приложения в тот процесс не загружается: иначе вместе с ней подгружаются клиентские прокси
        // (UIAutomationClientsideProviders), и дерево выглядит лучше, чем у обычного клиента.
        private static List<AccessNode> ReadOtherProcess(IntPtr handle)
        {
            string powershell = Path.Combine(Environment.GetEnvironmentVariable("WINDIR") ?? @"C:\Windows", @"System32\WindowsPowerShell\v1.0\powershell.exe");
            string scriptFile = Path.Combine(Path.GetTempPath(), "BssTray-Access-" + Guid.NewGuid().ToString("N") + ".ps1");
            File.WriteAllText(scriptFile, OtherProcessScript, new UTF8Encoding(true));
            try
            {
                var start = new ProcessStartInfo(powershell, "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + scriptFile + "\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                start.EnvironmentVariables["BSS_TEST_HWND"] = handle.ToInt64().ToString(CultureInfo.InvariantCulture);
                string output, error;
                using (var process = Process.Start(start))
                {
                    var outputTask = process.StandardOutput.ReadToEndAsync();
                    var errorTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(90000))
                    {
                        process.Kill();
                        throw new TestFailure("the UI Automation client in another process did not finish in 90 s");
                    }
                    output = outputTask.Result;
                    error = errorTask.Result;
                    if (process.ExitCode != 0) throw new TestFailure("the UI Automation client in another process failed: " + error);
                }
                var nodes = new List<AccessNode>();
                foreach (string line in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] f = line.Split('\t');
                    if (f.Length < 5) continue;
                    var node = new AccessNode { Depth = int.Parse(f[0], CultureInfo.InvariantCulture), Type = f[1], Name = f[2], Class = f[3] };
                    foreach (string pattern in f[4].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)) node.Patterns.Add(pattern);
                    nodes.Add(node);
                }
                Need(nodes.Count > 10, "the UI Automation client in another process saw only " + nodes.Count + " elements: " + error);
                MarkLeaves(nodes);
                return nodes;
            }
            finally
            {
                try { File.Delete(scriptFile); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static bool Letters(string text)
        {
            return text.Any(char.IsLetterOrDigit);
        }

        private static bool Actionable(AccessNode node)
        {
            return node.Type == "Button" || node.Type == "CheckBox" || node.Type == "Edit" || node.Type == "ComboBox";
        }

        // Правила для всех страниц. Для каждой страницы дополнительно проверяются конкретные элементы.
        private static List<string> AccessProblems(string who, List<AccessNode> nodes, string pageId)
        {
            var problems = new List<string>();
            Func<string, AccessNode> find = name => nodes.FirstOrDefault(x => x.Name == name && Actionable(x));
            Action<string> needButton = delegate(string name)
            {
                var node = find(name);
                if (node == null) problems.Add("no Button named «" + name + "»");
                else if (node.Type != "Button") problems.Add("«" + name + "» is " + node.Type + ", not a Button");
                else if (!node.Patterns.Contains("Invoke")) problems.Add("«" + name + "» has no InvokePattern: " + node.ToString().Trim());
            };
            Action<string> needEdit = delegate(string name)
            {
                var node = find(name);
                if (node == null) problems.Add("no Edit named «" + name + "»");
                else if (node.Type != "Edit") problems.Add("«" + name + "» is " + node.Type + ", not an Edit");
                else if (!node.Patterns.Contains("Value")) problems.Add("«" + name + "» has no ValuePattern: " + node.ToString().Trim());
            };
            Action<string> needCombo = delegate(string name)
            {
                var node = find(name);
                if (node == null) problems.Add("no ComboBox named «" + name + "»");
                else if (node.Type != "ComboBox") problems.Add("«" + name + "» is " + node.Type + ", not a ComboBox");
            };
            Action<string, string> needToggle = delegate(string prefix, string expectedState)
            {
                var node = nodes.FirstOrDefault(x => x.Name.StartsWith(prefix + ":", StringComparison.Ordinal) && Actionable(x));
                if (node == null) { problems.Add("no toggle named «" + prefix + ": …»"); return; }
                if (node.Type != "CheckBox" && node.Type != "Button") problems.Add("toggle «" + node.Name + "» is " + node.Type);
                if (!node.Patterns.Contains("Toggle")) problems.Add("toggle «" + node.Name + "» has no TogglePattern: " + node.ToString().Trim());
                if (!node.Patterns.Contains("Invoke") && node.Type == "Button") problems.Add("toggle «" + node.Name + "» has no InvokePattern: " + node.ToString().Trim());
                if (!node.Name.Contains(expectedState)) problems.Add("toggle «" + node.Name + "» does not say «" + expectedState + "»");
                if (who == "in process" && node.Element != null && node.Patterns.Contains("Toggle"))
                {
                    var state = ((TogglePattern)node.Element.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState;
                    if (state != ToggleState.On) problems.Add("toggle «" + node.Name + "» should be On in this fixture, it is " + state);
                }
            };

            if (pageId == "home-readme")
            {
                foreach (string name in new[] { "Проверить сейчас", "Тёмная тема", "Сайты через прокси…",
                    "Настройки Windows VPN", "Подписки и серверы", "Обновить подписки",
                    "Выбрать профиль Windows VPN", "Выбрать сервер Xray" })
                    needButton(name);
                needToggle("Windows VPN", "включён");
                needToggle("Прокси Xray", "включён");
            }
            else if (pageId == "blocks")
            {
                foreach (string name in new[] { "Назад", "Вкладка Сайты", "Вкладка Приложения", "Обновить список РФ",
                    "Добавить сайт", "Удалить сайт notion.so", "Удалить сайт figma.com" })
                    needButton(name);
                needEdit("Адрес сайта");
                var edit = find("Адрес сайта");
                if (who == "in process" && edit != null && edit.Element != null && edit.Patterns.Contains("Value"))
                {
                    var value = (ValuePattern)edit.Element.GetCurrentPattern(ValuePattern.Pattern);
                    value.SetValue("example.org");
                    if (value.Current.Value != "example.org") problems.Add("Edit «Адрес сайта» did not take the value: «" + value.Current.Value + "»");
                }
            }
            else if (pageId == "apps")
            {
                foreach (string name in new[] { "Назад", "Вкладка Сайты", "Вкладка Приложения",
                    "Скопировать адрес прокси" })
                    needButton(name);
                needToggle("Прокси для приложений Windows", "включён");
            }
            else if (pageId == "vpn")
            {
                foreach (string name in new[] { "Назад", "Выбрать work-vpn", "Удалить work-vpn", "Добавить подключение", "Сохранить адрес проверки VPN" })
                    needButton(name);
                needEdit("Адрес для проверки VPN");
            }
            else if (pageId == "newvpn")
            {
                needButton("Сохранить");
                needButton("Отмена");
                needEdit("Имя подключения");
                needEdit("Имя или адрес сервера");
                needCombo("Тип VPN");
                needCombo("Способ входа");
            }
            else if (pageId == "raysettings")
            {
                foreach (string name in new[] { "Назад", "Обновить все подписки", "Добавить подписку", "Вставить ссылку из буфера",
                    "Импорт из v2rayN", "Проверить пинг серверов", "Настроить ядро Xray и порт", "Применить выбранный сервер", "Вернуться на главный экран" })
                    needButton(name);
                needCombo("Активный сервер");
            }
            else if (pageId == "addsub")
            {
                foreach (string name in new[] { "Назад", "Сохранить и загрузить подписку", "Отмена" })
                    needButton(name);
                needEdit("Ссылка на подписку или сервер");
                needEdit("Название подписки");
            }

            // Общие правила: каждый управляемый элемент назван, имена не повторяются, тип отвечает действию,
            // безымянных пустых листьев и «голых» значков в дереве нет (декор скрыт или назван).
            foreach (var group in nodes.Where(Actionable).GroupBy(x => x.Type + "\n" + x.Name).Where(g => g.Count() > 1))
                problems.Add("the same name on " + group.Count() + " controls (a screen reader cannot tell them apart): " + group.First().ToString().Trim());
            foreach (var node in nodes)
            {
                if (Actionable(node) && node.Name.Trim().Length == 0) problems.Add("unnamed " + node.ToString().Trim());
                else if (Actionable(node) && !Letters(node.Name)) problems.Add("name has no words: " + node.ToString().Trim());
                if (node.Patterns.Contains("Invoke") && node.Type != "Button") problems.Add("invokable but not a Button: " + node.ToString().Trim());
                if (node.Type == "Edit" && !node.Patterns.Contains("Value")) problems.Add("Edit without ValuePattern: " + node.ToString().Trim());
                if (!Actionable(node) && node.Name.Trim().Length != 0 && !Letters(node.Name)) problems.Add("glyph-only element in the tree: " + node.ToString().Trim());
                if (!Actionable(node) && node.Name.Trim().Length == 0 && node.Type == "Pane" && node.Leaf)
                    problems.Add("nameless leaf pane (decoration must be hidden or named): " + node.ToString().Trim());
            }
            if (problems.Count != 0)
                problems.Add("tree:" + Environment.NewLine + string.Join(Environment.NewLine, nodes.Select(x => "    " + x.ToString()).ToArray()));
            return problems.Select(x => who + ": " + x).ToList();
        }
    }
}
