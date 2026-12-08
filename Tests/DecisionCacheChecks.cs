using System.Reflection;
using MagicPromptExtension.WebAPI;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Backends;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace MagicPromptExtension.Tests;

internal static class DecisionCacheChecks
{
    private const string Endpoint = "https://cache-fixture.invalid/v1/chat/completions";
    private const string Backend = "openaiapi\n" + Endpoint;
    private const string Model = "cache/prompt-model";

    private static T2IRegisteredParam<T> Param<T>(string name) => new(T2IParamTypes.Types[name]);

    internal static async Task Run()
    {
        string previousData = Program.DataDir;
        SessionHandler previousSessions = Program.Sessions;
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("mp-decision-cache-");
        try
        {
            Program.DataDir = temporary.FullName;
            Program.Sessions = new SessionHandler();
            DecisionSettings config = DecisionEvaluator.NormalizeSettings(
                JObject.Parse(
                    """
                    {"model":"typesafe/test","questions":[
                      {"id":"refusal","title":"Refusal","question":"Did it refuse?","type":"noul",
                       "options":[],"selected":true,"skipIf":"yes"}]}
                    """
                )
            );
            Program.Sessions.GenericSharedUser.SaveGenericData(
                "magicprompt",
                "config",
                new JObject
                {
                    ["backend"] = "openaiapi",
                    ["decisions"] = JObject.FromObject(config),
                    ["instructions"] = new JObject { ["prompt"] = "instructions" },
                    ["backends"] = new JObject
                    {
                        ["openaiapi"] = new JObject
                        {
                            ["baseurl"] = "https://cache-fixture.invalid",
                            ["timeout"] = 1,
                            ["endpoints"] = new JObject { ["chat"] = "/v1/chat/completions" },
                        },
                    },
                }.ToString()
            );
            DecisionEvaluator.Selection selection = DecisionEvaluator.ResolveSelection(
                config,
                "",
                Endpoint
            );
            CheckSelectionSnapshot();
            CheckResponseSnapshot();
            await CheckBatchReplay(selection);
            CheckIdentityAndRecovery(selection);
            await CheckConcurrentReplay(selection);
            await CheckConcurrentReplay(selection, clearWhilePending: true);
            if (Environment.GetEnvironmentVariable("MP_TEST_DECISION_BATCH") == "1")
            {
                await CheckBatchSkip(selection);
            }

            Console.WriteLine(
                "Decision cache checks passed: ten seeds replay six prompts/four skips, "
                    + "invalidation, isolation, recovery, cancellation, eviction, concurrent "
                    + "reuse and clearing during active requests."
            );
        }
        finally
        {
            Program.Sessions.Shutdown();
            Program.Sessions = previousSessions;
            Program.DataDir = previousData;
            temporary.Delete(recursive: true);
        }
    }

    private static void CheckSelectionSnapshot()
    {
        string[] options = ["Yes", "No"];
        DecisionQuestion[] questions =
        [
            new("choice", "Choice", "Which?", "choice", options, true, "Yes"),
        ];
        DecisionEvaluator.Selection selection = new("evaluator", questions);
        DecisionEvaluator.Selection copy = selection with
        {
            Questions = [questions[0] with { SkipIf = "" }],
        };
        string identity = selection.CacheIdentity;
        options[0] = "Maybe";
        questions[0] = copy.Questions[0];

        Check(
            selection.Questions[0].Options[0] == "Yes"
                && selection.CacheIdentity == identity
                && selection.HasSkipRules
                && selection.SkipQuestionCount == 1
                && !copy.HasSkipRules
                && copy.SkipQuestionCount == 0,
            "Decision selections must snapshot their inputs and reflect rule changes when copied."
        );
    }

    private static void CheckResponseSnapshot()
    {
        JObject usage = new() { ["details"] = new JObject { ["tokens"] = 3 } };
        string[] options = ["Yes", "No"];
        double[] probabilities = [0.75, 0.25];
        JValue inputTokens = new(3);
        DecisionRecord record = new()
        {
            Source = new("evidence", "provider", "requested", "model", null, null, usage, 0, ""),
            Definition = new("choice", "Which?", "choice", options, "Choice"),
            Result = new(
                new DecisionAnswer.Choice("Yes"),
                "evaluator",
                probabilities,
                Source: new("provider", "requested", "model", null, null, usage),
                Metrics: new(inputTokens, null, null)
            ),
            Status = "ok",
        };
        string expected = JObject.FromObject(record with { TagIndex = 7 }).ToString();
        PromptCache.Response response = new("prompt", [record]);
        usage["details"]["tokens"] = 5;
        options[0] = "Maybe";
        probabilities[0] = 1;
        inputTokens.Value = 5;

        DecisionRecord replay = response.DecisionsForTag(7)[0];
        Check(JObject.FromObject(replay).ToString() == expected, "Cache inputs must be copied.");
        replay.Source.Usage["details"]["tokens"] = 11;
        replay.EvaluatorSource.Usage["details"]["tokens"] = 11;
        ((JValue)replay.Metrics.InputTokens).Value = 11;
        Check(
            JObject.FromObject(response.DecisionsForTag(7)[0]).ToString() == expected,
            "Replaying a decision must supply independent metadata."
        );
    }

    private static PromptCache.Response Fetch(
        PromptCache cache,
        DecisionEvaluator.Selection selection,
        long seed,
        Func<PromptCache.Response> create,
        bool useCache = true,
        CancellationToken token = default
    ) =>
        cache.GetOrCreateResponse(
            "same input",
            "instructions",
            Model,
            "none",
            Backend,
            seed,
            useCache && !selection.HasSkipRules,
            create,
            5000,
            token,
            out _,
            selection.CacheIdentity
        );

    private static PromptCache.Response Evaluate(
        long seed,
        DecisionEvaluator.Selection selection,
        Func<DecisionRequest, CancellationToken, Task<DecisionResult>> evaluate,
        CancellationToken token = default
    )
    {
        string text = $"prompt-{seed}";
        string json = new JObject
        {
            ["id"] = $"provider-{seed}",
            ["model"] = Model,
            ["choices"] = new JArray(
                new JObject { ["message"] = new JObject { ["content"] = text } }
            ),
            ["usage"] = new JObject { ["cost"] = 0.002 },
        }.ToString();
        ChatResult fetched = ChatResult.Succeeded(
            text,
            decisionSource: DecisionEvaluator.CaptureSource(json, Endpoint, "openrouter", Model, 10)
        );
        ModelStats.CompleteAttempt(ModelStats.BeginAttempt("openrouter", Model), 10, fetched, json);
        return DecisionEvaluator.CheckResponse(text, fetched, selection, evaluate, token);
    }

    private static Task<DecisionResult> Answer(bool skip) =>
        Task.FromResult(new DecisionResult(new DecisionAnswer.YesNo(skip), "typesafe/test"));

    private static T2IParamInput TaggedInput(
        long seed,
        string prompt,
        bool useCache = true,
        bool checkDecisions = true
    )
    {
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Prompt, prompt);
        input.Set(T2IParamTypes.Seed, seed);
        input.Set(Param<bool>("mpusecache"), useCache);
        input.Set(Param<bool>("mpdecisionchecks"), checkDecisions);
        input.Set(Param<string>("mpmodelid"), Model);
        input.Set(Param<string>("mpinstructions"), "prompt");
        return input;
    }

    private static async Task CheckBatchReplay(DecisionEvaluator.Selection selection)
    {
        PromptCache cache = new();
        int providers = 0,
            evaluators = 0;
        for (long seed = 42; seed < 52; seed++)
        {
            PromptCache.Response result = Fetch(
                cache,
                selection,
                seed,
                () =>
                {
                    providers++;
                    return Evaluate(
                        seed,
                        selection,
                        (_, _) =>
                        {
                            evaluators++;
                            return Answer(seed < 46);
                        }
                    );
                }
            );
            Check(
                result.Text == $"prompt-{seed}",
                "Each seed must have its own response with Skip If enabled."
            );
            Check(
                (DecisionEvaluator.Replay(result, new T2IParamInput(null), 0) != null)
                    == (seed < 46),
                "The first four seeds must skip and the last six must pass."
            );
        }
        Check(
            providers == 10 && evaluators == 10,
            "The first batch must fetch and evaluate all ten seeds."
        );
        JObject before = await MagicPromptAPI.GetMagicPromptStats();
        JToken counts = before["models"].Single(row => (string)row["model"] == Model);
        Check(
            (int)counts["completed"] == 10
                && (int)counts["skip_completed"] == 10
                && (int)counts["skipped"] == 4,
            "The first batch must record ten completions, ten decisions and four skips."
        );

        // Exercise the actual handler against the cached entries. Any accidental miss targets a
        // reserved .invalid host.
        PromptHandler handler = new(
            cache,
            Param<bool>("mpusecache"),
            Param<string>("mpmodelid"),
            Param<string>("mpinstructions"),
            Param<string>("mppostfilter"),
            Param<string>("mpthinking"),
            Param<string>("mponerror"),
            Param<bool>("disablellmrequest"),
            Param<bool>("mpdecisionchecks"),
            Param<string>("mpdecisionquestion"),
            Param<string>("mpdecisionmodelid")
        );
        foreach (bool useCache in new[] { true, false })
        {
            int accepted = 0,
                skipped = 0;
            for (long seed = 42; seed < 52; seed++)
            {
                var input = TaggedInput(
                    seed,
                    seed < 46
                        ? "<mpprompt:same input> <mpprompt:must never reach provider>"
                        : "<mpprompt:same input>",
                    useCache
                );
                handler.ProcessPrompt(input);
                if (seed >= 46)
                {
                    Check(
                        input.Get(T2IParamTypes.Prompt) == $"prompt-{seed}",
                        "Handler replay lost the accepted prompt."
                    );
                    accepted++;
                }
                else
                {
                    Check(
                        (bool?)((JArray)input.ExtraMeta["mp_decisions"])[0]["generation_skipped"]
                            == true,
                        "Handler replay lost the matching decision."
                    );
                    skipped++;
                }
                JArray records = (JArray)input.ExtraMeta["mp_decisions"];
                Check(
                    records.Count == 1
                        && (int)records[0]["tag_index"] == 0
                        && (string)records[0]["source"]["provider_request_id"]
                            == $"provider-{seed}",
                    "Replay lost decision provenance."
                );
                records[0]["answer"] = "mutated caller metadata";
            }
            Check(
                accepted == 6 && skipped == 4,
                "Repeating seeds 42–51 must replay six accepted prompts and four skips."
            );
        }
        cache.GetOrCreate(
            "same input",
            "instructions",
            Model,
            "none",
            Backend,
            51,
            true,
            () => "unchecked",
            1000,
            CancellationToken.None,
            out _
        );
        foreach (var (enabled, seed) in new[] { (false, 51L), (true, 51L), (false, 42L) })
        {
            var input = TaggedInput(
                seed,
                "<mpprompt|decision=false:same input> <mpprompt[]|decision=true:same input> <mpprompt:same input>",
                checkDecisions: enabled
            );
            PromptHandler.NormalizeInlinePostFilters(input);
            input.PreparsePromptLikes();
            handler.ProcessPrompt(input);
            var records = (JArray)input.ExtraMeta["mp_decisions"];
            Check(
                records
                    .Select(row => (int)row["tag_index"])
                    .SequenceEqual(enabled ? new[] { 1, 2 } : new[] { 1 }),
                "Only effectively checked tags should replay decision records."
            );
            if (seed == 42)
            {
                Check(
                    (bool?)records[0]["generation_skipped"] == true,
                    "A forced decision must honor Skip If with the checkbox off."
                );
            }
            else
            {
                Check(
                    input.Get(T2IParamTypes.Prompt)
                        == (
                            enabled
                                ? "unchecked prompt-51 prompt-51"
                                : "unchecked prompt-51 unchecked"
                        ),
                    "Each tag must use its effective decision mode when looking up identical "
                        + "prompt text."
                );
            }
        }
        JObject after = await MagicPromptAPI.GetMagicPromptStats();
        Check(
            JToken.DeepEquals(before, after),
            "Replays must not record new latency, costs, completions or Skip If samples."
        );
    }

    private static async Task CheckBatchSkip(DecisionEvaluator.Selection selection)
    {
        bool nativeSkip =
            typeof(T2IEngine.PreGenerationEventParams).GetMethod("SkipGeneration", Type.EmptyTypes)
            != null;
        var cache = (PromptCache)
            typeof(MagicPromptExtension)
                .GetField("_promptCache", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
        // An unrelated slot already owns a backend wait on this shared claim.
        using var claim = new Session().Claim(gens: 8, backendWaits: 1);
        var previousBackends = Program.Backends;
        var previousRefresh = Program.ModelRefreshEvent;
        try
        {
            // Accepted slots reach backend selection and time out immediately. Skipped slots bypass
            // it.
            Program.Backends = new BackendHandler();
            for (long seed = 1; seed <= 8; seed++)
            {
                // The registered late prompt handler must produce the current slot's decision.
                Fetch(
                    cache,
                    selection,
                    seed,
                    () => Evaluate(seed, selection, (_, _) => Answer(seed == 1))
                );
                var input = TaggedInput(seed, "<mpprompt:same input>");
                input.ApplySpecialLogic();
                List<string> errors = [];
                await T2IEngine.CreateImageTask(
                    input,
                    $"{seed}",
                    claim,
                    _ => { },
                    errors.Add,
                    isWS: false,
                    backendTimeoutMin: 0,
                    saveImages: (_, _) =>
                        throw new Exception("The batch fixture must not render media."),
                    canCallTools: true
                );

                if (seed != 1)
                {
                    Check(
                        input.Get(T2IParamTypes.Prompt) == $"prompt-{seed}",
                        $"Slot {seed} lost its accepted prompt."
                    );
                    Check(
                        errors.Count == 1 && errors[0].Contains("Timeout!"),
                        $"Slot {seed} must reach backend selection. Got [{string.Join(", ", errors)}]."
                    );
                }
                else if (nativeSkip)
                {
                    Check(
                        errors.Count == 0,
                        $"A native skip must be silent. Got [{string.Join(", ", errors)}]."
                    );
                }
                else
                {
                    Check(
                        errors.Count == 1
                            && errors[0].Contains("matched Skip If 'yes'")
                            && errors[0].Contains("Continue After Errors"),
                        $"Expected a readable Skip If error. Got [{string.Join(", ", errors)}]."
                    );
                }

                if (nativeSkip)
                {
                    Check(
                        !claim.ShouldCancel
                            && claim.WaitingGenerations == 7
                            && claim.WaitingBackends == 1
                            && claim.LiveGens == 0,
                        $"Slot {seed} changed a sibling's counters or cancelled the batch."
                    );
                }
            }
        }
        finally
        {
            Program.Backends = previousBackends;
            Program.ModelRefreshEvent = previousRefresh;
            MagicPromptExtension.ClearPromptCache();
        }
        Console.WriteLine(
            nativeSkip
                ? "Verified native per-image skip and balanced backend waits."
                : "Verified readable Skip If error on an older engine."
        );
    }

    private static void CheckIdentityAndRecovery(DecisionEvaluator.Selection selection)
    {
        PromptCache cache = new();
        int providers = 0;
        PromptCache.Response Create(DecisionEvaluator.Selection current, bool skip = true) =>
            Evaluate(++providers, current, (_, _) => Answer(skip));
        PromptCache.Response first = Fetch(cache, selection, 42, () => Create(selection));
        PromptCache.Response repeat = Fetch(cache, selection, 42, () => Create(selection));
        Check(
            first.Text == repeat.Text && providers == 1,
            "The same request must replay its response."
        );
        DecisionRecord[] replay = repeat.DecisionsForTag(7);
        JObject[] metadata = replay.Select(record => JObject.FromObject(record)).ToArray();
        Check(
            (int)metadata[0]["tag_index"] == 7 && (bool)metadata[0]["generation_skipped"],
            "Replay must use the current tag index."
        );
        metadata[0]["decision"]["title"] = "mutated";
        Check(
            first.DecisionsForTag(0)[0].Definition.Title == "Refusal",
            "Callers must not mutate cached records."
        );

        foreach (string field in new[] { "model", "question", "skipIf", "options", "title" })
        {
            DecisionQuestion question = selection.Questions[0];
            question = field switch
            {
                "options" => question with { Options = ["No", "Yes"] },
                "question" => question with { Question = "changed" },
                "title" => question with { Title = "changed" },
                "skipIf" => question with { SkipIf = "no" },
                _ => question,
            };

            DecisionEvaluator.Selection changed = new(
                field == "model" ? "typesafe/other" : selection.Evaluator,
                [question]
            );
            int previous = providers;
            PromptCache.Response result = Fetch(cache, changed, 42, () => Create(changed));
            Check(
                providers == previous + 1,
                $"Changing {field} must invalidate the cached decision."
            );
            if (field == "skipIf")
            {
                Check(
                    result.DecisionsForTag(0)[0].GenerationSkipped == null,
                    "A changed rule must not replay the old skip."
                );
            }
        }

        PromptCache failures = new();
        int failedCalls = 0;
        PromptCache.Response failed = Fetch(
            failures,
            selection,
            42,
            () =>
                Evaluate(
                    42,
                    selection,
                    (_, _) =>
                    {
                        failedCalls++;
                        return Task.FromException<DecisionResult>(
                            new InvalidOperationException("fixture unavailable")
                        );
                    }
                )
        );
        Check(
            !failed.Cacheable
                && failedCalls == 1
                && failed.DecisionsForTag(0)[0].Status == "error",
            "Evaluator errors must preserve usable prompt text and error metadata without caching "
                + "acceptance."
        );
        PromptCache.Response recovered = Fetch(failures, selection, 42, () => Create(selection));
        Check(
            recovered.DecisionsForTag(0)[0].GenerationSkipped == true,
            "A repeated request must retry a failed evaluator."
        );

        using CancellationTokenSource interrupt = new();
        PromptCache cancelled = new();
        try
        {
            Fetch(
                cancelled,
                selection,
                42,
                () =>
                    Evaluate(
                        42,
                        selection,
                        (_, _) =>
                        {
                            interrupt.Cancel();
                            return Answer(false);
                        },
                        interrupt.Token
                    ),
                token: interrupt.Token
            );
            throw new Exception("An interrupted evaluation must cancel generation.");
        }
        catch (OperationCanceledException) when (interrupt.IsCancellationRequested) { }
        int beforeRetry = providers;
        Fetch(cancelled, selection, 42, () => Create(selection));
        Check(providers == beforeRetry + 1, "Cancelled evaluations must not enter the cache.");

        PromptCache bounded = new(maxSize: 1);
        Fetch(bounded, selection, 42, () => Create(selection));
        Fetch(bounded, selection, 43, () => Create(selection));
        int beforeEviction = providers;
        Fetch(bounded, selection, 42, () => Create(selection));
        Check(
            providers == beforeEviction + 1,
            "Decision outcomes must obey the bounded cache's eviction."
        );
        bounded.Clear();
        Fetch(bounded, selection, 42, () => Create(selection));
        Check(
            providers == beforeEviction + 2,
            "Clearing the cache must also clear decision outcomes."
        );

        PromptCache plain = new();
        string Plain(long seed, bool broad) =>
            plain.GetOrCreate(
                "same input",
                "instructions",
                Model,
                "none",
                Backend,
                seed,
                broad,
                () => $"plain-{++providers}",
                1000,
                CancellationToken.None,
                out _
            );
        string broad = Plain(42, true);
        Check(Plain(43, true) == broad, "Unchecked requests must retain broad cross-seed reuse.");
        string strict = Plain(42, false);
        Check(
            Plain(42, false) == strict && Plain(43, false) != strict,
            "Cache-off requests must retain exact-seed reuse."
        );
        PromptCache.Response checkedResult = Fetch(plain, selection, 42, () => Create(selection));
        Check(
            checkedResult.DecisionsForTag(0).Length == 1,
            "A plain cached response must not bypass required decisions."
        );

        DecisionQuestion observationalQuestion = selection.Questions[0] with { SkipIf = "" };
        DecisionEvaluator.Selection observational = new(
            selection.Evaluator,
            [observationalQuestion]
        );
        PromptCache observations = new();
        PromptCache.Response observed = Fetch(
            observations,
            observational,
            42,
            () => Create(observational)
        );
        int beforeObservation = providers;
        PromptCache.Response reused = Fetch(
            observations,
            observational,
            43,
            () => Create(observational)
        );
        Check(
            providers == beforeObservation
                && observed.Text == reused.Text
                && reused.DecisionsForTag(0).Length == 1
                && reused.DecisionsForTag(0)[0].Result.Answer is DecisionAnswer.YesNo { Value: true },
            "Decision checks without Skip If must replay their answers with broad cache reuse."
        );
        Fetch(observations, observational, 43, () => Create(observational), useCache: false);
        Check(
            providers == beforeObservation + 1,
            "Disabling broad reuse must give observational checks a seed-specific entry."
        );

        PromptCache retries = new();
        int attempts = 0;
        PromptCache.Response retried = Fetch(
            retries,
            selection,
            42,
            () => ++attempts == 1 ? new PromptCache.Response("") : Create(selection)
        );
        Check(
            attempts == 2 && retried.DecisionsForTag(0).Length == 1,
            "An empty provider response must retry before caching the evaluated response."
        );
    }

    private static async Task CheckConcurrentReplay(
        DecisionEvaluator.Selection selection,
        bool clearWhilePending = false
    )
    {
        PromptCache cache = new();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        Task<PromptCache.Response> owner = Task.Run(() =>
            Fetch(
                cache,
                selection,
                42,
                () =>
                {
                    Interlocked.Increment(ref calls);
                    return Evaluate(
                        42,
                        selection,
                        async (_, _) =>
                        {
                            reached.SetResult();
                            await release.Task;
                            return await Answer(true);
                        }
                    );
                }
            )
        );
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Logs.LogTracker debug = Logs.Trackers[(int)Logs.LogLevel.Debug];
        long sequence;
        lock (debug.Lock)
        {
            sequence = debug.LastSeq;
        }

        Task<PromptCache.Response> waiter = Task.Run(() =>
            Fetch(
                cache,
                selection,
                42,
                () =>
                {
                    Interlocked.Increment(ref calls);
                    return Evaluate(42, selection, (_, _) => Answer(false));
                }
            )
        );
        try
        {
            using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(5));
            while (true)
            {
                lock (debug.Lock)
                {
                    if (
                        debug.Messages.Any(message =>
                            message.Sequence > sequence
                            && message.Message.Contains("another thread is already fetching")
                        )
                    )
                    {
                        break;
                    }
                }

                await Task.Delay(10, deadline.Token);
            }
            if (clearWhilePending)
            {
                cache.Clear();
                PromptCache.Response fresh = Fetch(
                    cache,
                    selection,
                    42,
                    () =>
                    {
                        Interlocked.Increment(ref calls);
                        return Evaluate(43, selection, (_, _) => Answer(false));
                    }
                );
                Check(
                    fresh.Text == "prompt-43",
                    "A request after clearing must fetch a fresh response."
                );
            }
        }
        finally
        {
            release.TrySetResult();
        }
        PromptCache.Response[] results = await Task.WhenAll(owner, waiter)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Check(
            calls == (clearWhilePending ? 2 : 1)
                && results.All(result =>
                    result != null && result.DecisionsForTag(0)[0].GenerationSkipped == true
                ),
            "Concurrent callers must share one completed response/decision and both replay its "
                + "skip."
        );
        if (clearWhilePending)
        {
            PromptCache.Response cached = Fetch(
                cache,
                selection,
                42,
                () => throw new Exception("Expected a cache hit.")
            );
            Check(
                cached?.Text == "prompt-43",
                "A request started before clearing must not replace a fresh entry."
            );
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
    }
}
