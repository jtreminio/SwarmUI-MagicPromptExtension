using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Hartsy.Extensions.MagicPromptExtension.WebAPI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

public class PromptHandler
{
    // After Swarm expansion only the optional header token and the body remain.
    private static readonly Regex MppromptRegex = new(@"<mpprompt(?:\[([^\]]+)\])?:((?:[^<>]|<[^>]*>)+)>", RegexOptions.Compiled);
    private static readonly Regex InlinePostFilterRegex = new(@"""[^""]+""", RegexOptions.Compiled);
    // Group 1 = optional encoded inline filter, Group 2 = optional user-facing inline filters,
    // Both <mpresponse:N> and <mpresponse[N]> capture the original zero-based index.
    private static readonly Regex MpresponseRegex = new(@"<mpresponse(?:\[([^\]]+)\])?(?:\|\s*((?:""[^""]+""\s*)(?:,\s*""[^""]+""\s*)*))?:(?<index>\d+)>|<mpresponse\[(?<index>\d+)\]>", RegexOptions.Compiled);
    private const string InlinePostFilterTokenPrefix = "__mp_inline_post_filter__";
    private readonly PromptCache _cache;
    private readonly T2IRegisteredParam<bool> _paramUseCache;
    private readonly T2IRegisteredParam<string> _paramModelId;
    private readonly T2IRegisteredParam<string> _paramInstructions;
    private readonly T2IRegisteredParam<string> _paramPostFilter;
    private readonly T2IRegisteredParam<string> _paramThinking;
    private readonly T2IRegisteredParam<string> _paramOnError;
    private readonly T2IRegisteredParam<bool> _paramDisableLlmRequest;
    private readonly T2IRegisteredParam<bool> _paramDecisionChecks;
    private readonly T2IRegisteredParam<string> _paramDecisionQuestion;
    private readonly T2IRegisteredParam<string> _paramDecisionModelId;
    private sealed record PromptRequest(JObject SettingsResponse, int TimeoutMs, string BackendIdentity,
        bool DefaultDecisionChecks, DecisionEvaluator.Selection Decisions);

    public const string OnErrorSkip = "skip";
    public const string OnErrorFallback = "fallback";

    /// <summary>
    /// Rewrites inline filters and protects literal brackets before Swarm parses nested prompt tags.
    /// </summary>
    public static void NormalizeInlinePostFilters(T2IParamInput userInput)
    {
        var prompt = userInput.Get(T2IParamTypes.Prompt);
        if (string.IsNullOrEmpty(prompt))
        {
            return;
        }

        var normalized = NormalizePromptTags(prompt, userInput);
        if (normalized == prompt)
        {
            return;
        }

        if (!userInput.ExtraMeta.ContainsKey("original_prompt"))
        {
            userInput.ExtraMeta["original_prompt"] = prompt;
        }
        userInput.Set(T2IParamTypes.Prompt, normalized);
    }

    internal static string NormalizePromptTags(string prompt, T2IParamInput userInput)
    {
        PromptTagSyntax.ValidateHeaders(prompt);
        var normalized = PromptTagSyntax.MppromptHeaderRegex.Replace(prompt, match =>
        {
            var options = PromptTagOptions.FromHeader(match);
            if (!match.Groups["pipeItem"].Success && options.Variables.Count == 0) return match.Value;
            return $"<mpprompt[{PromptTagSyntax.StoreOptions(options, userInput)}]:";
        });

        normalized = MpresponseRegex.Replace(normalized, match =>
        {
            if (!match.Groups[2].Success)
            {
                return match.Value;
            }

            var encodedFilter = Convert.ToBase64String(Encoding.UTF8.GetBytes(match.Groups[2].Value));
            return $"<mpresponse[{InlinePostFilterTokenPrefix}{encodedFilter}]:{match.Groups["index"].Value}>";
        });

        return PromptTagSyntax.ProtectLiteralBrackets(normalized, userInput);
    }

    public PromptHandler(
        PromptCache cache,
        T2IRegisteredParam<bool> paramUseCache,
        T2IRegisteredParam<string> paramModelId,
        T2IRegisteredParam<string> paramInstructions,
        T2IRegisteredParam<string> paramPostFilter,
        T2IRegisteredParam<string> paramThinking,
        T2IRegisteredParam<string> paramOnError,
        T2IRegisteredParam<bool> paramDisableLlmRequest,
        T2IRegisteredParam<bool> paramDecisionChecks = null,
        T2IRegisteredParam<string> paramDecisionQuestion = null,
        T2IRegisteredParam<string> paramDecisionModelId = null)
    {
        _cache = cache;
        _paramUseCache = paramUseCache;
        _paramModelId = paramModelId;
        _paramInstructions = paramInstructions;
        _paramPostFilter = paramPostFilter;
        _paramThinking = paramThinking;
        _paramOnError = paramOnError;
        _paramDisableLlmRequest = paramDisableLlmRequest;
        _paramDecisionChecks = paramDecisionChecks;
        _paramDecisionQuestion = paramDecisionQuestion;
        _paramDecisionModelId = paramDecisionModelId;
    }

    /// <summary>
    /// Processes a prompt, handling all mpprompt tags by calling the LLM and replacing them with responses.
    /// </summary>
    public void ProcessPrompt(T2IParamInput userInput)
    {
        var prompt = userInput.Get(T2IParamTypes.Prompt);
        var modelId = userInput.Get(_paramModelId);
        var useCache = userInput.Get(_paramUseCache);
        var disableLlmRequest = userInput.Get(_paramDisableLlmRequest, defVal: false);
        userInput.ExtraMeta.Remove("mp_responses", out object carriedResponses);
        userInput.ExtraMeta.Remove("mp_response_layout", out object carriedLayout);

        if (userInput.ExtraMeta.Remove("mp_is_refining", out var isRefiningValue)
            && bool.TryParse(isRefiningValue as string, out var isRefining)
            && isRefining)
        {
            if (!userInput.ExtraMeta.Remove("mp_refined_prompt", out var refinedPromptValue) || refinedPromptValue is not string refinedPrompt)
            {
                throw new SwarmUserErrorException("Refine Img requires a finalized prompt in the selected image metadata.");
            }
            // Restore variables after prompt parsing so they only carry forward as metadata.
            if (userInput.ExtraMeta.Remove("mp_refined_variables", out var refinedVariablesValue) && refinedVariablesValue is string refinedVariablesJson)
            {
                userInput.ExtraMeta["mp_variables"] = JObject.Parse(refinedVariablesJson).ToObject<Dictionary<string, string>>();
            }
            FinalizePrompt(refinedPrompt, "", userInput);
            return;
        }

        var matches = MppromptRegex.Matches(prompt);

        if (matches.Count == 0)
        {
            if (userInput.ExtraMeta.Remove("mp_reuse_responses"))
                throw new SwarmReadableErrorException("MagicPrompt: the saved responses belong to a prompt with MagicPrompt tags.");
            PreserveResolvedMetadata(userInput, carriedLayout, carriedResponses);
            prompt = CleanOrphanedMpresponse(prompt);
            FinalizePrompt(ApplyGlobalPostFilter(prompt, userInput), "", userInput);
            return;
        }

        if (!userInput.ExtraMeta.ContainsKey("original_prompt"))
        {
            userInput.ExtraMeta["original_prompt"] = prompt;
        }

        string onlyGroups = userInput.Get(MagicPromptExtension.OnlyGroups, "");
        var groups = new PromptGroups(onlyGroups);
        var options = matches.Select(m => PromptTagSyntax.ReadOptions(m.Groups[1].Value, userInput)).ToArray();
        var bodies = matches.Select(m => PromptTagSyntax.DecodeParsedPrompt(m.Groups[2].Value, userInput)).ToArray();
        string original = PromptTagSyntax.RestoreLiteralBrackets(bodies[0], userInput);
        bool resuming = userInput.ExtraMeta.ContainsKey("mp_reuse_responses");
        bool missingModel = !disableLlmRequest && string.IsNullOrWhiteSpace(modelId);
        string layout = resuming ? ResponseLayout(userInput, options, bodies) : null;
        int[][] dependencies = bodies.Select((body, index) => BackwardReferences(body, index).ToArray()).ToArray();
        var saved = ReadSavedResponses(userInput, layout, dependencies);
        var responses = new Dictionary<int, string>(saved);
        bool[] needed = options.Select(o => groups.Matches(o.Group)).ToArray();

        // References can only point backwards. One reverse pass includes every transitive dependency.
        for (int i = needed.Length - 1; i >= 0; i--)
        {
            if (!needed[i] || saved.ContainsKey(i)) continue;
            foreach (int index in dependencies[i]) needed[index] = true;
        }

        if (missingModel && !resuming)
        {
            StringBuilder plain = new();
            int offset = 0;
            for (int i = 0; i < matches.Count; i++)
            {
                Match tag = matches[i];
                plain.Append(StripMpresponseTags(prompt[offset..tag.Index]));
                if (needed[i])
                {
                    string body = PromptTagSyntax.RestoreLiteralBrackets(StripMpresponseTags(bodies[i]), userInput);
                    plain.Append(ApplyGlobalPostFilter(body, userInput));
                }
                offset = tag.Index + tag.Length;
            }
            plain.Append(StripMpresponseTags(prompt[offset..]));
            FinalizePrompt(plain.ToString(), "", userInput);
            return;
        }

        var modelsUsed = new List<string>();
        var pending = Enumerable.Range(0, matches.Count).Where(i => needed[i] && !saved.ContainsKey(i)).ToArray();
        PromptRequest request = null;
        if (pending.Length > 0 && !disableLlmRequest)
        {
            if (missingModel) throw new SwarmReadableErrorException("MagicPrompt: select an MP Model ID to run the remaining tags.");
            request = PrepareRequest(userInput, pending.Select(i => options[i]));
        }
        foreach (int i in pending)
        {
            string content = PromptTagSyntax.RestoreLiteralBrackets(ResolveMpresponseReferences(bodies[i], responses, i), userInput);
            if (disableLlmRequest)
            {
                responses[i] = ApplyPostFilter(content, userInput, options[i].InlineFilter);
            }
            else
            {
                string effectiveModel = ResolveModel(options[i].Model, userInput) ?? modelId;
                modelsUsed.Add(effectiveModel);
                var variables = PromptTagSyntax.GetTagVariables(matches[i].Groups[2].Value, userInput);
                string response = GetLlmResponse(content, userInput, options[i], effectiveModel, useCache, i,
                    matches[i].Value, variables, request, out bool received);
                if (response is null) return; // Skip If matched.
                responses[i] = response;
                if (received && dependencies[i].All(saved.ContainsKey)) saved[i] = response;
            }
        }

        RecordModelsUsed(userInput, modelsUsed);
        if (resuming || (!disableLlmRequest && (!string.IsNullOrWhiteSpace(onlyGroups) || options.Any(o => o.Group != null))))
        {
            userInput.ExtraMeta["mp_responses"] = JObject.FromObject(saved);
            userInput.ExtraMeta["mp_response_layout"] = layout ?? ResponseLayout(userInput, options, bodies);
        }

        // Replace only source occurrences. Response text can itself contain literal prompt syntax.
        StringBuilder rendered = new();
        int start = 0;
        bool previousPrinted = false;
        for (int i = 0; i <= matches.Count; i++)
        {
            int end = i == matches.Count ? prompt.Length : matches[i].Index;
            string gap = prompt[start..end];
            bool print = i < matches.Count && responses.ContainsKey(i) && options[i].Print;
            if (previousPrinted) gap = Regex.Replace(gap, @"\A[\r\n]+", m => NormalizeLineBreak(m.Value));
            if (print) gap = Regex.Replace(gap, @"[\r\n]+\z", m => NormalizeLineBreak(m.Value));
            rendered.Append(string.Join(original, gap.Split("<mporiginal>").Select(part => ResolveMpresponseReferences(part, responses))));
            if (i == matches.Count) break;
            if (print) rendered.Append(responses[i].Trim());
            start = matches[i].Index + matches[i].Length;
            previousPrinted = print;
        }
        FinalizePrompt(rendered.ToString(), null, userInput);
    }

    private static void PreserveResolvedMetadata(T2IParamInput input, object layout, object responses)
    {
        if (layout is string hash && !string.IsNullOrWhiteSpace(hash)
            && ReadMetadataToken(responses) is JObject answers && answers.Properties().All(item => IsResponse(item, out _)))
        {
            input.ExtraMeta["mp_response_layout"] = hash;
            input.ExtraMeta["mp_responses"] = answers;
        }
        if (input.ExtraMeta.Remove("mp_variables", out object variables) && ReadMetadataToken(variables) is JObject tags
            && tags.Properties().All(item => item.Value.Type == JTokenType.String))
        {
            input.ExtraMeta["mp_variables"] = tags.ToObject<Dictionary<string, string>>();
        }
        if (input.ExtraMeta.Remove("mp_decisions", out object decisions) && ReadMetadataToken(decisions) is JArray records
            && records.All(record => record is JObject))
        {
            // A historical decision cannot skip the current generation.
            foreach (JObject record in records)
            {
                if (record["generation_skipped"]?.Type != JTokenType.Boolean || (bool)record["generation_skipped"])
                {
                    record.Remove("generation_skipped");
                }
            }
            input.ExtraMeta["mp_decisions"] = records;
        }
    }

    private static JToken ReadMetadataToken(object value)
    {
        try
        {
            if (value is string json)
            {
                using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
                return JToken.Load(reader);
            }
            return value is JToken token ? token.DeepClone() : value is null ? null : JToken.FromObject(value);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsResponse(JProperty item, out int index) =>
        int.TryParse(item.Name, out index) && index >= 0
        && index.ToString(System.Globalization.CultureInfo.InvariantCulture) == item.Name && item.Value.Type == JTokenType.String;

    // Wildcards and repeats can change the numbering even for the same raw prompt.
    private static string ResponseLayout(T2IParamInput input, PromptTagOptions[] options, string[] bodies)
    {
        var tags = new JArray();
        for (int i = 0; i < options.Length; i++)
            tags.Add(new JArray(options[i].OriginalHeader ?? options[i].Instruction, PromptTagSyntax.RestoreLiteralBrackets(bodies[i], input)));
        string source = new JArray(input.ExtraMeta["original_prompt"], tags).ToString(Formatting.None);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
    }

    private static IEnumerable<int> BackwardReferences(string body, int position)
    {
        foreach (Match reference in MpresponseRegex.Matches(body))
        {
            if (int.TryParse(reference.Groups["index"].Value, out int index) && index < position)
            {
                yield return index;
            }
        }
    }

    private static Dictionary<int, string> ReadSavedResponses(T2IParamInput input, string layout, int[][] dependencies)
    {
        Dictionary<int, string> responses = [];
        if (!input.ExtraMeta.Remove("mp_reuse_responses", out object payload)) return responses;
        const string error = "MagicPrompt: the selected image's saved responses do not match this prompt and its expanded tags.";
        if (ReadMetadataToken(payload as string) is not JObject data || data["layout"]?.Type != JTokenType.String
            || (string)data["layout"] != layout || data["responses"] is not JObject values)
            throw new SwarmReadableErrorException(error);
        foreach (var item in values.Properties())
        {
            if (!IsResponse(item, out int index) || index >= dependencies.Length) throw new SwarmReadableErrorException(error);
            responses.Add(index, (string)item.Value);
        }
        if (responses.Keys.Any(index => !dependencies[index].All(responses.ContainsKey)))
        {
            throw new SwarmReadableErrorException(error);
        }
        return responses;
    }

    private PromptRequest PrepareRequest(T2IParamInput userInput, IEnumerable<PromptTagOptions> pending)
    {
        JObject response = SessionSettings.GetMagicPromptSettings().GetAwaiter().GetResult();
        JObject settings = response["settings"] as JObject;
        int timeoutMs = LLMAPICalls.GetChatBackendTimeoutMs(settings, out string backendIdentity, out string endpoint);
        bool checkDecisions = _paramDecisionChecks != null && userInput.Get(_paramDecisionChecks, defVal: false);
        DecisionEvaluator.Selection decisions = null;
        if (pending.Any(options => options.Decision ?? checkDecisions))
        {
            string selectedId = _paramDecisionQuestion != null ? userInput.Get(_paramDecisionQuestion, defVal: "") : "";
            string selectedModel = _paramDecisionModelId != null ? userInput.Get(_paramDecisionModelId, defVal: "") : "";
            decisions = DecisionEvaluator.ResolveSelection(settings?["decisions"], selectedId, endpoint, selectedModel);
        }
        return new PromptRequest(response, timeoutMs, backendIdentity, checkDecisions, decisions);
    }

    private string GetLlmResponse(string content, T2IParamInput userInput, PromptTagOptions options, string modelId, bool useCache, int tagIndex, string fullTag, IReadOnlyDictionary<string, string> variables, PromptRequest request, out bool received)
    {
        bool checkDecisions = options.Decision ?? request.DefaultDecisionChecks;
        var decisions = checkDecisions ? request.Decisions : null;
        received = false;
        string response = null;
        string error = null;
        JObject decisionMatch = null;
        try
        {
            var thinking = userInput.Get(_paramThinking, defVal: "none");
            var seed = userInput.Get(T2IParamTypes.Seed, -1);
            var instructions = InstructionResolver.Resolve(request.SettingsResponse["settings"]?["instructions"], userInput, options.Instruction, _paramInstructions, variables);
            bool includeDecisionSource = decisions?.Questions.Length > 0;
            // Skip rules need an independent outcome per seed, even with broad cache reuse enabled.
            bool shareAcrossSeeds = useCache && decisions?.HasSkipRules != true;
            string decisionIdentity = checkDecisions ? decisions?.CacheIdentity ?? "no-remote-decisions" : null;
            int waitTimeoutMs = (int)Math.Min(int.MaxValue, request.TimeoutMs + 90_000L * (decisions?.Questions.Length ?? 0));
            PromptCache.Response cached = _cache.GetOrCreateResponse(content, instructions, modelId, thinking,
                request.BackendIdentity, seed, shareAcrossSeeds, () =>
                {
                    string text = MakeLlmRequest(content, userInput, instructions, modelId, thinking, includeDecisionSource,
                        request.SettingsResponse, out JObject fetched);
                    return checkDecisions
                        ? DecisionEvaluator.CheckResponse(text, fetched, decisions,
                            (check, token) => OpenRouterDecisions.RequestAsync(check, token, request.SettingsResponse["settings"] as JObject, userInput.SourceSession),
                            userInput.InterruptToken)
                        : new PromptCache.Response(text);
                }, waitTimeoutMs, userInput.InterruptToken, out error, decisionIdentity);
            response = cached?.Text;
            if (checkDecisions && !string.IsNullOrEmpty(response))
                decisionMatch = DecisionEvaluator.Replay(cached, userInput, tagIndex);
        }
        catch (OperationCanceledException) when (userInput.InterruptToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (decisionMatch is not null)
        {
            return null;
        }
        if (string.IsNullOrEmpty(response))
        {
            return HandleFailedResponse(content, userInput, tagIndex, fullTag, error);
        }

        received = true;
        return ApplyPostFilter(response, userInput, options.InlineFilter);
    }

    // Older SwarmUI builds expose the event but only support refusing a generation via an error.
    private static readonly Action<T2IEngine.PreGenerationEventParams> SkipGeneration =
        typeof(T2IEngine.PreGenerationEventParams).GetMethod("SkipGeneration", Type.EmptyTypes)
            ?.CreateDelegate<Action<T2IEngine.PreGenerationEventParams>>();

    internal static void SkipMatchedGeneration(T2IEngine.PreGenerationEventParams generation)
    {
        if (generation.UserInput.ExtraMeta.TryGetValue("mp_decisions", out object value) && value is JArray records
            && records.OfType<JObject>().FirstOrDefault(record => (bool?)record["generation_skipped"] == true) is JObject match)
        {
            string reason = $"MagicPrompt: Skipped generation for tag #{match["tag_index"]} because decision '{match["decision"]?["title"]}' matched Skip If '{match["skip_if"]}'.";
            if (SkipGeneration is null)
            {
                throw new SwarmReadableErrorException($"{reason} Enable Continue After Errors to continue the batch on this SwarmUI build.");
            }
            Logs.Info(reason);
            SkipGeneration(generation);
        }
    }

    /// <summary>
    /// Handles an LLM call that produced no usable response. Depending on "MP On Error" this either falls back to the
    /// raw prompt text, or throws so that Swarm skips this one generation. Skipping only leaves the rest of a batch
    /// running when Swarm's "Continue After Errors" parameter is enabled; otherwise Swarm cancels the whole queue.
    /// </summary>
    private string HandleFailedResponse(string content, T2IParamInput userInput, int tagIndex, string fullTag, string error)
    {
        var reason = string.IsNullOrWhiteSpace(error) ? "empty response from LLM" : error;
        Logs.Error($"MagicPromptExtension.PromptHandler: LLM call failed for tag #{tagIndex} '{fullTag}': {reason}");

        if (userInput.Get(_paramOnError, defVal: OnErrorSkip).Equals(OnErrorFallback, StringComparison.OrdinalIgnoreCase))
        {
            return ApplyGlobalPostFilter(content, userInput);
        }

        throw new SwarmReadableErrorException($"MagicPrompt: LLM request failed for tag #{tagIndex}, skipping this generation. {reason}");
    }

    private static string MakeLlmRequest(string prompt, T2IParamInput userInput, string instructions, string modelId, string thinking,
        bool includeDecisionSource, JObject settingsResponse, out JObject fetched)
    {
        var request = new JObject
        {
            ["messageContent"] = new JObject
            {
                ["text"] = prompt,
                ["instructions"] = instructions
            },
            ["modelId"] = modelId,
            ["messageType"] = "Text",
            ["action"] = "prompt",
            ["session_id"] = userInput.SourceSession?.ID ?? string.Empty,
            ["thinking"] = thinking
        };

        fetched = LLMAPICalls.MagicPromptPhoneHomeForGeneration(request, userInput.SourceSession, userInput.InterruptToken, includeDecisionSource, settingsResponse)
            .GetAwaiter()
            .GetResult();

        var success = fetched?["success"];
        if (success == null || !success.Value<bool>())
        {
            var error = fetched?["error"]?.ToString();
            throw new SwarmReadableErrorException(string.IsNullOrWhiteSpace(error) ? "LLM backend returned an unspecified error" : error);
        }

        var llmResponse = fetched?["response"]?.ToString();
        return string.IsNullOrWhiteSpace(llmResponse) ? null : llmResponse;
    }

    private static bool TryDecodeInlinePostFilter(string parameter, ref string inlinePostFilter)
    {
        if (!parameter.StartsWith(InlinePostFilterTokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var encodedFilter = parameter[InlinePostFilterTokenPrefix.Length..];
            inlinePostFilter = Encoding.UTF8.GetString(Convert.FromBase64String(encodedFilter));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves the per-tag model specifier to a concrete model id.
    /// Returns null to fall back to the globally selected "MP Model ID".
    /// A specifier of "random" selects a random model from the current non-blocked list.
    /// </summary>
    private static string ResolveModel(string modelSpec, T2IParamInput userInput)
    {
        if (string.IsNullOrWhiteSpace(modelSpec))
        {
            return null;
        }

        if (modelSpec.Equals("random", StringComparison.OrdinalIgnoreCase))
        {
            return PickRandomModel(userInput);
        }

        return modelSpec.Trim();
    }

    /// <summary>
    /// Picks a random model id from the non-blocked list. Uses the wildcard-seeded RNG so the selection is
    /// reproducible within a batch (and cache-friendly) unless a new wildcard seed is generated per image.
    /// Returns null (falling back to the global model) when no models are available.
    /// </summary>
    private static string PickRandomModel(T2IParamInput userInput)
    {
        var session = userInput.SourceSession;
        if (session == null)
        {
            Logs.Warning("MagicPromptExtension.PromptHandler: cannot resolve 'random' model without a session; using default model.");
            return null;
        }

        var ids = ModelListProvider.GetModelList(session)
            .Select(entry =>
            {
                int sep = entry.IndexOf("///", StringComparison.Ordinal);
                return sep >= 0 ? entry[..sep] : entry;
            })
            .Where(id => !string.IsNullOrWhiteSpace(id) && !id.Equals("loading", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (ids.Count == 0)
        {
            Logs.Warning("MagicPromptExtension.PromptHandler: 'random' model requested but no non-blocked models are available; using default model.");
            return null;
        }

        var chosen = ids[userInput.GetWildcardRandom().Next(ids.Count)];
        Logs.Debug($"MagicPromptExtension.PromptHandler: 'random' selected model '{chosen}'.");
        return chosen;
    }

    /// <summary>
    /// Updates the "MP Model ID" parameter to reflect the model(s) actually used, so image metadata matches what
    /// ran rather than the globally selected dropdown value. When multiple distinct models were used (e.g. per-tag
    /// overrides or "random"), they are joined with ", ".
    /// </summary>
    private void RecordModelsUsed(T2IParamInput userInput, List<string> modelsUsed)
    {
        var distinct = modelsUsed
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (distinct.Count == 0)
        {
            return;
        }

        userInput.Set(_paramModelId, string.Join(", ", distinct));
    }

    /// <summary>
    /// Resolves mpresponse references within text, substituting with previously obtained LLM responses.
    /// </summary>
    private static string ResolveMpresponseReferences(string text, IReadOnlyDictionary<int, string> llmResponses, int limit = int.MaxValue)
    {
        return MpresponseRegex.Replace(text, m =>
        {
            if (!int.TryParse(m.Groups["index"].Value, out int refIndex))
            {
                return m.Value;
            }

            if (refIndex < limit && llmResponses.TryGetValue(refIndex, out string answer))
            {
                var inlinePostFilter = m.Groups[2].Success ? m.Groups[2].Value : null;
                if (m.Groups[1].Success)
                {
                    TryDecodeInlinePostFilter(m.Groups[1].Value, ref inlinePostFilter);
                }
                return ApplyInlinePostFilter(answer, inlinePostFilter);
            }

            if (limit == int.MaxValue)
            {
                return "";
            }

            Logs.Error($"MagicPromptExtension.PromptHandler: <mpresponse:{refIndex}> references future mpprompt (only {llmResponses.Count} responses available)");
            return $"[ERROR: mpresponse:{refIndex} not yet available]";
        });
    }

    private static string CleanOrphanedMpresponse(string prompt)
    {
        if (MpresponseRegex.IsMatch(prompt))
        {
            Logs.Warning("MagicPromptExtension.PromptHandler: <mpresponse> found but no mpprompt tags exist");
            return MpresponseRegex.Replace(prompt, "");
        }
        return prompt;
    }

    private static string StripMpresponseTags(string prompt)
    {
        return MpresponseRegex.Replace(prompt, "");
    }

    private static string NormalizeLineBreak(string lineBreaks)
    {
        if (lineBreaks.Length == 0)
        {
            return "";
        }

        return lineBreaks.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : lineBreaks[0].ToString();
    }

    private string ApplyGlobalPostFilter(string text, T2IParamInput userInput)
    {
        string postFilter = userInput.Get(_paramPostFilter, defVal: string.Empty);
        if (string.IsNullOrEmpty(postFilter)) return text;
        return ApplyPostFilters(text, postFilter.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private string ApplyPostFilter(string response, T2IParamInput userInput, string inlinePostFilter = null)
    {
        response = ApplyGlobalPostFilter(response, userInput);
        if (!string.IsNullOrEmpty(inlinePostFilter))
        {
            response = ApplyInlinePostFilter(response, inlinePostFilter);
        }

        return response.Trim();
    }

    private static string ApplyInlinePostFilter(string response, string inlinePostFilter)
    {
        if (string.IsNullOrEmpty(inlinePostFilter))
        {
            return response;
        }

        return ApplyPostFilters(response, InlinePostFilterRegex.Matches(inlinePostFilter).Select(match => match.Value)).Trim();
    }

    private static string ApplyPostFilters(string response, IEnumerable<string> filters)
    {
        foreach (var filter in filters)
        {
            if (string.IsNullOrEmpty(filter))
            {
                continue;
            }

            string trimmed = filter.Trim();
            if (trimmed.Length > 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            {
                string inner = trimmed[1..^1];
                int eq = inner.IndexOf('=');
                if (eq > 0)
                {
                    response = response.Replace(inner[..eq], inner[(eq + 1)..], StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                response = response.Replace(inner, "", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            response = response.Replace(filter, "", StringComparison.OrdinalIgnoreCase);
        }

        return response;
    }

    private static void FinalizePrompt(string prompt, string originalMpprompt, T2IParamInput userInput)
    {
        prompt = PromptTagSyntax.RestoreLiteralBrackets(prompt, userInput);
        if (userInput.TryGet(T2IParamTypes.NegativePrompt, out string negativePrompt))
        {
            userInput.Set(T2IParamTypes.NegativePrompt, PromptTagSyntax.RestoreParsedPrompts(negativePrompt, userInput));
        }
        PromptTagSyntax.ClearParsingState(userInput);
        userInput.Set(T2IParamTypes.Prompt, (originalMpprompt == null ? prompt : prompt.Replace("<mporiginal>", originalMpprompt)).Trim());
    }
}
