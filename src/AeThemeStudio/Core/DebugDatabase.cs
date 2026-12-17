using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AeThemeStudio.Core;

/// <summary>
/// AE's "Debug Database.txt": tab-separated "Name	value	default" rows separated by blank lines.
/// </summary>
public sealed class DebugDatabase
{
    readonly List<string> _lines;
    readonly string _newline;

    public string FilePath { get; }

    DebugDatabase(string path, string text)
    {
        FilePath = path;
        _newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        _lines = new List<string>(text.Replace("\r\n", "\n").Split('\n'));
    }

    public static DebugDatabase Load(string path) =>
        new(path, File.Exists(path) ? File.ReadAllText(path, Encoding.Latin1) : "AEDebugDatabaseVersion\t2\t0\n\n");

    public string? Get(string name)
    {
        var i = Find(name);
        if (i < 0) return null;
        var parts = _lines[i].Split('\t');
        return parts.Length > 1 ? parts[1] : null;
    }

    public void Set(string name, string value)
    {
        var i = Find(name);
        if (i >= 0)
        {
            var parts = _lines[i].Split('\t');
            if (parts.Length < 2) _lines[i] = $"{name}\t{value}";
            else
            {
                parts[1] = value;
                _lines[i] = string.Join('\t', parts);
            }
            return;
        }

        // Keep the file's trailing empty element (final newline) at the end.
        var at = _lines.Count > 0 && _lines[^1].Length == 0 ? _lines.Count - 1 : _lines.Count;
        _lines.InsertRange(at, new[] { $"{name}\t{value}", "" });
    }

    public void Save()
    {
        var tmp = FilePath + ".aets-tmp";
        File.WriteAllText(tmp, string.Join(_newline, _lines), Encoding.Latin1);
        File.Move(tmp, FilePath, overwrite: true);
    }

    int Find(string name)
    {
        var prefix = name + "\t";
        for (var i = 0; i < _lines.Count; i++)
            if (_lines[i].StartsWith(prefix, StringComparison.Ordinal) || _lines[i] == name) return i;
        return -1;
    }
}
