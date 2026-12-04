using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Afterclip.Core;
using Afterclip.Windows;
using Afterclip.Windows.Capture;
using Forms = System.Windows.Forms;

namespace Afterclip.App;

public partial class SettingsWindow : Window
{
    private static readonly int[] Lengths = [15, 30, 60, 120];
    private const int SaveHotkeyId = 1;
    private readonly Recorder recorder = new();
    private readonly Forms.NotifyIcon tray;
    private readonly Forms.ToolStripMenuItem trayArm;
    private readonly Forms.ToolStripMenuItem traySave;
    private readonly DispatcherTimer timer;
    private Profile profile;
    private bool loading = true;
    private bool busy;
    private bool exiting;
    private Task<string?>? pendingSave;
    private HwndSource? windowSource;

    public SettingsWindow()
    {
        InitializeComponent();
        profile = Profile.Load();
        ModeBox.SelectedIndex = profile.Mode == CaptureMode.Application ? 1 : 0;
        QualityBox.ItemsSource = EncodingPreset.LaunchPresets;
        QualityBox.SelectedIndex = Math.Clamp(profile.Preset, 0, EncodingPreset.LaunchPresets.Count - 1);
        LengthBox.ItemsSource = Lengths.Select(seconds => $"{seconds} seconds");
        LengthBox.SelectedIndex = Array.IndexOf(Lengths, profile.Seconds);
        if (LengthBox.SelectedIndex < 0)
            LengthBox.SelectedIndex = 1;
        FolderBox.Text = profile.Folder;
        MicBox.IsChecked = profile.Microphone;
        SignInBox.IsChecked = profile.ArmAtSignIn;
        PopulateSources(profile.SourceIdentity, allowDefault: profile.SourceIdentity == null);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Settings", null, (_, _) => ShowSettings());
        trayArm = (Forms.ToolStripMenuItem)menu.Items.Add("Arm", null, async (_, _) => await ToggleAsync());
        traySave = (Forms.ToolStripMenuItem)menu.Items.Add("Save replay", null, async (_, _) => await SaveAsync());
        menu.Items.Add("Exit", null, async (_, _) => await ExitAsync());
        tray = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            ContextMenuStrip = menu,
            Text = "Afterclip · Paused",
            Visible = true
        };
        tray.DoubleClick += (_, _) => ShowSettings();

        nint handle = new WindowInteropHelper(this).EnsureHandle();
        windowSource = HwndSource.FromHwnd(handle);
        windowSource.AddHook(HandleMessage);
        if (!RegisterHotKey(handle, SaveHotkeyId, 0x4006, 0x79))
            HotkeyText.Text = "Save hotkey unavailable";

        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => UpdateStatus();
        timer.Start();
        loading = false;
        UpdateStatus();
    }

    internal bool StartFromSignIn()
    {
        if (!profile.ArmAtSignIn)
            return false;
        Arm();
        return true;
    }

    private CaptureMode Mode => ModeBox.SelectedIndex == 1 ? CaptureMode.Application : CaptureMode.Display;
    private bool Active => recorder.Status.State is RecorderState.Armed or RecorderState.Starting or RecorderState.Interrupted;

    private void ShowSettings()
    {
        if (exiting)
            return;
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void PopulateSources(string? identity, bool allowDefault)
    {
        var sources = CaptureSources.List(Mode);
        SourceBox.ItemsSource = sources;
        var matches = sources.Where(source => source.Identity == identity).Take(2).ToArray();
        SourceBox.SelectedItem = matches.Length == 1 ? matches[0] : null;
        if (SourceBox.SelectedItem == null && allowDefault && Mode == CaptureMode.Display && sources.Count > 0)
            SourceBox.SelectedIndex = 0;
    }

    private void RefreshSources(object sender, RoutedEventArgs e)
    {
        loading = true;
        PopulateSources((SourceBox.SelectedItem as CaptureSource)?.Identity ?? profile.SourceIdentity, true);
        loading = false;
        SourceChanged(sender, null);
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading)
            return;
        loading = true;
        PopulateSources(null, true);
        loading = false;
        SourceChanged(sender, null);
    }

    private async void SourceChanged(object sender, SelectionChangedEventArgs? e)
    {
        if (loading || exiting)
            return;
        bool restart = Active;
        if (restart)
            await recorder.PauseAsync();
        recorder.Clear();
        Persist();
        if (restart)
            Arm();
        UpdateStatus();
    }

    private async void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (loading || exiting)
            return;
        Persist();
        if (Active && sender != SignInBox)
        {
            await recorder.PauseAsync();
            Arm();
        }
        UpdateStatus();
    }

    private void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = FolderBox.Text };
        if (dialog.ShowDialog(this) == true)
        {
            FolderBox.Text = dialog.FolderName;
            Persist();
        }
    }

    private void Persist()
    {
        profile = profile with
        {
            Mode = Mode,
            SourceIdentity = (SourceBox.SelectedItem as CaptureSource)?.Identity,
            Preset = QualityBox.SelectedIndex,
            Seconds = Lengths[Math.Max(0, LengthBox.SelectedIndex)],
            Folder = FolderBox.Text,
            Microphone = MicBox.IsChecked == true,
            ArmAtSignIn = SignInBox.IsChecked == true
        };

        try { profile.Save(); }
        catch (Exception error) { Feedback.Text = $"Could not save settings. {error.Message}"; }
    }

    private async void ArmOrPause(object sender, RoutedEventArgs e) => await ToggleAsync();

    private async Task ToggleAsync()
    {
        if (busy || exiting)
            return;
        busy = true;
        try
        {
            if (Active)
                await recorder.PauseAsync();
            else
                Arm();
        }
        finally
        {
            busy = false;
            UpdateStatus();
        }
    }

    private void Arm()
    {
        if (SourceBox.SelectedItem is not CaptureSource source)
        {
            Feedback.Text = "Select an available capture source.";
            return;
        }
        if (QualityBox.SelectedItem is not EncodingPreset preset)
            return;
        Persist();
        recorder.Arm(source, preset, profile.Seconds);
        UpdateStatus();
    }

    private async void SaveReplay(object sender, RoutedEventArgs e) => await SaveAsync();

    private async Task SaveAsync()
    {
        if (pendingSave != null || exiting)
            return;

        pendingSave = recorder.SaveAsync(FolderBox.Text);
        UpdateStatus();
        try
        {
            var path = await pendingSave;
            Feedback.Text = path == null ? "No replay is available yet." : $"Saved {System.IO.Path.GetFileName(path)}";
            if (!IsVisible)
            {
                tray.BalloonTipTitle = "Afterclip";
                tray.BalloonTipText = Feedback.Text;
                tray.ShowBalloonTip(2500);
            }
        }
        catch (Exception error)
        {
            Feedback.Text = $"Could not save replay. {error.Message}";
            if (!IsVisible)
            {
                tray.BalloonTipTitle = "Afterclip";
                tray.BalloonTipText = Feedback.Text;
                tray.ShowBalloonTip(3000);
            }
        }
        finally
        {
            pendingSave = null;
            UpdateStatus();
        }
    }

    private void UpdateStatus()
    {
        var status = recorder.Status;
        bool active = status.State is RecorderState.Armed or RecorderState.Starting or RecorderState.Interrupted;
        StatusText.Text = status.Message;
        AvailableText.Text = $"{status.Available.TotalSeconds:0.0} seconds available · {status.DroppedFrames} dropped frames";
        ArmButton.Content = trayArm.Text = active ? "Pause" : "Arm";
        SaveButton.IsEnabled = traySave.Enabled = status.Available > TimeSpan.Zero && pendingSave == null && !exiting;
        tray.Text = $"Afterclip · {status.State}";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!exiting)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnClosing(e);
    }

    private async Task ExitAsync()
    {
        if (exiting)
            return;
        exiting = true;
        timer.Stop();
        await recorder.PauseAsync();
        if (pendingSave != null)
        {
            try { await pendingSave; }
            catch { /* SaveAsync displays the export error. */ }
        }
        if (windowSource != null)
        {
            UnregisterHotKey(windowSource.Handle, SaveHotkeyId);
            windowSource.RemoveHook(HandleMessage);
        }
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        Application.Current.Shutdown();
    }

    private nint HandleMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam == SaveHotkeyId)
        {
            handled = true;
            _ = SaveAsync();
        }
        return 0;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);
}
