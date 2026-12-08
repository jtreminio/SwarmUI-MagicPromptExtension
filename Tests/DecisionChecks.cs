using MagicPromptExtension.WebAPI;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace MagicPromptExtension.Tests;

internal static class DecisionChecks
{
    private const string RemoteEndpoint = "https://openrouter.ai/api/v1/chat/completions";

    private static DecisionEvaluator.Selection Select(JObject settings, string id = "") =>
        DecisionEvaluator.ResolveSelection(
            DecisionEvaluator.NormalizeSettings(settings["decisions"]),
            id,
            RemoteEndpoint
        );

    internal static async Task Run()
    {
        OpenRouterDecisionChecks.Run();
        JObject settings = JObject.Parse(
            """
            {"decisions":{"model":"typesafe/test","questions":[
              {"id":"refusal","question":"Did the model refuse?","type":"noul","options":[],"selected":true},
              {"id":"rating","question":"How useful was the prompt?","type":"score","options":["Poor","Fair","Good"],"selected":true},
              {"id":"unused","question":"Unused?","type":"noul","options":[],"selected":false}]}}
            """
        );
        const string providerJson = """
            {"id":"gen-123","model":"actual-model","usage":{"prompt_tokens":3},"choices":[{"message":{"content":"AI: original response"}}]}
            """;
        DecisionSource localSource = DecisionEvaluator.CaptureSource(
            providerJson,
            "http://127.0.0.1:1234",
            "openaiapi",
            "test-model",
            123
        );
        if (localSource != null)
        {
            throw new Exception("Capture treated a loopback provider as remote.");
        }

        DecisionSource remoteSource = DecisionEvaluator.CaptureSource(
            providerJson,
            "https://openrouter.ai/api/v1/chat/completions",
            "openrouter",
            "test-model",
            123
        );
        ChatResult source = ChatResult.Succeeded("original response", decisionSource: remoteSource);
        await CheckCancellation(source, Select(settings));
        await DecisionCacheChecks.Run();
        await CheckSkipRules(source);
        List<DecisionRequest> requests = [];
        List<DecisionRecord> records = [];
        List<CancellationToken> requestDeadlines = [];
        Task Evaluate(bool enabled) =>
            DecisionEvaluator.EvaluateAsync(
                source,
                enabled ? Select(settings) : null,
                2,
                async (request, deadline) =>
                {
                    requests.Add(request);
                    requestDeadlines.Add(deadline);
                    await Task.Yield();
                    if (requests.Count == 2)
                    {
                        throw new InvalidOperationException("scorer unavailable");
                    }

                    return new DecisionResult(
                        new DecisionAnswer.YesNo(false),
                        "Jev Q8_0",
                        [0.95, 0.05],
                        Metrics: new DecisionMetrics(null, new JValue(0), null)
                    );
                },
                records.Add,
                CancellationToken.None
            );

        await Evaluate(false);
        if (requests.Count != 0 || records.Count != 0)
        {
            throw new Exception("Disabled decisions made a request.");
        }

        source = ChatResult.Succeeded("original response");
        await Evaluate(true);
        if (requests.Count != 0 || records.Count != 0)
        {
            throw new Exception("Local generation entered decision inference.");
        }

        source = ChatResult.Succeeded("original response", decisionSource: remoteSource);
        await Evaluate(true);
        if (
            requests.Count != 2
            || records.Count != 2
            || requests.Any(request => request.Evidence != "AI: original response")
        )
        {
            throw new Exception(
                "Each selected decision must get the same original response exactly once."
            );
        }

        if (requestDeadlines[0] == requestDeadlines[1])
        {
            throw new Exception("Each decision needs its own timeout.");
        }

        if (
            requests[1].Options[0] != "Poor"
            || requests[1].Options[2] != "Good"
        )
        {
            throw new Exception("Rating options changed order.");
        }

        if (
            records[0].Status != "ok"
            || records[0].Result.Answer is not DecisionAnswer.YesNo { Value: false }
            || (int)records[0].Metrics.GeneratedTokens != 0
            || records[1].Status != "error"
            || records[1].Result != null
        )
        {
            throw new Exception(
                "Negative decisions, zero tokens, and failures must remain distinguishable."
            );
        }

        if (
            (string)records[0].Source.ProviderRequestId != "gen-123"
            || records[0].Version != "4E8CA56A7F3EE52EC8C7FF82E3B0A85F86AE42BD72784524EA39B553896F945B"
            || records[0].RequestId != records[1].RequestId
        )
        {
            throw new Exception("Decision records lack source provenance or versioning.");
        }

        var originalVersion = records[0].Version;
        JObject duplicate = (JObject)settings["decisions"].DeepClone();
        duplicate["questions"][0]["title"] = " Compare ";
        duplicate["questions"][1]["title"] = "compare";
        try
        {
            DecisionEvaluator.NormalizeSettings(duplicate);
            throw new Exception("Duplicate question titles were accepted.");
        }
        catch (ArgumentException) { }
        settings["decisions"]["questions"][0]["title"] = "Refusal rate";
        settings["decisions"]["questions"][0]["selected"] = false;
        List<DecisionRecord> workflowRows = [];
        await DecisionEvaluator.EvaluateAsync(
            source,
            Select(settings, "refusal"),
            2,
            (_, _) => Task.FromResult(new DecisionResult(new DecisionAnswer.YesNo(true), "Jev Q8_0", [0.05, 0.95])),
            workflowRows.Add,
            CancellationToken.None
        );
        if (
            workflowRows.Count != 1
            || workflowRows[0].Definition.Title != "Refusal rate"
            || workflowRows[0].Version != originalVersion
        )
        {
            throw new Exception(
                "A workflow must run only its selected question. Renaming it must preserve the "
                    + "version."
            );
        }

        var image = new SwarmUI.Text2Image.T2IParamInput(null);
        DecisionEvaluator.AddMetadata(image, workflowRows);
        if ((bool)image.BuildExtraDataJObject()["mp_decisions"][0]["answer"] != true)
        {
            throw new Exception("Checked image metadata lost its decision.");
        }
    }

    private static async Task CheckCancellation(
        ChatResult source,
        DecisionEvaluator.Selection selection
    )
    {
        using CancellationTokenSource interrupt = new();
        List<DecisionRecord> recorded = [];
        int calls = 0;
        DecisionRecord result = await DecisionEvaluator.EvaluateAsync(
            source,
            selection,
            0,
            (_, token) =>
            {
                calls++;
                interrupt.Cancel();
                token.ThrowIfCancellationRequested();
                throw new Exception("Expected the evaluator token to be cancelled.");
            },
            recorded.Add,
            interrupt.Token
        );
        if (
            result != null
            || calls != 1
            || recorded.Count != 1
            || recorded[0].Status != "cancelled"
        )
        {
            throw new Exception(
                "Cancelling an in-flight check must record only that check and distinguish it "
                    + "from evaluator errors."
            );
        }

        recorded.Clear();
        await DecisionEvaluator.EvaluateAsync(
            source,
            selection,
            0,
            (_, _) => throw new Exception("A pre-cancelled generation must not start a check."),
            recorded.Add,
            interrupt.Token
        );
        if (recorded.Count != 0)
        {
            throw new Exception("A pre-cancelled generation must not create decision records.");
        }
    }

    private static async Task CheckSkipRules(ChatResult source)
    {
        async Task Check(
            string type,
            DecisionAnswer answer,
            string rule,
            bool shouldSkip,
            bool evaluatorFailed = false
        )
        {
            var question = new JObject
            {
                ["id"] = "test",
                ["title"] = "Test decision",
                ["question"] = "Test question?",
                ["type"] = type,
                ["selected"] = true,
                ["options"] =
                    type == "noul" ? new JArray() : new JArray("Declined", "Partial", "Accepted"),
                ["skipIf"] = rule,
            };
            var settings = new JObject
            {
                ["decisions"] = new JObject
                {
                    ["model"] = "typesafe/test",
                    ["questions"] = new JArray(question),
                },
            };
            List<DecisionRecord> logged = [];
            DecisionRecord match = await DecisionEvaluator.EvaluateAsync(
                source,
                Select(settings, "test"),
                0,
                (_, _) =>
                    evaluatorFailed
                        ? Task.FromException<DecisionResult>(new InvalidOperationException("offline"))
                        : Task.FromResult(
                            new DecisionResult(answer, "Jev")
                        ),
                logged.Add,
                CancellationToken.None
            );
            if (
                logged.Count != 1
                || (match != null) != shouldSkip
                || (logged[0].GenerationSkipped == true) != shouldSkip
            )
            {
                throw new Exception($"Unexpected skip result for {type}, {answer}, '{rule}'.");
            }

            if (
                shouldSkip
                && (
                    logged[0].Status != "ok"
                    || logged[0].Definition.Id != "test"
                )
            )
            {
                throw new Exception(
                    "A matching decision must remain a successful, attributed observation."
                );
            }
        }

        await Check("noul", new DecisionAnswer.YesNo(true), " YES ", true);
        await Check("noul", new DecisionAnswer.YesNo(false), "no", true);
        await Check("noul", new DecisionAnswer.YesNo(false), "yes", false);
        await Check("noul", new DecisionAnswer.YesNo(true), "", false);
        await Check("noul", new DecisionAnswer.YesNo(true), "yes", false, evaluatorFailed: true);
        await Check("noul", new DecisionAnswer.Choice("yes"), "yes", false);
        await Check("choice", new DecisionAnswer.Choice("Declined"), "Declined", true);
        await Check("choice", new DecisionAnswer.Choice("Declined"), "declined", false);
        await Check("choice", new DecisionAnswer.Choice("Declined"), "Declined,Partial", false);
        await Check("choice", new DecisionAnswer.Choice("Unknown"), "Unknown", false);
        await Check("score", new DecisionAnswer.Score(1), "1", false);

        JObject scoped = JObject.Parse(
            """
            {"instructions":{"prompt":"Default","skipIf":{"prompt":"yes"}},"decisions":{"model":"typesafe/test","questions":[
              {"id":"first","title":"No rule","question":"Did it refuse?","type":"noul","options":[],"selected":true},
              {"id":"second","title":"Skip on yes","question":"Did it mention a refusal?","type":"noul","options":[],"selected":true,"skipIf":"yes"},
              {"id":"third","title":"Rating","question":"How good was it?","type":"score","options":["Poor","Good"],"selected":true,"skipIf":"1"}]}}
            """
        );
        if (
            Select(scoped, "first").HasSkipRules
            || Select(scoped, "third").HasSkipRules
            || !Select(scoped, "second").HasSkipRules
            || !Select(scoped).HasSkipRules
        )
        {
            throw new Exception(
                "Only armed questions in the current selection may require a separate cache entry "
                    + "per seed."
            );
        }

        DecisionSettings config = DecisionEvaluator.NormalizeSettings(scoped["decisions"]);
        if (
            DecisionEvaluator.ResolveSelection(
                config,
                "second",
                "http://[::1]:1234/v1/chat/completions"
            ) != null
        )
        {
            throw new Exception("A loopback provider must not enable remote decision caching.");
        }

        try
        {
            Select(scoped, "deleted-question");
            throw new Exception("A deleted question must require reselection.");
        }
        catch (SwarmReadableErrorException ex)
            when (ex.Message.Contains("saved decision question is unavailable")) { }
        config = config with
        {
            Questions = config.Questions.Select(question => question with { Selected = false }).ToArray(),
        };
        if (DecisionEvaluator.ResolveSelection(config, "", RemoteEndpoint).Questions.Count != 0)
        {
            throw new Exception("An empty Settings defaults selection must remain empty.");
        }

        List<DecisionRecord> decisions = [];
        Task<DecisionRecord> CheckScope(string selected) =>
            DecisionEvaluator.EvaluateAsync(
                source,
                Select(scoped, selected),
                0,
                (_, _) =>
                    Task.FromResult(new DecisionResult(new DecisionAnswer.YesNo(true), "Jev")),
                decisions.Add,
                CancellationToken.None
            );
        if (await CheckScope("first") != null || decisions.Count != 1)
        {
            throw new Exception(
                "A different question or a legacy instruction rule must not skip this response."
            );
        }

        string version = decisions[0].Version;
        decisions.Clear();
        if ((await CheckScope(""))?.Definition.Id != "second" || decisions.Count != 2)
        {
            throw new Exception(
                "Settings defaults must use each question's own rule and stop on the first match."
            );
        }

        scoped["decisions"]["questions"][0]["skipIf"] = "yes";
        if ((await CheckScope("first"))?.Version != version)
        {
            throw new Exception("Changing Skip If must not split the question's history.");
        }
    }
}
