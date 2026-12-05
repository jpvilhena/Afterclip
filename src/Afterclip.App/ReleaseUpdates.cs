using System;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Management.Deployment;

namespace Afterclip.App;

internal static class ReleaseUpdates
{
    private const string LatestApi = "https://api.github.com/repos/jpvilhena/Afterclip/releases/latest";
    private const string ReleaseRoot = "https://github.com/jpvilhena/Afterclip/releases/tag/";
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(12) };
    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version!;

    static ReleaseUpdates() => Client.DefaultRequestHeaders.UserAgent.ParseAdd($"Afterclip/{Current}");

    public static async Task<Release?> CheckAsync(CancellationToken token)
    {
        using var response = await Client.GetAsync(LatestApi, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var release = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        var tag = FindNewerTag(release.RootElement.GetProperty("tag_name").GetString(), Current);
        if (tag == null)
            return null;

        Uri? installer = null;
        if (BorderlessCapture.HasPackageIdentity() && release.RootElement.TryGetProperty("assets", out var assets))
        {
            string name = $"Afterclip-win-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}.msix";
            string expected = $"https://github.com/jpvilhena/Afterclip/releases/download/{Uri.EscapeDataString(tag)}/{name}";
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() == name
                    && asset.GetProperty("browser_download_url").GetString() == expected)
                {
                    installer = new Uri(expected);
                    break;
                }
            }
        }
        return new Release(tag, installer);
    }

    internal static string? FindNewerTag(string? tag, Version installed)
    {
        if (tag == null || !Version.TryParse(tag.TrimStart('v', 'V'), out var version))
            return null;
        var normalized = new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
        return normalized > installed ? tag : null;
    }

    public static string DetailsUrl(string tag) => ReleaseRoot + Uri.EscapeDataString(tag);

    public static async Task StageAsync(Uri installer, CancellationToken token)
    {
        var options = new AddPackageOptions { DeferRegistrationWhenPackagesAreInUse = true };
        var result = await new PackageManager().AddPackageByUriAsync(installer, options).AsTask(token);
        if (result.ExtendedErrorCode is { } error)
            throw new InvalidOperationException(result.ErrorText, error);
    }

    internal sealed record Release(string Tag, Uri? Installer);
}
