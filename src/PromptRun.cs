using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace MagicPromptExtension;

/// <summary>
/// The expanded tag occurrences for one generation, in their original response-index order.
/// </summary>
internal sealed class PromptRun
{
    // After Swarm expansion only the optional header token and the body remain.
    private static readonly Regex ExpandedTag = new(
        @"<mpprompt(?:\[([^\]]+)\])?:((?:[^<>]|<[^>]*>)+)>",
        RegexOptions.Compiled
    );

    internal sealed class Tag
    {
        internal readonly int Index;
        internal readonly Match Source;
        internal readonly PromptTagOptions Options;
        internal readonly string Body;
        internal readonly IReadOnlyDictionary<string, string> Variables;
        internal readonly int[] Dependencies;
        internal bool Needed;
        internal string Response;

        internal Tag(int index, Match source, T2IParamInput input, PromptGroups groups)
        {
            Index = index;
            Source = source;
            Options = PromptTagSyntax.ReadOptions(source.Groups[1].Value, input);
            string token = source.Groups[2].Value;
            Body = PromptTagSyntax.DecodeParsedPrompt(token, input);
            Variables = PromptTagSyntax.GetTagVariables(token, input);
            Dependencies = BackwardReferences(Body, index).ToArray();
            Needed = groups.Matches(Options.Group);
        }
    }

    private readonly string prompt;
    private readonly T2IParamInput input;
    private readonly Tag[] tags;
    private readonly Dictionary<int, string> saved = [];
    private string layout;
    private int responseCount;
    internal bool Grouped { get; }

    internal static PromptRun FromExpandedPrompt(string prompt, T2IParamInput input)
    {
        var matches = ExpandedTag.Matches(prompt);
        return matches.Count == 0 ? null : new PromptRun(prompt, matches, input);
    }

    private PromptRun(string prompt, MatchCollection matches, T2IParamInput input)
    {
        this.prompt = prompt;
        this.input = input;
        input.ExtraMeta.TryAdd("original_prompt", prompt);
        string onlyGroups = input.Get(MagicPromptExtension.OnlyGroups, "");
        var groups = new PromptGroups(onlyGroups);
        tags = matches.Select((match, index) => new Tag(index, match, input, groups)).ToArray();
        Grouped =
            !string.IsNullOrWhiteSpace(onlyGroups) || tags.Any(tag => tag.Options.Group != null);

        // All references point backwards, so one reverse pass includes every prerequisite.
        for (int i = tags.Length - 1; i >= 0; i--)
        {
            if (!tags[i].Needed)
            {
                continue;
            }

            foreach (int index in tags[i].Dependencies)
            {
                tags[index].Needed = true;
            }
        }
    }

    internal Tag[] PendingTags() => tags.Where(tag => tag.Needed && tag.Response is null).ToArray();

    private static IEnumerable<int> BackwardReferences(string body, int position)
    {
        foreach (Match reference in PromptTagSyntax.MpresponseRegex.Matches(body))
        {
            if (int.TryParse(reference.Groups["index"].Value, out int index) && index < position)
            {
                yield return index;
            }
        }
    }

    // Wildcards and repeats can change the numbering even for the same raw prompt.
    private string Layout
    {
        get
        {
            if (layout is not null)
            {
                return layout;
            }

            var expanded = new JArray();
            foreach (Tag tag in tags)
            {
                expanded.Add(
                    new JArray(
                        tag.Options.OriginalHeader ?? tag.Options.Instruction,
                        PromptTagSyntax.RestoreLiteralBrackets(tag.Body, input)
                    )
                );
            }

            string source = new JArray(input.ExtraMeta["original_prompt"], expanded).ToString(
                Formatting.None
            );
            return layout = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        }
    }

    internal static bool IsSavedResponse(JProperty item, out int index) =>
        int.TryParse(item.Name, out index)
        && index >= 0
        && index.ToString(System.Globalization.CultureInfo.InvariantCulture) == item.Name
        && item.Value.Type == JTokenType.String;

    internal void RestoreSavedResponses(JToken payload)
    {
        const string error =
            "MagicPrompt: the selected image's saved responses do not match this prompt and its expanded tags.";
        if (
            payload is not JObject data
            || data["layout"]?.Type != JTokenType.String
            || (string)data["layout"] != Layout
            || data["responses"] is not JObject values
        )
        {
            throw new SwarmReadableErrorException(error);
        }

        foreach (var item in values.Properties())
        {
            if (!IsSavedResponse(item, out int index) || index >= tags.Length)
            {
                throw new SwarmReadableErrorException(error);
            }

            tags[index].Response = (string)item.Value;
            saved.Add(index, tags[index].Response);
        }
        if (saved.Keys.Any(index => !tags[index].Dependencies.All(saved.ContainsKey)))
        {
            throw new SwarmReadableErrorException(error);
        }

        responseCount = saved.Count;
    }

    internal void RecordResponse(Tag tag, string response, bool received)
    {
        tag.Response = response;
        responseCount++;
        // A fallback can feed later tags in this run. Only a fully received chain can be saved.
        if (received && tag.Dependencies.All(saved.ContainsKey))
        {
            saved[tag.Index] = response;
        }
    }

    internal void SaveResponses()
    {
        input.ExtraMeta["mp_responses"] = JObject.FromObject(saved);
        input.ExtraMeta["mp_response_layout"] = Layout;
    }

    internal string ResolveBody(Tag tag) =>
        PromptTagSyntax.RestoreLiteralBrackets(ResolveReferences(tag.Body, tag.Index), input);

    private string ResolveReferences(string text, int? requestingTagIndex = null)
    {
        return PromptTagSyntax.MpresponseRegex.Replace(
            text,
            reference =>
            {
                if (!int.TryParse(reference.Groups["index"].Value, out int index))
                {
                    return reference.Value;
                }

                if (
                    index < (requestingTagIndex ?? tags.Length)
                    && tags[index].Response is string answer
                )
                {
                    return PromptPostFilter.ApplyInline(
                        answer,
                        PromptTagSyntax.ReadResponseFilter(reference)
                    );
                }

                if (requestingTagIndex is null)
                {
                    return "";
                }

                Logs.Error(
                    $"MagicPromptExtension.PromptHandler: <mpresponse:{index}> references future "
                        + $"mpprompt (only {responseCount} responses available)"
                );
                return $"[ERROR: mpresponse:{index} not yet available]";
            }
        );
    }

    internal string RenderWithoutModel(Func<string, string> applyGlobalFilter)
    {
        StringBuilder result = new();
        int start = 0;
        foreach (Tag tag in tags)
        {
            result.Append(PromptTagSyntax.StripResponseReferences(prompt[start..tag.Source.Index]));
            if (tag.Needed)
            {
                string body = PromptTagSyntax.StripResponseReferences(tag.Body);
                result.Append(
                    applyGlobalFilter(PromptTagSyntax.RestoreLiteralBrackets(body, input))
                );
            }
            start = tag.Source.Index + tag.Source.Length;
        }
        return result.Append(PromptTagSyntax.StripResponseReferences(prompt[start..])).ToString();
    }

    internal string Render()
    {
        string original = PromptTagSyntax.RestoreLiteralBrackets(tags[0].Body, input);
        StringBuilder result = new();
        int start = 0;
        bool previousPrinted = false;
        foreach (Tag tag in tags)
        {
            bool print = tag.Response is not null && tag.Options.Print;
            AppendGap(tag.Source.Index, print);
            if (print)
            {
                result.Append(tag.Response.Trim());
            }

            start = tag.Source.Index + tag.Source.Length;
            previousPrinted = print;
        }
        AppendGap(prompt.Length, false);
        return result.ToString();

        // Only source gaps contain active placeholders. Insert original and response text verbatim.
        void AppendGap(int end, bool nextPrinted)
        {
            string gap = prompt[start..end];
            if (previousPrinted)
            {
                gap = Regex.Replace(gap, @"\A[\r\n]+", OneLineBreak);
            }

            if (nextPrinted)
            {
                gap = Regex.Replace(gap, @"[\r\n]+\z", OneLineBreak);
            }

            result.Append(
                string.Join(
                    original,
                    gap.Split("<mporiginal>").Select(part => ResolveReferences(part))
                )
            );
        }
    }

    private static string OneLineBreak(Match match) =>
        match.Value.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : match.Value[..1];
}

internal sealed class PromptGroups
{
    private readonly HashSet<string> included = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> excluded = new(StringComparer.OrdinalIgnoreCase);

    // Bare "none" selects an ungrouped tag. Quotes let users select literal names such as "none" or "a;b".
    private static readonly Regex Term = new(
        @"\G(?>\s*)(!)?(?>\s*)(?:""((?:\\.|[^""\\])*)""\s*|([^;,""]*))(?:[;,]|\z)",
        RegexOptions.Compiled
    );

    internal PromptGroups(string text)
    {
        for (int start = 0; start < (text?.Length ?? 0); )
        {
            Match term = Term.Match(text, start);
            if (!term.Success || term.Length == 0)
            {
                throw new SwarmReadableErrorException(
                    "MagicPrompt: invalid Only Groups filter. Separate names with commas or "
                        + "semicolons and close any quoted name."
                );
            }

            start += term.Length;
            bool quoted = term.Groups[2].Success;
            string name = quoted
                ? Regex.Replace(term.Groups[2].Value, @"\\([""\\])", "$1")
                : term.Groups[3].Value.Trim();
            if (name.Length == 0)
            {
                continue;
            }

            if (!quoted && name.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                name = null;
            }

            (term.Groups[1].Success ? excluded : included).Add(name);
        }
    }

    internal bool Matches(string group) =>
        !excluded.Contains(group) && (included.Count == 0 || included.Contains(group));
}
