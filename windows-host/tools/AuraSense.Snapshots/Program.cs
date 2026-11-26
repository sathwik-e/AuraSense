using Avalonia;
using Avalonia.Headless;
using AuraSense.Core;
using AuraSense.UI.Rendering;
using SkiaSharp;

var outDir = args.Length > 0 ? args[0] : "snapshots";
Directory.CreateDirectory(outDir);

// Unlock animation contact sheet: 3 styles × 6 moments.
var times = new[] { 0.15, 0.45, 0.7, 1.0, 1.3, 1.75 };
const int cw = 480, ch = 270;
using (var sheet = SKSurface.Create(new SKImageInfo(cw * times.Length, ch * 3)))
{
    var canvas = sheet.Canvas;
    var styles = new[] { UnlockAnimationStyle.Eclipse, UnlockAnimationStyle.Aperture, UnlockAnimationStyle.Stardust };
    for (var row = 0; row < 3; row++)
    for (var col = 0; col < times.Length; col++)
    {
        canvas.Save();
        canvas.Translate(col * cw, row * ch);
        canvas.ClipRect(new SKRect(0, 0, cw, ch));
        // A stand-in desktop so transparency is visible.
        using (var bg = new SKPaint { Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(cw, ch),
                   new[] { new SKColor(70, 110, 160), new SKColor(160, 120, 170) }, null, SKShaderTileMode.Clamp) })
            canvas.DrawRect(0, 0, cw, ch, bg);
        SceneRenderer.Draw(canvas, styles[row], new SKSize(cw, ch), times[col], "Sathwik's iPhone", true, false);
        using var label = new SKPaint { Color = SKColors.White, IsAntialias = true };
        using var font = new SKFont(SKTypeface.Default, 13);
        canvas.DrawText($"{styles[row]} t={times[col]:0.00}s", 8, 18, font, label);
        canvas.Restore();
    }
    using var img = sheet.Snapshot();
    using var data = img.Encode(SKEncodedImageFormat.Png, 90);
    File.WriteAllBytes(Path.Combine(outDir, "animations.png"), data.ToArray());
}
Console.WriteLine("animations.png written");

// Dashboard pages, rendered headlessly with fake services.
Avalonia.AppBuilder.Configure<AuraSense.UI.App>()
    .UseSkia()
    .UseHeadless(new Avalonia.Headless.AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .SetupWithoutStarting();

var settings = new AuraSettings { MigratedTimingsV13 = true, HasCompletedOnboarding = true, HasNotedDeskRssi = true, NotedDeskRssi = -51 };
var scanner = new AuraSense.Snapshots.Scanner();
var platform = new AuraSense.Snapshots.Platform();
var engine = new ProximityEngine(settings, platform, scanner, new AuraSense.Snapshots.Authority(), new AuraSense.Snapshots.Scheduler());
var host = new AuraSense.Snapshots.Host();
var bridge = new PhoneUnlockBridge(settings, engine, platform, new AuraSense.Snapshots.Tokens(), a => a());
var celebration = new UnlockCelebration(settings, () => { }, (_, _) => { });
var vm = new AuraSense.UI.ViewModels.MainViewModel(engine, bridge, celebration, host, () => { });
engine.Start(new AuraSense.UI.ViewModels.EngineUi(new NullDialogs(), () => { }));
const string phone = "aep:BluetoothLE#BluetoothLE7c:2a:31:aa:bb:cc-48:e1:5c:11:22:33";
var rnd = new Random(4);
for (var i = 0; i < 12; i++) scanner.Emit(new BleReading(phone, "Sathwik's iPhone", true, -52 + rnd.Next(-2, 3), IsPaired: true, ManufacturerSummary: "Apple Inc."));
scanner.Emit(new BleReading("aep:watch", "Galaxy Watch6 (A1B2)", true, -63, IsPaired: true, ManufacturerSummary: "Samsung"));
scanner.Emit(new BleReading("addr:F1C2D3E4A5B6", "WH-1000XM5", true, -71));
scanner.Emit(new BleReading("addr:0A1B2C3D4E5F", "BLE Device (0A1B)", false, -86, ManufacturerSummary: "Google"));
await engine.BindDeviceAsync(engine.DiscoveredDevices.First(d => d.Id == phone));
for (var i = 0; i < 4; i++) scanner.Emit(new BleReading(phone, "Sathwik's iPhone", true, -51, IsPaired: true, ManufacturerSummary: "Apple Inc."));
engine.AppendLog(EventKind.Locked, "Auto-Locked PC (Out of Aura)", "Device 'Sathwik's iPhone' stayed below -76 dBm for 15s.", -83);
engine.AppendLog(EventKind.GraceStarted, "Departure Grace Timer Started (15s)", "Signal dropped to -79 dBm (≤ -76 dBm)", -79);
engine.AppendLog(EventKind.Unlocked, "Aura Entry Detected (-55 dBm)", "Device 'Sathwik's iPhone' crossed unlock threshold (-62 dBm). Waking display & unlocking PC...", -55);

void Render(string name, Action<AuraSense.UI.ViewModels.MainViewModel> setup, int w = 1180, int h = 860)
{
    setup(vm);
    var win = new AuraSense.UI.Views.MainWindow { DataContext = vm, Width = w, Height = h, AllowClose = true };
    win.Show();
    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    var frame = Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(win);
    frame?.Save(Path.Combine(outDir, name + ".png"));
    win.Close();
    Console.WriteLine(name + ".png written");
}

foreach (var page in Enum.GetValues<AuraSense.UI.ViewModels.Page>())
    Render("page-" + page.ToString().ToLowerInvariant(), m => m.Navigate(page), 1180, page is AuraSense.UI.ViewModels.Page.Password or AuraSense.UI.ViewModels.Page.Sound or AuraSense.UI.ViewModels.Page.Phone ? 1500 : 860);
Render("setup-step2", m => { m.ShowSetup = true; m.SetupStep = 1; });

var flyout = new AuraSense.UI.Views.TrayFlyout { DataContext = vm };
flyout.Show();
Avalonia.Threading.Dispatcher.UIThread.RunJobs();
Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
Avalonia.Headless.HeadlessWindowExtensions.CaptureRenderedFrame(flyout)?.Save(Path.Combine(outDir, "tray-flyout.png"));
Console.WriteLine("tray-flyout.png written");

sealed class NullDialogs : AuraSense.UI.ViewModels.IDialogs
{
    public Task<string?> RequestPasswordAsync(ProtectedAction action) => Task.FromResult<string?>(null);
    public Task<bool> ConfirmAsync(string title, string message, string primary, string secondary = "Cancel") => Task.FromResult(false);
    public Task InfoAsync(string title, string message) => Task.CompletedTask;
    public Task<string?> PickAudioFileAsync() => Task.FromResult<string?>(null);
    public Task CopyAsync(string text) => Task.CompletedTask;
}
