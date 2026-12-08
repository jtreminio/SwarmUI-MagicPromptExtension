using System.Text.RegularExpressions;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

/// <summary>Reads bracketed instructions and variables, followed by optional pipe settings.</summary>
internal sealed class PromptTagOptions
{
    internal string OriginalHeader;
    internal string Instruction;
    internal string Model;
    internal string Group;
    internal bool Print = true;
    internal bool? Decision;
    internal string InlineFilter;
    internal Dictionary<string, string> Variables = new();

    internal static PromptTagOptions Parse(string header, bool indexNestedTags = false)
    {
        header ??= "";
        List<string> parts = new();
        Dictionary<int, int> nestedEnds = null;
        bool quoted = false;
        int start = 0;
        for (int i = 0; i < header.Length; i++)
        {
            if (
                header[i] == '\\'
                && i + 1 < header.Length
                && (header[i + 1] is '<' or '>' || quoted && header[i + 1] is '"' or '\\')
            )
            {
                i++;
            }
            else if (!quoted && header[i] == '<')
            {
                int tagEnd = indexNestedTags
                    ? (nestedEnds ??= PromptTagSyntax.IndexNestedTagEnds(header)).GetValueOrDefault(
                        i,
                        -1
                    )
                    : PromptTagSyntax.FindNestedTagEnd(header, i);
                if (tagEnd >= 0)
                {
                    i = tagEnd;
                }
            }
            else if (header[i] == '"')
            {
                quoted = !quoted;
            }
            else if (
                !quoted
                && (
                    header[i] == ';'
                    || parts.Count > 0
                        && header[i] == ','
                        && Regex.IsMatch(header[(i + 1)..], @"^\s*[A-Za-z_][A-Za-z0-9_.-]*\s*=")
                )
            )
            {
                parts.Add(header[start..i]);
                start = i + 1;
            }
        }
        if (quoted)
        {
            throw Invalid("Unclosed quoted value.");
        }
        parts.Add(header[start..]);
        PromptTagOptions options = new() { Instruction = parts[0].Trim() };
        foreach (string part in parts.Skip(1))
        {
            int equals = part.IndexOf('=');
            if (equals < 1)
            {
                throw Invalid("Expected name=value after each semicolon.");
            }
            string name = part[..equals].Trim();
            string value = part[(equals + 1)..].Trim();
            if (!Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_.-]*$"))
            {
                throw Invalid($"Invalid variable name '{name}'.");
            }
            if (value.StartsWith('"'))
            {
                if (!Regex.IsMatch(value, "^\"(?:\\\\.|[^\"\\\\])*\"$"))
                {
                    throw Invalid($"Invalid quoted value for '{name}'.");
                }
                value = Regex.Replace(value[1..^1], @"\\([""\\])", "$1");
            }
            else if (value.Length == 0)
            {
                throw Invalid(
                    $"Use name=\"\" for an empty value, or quote the entire value for '{name}'."
                );
            }
            if (!options.Variables.TryAdd(name, value))
            {
                throw Invalid($"Duplicate variable '{name}'.");
            }
        }
        return options;
    }

    internal static PromptTagOptions FromHeader(Match header, bool indexNestedTags = false)
    {
        var options = Parse(header.Groups[1].Value, indexNestedTags);
        options.OriginalHeader = header.Value;
        bool hasPrint = false;
        foreach (Capture item in header.Groups["pipeItem"].Captures)
        {
            string part = item.Value.Trim();
            if (part.StartsWith('"'))
            {
                if (options.InlineFilter != null)
                {
                    throw Invalid("Specify the inline post-filter list once.");
                }

                options.InlineFilter = part;
                continue;
            }
            int equals = part.IndexOf('=');
            string name = part[..equals].Trim().ToLowerInvariant();
            string value = part[(equals + 1)..].Trim();
            if (name is "model" or "group" && value.StartsWith('"'))
            {
                value = Regex.Replace(value[1..^1], @"\\([""\\])", "$1");
            }

            switch (name)
            {
                case "model":
                    if (options.Model != null)
                    {
                        throw Invalid("Duplicate model option.");
                    }

                    if (string.IsNullOrWhiteSpace(value))
                    {
                        throw Invalid("Supply a model ID or random.");
                    }

                    options.Model = value;
                    break;
                case "group":
                    if (options.Group != null || value.Length == 0)
                    {
                        throw Invalid("Supply one nonempty group name.");
                    }

                    options.Group = value;
                    break;
                case "print":
                    if (hasPrint || !bool.TryParse(value, out options.Print))
                    {
                        throw Invalid("Specify print once, as true or false.");
                    }

                    hasPrint = true;
                    break;
                case "decision":
                    if (options.Decision.HasValue || !bool.TryParse(value, out bool decision))
                    {
                        throw Invalid("Specify decision once, as true or false.");
                    }

                    options.Decision = decision;
                    break;
                default:
                    throw Invalid(
                        $"Unknown pipe option '{name}'. Use model, print, group, or decision."
                    );
            }
        }
        return options;
    }

    private static SwarmReadableErrorException Invalid(string reason) =>
        new($"MagicPrompt: invalid tag options. {reason}");
}
