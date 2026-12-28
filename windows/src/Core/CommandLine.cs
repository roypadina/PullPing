using System.Text;

namespace PullPing;

/// <summary>Windows gives a program one line of text, not a list. This splits and joins it as Windows' own `CommandLineToArgvW` does.</summary>
internal static class CommandLine
{
    /// <summary>The longest line Windows starts a program with, its closing zero left out.</summary>
    internal const int Limit = 32_766;

    internal static IReadOnlyList<string> Split(string line)
    {
        var found = new List<string>();
        var i = 0;
        // The program's own name: quotes only group, a backslash is a backslash.
        if (line.Length > 0 && line[0] is not (' ' or '\t'))
        {
            var name = new StringBuilder();
            var inside = false;
            for (; i < line.Length && (inside || line[i] is not (' ' or '\t')); i++)
                if (line[i] == '"') inside = !inside; else name.Append(line[i]);
            found.Add(name.ToString());
        }
        while (true)
        {
            while (i < line.Length && line[i] is ' ' or '\t') i++;
            if (i >= line.Length) return found;
            var word = new StringBuilder();
            var quoted = false;
            while (i < line.Length && (quoted || line[i] is not (' ' or '\t')))
            {
                var slashes = 0;
                while (i < line.Length && line[i] == '\\') { slashes++; i++; }
                if (i < line.Length && line[i] == '"')
                {
                    word.Append('\\', slashes / 2);
                    if (slashes % 2 == 1) { word.Append('"'); i++; }
                    else if (quoted && i + 1 < line.Length && line[i + 1] == '"') { word.Append('"'); i += 2; }
                    else { quoted = !quoted; i++; }
                }
                else
                {
                    word.Append('\\', slashes);
                    if (slashes == 0) word.Append(line[i++]);
                }
            }
            found.Add(word.ToString());
        }
    }

    internal static string Join(IEnumerable<string> arguments) => string.Join(' ', arguments.Select(Quote));

    internal static string Quote(string argument)
    {
        if (argument.Length > 0 && !argument.Any(c => c is ' ' or '\t' or '\n' or '\v' or '"')) return argument;
        var text = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }
}
