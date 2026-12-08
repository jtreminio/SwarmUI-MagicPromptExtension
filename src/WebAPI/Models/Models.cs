using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MagicPromptExtension.WebAPI.Models;

internal sealed record ApiError([property: JsonProperty("error")] string Error)
{
    [JsonProperty("success", Order = -1)]
    public bool Success => false;
}

internal sealed record ApiSuccess
{
    [JsonProperty("success")]
    public bool Success => true;
}

internal sealed record MagicPromptResponse(
    [property: JsonProperty("response", NullValueHandling = NullValueHandling.Include)]
        string Response = null,
    [property: JsonProperty("models", NullValueHandling = NullValueHandling.Include)]
        IReadOnlyList<ModelData> Models = null,
    [property: JsonProperty("settings", NullValueHandling = NullValueHandling.Include)]
        JObject Settings = null,
    [property: JsonProperty("audioInputSent", NullValueHandling = NullValueHandling.Ignore)]
        bool? AudioInputSent = null
)
{
    [JsonProperty("success", Order = -1)]
    public bool Success => true;
}

/// <summary>Provider-independent model catalog entry.</summary>
public class ModelData
{
    [JsonProperty("name")]
    public string Name { get; set; }

    [JsonProperty("model")]
    public string Model { get; set; }

    [JsonProperty("costOut", NullValueHandling = NullValueHandling.Ignore)]
    public string CostOut { get; set; }

    [JsonProperty("created", NullValueHandling = NullValueHandling.Ignore)]
    public long? Created { get; set; }

    [JsonProperty("outUsdPerMillion", NullValueHandling = NullValueHandling.Ignore)]
    public double? OutUsdPerMillion { get; set; }
}

internal sealed record DecisionModel(
    [property: JsonProperty("model")] string Model,
    [property: JsonProperty("name")] JToken Name,
    [property: JsonProperty("created")] JToken Created,
    [property: JsonProperty("costIn")] string CostIn,
    [property: JsonProperty("costOut")] string CostOut,
    [property: JsonProperty("costRequest")] string CostRequest
)
{
    [JsonProperty("decisionModel")]
    public bool IsDecisionModel => true;
}
