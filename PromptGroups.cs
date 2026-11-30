using System.Text.RegularExpressions;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

internal sealed class PromptGroups
{
    private readonly HashSet<string> included = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> excluded = new(StringComparer.OrdinalIgnoreCase);

    // Bare "none" selects an ungrouped tag. Quotes let users select literal names such as "none" or "a;b".
    private static readonly Regex Term = new(@"\G(?>\s*)(!)?(?>\s*)(?:""((?:\\.|[^""\\])*)""\s*|([^;,""]*))(?:[;,]|\z)", RegexOptions.Compiled);

    internal PromptGroups(string text)
    {
        for (int start = 0; start < (text?.Length ?? 0);)
        {
            Match term = Term.Match(text, start);
            if (!term.Success || term.Length == 0)
                throw new SwarmReadableErrorException("MagicPrompt: invalid Only Groups filter. Separate names with commas or semicolons and close any quoted name.");
            start += term.Length;
            bool quoted = term.Groups[2].Success;
            string name = quoted ? Regex.Replace(term.Groups[2].Value, @"\\([""\\])", "$1") : term.Groups[3].Value.Trim();
            if (name.Length == 0) continue;
            if (!quoted && name.Equals("none", StringComparison.OrdinalIgnoreCase)) name = null;
            (term.Groups[1].Success ? excluded : included).Add(name);
        }
    }

    internal bool Matches(string group) => !excluded.Contains(group) && (included.Count == 0 || included.Contains(group));
}
