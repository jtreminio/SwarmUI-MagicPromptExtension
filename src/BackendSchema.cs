using System.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace MagicPromptExtension;

/// <summary>Prompt request bodies for supported providers.</summary>
public static class BackendSchema
{
    public class MessageContent
    {
        public string Text { get; set; }
        public string Instructions { get; set; }
        public AudioInput Audio { get; set; }
    }

    public sealed record AudioInput(
        [property: JsonProperty("data")] string Data,
        [property: JsonProperty("format")] string Format
    );

    public sealed record ChatRequest(
        [property: JsonProperty("model")] string Model,
        [property: JsonProperty("messages")] IReadOnlyList<ChatMessage> Messages
    )
    {
        [JsonProperty("temperature", NullValueHandling = NullValueHandling.Ignore)]
        public double? Temperature { get; init; }

        [JsonProperty("top_p", NullValueHandling = NullValueHandling.Ignore)]
        public double? TopP { get; init; }

        [JsonProperty("stream")]
        public bool Stream => false;

        [JsonProperty("max_completion_tokens", NullValueHandling = NullValueHandling.Ignore)]
        public int? MaxCompletionTokens { get; init; }

        [JsonProperty("reasoning", NullValueHandling = NullValueHandling.Ignore)]
        public ChatReasoning Reasoning { get; init; }

        [JsonProperty("max_tokens", NullValueHandling = NullValueHandling.Ignore)]
        public int? MaxTokens { get; init; }

        [JsonProperty("reasoning_effort", NullValueHandling = NullValueHandling.Ignore)]
        public string ReasoningEffort { get; init; }
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum ChatRole
    {
        [EnumMember(Value = "system")]
        System,

        [EnumMember(Value = "user")]
        User,
    }

    public abstract record ChatMessage([property: JsonProperty("role")] ChatRole Role);

    private sealed record TextMessage(
        ChatRole Role,
        [property: JsonProperty("content")] string Content
    ) : ChatMessage(Role);

    private sealed record AudioMessage([property: JsonProperty("content")] ContentPart[] Content)
        : ChatMessage(ChatRole.User);

    private abstract record ContentPart([property: JsonProperty("type")] string Type);

    private sealed record TextPart([property: JsonProperty("text")] string Text)
        : ContentPart("text");

    private sealed record AudioPart([property: JsonProperty("input_audio")] AudioInput InputAudio)
        : ContentPart("input_audio");

    public sealed record ChatReasoning(
        [property: JsonProperty("enabled", NullValueHandling = NullValueHandling.Ignore)]
            bool? Enabled = null,
        [property: JsonProperty("effort", NullValueHandling = NullValueHandling.Ignore)]
            string Effort = null
    )
    {
        [JsonProperty("exclude")]
        public bool Exclude => true;
    }

    public static string NormalizeThinking(string thinking) =>
        thinking?.Trim().ToLowerInvariant() switch
        {
            "low" => "low",
            "medium" => "medium",
            "high" => "high",
            _ => "none",
        };

    public static ChatRequest GetSchemaType(
        string type,
        MessageContent content,
        string model,
        string thinking = "none"
    )
    {
        if (content == null || string.IsNullOrEmpty(model))
        {
            throw new ArgumentException("Content or model cannot be null or empty.");
        }
        type = type.ToLowerInvariant();
        if (type != "openrouter" && type != "openaiapi")
        {
            throw new ArgumentException($"Unsupported backend type: {type}");
        }
        thinking = NormalizeThinking(thinking);
        List<ChatMessage> messages = [];
        if (!string.IsNullOrEmpty(content.Instructions))
        {
            messages.Add(new TextMessage(ChatRole.System, content.Instructions));
        }
        if (content.Audio is AudioInput audio)
        {
            if (type != "openrouter")
            {
                throw new ArgumentException("Audio input requires the OpenRouter backend.");
            }
            ContentPart[] parts = string.IsNullOrEmpty(content.Text)
                ? [new AudioPart(audio)]
                : [new TextPart(content.Text), new AudioPart(audio)];
            messages.Add(new AudioMessage(parts));
        }
        else
        {
            messages.Add(new TextMessage(ChatRole.User, content.Text));
        }

        if (type == "openrouter")
        {
            return new ChatRequest(model, messages)
            {
                MaxCompletionTokens = 96000,
                Reasoning = thinking == "none" ? new(Enabled: false) : new(Effort: thinking),
            };
        }
        return new ChatRequest(model, messages)
        {
            Temperature = 1.0,
            TopP = 0.9,
            MaxTokens = thinking switch
            {
                "low" => 2024,
                "medium" => 4072,
                "high" => 8168,
                _ => 1000,
            },
            ReasoningEffort = thinking == "none" ? null : thinking,
        };
    }
}
