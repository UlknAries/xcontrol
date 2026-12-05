using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using XControl.Core;

namespace XControl.App;

/// <summary>Process-wide services. The engine lives here, not in the window, so it keeps running while the UI is hidden.</summary>
public static class Services
{
    public static ProfileStore Store = null!;
    public static AppSettings Settings = null!;
    public static ControllerEngine Engine = null!;
    public static InputHook Hook = null!;
    public static ForegroundMonitor Monitor = null!;

    public static void SaveSettings() => Store.SaveSettings(Settings);

    public static void ApplyRuntimeSettings()
    {
        Log.SetLevel(Settings.LogLevel);
        Engine.SetUpdateRate(Settings.UpdateRateHz);
        Monitor.Configure(Settings.BrowserProcesses, Settings.OnlyWhenBrowserFocused);
        Hook.SetHotkey(Settings.ToggleHotkey);
        SetRunAtStartup(Settings.RunAtStartup);
    }

    public static void SetRunAtStartup(bool on)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (key == null) return;
            if (on) key.SetValue("XControl", $"\"{Environment.ProcessPath}\" --minimized");
            else key.DeleteValue("XControl", false);
        }
        catch (Exception ex) { Log.Warn("Could not update startup entry: " + ex.Message); }
    }

    public static bool IsDriverInstalled() =>
        Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\ViGEmBus") != null;
}

public partial class App : Application
{
    Mutex? _single;

    internal static void UpdateThemeResources()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        var dark = key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        var palette = new Dictionary<string, string>
        {
            ["PageBackground"] = dark ? "#202020" : "#F3F3F3",
            ["CardBackground"] = dark ? "#2B2B2B" : "#FCFCFC",
            ["CardBorder"] = dark ? "#3B3B3B" : "#E2E2E2",
            ["PrimaryText"] = dark ? "#F5F5F5" : "#1A1A1A",
            ["SecondaryText"] = dark ? "#BDBDBD" : "#626262",
            ["NavigationHover"] = dark ? "#303030" : "#E9E9E9",
            ["AccentBrush"] = dark ? "#60CDFF" : "#0067C0",
            ["AccentSoft"] = dark ? "#203C4A" : "#E7F1FB",
        };
        foreach (var (name, color) in palette)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            Current.Resources[name] = brush;
        }
        if (SystemParameters.HighContrast)
        {
            Current.Resources["PageBackground"] = SystemColors.WindowBrush;
            Current.Resources["CardBackground"] = SystemColors.WindowBrush;
            Current.Resources["CardBorder"] = SystemColors.WindowTextBrush;
            Current.Resources["PrimaryText"] = SystemColors.WindowTextBrush;
            Current.Resources["SecondaryText"] = SystemColors.WindowTextBrush;
            Current.Resources["NavigationHover"] = SystemColors.HighlightBrush;
            Current.Resources["AccentBrush"] = SystemColors.HighlightBrush;
            Current.Resources["AccentSoft"] = SystemColors.WindowBrush;
        }
    }

    void ThemeChanged(object sender, UserPreferenceChangedEventArgs e) => Dispatcher.BeginInvoke(new Action(UpdateThemeResources));

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UpdateThemeResources();
        SystemEvents.UserPreferenceChanged += ThemeChanged;
        _single = new Mutex(true, "XControl.SingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("XControl is already running (check the system tray).", "XControl");
            Shutdown();
            return;
        }

        var store = new ProfileStore();
        Services.Store = store;
        Log.Init(Path.Combine(store.Root, "logs"));
        Services.Settings = store.LoadSettings();
        Log.SetLevel(Services.Settings.LogLevel);
        Log.Info($"XControl starting. Windows {Environment.OSVersion.Version}, .NET {Environment.Version}");

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled UI exception: " + args.Exception);
            Services.Engine?.ReleaseAll();
            MessageBox.Show("An unexpected error occurred and was logged:\n" + args.Exception.Message, "XControl");
            args.Handled = true;
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Services.Engine?.Dispose();

        Services.Engine = new ControllerEngine(() => new ViGEmPad(), Services.Settings.UpdateRateHz);
        Services.Engine.Changed += () => { };
        Services.Engine.Start();
        Services.Monitor = new ForegroundMonitor(Services.Engine);
        Services.Hook = new InputHook(Services.Engine);
        Services.Hook.Start();
        if (!Services.Hook.IsRunning) Log.Error(Services.Hook.Error ?? "Input hook failed.");
        Services.ApplyRuntimeSettings();

        var win = new MainWindow();
        MainWindow = win;
        var minimized = e.Args.Contains("--minimized") || Services.Settings.StartMinimized;
        if (minimized && Services.Settings.MinimizeToTray) win.Hide(); else win.Show();
    }

    public void Quit()
    {
        Log.Info("Shutting down.");
        Services.Hook?.Dispose();
        Services.Monitor?.Dispose();
        Services.Engine?.Dispose();   // releases every input and removes the virtual controller
        _single?.ReleaseMutex();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= ThemeChanged;
        Services.Engine?.Dispose();
        base.OnExit(e);
    }
}
