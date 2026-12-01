using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using LALR.CC.LexicalGrammar;

namespace DotCC;

/// <summary>Origins from GCC/Clang's <c>-E</c> line markers. Ordinary C
/// <c>#line</c> directives retain their separate preprocessor behavior.</summary>
internal sealed partial class PreprocessedSource
{
    private readonly record struct LineOrigin(SourceFileOrigin File, int Line);
    private readonly List<LineOrigin> _lines = [];
    internal string Text { get; }

    [GeneratedRegex("^# (?<line>[0-9]+) \"(?<file>(?:[^\"\\\\]|\\\\.)*)\"(?: [1-4])*$")]
    private static partial Regex LineMarker();

    internal static PreprocessedSource? Read(string source)
    {
        var end = source.IndexOf('\n');
        var firstLine = end < 0 ? source : source[..end];
        return LineMarker().IsMatch(firstLine.TrimEnd('\r')) ? new PreprocessedSource(source) : null;
    }

    private PreprocessedSource(string source)
    {
        var output = new StringBuilder(source.Length);
        var files = new Dictionary<string, SourceFileOrigin>(StringComparer.Ordinal);
        using var reader = new StringReader(source);
        SourceFileOrigin? file = null;
        var nextLine = 0;
        while (reader.ReadLine() is { } line)
        {
            var marker = LineMarker().Match(line);
            if (marker.Success)
            {
                var name = Regex.Unescape(marker.Groups["file"].Value);
                if (!files.TryGetValue(name, out file))
                {
                    var path = name.StartsWith('<') ? name : Path.GetFullPath(name);
                    file = new SourceFileOrigin(Path.GetFileName(name), path, IsPreprocessed: true);
                    files.Add(name, file);
                }
                nextLine = int.Parse(marker.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture);
                _lines.Add(default);
                output.Append('\n');
                continue;
            }
            _lines.Add(new LineOrigin(file!, nextLine++));
            output.Append(line).Append('\n');
        }
        Text = output.ToString();
    }

    internal SourceFileOrigin? Locate(ref SourcePosition position)
    {
        if (position.Line <= 0 || position.Line > _lines.Count) return null;
        var line = _lines[position.Line - 1];
        if (line.File is null) return null;
        position = new SourcePosition(line.Line, position.Column, position.ByteOffset);
        return line.File;
    }
}
