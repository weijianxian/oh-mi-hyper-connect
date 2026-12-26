using System.Runtime.InteropServices;

namespace OhMyHyperConnect.Shell;

/// <summary>随主窗口注册组合键。仅响应 Windows 投递给本窗口的 WM_HOTKEY。</summary>
internal sealed class ExplorerHotkey : IDisposable
{
    private const int FirstId = 0x4D40;
    private const uint HotkeyMessage = 0x0312;
    private const uint ControlAlt = 0x0003, Shift = 0x0004, NoRepeat = 0x4000;
    private const nuint SubclassId = 0x4D43;
    private static readonly (string Text, uint Modifiers, uint Key)[] Keys =
    [
        ("关闭", 0, 0),
        ("Ctrl+Alt+M", ControlAlt, 'M'),
        ("Ctrl+Alt+H", ControlAlt, 'H'),
        ("Ctrl+Alt+Shift+M", ControlAlt | Shift, 'M')
    ];
    private static readonly string Preference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OhMyHyperConnect", "ExplorerHotkey.txt");

    private readonly nint _window;
    private readonly Action<nint> _pressed;
    private readonly SubclassProc _callback;
    private bool _attached;

    internal static IReadOnlyList<string> Choices { get; } = Array.AsReadOnly(Keys.Select(key => key.Text).ToArray());
    internal int Current { get; private set; }

    internal ExplorerHotkey(nint window, Action<nint> pressed)
    {
        _window = window;
        _pressed = pressed;
        _callback = WindowProc;
    }

    internal static int Load()
    {
        var file = new FileInfo(Preference);
        if (!file.Exists || file.Length > 64) return 0;
        var saved = File.ReadAllText(file.FullName).Trim();
        return Math.Max(0, Array.FindIndex(Keys, key => key.Text == saved));
    }

    internal static void Save(int choice)
    {
        if (choice == 0)
        {
            if (File.Exists(Preference)) File.Delete(Preference);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Preference)!);
        var temporary = Preference + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, Keys[choice].Text);
            File.Move(temporary, Preference, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal bool TrySet(int choice)
    {
        if (choice == Current) return true;
        if (choice > 0)
        {
            if (!_attached) _attached = SetWindowSubclass(_window, _callback, SubclassId, 0);
            var key = Keys[choice];
            if (!_attached || !RegisterHotKey(_window, FirstId + choice, NoRepeat | key.Modifiers, key.Key))
                return false;
        }
        // 先占用新按键。发生冲突时，原快捷键仍可用。
        if (Current > 0 && !UnregisterHotKey(_window, FirstId + Current))
        {
            if (choice > 0) UnregisterHotKey(_window, FirstId + choice);
            return false;
        }
        Current = choice;
        return true;
    }

    private nint WindowProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data)
    {
        if (message != HotkeyMessage || Current == 0 || wParam != (nuint)(FirstId + Current))
            return DefSubclassProc(window, message, wParam, lParam);
        var foreground = ExplorerSelection.GetForegroundWindow();
        if (foreground != 0 && foreground != _window) _pressed(foreground);
        return 0;
    }

    public void Dispose()
    {
        if (Current > 0) UnregisterHotKey(_window, FirstId + Current);
        Current = 0;
        if (_attached) RemoveWindowSubclass(_window, _callback, SubclassId);
        _attached = false;
    }

    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nint data);

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nint data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
}
