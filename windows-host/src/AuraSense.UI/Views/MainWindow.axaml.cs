using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AuraSense.Core;
using AuraSense.UI.ViewModels;

namespace AuraSense.UI.Views;

public partial class MainWindow : Window, IDialogs
{
    /// <summary>When false, closing the window hides it to the tray (protection keeps running).</summary>
    public bool AllowClose { get; set; }
    public Func<bool>? CloseHidesToTray { get; set; }

    public MainWindow()
    {
        InitializeComponent();
        // Mica shows through a transparent root; without it (headless, older Windows) use the solid dark fill.
        PropertyChanged += (_, e) =>
        {
            if (e.Property == ActualTransparencyLevelProperty) ApplyBackdrop();
        };
        Opened += (_, _) => ApplyBackdrop();
    }

    private void ApplyBackdrop()
    {
        var root = this.FindControl<Panel>("Root");
        if (root is null) return;
        root.Background = ActualTransparencyLevel == WindowTransparencyLevel.Mica
            ? new SolidColorBrush(Color.FromArgb(0x60, 0x20, 0x20, 0x20))
            : new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!AllowClose && (CloseHidesToTray?.Invoke() ?? true))
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    public void ShowAndActivate()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    // MARK: - IDialogs

    public Task<string?> RequestPasswordAsync(ProtectedAction action)
    {
        var vm = DataContext as MainViewModel;
        if (vm is null) return Task.FromResult<string?>(null);
        ShowAndActivate();
        return PasswordPromptWindow.ShowAsync(this, action, vm.Host, vm.Engine);
    }

    public Task<bool> ConfirmAsync(string title, string message, string primary, string secondary = "Cancel")
    {
        ShowAndActivate();
        return MessageWindow.ShowAsync(this, title, message, primary, secondary);
    }

    public async Task InfoAsync(string title, string message)
    {
        ShowAndActivate();
        await MessageWindow.ShowAsync(this, title, message, "OK", null);
    }

    public async Task<string?> PickAudioFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add a sound",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Audio") { Patterns = new[] { "*.mp3", "*.m4a", "*.wav", "*.wma", "*.aac", "*.aiff", "*.aif" } },
            },
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task CopyAsync(string text)
    {
        if (Clipboard is not null) await Clipboard.SetTextAsync(text);
    }
}
