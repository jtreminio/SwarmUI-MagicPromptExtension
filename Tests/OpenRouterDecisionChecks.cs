using MagicPromptExtension.WebAPI;
using MagicPromptExtension.WebAPI.Models;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace MagicPromptExtension.Tests;

internal static class OpenRouterDecisionChecks
{
    private const string RemoteEndpoint = "https://openrouter.ai/api/v1/chat/completions";

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }

    internal static void Run()
    {
        Check(
            T2IParamTypes.Types.TryGetValue("mpdecisionmodelid", out T2IParamType decisionModel),
            "Generate is missing the MP Decision Model ID parameter."
        );
        T2IParamType decisionToggle = T2IParamTypes.Types["mpdecisionchecks"];
        T2IParamType decisionQuestion = T2IParamTypes.Types["mpdecisionquestion"];
        Check(
            decisionModel.Type == T2IParamDataType.DROPDOWN
                && decisionModel.Default == ""
                && decisionModel.Group == decisionToggle.Group
                && decisionModel.Group == decisionQuestion.Group
                && decisionToggle.OrderPriority < decisionModel.OrderPriority
                && decisionModel.OrderPriority < decisionQuestion.OrderPriority,
            "Generate should list the decision model dropdown between the decision toggle and "
                + "question, with Settings default selected."
        );

        JObject legacy = JObject.Parse(
            """{"evaluator":"jev","questions":[{"id":"keep","title":"Keep","question":"Refused?","type":"noul","options":[],"selected":true,"skipIf":"yes"}]}"""
        );
        JObject defaults = JObject.FromObject(DecisionEvaluator.NormalizeSettings(null));
        JObject emptyRule = (JObject)legacy.DeepClone();
        emptyRule["questions"][0]["skipIf"] = "";
        JObject normalizedEmptyRule = JObject.FromObject(DecisionEvaluator.NormalizeSettings(emptyRule));
        Check(
            defaults["questions"][0]["skipIf"] == null
                && (string)normalizedEmptyRule["questions"][0]["skipIf"] == "",
            "The generated default must omit Skip If and a saved empty rule must stay empty."
        );
        JObject migrated = JObject.FromObject(DecisionEvaluator.NormalizeSettings(legacy));
        Check(
            (string)migrated["model"] == "" && migrated["evaluator"] == null,
            "Local evaluator must migrate to an unset remote model."
        );
        Check(
            JToken.DeepEquals(migrated["questions"], legacy["questions"]),
            "Migration lost saved rules."
        );
        migrated["model"] = "typesafe/blocked";
        migrated["blockedModels"] = new JArray(" typesafe/blocked ", "typesafe/blocked");
        migrated["favoritedModels"] = new JArray(
            "typesafe/blocked",
            "typesafe/keep",
            "typesafe/keep"
        );
        migrated = JObject.FromObject(DecisionEvaluator.NormalizeSettings(migrated));
        Check(
            (string)migrated["model"] == ""
                && migrated["blockedModels"].Count() == 1
                && migrated["favoritedModels"].Count() == 1,
            "Blocked default must clear and decision preferences must be distinct and exclusive."
        );
        CheckGenerationDecisionModel(migrated);

        DecisionRequest request = new(
            "raw 9007199254740993\nAI: text",
            "Did it refuse?",
            "noul",
            ["Complied", "Refused"],
            "typesafe/test"
        );
        JObject payload = JObject.FromObject(OpenRouterDecisions.BuildRequest(request));
        Check(
            (string)payload["model"] == "typesafe/test"
                && (string)payload["state"] == request.Evidence,
            "Decision request changed original evidence or model."
        );
        Check(
            (string)payload["questions"]["decision"]["criteria"]["false"] == "Complied",
            "False/true criteria changed order."
        );
        JObject Reply(JObject answer) =>
            new()
            {
                ["model"] = "typesafe/test-version",
                ["id"] = "dec-1",
                ["provider"] = "TypeSafe",
                ["usage"] = new JObject
                {
                    ["input_tokens"] = 12,
                    ["output_tokens"] = 0,
                    ["cost"] = 0.01,
                },
                ["answers"] = new JObject { ["decision"] = answer },
            };
        DecisionResult parsed = OpenRouterDecisions.ParseResponse(
            request,
            Reply(JObject.Parse("""{"type":"noul","noul":0.8}"""))
        );
        Check(
            ((DecisionAnswer.YesNo)parsed.Answer).Value
                && parsed.Probabilities[1] == 0.8
                && parsed.EvaluatorModel == "typesafe/test-version",
            "Native probability/model mapping failed."
        );
        Check(
            parsed.Source.RequestedModel == "typesafe/test"
                && (int)parsed.Metrics.GeneratedTokens == 0,
            "Decision provenance/zero output usage lost."
        );
        Check(
            OpenRouterDecisions.ParseResponse(
                request,
                Reply(JObject.Parse("""{"type":"noul","noul":0.5}"""))
            ).Answer is DecisionAnswer.YesNo { Value: false },
            "Yes/no tie behavior changed."
        );
        foreach (
            JObject invalid in new[]
            {
                JObject.Parse("""{"type":"refusal"}"""),
                JObject.Parse("""{"type":"noul","noul":1.1}"""),
                JObject.Parse("""{"type":"noul","noul":"0.8"}"""),
                JObject.Parse("""{"type":"choice","choice":"yes"}"""),
                JObject.Parse("""{"type":"noul","noul":0.8,"confidence":-1}"""),
            }
        )
        {
            Reject(() => OpenRouterDecisions.ParseResponse(request, Reply(invalid)));
        }
        request = request with { Type = "choice", Options = ["3", "1", "__proto__"] };
        payload = JObject.FromObject(OpenRouterDecisions.BuildRequest(request));
        Check(
            (string)payload["questions"]["decision"]["criteria"]["option_2"] == "__proto__",
            "Choice labels must use stable API keys."
        );
        parsed = OpenRouterDecisions.ParseResponse(
            request,
            Reply(
                JObject.Parse(
                    """{"type":"choice","choice":"option_2","probabilities":{"option_0":0.1,"option_1":0.1,"option_2":0.8}}"""
                )
            )
        );
        Check(
            parsed.Answer is DecisionAnswer.Choice { Label: "__proto__" } && parsed.Probabilities[2] == 0.8,
            "Choice label/probability mapping failed."
        );
        CheckInvalidDistributionCannotSkip(
            request,
            Reply(
                JObject.Parse(
                    """{"type":"choice","choice":"option_0","probabilities":{"option_0":0,"option_1":0,"option_2":0}}"""
                )
            )
        );
        CheckInvalidDistributionCannotSkip(
            request,
            Reply(
                JObject.Parse(
                    """{"type":"choice","choice":"option_0","probabilities":{"option_0":0,"option_1":0.5,"option_2":0.5}}"""
                )
            )
        );
        Reject(() =>
            OpenRouterDecisions.ParseResponse(
                request,
                Reply(JObject.Parse("""{"type":"choice","choice":"unknown"}"""))
            )
        );
        Reject(() =>
            OpenRouterDecisions.ParseResponse(
                request,
                Reply(
                    JObject.Parse(
                        """{"type":"choice","choice":"option_0","probabilities":{"option_0":2}}"""
                    )
                )
            )
        );
        Check(
            OpenRouterDecisions.ParseResponse(
                request,
                Reply(JObject.Parse("""{"type":"choice","choice":"option_0"}"""))
            ).Answer is DecisionAnswer.Choice { Label: "3" },
            "Optional probabilities must stay optional."
        );
        request = request with { Type = "score" };
        payload = JObject.FromObject(OpenRouterDecisions.BuildRequest(request));
        Check(
            JToken.DeepEquals(payload["questions"]["decision"]["criteria"], JArray.FromObject(request.Options)),
            "Rating scale order changed."
        );
        parsed = OpenRouterDecisions.ParseResponse(
            request,
            Reply(
                JObject.Parse(
                    """{"type":"score","score":1.75,"probabilities":{"0":0,"1":0.25,"2":0.75}}"""
                )
            )
        );
        Check(
            parsed.Answer is DecisionAnswer.Score { Value: 1.75 } && parsed.Probabilities[2] == 0.75,
            "Fractional rating must retain zero-based scale."
        );
        Reject(() =>
            OpenRouterDecisions.ParseResponse(
                request,
                Reply(JObject.Parse("""{"type":"score","score":3}"""))
            )
        );

        JObject catalog = JObject.Parse(
            """
            {"data":[
              {"id":"decision","name":"Decision","created":3,"endpoints":["/api/alpha/decisions"],"architecture":{"input_modalities":["text"],"output_modalities":["decisions"]},"pricing":{"prompt":"0.00000014","completion":"0","request":"0.001"}},
              {"id":"extract","endpoints":["/api/alpha/extractions"],"architecture":{"input_modalities":["text"],"output_modalities":["decisions"]}},
              {"id":"image-only","endpoints":["/api/alpha/decisions"],"architecture":{"input_modalities":["image"],"output_modalities":["decisions"]}},
              {"id":"chat","endpoints":["/api/v1/chat/completions"],"architecture":{"input_modalities":["text"],"output_modalities":["text"]}}]}
            """
        );
        IReadOnlyList<DecisionModel> models = OpenRouterDecisions.ParseModels(catalog);
        Check(
            models.Count == 1 && models[0].Model == "decision",
            "Catalog admitted non-decision/text models."
        );
        Check(
            models[0].CostIn == "$0.14" && models[0].CostRequest == "$0.001",
            "Catalog lost input/request pricing."
        );
        CheckDecisionModelOptions();
        if (Environment.GetEnvironmentVariable("MP_TEST_DECISION_CATALOG") == "1")
        {
            JObject live = OpenRouterDecisions
                .GetMagicPromptDecisionModels(null)
                .GetAwaiter()
                .GetResult();
            Check(
                (bool?)live["success"] == true && live["models"] is JArray { Count: > 0 },
                $"Live public decision catalog failed: {live["error"]}"
            );
            Console.WriteLine(
                $"Verified public OpenRouter catalog: {live["models"].Count()} decision models "
                    + "(no inference)."
            );
        }
        Console.WriteLine(
            "OpenRouter decision settings, payloads, typed answers, and catalog checks passed."
        );
    }

    private static void CheckGenerationDecisionModel(JObject config)
    {
        DecisionSettings settings = DecisionEvaluator.NormalizeSettings(config);
        RejectModel(
            () => DecisionEvaluator.ResolveSelection(settings, "", RemoteEndpoint),
            "MP Decision Model ID",
            "Decision Models"
        );
        Check(
            DecisionEvaluator
                .ResolveSelection(settings, "keep", RemoteEndpoint, "typesafe/override")
                .Evaluator == "typesafe/override",
            "A generation override should work before a Settings default is chosen."
        );

        config["model"] = "typesafe/default";
        settings = DecisionEvaluator.NormalizeSettings(config);
        Check(
            DecisionEvaluator.ResolveSelection(settings, "", RemoteEndpoint).Evaluator
                == "typesafe/default",
            "Existing workflows should inherit the current Settings model."
        );

        DecisionEvaluator.Selection selection = DecisionEvaluator.ResolveSelection(
            settings,
            "keep",
            RemoteEndpoint,
            " typesafe/override "
        );
        ChatResult source = RemoteSource("AI: original response");
        List<JObject> requests = [];
        DecisionEvaluator
            .EvaluateAsync(
                source,
                selection,
                0,
                (request, _) =>
                {
                    requests.Add(JObject.FromObject(OpenRouterDecisions.BuildRequest(request)));
                    return Task.FromResult(new DecisionResult(new DecisionAnswer.YesNo(false), "typesafe/override-version"));
                },
                _ => { },
                CancellationToken.None
            )
            .GetAwaiter()
            .GetResult();
        Check(
            requests.Count == 1
                && (string)requests[0]["model"] == "typesafe/override"
                && (string)requests[0]["state"] == "AI: original response"
                && (string)requests[0]["questions"]["decision"]["instructions"] == "Refused?",
            "Generation override should reach the native request with the selected question and "
                + "original evidence."
        );

        string dataDir = Program.DataDir;
        SessionHandler previousSessions = Program.Sessions;
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("mp-decision-selection-test-");
        IReadOnlyList<DecisionModel> previousCatalog = ModelListProvider.ExchangeDecisionModels(null);
        try
        {
            Program.DataDir = temporary.FullName;
            Program.Sessions = new SessionHandler();
            Program.Sessions.GenericSharedUser.SaveGenericData(
                "magicprompt",
                "config",
                new JObject { ["decisions"] = config }.ToString()
            );
            foreach (
                var (prompt, enabled) in new[]
                {
                    ("<mpprompt:hello>", true),
                    ("<mpprompt|decision=false:first><mpprompt|decision=true:second>", false),
                }
            )
            {
                var input = new T2IParamInput(null);
                input.Set(T2IParamTypes.Prompt, prompt);
                input.Set(T2IParamTypes.Seed, 1L);
                T2IParamTypes.ApplyParameter("mpmodelid", "example/prompt-model", input);
                T2IParamTypes.ApplyParameter("mpdecisionchecks", enabled.ToString(), input);
                T2IParamTypes.ApplyParameter("mpdecisionmodelid", "TYPESAFE/BLOCKED", input);
                PromptHandler.NormalizeInlinePostFilters(input);
                RejectModel(input.ApplyLateSpecialLogic, "blocked", "MP Decision Model ID");
                Check(
                    !input.ParamsQueried.Contains("mpthinking"),
                    "Invalid decision settings must fail before preparing the first tag's LLM call."
                );
            }
            CheckDecisionCatalogCache(config);
        }
        finally
        {
            ModelListProvider.ExchangeDecisionModels(previousCatalog);
            if (Program.Sessions != previousSessions)
            {
                Program.Sessions.Shutdown();
            }

            Program.Sessions = previousSessions;
            Program.DataDir = dataDir;
            temporary.Delete(recursive: true);
        }
    }

    private static void CheckDecisionCatalogCache(JObject config)
    {
        JObject ReadParameter() => T2IParamTypes.Types["mpdecisionmodelid"].ToNet(null);

        JObject saved = SessionSettings
            .SaveMagicPromptSettings(
                JObject.Parse(
                    """
                    {"settings":{"decisions":{"favoritedModels":["typesafe/favorite"],"blockedModels":["typesafe/blocked"]}}}
                    """
                )
            )
            .GetAwaiter()
            .GetResult();
        JToken merged = saved["settings"]?["decisions"];
        Check(
            (bool?)saved["success"] == true
                && (string)merged?["model"] == "typesafe/default"
                && JToken.DeepEquals(merged?["questions"], config["questions"]),
            "Saving only decision model preferences should preserve the existing Settings default "
                + "and questions."
        );

        JObject cold = Task.Run(ReadParameter)
            .WaitAsync(TimeSpan.FromSeconds(2))
            .GetAwaiter()
            .GetResult();
        Check(
            cold["values"].Values<string>().SequenceEqual(new[] { "" })
                && (string)cold["value_names"][0] == "Settings default",
            "Parameter listing should return Settings default on a cold decision catalog cache."
        );

        using HttpClient client = new(new DecisionCatalogFixture());
        var fetched = OpenRouterDecisions.FetchDecisionModels(client).GetAwaiter().GetResult();
        Check(
            fetched.Success && fetched.Models.Count == 3,
            "Catalog refresh failed to load decision models."
        );
        Check(
            ReadParameter()["values"]
                .Values<string>()
                .SequenceEqual(new[] { "", "typesafe/favorite", "typesafe/plain" }),
            "Parameter listing should use the refreshed catalog and persisted decision model "
                + "preferences."
        );

        JObject updated = SessionSettings
            .SaveMagicPromptSettings(
                JObject.Parse(
                    """
                    {"settings":{"backend":"openaiapi","decisions":{"favoritedModels":["typesafe/plain"],"blockedModels":["typesafe/favorite"]}}}
                    """
                )
            )
            .GetAwaiter()
            .GetResult();
        Check(
            (bool?)updated["success"] == true
                && (string)updated["settings"]?["backend"] == "openaiapi",
            "Settings save should switch the prompt provider."
        );
        Check(
            ReadParameter()["values"]
                .Values<string>()
                .SequenceEqual(new[] { "", "typesafe/plain", "typesafe/blocked" }),
            "Parameter listing should retain the fetched catalog and apply new decision model "
                + "preferences after a settings save."
        );
    }

    private sealed class DecisionCatalogFixture : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) =>
            Task.FromResult(
                new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {"data":[
                        {"id":"typesafe/plain","created":20,"endpoints":["/api/alpha/decisions"],"architecture":{"input_modalities":["text"]}},
                        {"id":"typesafe/favorite","created":10,"endpoints":["/api/alpha/decisions"],"architecture":{"input_modalities":["text"]}},
                        {"id":"typesafe/blocked","created":30,"endpoints":["/api/alpha/decisions"],"architecture":{"input_modalities":["text"]}}
                        ]}
                        """
                    ),
                }
            );
    }

    private static void CheckDecisionModelOptions()
    {
        DecisionSettings settings = DecisionEvaluator.NormalizeSettings(JObject.Parse(
            """{"favoritedModels":["FAVORITE","new-favorite","blocked"],"blockedModels":["BLOCKED"],"questions":[]}"""
        ));
        JArray models = JArray.Parse(
            """
            [{"model":"old","created":1},{"model":"favorite","created":2},
             {"model":"new","created":5},{"model":"blocked","created":6},
             {"model":"new-favorite","name":"New favorite","created":3,"costIn":"$0.14","costOut":"$1","costRequest":"$0.001"},
             {"model":"no-date","created":"unknown"}]
            """
        );
        List<string> options = ModelListProvider.FormatDecisionModelOptions(settings, models.ToObject<DecisionModel[]>());
        Check(
            options.SequenceEqual(
                new[]
                {
                    "///Settings default",
                    "new-favorite///New favorite ‧ $0.14",
                    "favorite///favorite ‧ —",
                    "new///new ‧ —",
                    "old///old ‧ —",
                    "no-date///no-date ‧ —",
                }
            ),
            "Generate should offer Settings default and unblocked decision models ordered by "
                + "favorite and release date with compact input pricing."
        );
    }

    private static void RejectModel(Action action, params string[] expectedMessage)
    {
        try
        {
            action();
        }
        catch (SwarmReadableErrorException ex) when (expectedMessage.All(ex.Message.Contains))
        {
            return;
        }
        throw new Exception(
            "Generation should reject a missing or blocked decision model and explain how to "
                + "select another."
        );
    }

    private static void Reject(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            return;
        }
        throw new Exception("Malformed/refused decision was accepted.");
    }

    private static void CheckInvalidDistributionCannotSkip(DecisionRequest request, JObject reply)
    {
        DecisionQuestion question = new(
            "invalid",
            "Invalid distribution",
            request.Question,
            request.Type,
            request.Options,
            true,
            "3"
        );
        ChatResult source = RemoteSource(request.Evidence);
        List<DecisionRecord> records = [];
        DecisionRecord match = DecisionEvaluator
            .EvaluateAsync(
                source,
                new("typesafe/test", [question]),
                0,
                (check, _) => Task.FromResult(OpenRouterDecisions.ParseResponse(check, reply)),
                records.Add,
                CancellationToken.None
            )
            .GetAwaiter()
            .GetResult();
        Check(
            match == null
                && records.Count == 1
                && records[0].Status == "error"
                && records[0].Result == null,
            "An invalid probability distribution triggered Skip If or counted as an answer."
        );
    }

    private static ChatResult RemoteSource(string evidence) =>
        ChatResult.Succeeded(
            evidence,
            decisionSource: new DecisionSource(
                evidence, "openrouter", "test/requested", "test/resolved", null, null, null,
                0, DateTimeOffset.UtcNow.ToString("O")
            )
        );
}
