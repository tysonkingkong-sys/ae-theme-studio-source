using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AeThemeStudio.Core;

/// <summary>
/// Line-based editor for After Effects "Text File Version 1.1" preference files.
/// Only the entries that are explicitly set are rewritten; every other byte is preserved.
///
/// Format notes:
///   ["Section Name"]
///   	"Key" = value
/// Values are a mix of quoted literal ASCII runs and bare hex byte pairs, e.g. FFB5"88" = bytes FF B5 38 38.
/// Long values continue on following lines: the line ends with a backslash and the next line starts with two tabs.
/// </summary>
public sealed class AePrefsFile
{
    static readonly Encoding Latin1 = Encoding.Latin1;

    readonly List<string> _lines;
    readonly string _newline;
    readonly bool _trailingNewline;

    public string FilePath { get; }

    AePrefsFile(string path, string text)
    {
        FilePath = path;
        _newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        _lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));
        _trailingNewline = _lines.Count > 0 && _lines[^1].Length == 0;
        if (_trailingNewline) _lines.RemoveAt(_lines.Count - 1);
    }

    public static AePrefsFile Load(string path) => new(path, Latin1.GetString(File.ReadAllBytes(path)));

    public static AePrefsFile Parse(string text) => new("", text);

    public string ToText()
    {
        var text = string.Join(_newline, _lines);
        return _trailingNewline ? text + _newline : text;
    }

    /// <summary>Writes atomically: temp file first, then swapped into place.</summary>
    public void Save(string? path = null)
    {
        path ??= FilePath;
        var tmp = $"{path}.{Guid.NewGuid():N}.aets-tmp"; // never shared between two writers
        try
        {
            File.WriteAllBytes(tmp, Latin1.GetBytes(ToText()));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public bool HasSection(string section) => FindSection(section) >= 0;

    /// <summary>Raw (still encoded) value with continuation lines joined, or null if absent.</summary>
    public string? GetRaw(string section, string key)
    {
        var s = FindSection(section);
        if (s < 0) return null;
        var (start, end) = FindEntry(s, key);
        if (start < 0) return null;

        var sb = new StringBuilder();
        for (var i = start; i <= end; i++)
        {
            var line = _lines[i];
            if (i == start) line = line[(line.IndexOf("\" = ", StringComparison.Ordinal) + 4)..];
            else line = line.TrimStart('\t');
            if (i < end) line = line[..^1]; // drop continuation backslash
            sb.Append(line);
        }
        return sb.ToString();
    }

    public string? GetString(string section, string key)
    {
        var raw = GetRaw(section, key);
        return raw == null ? null : Encoding.UTF8.GetString(DecodeBytes(raw));
    }

    public byte[]? GetBytes(string section, string key)
    {
        var raw = GetRaw(section, key);
        return raw == null ? null : DecodeBytes(raw);
    }

    public double? GetDouble(string section, string key)
    {
        var s = GetString(section, key);
        return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    public void SetString(string section, string key, string value) =>
        SetRaw(section, key, EncodeBytes(Encoding.UTF8.GetBytes(value)));

    public void SetBytes(string section, string key, byte[] value) => SetRaw(section, key, EncodeBytes(value));

    public void SetDouble(string section, string key, double value) =>
        SetString(section, key, value.ToString("0.000000", CultureInfo.InvariantCulture));

    public void SetRaw(string section, string key, string raw)
    {
        var newLine = $"\t\"{key}\" = {raw}";
        var s = FindSection(section);
        if (s < 0)
        {
            if (_lines.Count > 0 && _lines[^1].Length != 0) _lines.Add("");
            _lines.Add($"[\"{section}\"]");
            _lines.Add(newLine);
            _lines.Add("");
            return;
        }

        var (start, end) = FindEntry(s, key);
        if (start >= 0)
        {
            _lines.RemoveRange(start, end - start + 1);
            _lines.Insert(start, newLine);
            return;
        }

        // AE keeps keys in ordinal order; insert at the matching spot.
        var sectionEnd = SectionEnd(s);
        var insertAt = s + 1;
        for (var i = s + 1; i < sectionEnd; i++)
        {
            var existingKey = EntryKey(_lines[i]);
            if (existingKey == null) continue;
            if (string.CompareOrdinal(existingKey, key) > 0) break;
            insertAt = SkipContinuation(i) + 1;
        }
        _lines.Insert(insertAt, newLine);
    }

    int FindSection(string section)
    {
        var header = $"[\"{section}\"]";
        for (var i = 0; i < _lines.Count; i++)
            if (_lines[i] == header) return i;
        return -1;
    }

    int SectionEnd(int sectionStart)
    {
        var i = sectionStart + 1;
        while (i < _lines.Count && !_lines[i].StartsWith("[\"", StringComparison.Ordinal)) i++;
        // Exclude trailing blank lines so new keys land inside the section.
        while (i - 1 > sectionStart && _lines[i - 1].Length == 0) i--;
        return i;
    }

    (int start, int end) FindEntry(int sectionStart, string key)
    {
        var prefix = $"\t\"{key}\" = ";
        var end = SectionEnd(sectionStart);
        for (var i = sectionStart + 1; i < end; i++)
            if (_lines[i].StartsWith(prefix, StringComparison.Ordinal))
                return (i, SkipContinuation(i));
        return (-1, -1);
    }

    int SkipContinuation(int i)
    {
        while (i + 1 < _lines.Count && _lines[i].EndsWith('\\') && _lines[i + 1].StartsWith("\t\t", StringComparison.Ordinal)) i++;
        return i;
    }

    static string? EntryKey(string line)
    {
        if (!line.StartsWith("\t\"", StringComparison.Ordinal) || line.StartsWith("\t\t", StringComparison.Ordinal)) return null;
        var close = line.IndexOf("\" = ", 2, StringComparison.Ordinal);
        return close < 0 ? null : line[2..close];
    }

    /// <summary>Decodes an AE prefs value: quoted runs are literal bytes, everything else is hex pairs.</summary>
    public static byte[] DecodeBytes(string raw)
    {
        var bytes = new List<byte>(raw.Length);
        var i = 0;
        while (i < raw.Length)
        {
            var c = raw[i];
            if (c == '"')
            {
                var close = raw.IndexOf('"', i + 1);
                if (close < 0) close = raw.Length;
                for (var j = i + 1; j < close; j++) bytes.Add((byte)raw[j]);
                i = close + 1;
            }
            else if (Uri.IsHexDigit(c) && i + 1 < raw.Length && Uri.IsHexDigit(raw[i + 1]))
            {
                bytes.Add(byte.Parse(raw.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                i += 2;
            }
            else i++;
        }
        return bytes.ToArray();
    }

    /// <summary>Encodes bytes the way AE writes them: printable ASCII quoted, the rest as uppercase hex.</summary>
    public static string EncodeBytes(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        var inQuote = false;
        foreach (var b in bytes)
        {
            var printable = b >= 0x20 && b <= 0x7E && b != (byte)'"' && b != (byte)'\\';
            if (printable != inQuote)
            {
                sb.Append('"');
                inQuote = printable;
            }
            if (printable) sb.Append((char)b);
            else sb.Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        if (inQuote) sb.Append('"');
        // An empty string still needs quotes.
        return sb.Length == 0 ? "\"\"" : sb.ToString();
    }
}
