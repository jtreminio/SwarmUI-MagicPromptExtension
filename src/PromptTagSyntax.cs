using System.Collections.Immutable;
using System.Text.RegularExpressions;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace MagicPromptExtension;

/// <summary>Protects literal angle brackets while Swarm expands tags inside MagicPrompt content.</summary>
internal static class PromptTagSyntax
{
    private const string QuotedValue = @"""(?:\\.|[^""\\])*""";
    private const string QuotedFilter = @"""[^""]+""";
    private const string FilterList = QuotedFilter + @"(?:\s*,\s*" + QuotedFilter + ")*";
    internal static readonly Regex QuotedFilterRegex = new(QuotedFilter, RegexOptions.Compiled);

    // Post-filters use literal backslashes. Only quoted assignment values have escapes.
    private const string PipeItem =
        @"(?<pipeItem>\s*(?:"
        + FilterList
        + @"\s*|[\w-]+\s*=(?:\s*"
        + QuotedValue
        + @"\s*|[^;:""<>|]*)))";

    private const string MppromptHeader =
        @"<mpprompt(?:\[((?:[^""\[\]]|""(?:\\.|[^""\\])*""|(?<optionBracket>\[)|(?<-optionBracket>\]))*(?(optionBracket)(?!)))\])?(?:\|"
        + PipeItem
        + "(?:;"
        + PipeItem
        + @")*)?:";
    internal static readonly Regex MppromptHeaderRegex = new(
        MppromptHeader,
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    // Group 1 = optional encoded inline filter, Group 2 = optional user-facing inline filters,
    // Both <mpresponse:N> and <mpresponse[N]> capture the original zero-based index.
    internal static readonly Regex MpresponseRegex = new(
        @"<mpresponse(?:\[([^\]]+)\])?(?:\|\s*("
            + FilterList
            + @"\s*))?:(?<index>\d+)>|<mpresponse\[(?<index>\d+)\]>",
        RegexOptions.Compiled
    );
    private const string InlinePostFilterTokenPrefix = "__mp_inline_post_filter__";

    // Capture the prefix for either grammar when locating children inside another tag.
    private const string TagName = @"[a-zA-Z][a-zA-Z0-9_-]*";
    private const string SwarmHeader =
        "<"
        + TagName
        + @"(?:\[(?:[^\[\]]|(?<bracket>\[)|(?<-bracket>\]))*(?(bracket)(?!))\])?(?::|(?=>))";
    internal static readonly Regex TagHeaderRegex = new(
        @"\G(?=<(" + TagName + "))(?:(?i:" + MppromptHeader + ")|" + SwarmHeader + ")",
        RegexOptions.Compiled
    );
    private static readonly Regex GreaterThanEmoteRegex = new(
        @"\G>[:;=8xX][-^']?[()\[\]DPp/\\|oO]",
        RegexOptions.Compiled
    );
    private const string LiteralEscapeKey = "mp_literal_escape";
    private const string ParsedPromptsKey = "mp_parsed_prompts";
    private const string TagOptionsKey = "mp_tag_options";
    private const string TagVariablesKey = "mp_tag_variables";
    private const string ExplicitMppromptClose = "></mpprompt>";

    internal static string StripResponseReferences(string text) =>
        MpresponseRegex.Replace(text, "");

    internal static string ProtectResponseFilters(string prompt)
    {
        return MpresponseRegex.Replace(
            prompt,
            match =>
            {
                if (!match.Groups[2].Success)
                {
                    return match.Value;
                }

                string filter = Convert.ToBase64String(
                    Encoding.UTF8.GetBytes(match.Groups[2].Value)
                );
                return $"<mpresponse[{InlinePostFilterTokenPrefix}{filter}]:{match.Groups["index"].Value}>";
            }
        );
    }

    internal static string ReadResponseFilter(Match reference)
    {
        string parameter = reference.Groups[1].Value;
        if (parameter.StartsWith(InlinePostFilterTokenPrefix, StringComparison.Ordinal))
        {
            try
            {
                return Encoding.UTF8.GetString(
                    Convert.FromBase64String(parameter[InlinePostFilterTokenPrefix.Length..])
                );
            }
            catch (FormatException)
            {
                // An unrecognized token can still have a user-facing inline filter.
            }
        }
        return reference.Groups[2].Value;
    }

    internal static void ValidateHeaders(string prompt)
    {
        int end = 0;
        foreach (Match opening in Regex.Matches(prompt, @"<mpprompt[\[|]", RegexOptions.IgnoreCase))
        {
            if (opening.Index < end)
            {
                continue;
            }
            Match header = MppromptHeaderRegex.Match(prompt, opening.Index);
            if (!header.Success || header.Index != opening.Index)
            {
                throw new SwarmReadableErrorException(
                    "MagicPrompt: invalid tag options. Close the bracket and any quoted value, "
                        + "then add ':' before the prompt."
                );
            }
            end = header.Index + header.Length;
        }
    }

    /// <summary>
    /// Accepts &gt;&lt;/mpprompt&gt; for ambiguous content, otherwise keeps the first closing bracket
    /// that is not part of an emote. Registered nested tags retain their delimiters.
    /// </summary>
    internal static string ProtectLiteralBrackets(string prompt, T2IParamInput input)
    {
        string escape = input.ExtraMeta.TryGetValue(LiteralEscapeKey, out object existing)
            ? (string)existing
            : $"__mp_literal_{Guid.NewGuid():N}_";
        StringBuilder result = new();
        int start = 0;
        foreach (Match header in MppromptHeaderRegex.Matches(prompt))
        {
            if (header.Index < start)
            {
                continue;
            }
            int contentStart = header.Index + header.Length;
            int end = FindMppromptEnd(prompt, contentStart, out int closingLength);
            if (end < 0)
            {
                continue;
            }
            result.Append(prompt, start, contentStart - start);
            ProtectContent(prompt, contentStart, end, escape, result);
            result.Append('>');
            start = end + closingLength;
        }
        result.Append(prompt, start, prompt.Length - start);
        string protectedPrompt = result.ToString();
        if (protectedPrompt != prompt)
        {
            input.ExtraMeta[LiteralEscapeKey] = escape;
        }
        return protectedPrompt;
    }

    internal static int FindMppromptEnd(
        string prompt,
        int start,
        out int closingLength,
        Dictionary<int, int> nestedEnds = null
    )
    {
        int end = -1;
        closingLength = 1;
        for (int i = start; i < prompt.Length; i++)
        {
            if (prompt[i] == '\\' && i + 1 < prompt.Length && prompt[i + 1] is '<' or '>')
            {
                i++;
            }
            else if (prompt[i] == '<')
            {
                if (
                    prompt.AsSpan(i).StartsWith("<mpprompt", StringComparison.OrdinalIgnoreCase)
                    && MppromptHeaderRegex.Match(prompt, i) is { Success: true } nextPrompt
                    && nextPrompt.Index == i
                )
                {
                    break;
                }
                int nestedEnd = nestedEnds?.GetValueOrDefault(i, -1) ?? FindNestedTagEnd(prompt, i);
                if (nestedEnd >= 0)
                {
                    i = nestedEnd;
                }
            }
            else if (prompt[i] == '>')
            {
                if (
                    prompt
                        .AsSpan(i)
                        .StartsWith(ExplicitMppromptClose, StringComparison.OrdinalIgnoreCase)
                )
                {
                    closingLength = ExplicitMppromptClose.Length;
                    return i;
                }
                if (end < 0 && !IsGreaterThanEmote(prompt, i))
                {
                    end = i;
                }
            }
        }
        return end;
    }

    internal static bool IsGreaterThanEmote(string prompt, int index)
    {
        Match emote = GreaterThanEmoteRegex.Match(prompt, index);
        return emote.Success && emote.Index == index;
    }

    internal static bool IsRegisteredPrefix(string prefix)
    {
        prefix = prefix.ToLowerInvariant();
        return T2IPromptHandling.PromptTagBasicProcessors.ContainsKey(prefix)
            || T2IPromptHandling.PromptTagProcessors.ContainsKey(prefix)
            || T2IPromptHandling.PromptTagPostProcessors.ContainsKey(prefix)
            || PromptRegion.CustomPartPrefixes.Contains(prefix)
            || prefix == "mporiginal";
    }

    /// <summary>
    /// Index nested delimiters once for live inspection, including partially typed and unclosed tags.
    /// </summary>
    internal static Dictionary<int, int> IndexNestedTagEnds(string prompt)
    {
        Dictionary<int, int> ends = new();
        // next[i] is the first closing delimiter visible to a caller scanning from i.
        // A complete child hides its delimiters. An incomplete child leaves them visible.
        int[] next = new int[prompt.Length + 1];
        next[^1] = -1;
        for (int i = prompt.Length - 1; i >= 0; i--)
        {
            next[i] = next[i + 1];
            if (prompt[i] == '\\' && i + 1 < prompt.Length && prompt[i + 1] is '<' or '>')
            {
                next[i] = next[i + 2];
            }
            else if (prompt[i] == '>' && !IsGreaterThanEmote(prompt, i))
            {
                next[i] = i;
            }
            else if (prompt[i] == '<')
            {
                Match header = TagHeaderRegex.Match(prompt, i);
                if (header.Success && IsRegisteredPrefix(header.Groups[1].Value))
                {
                    int close = next[i + header.Length];
                    ends[i] = close;
                    if (close >= 0)
                    {
                        next[i] = next[close + 1];
                    }
                }
            }
        }
        return ends;
    }

    internal static int FindNestedTagEnd(string prompt, int start, int depth = 0)
    {
        if (depth > 1000)
        {
            return -1;
        }
        Match header = TagHeaderRegex.Match(prompt, start);
        if (!header.Success || !IsRegisteredPrefix(header.Groups[1].Value))
        {
            return -1;
        }
        for (int i = start + header.Length; i < prompt.Length; i++)
        {
            if (prompt[i] == '\\' && i + 1 < prompt.Length && prompt[i + 1] is '<' or '>')
            {
                i++;
            }
            else if (prompt[i] == '<')
            {
                int nestedEnd = FindNestedTagEnd(prompt, i, depth + 1);
                if (nestedEnd >= 0)
                {
                    i = nestedEnd;
                }
            }
            else if (prompt[i] == '>' && !IsGreaterThanEmote(prompt, i))
            {
                return i;
            }
        }
        return -1;
    }

    private static void ProtectContent(
        string prompt,
        int start,
        int end,
        string escape,
        StringBuilder result
    )
    {
        for (int i = start; i < end; i++)
        {
            if (prompt[i] == '\\' && i + 1 < end && prompt[i + 1] is '<' or '>')
            {
                result.Append(escape).Append(prompt[++i] == '<' ? "lt__" : "gt__");
            }
            else if (prompt[i] == '<')
            {
                int nestedEnd = FindNestedTagEnd(prompt, i);
                if (nestedEnd >= 0 && nestedEnd < end)
                {
                    Match header = TagHeaderRegex.Match(prompt, i);
                    result.Append(header.Value);
                    ProtectContent(prompt, i + header.Length, nestedEnd, escape, result);
                    result.Append('>');
                    i = nestedEnd;
                }
                else
                {
                    result.Append(escape).Append("lt__");
                }
            }
            else if (prompt[i] == '>')
            {
                result.Append(escape).Append("gt__");
            }
            else
            {
                result.Append(prompt[i]);
            }
        }
    }

    internal static string RestoreLiteralBrackets(string text, T2IParamInput input)
    {
        if (
            input.ExtraMeta.TryGetValue(LiteralEscapeKey, out object value)
            && value is string escape
        )
        {
            return text.Replace(escape + "lt__", "<").Replace(escape + "gt__", ">");
        }
        return text;
    }

    /// <summary>
    /// Expands a local assignment once, using the same literal-bracket protection as prompt content.
    /// </summary>
    internal static string ParseVariableValue(
        string text,
        T2IPromptHandling.PromptTagContext context
    )
    {
        string escape = context.Input.ExtraMeta.TryGetValue(LiteralEscapeKey, out object value)
            ? (string)value
            : $"__mp_literal_{Guid.NewGuid():N}_";
        StringBuilder protectedValue = new();
        ProtectContent(text, 0, text.Length, escape, protectedValue);
        string protectedText = protectedValue.ToString();
        if (protectedText != text)
        {
            context.Input.ExtraMeta[LiteralEscapeKey] = escape;
        }
        return context.Parse(protectedText);
    }

    internal static void ClearParsingState(T2IParamInput input)
    {
        input.ExtraMeta.Remove(LiteralEscapeKey);
        input.ExtraMeta.Remove(ParsedPromptsKey);
        input.ExtraMeta.Remove(TagVariablesKey);
        input.ExtraMeta.Remove(TagOptionsKey);
    }

    // Swarm accepts bracket pre-data. Keep the parsed header opaque during wildcard and batch expansion.
    internal static string StoreOptions(PromptTagOptions options, T2IParamInput input)
    {
        var headers =
            input.ExtraMeta.GetValueOrDefault(TagOptionsKey)
                as ImmutableDictionary<string, PromptTagOptions>
            ?? ImmutableDictionary<string, PromptTagOptions>.Empty;
        string token = $"__mp_options_{Guid.NewGuid():N}__";
        input.ExtraMeta[TagOptionsKey] = headers.Add(token, options);
        return token;
    }

    internal static PromptTagOptions ReadOptions(string preData, T2IParamInput input)
    {
        return
            preData != null
            && input.ExtraMeta.GetValueOrDefault(TagOptionsKey)
                is ImmutableDictionary<string, PromptTagOptions> headers
            && headers.TryGetValue(preData, out var options)
            ? options
            : PromptTagOptions.Parse(preData);
    }

    internal static void SaveTagVariables(
        string token,
        Dictionary<string, string> variables,
        T2IParamInput input
    )
    {
        if (
            !input.ExtraMeta.TryGetValue(TagVariablesKey, out object value)
            || value is not Dictionary<string, Dictionary<string, string>> snapshots
        )
        {
            snapshots = new();
            input.ExtraMeta[TagVariablesKey] = snapshots;
        }
        snapshots[token] = variables.ToDictionary(
            pair => pair.Key,
            pair => RestoreLiteralBrackets(pair.Value, input)
        );
    }

    internal static IReadOnlyDictionary<string, string> GetTagVariables(
        string token,
        T2IParamInput input
    )
    {
        return
            input.ExtraMeta.TryGetValue(TagVariablesKey, out object value)
            && value is Dictionary<string, Dictionary<string, string>> snapshots
            && snapshots.TryGetValue(token, out var variables)
            ? variables
            : null;
    }

    /// <summary>Keeps expanded wildcard/variable text opaque until the late LLM handler reads it.</summary>
    internal static string EncodeParsedPrompt(string text, T2IParamInput input)
    {
        var encodedPrompts =
            input.ExtraMeta.GetValueOrDefault(ParsedPromptsKey)
                as ImmutableDictionary<string, string>
            ?? ImmutableDictionary<string, string>.Empty;
        if (encodedPrompts.ContainsKey(text))
        {
            return text;
        }
        string encoded = $"__mp_parsed_prompt_{Guid.NewGuid():N}__";
        // Batch inputs share ExtraMeta values through a shallow copy. Replace the map on this input only.
        input.ExtraMeta[ParsedPromptsKey] = encodedPrompts.Add(encoded, text);
        return encoded;
    }

    // Keep escaped brackets protected until response references have been resolved.
    internal static string DecodeParsedPrompt(string text, T2IParamInput input)
    {
        if (
            input.ExtraMeta.TryGetValue(ParsedPromptsKey, out object value)
            && value is ImmutableDictionary<string, string> encodedPrompts
            && encodedPrompts.TryGetValue(text, out string decoded)
        )
        {
            return decoded;
        }
        return text;
    }

    /// <summary>Restores tokens in prompt fields that the late LLM handler does not process.</summary>
    internal static string RestoreParsedPrompts(string text, T2IParamInput input)
    {
        if (
            input.ExtraMeta.TryGetValue(ParsedPromptsKey, out object value)
            && value is ImmutableDictionary<string, string> encodedPrompts
        )
        {
            foreach (var pair in encodedPrompts)
            {
                text = text.Replace(pair.Key, pair.Value);
            }
        }
        if (
            input.ExtraMeta.GetValueOrDefault(TagOptionsKey)
            is ImmutableDictionary<string, PromptTagOptions> headers
        )
        {
            foreach (var (token, options) in headers)
            {
                text = text.Replace($"<mpprompt[{token}]:", options.OriginalHeader);
            }
        }
        return RestoreLiteralBrackets(text, input);
    }
}
