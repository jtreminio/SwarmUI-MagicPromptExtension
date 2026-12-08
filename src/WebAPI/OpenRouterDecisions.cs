using System.Globalization;
using System.Net.Http;
using System.Text;
using MagicPromptExtension.WebAPI.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;

namespace MagicPromptExtension.WebAPI;

/// <summary>OpenRouter's native typed Decisions API, separate from chat completions.</summary>
public class OpenRouterDecisions : LLMAPICalls
{
    private const string DecisionsUrl = "https://openrouter.ai/api/alpha/decisions";
    private const string ModelsUrl =
        "https://openrouter.ai/api/v1/models?output_modalities=decisions&input_modalities=text";

    internal sealed record DecisionModelList(
        [property: JsonProperty("success")] bool Success,
        [property: JsonProperty("models", NullValueHandling = NullValueHandling.Ignore)]
            IReadOnlyList<DecisionModel> Models = null,
        [property: JsonProperty("error", NullValueHandling = NullValueHandling.Ignore)] string Error = null
    );

    public static async Task<JObject> GetMagicPromptDecisionModels(Session session) =>
        JObject.FromObject(await FetchDecisionModels(HttpClient));

    internal static async Task<DecisionModelList> FetchDecisionModels(HttpClient client)
    {
        try
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(20));
            using HttpResponseMessage response = await client
                .GetAsync(ModelsUrl, deadline.Token)
                .ConfigureAwait(false);
            string json = await response
                .Content.ReadAsStringAsync(deadline.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new DecisionModelList(
                    false,
                    Error: ErrorHandler.ProcessErrorResponse(json, response.StatusCode, "openrouter")
                );
            }

            IReadOnlyList<DecisionModel> models = ParseModels(JObject.Parse(json));
            ModelListProvider.ExchangeDecisionModels(models);
            return new DecisionModelList(true, models);
        }
        catch (OperationCanceledException)
        {
            return new DecisionModelList(
                false,
                Error: "OpenRouter decision model listing timed out. Try Refresh again."
            );
        }
        catch (Exception ex)
        {
            return new DecisionModelList(
                false,
                Error: $"Could not load OpenRouter decision models: {ex.Message}"
            );
        }
    }

    internal static IReadOnlyList<DecisionModel> ParseModels(JObject response)
    {
        if (response["data"] is not JArray data)
        {
            throw new InvalidOperationException("OpenRouter returned no decision catalog.");
        }

        List<DecisionModel> models = [];
        foreach (JObject model in data.OfType<JObject>())
        {
            if (
                model["endpoints"] is not JArray endpoints
                || !endpoints.Values<string>().Contains("/api/alpha/decisions")
                || model["architecture"]?["input_modalities"] is not JArray inputs
                || !inputs.Values<string>().Contains("text")
                || model["id"]?.Type != JTokenType.String
                || string.IsNullOrWhiteSpace((string)model["id"])
            )
            {
                continue;
            }

            models.Add(
                new DecisionModel(
                    (string)model["id"],
                    (model["name"] ?? model["id"]).DeepClone(),
                    model["created"]?.DeepClone(),
                    Price(model["pricing"]?["prompt"], 1_000_000),
                    Price(model["pricing"]?["completion"], 1_000_000),
                    Price(model["pricing"]?["request"], 1)
                )
            );
        }
        return models;
    }

    private static string Price(JToken value, decimal multiplier) =>
        decimal.TryParse(
            value?.ToString(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out decimal price
        )
        && price >= 0
            ? "$" + (price * multiplier).ToString("0.########", CultureInfo.InvariantCulture)
            : "—";

    internal sealed record ProviderRequest(
        [property: JsonProperty("model")] string Model,
        [property: JsonProperty("state")] string State,
        [property: JsonProperty("questions")] ProviderQuestions Questions
    );

    internal sealed record ProviderQuestions(
        [property: JsonProperty("decision")] ProviderQuestion Decision
    );

    internal record ProviderQuestion(
        [property: JsonProperty("type")] string Type,
        [property: JsonProperty("instructions")] string Instructions
    );

    private sealed record YesNoCriteria(
        [property: JsonProperty("false")] string False,
        [property: JsonProperty("true")] string True
    );

    private sealed record YesNoQuestion(
        string Instructions,
        [property: JsonProperty("criteria")] YesNoCriteria Criteria
    ) : ProviderQuestion("noul", Instructions);

    private sealed record ChoiceQuestion(
        string Instructions,
        [property: JsonProperty("criteria")] IReadOnlyDictionary<string, string> Criteria
    ) : ProviderQuestion("choice", Instructions);

    private sealed record ScoreQuestion(
        string Instructions,
        [property: JsonProperty("criteria")] IReadOnlyList<string> Criteria
    ) : ProviderQuestion("score", Instructions);

    internal static ProviderRequest BuildRequest(DecisionRequest request)
    {
        IReadOnlyList<string> options = request.Options;
        ProviderQuestion question = request.Type switch
        {
            "noul" when options.Count == 2 => new YesNoQuestion(
                request.Question,
                new YesNoCriteria(options[0], options[1])
            ),
            "choice" => new ChoiceQuestion(
                request.Question,
                options
                    .Select((option, index) =>
                        new KeyValuePair<string, string>(OptionKey(index), option)
                    )
                    .ToDictionary(pair => pair.Key, pair => pair.Value)
            ),
            "score" => new ScoreQuestion(request.Question, options),
            _ => new ProviderQuestion(request.Type, request.Question),
        };
        return new ProviderRequest(
            request.Evaluator,
            request.Evidence,
            new ProviderQuestions(question)
        );
    }

    private static string OptionKey(int index) => $"option_{index}";

    internal static async Task<DecisionResult> RequestAsync(
        DecisionRequest request,
        CancellationToken token,
        SettingsView settings,
        Session session
    )
    {
        using HttpRequestMessage message = new(HttpMethod.Post, DecisionsUrl);
        if (!ConfigureRequest(message, "openrouter", settings, session, out string error))
        {
            throw new InvalidOperationException(error);
        }

        message.Content = new StringContent(
            JsonConvert.SerializeObject(BuildRequest(request)),
            Encoding.UTF8,
            "application/json"
        );
        using HttpResponseMessage response = await HttpClient
            .SendAsync(message, token)
            .ConfigureAwait(false);
        string json = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                ErrorHandler.ProcessErrorResponse(json, response.StatusCode, "openrouter")
            );
        }

        return ParseResponse(request, JObject.Parse(json));
    }

    internal static DecisionResult ParseResponse(DecisionRequest request, JObject response)
    {
        if (response["error"] != null)
        {
            throw new InvalidOperationException("OpenRouter could not evaluate this decision.");
        }

        if (response["answers"]?["decision"] is not JObject answer)
        {
            throw new InvalidOperationException("OpenRouter returned no decision answer.");
        }

        string type = request.Type;
        if ((string)answer["type"] == "refusal")
        {
            throw new InvalidOperationException(
                "The OpenRouter decision model declined to evaluate this question."
            );
        }

        if (
            (string)answer["type"] != type
            || response["model"]?.Type != JTokenType.String
            || string.IsNullOrWhiteSpace((string)response["model"])
        )
        {
            throw new InvalidOperationException(
                "OpenRouter returned an unexpected decision result."
            );
        }

        IReadOnlyList<string> options = request.Options;
        DecisionAnswer value;
        IReadOnlyList<double> distribution = null;
        switch (type)
        {
            case "noul":
                double probability = Number(answer["noul"], 0, 1);
                value = new DecisionAnswer.YesNo(probability > 0.5);
                distribution = Array.AsReadOnly(new[] { 1 - probability, probability });
                break;
            case "choice":
                string choice =
                    answer["choice"]?.Type == JTokenType.String ? (string)answer["choice"] : "";
                int index = Enumerable
                    .Range(0, options.Count)
                    .FirstOrDefault(i => choice == OptionKey(i), -1);
                if (index < 0)
                {
                    throw new InvalidOperationException(
                        "OpenRouter returned an unknown decision choice."
                    );
                }

                value = new DecisionAnswer.Choice(options[index]);
                distribution = ReadProbabilities(answer, options.Count, OptionKey);
                if (distribution != null && distribution[index] + 0.001 < distribution.Max())
                {
                    throw new InvalidOperationException(
                        "OpenRouter returned a decision choice inconsistent with its probabilities."
                    );
                }

                break;
            case "score":
                value = new DecisionAnswer.Score(Number(answer["score"], 0, options.Count - 1));
                distribution = ReadProbabilities(
                    answer,
                    options.Count,
                    i => i.ToString(CultureInfo.InvariantCulture)
                );
                break;
            default:
                throw new InvalidOperationException("Unsupported decision answer type.");
        }
        string model = (string)response["model"];
        JToken usage = response["usage"];
        return new DecisionResult(
            value,
            model,
            distribution,
            answer["confidence"] == null ? null : Number(answer["confidence"], 0, 1),
            new DecisionEvaluatorSource(
                "openrouter",
                request.Evaluator,
                model,
                response["provider"]?.DeepClone(),
                response["id"]?.DeepClone(),
                usage?.DeepClone()
            ),
            new DecisionMetrics(
                usage?["input_tokens"]?.DeepClone(),
                usage?["output_tokens"]?.DeepClone(),
                usage?["cost"]?.DeepClone()
            )
        );
    }

    private static double Number(JToken token, double minimum, double maximum)
    {
        if (token?.Type is not (JTokenType.Integer or JTokenType.Float))
        {
            throw new InvalidOperationException("OpenRouter returned a nonnumeric decision value.");
        }

        double value = (double)token;
        if (!double.IsFinite(value) || value < minimum || value > maximum)
        {
            throw new InvalidOperationException(
                "OpenRouter returned an out-of-range decision value."
            );
        }

        return value;
    }

    private static IReadOnlyList<double> ReadProbabilities(
        JObject answer,
        int count,
        Func<int, string> key
    )
    {
        if (answer["probabilities"] == null)
        {
            return null;
        }

        if (answer["probabilities"] is not JObject probabilities || probabilities.Count != count)
        {
            throw new InvalidOperationException(
                "OpenRouter returned an incomplete decision distribution."
            );
        }

        double[] values = Enumerable
            .Range(0, count)
            .Select(i => Number(probabilities[key(i)], 0, 1))
            .ToArray();
        // Permit rounding drift, but never treat an unnormalised distribution as a decision.
        if (Math.Abs(values.Sum() - 1) > 0.001)
        {
            throw new InvalidOperationException(
                "OpenRouter returned an invalid decision probability distribution."
            );
        }

        return Array.AsReadOnly(values);
    }
}
