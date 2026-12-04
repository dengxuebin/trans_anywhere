using System;
using System.IO;

namespace WinLens.Services.SelectionCapture;

/// <summary>
/// Writes selection-pipeline diagnostics without recording selected text.
/// The log is bounded and stored in the current user's AppData folder.
/// </summary>
public static class SelectionCaptureDiagnostics
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly object Sync = new();

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WinLens",
        "selection-capture.log");

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                string path = LogPath;
                string? directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);

                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxLogBytes)
                    File.WriteAllText(path, $"==== log rotated {DateTime.Now:O} ===={Environment.NewLine}");

                File.AppendAllText(path,
                    $"{DateTime.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Diagnostics must never interfere with selection or input handling.
        }
    }
}
