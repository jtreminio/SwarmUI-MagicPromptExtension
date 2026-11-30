using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FreneticUtilities.FreneticExtensions;
using Hartsy.Extensions.MagicPromptExtension.WebAPI;
using Newtonsoft.Json.Linq;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

public partial class PromptHandler
{
    private const string TakeSettersKey = "mp_take_setters";
    private sealed record TakeVariables(string Token, Dictionary<int, string> Values);

    internal static void RegisterTakeSetter()
    {
        T2IPromptHandling.PromptTagProcessors[TakePromptDocument.SetterPrefix] = (data, context) =>
        {
            if (context.Input.ExtraMeta.GetValueOrDefault(TakeSettersKey) is not TakeVariables state
                || context.PreData?.Split(',', 4) is not [string token, string indexText, string emitText, string options]
                || token != state.Token || !int.TryParse(indexText, out int index))
            {
                return null;
            }

            string name = options.BeforeAndAfter(',', out string mode);
            if (!state.Values.TryGetValue(index, out string value))
            {
                T2IParamInput original = context.Input;
                if (emitText == "false")
                {
                    context.Input = original.Clone();
                }
                try
                {
                    value = context.Parse(data);
                }
                finally
                {
                    context.Input = original;
                }
                state.Values[index] = PromptTagSyntax.RestoreLiteralBrackets(value, context.Input);
            }
            context.Variables[name] = value;
            return emitText == "true" && !mode.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) ? value : "";
        };
    }

    internal JObject ResolveTake(T2IParamInput input, bool audio, string rawPrompt, JObject pending = null)
    {
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawPrompt)));
        var document = new TakePromptDocument(rawPrompt);
        var variables = audio ? new Dictionary<int, string>() : ReadCaptured(pending, digest, "variables", document.IsSetterOrdinal);
        var responses = audio ? new Dictionary<int, string>() : ReadCaptured(pending, digest, "responses", document.IsPromptOrdinal);
        string original = !audio && pending["original"] is JValue { Type: JTokenType.String } capturedOriginal ? (string)capturedOriginal : null;
        bool disableLlm = input.Get(_paramDisableLlmRequest, false);
        input.ExtraMeta[TakeSettersKey] = new TakeVariables(document.Token, variables);
        PromptRequest request = null;
        string ReadInstruction(string options)
        {
            if (disableLlm)
            {
                return "";
            }
            ParsePreData(options, null, out string instructionId, out _, out _, out _);
            return InstructionResolver.Resolve(input, instructionId, _paramInstructions, new Dictionary<string, string>());
        }
        string selected = document.Select(audio, variables, responses,
            text => MpresponseRegex.Matches(text).Select(match => match.Groups[3].Value), ReadInstruction);
        input.Set(T2IParamTypes.Prompt, selected);
        input.LockSeeds();
        input.GetWildcardRandom();
        NormalizeInlinePostFilters(input);
        var parseContext = new T2IPromptHandling.PromptTagContext { Input = input, Param = T2IParamTypes.Prompt.Type.ID };
        string prompt = input.ProcessPromptLike(T2IParamTypes.Prompt, parseContext);
        RequireKnownMacros(input);
        string model = input.Get(_paramModelId);
        bool useCache = input.Get(_paramUseCache);
        bool stripTags = !disableLlm && string.IsNullOrWhiteSpace(model);
        var matches = MppromptRegex.Matches(prompt);
        var contentPrefix = new Regex(Regex.Escape(document.Token) + @"(\d+)__", RegexOptions.CultureInvariant);
        var calls = new Dictionary<int, (Match Match, string Content, T2IParamInput Input)>();
        var occurrence = new Dictionary<int, int>();
        foreach (Match match in matches)
        {
            string content = PromptTagSyntax.DecodeParsedPrompt(match.Groups[3].Value, input, restoreLiteralBrackets: false);
            Match number = contentPrefix.Match(content);
            if (!number.Success)
            {
                throw new SwarmReadableErrorException("MagicPrompt expanded a tag with no authored number. Move it out of the wildcard or macro to use it in an interview take.");
            }
            int index = int.Parse(number.Groups[1].Value);
            content = content.Remove(number.Index, number.Length);
            if (!calls.TryAdd(index, (match, content, input)))
            {
                throw new SwarmReadableErrorException($"MagicPrompt expanded tag #{index} more than once. Move it out of the repeat or macro to use it in an interview take.");
            }
            occurrence.Add(match.Index, index);
        }

        string ResolveReference(Match reference, int limit)
        {
            if (!int.TryParse(reference.Groups[3].Value, out int index))
            {
                return reference.Value;
            }
            if (index >= limit)
            {
                return $"[ERROR: mpresponse:{index} not yet available]";
            }
            string text = ResolveCall(index);
            if (text is null)
            {
                return limit == int.MaxValue ? "" : $"[ERROR: mpresponse:{index} not yet available]";
            }
            string filter = reference.Groups[2].Success ? reference.Groups[2].Value : null;
            if (reference.Groups[1].Success)
            {
                TryDecodeInlinePostFilter(reference.Groups[1].Value, ref filter);
            }
            return ApplyInlinePostFilter(text, filter);
        }

        string ResolveCall(int index)
        {
            if (responses.TryGetValue(index, out string response))
            {
                if (!disableLlm)
                {
                    EnsureGeneratedTextIsLiteral(response, index);
                }
                return response;
            }
            if (stripTags)
            {
                return null;
            }
            var resolvedCall = ReadCall(index);
            if (resolvedCall is null)
            {
                return null;
            }
            var (match, content, parsedInput) = resolvedCall.Value;
            var options = PromptTagOptions.Parse(PromptTagSyntax.DecodeParsedPrompt(match.Groups[1].Value, parsedInput));
            ParsePreData(options.Positional, match.Groups[2].Success ? match.Groups[2].Value : null,
                out string instructionId, out string modelSpec, out _, out string inlinePostFilter);
            content = MpresponseRegex.Replace(content, reference => ResolveReference(reference, index));
            content = PromptTagSyntax.RestoreLiteralBrackets(content, parsedInput);
            if (disableLlm)
            {
                response = ApplyPostFilter(content, input, inlinePostFilter);
            }
            else
            {
                if (input.SourceSession is not null && !input.SourceSession.User.HasPermission(MagicPromptPermissions.PermPhoneHome))
                {
                    throw new SwarmReadableErrorException("MagicPrompt Phone Home permission is required to resolve the take's LLM prompts.");
                }
                var tagModel = ResolveModel(modelSpec, input) ?? model;
                request ??= PrepareRequest(input);
                var tagVariables = PromptTagSyntax.GetTagVariables(match.Groups[3].Value, parsedInput);
                response = GetLlmResponse(content, input, instructionId, tagModel, useCache, index, match.Value, inlinePostFilter, tagVariables, request);
                if (response is null)
                {
                    throw new SwarmReadableErrorException($"MagicPrompt skipped this take because a decision matched tag #{index}.");
                }
            }
            if (!disableLlm)
            {
                EnsureGeneratedTextIsLiteral(response, index);
            }
            responses.Add(index, response);
            return response;
        }

        (Match Match, string Content, T2IParamInput Input)? ReadCall(int index)
        {
            if (!calls.TryGetValue(index, out var call))
            {
                string rawCall = audio ? document.ReadCall(index, variables, responses) : null;
                if (rawCall is null)
                {
                    return null;
                }
                var callInput = input.Clone();
                PromptTagSyntax.ClearParsingState(callInput);
                callInput.ExtraMeta.Remove("parser_warnings");
                callInput.Set(T2IParamTypes.Prompt, rawCall);
                NormalizeInlinePostFilters(callInput);
                var callContext = new T2IPromptHandling.PromptTagContext
                {
                    Input = callInput, Param = T2IParamTypes.Prompt.Type.ID,
                    Variables = document.VariablesBeforeCall(index, parseContext.Variables, variables),
                    Macros = new(parseContext.Macros),
                };
                Match parsedCall = MppromptRegex.Match(callInput.ProcessPromptLike(T2IParamTypes.Prompt, callContext));
                RequireKnownMacros(callInput);
                if (!parsedCall.Success)
                {
                    return null;
                }
                string parsedContent = PromptTagSyntax.DecodeParsedPrompt(parsedCall.Groups[3].Value, callInput, restoreLiteralBrackets: false);
                call = (parsedCall, parsedContent.Replace(document.PromptNumber(index), ""), callInput);
                calls.Add(index, call);
            }
            return call;
        }

        var resolvedText = new Dictionary<string, string>();
        string ProtectResolvedText(string text)
        {
            string marker = document.Token + $"resolved_{resolvedText.Count}__";
            resolvedText.Add(marker, text);
            return marker;
        }
        if (!stripTags)
        {
            var planned = new HashSet<int>();
            void PlanCall(int ordinal)
            {
                if (!responses.ContainsKey(ordinal) && planned.Add(ordinal) && ReadCall(ordinal) is { } call)
                {
                    PlanReferences(call.Content, ordinal);
                }
            }
            void PlanReferences(string text, int upperBound)
            {
                foreach (Match reference in MpresponseRegex.Matches(text))
                {
                    if (int.TryParse(reference.Groups[3].Value, out int ordinal) && ordinal < upperBound)
                    {
                        PlanCall(ordinal);
                    }
                }
            }
            int[] visibleCalls = occurrence.Values.ToArray();
            foreach (int index in visibleCalls)
            {
                PlanCall(index);
            }
            PlanReferences(prompt, int.MaxValue);
            if (original is null && prompt.Contains("<mporiginal>") && ReadCall(0) is { } firstCall)
            {
                original = PromptTagSyntax.RestoreLiteralBrackets(firstCall.Content, firstCall.Input);
            }
            foreach (int index in visibleCalls)
            {
                ResolveCall(index);
            }
        }
        prompt = MppromptRegex.Replace(prompt, match =>
        {
            int index = occurrence[match.Index];
            if (stripTags && !responses.ContainsKey(index))
            {
                return PromptTagSyntax.RestoreLiteralBrackets(calls[index].Content, input);
            }
            var options = PromptTagOptions.Parse(PromptTagSyntax.DecodeParsedPrompt(match.Groups[1].Value, input));
            ParsePreData(options.Positional, null, out _, out _, out bool printResponse, out _);
            return printResponse ? ProtectResolvedText(responses[index].Trim()) : "";
        });
        prompt = stripTags && responses.Count == 0 ? StripMpresponseTags(prompt)
            : MpresponseRegex.Replace(prompt, reference => ProtectResolvedText(ResolveReference(reference, int.MaxValue)));
        if (original is null && (calls.ContainsKey(0) || prompt.Contains("<mporiginal>")) && ReadCall(0) is { } first)
        {
            original = PromptTagSyntax.RestoreLiteralBrackets(first.Content, first.Input);
        }
        prompt = prompt.Replace("<mporiginal>", original ?? "");
        prompt = PromptTagSyntax.RestoreLiteralBrackets(prompt, input);
        foreach (var (marker, text) in resolvedText)
        {
            prompt = prompt.Replace(marker, text);
        }
        if (audio)
        {
            var audioRanges = new Regex(Regex.Escape(document.AudioStart) + "(.*?)" + Regex.Escape(document.AudioEnd), RegexOptions.Singleline);
            prompt = string.Join("\n", audioRanges.Matches(prompt).Select(match => match.Groups[1].Value.Trim()));
        }
        if (disableLlm && matches.Count == 0)
        {
            prompt = ApplyPostFilter(prompt, input);
        }
        if (!audio)
        {
            return new JObject { ["prompt"] = document.RestoreSections(prompt).Trim() };
        }
        return new JObject
        {
            ["prompt"] = prompt.Trim(),
            ["pending"] = new JObject
            {
                ["version"] = 1, ["promptHash"] = digest, ["responses"] = JObject.FromObject(responses),
                ["original"] = original, ["variables"] = JObject.FromObject(variables),
            },
        };
    }

    private static void RequireKnownMacros(T2IParamInput input)
    {
        if (input.ExtraMeta.GetValueOrDefault("parser_warnings") is List<string> warnings
            && warnings.FirstOrDefault(warning => warning.StartsWith("Macro '") && warning.EndsWith("' is not recognized.")) is { } missing)
        {
            throw new SwarmReadableErrorException($"MagicPrompt could not resolve a macro in this phase. {missing} Define it in the same prompt phase.");
        }
    }

    private static void EnsureGeneratedTextIsLiteral(string text, int index)
    {
        if (TakePromptDocument.FindExecutableTag(text) is { } tag)
        {
            throw new SwarmReadableErrorException($"MagicPrompt tag #{index} returned the Swarm tag '<{tag}>'. Update its instructions to return prompt text without Swarm tags.");
        }
    }

    private static Dictionary<int, string> ReadCaptured(JObject pending, string digest, string field, Func<int, bool> isAllowed)
    {
        if (pending?["version"]?.Type != JTokenType.Integer || pending["version"].ToString() != "1"
            || pending["promptHash"]?.Type != JTokenType.String || (string)pending["promptHash"] != digest || pending[field] is not JObject values)
        {
            throw new SwarmReadableErrorException("The interview audio prompt state is missing or belongs to a different prompt.");
        }
        Dictionary<int, string> result = [];
        foreach (JProperty property in values.Properties())
        {
            if (!int.TryParse(property.Name, out int index) || !isAllowed(index)
                || property.Value.Type != JTokenType.String || !result.TryAdd(index, (string)property.Value))
            {
                throw new SwarmReadableErrorException("The interview audio prompt state is invalid.");
            }
        }
        return result;
    }
}
