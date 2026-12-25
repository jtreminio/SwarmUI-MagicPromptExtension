using System.Buffers.Text;
using System.Net.Http;
using MagicPromptExtension.WebAPI.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Core;
using SwarmUI.Utils;
using SwarmUI.WebAPI;
using static MagicPromptExtension.BackendSchema;

namespace MagicPromptExtension.WebAPI;

internal sealed record ChatPrompt(
    MessageContent Content,
    string ModelId,
    string Action = "prompt",
    string Thinking = "none"
);

internal sealed class ChatResult
{
    private ChatResult(
        string response,
        string error,
        bool audioInputSent = false,
        DecisionSource decisionSource = null
    )
    {
        Response = response;
        Error = error;
        AudioInputSent = audioInputSent;
        DecisionSource = decisionSource;
    }

    internal string Response { get; }
    internal string Error { get; }
    internal bool Success => Response != null;
    internal bool AudioInputSent { get; }
    internal DecisionSource DecisionSource { get; }
    internal ModelStats.Receipt StatsReceipt { get; set; }

    internal static ChatResult Succeeded(
        string response,
        bool audioInputSent = false,
        DecisionSource decisionSource = null
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(response);
        return new(response, null, audioInputSent, decisionSource);
    }

    internal static ChatResult Failed(string error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        return new(null, error);
    }
}

public class LLMAPICalls : MagicPromptAPI
{
    protected static readonly HttpClient HttpClient = CreateHttpClient();

    private sealed record ModelCatalog(
        [property: JsonProperty("models")] IReadOnlyList<ModelData> Models = null,
        [property: JsonIgnore] SettingsResult SettingsResult = null,
        [property: JsonIgnore] string Error = null
    )
    {
        [JsonProperty("success", Order = -1)]
        public bool Success => Error is null;

        [JsonProperty("settings")]
        public JObject Settings => SettingsResult.ToSettingsJson();
    }

    // Disable global timeout; per-request CancellationTokenSource controls timeout instead
    private static HttpClient CreateHttpClient()
    {
        var client = NetworkBackendUtils.MakeHttpClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        return client;
    }

    /// <summary>Fetches available models from the LLM API endpoint.</summary>
    /// <returns>A JSON object containing the models or an error message.</returns>
    public static async Task<JObject> GetMagicPromptModels(
        Session session,
        string backend = null,
        string baseurl = null
    )
    {
        ModelCatalog result = await FetchModels(session, backend, baseurl);
        return result.Success ? JObject.FromObject(result) : CreateErrorResponse(result.Error);
    }

    internal static async Task<IReadOnlyList<ModelData>> FetchModelRows(Session session) =>
        (await FetchModels(session)).Models ?? [];

    private static async Task<ModelCatalog> FetchModels(
        Session session,
        string backend = null,
        string baseurl = null
    )
    {
        try
        {
            // Get current settings
            SettingsResult sessionSettings = SessionSettings.ReadMagicPromptSettings();
            if (!sessionSettings.Success)
            {
                return new(Error: sessionSettings.Error ?? "Failed to load settings");
            }
            SettingsView settings = sessionSettings.View;
            if (settings == null)
            {
                return new(Error: "Configuration not found. Please check your settings.");
            }
            if (!string.IsNullOrEmpty(backend))
            {
                backend = backend.ToLowerInvariant();
                if (backend != "openrouter" && backend != "openaiapi")
                {
                    return new(Error: $"Unsupported backend: {backend}");
                }
                settings.Backend = backend;
                if (backend == "openaiapi" && !string.IsNullOrWhiteSpace(baseurl))
                {
                    BackendSettingsView config = settings.GetBackend(backend);
                    string savedUrl = config.BaseUrl;
                    if (
                        baseurl != savedUrl
                        && session?.User?.HasPermission(MagicPromptPermissions.PermSaveConfig)
                            != true
                    )
                    {
                        return new(
                            Error: "Changing the model server URL requires permission to save "
                                + "MagicPrompt settings."
                        );
                    }
                    config.BaseUrl = baseurl;
                }
            }
            string chatBackend = settings.Backend?.ToLower() ?? "openrouter";
            // Get chat models
            List<ModelData> chatModels = await GetModelsForBackend(chatBackend, settings, session);
            if (chatModels == null || !chatModels.Any())
            {
                return new(
                    Error: $"Failed to fetch models for {chatBackend}. Please check your API key "
                        + "and try again."
                );
            }
            return new(chatModels, sessionSettings);
        }
        catch (Exception ex)
        {
            Logs.Error($"MagicPromptExtension.LLMAPICalls: Exception occurred: {ex.Message}");
            return new(
                Error: "Unexpected error while fetching models:\n"
                    + $"{ex.Message}\n\n"
                    + "Common solutions:\n"
                    + "1. Restart your LLM backend\n"
                    + "2. Check your system resources\n"
                    + "3. Verify your configuration\n\n"
                    + "4. Check the provider and timeout in MagicPrompt settings"
            );
        }
    }

    private static async Task<List<ModelData>> GetModelsForBackend(
        string backend,
        SettingsView settings,
        Session session = null
    )
    {
        // Get endpoint based on backend
        string endpoint = GetEndpoint(backend, settings, "models");
        if (string.IsNullOrEmpty(endpoint))
        {
            string errorMessage = $"Failed to get endpoint for backend: {backend}";
            Logs.Error($"MagicPromptExtension.LLMAPICalls: {errorMessage}");
            return [];
        }
        // Create and configure request
        HttpRequestMessage request = new(HttpMethod.Get, endpoint);
        if (!ConfigureRequest(request, backend, settings, session, out string error))
        {
            Logs.Error($"MagicPromptExtension.LLMAPICalls: {error}");
            return [];
        }

        // Send request and handle response
        try
        {
            // Log the target endpoint and backend for diagnostics
            Logs.Debug($"[MagicPrompt] Fetching models | backend={backend} | endpoint={endpoint}");
            // Get timeout from backend settings, defaulting to 20 seconds for model listing
            int timeoutSec = GetBackendTimeout(settings, backend, defaultTimeout: 20);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
            HttpResponseMessage response = await HttpClient.SendAsync(request, cts.Token);
            string responseContent = await response.Content.ReadAsStringAsync();

            if (response.IsSuccessStatusCode)
            {
                List<ModelData> models = MagicPromptAPI.DeserializeModels(responseContent, backend);
                return models ?? [];
            }
            else
            {
                // Process error using the ErrorHandler
                string errorMessage = ErrorHandler.ProcessErrorResponse(
                    responseContent,
                    response.StatusCode,
                    backend
                );
                Logs.Error(
                    $"MagicPromptExtension.LLMAPICalls: Error fetching models for {backend}: {errorMessage}"
                );
                return [];
            }
        }
        catch (System.Threading.Tasks.TaskCanceledException)
        {
            Logs.Error(
                $"MagicPromptExtension.LLMAPICalls: Model listing request timed out for backend {backend} ({endpoint})"
            );
            return [];
        }
        catch (OperationCanceledException)
        {
            Logs.Error(
                "MagicPromptExtension.LLMAPICalls: Model listing request was canceled (timeout) "
                    + $"for backend {backend} ({endpoint})"
            );
            return [];
        }
        catch (HttpRequestException ex)
        {
            // Handle network connectivity issues
            Logs.Error(
                $"MagicPromptExtension.LLMAPICalls: HTTP request error fetching models for {backend}: {ex.Message}"
            );
            return [];
        }
        catch (Exception ex)
        {
            Logs.Error(
                $"MagicPromptExtension.LLMAPICalls: Exception fetching models for {backend}: {ex.Message}"
            );
            return [];
        }
    }

    /// <summary>Gets the appropriate endpoint for model listing based on the backend.</summary>
    /// <param name="backend">The LLM backend being used.</param>
    /// <param name="settings">The current settings object.</param>
    /// <param name="endpointType">The type of endpoint (chat or models)</param>
    /// <returns>The endpoint URL for model listing.</returns>
    private static string GetEndpoint(string backend, SettingsView settings, string endpointType)
    {
        BackendSettingsView backendConfig = settings.GetBackend(backend);
        if (backendConfig == null)
        {
            return string.Empty;
        }
        string baseUrl = backendConfig.BaseUrl;
        JObject endpoints = backendConfig.Endpoints;
        if (string.IsNullOrEmpty(baseUrl) || endpoints == null)
        {
            Logs.Error(
                $"MagicPromptExtension.LLMAPICalls: Invalid configuration for backend {backend}: "
                    + $"BaseUrl={baseUrl}, Endpoints={endpoints}"
            );
            return string.Empty;
        }
        string endpoint = backendConfig.GetEndpoint(endpointType);
        if (string.IsNullOrEmpty(endpoint))
        {
            Logs.Error($"{endpointType} endpoint not found for backend {backend}");
            return string.Empty;
        }
        // Ensure the base URL doesn't end with a slash and the endpoint starts with one
        baseUrl = baseUrl.TrimEnd('/');
        endpoint = endpoint.StartsWith($"/") ? endpoint : "/" + endpoint;
        string fullUrl = $"{baseUrl}{endpoint}";
        return fullUrl;
    }

    /// <summary>Configures the HTTP request with appropriate headers based on the backend.</summary>
    /// <param name="request">The HTTP request to configure.</param>
    /// <param name="backend">The LLM backend being used.</param>
    /// <param name="settings">The current settings object.</param>
    /// <param name="session">The current user session.</param>
    /// <param name="error">Output parameter for any error message.</param>
    /// <returns>True if configuration was successful, false otherwise.</returns>
    internal static bool ConfigureRequest(
        HttpRequestMessage request,
        string backend,
        SettingsView settings,
        Session session,
        out string error
    )
    {
        // Initialize error message as empty
        error = string.Empty;
        // Validate input parameters
        if (request == null)
        {
            error = ErrorHandler.FormatErrorMessage(
                ErrorType.Generic,
                "HTTP request object is null"
            );
            return false;
        }
        if (string.IsNullOrEmpty(backend))
        {
            error = ErrorHandler.FormatErrorMessage(
                ErrorType.Generic,
                "Backend name is null or empty"
            );
            return false;
        }
        // Get backends configuration
        if (!settings.HasBackends)
        {
            error = ErrorHandler.FormatErrorMessage(
                ErrorType.Generic,
                "Backend configuration not found"
            );
            return false;
        }
        // Normalize backend name for consistency
        backend = backend.ToLower();
        // Process based on backend type
        switch (backend)
        {
            case "openrouter":
                string openRouterKey =
                    session?.User?.GetGenericData("openrouter_api", "key")
                    ?? Program.Sessions.GenericSharedUser.GetGenericData("openrouter_api", "key");
                if (string.IsNullOrEmpty(openRouterKey))
                {
                    error = ErrorHandler.FormatErrorMessage(
                        ErrorType.Authentication,
                        "OpenRouter API Key not found",
                        "openrouter"
                    );
                    return false;
                }
                request.Headers.Add("Authorization", $"Bearer {openRouterKey}");
                request.Headers.Add("X-Title", "SwarmUI-MagicPromptExtension");
                break;
            case "openaiapi":
                string openaiApiKey =
                    session?.User?.GetGenericData("openaiapi_local", "key")
                    ?? Program.Sessions.GenericSharedUser.GetGenericData("openaiapi_local", "key");
                if (!string.IsNullOrEmpty(openaiApiKey))
                {
                    request.Headers.Add("Authorization", $"Bearer {openaiApiKey}");
                }
                break;
            default:
                // Handle unsupported backend
                error = ErrorHandler.FormatErrorMessage(
                    ErrorType.Generic,
                    $"Unsupported LLM backend: {backend}. Please select one of the supported "
                        + "backends: OpenRouter or OpenAI-compatible API (local)."
                );
                return false;
        }
        return true;
    }

    public static int GetChatBackendTimeoutMs()
    {
        return GetChatBackendTimeoutMs(out _);
    }

    /// <summary>Gets the chat timeout and a stable identity for the configured backend endpoint.</summary>
    public static int GetChatBackendTimeoutMs(out string backendIdentity)
    {
        return GetChatBackendTimeoutMs(
            SessionSettings.ReadMagicPromptSettings().View,
            out backendIdentity,
            out _
        );
    }

    internal static int GetChatBackendTimeoutMs(
        SettingsView settings,
        out string backendIdentity,
        out string endpoint
    )
    {
        backendIdentity = string.Empty;
        endpoint = string.Empty;
        try
        {
            string backend = settings?.Backend?.ToLowerInvariant();
            if (string.IsNullOrEmpty(backend))
            {
                return 90_000;
            }
            endpoint = GetEndpoint(backend, settings, "chat");
            backendIdentity = $"{backend}\n{endpoint}";
            int defaultTimeout = backend == "openaiapi" ? 120 : 60;
            int timeoutSec = GetBackendTimeout(settings, backend, defaultTimeout);

            // Add 30 second buffer for cache waiting (to exceed the actual LLM timeout)
            return (timeoutSec + 30) * 1000;
        }
        catch
        {
            return 90_000; // 90 second fallback
        }
    }

    /// <summary>Gets the timeout value from backend settings, with a fallback default.</summary>
    private static int GetBackendTimeout(
        SettingsView settings,
        string backend,
        int defaultTimeout = 60
    )
    {
        if (settings == null || string.IsNullOrEmpty(backend))
        {
            return defaultTimeout;
        }
        int? timeout = settings.GetBackend(backend.ToLower())?.Timeout;
        if (timeout.HasValue && timeout.Value >= 0)
        {
            return timeout.Value;
        }
        return defaultTimeout;
    }

    /// <summary>Sends the prompt to the LLM API and processes the response.</summary>
    /// <returns>Returns a JSON object with success and a rewritten prompt or an error.</returns>
    [API.APIDescription(
        "Returns a JSON object containing the response from the language model API or an error message.",
        """
            {
                "success": true,
                "response": string,
                "error": string
            }
            """
    )]
    public static async Task<JObject> MagicPromptPhoneHome(
        JObject requestData,
        Session session = null
    )
    {
        CancellationToken interruptToken = session?.SessInterrupt.Token ?? CancellationToken.None;
        try
        {
            if (requestData != null)
            {
                interruptToken.ThrowIfCancellationRequested();
            }

            string validationError = ReadChatPrompt(requestData, out ChatPrompt prompt);
            if (validationError != null)
            {
                return CreateErrorResponse(validationError);
            }

            ChatResult result = await MagicPromptPhoneHomeInternal(prompt, session, interruptToken);
            return result.Success
                ? JObject.FromObject(
                    new MagicPromptResponse(
                        result.Response,
                        AudioInputSent: result.AudioInputSent ? true : null
                    )
                )
                : CreateErrorResponse(result.Error);
        }
        catch (OperationCanceledException) when (interruptToken.IsCancellationRequested)
        {
            Logs.Debug("MagicPromptExtension.LLMAPICalls: request cancelled by Swarm interrupt");
            return CreateErrorResponse("MagicPrompt request was cancelled");
        }
    }

    private static string ReadChatPrompt(JObject requestData, out ChatPrompt prompt)
    {
        prompt = null;
        if (requestData == null)
        {
            return "Request data is null";
        }
        if (requestData["messageContent"] is not JObject body)
        {
            return "Message content is missing";
        }

        MessageContent content = new()
        {
            Text = body["text"]?.ToString(),
            Instructions = body["instructions"]?.ToString(),
        };
        if (body.TryGetValue("audio", out JToken audio))
        {
            if (
                audio is not JObject audioObject
                || audioObject["data"] is not JValue { Type: JTokenType.String, Value: string data }
                || audioObject["format"] is not JValue { Type: JTokenType.String, Value: string format }
                || format is not ("wav" or "mp3")
                || !Base64.IsValid(data, out int decodedLength)
                || decodedLength == 0
            )
            {
                return "Audio must contain raw base64 data and a format of wav or mp3.";
            }
            content.Audio = new AudioInput(data, format);
        }

        prompt = new(
            content,
            requestData["modelId"]?.ToString(),
            requestData["action"]?.ToString() ?? "prompt",
            requestData["thinking"]?.ToString()
        );
        return null;
    }

    internal static Task<ChatResult> MagicPromptPhoneHomeForGeneration(
        ChatPrompt requestData,
        Session session,
        CancellationToken interruptToken,
        bool includeDecisionSource,
        SettingsResult settingsResponse
    ) =>
        MagicPromptPhoneHomeInternal(
            requestData,
            session,
            interruptToken,
            includeDecisionSource,
            settingsResponse
        );

    private static async Task<ChatResult> MagicPromptPhoneHomeInternal(
        ChatPrompt requestData,
        Session session,
        CancellationToken interruptToken,
        bool includeDecisionSource = false,
        SettingsResult settingsResponse = null
    )
    {
        try
        {
            interruptToken.ThrowIfCancellationRequested();
            MessageContent messageContent = requestData.Content;
            string modelId = requestData.ModelId;
            string action = requestData.Action.ToLower();
            string thinking = NormalizeThinking(requestData.Thinking);
            if (string.IsNullOrWhiteSpace(modelId))
            {
                return ChatResult.Failed("Model ID is missing");
            }
            if (
                action != "random-prompt"
                && string.IsNullOrEmpty(messageContent.Text)
                && messageContent.Audio == null
            )
            {
                return ChatResult.Failed("Message content is missing");
            }
            SettingsResult sessionSettings =
                settingsResponse ?? SessionSettings.ReadMagicPromptSettings();
            if (!sessionSettings.Success)
            {
                string errorMessage = sessionSettings.Error ?? "Failed to load settings";
                Logs.Error($"MagicPromptExtension.LLMAPICalls: {errorMessage}");
                return ChatResult.Failed(errorMessage);
            }
            SettingsView settings = sessionSettings.View;
            if (settings == null)
            {
                const string message = "Configuration not found. Please check your settings.";
                Logs.Error($"MagicPromptExtension.LLMAPICalls: {message}");
                return ChatResult.Failed(message);
            }
            string backend = settings.Backend.ToLowerInvariant();
            string clientProvidedInstructions = messageContent.Instructions;

            string builtin = action switch
            {
                "generate-instruction" => "instructiongen",
                "random-prompt" => "randomprompt",
                _ => "prompt",
            };
            string builtinText = settings.Instructions?.GetText(builtin) ?? "";
            if (string.IsNullOrEmpty(clientProvidedInstructions))
            {
                clientProvidedInstructions = builtinText;
            }
            // Generation resolves the selected instruction and repairs after cache and filters.
            bool repairBuiltin = settingsResponse == null
                && clientProvidedInstructions == builtinText
                && settings.Instructions?.ExpectsJson(builtin) == true;
            messageContent.Instructions = clientProvidedInstructions;
            messageContent.Text = $"{messageContent.Text}";
            ChatRequest requestBody;
            try
            {
                requestBody = GetSchemaType(backend, messageContent, modelId, thinking);
            }
            catch (ArgumentException ex)
            {
                return ChatResult.Failed(ex.Message);
            }
            string endpoint = GetEndpoint(backend, settings, "chat");
            if (
                !Uri.TryCreate(endpoint, UriKind.Absolute, out Uri uri)
                || uri.Scheme is not ("http" or "https")
            )
            {
                return ChatResult.Failed($"Failed to get endpoint for {backend}");
            }
            using HttpRequestMessage request = new(HttpMethod.Post, uri);
            if (!ConfigureRequest(request, backend, settings, session, out string error))
            {
                Logs.Error($"MagicPromptExtension.LLMAPICalls: {error}");
                return ChatResult.Failed(error);
            }
            string jsonContent = JsonConvert.SerializeObject(requestBody);
            request.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
            ModelStats.Attempt attempt = null;
            ChatResult successfulResult = null;
            string responseContent = null;
            double latency = 0;
            try
            {
                // Send request and handle response
                // Detailed diagnostics to help trace hanging requests
                Logs.Debug(
                    $"[MagicPrompt] Sending request | backend={backend} | endpoint={endpoint} | model={modelId}"
                );
                int defaultTimeout = backend == "openaiapi" ? 120 : 60;
                int timeoutSec = GetBackendTimeout(settings, backend, defaultTimeout);
                Logs.Debug($"[MagicPrompt] Using timeout of {timeoutSec} seconds for {backend}");
                using var timeoutCts = new CancellationTokenSource();
                using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(
                    timeoutCts.Token,
                    interruptToken
                );
                interruptToken.ThrowIfCancellationRequested();
                var pendingAttempt = ModelStats.BeginAttempt(backend, modelId);
                interruptToken.ThrowIfCancellationRequested();
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
                attempt = pendingAttempt;
                long requestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                using HttpResponseMessage response = await HttpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseContentRead,
                    requestCts.Token
                );
                latency = System
                    .Diagnostics.Stopwatch.GetElapsedTime(requestStarted)
                    .TotalMilliseconds;
                responseContent = await response.Content.ReadAsStringAsync(requestCts.Token);
                interruptToken.ThrowIfCancellationRequested();
                // Handle API errors indicated by status code
                if (!response.IsSuccessStatusCode)
                {
                    // Use the improved error handler to process response
                    string formattedError = ErrorHandler.ProcessErrorResponse(
                        responseContent,
                        response.StatusCode,
                        backend
                    );
                    Logs.Error(
                        $"MagicPromptExtension.LLMAPICalls: HTTP {(int)response.StatusCode} "
                            + $"error from {backend}: {responseContent}"
                    );
                    return ChatResult.Failed(formattedError);
                }
                // Process successful response
                try
                {
                    string llmResponse = await DeserializeResponse(response, backend);
                    if (!string.IsNullOrWhiteSpace(llmResponse))
                    {
                        DecisionSource decisionSource = includeDecisionSource
                            ? DecisionEvaluator.CaptureSource(
                                responseContent,
                                endpoint,
                                backend,
                                modelId,
                                latency
                            )
                            : null;
                        successfulResult = ChatResult.Succeeded(
                            repairBuiltin ? JsonResponseRepair.Repair(llmResponse) : llmResponse,
                            messageContent.Audio != null,
                            decisionSource
                        );
                        return successfulResult;
                    }
                }
                catch (Exception ex)
                {
                    // Error during successful response deserialization
                    string errorType = ErrorHandler.DetectErrorType(
                        ex.Message,
                        response.StatusCode,
                        backend
                    );
                    string formattedError = ErrorHandler.FormatErrorMessage(
                        errorType,
                        ex.Message,
                        backend
                    );
                    Logs.Error(
                        $"MagicPromptExtension.LLMAPICalls: Error deserializing response: {ex.Message}"
                    );
                    return ChatResult.Failed(formattedError);
                }
                // If we reach here, something went wrong with a seemingly successful response
                return ChatResult.Failed(
                    ErrorHandler.FormatErrorMessage(
                        ErrorType.Generic,
                        "Response could not be processed properly",
                        backend
                    )
                );
            }
            catch (OperationCanceledException) when (interruptToken.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                Logs.Error(
                    $"MagicPromptExtension.LLMAPICalls: Request timed out for backend {backend} ({endpoint})"
                );
                return ChatResult.Failed(
                    ErrorHandler.FormatErrorMessage(
                        ErrorType.RequestTimeout,
                        $"Request exceeded timeout at {endpoint}",
                        backend
                    )
                );
            }
            catch (OperationCanceledException)
            {
                Logs.Error(
                    "MagicPromptExtension.LLMAPICalls: Request canceled (timeout) "
                        + $"for backend {backend} ({endpoint})"
                );
                return ChatResult.Failed(
                    ErrorHandler.FormatErrorMessage(
                        ErrorType.RequestTimeout,
                        $"Request canceled due to timeout at {endpoint}",
                        backend
                    )
                );
            }
            catch (HttpRequestException ex)
            {
                Logs.Error($"MagicPromptExtension.LLMAPICalls: HTTP request error: {ex.Message}");
                return ChatResult.Failed(
                    ErrorHandler.FormatErrorMessage(ErrorType.HttpRequestError, ex.Message, backend)
                );
            }
            catch (Exception ex)
            {
                Logs.Error(
                    $"MagicPromptExtension.LLMAPICalls: Error in MagicPromptPhoneHome: {ex.Message}"
                );
                return ChatResult.Failed(
                    ErrorHandler.FormatErrorMessage(ErrorType.GenericException, ex.Message, backend)
                );
            }
            finally
            {
                if (!interruptToken.IsCancellationRequested)
                {
                    ModelStats.CompleteAttempt(
                        attempt,
                        successfulResult != null ? latency : null,
                        includeDecisionSource ? successfulResult : null,
                        responseContent
                    );
                }
            }
        }
        catch (OperationCanceledException) when (interruptToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logs.Error(
                $"MagicPromptExtension.LLMAPICalls: Error in MagicPromptPhoneHome: {ex.Message}"
            );
            return ChatResult.Failed(
                ErrorHandler.FormatErrorMessage(ErrorType.GenericException, ex.Message, "unknown")
            );
        }
    }
}
