using System.Text;
using System.Text.RegularExpressions;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

internal sealed class TakePromptDocument
{
    internal const string SetterPrefix = "mptakesetvar";
    private static readonly Regex VariableRegex = new(@"<(?:var:(?<name>[^<>]+)|var\[(?<name>[^\[\]]+)\])>", RegexOptions.IgnoreCase);
    private static readonly Regex SetterRegex = new(@"\G<setvar\[([^\[\]]+)\]:", RegexOptions.IgnoreCase);
    private static readonly HashSet<string> ExpandableTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "random", "alternate", "alt", "fromto", "weight", "wildcard", "wc", "repeat",
        "setvar", "var", "setmacro", "macro", "comment", "mpresponse", "mporiginal",
    };
    private static readonly HashSet<string> CoreSections = new(StringComparer.OrdinalIgnoreCase)
    {
        "base", "refiner", "pixeldecoder", "video", "videoswap", "edit", "region", "segment", "object", "clear", "extend", "audio",
        "videoclip", "videostages", "videoaudio",
    };

    internal sealed record Tag(int Start, int Body, int End, int Index, string Options, bool TopLevel);
    private sealed record Section(int Start, int Body, bool IsAudio);
    private readonly string _source;
    private readonly List<Section> _sections = [new(0, 0, false)];
    private readonly List<Tag> _prompts = [];
    private readonly List<Tag> _setters = [];
    private readonly List<(int Start, int End, string Prefix)> _generationTags = [];
    private readonly Dictionary<string, string> _sectionMarkers = [];

    internal string Token { get; } = $"__mp_take_{Guid.NewGuid():N}_";
    internal string AudioStart => Token + "audio_start__";
    internal string AudioEnd => Token + "audio_end__";
    internal string PromptNumber(int index) => Token + index + "__";

    internal TakePromptDocument(string source)
    {
        _source = source;
        Scan(0, source.Length, true);
    }

    private void Scan(int start, int end, bool topLevel)
    {
        for (int i = start; i < end; i++)
        {
            if (_source[i] == '\\' && i + 1 < end && _source[i + 1] is '<' or '>')
            {
                i++;
                continue;
            }
            if (_source[i] != '<')
            {
                continue;
            }
            if (_source.AsSpan(i).StartsWith("<mpprompt", StringComparison.OrdinalIgnoreCase)
                && PromptTagSyntax.MppromptHeaderRegex.Match(_source, i) is { Success: true } mp && mp.Index == i)
            {
                int body = i + mp.Length;
                int close = PromptTagSyntax.FindMppromptEnd(_source, body, out int closeLength);
                if (close >= body && close + closeLength <= end)
                {
                    _prompts.Add(new(i, body, close + closeLength, _prompts.Count, mp.Groups[1].Value, topLevel));
                    i = close + closeLength - 1;
                    continue;
                }
            }
            Match header = PromptTagSyntax.TagHeaderRegex.Match(_source, i);
            if (!header.Success || header.Index != i)
            {
                continue;
            }
            string prefix = header.Groups[1].Value;
            bool magicSection = (prefix.Equals("mpprompt", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("mpresponse", StringComparison.OrdinalIgnoreCase)) && _source[i + header.Length] == '>';
            bool isSection = magicSection || CoreSections.Contains(prefix) || (PromptRegion.CustomPartPrefixes.Contains(prefix.ToLowerInvariant())
                && !prefix.Equals("mpprompt", StringComparison.OrdinalIgnoreCase)
                && !prefix.Equals("mpresponse", StringComparison.OrdinalIgnoreCase));
            int tagEnd = PromptTagSyntax.FindNestedTagEnd(_source, i);
            if (topLevel && isSection)
            {
                if (tagEnd < 0)
                {
                    tagEnd = _source.IndexOf('>', i);
                }
                if (tagEnd >= i && tagEnd < end)
                {
                    _sections.Add(new(i, tagEnd + 1, _source.AsSpan(i, tagEnd + 1 - i).Equals("<videoaudio>", StringComparison.OrdinalIgnoreCase)));
                    i = tagEnd;
                }
                continue;
            }
            if (tagEnd < 0 || tagEnd >= end)
            {
                continue;
            }
            if (topLevel && SetterRegex.Match(_source, i) is { Success: true } setter && setter.Index == i)
            {
                _setters.Add(new(i, i + setter.Length, tagEnd + 1, _setters.Count, setter.Groups[1].Value, topLevel));
            }
            if (!ExpandableTags.Contains(prefix))
            {
                _generationTags.Add((i, tagEnd + 1, prefix.ToLowerInvariant()));
            }
            Scan(i + header.Length, tagEnd, false);
            i = tagEnd;
        }
    }

    internal string Select(bool audio, IReadOnlyDictionary<int, string> frozenSetters, IReadOnlyDictionary<int, string> frozenResponses,
        Func<string, IEnumerable<string>> references,
        Func<string, string> readInstruction)
    {
        var selectedPrompts = new HashSet<int>();
        var selectedSetters = new HashSet<int>();
        if (audio)
        {
            void IncludeVariable(string name, int position)
            {
                Tag setter = _setters.LastOrDefault(tag => tag.Start < position && tag.Options.Split(',')[0] == name);
                if (setter is not null && selectedSetters.Add(setter.Index))
                {
                    ReferencesIn(_source[setter.Body..setter.End], setter.Body, _prompts.Count, variableLimit: setter.Start);
                }
            }

            void ReferencesIn(string text, int start, int maxOrdinal, HashSet<string> localNames = null, int variableLimit = int.MaxValue)
            {
                if (_prompts.Count > 0 && text.Contains("<mporiginal>"))
                {
                    IncludePrompt(_prompts[0]);
                }
                foreach (Match variable in VariableRegex.Matches(text))
                {
                    string name = variable.Groups["name"].Value;
                    if (localNames?.Contains(name) != true)
                    {
                        IncludeVariable(name, Math.Min(start + variable.Index, variableLimit));
                    }
                }
                foreach (string reference in references(text))
                {
                    if (int.TryParse(reference, out int ordinal) && ordinal >= 0 && ordinal < maxOrdinal)
                    {
                        IncludePrompt(_prompts[ordinal]);
                    }
                }
            }

            void IncludePrompt(Tag tag)
            {
                if (!selectedPrompts.Add(tag.Index))
                {
                    return;
                }
                var options = PromptTagOptions.Parse(tag.Options);
                var localNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (name, value) in options.Variables)
                {
                    ReferencesIn(value, tag.Start, tag.Index, localNames);
                    localNames.Add(name);
                }
                ReferencesIn(_source[tag.Body..tag.End], tag.Body, tag.Index, localNames);
                foreach (string name in VariablesIn(readInstruction(options.Instruction)).Where(name => !localNames.Contains(name)))
                {
                    IncludeVariable(name, tag.Start);
                }
            }

            foreach (var (section, end) in Sections().Where(item => item.Section.IsAudio))
            {
                int start = section.Body;
                foreach (Tag tag in _prompts.Where(tag => tag.Start >= section.Body && tag.Start < end))
                {
                    ReferencesIn(_source[start..tag.Start], start, _prompts.Count);
                    IncludePrompt(tag);
                    start = tag.End;
                }
                ReferencesIn(_source[start..end], start, _prompts.Count);
            }
        }

        StringBuilder selected = new();
        foreach (var (section, end) in Sections())
        {
            if (section.IsAudio == audio)
            {
                if (audio)
                {
                    selected.Append(AudioStart);
                }
                else
                {
                    if (section.Start < section.Body)
                    {
                        string marker = Token + $"section_{_sectionMarkers.Count}__";
                        _sectionMarkers.Add(marker, _source[section.Start..section.Body]);
                        selected.Append(marker);
                    }
                }
                AppendSource(selected, section.Body, end, false, frozenSetters, frozenResponses, preserveGenerationTags: !audio);
                if (audio)
                {
                    selected.Append(AudioEnd);
                }
            }
            else
            {
                foreach (Tag setter in _setters.Where(tag => tag.Start >= section.Body && tag.Start < end
                    && (audio ? selectedSetters.Contains(tag.Index) : frozenSetters.ContainsKey(tag.Index))))
                {
                    AppendSource(selected, setter.Start, setter.End, true, frozenSetters, frozenResponses);
                }
            }
        }
        return selected.ToString();
    }

    internal string ReadCall(int ordinal, IReadOnlyDictionary<int, string> frozenSetters, IReadOnlyDictionary<int, string> frozenResponses)
    {
        if (ordinal < 0 || ordinal >= _prompts.Count)
        {
            return null;
        }
        Tag tag = _prompts[ordinal];
        if (IsAudio(tag.Start))
        {
            return null;
        }
        if (!tag.TopLevel)
        {
            throw new SwarmReadableErrorException($"MagicPrompt tag #{ordinal} is nested in another prompt tag. Move the shared tag to the top level to resolve it in the audio phase.");
        }
        StringBuilder source = new();
        AppendSource(source, tag.Start, tag.End, false, frozenSetters, frozenResponses);
        return source.ToString();
    }

    internal Dictionary<string, string> VariablesBeforeCall(int ordinal, Dictionary<string, string> inherited,
        IReadOnlyDictionary<int, string> capturedValues)
    {
        var result = new Dictionary<string, string>(inherited);
        foreach (var declarations in _setters.Where(tag => capturedValues.ContainsKey(tag.Index))
            .GroupBy(tag => tag.Options.Split(',')[0]))
        {
            Tag declaration = declarations.LastOrDefault(tag => tag.Start < _prompts[ordinal].Start);
            if (declaration is null)
            {
                result.Remove(declarations.Key);
            }
            else
            {
                result[declarations.Key] = capturedValues[declaration.Index];
            }
        }
        return result;
    }

    private static readonly Regex GeneratedTagRegex = new(@"<([a-z][a-z0-9_-]*)(?=[\[:>/|])", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string FindExecutableTag(string text)
    {
        foreach (Match tag in GeneratedTagRegex.Matches(text ?? ""))
        {
            string name = tag.Groups[1].Value;
            if (PromptTagSyntax.IsRegisteredPrefix(name) || CoreSections.Contains(name))
            {
                return name;
            }
        }
        return null;
    }

    internal bool IsPromptOrdinal(int index) => index >= 0 && index < _prompts.Count;
    internal bool IsSetterOrdinal(int index) => index >= 0 && index < _setters.Count;

    internal string RestoreSections(string prompt)
    {
        foreach (var (token, marker) in _sectionMarkers)
        {
            prompt = prompt.Replace(token, marker);
        }
        return prompt;
    }

    private void AppendSource(StringBuilder target, int start, int end, bool dependency,
        IReadOnlyDictionary<int, string> frozenSetters, IReadOnlyDictionary<int, string> frozenResponses,
        bool preserveGenerationTags = false)
    {
        var setters = _setters.Where(tag => tag.Start >= start && tag.End <= end).ToArray();
        var edits = _prompts.Where(tag => tag.Start >= start && tag.End <= end
                && !setters.Any(setter => setter.Start < tag.Start && setter.End >= tag.End && frozenSetters.ContainsKey(setter.Index)))
            .Select(tag =>
            {
                bool frozen = frozenResponses.ContainsKey(tag.Index);
                return (At: tag.Body, Length: frozen ? tag.End - tag.Body : 0, Text: PromptNumber(tag.Index) + (frozen ? ">" : ""));
            })
            .Concat(setters.Select(tag =>
            {
                bool frozen = frozenSetters.ContainsKey(tag.Index);
                return (At: tag.Start, Length: (frozen ? tag.End : tag.Body) - tag.Start,
                    Text: $"<{SetterPrefix}[{Token},{tag.Index},{(dependency ? "false" : "true")},{tag.Options}]:" + (frozen ? ">" : ""));
            }));
        if (preserveGenerationTags)
        {
            var generationEdits = _generationTags.Where(tag => tag.Start >= start && tag.End <= end
                && !setters.Any(setter => setter.Start < tag.Start && setter.End >= tag.End))
                .SelectMany(tag => tag.Prefix is "param" or "lora"
                    ? new[] { PreserveText(tag.Start, tag.Start + 1), PreserveText(tag.End - 1, tag.End) }
                    : new[] { PreserveText(tag.Start, tag.End) });
            edits = edits.Concat(generationEdits);
        }
        foreach (var edit in edits.OrderBy(edit => edit.At))
        {
            if (edit.At < start)
            {
                continue;
            }
            target.Append(_source.AsSpan(start, edit.At - start));
            target.Append(edit.Text);
            start = edit.At + edit.Length;
        }
        target.Append(_source.AsSpan(start, end - start));
    }

    private (int At, int Length, string Text) PreserveText(int start, int end)
    {
        string marker = Token + $"generation_{_sectionMarkers.Count}__";
        _sectionMarkers.Add(marker, _source[start..end]);
        return (start, end - start, marker);
    }

    private IEnumerable<(Section Section, int End)> Sections()
    {
        for (int i = 0; i < _sections.Count; i++)
        {
            yield return (_sections[i], i + 1 < _sections.Count ? _sections[i + 1].Start : _source.Length);
        }
    }

    private bool IsAudio(int position) => Sections().Any(item => item.Section.IsAudio && position >= item.Section.Body && position < item.End);

    private static IEnumerable<string> VariablesIn(string text) => VariableRegex.Matches(text ?? "").Select(match => match.Groups["name"].Value);
}
