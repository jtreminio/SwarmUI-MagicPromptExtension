using System.Net;
using MagicPromptExtension.WebAPI;
using MagicPromptExtension.WebAPI.Models;
using Newtonsoft.Json.Linq;

namespace MagicPromptExtension.Tests;

internal static class MagicPromptAudioChecks
{
    internal static async Task Run()
    {
        foreach (string format in new[] { "wav", "mp3" })
        {
            BackendSchema.MessageContent content = new()
            {
                Instructions = "Describe sound.",
                Text = "Time the cuts.",
                Audio = new("AQID", format),
            };
            JObject body = JObject.FromObject(
                BackendSchema.GetSchemaType("openrouter", content, "test/audio")
            );
            JToken expected = JArray.Parse(
                $$$"""
                [
                    {"role":"system","content":"Describe sound."},
                    {"role":"user","content":[
                        {"type":"text","text":"Time the cuts."},
                        {"type":"input_audio","input_audio":{"data":"AQID","format":"{{{format}}}"}}
                    ]}
                ]
                """
            );
            Require(
                JToken.DeepEquals(expected, body["messages"]),
                $"OpenRouter {format} request sent the wrong content"
            );
        }

        foreach (
            string invalid in new[]
            {
                "null",
                "[]",
                "{}",
                """{"data":1234,"format":"wav"}""",
                """{"data":"AQID","format":"ogg"}""",
                """{"data":"data:audio/wav;base64,AQID","format":"wav"}""",
                """{"data":" ","format":"wav"}""",
            }
        )
        {
            JObject result = await LLMAPICalls.MagicPromptPhoneHome(Request(JToken.Parse(invalid)));
            Require(
                result["success"]?.Value<bool>() == false
                    && result["error"]?.ToString().Contains("raw base64") == true,
                $"Phone Home accepted invalid audio input {invalid}"
            );
        }

        SettingsResult localSettings = new(
            true,
            JObject.Parse("""{"backend":"openaiapi"}""")
        );
        ChatResult local = await LLMAPICalls.MagicPromptPhoneHomeForGeneration(
            new(
                new BackendSchema.MessageContent
                {
                    Text = "Time the cuts.",
                    Audio = new("AQID", "wav"),
                },
                "test/audio"
            ),
            null,
            CancellationToken.None,
            false,
            localSettings
        );
        Require(
            !local.Success && local.Error.Contains("requires the OpenRouter backend"),
            "Phone Home failed to reject audio with a local backend"
        );

        JObject audioReply = JObject.FromObject(
            new MagicPromptResponse("Dialogue", AudioInputSent: true)
        );
        Require(
            audioReply["audioInputSent"] is JValue { Type: JTokenType.Boolean, Value: true },
            "Successful audio responses must acknowledge the attached audio"
        );
        Require(
            JObject.FromObject(new MagicPromptResponse("Dialogue"))["audioInputSent"] == null,
            "Text responses must omit the audio acknowledgement"
        );

        await ExpectProviderError(
            """{"error":{"code":400,"message":"Audio file is malformed"}}""",
            "Audio file is malformed"
        );
        await ExpectProviderError(
            """
            {"choices":[{"finish_reason":"error","error":{"code":502,"message":"Audio provider failed"},
                         "message":{"role":"assistant","content":"Partial response"}}]}
            """,
            "Audio provider failed"
        );
    }

    private static JObject Request(JToken audio) =>
        new()
        {
            ["modelId"] = "test/audio",
            ["messageContent"] = new JObject { ["text"] = "Time the cuts.", ["audio"] = audio },
        };

    private static async Task ExpectProviderError(string body, string expected)
    {
        using HttpResponseMessage response = new(HttpStatusCode.OK)
        {
            Content = new StringContent(body),
        };
        try
        {
            await MagicPromptAPI.DeserializeResponse(response, "openrouter");
        }
        catch (InvalidOperationException ex)
            when (ex.Message.Contains(expected, StringComparison.Ordinal))
        {
            return;
        }
        throw new Exception($"Expected OpenRouter error '{expected}'");
    }

    private static void Require(bool condition, string name)
    {
        if (!condition)
        {
            throw new Exception(name);
        }
    }
}
