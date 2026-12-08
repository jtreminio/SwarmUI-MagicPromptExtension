using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hartsy.Extensions.MagicPromptExtension.WebAPI.Models;
using Microsoft.AspNetCore.Html;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Utils;
using SwarmUI.WebAPI;

namespace Hartsy.Extensions.MagicPromptExtension.WebAPI;

public static class MagicPromptPermissions
{
    public static readonly PermInfoGroup MagicPromptPermGroup = new(
        "MagicPrompt",
        "Permissions related to MagicPrompt functionality for API calls and settings."
    );
    public static readonly PermInfo PermPhoneHome = Permissions.Register(
        new(
            "magicprompt_phone_home",
            "Phone Home",
            "Allows the extension to make outbound calls to retrieve external data.",
            PermissionDefault.POWERUSERS,
            MagicPromptPermGroup
        )
    );
    public static readonly PermInfo PermSaveConfig = Permissions.Register(
        new(
            "magicprompt_save_config",
            "Save Configuration",
            "Allows the user to save configuration settings.",
            PermissionDefault.POWERUSERS,
            MagicPromptPermGroup
        )
    );
    public static readonly PermInfo PermReadConfig = Permissions.Register(
        new(
            "magicprompt_read_config",
            "Read Configuration",
            "Allows the user to read configuration settings.",
            PermissionDefault.POWERUSERS,
            MagicPromptPermGroup
        )
    );
    public static readonly PermInfo PermGetModels = Permissions.Register(
        new(
            "magicprompt_get_models",
            "Get Models",
            "Allows the user to retrieve the list of available models.",
            PermissionDefault.POWERUSERS,
            MagicPromptPermGroup
        )
    );
    public static readonly PermInfo PermResetConfig = Permissions.Register(
        new(
            "magicprompt_reset_config",
            "Reset Configuration",
            "Allows the user to reset configuration settings.",
            PermissionDefault.POWERUSERS,
            MagicPromptPermGroup
        )
    );
    public static readonly PermInfo PermClearCache = Permissions.Register(
        new(
            "magicprompt_clear_cache",
            "Clear Cache",
            "Allows the user to clear shared cached prompt responses and decision results.",
            PermissionDefault.ADMINS,
            MagicPromptPermGroup
        )
    );
    public static readonly PermInfo PermReadStats = Permissions.Register(
        new(
            "magicprompt_read_stats",
            "Read Stats",
            "Allows the user to view shared MagicPrompt model stats.",
            PermissionDefault.POWERUSERS,
            MagicPromptPermGroup
        )
    );
    public static readonly PermInfo PermResetStats = Permissions.Register(
        new(
            "magicprompt_reset_stats",
            "Reset Stats",
            "Allows the user to reset shared stats for a MagicPrompt model.",
            PermissionDefault.ADMINS,
            MagicPromptPermGroup
        )
    );
}

[API.APIClass("API routes related to MagicPromptExtension extension")]
public class MagicPromptAPI
{
    /// <summary>Registers the API calls for the extension, enabling methods to be called from JavaScript with appropriate permissions.</summary>
    public static void Register()
    {
        API.RegisterAPICall(
            LLMAPICalls.MagicPromptPhoneHome,
            true,
            MagicPromptPermissions.PermPhoneHome
        );
        API.RegisterAPICall(
            SessionSettings.GetMagicPromptSettings,
            false,
            MagicPromptPermissions.PermReadConfig
        );
        API.RegisterAPICall(
            SessionSettings.SaveMagicPromptSettings,
            false,
            MagicPromptPermissions.PermSaveConfig
        );
        API.RegisterAPICall(
            SessionSettings.ChangeMagicPromptModelPreference,
            false,
            MagicPromptPermissions.PermSaveConfig
        );
        API.RegisterAPICall(
            SessionSettings.ResetMagicPromptSettings,
            false,
            MagicPromptPermissions.PermResetConfig
        );
        API.RegisterAPICall(ClearMagicPromptCache, false, MagicPromptPermissions.PermClearCache);
        API.RegisterAPICall(
            LLMAPICalls.GetMagicPromptModels,
            true,
            MagicPromptPermissions.PermGetModels
        );
        API.RegisterAPICall(
            OpenRouterDecisions.GetMagicPromptDecisionModels,
            true,
            MagicPromptPermissions.PermGetModels
        );
        API.RegisterAPICall(InspectMagicPrompt, false, Permissions.BasicImageGeneration);
        API.RegisterAPICall(GetMagicPromptStats, false, MagicPromptPermissions.PermReadStats);
        API.RegisterAPICall(ResetMagicPromptStats, false, MagicPromptPermissions.PermResetStats);
        // All key types must be added to the accepted list first
        string[] keyTypes = ["openrouter_api", "openaiapi_local"];
        foreach (string keyType in keyTypes)
        {
            BasicAPIFeatures.AcceptedAPIKeyTypes.Add(keyType);
        }
        // Register API Key tables for each backend
        RegisterApiKeyIfNeeded(
            "openrouter_api",
            "openrouter",
            "OpenRouter",
            "https://openrouter.ai/keys",
            new HtmlString(
                "To use OpenRouter models in MagicPrompt, you must set your OpenRouter API key. OpenRouter gives you access to many different models through a single API."
            )
        );
        RegisterApiKeyIfNeeded(
            "openaiapi_local",
            "openaiapi",
            "OpenAI API (Local)",
            "#",
            new HtmlString(
                "For connecting to local servers that implement the OpenAI API schema (like LM Studio, text-generation-webui, or LocalAI). You may need to provide API keys or connection details depending on your local setup."
            )
        );
    }

    public static Task<JObject> InspectMagicPrompt(string prompt) =>
        Task.FromResult(PromptInspector.Inspect(prompt ?? ""));

    public static Task<JObject> ClearMagicPromptCache()
    {
        MagicPromptExtension.ClearPromptCache();
        return Task.FromResult(new JObject { ["success"] = true });
    }

    public static Task<JObject> GetMagicPromptStats() => StatsResponse(ModelStats.Read);

    public static Task<JObject> ResetMagicPromptStats(string provider, string model)
    {
        if (provider is not ("openrouter" or "openaiapi") || string.IsNullOrWhiteSpace(model))
        {
            return Task.FromResult(
                CreateErrorResponse("Choose a valid MagicPrompt provider and model.")
            );
        }

        return StatsResponse(() => ModelStats.Reset(provider, model));
    }

    private static Task<JObject> StatsResponse(Func<JArray> operation)
    {
        try
        {
            return Task.FromResult(new JObject { ["success"] = true, ["models"] = operation() });
        }
        catch (Exception ex)
        {
            Logs.Warning($"MagicPrompt: could not access model stats: {ex.Message}");
            return Task.FromResult(
                CreateErrorResponse("Could not access MagicPrompt stats. See SwarmUI logs.")
            );
        }
    }

    /// <summary>Safely registers an API key if it's not already registered</summary>
    private static void RegisterApiKeyIfNeeded(
        string keyType,
        string jsPrefix,
        string title,
        string createLink,
        HtmlString infoHtml
    )
    {
        try
        {
            if (!UserUpstreamApiKeys.KeysByType.ContainsKey(keyType))
            {
                UserUpstreamApiKeys.Register(new(keyType, jsPrefix, title, createLink, infoHtml));
                Logs.Debug($"Registered API key type: {keyType}");
            }
            else
            {
                Logs.Debug($"API key type '{keyType}' already registered, skipping registration");
            }
        }
        catch (Exception ex)
        {
            Logs.Warning($"Failed to register API key type '{keyType}': {ex.Message}");
        }
    }

    /// <summary>Makes the JSON response into a structured object and extracts the message content based on the backend type.</summary>
    /// <returns>The rewritten prompt, or null if deserialization fails.</returns>
    public static async Task<string> DeserializeResponse(
        HttpResponseMessage response,
        string llmBackend
    )
    {
        try
        {
            string responseContent = await response.Content.ReadAsStringAsync();
            JsonSerializerOptions jsonSerializerOptions = new()
            {
                PropertyNameCaseInsensitive = true,
            };
            string messageContent = null;
            switch (llmBackend.ToLower())
            {
                case "openaiapi":
                    OpenAIAPIResponse openAIAPIResponse =
                        System.Text.Json.JsonSerializer.Deserialize<OpenAIAPIResponse>(
                            responseContent,
                            jsonSerializerOptions
                        );
                    if (openAIAPIResponse?.Choices != null && openAIAPIResponse.Choices.Count > 0)
                    {
                        messageContent = openAIAPIResponse.Choices[0].Message.Content;
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            "The response from the OpenAI-compatible API could not be processed (no choices found)"
                        );
                    }
                    break;
                case "openrouter":
                    // First check for error response using the ErrorHandler
                    if (
                        ErrorHandler.TryParseOpenRouterError(
                            responseContent,
                            response.StatusCode,
                            out ErrorType errorType,
                            out string errorMessage
                        )
                    )
                    {
                        throw new InvalidOperationException(
                            ErrorHandler.FormatErrorMessage(errorType, errorMessage, llmBackend)
                        );
                    }
                    OpenRouterResponse openRouterResponse =
                        JsonConvert.DeserializeObject<OpenRouterResponse>(responseContent);
                    if (openRouterResponse?.Choices != null && openRouterResponse.Choices.Count > 0)
                    {
                        OpenRouterChoice choice = openRouterResponse.Choices[0];
                        if (choice.Error != null || choice.FinishReason == "error")
                        {
                            throw new InvalidOperationException(
                                choice.Error?.Message
                                    ?? "OpenRouter could not complete this request."
                            );
                        }
                        if (
                            choice.FinishReason == "length"
                            || choice.NativeFinishReason == "length"
                        )
                        {
                            Logs.Warning(
                                $"OpenRouter response was cut off due to token limit. Model: {openRouterResponse.Model}"
                            );
                            throw new InvalidOperationException(
                                ErrorHandler.FormatErrorMessage(
                                    ErrorType.TokenLimit,
                                    $"The response from {openRouterResponse.Model} was cut off because it reached the maximum allowed length.",
                                    "openrouter"
                                )
                            );
                        }
                        OpenRouterMessage message = choice.Message;
                        if (message != null)
                        {
                            // Handle both string and object content
                            messageContent = message.Content?.ToString();
                            if (string.IsNullOrEmpty(messageContent) && message.Content != null)
                            {
                                // Try to extract content from a structured response
                                try
                                {
                                    Dictionary<string, string> contentObj =
                                        JsonConvert.DeserializeObject<Dictionary<string, string>>(
                                            message.Content.ToString()
                                        );
                                    if (
                                        contentObj != null
                                        && contentObj.TryGetValue("text", out string value)
                                    )
                                    {
                                        messageContent = value;
                                    }
                                }
                                catch
                                {
                                    // If we can't parse as JSON, use the content as is
                                    messageContent = message.Content.ToString();
                                }
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(messageContent))
                    {
                        throw new InvalidOperationException(
                            "The response from OpenRouter could not be processed (no choices found)"
                        );
                    }
                    break;
                default:
                    throw new InvalidOperationException("Unsupported LLM backend.");
            }
            if (!string.IsNullOrEmpty(messageContent) && messageContent.StartsWith("AI: "))
            {
                messageContent = messageContent[4..].TrimStart();
            }
            return messageContent;
        }
        catch (Exception ex)
        {
            Logs.Error($"Error deserializing response: {ex.Message}");
            ErrorType detectedErrorType = ErrorHandler.ConvertStringToErrorType(
                ErrorHandler.DetectErrorType(ex.Message, response.StatusCode, llmBackend)
            );
            throw new InvalidOperationException(
                ErrorHandler.FormatErrorMessage(detectedErrorType, ex.Message, llmBackend)
            );
        }
    }

    /// <summary>OpenRouter exposes prices as USD dollars per token; format for UI as USD per million output tokens.</summary>
    internal static string FormatOpenRouterCompletionCostPerMillionOut(string completionUsdPerToken)
    {
        if (string.IsNullOrWhiteSpace(completionUsdPerToken))
        {
            return null;
        }

        if (
            !decimal.TryParse(
                completionUsdPerToken.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out decimal perToken
            )
        )
        {
            return null;
        }

        decimal perMillion = perToken * 1_000_000m;
        return $"${perMillion.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";
    }

    internal static double? TryGetOpenRouterOutputUsdPerMillion(string completionUsdPerToken)
    {
        if (string.IsNullOrWhiteSpace(completionUsdPerToken))
        {
            return null;
        }

        if (
            !decimal.TryParse(
                completionUsdPerToken.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture,
                out decimal perToken
            )
        )
        {
            return null;
        }

        return (double)(perToken * 1_000_000m);
    }

    /// <summary>Deserializes the API response into a list of models.</summary>
    /// <returns>A list of models or null if deserialization fails.</returns>
    public static List<ModelData> DeserializeModels(string responseContent, string backend)
    {
        try
        {
            switch (backend)
            {
                case "openaiapi":
                    OpenAIAPIResponse openAIAPIResponse =
                        JsonConvert.DeserializeObject<OpenAIAPIResponse>(responseContent);
                    if (openAIAPIResponse?.Data != null)
                    {
                        return
                        [
                            .. openAIAPIResponse.Data.Select(x => new ModelData
                            {
                                Model = x.Id,
                                Name = x.Id,
                                Created = x.Created > 0 ? x.Created : null,
                            }),
                        ];
                    }
                    else
                    {
                        Logs.Error("Data array is null or empty in OpenAI API response.");
                        throw new InvalidOperationException(
                            "Failed to retrieve models from OpenAI API. The response data was empty or invalid."
                        );
                    }
                case "openrouter":
                    try
                    {
                        OpenRouterError errorResponse =
                            JsonConvert.DeserializeObject<OpenRouterError>(responseContent);
                        if (errorResponse?.Error != null)
                        {
                            Logs.Error($"OpenRouter API error: {errorResponse.Error.Message}");
                            throw new Exception(
                                $"OpenRouter API error: {errorResponse.Error.Message}"
                            );
                        }
                        OpenRouterResponse openRouterResponse =
                            JsonConvert.DeserializeObject<OpenRouterResponse>(responseContent);
                        if (openRouterResponse?.Data != null)
                        {
                            return
                            [
                                .. openRouterResponse.Data.Select(x => new ModelData
                                {
                                    Model = x.Id,
                                    Name = x.Name ?? x.Id,
                                    CostOut = FormatOpenRouterCompletionCostPerMillionOut(
                                        x.Pricing?.Completion
                                    ),
                                    Created = x.Created != 0 ? x.Created : null,
                                    OutUsdPerMillion = TryGetOpenRouterOutputUsdPerMillion(
                                        x.Pricing?.Completion
                                    ),
                                }),
                            ];
                        }
                        Logs.Error("OpenRouter response contains no model data");
                        throw new InvalidOperationException(
                            "Failed to retrieve models from OpenRouter. The response data was empty or invalid."
                        );
                    }
                    catch (Exception ex)
                    {
                        Logs.Error($"Error parsing OpenRouter response: {ex.Message}");
                        throw;
                    }
                default:
                    Logs.Error("Unsupported backend type.");
                    throw new InvalidOperationException("Unsupported backend type.");
            }
        }
        catch (Exception ex)
        {
            Logs.Error($"Error deserializing models: {ex.Message}");
            ErrorType detectedErrorType = ErrorHandler.ConvertStringToErrorType(
                ErrorHandler.DetectErrorType(ex.Message, HttpStatusCode.OK, backend)
            );
            throw new InvalidOperationException(
                ErrorHandler.FormatErrorMessage(detectedErrorType, ex.Message, backend)
            );
        }
    }

    public static JObject CreateSuccessResponse(
        string response,
        List<ModelData> models = null,
        JObject settings = null,
        bool audioInputSent = false
    )
    {
        JObject result = new()
        {
            ["success"] = true,
            ["response"] = response,
            ["models"] = models != null ? JArray.FromObject(models) : null,
            ["settings"] = settings,
        };
        if (audioInputSent)
        {
            result["audioInputSent"] = true;
        }
        return result;
    }

    /// <summary>Creates a JSON object for a failure, includes the error message.</summary>
    /// <returns>The success bool and the error to the JavaScript function that called it.</returns>
    public static JObject CreateErrorResponse(string errorMessage)
    {
        return new JObject { { "success", false }, { "error", errorMessage } };
    }
}
