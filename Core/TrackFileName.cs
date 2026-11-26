using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Agnia.Core;

internal readonly partial record struct TrackFileName(string Number, string Title, string Artist)
{
    private const string Separator = " - ";
    private static readonly char[] InvalidCharacters = Path.GetInvalidFileNameChars();

    [GeneratedRegex(@"^\s*([0-9]+)\.\s*")]
    private static partial Regex AlbumPrefix();

    internal static TrackFileName Parse(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        var prefix = AlbumPrefix().Match(name);
        if (prefix.Success)
            name = name[prefix.Length..];

        int separator = Math.Max(name.LastIndexOf(Separator, StringComparison.Ordinal),
            Math.Max(name.LastIndexOf(" – ", StringComparison.Ordinal), name.LastIndexOf(" — ", StringComparison.Ordinal)));
        return separator < 0
            ? new TrackFileName(prefix.Groups[1].Value, name.Trim(), string.Empty)
            : new TrackFileName(prefix.Groups[1].Value, name[..separator].Trim(), name[(separator + Separator.Length)..].Trim());
    }

    internal bool TryBuild(string originalPath, out string fileName, out string error)
    {
        string number = Number.Trim();
        string title = Title.Trim();
        string artist = Artist.Trim();
        fileName = string.Empty;
        error = string.Empty;

        if (title.Length == 0 || artist.Length == 0)
        {
            error = "Enter the track title and primary artist.";
            return false;
        }
        if (title.IndexOfAny(InvalidCharacters) >= 0 || artist.IndexOfAny(InvalidCharacters) >= 0)
        {
            error = "The title or artist contains a character Windows does not allow in file names.";
            return false;
        }

        string prefix = string.Empty;
        if (number.Length > 0)
        {
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out int albumNumber))
            {
                error = "Enter a whole album track number, or leave it blank.";
                return false;
            }
            prefix = albumNumber.ToString("D2", CultureInfo.InvariantCulture) + ". ";
        }

        fileName = prefix + UppercaseFirstLetter(title) + Separator + UppercaseFirstLetter(artist) + Path.GetExtension(originalPath);
        if (fileName.Length <= 255)
            return true;
        error = "The file name is longer than 255 characters.";
        return false;
    }

    private static string UppercaseFirstLetter(string value)
    {
        int index = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (Rune.IsLetter(rune))
                return value[..index] + Rune.ToUpperInvariant(rune).ToString() + value[(index + rune.Utf16SequenceLength)..];
            index += rune.Utf16SequenceLength;
        }
        return value;
    }

    internal static void Move(string source, string destination)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(source, destination))
        {
            File.Move(source, destination);
            return;
        }
        if (source == destination)
            return;

        string temporary = Path.Combine(Path.GetDirectoryName(source)!, $".agnia-rename-{Guid.NewGuid():N}.tmp");
        File.Move(source, temporary);
        try
        {
            File.Move(temporary, destination);
        }
        catch (Exception moveError)
        {
            try
            {
                File.Move(temporary, source);
            }
            catch (Exception restoreError)
            {
                throw new IOException($"Could not restore the original name. The audio file is at {temporary}.",
                    new AggregateException(moveError, restoreError));
            }
            throw;
        }
    }
}
