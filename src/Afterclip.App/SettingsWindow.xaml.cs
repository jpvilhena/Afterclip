using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Windows.Input;
using CaptureMode = Afterclip.Windows.Capture.CaptureMode;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Threading;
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
    private readonly IReplayRecorder recorder = new Recorder();
    private readonly Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon baseIcon;
    private readonly System.Drawing.Icon armedIcon;
    private readonly TrayMenu trayMenu = new();
    private readonly DispatcherTimer timer;
    private Profile profile;
    private bool loading = true;
    private bool busy;
    private bool exiting;
    private Task<string?>? pendingSave;
    private HwndSource? windowSource;
    private readonly HashSet<Key> heldKeys = new();
    private ModifierKeys capturedModifiers;
    private Key primaryKey;
    private bool multiplePrimaryKeys;
    private bool editingHotkey;
    private bool hotkeyRegistered;
    private bool borderlessAccessChecked;
    private readonly CancellationTokenSource updateCancellation = new();
    private bool checkingUpdates;

    public SettingsWindow()
    {
        InitializeComponent();
        baseIcon = TrayIcons.Load();
        armedIcon = TrayIcons.CreateArmed(baseIcon);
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

        tray = new Forms.NotifyIcon
        {
            Icon = baseIcon,
            Text = "Afterclip · Paused",
            Visible = true
        };
        tray.MouseClick += TrayClicked;

        nint handle = new WindowInteropHelper(this).EnsureHandle();
        windowSource = HwndSource.FromHwnd(handle);
        windowSource.AddHook(HandleMessage);
        RegisterSavedHotkey();
        PreviewKeyDown += HotkeyKeyDown;
        PreviewKeyUp += HotkeyKeyUp;
        Deactivated += (_, _) => CancelHotkeyEdit();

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
        if (SourceBox.SelectedItem == null && profile.SourceIdentity is { } identity)
        {
            var source = new CaptureSource(profile.Mode, 0, "Saved capture source", "Desktop", identity);
            var preset = EncodingPreset.LaunchPresets[Math.Clamp(profile.Preset, 0, EncodingPreset.LaunchPresets.Count - 1)];
            recorder.Arm(source, preset, profile.Seconds, profile.Microphone);
            UpdateStatus();
        }
        else
            Arm();
        return true;
    }

    private CaptureMode Mode => ModeBox.SelectedIndex == 1 ? CaptureMode.Application : CaptureMode.Display;
    private bool Active => recorder.Status.State is RecorderState.Armed or RecorderState.Starting or RecorderState.Interrupted;

    private async void TrayClicked(object? sender, Forms.MouseEventArgs e)
    {
        if (exiting)
            return;
        if (e.Button == Forms.MouseButtons.Left)
        {
            ShowSettings();
            return;
        }
        if (e.Button != Forms.MouseButtons.Right)
            return;

        switch (trayMenu.Show(Active, !busy, SaveButton.IsEnabled))
        {
            case 1: ShowSettings(); break;
            case 2: await ToggleAsync(); break;
            case 3: await SaveAsync(); break;
            case 4: await ExitAsync(); break;
        }
    }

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
        if (busy || exiting)
            return;
        var previous = SourceBox.SelectedItem as CaptureSource;
        loading = true;
        PopulateSources(previous?.Identity ?? profile.SourceIdentity, previous == null && profile.SourceIdentity == null);
        loading = false;
        if (SourceBox.SelectedItem is CaptureSource current && previous?.Handle != current.Handle)
            SourceChanged(sender, null);
    }

    private void ModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (loading || busy || exiting)
            return;
        loading = true;
        PopulateSources(null, true);
        loading = false;
        SourceChanged(sender, null);
    }

    private async void SourceChanged(object sender, SelectionChangedEventArgs? e)
    {
        if (loading || exiting || busy)
            return;
        await ApplySettingsAsync(sourceChanged: true, restart: Active);
    }

    private async void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (loading || exiting || busy)
            return;
        await ApplySettingsAsync(sourceChanged: false, restart: Active && sender != SignInBox);
    }

    private async Task ApplySettingsAsync(bool sourceChanged, bool restart)
    {
        busy = true;
        UpdateStatus();
        try
        {
            if (restart)
                await recorder.PauseAsync();
            if (sourceChanged)
                recorder.Clear();
            if (exiting)
                return;

            Persist();
            if (restart)
                Arm();
        }
        finally
        {
            busy = false;
            UpdateStatus();
        }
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
        UpdateStatus();
        try
        {
            if (Active)
                await recorder.PauseAsync();
            else
            {
                if (!borderlessAccessChecked)
                {
                    borderlessAccessChecked = true;
                    string? warning = await BorderlessCapture.RequestAsync();
                    if (warning != null)
                        Feedback.Text = warning;
                }
                if (!exiting)
                    Arm();
            }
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
        recorder.Arm(source, preset, profile.Seconds, profile.Microphone);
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
            if (path != null && !exiting)
            {
                string folder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!;
                string folderName = new System.IO.DirectoryInfo(folder).Name;
                tray.ShowBalloonTip(3500, "Afterclip", $"Clip saved in '{folderName}'", Forms.ToolTipIcon.Info);
            }
        }
        catch (Exception error)
        {
            Feedback.Text = $"Could not save replay. {error.Message}";
            if (!IsVisible && !exiting)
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
        ArmButton.Content = status.State == RecorderState.Disarming ? "Disarming…" : active ? "Disarm" : "Arm";
        SaveButton.IsEnabled = status.State != RecorderState.Disarming && status.Available > TimeSpan.Zero && pendingSave == null && !exiting;
        var icon = status.State == RecorderState.Armed ? armedIcon : baseIcon;
        if (!ReferenceEquals(tray.Icon, icon))
            tray.Icon = icon;
        string trayText = $"Afterclip · {status.State}";
        if (tray.Text != trayText)
            tray.Text = trayText;
        ArmButton.IsEnabled = ModeBox.IsEnabled = SourceBox.IsEnabled =
            QualityBox.IsEnabled = LengthBox.IsEnabled = MicBox.IsEnabled = SignInBox.IsEnabled = !busy && !exiting;
        if (active && !exiting)
            timer.Start();
        else
            timer.Stop();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!exiting)
        {
            CancelHotkeyEdit();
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
        updateCancellation.Cancel();
        editingHotkey = false;
        timer.Stop();
        UpdateStatus();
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
        trayMenu.Dispose();
        tray.Dispose();
        armedIcon.Dispose();
        baseIcon.Dispose();
        Application.Current.Shutdown();
    }

    private async void CheckUpdates(object sender, RoutedEventArgs e) => await CheckForUpdatesAsync(manual: true);

    internal async Task CheckForUpdatesAsync(bool manual)
    {
        if (checkingUpdates || exiting)
            return;
        checkingUpdates = true;
        CheckUpdatesButton.IsEnabled = false;
        if (manual)
            Feedback.Text = "Checking for updates…";

        CancellationToken token = updateCancellation.Token;
        try
        {
            var release = await ReleaseUpdates.CheckAsync(token);
            if (exiting)
                return;
            if (release == null)
            {
                if (manual)
                    Feedback.Text = $"No newer release found. Installed version {ReleaseUpdates.Current.ToString(3)}.";
                return;
            }

            string question = release.Installer == null
                ? $"Afterclip {release.Tag} is available. Open the GitHub release page?"
                : $"Afterclip {release.Tag} is available. Install it for the next launch?";
            var choice = IsVisible
                ? MessageBox.Show(this, question, "Afterclip update", MessageBoxButton.YesNo, MessageBoxImage.Information)
                : MessageBox.Show(question, "Afterclip update", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (choice != MessageBoxResult.Yes || exiting)
            {
                if (manual && !exiting)
                    Feedback.Text = $"Afterclip {release.Tag} is available.";
                return;
            }

            if (release.Installer == null)
            {
                using var browser = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    ReleaseUpdates.DetailsUrl(release.Tag)) { UseShellExecute = true });
                Feedback.Text = $"Opened the release page for Afterclip {release.Tag}.";
                return;
            }

            Feedback.Text = "Installing the update for the next launch…";
            await ReleaseUpdates.StageAsync(release.Installer, token);
            if (!exiting)
            {
                Feedback.Text = "Update ready. Exit Afterclip and reopen it to use the new version.";
                if (!IsVisible)
                    tray.ShowBalloonTip(3500, "Afterclip", Feedback.Text, Forms.ToolTipIcon.Info);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or System.IO.IOException
            or System.Text.Json.JsonException or Win32Exception or OperationCanceledException
            or UnauthorizedAccessException or InvalidOperationException or COMException or System.Collections.Generic.KeyNotFoundException)
        {
            if (!exiting && (manual || error is COMException or UnauthorizedAccessException or InvalidOperationException))
                Feedback.Text = $"Update unavailable. {error.Message}";
        }
        finally
        {
            checkingUpdates = false;
            CheckUpdatesButton.IsEnabled = !exiting;
        }
    }

    private void EditHotkey(object sender, RoutedEventArgs e)
    {
        if (editingHotkey)
        {
            CancelHotkeyEdit();
            return;
        }

        if (hotkeyRegistered && windowSource != null)
            UnregisterHotKey(windowSource.Handle, SaveHotkeyId);
        hotkeyRegistered = false;
        editingHotkey = true;
        heldKeys.Clear();
        capturedModifiers = ModifierKeys.None;
        primaryKey = Key.None;
        multiplePrimaryKeys = false;
        HotkeyText.Text = "Press and release keys";
        EditHotkeyButton.Content = "Cancel";
        EditHotkeyButton.Focus();
        Feedback.Text = "Hold the modifiers, press one other key, then release all keys.";
    }

    private void HotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (!editingHotkey)
            return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            CancelHotkeyEdit();
            return;
        }

        if (!heldKeys.Add(key))
            return;
        ModifierKeys modifier = SaveHotkey.ModifierFor(key);
        if (modifier != ModifierKeys.None)
            capturedModifiers |= modifier;
        else if (primaryKey == Key.None)
            primaryKey = key;
        else if (primaryKey != key)
            multiplePrimaryKeys = true;

        if (primaryKey != Key.None)
            HotkeyText.Text = new SaveHotkey(primaryKey, capturedModifiers).ToString();
    }

    private void HotkeyKeyUp(object sender, KeyEventArgs e)
    {
        if (!editingHotkey)
            return;
        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!heldKeys.Remove(key) || heldKeys.Count != 0)
            return;

        editingHotkey = false;
        EditHotkeyButton.Content = "Edit hotkey";
        var candidate = new SaveHotkey(primaryKey, capturedModifiers);
        bool valid = !multiplePrimaryKeys && primaryKey is not (Key.None or Key.F12)
            && (capturedModifiers != ModifierKeys.None || primaryKey is >= Key.F1 and <= Key.F24);
        if (valid && TryRegisterHotkey(candidate))
        {
            profile = profile with { Hotkey = candidate };
            HotkeyText.Text = candidate.ToString();
            Feedback.Text = "Save hotkey updated.";
            Persist();
            return;
        }

        RegisterSavedHotkey();
        Feedback.Text = valid
            ? "That hotkey is unavailable. The previous shortcut is still selected."
            : "Use one function key or a modifier plus one other key. F12 is reserved.";
    }

    private void CancelHotkeyEdit()
    {
        if (!editingHotkey)
            return;
        editingHotkey = false;
        heldKeys.Clear();
        EditHotkeyButton.Content = "Edit hotkey";
        Feedback.Text = "";
        RegisterSavedHotkey();
    }

    private void RegisterSavedHotkey()
    {
        hotkeyRegistered = TryRegisterHotkey(profile.Hotkey);
        HotkeyText.Text = hotkeyRegistered ? profile.Hotkey.ToString() : "Save hotkey unavailable";
    }

    private bool TryRegisterHotkey(SaveHotkey hotkey)
    {
        int key = Enum.IsDefined(hotkey.Key) ? KeyInterop.VirtualKeyFromKey(hotkey.Key) : 0;
        hotkeyRegistered = windowSource != null && key > 0 &&
            RegisterHotKey(windowSource.Handle, SaveHotkeyId, 0x4000 | hotkey.NativeModifiers, (uint)key);
        return hotkeyRegistered;
    }

    private nint HandleMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam == SaveHotkeyId && hotkeyRegistered && !editingHotkey)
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
