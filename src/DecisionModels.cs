using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MagicPromptExtension;

internal sealed record DecisionRequest(
    string Evidence,
    string Question,
    string Type,
    IReadOnlyList<string> Options,
    string Evaluator
);

internal sealed record DecisionDefinition(
    [property: JsonProperty("id")] string Id,
    [property: JsonProperty("question")] string Question,
    [property: JsonProperty("type")] string Type,
    [property: JsonProperty("options")] IReadOnlyList<string> Options,
    [property: JsonProperty("title", NullValueHandling = NullValueHandling.Ignore)] string Title
);

internal sealed record DecisionQuestion(
    [property: JsonProperty("id")] string Id,
    [property: JsonProperty("title")] string Title,
    [property: JsonProperty("question")] string Question,
    [property: JsonProperty("type")] string Type,
    IReadOnlyList<string> Options,
    [property: JsonProperty("selected", Order = 2)] bool Selected,
    [property: JsonProperty("skipIf", Order = 3, NullValueHandling = NullValueHandling.Ignore)]
        string SkipIf = null
)
{
    private readonly IReadOnlyList<string> _options = Array.AsReadOnly(Options.ToArray());

    [JsonProperty("options", Order = 1)]
    public IReadOnlyList<string> Options
    {
        get => _options;
        init => _options = Array.AsReadOnly(value.ToArray());
    }

    internal DecisionDefinition ToDefinition() => new(Id, Question, Type, Options, Title);
}

internal sealed record DecisionSettings(
    [property: JsonProperty("model")] string Model,
    [property: JsonProperty("favoritedModels")] IReadOnlyList<string> FavoritedModels,
    [property: JsonProperty("blockedModels")] IReadOnlyList<string> BlockedModels,
    [property: JsonProperty("questions")] IReadOnlyList<DecisionQuestion> Questions
);

internal sealed record DecisionSource(
    [property: JsonIgnore] string Evidence,
    [property: JsonProperty("provider")] string Provider,
    [property: JsonProperty("requested_model")] string RequestedModel,
    [property: JsonProperty("model")] string Model,
    [property: JsonProperty("routed_provider")] JToken RoutedProvider,
    [property: JsonProperty("provider_request_id")] JToken ProviderRequestId,
    [property: JsonProperty("usage")] JObject Usage,
    [property: JsonProperty("latency_ms")] double LatencyMs,
    [property: JsonProperty("received_at_utc")] string ReceivedAtUtc
)
{
    [JsonProperty("remote")]
    public bool Remote => true;
}

internal sealed record DecisionEvaluatorSource(
    [property: JsonProperty("provider")] string Provider,
    [property: JsonProperty("requested_model")] string RequestedModel,
    [property: JsonProperty("model")] string Model,
    [property: JsonProperty("routed_provider")] JToken RoutedProvider,
    [property: JsonProperty("provider_request_id")] JToken ProviderRequestId,
    [property: JsonProperty("usage")] JToken Usage
);

internal sealed record DecisionMetrics(
    [property: JsonProperty("input_tokens")] JToken InputTokens,
    [property: JsonProperty("generated_tokens")] JToken GeneratedTokens,
    [property: JsonProperty("cost")] JToken Cost
);

internal abstract record DecisionAnswer
{
    internal sealed record YesNo(bool Value) : DecisionAnswer;
    internal sealed record Choice(string Label) : DecisionAnswer;
    internal sealed record Score(double Value) : DecisionAnswer;
}

internal sealed record DecisionResult(
    DecisionAnswer Answer,
    string EvaluatorModel,
    IReadOnlyList<double> Probabilities = null,
    double? Confidence = null,
    DecisionEvaluatorSource Source = null,
    DecisionMetrics Metrics = null
);

internal sealed record DecisionRecord
{
    [JsonProperty("schema_version", NullValueHandling = NullValueHandling.Ignore)]
    public int? SchemaVersion { get; init; }

    [JsonProperty("time_utc", NullValueHandling = NullValueHandling.Ignore)]
    public string TimeUtc { get; init; }

    [JsonProperty("request_id", NullValueHandling = NullValueHandling.Ignore)]
    public string RequestId { get; init; }

    [JsonProperty("tag_index")]
    public int TagIndex { get; init; }

    [JsonProperty("source", NullValueHandling = NullValueHandling.Ignore)]
    public DecisionSource Source { get; init; }

    [JsonProperty("decision", NullValueHandling = NullValueHandling.Ignore)]
    public DecisionDefinition Definition { get; init; }

    [JsonProperty("decision_version", NullValueHandling = NullValueHandling.Ignore)]
    public string Version { get; init; }

    [JsonProperty("evaluator", NullValueHandling = NullValueHandling.Ignore)]
    public string Evaluator { get; init; }

    [JsonProperty("status")]
    public string Status { get; init; }

    [JsonProperty("message", NullValueHandling = NullValueHandling.Ignore)]
    public string Message { get; init; }

    [JsonProperty("error", NullValueHandling = NullValueHandling.Ignore)]
    public string Error { get; init; }

    [JsonProperty("latency_ms", NullValueHandling = NullValueHandling.Ignore)]
    public double? LatencyMs { get; init; }

    [JsonProperty("generation_skipped", NullValueHandling = NullValueHandling.Ignore)]
    public bool? GenerationSkipped { get; init; }

    [JsonProperty("skip_if", NullValueHandling = NullValueHandling.Ignore)]
    public string SkipIf { get; init; }

    [JsonIgnore]
    public DecisionResult Result { get; init; }

    [JsonProperty("answer", NullValueHandling = NullValueHandling.Ignore)]
    private object Answer =>
        Result?.Answer switch
        {
            DecisionAnswer.YesNo answer => answer.Value,
            DecisionAnswer.Choice answer => answer.Label,
            DecisionAnswer.Score answer => answer.Value,
            _ => null,
        };

    [JsonProperty("probabilities", NullValueHandling = NullValueHandling.Ignore)]
    public IReadOnlyList<double> Probabilities => Result?.Probabilities;

    [JsonProperty("evaluator_model", NullValueHandling = NullValueHandling.Ignore)]
    public string EvaluatorModel => Result?.EvaluatorModel;

    [JsonProperty("metrics", NullValueHandling = NullValueHandling.Ignore)]
    public DecisionMetrics Metrics => Result?.Metrics;

    [JsonProperty("confidence", NullValueHandling = NullValueHandling.Ignore)]
    public double? Confidence => Result?.Confidence;

    [JsonProperty("evaluator_source", NullValueHandling = NullValueHandling.Ignore)]
    public DecisionEvaluatorSource EvaluatorSource => Result?.Source;
}
