using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

/// <summary>The expanded tag occurrences for one generation, in their original response-index order.</summary>
internal sealed class PromptRun
{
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

    private readonly T2IParamInput input;
    private readonly Dictionary<int, string> saved = [];
    private string layout;
    internal readonly Tag[] Tags;
    internal bool Grouped { get; }
    internal int ResponseCount { get; private set; }
    internal IEnumerable<Tag> Pending => Tags.Where(tag => tag.Needed && tag.Response is null);
    internal JObject SavedResponses => JObject.FromObject(saved);

    internal PromptRun(MatchCollection matches, T2IParamInput input, string onlyGroups)
    {
        this.input = input;
        var groups = new PromptGroups(onlyGroups);
        Tags = matches.Select((match, index) => new Tag(index, match, input, groups)).ToArray();
        Grouped = !string.IsNullOrWhiteSpace(onlyGroups) || Tags.Any(tag => tag.Options.Group != null);

        // All references point backwards, so one reverse pass includes every prerequisite.
        for (int i = Tags.Length - 1; i >= 0; i--)
        {
            if (!Tags[i].Needed) continue;
            foreach (int index in Tags[i].Dependencies) Tags[index].Needed = true;
        }
    }

    private static IEnumerable<int> BackwardReferences(string body, int position)
    {
        foreach (Match reference in PromptTagSyntax.MpresponseRegex.Matches(body))
        {
            if (int.TryParse(reference.Groups["index"].Value, out int index) && index < position)
                yield return index;
        }
    }

    // Wildcards and repeats can change the numbering even for the same raw prompt.
    internal string Layout
    {
        get
        {
            if (layout is not null) return layout;
            var tags = new JArray();
            foreach (Tag tag in Tags)
                tags.Add(new JArray(tag.Options.OriginalHeader ?? tag.Options.Instruction, PromptTagSyntax.RestoreLiteralBrackets(tag.Body, input)));
            string source = new JArray(input.ExtraMeta["original_prompt"], tags).ToString(Formatting.None);
            return layout = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        }
    }

    internal static bool IsSavedResponse(JProperty item, out int index) =>
        int.TryParse(item.Name, out index) && index >= 0
        && index.ToString(System.Globalization.CultureInfo.InvariantCulture) == item.Name && item.Value.Type == JTokenType.String;

    internal void RestoreSavedResponses(JToken payload)
    {
        const string error = "MagicPrompt: the selected image's saved responses do not match this prompt and its expanded tags.";
        if (payload is not JObject data || data["layout"]?.Type != JTokenType.String
            || (string)data["layout"] != Layout || data["responses"] is not JObject values)
            throw new SwarmReadableErrorException(error);
        foreach (var item in values.Properties())
        {
            if (!IsSavedResponse(item, out int index) || index >= Tags.Length) throw new SwarmReadableErrorException(error);
            Tags[index].Response = (string)item.Value;
            saved.Add(index, Tags[index].Response);
        }
        if (saved.Keys.Any(index => !Tags[index].Dependencies.All(saved.ContainsKey)))
            throw new SwarmReadableErrorException(error);
        ResponseCount = saved.Count;
    }

    internal void RecordResponse(Tag tag, string response, bool received)
    {
        tag.Response = response;
        ResponseCount++;
        // A fallback can feed later tags in this run. Only a fully received chain can be saved.
        if (received && tag.Dependencies.All(saved.ContainsKey)) saved[tag.Index] = response;
    }
}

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
