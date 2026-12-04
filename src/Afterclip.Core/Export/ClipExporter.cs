using System.Globalization;

namespace Afterclip.Core.Export;

public static class ClipExporter
{
    public static string Save(string directory, string source, DateTimeOffset localSaveTime,
        ReplaySnapshot replay, StreamFormat format, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(directory);
        string timestamp = localSaveTime.ToString("yyyy-MM-dd-HH-mm", CultureInfo.InvariantCulture);
        string stem = $"{SanitizeSource(source)}_{timestamp}";
        string temporaryPath = Path.Combine(directory, $".afterclip-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024))
                Mp4Muxer.Write(file, replay, format, cancellationToken);

            for (int suffix = 0; ; suffix++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = suffix == 0 ? $"{stem}.mp4" : $"{stem}_{suffix}.mp4";
                string destination = Path.Combine(directory, name);
                try
                {
                    File.Move(temporaryPath, destination);
                    return destination;
                }
                catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                {
                    // Another save may have claimed this name since the previous attempt.
                }
            }
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static string SanitizeSource(string source)
    {
        const string invalid = "<>:\"/\\|?*";
        string clean = string.Concat(source.EnumerateRunes().Take(80).Select(rune =>
            rune.Value < 32 || (rune.IsAscii && invalid.Contains((char)rune.Value)) ? "_" : rune.ToString()));
        clean = clean.Trim().TrimEnd('.', ' ');
        if (clean.Length == 0)
            return "Clip";

        string firstComponent = clean.Split('.')[0].TrimEnd().ToUpperInvariant();
        bool reserved = firstComponent is "CON" or "PRN" or "AUX" or "NUL"
            || (firstComponent.Length == 4 && firstComponent[..3] is "COM" or "LPT"
                && "123456789¹²³".Contains(firstComponent[3]));
        return reserved ? "_" + clean : clean;
    }
}
