namespace Hartsy.Extensions.MagicPromptExtension;

/// <summary>Prompt request bodies for supported providers.</summary>
public static class BackendSchema
{
    public class MessageContent
    {
        public string Text { get; set; }
        public string Instructions { get; set; }
        public AudioInput Audio { get; set; }
    }

    public sealed record AudioInput(string Data, string Format);

    public static string NormalizeThinking(string thinking) =>
        thinking?.Trim().ToLowerInvariant() switch
        {
            "low" => "low",
            "medium" => "medium",
            "high" => "high",
            _ => "none",
        };

    public static object GetSchemaType(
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
        List<object> messages = [];
        if (!string.IsNullOrEmpty(content.Instructions))
        {
            messages.Add(new { role = "system", content = content.Instructions });
        }
        object userContent = content.Text;
        if (content.Audio is AudioInput audio)
        {
            if (type != "openrouter")
            {
                throw new ArgumentException("Audio input requires the OpenRouter backend.");
            }
            List<object> parts = [];
            if (!string.IsNullOrEmpty(content.Text))
            {
                parts.Add(new { type = "text", text = content.Text });
            }
            parts.Add(
                new
                {
                    type = "input_audio",
                    input_audio = new { data = audio.Data, format = audio.Format },
                }
            );
            userContent = parts;
        }
        messages.Add(new { role = "user", content = userContent });
        Dictionary<string, object> body = new()
        {
            ["model"] = model,
            ["messages"] = messages.ToArray(),
            ["temperature"] = 1.0,
            ["top_p"] = 0.9,
            ["stream"] = false,
        };
        if (type == "openrouter")
        {
            body["max_completion_tokens"] = 96000;
            body["reasoning"] =
                thinking == "none"
                    ? new { enabled = false, exclude = true }
                    : new { effort = thinking, exclude = true };
        }
        else
        {
            body["max_tokens"] = thinking switch
            {
                "low" => 2024,
                "medium" => 4072,
                "high" => 8168,
                _ => 1000,
            };
            if (thinking != "none")
            {
                body["reasoning_effort"] = thinking;
            }
        }
        return body;
    }
}
