using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MagicPromptExtension.WebAPI.Models;

internal sealed record SettingsResult(
    bool Success,
    JObject Settings = null,
    string Error = null,
    DecisionSettings Decisions = null
)
{
    public SettingsView View => Settings == null ? null : new(Settings);

    public JObject ToSettingsJson()
    {
        JObject settings = (JObject)Settings?.DeepClone();
        if (settings != null && Decisions != null)
        {
            settings["decisions"] = JObject.FromObject(Decisions);
        }
        return settings;
    }
}

internal sealed class SettingsView(JObject settings)
{
    public string Backend
    {
        get => settings["backend"]?.ToString();
        set => settings["backend"] = value;
    }

    public InstructionSettingsView Instructions =>
        settings["instructions"] is JToken instructions ? new(instructions) : null;
    public bool HasBackends => settings["backends"] is JObject;
    public IEnumerable<string> InstructionOrder =>
        (settings["instructionOrder"] as JArray ?? [])
            .Where(value => value.Type == JTokenType.String)
            .Values<string>();

    public BackendSettingsView GetBackend(string backend) =>
        (settings["backends"] as JObject)?[backend] is JObject config ? new(config) : null;

    public IEnumerable<string> GetModelIds(string preference, string backend) =>
        ((settings[preference] as JObject)?[backend] as JArray ?? []).Values<string>();
}

internal sealed record CustomInstruction(string Id, string Title, string Content, bool Json);

internal sealed class InstructionSettingsView(JToken instructions)
{
    private JObject Custom => instructions["custom"] as JObject;
    public string Prompt => GetText("prompt");
    public string RandomPrompt => GetText("randomprompt");
    public string InstructionGen => GetText("instructiongen");

    public string GetText(string id) => instructions[id]?.Type == JTokenType.String
        ? instructions[id].ToString() : null;

    public bool ExpectsJson(string id) =>
        (instructions["jsonResponses"] as JObject)?[id] is JValue { Value: true };

    public CustomInstruction FindCustom(string id) =>
        instructions["custom"]?[id] is JToken value ? ReadCustom(id, value) : null;

    public IEnumerable<CustomInstruction> CustomInstructions =>
        (Custom?.Properties() ?? []).Select(property => ReadCustom(property.Name, property.Value));

    private static CustomInstruction ReadCustom(string id, JToken value) =>
        new(id, value["title"]?.ToString(), value["content"]?.ToString(),
            value["json"] is JValue { Value: true });
}

internal sealed class BackendSettingsView(JObject config)
{
    public string BaseUrl
    {
        get => config["baseurl"]?.ToString();
        set => config["baseurl"] = value;
    }

    public int? Timeout => config["timeout"]?.Value<int?>();
    public JObject Endpoints => config["endpoints"] as JObject;

    public string GetEndpoint(string endpointType) => Endpoints?[endpointType]?.ToString();
}

internal sealed record SettingsDefaults(
    [property: JsonProperty("backend")] string Backend,
    [property: JsonProperty("model")] string Model,
    [property: JsonProperty("decisions")] DecisionSettings Decisions,
    [property: JsonProperty("instructions")] InstructionDefaults Instructions,
    [property: JsonProperty("backends")] BackendDefaults Backends,
    [property: JsonProperty("blockedModels")] ModelPreferenceDefaults BlockedModels,
    [property: JsonProperty("favoritedModels")] ModelPreferenceDefaults FavoritedModels
);

internal sealed record InstructionDefaults(
    [property: JsonProperty("prompt")] string Prompt,
    [property: JsonProperty("randomprompt")] string RandomPrompt,
    [property: JsonProperty("instructiongen")] string InstructionGen
);

internal sealed record BackendDefaults(
    [property: JsonProperty("openaiapi")] BackendConfigDefaults OpenAiApi,
    [property: JsonProperty("openrouter")] BackendConfigDefaults OpenRouter
);

internal sealed record BackendConfigDefaults(
    [property: JsonProperty("baseurl")] string BaseUrl,
    [property: JsonProperty("unloadModel", NullValueHandling = NullValueHandling.Ignore)]
        bool? UnloadModel,
    [property: JsonProperty("timeout")] int Timeout,
    [property: JsonProperty("endpoints")] EndpointDefaults Endpoints
);

internal sealed record EndpointDefaults(
    [property: JsonProperty("chat")] string Chat,
    [property: JsonProperty("models")] string Models
);

internal sealed record ModelPreferenceDefaults(
    [property: JsonProperty("openrouter")] string[] OpenRouter,
    [property: JsonProperty("openaiapi")] string[] OpenAiApi
);
