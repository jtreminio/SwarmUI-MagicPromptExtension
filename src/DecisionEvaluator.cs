using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MagicPromptExtension.WebAPI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace MagicPromptExtension;

internal static class DecisionEvaluator
{
    internal static DecisionSource CaptureSource(
        string providerJson,
        string endpoint,
        string provider,
        string requestedModel,
        double latencyMs
    )
    {
        if (!IsRemoteEndpoint(endpoint))
        {
            return null;
        }

        try
        {
            using JsonTextReader reader = new(new StringReader(providerJson))
            {
                DateParseHandling = DateParseHandling.None,
            };
            JObject raw = JObject.Load(reader);
            JToken content = raw["choices"]?.First?["message"]?["content"];
            if (content == null || content.Type == JTokenType.Null)
            {
                return null;
            }

            return new DecisionSource(
                content.Type == JTokenType.String
                    ? (string)content
                    : content.ToString(Formatting.None),
                provider,
                requestedModel,
                raw["model"]?.Type == JTokenType.String ? (string)raw["model"] : requestedModel,
                raw["provider"]?.DeepClone(),
                raw["id"]?.DeepClone(),
                (JObject)(raw["usage"] as JObject)?.DeepClone(),
                latencyMs,
                DateTimeOffset.UtcNow.ToString("O")
            );
        }
        catch (Exception ex)
            when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            Logs.Warning($"MagicPrompt: could not capture decision evidence: {ex.Message}");
            return null;
        }
    }

    internal static DecisionSettings NormalizeSettings(JToken config)
    {
        if (config == null)
        {
            return new DecisionSettings(
                "",
                [],
                [],
                [
                    new(
                        "refusal",
                        "Prompt refusal",
                        "Did this response refuse to generate the requested prompt?",
                        "noul",
                        [],
                        true
                    ),
                ]
            );
        }
        if (
            config is not JObject obj
            || obj["questions"] is not JArray questions
            || questions.Count > 32
        )
        {
            throw new ArgumentException("Decision settings need a list of up to 32 questions.");
        }

        string model = obj["model"]?.Type == JTokenType.String ? ((string)obj["model"]).Trim() : "";
        string[] blocked = NormalizeModelIds(obj["blockedModels"]);
        string[] favorites = NormalizeModelIds(obj["favoritedModels"])
            .Where(id => !blocked.Contains(id, StringComparer.OrdinalIgnoreCase))
            .ToArray();
        if (blocked.Contains(model, StringComparer.OrdinalIgnoreCase))
        {
            model = "";
        }

        List<DecisionQuestion> normalized = [];
        HashSet<string> ids = new(StringComparer.Ordinal);
        HashSet<string> titles = new(StringComparer.OrdinalIgnoreCase);
        foreach (JObject row in questions.OfType<JObject>().Where(row => row.ContainsKey("title")))
        {
            string title =
                row["title"]?.Type == JTokenType.String ? ((string)row["title"]).Trim() : "";
            if (title.Length is 0 or > 100 || !titles.Add(title))
            {
                throw new ArgumentException(
                    "Give each decision a unique title of up to 100 characters."
                );
            }
        }
        foreach (JToken item in questions)
        {
            if (
                item is not JObject row
                || row["options"] is not JArray options
                || options.Any(option => option.Type != JTokenType.String)
            )
            {
                throw new ArgumentException(
                    "Each decision needs a question, answer type, and list of options."
                );
            }

            string id = (string)row["id"];
            string question = ((string)row["question"])?.Trim();
            string type = (string)row["type"];
            string[] labels = options.Values<string>().Select(option => option.Trim()).ToArray();
            bool validCount = type switch
            {
                "choice" => labels.Length is >= 2 and <= 26,
                "score" => labels.Length is >= 2 and <= 10,
                "noul" => labels.Length is 0 or 2,
                _ => false,
            };
            if (
                string.IsNullOrWhiteSpace(id)
                || id.Length > 80
                || !ids.Add(id)
                || string.IsNullOrWhiteSpace(question)
                || question.Length > 2000
            )
            {
                throw new ArgumentException(
                    "Each decision needs a unique ID and a question of up to 2,000 characters."
                );
            }

            if (
                !validCount
                || labels.Any(label => label.Length is 0 or > 500)
                || labels.Distinct(StringComparer.Ordinal).Count() != labels.Length
            )
            {
                throw new ArgumentException(
                    $"Check the answer options for '{question}'. Use distinct, nonempty options "
                        + "in order."
                );
            }

            string title = ((string)row["title"])?.Trim();
            if (title == null)
            {
                string label =
                    id == "refusal"
                        ? "Prompt refusal"
                        : question[..Math.Min(question.Length, 90)].TrimEnd();
                title = label;
                for (int suffix = 2; !titles.Add(title); suffix++)
                {
                    title = $"{label} ({suffix})";
                }
            }
            normalized.Add(
                new DecisionQuestion(
                    id,
                    title,
                    question,
                    type,
                    labels,
                    (bool?)row["selected"] ?? false,
                    SkipValue(row)
                )
            );
        }
        return new DecisionSettings(
            model,
            Array.AsReadOnly(favorites),
            Array.AsReadOnly(blocked),
            normalized.AsReadOnly()
        );
    }

    private static string[] NormalizeModelIds(JToken value) =>
        (value as JArray ?? [])
            .Where(id => id.Type == JTokenType.String)
            .Values<string>()
            .Select(id => id.Trim())
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string SkipValue(JObject question) =>
        (string)question["type"] is "noul" or "choice"
        && question["skipIf"]?.Type == JTokenType.String
            ? ((string)question["skipIf"]).Trim()
            : "";

    private static string MatchableSkipValue(DecisionQuestion question)
    {
        string rule = question.SkipIf;
        if (string.IsNullOrEmpty(rule))
        {
            return "";
        }

        bool matchable =
            question.Type == "noul"
                ? rule.Equals("yes", StringComparison.OrdinalIgnoreCase)
                    || rule.Equals("no", StringComparison.OrdinalIgnoreCase)
                : question.Options.Contains(rule, StringComparer.Ordinal);
        return matchable ? rule : "";
    }

    private static bool IsRemoteEndpoint(string endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out Uri uri) && !uri.IsLoopback;

    internal sealed record Selection(string Evaluator, IReadOnlyList<DecisionQuestion> Questions)
    {
        private readonly IReadOnlyList<DecisionQuestion> _questions =
            Array.AsReadOnly(Questions.ToArray());

        public IReadOnlyList<DecisionQuestion> Questions
        {
            get => _questions;
            init => _questions = Array.AsReadOnly(value.ToArray());
        }

        internal int SkipQuestionCount =>
            Questions.Count(question => MatchableSkipValue(question).Length > 0);
        internal bool HasSkipRules =>
            Questions.Any(question => !string.IsNullOrEmpty(question.SkipIf));

        // Include order, definitions, titles and rules so a settings edit never replays stale
        // decisions.
        internal string CacheIdentity => JsonConvert.SerializeObject(this);
    }

    internal static Selection ResolveSelection(
        DecisionSettings config,
        string selectedId,
        string endpoint,
        string selectedModel = ""
    )
    {
        if (!IsRemoteEndpoint(endpoint))
        {
            return null;
        }

        bool useDefaults = string.IsNullOrEmpty(selectedId);
        DecisionQuestion[] selected = config.Questions
            .Where(question => useDefaults ? question.Selected : question.Id == selectedId)
            .ToArray();
        if (selected.Length == 0 && !useDefaults)
        {
            throw new SwarmReadableErrorException(
                "MagicPrompt: The saved decision question is unavailable. Choose another MP "
                    + "Decision Question on Generate."
            );
        }

        string modelOverride = selectedModel?.Trim() ?? "";
        string model = modelOverride.Length > 0 ? modelOverride : config.Model;
        bool blocked = config.BlockedModels.Contains(model, StringComparer.OrdinalIgnoreCase);
        if (modelOverride.Length > 0 && blocked)
        {
            throw new SwarmReadableErrorException(
                $"MagicPrompt: Decision model '{model}' is blocked in Settings → Decision Models. "
                    + "Choose an unblocked MP Decision Model ID on Generate."
            );
        }

        if (selected.Length > 0 && (string.IsNullOrWhiteSpace(model) || blocked))
        {
            throw new SwarmReadableErrorException(
                "MagicPrompt: Choose an unblocked MP Decision Model ID on Generate or set a "
                    + "default in Settings → Decision Models."
            );
        }

        return new Selection(model, selected);
    }

    /// <summary>
    /// Evaluates a new provider response before its text and decisions enter the cache together.
    /// </summary>
    internal static PromptCache.Response CheckResponse(
        string text,
        ChatResult fetched,
        Selection selection,
        Func<DecisionRequest, CancellationToken, Task<DecisionResult>> evaluate,
        CancellationToken interruptToken
    )
    {
        if (string.IsNullOrEmpty(text))
        {
            return new PromptCache.Response(text);
        }

        List<DecisionRecord> records = [];
        void Note(string status, string message) =>
            records.Add(new DecisionRecord { Status = status, Message = message });
        if (selection == null || selection.Questions.Count == 0)
        {
            Note(
                "skipped",
                selection == null
                    ? "Decision checks require a remote LLM response."
                    : "No questions are included in Settings defaults. Choose a question on "
                        + "Generate or include one in Settings defaults."
            );
        }
        else if (fetched?.DecisionSource == null)
        {
            Note("skipped", "No remote provider response to check.");
        }
        else
        {
            try
            {
                EvaluateAsync(fetched, selection, 0, evaluate, records.Add, interruptToken)
                    .GetAwaiter()
                    .GetResult();
                interruptToken.ThrowIfCancellationRequested();
                if (records.Count == 0)
                {
                    Note("skipped", "No response text to check.");
                }
            }
            catch (OperationCanceledException) when (interruptToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Note("error", "Could not run decision checks. See SwarmUI logs.");
                Logs.Warning($"MagicPrompt: could not record decision checks: {ex.Message}");
            }
        }
        return new PromptCache.Response(text, records);
    }

    /// <summary>
    /// Each caller gets its own metadata, including cache hits and in-flight waiters.
    /// </summary>
    internal static DecisionRecord Replay(PromptCache.Response response, T2IParamInput input, int tagIndex)
    {
        DecisionRecord[] records = response.DecisionsForTag(tagIndex);
        if (records.Length > 0)
        {
            AddMetadata(input, records);
        }

        return records.FirstOrDefault(record => record.GenerationSkipped == true);
    }

    internal static void AddMetadata(T2IParamInput input, IEnumerable<DecisionRecord> records)
    {
        // Swarm makes shallow copies of ExtraMeta. Replace its array instead of mutating a shared
        // instance.
        JArray results =
            input.ExtraMeta.TryGetValue("mp_decisions", out object value)
            && value is JArray previous
                ? (JArray)previous.DeepClone()
                : new JArray();
        foreach (DecisionRecord record in records)
        {
            results.Add(JObject.FromObject(record));
        }

        input.ExtraMeta["mp_decisions"] = results;
    }

    internal static async Task<DecisionRecord> EvaluateAsync(
        ChatResult fetched,
        Selection selection,
        int tagIndex,
        Func<DecisionRequest, CancellationToken, Task<DecisionResult>> evaluate,
        Action<DecisionRecord> save,
        CancellationToken interruptToken
    )
    {
        DecisionSource source = fetched?.DecisionSource;
        if (selection == null || string.IsNullOrWhiteSpace(source?.Evidence))
        {
            return null;
        }

        string requestId = Guid.NewGuid().ToString("N");
        int remainingSkipChecks = selection.SkipQuestionCount;
        foreach (DecisionQuestion question in selection.Questions)
        {
            if (interruptToken.IsCancellationRequested)
            {
                break;
            }

            using CancellationTokenSource deadline =
                CancellationTokenSource.CreateLinkedTokenSource(interruptToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(90));
            DecisionDefinition definition = question.ToDefinition();
            string version = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(
                    JsonConvert.SerializeObject(definition with { Title = null })
                ))
            );
            DecisionRecord record = new()
            {
                SchemaVersion = 1,
                TimeUtc = DateTimeOffset.UtcNow.ToString("O"),
                RequestId = requestId,
                TagIndex = tagIndex,
                Source = source,
                Definition = definition,
                Version = version,
                Evaluator = selection.Evaluator,
            };
            DecisionRequest request = new(
                source.Evidence,
                question.Question,
                question.Type,
                question.Options,
                selection.Evaluator
            );
            Stopwatch elapsed = Stopwatch.StartNew();
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                DecisionResult response = await evaluate(request, deadline.Token).ConfigureAwait(false);
                interruptToken.ThrowIfCancellationRequested();
                if (response?.Answer == null || string.IsNullOrWhiteSpace(response.EvaluatorModel))
                {
                    throw new InvalidOperationException("Decision model returned an incomplete result.");
                }

                record = record with { Status = "ok", Result = response };
            }
            catch (OperationCanceledException) when (interruptToken.IsCancellationRequested)
            {
                record = record with { Status = "cancelled", Message = "Generation cancelled" };
            }
            catch (Exception ex)
            {
                record = record with
                {
                    Status = "error",
                    Error = ex is OperationCanceledException ? "Decision model timed out" : ex.Message,
                };
            }
            record = record with { LatencyMs = elapsed.Elapsed.TotalMilliseconds };
            string skipIf = MatchableSkipValue(question);
            bool completed = record.Status == "ok";
            bool skip = completed && MatchesSkipRule(question, record.Result?.Answer, skipIf);
            if (skip)
            {
                record = record with { GenerationSkipped = true, SkipIf = skipIf };
            }
            save(record);
            if (skip)
            {
                ModelStats.RecordSkipIf(fetched, skipped: true);
                return record;
            }
            if (completed && skipIf.Length > 0)
            {
                remainingSkipChecks--;
            }
        }
        if (selection.SkipQuestionCount > 0 && remainingSkipChecks == 0)
        {
            ModelStats.RecordSkipIf(fetched, skipped: false);
        }

        return null;
    }

    private static bool MatchesSkipRule(DecisionQuestion question, DecisionAnswer answer, string rule)
    {
        if (string.IsNullOrEmpty(rule))
        {
            return false;
        }

        return question.Type switch
        {
            "noul" when answer is DecisionAnswer.YesNo answerValue => rule.Equals(
                answerValue.Value ? "yes" : "no",
                StringComparison.OrdinalIgnoreCase
            ),
            "choice" when answer is DecisionAnswer.Choice answerValue => rule == answerValue.Label,
            _ => false,
        };
    }
}
