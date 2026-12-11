using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Moz_Avalonia.Controls;

/// <summary>
/// Lets wrapped text break only at spaces: a word joiner (U+2060) after each hyphen, slash, dot and underscore
/// removes the line-break opportunity there, so a name like "JP-Oracle-MZR" moves to the next line whole.
/// Pair with TextWrapping="WrapWithOverflow" so a single word wider than the line is not split either.
/// </summary>
public static class BreakAtSpaces
{
    public static readonly IValueConverter Converter = new FuncValueConverter<string?, string?>(Apply);

    public static string? Apply(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var builder = new System.Text.StringBuilder(text.Length + 8);
        foreach (char c in text)
        {
            builder.Append(c);
            if (c is '-' or '/' or '.' or '_' or '‐' or '–') builder.Append('⁠');
        }
        return builder.ToString();
    }
}
