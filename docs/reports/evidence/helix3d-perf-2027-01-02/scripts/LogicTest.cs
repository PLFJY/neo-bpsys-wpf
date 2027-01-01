using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using neo_bpsys_wpf.Helix3D.Services;
using neo_bpsys_wpf.Helix3D.Views;
using neo_bpsys_wpf.Helix3D;

static class P
{
    static void Pump(int ms)
    {
        var frame = new DispatcherFrame();
        var t = new DispatcherTimer(TimeSpan.FromMilliseconds(ms), DispatcherPriority.Background, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);
        t.Start();
        Dispatcher.PushFrame(frame);
    }
    static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(o)!;
    [STAThread]
    static int Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "helix3d-logictest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = new Helix3DSettingsService(dir);
        settings.Settings.Resolution = ResolutionPreset.P1080;
        settings.Settings.MaxFps = 60;
        settings.Settings.DebugMode = false;
        var w = new Helix3DFrontWindow(null!, null!, settings, null!, null!);
        var root = (FrameworkElement)w.FindName("ResolutionRoot")!;
        w.GetType().GetMethod("ApplyResolution", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, new object?[] { null });
        Console.WriteLine($"initial DPI={VisualTreeHelper.GetDpi(w).DpiScaleX} W={w.Width:F2} H={w.Height:F2} root={root.Width}x{root.Height} applied={Field<bool>(w, "_resolutionApplied")}");
        // change resolution + debug + fps and simulate Saved event handler
        settings.Settings.Resolution = ResolutionPreset.P1440;
        settings.Settings.DebugMode = true;
        settings.Settings.MaxFps = 30;
        w.GetType().GetMethod("OnSettingsSaved", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, null);
        Pump(400);
        var scene = (dynamic)w.FindName("Scene")!;
        Console.WriteLine($"after-change W={w.Width:F2} H={w.Height:F2} root={root.Width}x{root.Height} sceneMaxFps={scene.MaxFps} overlay={scene.ShowDebugOverlay}");
        // same resolution: should skip re-layout (root unchanged)
        w.GetType().GetMethod("OnSettingsSaved", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, null);
        Pump(200);
        Console.WriteLine($"same-again root={root.Width}x{root.Height} sceneMaxFps={scene.MaxFps} overlay={scene.ShowDebugOverlay}");
        try { w.Close(); } catch (Exception ex) { Console.WriteLine("close ex: " + ex.Message); }
        return 0;
    }
}
