using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using Afterclip.Windows.Capture;

namespace Afterclip.App;

internal sealed record Profile
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Afterclip");
    private static readonly string ProfilePath = Path.Combine(DirectoryPath, "profile.json");
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public CaptureMode Mode { get; init; }
    public string? SourceIdentity { get; init; }
    public int Preset { get; init; }
    public int Seconds { get; init; } = 30;
    public SaveHotkey Hotkey { get; init; } = SaveHotkey.Default;
    public bool Microphone { get; init; } = true;
    public bool ArmAtSignIn { get; init; }
    public string Folder { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Afterclip");

    public static Profile Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Profile>(File.ReadAllText(ProfilePath)) ?? new();
        }
        catch (IOException) { return new(); }
        catch (JsonException) { return new(); }
        catch (UnauthorizedAccessException) { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        string temporary = Path.Combine(DirectoryPath, "profile.tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, ProfilePath, true);

        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (ArmAtSignIn)
        {
            string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Could not locate Afterclip.");
            key.SetValue("Afterclip", $"\"{executable}\" --signin");
        }
        else
            key.DeleteValue("Afterclip", false);
    }
}
