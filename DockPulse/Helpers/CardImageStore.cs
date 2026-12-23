using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace DockPulse.Helpers;

/// <summary>
/// Saves rendered cards as PNG files and links them from Markdown.
/// Never embed a card as <c>data:image/png;base64</c>: Command Palette runs a regex over every image URL on its
/// UI thread, and its cost grows with the square of the URL length (a 27 KB card froze the window for 6 seconds).
/// </summary>
internal sealed class CardImageStore
{
    // The newest file is on screen; an open page may still be loading the ones before it
    private const int FilesPerCard = 3;

    // Fit the card to its column. The forced width is larger than any card, and Command Palette caps it to the
    // image's own width, so the picture is always decoded at full size, even if the column is narrow at first.
    private const string SizeHints = "?--x-cmdpal-fit=fit&--x-cmdpal-width=2000";

    private static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(1);

    public static CardImageStore Shared { get; } = new(() => DockPulseHelpers.GetCacheDirectory("cards"));

    private readonly object _lock = new();
    private readonly Dictionary<string, List<SavedCard>> _cards = new(StringComparer.Ordinal);
    private readonly Func<string> _resolveDirectory;
    private string? _directory;

    private readonly record struct SavedCard(string? Version, string Path);

    public CardImageStore(Func<string> resolveDirectory) => _resolveDirectory = resolveDirectory;

    /// <summary>Markdown image for a card, or a short note if the PNG can't be saved.</summary>
    /// <param name="altText">Image description.</param>
    /// <param name="card">Name of the card. Only its newest few files are kept on disk.</param>
    /// <param name="render">Draws the PNG.</param>
    /// <param name="version">Changes whenever the drawing would; an unchanged version is not drawn again.</param>
    public string Markdown(string altText, string card, Func<byte[]> render, string? version = null)
    {
        List<SavedCard> saved;
        lock (_lock)
        {
            if (!_cards.TryGetValue(card, out saved!))
            {
                _cards[card] = saved = [];
            }
        }

        try
        {
            string alt = altText.Replace('[', '(').Replace(']', ')');
            return $"![{alt}]({ToLink(GetFile(saved, card, render, version))})";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "_This picture couldn't be saved to disk._";
        }
    }

    internal static string ToLink(string path) =>
        new Uri(path).AbsoluteUri
            .Replace("(", "%28", StringComparison.Ordinal)
            .Replace(")", "%29", StringComparison.Ordinal) + SizeHints;

    private string GetFile(List<SavedCard> saved, string card, Func<byte[]> render, string? version)
    {
        lock (saved)
        {
            int known = version is null ? -1 : saved.FindIndex(s => s.Version == version && File.Exists(s.Path));
            string path;
            if (known >= 0)
            {
                path = saved[known].Path;
                saved.RemoveAt(known);
            }
            else
            {
                byte[] png = render();
                string hash = Convert.ToHexString(SHA256.HashData(png), 0, 8).ToLowerInvariant();
                path = Path.Combine(GetDirectory(), $"{SafeName(card)}-{hash}.png");
                if (!File.Exists(path))
                {
                    string temp = $"{path}.{Guid.NewGuid():N}.tmp";
                    File.WriteAllBytes(temp, png);
                    File.Move(temp, path, overwrite: true);
                }
            }

            saved.Add(new SavedCard(version, path));
            while (saved.Count > FilesPerCard)
            {
                string oldest = saved[0].Path;
                saved.RemoveAt(0);
                if (!saved.Any(s => s.Path == oldest))
                {
                    TryDelete(oldest);
                }
            }

            return path;
        }
    }

    private string GetDirectory()
    {
        lock (_lock)
        {
            if (_directory is null)
            {
                string directory = _resolveDirectory();
                DeleteLeftovers(directory);
                _directory = directory;
            }

            return _directory;
        }
    }

    /// <summary>Removes cards from earlier runs; this folder holds nothing but cards.</summary>
    private static void DeleteLeftovers(string directory)
    {
        DateTime limit = DateTime.UtcNow - LeftoverAge;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            if (file.LastWriteTimeUtc < limit && (file.Extension is ".png" or ".tmp"))
            {
                TryDelete(file.FullName);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still being read by Command Palette; the next start removes it
        }
    }

    private static string SafeName(string card) =>
        string.Concat(card.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-'));
}
