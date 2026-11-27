using System.Text;

namespace Splitter.Services;

public static class Translit
{
    private static readonly Dictionary<char, string> Map = new()
    {
        ['а'] = "a",
        ['б'] = "b",
        ['в'] = "v",
        ['г'] = "g",
        ['д'] = "d",
        ['е'] = "e",
        ['ё'] = "yo",
        ['ж'] = "zh",
        ['з'] = "z",
        ['и'] = "i",
        ['й'] = "y",
        ['к'] = "k",
        ['л'] = "l",
        ['м'] = "m",
        ['н'] = "n",
        ['о'] = "o",
        ['п'] = "p",
        ['р'] = "r",
        ['с'] = "s",
        ['т'] = "t",
        ['у'] = "u",
        ['ф'] = "f",
        ['х'] = "kh",
        ['ц'] = "ts",
        ['ч'] = "ch",
        ['ш'] = "sh",
        ['щ'] = "shch",
        ['ъ'] = "",
        ['ы'] = "y",
        ['ь'] = "",
        ['э'] = "e",
        ['ю'] = "yu",
        ['я'] = "ya"
    };

    public static string ToFilenamePart(string input)
    {
        var sb = new StringBuilder(input.Length * 2);
        foreach (var ch in input)
        {
            var lower = char.ToLowerInvariant(ch);
            if (Map.TryGetValue(lower, out var t)) sb.Append(t);
            else if (ch >= 'a' && ch <= 'z' || ch >= '0' && ch <= '9') sb.Append(ch);
            else if (ch >= 'A' && ch <= 'Z') sb.Append(char.ToLowerInvariant(ch));
            else if (ch == ' ' || ch == '-' || ch == '_' || ch == ')' || ch == '(') sb.Append('_');
        }
        var s = sb.ToString();
        while (s.Contains("__")) s = s.Replace("__", "_");
        s = s.Trim('_');
        return string.IsNullOrEmpty(s) ? "category" : s;
    }
}