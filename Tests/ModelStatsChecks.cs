using System.Net;
using System.Net.Sockets;
using System.Reflection;
using MagicPromptExtension.WebAPI;
using MagicPromptExtension.WebAPI.Models;
using LiteDB;
using Newtonsoft.Json.Linq;
using SwarmUI.Accounts;
using SwarmUI.Core;
using SwarmUI.Text2Image;
using SwarmUI.Utils;
using SwarmUI.WebAPI;

namespace MagicPromptExtension.Tests;

internal static class ModelStatsChecks
{
    private const string Reply =
        """{"model":"routed-alias","choices":[{"message":{"content":"Test provider prompt"}}]}""";
    private const string UsageReply =
        """{"model":"routed-alias","choices":[{"message":{"content":"Test provider prompt"}}],"usage":{"prompt_tokens":12,"completion_tokens":8,"total_tokens":20,"cost":0.002}}""";
    private const string Local = "openaiapi";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(8);

    internal static async Task Run()
    {
        string dataDir = Program.DataDir;
        SessionHandler previousSessions = Program.Sessions;
        DirectoryInfo temporary = Directory.CreateTempSubdirectory("mp-stats-test-");
        Program.DataDir = temporary.FullName;
        try
        {
            Program.Sessions = new SessionHandler();
            using HttpListener provider = StartProvider(out string baseUrl);
            string oldHistory = Path.Combine(
                temporary.FullName,
                "MagicPrompt",
                "Decisions",
                "2026-11-01.jsonl"
            );
            Directory.CreateDirectory(Path.GetDirectoryName(oldHistory));
            File.WriteAllText(oldHistory, "existing daily history\n");
            Check(
                (await Read()).Count == 0,
                "Stats must start empty with an old decision log present."
            );

            await CheckIdentityAndLatency(provider, baseUrl);
            await CheckUsageCosts(provider, baseUrl);
            await CheckDirectActions(provider, baseUrl);
            await CheckCatalogExclusion(provider, baseUrl);
            await CheckSharedTagRequests(provider);
            await CheckFailuresAndCancellation(provider, baseUrl);
            await CheckDecisionOutcomes(provider, baseUrl);
            await CheckRecentOutcomes(provider, baseUrl);
            await CheckResetTransport(provider, baseUrl);
            await CheckConcurrentWrites(provider, baseUrl);
            await CheckStoreFailures(provider, baseUrl);
            CheckPersistence(oldHistory);
            CheckPermissions();
            await CheckClearCacheRoute();
            await CheckPromptModelPreferences();
            await CheckGroupGenerationAndReuse(provider, baseUrl);
            Console.WriteLine(
                "MagicPrompt model stats storage, transport, tags, decision outcomes, "
                    + "resets, and API checks passed."
            );
        }
        finally
        {
            if (Program.Sessions != previousSessions)
            {
                Program.Sessions.Shutdown();
            }

            Program.Sessions = previousSessions;
            Program.DataDir = dataDir;
            temporary.Delete(recursive: true);
        }
    }

    private static async Task CheckIdentityAndLatency(HttpListener listener, string baseUrl)
    {
        const string model = "Requested/Model";
        Task<ChatResult> pending = Send(baseUrl, model);
        HttpListenerContext call = await Receive(listener);
        byte[] payload = Encoding.UTF8.GetBytes(Reply);
        call.Response.ContentLength64 = payload.Length;
        await call.Response.OutputStream.WriteAsync(payload.AsMemory(0, 1));
        await call.Response.OutputStream.FlushAsync();
        await Task.Delay(80);
        await call.Response.OutputStream.WriteAsync(payload.AsMemory(1));
        call.Response.Close();
        Check(
            (await pending).Success,
            "The local provider's delayed body must still be usable."
        );
        JToken first = Counts(await Read(), model, completed: 1);
        Check(
            (double)first["latency_ms"] >= 60,
            "Provider latency must include waiting for the full response body."
        );

        await ReplyTo(listener, Send(baseUrl, model), json: "{}", status: 503);
        Check(
            (double)Counts(await Read(), model, completed: 1, errors: 1)["latency_ms"]
                == (double)first["latency_ms"],
            "A failed request must leave the successful-response mean untouched."
        );
        await ReplyTo(listener, Send(baseUrl, "requested/model"));
        Program.Sessions.GenericSharedUser.SaveGenericData(
            "openrouter_api",
            "key",
            "loopback-test-key"
        );
        await ReplyTo(listener, Send(baseUrl, model, provider: "openrouter"));
        JArray rows = await Read();
        Counts(rows, "requested/model", completed: 1);
        Counts(rows, model, completed: 1, provider: "openrouter");
        Check(
            rows.Count == 3 && rows.All(row => (string)row["model"] != "routed-alias"),
            "Attribution must use the exact request ID and provider, "
                + "independent of the response's model alias."
        );

        string longId = " model " + new string('x', 1024) + " ";
        await ReplyTo(listener, Send(baseUrl, longId));
        Counts(await Read(), longId, completed: 1);
        Counts(await Reset(Local, longId), longId);
    }

    private static async Task CheckUsageCosts(HttpListener listener, string baseUrl)
    {
        const string model = "cost/cohorts";
        const string usage =
            """{"prompt_tokens":193,"completion_tokens":21,"total_tokens":214,"future_token_counter":9007199254740993,"cost":0.002,"prompt_tokens_details":{"cached_tokens":12},"completion_tokens_details":{"reasoning_tokens":4}}""";
        string Priced(string rawUsage) =>
            "{\"id\":\"gen-fixture\",\"model\":\"routed-cost-model\",\"choices\":[{\"message\":{\"content\":\"Test provider prompt\"}}],\"usage\":"
            + rawUsage
            + "}";
        async Task<ChatResult> Complete(
            string rawUsage,
            bool decision = true,
            string requested = model,
            string provider = "openrouter"
        ) =>
            await ReplyTo(
                listener,
                Send(baseUrl, requested, decisionSource: decision, provider: provider),
                Priced(rawUsage)
            );

        // Old rows have only historical counters; a new charge must not use that old denominator.
        await ReplyTo(listener, Send(baseUrl, model, provider: "openrouter"));
        ChatResult skipped = await Complete(usage);
        JToken row = Counts(await Read(), model, completed: 2, provider: "openrouter");
        Check(
            (long?)row["response_cost_count"] == 1
                && (decimal?)row["response_cost_total"] == 0.002m,
            "A new reported charge must be recorded independently of historical completions."
        );
        ChatResult passed = await Complete(
            """{"cost":0.008,"prompt_tokens":11,"completion_tokens":10,"total_tokens":21}"""
        );
        ChatResult free = await Complete("""{"cost":0,"prompt_tokens":1}""");
        ChatResult unknown = await Complete("""{"prompt_tokens":10}""");
        ModelStats.RecordSkipIf(skipped, true);
        ModelStats.RecordSkipIf(skipped, true);
        ModelStats.RecordSkipIf(passed, false);
        ModelStats.RecordSkipIf(free, false);
        ModelStats.RecordSkipIf(unknown, true);
        row = Counts(
            await Read(),
            model,
            completed: 5,
            skipCompleted: 4,
            skipped: 2,
            provider: "openrouter"
        );
        Check(
            (long?)row["response_cost_count"] == 2
                && (decimal?)row["response_cost_total"] == 0.008m
                && (long?)row["skipped_cost_count"] == 1
                && (decimal?)row["skipped_cost_total"] == 0.002m,
            "Non-skipped and skipped estimates must have disjoint counts "
                + "and charges (250 versus 500 per dollar)."
        );
        // Simulate the previous release: reconstruct the separated cohorts from stored usage once.
        using (
            LiteDatabase database = new(Path.Combine(Program.DataDir, "MagicPrompt", "Stats.db"))
        )
        {
            var models = database.GetCollection("models");
            BsonDocument previous = models
                .FindAll()
                .Single(item => item["model"].AsString == model);
            foreach (
                string field in new[]
                {
                    "response_cost_count",
                    "response_cost_total",
                    "skipped_cost_count",
                    "skipped_cost_total",
                }
            )
            {
                previous.Remove(field);
            }

            models.Update(previous);
        }
        row = (await Read()).Single(item => (string)item["model"] == model);
        Check(
            (long?)row["response_cost_count"] == 2
                && (decimal?)row["response_cost_total"] == 0.008m
                && (long?)row["skipped_cost_count"] == 1
                && (decimal?)row["skipped_cost_total"] == 0.002m,
            "Previously recorded usage must migrate without a reset or including unknown-price history."
        );
        await Complete("""{"cost":0.012}""", decision: false);
        row = (await Read()).Single(item => (string)item["model"] == model);
        Check(
            (long?)row["response_cost_count"] == 3
                && (decimal?)row["response_cost_total"] == 0.02m
                && (decimal?)row["skipped_cost_total"] == 0.002m,
            "Requests without decision checks belong to Responses only, without changing Skipped costs."
        );
        BsonDocument[] records = UsageRows(model);
        Check(
            records.Length == 5,
            "Persist one raw usage record for each actual response that supplies usage."
        );
        BsonDocument raw = records.Single(record => record["usage_json"].AsString == usage);
        Check(
            raw["provider"].AsString == "openrouter"
                && raw["model"].AsString == model
                && raw["provider_request_id"].AsString == "gen-fixture"
                && raw["reported_model"].AsString == "routed-cost-model"
                && raw["status"].AsString == "completed"
                && raw["skipped"].AsBoolean
                && raw["received_at_utc"].IsDateTime,
            "Raw usage must retain precision, exact requested identity, "
                + "response identity, timestamp and resolved skip outcome."
        );
        Check(
            records.All(record =>
                !record.ToString().Contains("Test provider prompt")
                && !record.ToString().Contains("Test request secret")
            ),
            "Usage storage must not include prompt or response text."
        );

        // Optional metadata must not make the accounting in finally override a successful prompt.
        foreach (string field in new[] { "id", "model" })
        {
            string malformed =
                field == "id"
                    ? Priced(usage).Replace("gen-fixture", @"\uD800")
                    : Priced(usage).Replace("routed-cost-model", @"\uD800");
            ChatResult result = await ReplyTo(
                listener,
                Send(baseUrl, "cost/metadata-" + field, provider: "openrouter"),
                malformed
            );
            Check(
                result.Success
                    && UsageRows("cost/metadata-" + field).Single()["usage_json"].AsString == usage,
                "An invalid optional provider "
                    + field
                    + " must not discard usage or fail successful generation."
            );
        }

        foreach (bool insideUsage in new[] { false, true })
        {
            string rawUsage = insideUsage ? usage[..^1] + ",\"\\uD800\":true}" : usage;
            string malformed = Priced(rawUsage);
            if (!insideUsage)
            {
                malformed = malformed[..^1] + ",\"\\uD800\":true}";
            }

            string requested = "cost/property-name-" + insideUsage;
            ChatResult result = await ReplyTo(
                listener,
                Send(baseUrl, requested, provider: "openrouter"),
                malformed
            );
            Check(
                result.Success
                    && UsageRows(requested).Single()["usage_json"].AsString == rawUsage
                    && (decimal?)
                        Counts(await Read(), requested, completed: 1, provider: "openrouter")[
                            "response_cost_total"
                        ] == 0.002m,
                "An invalid unrelated property name must not fail generation "
                    + "or discard valid raw usage and cost."
            );
        }

        // Unrepresentable totals are unknown; their raw records and successful outcomes still count.
        ChatResult[] overflow = new ChatResult[3];
        for (int i = 0; i < overflow.Length; i++)
        {
            overflow[i] = await Complete(
                "{\"cost\":"
                    + decimal.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "}",
                requested: "cost/overflow"
            );
            ModelStats.RecordSkipIf(overflow[i], i == 0);
        }
        JToken overflowRow = Counts(
            await Read(),
            "cost/overflow",
            completed: 3,
            skipCompleted: 3,
            skipped: 1,
            provider: "openrouter"
        );
        Check(
            overflowRow["response_cost_total"].Type == JTokenType.Null
                && (decimal?)overflowRow["skipped_cost_total"] == decimal.MaxValue
                && UsageRows("cost/overflow").Length == 3
                && (long?)overflowRow["response_cost_count"] == 2
                && (long?)overflowRow["skipped_cost_count"] == 1,
            "Overflowing cost sums must become unavailable without dropping "
                + "counters, raw usage or subsequent outcomes."
        );

        // Separate representable groups must survive temporary combined overflow or rounding.
        foreach (
            string large in new[]
            {
                "10000000000000000000000000000",
                decimal.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            }
        )
        {
            string transferModel = "cost/transfer-" + large;
            await Complete("""{"cost":0.002}""", decision: false, requested: transferModel);
            ChatResult expensiveSkip = await Complete(
                "{\"cost\":" + large + "}",
                requested: transferModel
            );
            ModelStats.RecordSkipIf(expensiveSkip, true);
            JToken transferred = (await Read()).Single(item =>
                (string)item["model"] == transferModel
            );
            Check(
                (long?)transferred["response_cost_count"] == 1
                    && (decimal?)transferred["response_cost_total"] == 0.002m
                    && (long?)transferred["skipped_cost_count"] == 1
                    && (decimal?)transferred["skipped_cost_total"]
                        == decimal.Parse(large, System.Globalization.CultureInfo.InvariantCulture),
                "Moving an expensive skipped response must not round a remaining paid response to Free."
            );
        }

        // Optional and malformed charges must not break prompt generation or appear free.
        foreach (string invalid in new[] { "null", "-1", "\"0.01\"", "1e100", "1e-100", "true" })
        {
            ChatResult result = await Complete(
                "{\"cost\":" + invalid + ",\"prompt_tokens\":5}",
                decision: false,
                requested: "cost/invalid"
            );
            Check(
                result.Success,
                "An invalid charge must not affect the generated prompt."
            );
        }
        JToken invalidRow = Counts(
            await Read(),
            "cost/invalid",
            completed: 6,
            provider: "openrouter"
        );
        Check(
            (long?)invalidRow["response_cost_count"] == 0 && UsageRows("cost/invalid").Length == 6,
            "Invalid costs must remain raw evidence, without entering cost averages."
        );
        await Complete(
            """{"cost":0.1234567890123456789012345678,"prompt_tokens":2}""",
            false,
            "cost/precision"
        );
        Check(
            (decimal?)
                (await Read()).Single(item => (string)item["model"] == "cost/precision")[
                    "response_cost_total"
                ] == 0.1234567890123456789012345678m,
            "Reported charges must not round through binary double precision."
        );
        await Complete("""{"cost":0.5,"prompt_tokens":2}""", false, "cost/local", Local);
        Check(
            (long?)
                (await Read()).Single(item => (string)item["model"] == "cost/local")[
                    "response_cost_count"
                ] == 0,
            "An unsupported provider must not be assumed to report USD charges."
        );

        // A billed response rejected by the parser retains usage, but is not a completed response.
        string truncated = Priced(usage)
            .Replace("\"message\":", "\"finish_reason\":\"length\",\"message\":");
        ChatResult failed = await ReplyTo(
            listener,
            Send(baseUrl, "cost/failed", provider: "openrouter"),
            truncated
        );
        Check(
            !failed.Success
                && (long?)
                    Counts(await Read(), "cost/failed", errors: 1, provider: "openrouter")[
                        "response_cost_count"
                    ] == 0
                && UsageRows("cost/failed").Single()["status"].AsString == "error",
            "Billed parser failures must retain raw usage without entering completed-response estimates."
        );

        ChatResult lateDecision = await Complete(usage);
        Task<ChatResult> pending = Send(
            baseUrl,
            model,
            decisionSource: true,
            provider: "openrouter"
        );
        HttpListenerContext inflight = await Receive(listener);
        await Reset("openrouter", model);
        ModelStats.RecordSkipIf(lateDecision, true);
        ChatResult lateResponse = await ReplyTo(inflight, pending, Priced(usage));
        ModelStats.RecordSkipIf(lateResponse, true);
        Check(
            UsageRows(model).Length == 0
                && UsageRows("cost/precision").Length == 1
                && (long?)Counts(await Read(), model, provider: "openrouter")["response_cost_count"]
                    == 0,
            "Reset must clear only this model's usage and prevent late responses "
                + "or decisions resurrecting it."
        );
        await Complete(usage, false);
        Check(
            (decimal?)
                Counts(await Read(), model, completed: 1, provider: "openrouter")[
                    "response_cost_total"
                ] == 0.002m,
            "A fresh post-reset request must start a new cost cohort."
        );
    }

    private static BsonDocument[] UsageRows(string model)
    {
        using LiteDatabase database = new(Path.Combine(Program.DataDir, "MagicPrompt", "Stats.db"));
        return database
            .GetCollection("usage")
            .FindAll()
            .Where(record => record["model"].AsString == model)
            .ToArray();
    }

    private static async Task CheckDirectActions(HttpListener listener, string baseUrl)
    {
        Program.Sessions.GenericSharedUser.SaveGenericData(
            "magicprompt",
            "config",
            Settings(baseUrl).Settings.ToString()
        );
        foreach (string action in new[] { "prompt", "random-prompt", "generate-instruction" })
        {
            JObject request = Request(
                "direct/model",
                text: action == "random-prompt" ? "" : "Test request secret"
            );
            request["action"] = action;
            Check(
                (bool?)
                    (await ReplyTo(listener, LLMAPICalls.MagicPromptPhoneHome(request)))["success"]
                    == true,
                $"The direct {action} action did not return a provider response."
            );
        }
        Counts(await Read(), "direct/model", completed: 3);
    }

    private static async Task CheckSharedTagRequests(HttpListener listener)
    {
        const string firstTag = "<mpprompt|model=tag/first:shared prompt>";
        const string secondTag = """<mpprompt|model="tag/second:free":other prompt>""";
        WildcardsHelper.WildcardFiles["second-tag"] = new()
        {
            Name = "second-tag",
            Raw = secondTag,
            Options = [secondTag],
        };
        T2IParamInput owner = TagInput(firstTag + " <wildcard:second-tag>", seed: 1);
        WildcardsHelper.WildcardFiles.TryRemove("second-tag", out _);
        Task ownerDone = Task.Run(owner.ApplyLateSpecialLogic);
        HttpListenerContext first = await Receive(listener);
        Check(
            await RequestedModel(first) == "tag/first",
            "The first tag must dispatch its requested model."
        );

        Logs.LogTracker debug = Logs.Trackers[(int)Logs.LogLevel.Debug];
        long afterSequence;
        lock (debug.Lock)
        {
            afterSequence = debug.LastSeq;
        }

        T2IParamInput waiter = TagInput(firstTag, seed: 2);
        Task waiterDone = Task.Run(waiter.ApplyLateSpecialLogic);
        using (CancellationTokenSource deadline = new(Deadline))
        {
            // Keep the owner in flight until the other generation reaches the shared cache wait.
            while (true)
            {
                lock (debug.Lock)
                {
                    if (
                        debug.Messages.Any(message =>
                            message.Sequence > afterSequence
                            && message.Message.Contains("another thread is already fetching")
                        )
                    )
                    {
                        break;
                    }
                }
                await Task.Delay(10, deadline.Token);
            }
        }
        await Respond(first, "{}", status: 502);
        HttpListenerContext retry = await Receive(listener);
        Check(
            await RequestedModel(retry) == "tag/first",
            "The failed in-flight call must retry the first tag, once."
        );
        await Respond(retry, UsageReply);
        HttpListenerContext second = await Receive(listener);
        Check(
            await RequestedModel(second) == "tag/second:free",
            "The generation's second tag must dispatch its own model."
        );
        await Respond(second, UsageReply);
        await Task.WhenAll(ownerDone, waiterDone).WaitAsync(Deadline);
        T2IParamInput cached = TagInput(firstTag, seed: 3);
        await Task.Run(cached.ApplyLateSpecialLogic).WaitAsync(Deadline);
        Check(
            new[] { owner, waiter, cached }.All(input =>
                input.Get(T2IParamTypes.Prompt).Contains("Test provider prompt")
            ),
            "The tag owner, waiter and later cache hit must all get the usable response."
        );
        JArray rows = await Read();
        Counts(rows, "tag/first", completed: 1, errors: 1);
        Counts(rows, "tag/second:free", completed: 1);
        Check(
            UsageRows("tag/first").Length == 1 && UsageRows("tag/second:free").Length == 1,
            "Shared in-flight calls and subsequent cache hits must not duplicate raw usage records."
        );
        Check(
            rows.All(row => (string)row["model"] != "generation/default"),
            "A tag model must take precedence over the generation model."
        );
    }

    private static async Task CheckGroupGenerationAndReuse(HttpListener provider, string baseUrl)
    {
        Program.Sessions.GenericSharedUser.SaveGenericData(
            "magicprompt",
            "config",
            Settings(baseUrl).Settings.ToString()
        );
        const string prompt =
            "<mpprompt|model=groups/base:base><mpprompt|group=skip:unused>"
            + "<mpprompt|group=audio;model=groups/audio:<mpresponse[0]>/<mpresponse:0> audio>"
            + "<mpprompt|group=video;model=groups/video:<mpresponse:2> video>";
        // Captured from BuildExtraDataJObject after the audio generation at 32c6bb8.
        var savedAudio = JObject.Parse(
            """
            {
                "mp_response_layout": "F3C28AC6DFD88E3EA503D498FFF0F8F405D5F0467CDCEC2811B1F089775D1772",
                "mp_responses": { "0": "Base", "2": "Audio" }
            }
            """
        );

        T2IParamInput Input(
            string group,
            long seed,
            JObject previous = null,
            string source = prompt
        )
        {
            var input = TagInput(source, seed);
            T2IParamTypes.ApplyParameter("mpusecache", "false", input);
            input.Set(MagicPromptExtension.OnlyGroups, group);
            if (previous != null)
            {
                input.ExtraMeta["mp_reuse_responses"] = new JObject
                {
                    ["layout"] = previous["mp_response_layout"],
                    ["responses"] = previous["mp_responses"],
                }.ToString();
            }
            return input;
        }

        async Task ExpectCall(string model, string content, string response)
        {
            var call = await Receive(provider);
            using StreamReader reader = new(call.Request.InputStream, call.Request.ContentEncoding);
            var body = JObject.Parse(await reader.ReadToEndAsync());
            Check(
                (string)body["model"] == model
                    && (string)body["messages"].Last["content"] == content,
                $"Expected {model} to receive '{content}', got {body}."
            );
            await Respond(
                call,
                new JObject
                {
                    ["choices"] = new JArray(
                        new JObject { ["message"] = new JObject { ["content"] = response } }
                    ),
                }.ToString()
            );
        }

        void CheckNoResponseMetadata(T2IParamInput input, string reason)
        {
            var extra = input.BuildExtraDataJObject();
            Check(extra["mp_responses"] == null && extra["mp_response_layout"] == null, reason);
        }

        var audio = Input("audio", 41);
        Task first = Task.Run(audio.ApplyLateSpecialLogic);
        await ExpectCall("groups/base", "base", "Base");
        await ExpectCall("groups/audio", "Base/Base audio", "Audio");
        await first.WaitAsync(Deadline);
        var metadata = audio.BuildExtraDataJObject();
        Check(
            (string)metadata["original_prompt"] == prompt
                && JToken.DeepEquals(metadata["mp_responses"], savedAudio["mp_responses"])
                && audio.Get(T2IParamTypes.Prompt) == "BaseAudio",
            "The selected group and its dependency must print and retain their source indices."
        );
        Check(
            JToken.DeepEquals(metadata["mp_response_layout"], savedAudio["mp_response_layout"]),
            "Grouped generation must persist the legacy saved-image layout."
        );

        var video = Input("video", 42, savedAudio);
        Task next = Task.Run(video.ApplyLateSpecialLogic);
        await ExpectCall("groups/video", "Audio video", "Video");
        await next.WaitAsync(Deadline);
        var combined = video.BuildExtraDataJObject();
        Check(
            video.Get(T2IParamTypes.Prompt) == "BaseAudioVideo"
                && combined["mp_reuse_responses"] == null
                && JToken.DeepEquals(
                    combined["mp_response_layout"],
                    savedAudio["mp_response_layout"]
                )
                && JToken.DeepEquals(
                    combined["mp_responses"],
                    new JObject
                    {
                        ["0"] = "Base",
                        ["2"] = "Audio",
                        ["3"] = "Video",
                    }
                ),
            "Resuming must consume the reuse marker, preserve the layout "
                + "and add only the outstanding selected response."
        );

        foreach (string filter in new[] { "skip", "" })
        {
            var finished = Input(filter, filter == "" ? 46 : 45, combined);
            Task finish = Task.Run(finished.ApplyLateSpecialLogic);
            await ExpectCall("generation/default", "unused", "Rest");
            await finish.WaitAsync(Deadline);
            Check(
                finished.Get(T2IParamTypes.Prompt) == "BaseRestAudioVideo",
                "A completed run must still render its saved responses."
            );
            var finishedMetadata = finished.BuildExtraDataJObject();
            Check(
                JToken.DeepEquals(
                    finishedMetadata["mp_responses"],
                    new JObject
                    {
                        ["0"] = "Base",
                        ["1"] = "Rest",
                        ["2"] = "Audio",
                        ["3"] = "Video",
                    }
                )
                    && JToken.DeepEquals(
                        finishedMetadata["mp_response_layout"],
                        combined["mp_response_layout"]
                    ),
                "Completing a partial run must preserve every saved response and its layout."
            );

            var replay = Input("", 100 + (filter == "" ? 46 : 45), finishedMetadata);
            await Task.Run(replay.ApplyLateSpecialLogic).WaitAsync(Deadline);
            Check(
                replay.Get(T2IParamTypes.Prompt) == finished.Get(T2IParamTypes.Prompt)
                    && JToken.DeepEquals(
                        replay.BuildExtraDataJObject()["mp_responses"],
                        finishedMetadata["mp_responses"]
                    ),
                "A complete response map must replay without a provider request."
            );
        }

        const string dependencyPrompt =
            "<mpprompt|print=false:base><mpprompt|group=audio:<mpresponse[0]> audio>";
        var dependency = Input("audio", 47, source: dependencyPrompt);
        Task chain = Task.Run(dependency.ApplyLateSpecialLogic);
        await ExpectCall("generation/default", "base", "Base");
        await ExpectCall("generation/default", "Base audio", "Audio");
        await chain.WaitAsync(Deadline);
        var dependencyMetadata = dependency.BuildExtraDataJObject();
        Check(
            JToken.DeepEquals(
                dependencyMetadata["mp_responses"],
                new JObject { ["0"] = "Base", ["1"] = "Audio" }
            )
                && dependencyMetadata["mp_response_layout"]?.Type == JTokenType.String,
            "A complete grouped run must store every answer, including hidden dependencies."
        );

        var blankFilter = Input("", 49, source: dependencyPrompt);
        Task all = Task.Run(blankFilter.ApplyLateSpecialLogic);
        await ExpectCall("generation/default", "base", "New Base");
        await ExpectCall("generation/default", "New Base audio", "New Audio");
        await all.WaitAsync(Deadline);
        var blankMetadata = blankFilter.BuildExtraDataJObject();
        Check(
            JToken.DeepEquals(
                blankMetadata["mp_responses"],
                new JObject { ["0"] = "New Base", ["1"] = "New Audio" }
            )
                && JToken.DeepEquals(
                    blankMetadata["mp_response_layout"],
                    dependencyMetadata["mp_response_layout"]
                ),
            "A grouped prompt must store all answers with a blank filter."
        );

        var disabled = Input("", 50, source: dependencyPrompt);
        T2IParamTypes.ApplyParameter("disablellmrequest", "true", disabled);
        await Task.Run(disabled.ApplyLateSpecialLogic).WaitAsync(Deadline);
        CheckNoResponseMetadata(
            disabled,
            "A disabled LLM must omit response metadata when there are no saved answers."
        );

        const string fallbackPrompt =
            "<mpprompt|group=audio:usable><mpprompt|group=base:fallback>"
            + "<mpprompt|group=visual:<mpresponse[1]> direct>"
            + "<mpprompt|group=video:<mpresponse:2> indirect>";
        var fallback = Input("", 51, source: fallbackPrompt);
        T2IParamTypes.ApplyParameter("mponerror", "fallback", fallback);
        T2IParamTypes.ApplyParameter("mppostfilter", "\"fallback=filtered\"", fallback);
        Task failed = Task.Run(fallback.ApplyLateSpecialLogic);
        await ExpectCall("generation/default", "usable", "Answer");
        await Respond(await Receive(provider), "{}", 500);
        await Respond(await Receive(provider), "{}", 500);
        await ExpectCall("generation/default", "filtered direct", "Draft");
        await ExpectCall("generation/default", "Draft indirect", "Draft Video");
        await failed.WaitAsync(Deadline);
        var fallbackMetadata = fallback.BuildExtraDataJObject();
        Check(
            fallback.Get(T2IParamTypes.Prompt) == "AnswerfilteredDraftDraft Video"
                && JToken.DeepEquals(
                    fallbackMetadata["mp_responses"],
                    new JObject { ["0"] = "Answer" }
                )
                && fallbackMetadata["mp_response_layout"]?.Type == JTokenType.String,
            "Fallback and its dependent answers may render but must remain outstanding in the saved map."
        );

        var damaged = (JObject)fallbackMetadata.DeepClone();
        damaged["mp_responses"]["2"] = "Draft";
        damaged["mp_responses"]["3"] = "Draft Video";
        try
        {
            Input("absent", 54, damaged, fallbackPrompt).ApplyLateSpecialLogic();
            throw new Exception("Saved responses accepted a missing producer.");
        }
        catch (SwarmReadableErrorException ex) when (ex.Message.Contains("do not match")) { }

        var retried = Input("video", 54, fallbackMetadata, fallbackPrompt);
        Task retry = Task.Run(retried.ApplyLateSpecialLogic);
        await ExpectCall("generation/default", "fallback", "New Base");
        await ExpectCall("generation/default", "New Base direct", "New Visual");
        await ExpectCall("generation/default", "New Visual indirect", "New Video");
        await retry.WaitAsync(Deadline);
        Check(
            retried.Get(T2IParamTypes.Prompt) == "AnswerNew BaseNew VisualNew Video"
                && JToken.DeepEquals(
                    retried.BuildExtraDataJObject()["mp_responses"],
                    new JObject
                    {
                        ["0"] = "Answer",
                        ["1"] = "New Base",
                        ["2"] = "New Visual",
                        ["3"] = "New Video",
                    }
                ),
            "Resuming must replace stale answers after retrying their missing producer."
        );

        var ungrouped = Input("audio", 48, source: "<mpprompt:unused>");
        await Task.Run(ungrouped.ApplyLateSpecialLogic).WaitAsync(Deadline);
        var ungroupedMetadata = ungrouped.BuildExtraDataJObject();
        Check(
            ungroupedMetadata["mp_responses"] is JObject { Count: 0 }
                && ungroupedMetadata["mp_response_layout"]?.Type == JTokenType.String,
            "An active filter that excludes all ungrouped tags must store "
                + "an empty response map and its layout."
        );

        var ungroupedResume = Input("", 53, ungroupedMetadata, "<mpprompt:unused>");
        Task resume = Task.Run(ungroupedResume.ApplyLateSpecialLogic);
        await ExpectCall("generation/default", "unused", "Now answered");
        await resume.WaitAsync(Deadline);
        var resumedMetadata = ungroupedResume.BuildExtraDataJObject();
        Check(
            JToken.DeepEquals(
                resumedMetadata["mp_responses"],
                new JObject { ["0"] = "Now answered" }
            )
                && JToken.DeepEquals(
                    resumedMetadata["mp_response_layout"],
                    ungroupedMetadata["mp_response_layout"]
                ),
            "An ungrouped response map must survive reuse with a blank filter."
        );

        var ordinary = Input("", 52, source: "<mpprompt:unfiltered>");
        Task unfiltered = Task.Run(ordinary.ApplyLateSpecialLogic);
        await ExpectCall("generation/default", "unfiltered", "Unfiltered");
        await unfiltered.WaitAsync(Deadline);
        CheckNoResponseMetadata(
            ordinary,
            "An unfiltered prompt with no grouped tags must omit both response metadata fields."
        );

        var empty = Input("absent", 43);
        await Task.Run(empty.ApplyLateSpecialLogic).WaitAsync(Deadline);
        var emptyMeta = empty.BuildExtraDataJObject();
        Check(
            empty.Get(T2IParamTypes.Prompt) == ""
                && emptyMeta["mp_responses"] is JObject { Count: 0 }
                && emptyMeta["mp_response_layout"]?.Type == JTokenType.String,
            "Ordinary generation with no matching group must neither call "
                + "the provider nor inject old responses."
        );

        const string wildcard = "group-layout-fixture";
        const string wildcardPrompt = "<mpprompt|group=audio:<wildcard:group-layout-fixture>>";
        try
        {
            WildcardsHelper.WildcardFiles[wildcard] = new()
            {
                Name = wildcard,
                Raw = "before",
                Options = ["before"],
            };
            var initial = Input("absent", 44, source: wildcardPrompt);
            initial.ApplyLateSpecialLogic();
            WildcardsHelper.WildcardFiles[wildcard] = new()
            {
                Name = wildcard,
                Raw = "after",
                Options = ["after"],
            };
            var changed = Input("absent", 44, initial.BuildExtraDataJObject(), wildcardPrompt);
            try
            {
                changed.ApplyLateSpecialLogic();
                throw new Exception(
                    "Saved responses accepted a different wildcard expansion of the same source."
                );
            }
            catch (SwarmReadableErrorException ex) when (ex.Message.Contains("do not match")) { }
        }
        finally
        {
            WildcardsHelper.WildcardFiles.TryRemove(wildcard, out _);
        }
    }

    private static async Task CheckCatalogExclusion(HttpListener listener, string baseUrl)
    {
        JArray before = await Read();
        Task<JObject> pending = LLMAPICalls.GetMagicPromptModels(null);
        HttpListenerContext listing = await Receive(listener);
        Check(
            listing.Request.HttpMethod == "GET" && listing.Request.Url.AbsolutePath == "/v1/models",
            "Expected a catalog GET."
        );
        await Respond(listing, """{"data":[{"id":"catalog/only"}]}""");
        JObject catalog = await pending.WaitAsync(Deadline);
        Check(
            (bool?)catalog["success"] == true
                && (string)catalog["models"]?.Single()["model"] == "catalog/only"
                && (string)catalog["settings"]?["backends"]?[Local]?["baseurl"] == baseUrl
                && (string)catalog["settings"]?["decisions"]?["questions"]?[0]?["id"] == "refusal",
            "The catalog endpoint must return rows and the normalized settings used to fetch them."
        );

        ModelListProvider.InvalidateCache();
        Task<List<string>> failed = Task.Run(() => ModelListProvider.GetModelList(null));
        await Respond(await Receive(listener), "{}", status: 503);
        Check(
            (await failed.WaitAsync(Deadline)).SequenceEqual(["loading///loading"])
                && (await Task.Run(() => ModelListProvider.GetModelList(null)).WaitAsync(Deadline))
                    .SequenceEqual(["loading///loading"]),
            "A failed dropdown fetch must cache its placeholder until a refresh."
        );

        ModelListProvider.InvalidateCache();
        Task<List<string>> superseded = Task.Run(() => ModelListProvider.GetModelList(null));
        HttpListenerContext oldListing = await Receive(listener);
        const string favorite = "catalog/refreshed";
        JObject saved = await SessionSettings.ChangeMagicPromptModelPreference(
            Local,
            favorite,
            "favoritedModels",
            enabled: true
        );
        Check((bool?)saved["success"] == true, "Expected the preference save to invalidate the cache.");
        await Respond(oldListing, """{"data":[{"id":"catalog/stale"}]}""");
        Check(
            (await superseded.WaitAsync(Deadline)).SequenceEqual(["loading///loading"]),
            "An in-flight catalog fetch must not repopulate a cache invalidated by a settings save."
        );

        Task<List<string>> refreshed = Task.Run(() => ModelListProvider.GetModelList(null));
        await Respond(await Receive(listener), """{"data":[{"id":"catalog/refreshed"}]}""");
        Check(
            (await refreshed.WaitAsync(Deadline)).Single() == "catalog/refreshed///catalog/refreshed ‧ —"
                && JToken.DeepEquals(before, await Read()),
            "A refreshed dropdown must return model labels without changing request counts."
        );
        await SessionSettings.ChangeMagicPromptModelPreference(
            Local,
            favorite,
            "favoritedModels",
            enabled: false
        );
    }

    private static T2IParamInput TagInput(string prompt, long seed)
    {
        T2IParamInput input = new(null);
        input.Set(T2IParamTypes.Prompt, prompt);
        input.Set(T2IParamTypes.Seed, seed);
        T2IParamTypes.ApplyParameter("mpmodelid", "generation/default", input);
        T2IParamTypes.ApplyParameter("mpusecache", "true", input);
        PromptHandler.NormalizeInlinePostFilters(input);
        input.PreparsePromptLikes();
        return input;
    }

    private static async Task CheckFailuresAndCancellation(HttpListener listener, string baseUrl)
    {
        const string model = "test/errors";
        foreach (
            (string json, int status) in new[]
            {
                ("{}", 500),
                ("", 200),
                ("{bad json", 200),
                ("""{"choices":[{"message":{"content":"AI:    "}}]}""", 200),
            }
        )
        {
            Check(
                !(await ReplyTo(listener, Send(baseUrl, model), json, status)).Success,
                "An HTTP error or unusable response must fail the provider attempt."
            );
        }
        Task<ChatResult> timedOut = Send(baseUrl, model, timeout: 1);
        HttpListenerContext timeout = await Receive(listener);
        timeout.Response.ContentLength64 = 100;
        await timeout.Response.OutputStream.WriteAsync(new byte[] { (byte)'{' });
        await timeout.Response.OutputStream.FlushAsync();
        Check(
            !(await timedOut.WaitAsync(Deadline)).Success,
            "The timeout must cover an incomplete response body."
        );
        timeout.Response.Abort();

        Check(
            !(await Send(UnusedLoopbackUrl(), model)).Success,
            "A refused connection must fail the provider attempt."
        );
        Check(
            Counts(await Read(), model, errors: 6)["latency_ms"].Type == JTokenType.Null,
            "Failed originating attempts must not contribute successful latency."
        );

        using CancellationTokenSource interrupt = new();
        Task<ChatResult> pending = Send(baseUrl, "test/cancelled", interrupt.Token);
        HttpListenerContext waiting = await Receive(listener);
        interrupt.Cancel();
        await ExpectCancelled(pending);
        waiting.Response.Abort();
        await ExpectCancelled(Send(baseUrl, "test/pre-cancelled", interrupt.Token));
        Check(
            !(await Send("relative-endpoint", "test/misconfigured")).Success,
            "Relative provider endpoints must be rejected."
        );
        Check(
            !(await Send("ftp://localhost", "test/misconfigured")).Success,
            "Unsupported provider URL schemes must be rejected."
        );
        Check(
            !(await Send(baseUrl, "test/misconfigured", timeout: int.MaxValue)).Success,
            "An unsupported timeout must fail before dispatch."
        );
        Program.Sessions.GenericSharedUser.SaveGenericData("openrouter_api", "key", "");
        Check(
            !(await Send(baseUrl, "test/misconfigured", provider: "openrouter")).Success,
            "A missing required provider key must fail before dispatch."
        );
        Check(
            (await Read()).All(row =>
                (string)row["model"]
                    is not ("test/cancelled" or "test/pre-cancelled" or "test/misconfigured")
            ),
            "User cancellation and preflight configuration errors must not create stats rows."
        );
    }

    private static ChatResult WithRemoteEvidence(ChatResult fetched, string model)
    {
        // Pair fixture evidence with the real receipt while generation remains remote-only.
        DecisionSource source = DecisionEvaluator.CaptureSource(
            Reply,
            "https://openrouter.ai",
            Local,
            model,
            1
        );
        ChatResult result = ChatResult.Succeeded(fetched.Response, fetched.AudioInputSent, source);
        result.StatsReceipt = fetched.StatsReceipt;
        return result;
    }

    private static async Task CheckDecisionOutcomes(HttpListener listener, string baseUrl)
    {
        const string model = "test/with-decisions";
        DecisionEvaluator.Selection selection = new(
            "test/private-evaluator",
            [Question("plain", ""), Question("one", "yes"), Question("two", "no")]
        );
        async Task<ChatResult> Fetch()
        {
            ChatResult fetched = await ReplyTo(listener, Send(baseUrl, model, decisionSource: true));
            return WithRemoteEvidence(fetched, model);
        }

        ChatResult completed = await Fetch();
        await Evaluate(
            completed,
            selection,
            (request, _) =>
                request.Question == "plain"
                    ? FailedCheck()
                    : Answer(request.Question == "two")
        );
        Counts(await Read(), model, completed: 1, skipCompleted: 1);
        await Evaluate(completed, selection, (_, _) => Answer(true));
        Counts(await Read(), model, completed: 1, skipCompleted: 1);

        ChatResult missing = await Fetch();
        await Evaluate(
            missing,
            selection,
            (request, _) => request.Question == "one" ? FailedCheck() : Answer(true)
        );
        Counts(await Read(), model, completed: 2, skipCompleted: 1);

        ChatResult matches = await Fetch();
        DecisionRecord match = await Evaluate(
            matches,
            selection,
            (request, _) => request.Question == "one" ? FailedCheck() : Answer(false)
        );
        Check(
            match?.Definition.Id == "two",
            "A negative Skip If rule must still match after an earlier eligible error."
        );
        Counts(await Read(), model, completed: 3, skipCompleted: 2, skipped: 1);

        ChatResult cancelled = await Fetch();
        using CancellationTokenSource interrupt = new();
        int checks = 0;
        DecisionEvaluator.Selection cancellationOrder = new(
            selection.Evaluator,
            [Question("one", "yes"), Question("plain", ""), Question("two", "no")]
        );
        await Evaluate(
            cancelled,
            cancellationOrder,
            (_, token) =>
            {
                if (++checks == 2)
                {
                    interrupt.Cancel();
                }

                token.ThrowIfCancellationRequested();
                return Answer(false);
            },
            interrupt.Token
        );
        Check(checks == 2, "Cancellation must leave a later eligible question unattempted.");
        Counts(await Read(), model, completed: 4, skipCompleted: 2, skipped: 1);

        ChatResult noRule = await Fetch();
        await Evaluate(
            noRule,
            new(selection.Evaluator, [Question("plain", "")]),
            (_, _) => Answer(true)
        );
        Counts(await Read(), model, completed: 5, skipCompleted: 2, skipped: 1);

        ChatResult invalidRules = await Fetch();
        DecisionQuestion staleChoice = Question(
            "choice",
            "Removed option",
            type: "choice",
            options: ["Accepted", "Declined"]
        );
        await Evaluate(
            invalidRules,
            new(selection.Evaluator, [Question("invalid", "maybe"), staleChoice]),
            (request, _) =>
                Task.FromResult(
                    new DecisionResult(
                        request.Question == "invalid"
                            ? new DecisionAnswer.YesNo(false)
                            : new DecisionAnswer.Choice("Accepted"),
                        selection.Evaluator
                    )
                )
        );
        Counts(await Read(), model, completed: 6, skipCompleted: 2, skipped: 1);
        Recent(await Read(), model, completed: 2, skipped: 1);

        ChatResult preReset = await Fetch();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<DecisionRecord> evaluating = Evaluate(
            preReset,
            new(selection.Evaluator, [Question("one", "yes")]),
            async (_, _) =>
            {
                reached.SetResult();
                await release.Task;
                return await Answer(true);
            }
        );
        await reached.Task.WaitAsync(Deadline);
        Counts(await Reset(Local, model), model);
        release.SetResult();
        Check(
            await evaluating.WaitAsync(Deadline) != null,
            "Reset must not affect the live evaluator outcome."
        );
        Counts(await Read(), model);
        Recent(await Read(), model, completed: 0, skipped: 0);
    }

    private static async Task CheckRecentOutcomes(HttpListener listener, string baseUrl)
    {
        const string model = "test/rolling-skips";
        DecisionEvaluator.Selection selection = new(
            "test/private-evaluator",
            [Question("one", "yes")]
        );
        for (int i = 0; i < 105; i++)
        {
            ChatResult fetched = await ReplyTo(listener, Send(baseUrl, model, decisionSource: true));
            fetched = WithRemoteEvidence(fetched, model);
            await Evaluate(fetched, selection, (_, _) => Answer(i < 5));
            if (i == 7)
            {
                Recent(await Read(), model, completed: 8, skipped: 5);
            }
        }
        JArray rows = await Read();
        Counts(rows, model, completed: 105, skipCompleted: 105, skipped: 5);
        Recent(rows, model, completed: 100, skipped: 0);
        JArray reset = await Reset(Local, model);
        Counts(reset, model);
        Recent(reset, model, completed: 0, skipped: 0);
    }

    private static Task<DecisionRecord> Evaluate(
        ChatResult fetched,
        DecisionEvaluator.Selection selection,
        Func<DecisionRequest, CancellationToken, Task<DecisionResult>> evaluate,
        CancellationToken interrupt = default
    ) => DecisionEvaluator.EvaluateAsync(fetched, selection, 0, evaluate, _ => { }, interrupt);

    private static DecisionQuestion Question(
        string id,
        string rule,
        string type = "noul",
        IReadOnlyList<string> options = null
    ) => new(id, id, id, type, options ?? [], false, rule);

    private static Task<DecisionResult> Answer(bool answer) =>
        Task.FromResult(
            new DecisionResult(new DecisionAnswer.YesNo(answer), "test/private-evaluator")
        );

    private static Task<DecisionResult> FailedCheck() =>
        Task.FromException<DecisionResult>(
            new InvalidOperationException("Fixture evaluator unavailable")
        );

    private static async Task CheckResetTransport(HttpListener listener, string baseUrl)
    {
        const string model = "test/first-request-reset";
        Task<ChatResult> oldSuccess = Send(baseUrl, model);
        HttpListenerContext successful = await Receive(listener);
        Task<ChatResult> oldError = Send(baseUrl, model);
        HttpListenerContext failing = await Receive(listener);
        JArray reset = await Reset(Local, model);
        Check(
            Counts(reset, model)["latency_ms"].Type == JTokenType.Null,
            "Reset must expose an empty row with null latency."
        );
        Counts(reset, "tag/first", completed: 1, errors: 1);
        await ReplyTo(successful, oldSuccess);
        await Respond(failing, "{}", status: 500);
        await oldError.WaitAsync(Deadline);
        Counts(await Read(), model);
        await ReplyTo(listener, Send(baseUrl, model));
        Counts(await Read(), model, completed: 1);
        Check(
            (bool?)(await MagicPromptAPI.ResetMagicPromptStats("unrecognized", model))["success"]
                == false
                && (bool?)(await MagicPromptAPI.ResetMagicPromptStats(Local, "  "))["success"]
                    == false,
            "Reset must reject an unknown provider or blank model ID."
        );
    }

    private static async Task CheckConcurrentWrites(HttpListener listener, string baseUrl)
    {
        const string model = "test/concurrent";
        Task<ChatResult>[] requests = Enumerable
            .Range(0, 20)
            .Select(_ => Send(baseUrl, model, decisionSource: true))
            .ToArray();
        HttpListenerContext[] calls = new HttpListenerContext[requests.Length];
        for (int i = 0; i < calls.Length; i++)
        {
            calls[i] = await Receive(listener);
        }

        await Task.WhenAll(calls.Select(call => Respond(call, UsageReply))).WaitAsync(Deadline);
        ChatResult[] responses = await Task.WhenAll(requests).WaitAsync(Deadline);
        Check(
            responses.All(result => result.Success),
            "Concurrent provider requests failed."
        );
        DecisionEvaluator.Selection selection = new(
            "test/private-evaluator",
            [Question("one", "yes")]
        );
        await Task.WhenAll(
                responses.Select(
                    (fetched, index) =>
                        Task.Run(async () =>
                        {
                            fetched = WithRemoteEvidence(fetched, model);
                            await Evaluate(fetched, selection, (_, _) => Answer(index < 7));
                        })
                )
            )
            .WaitAsync(Deadline);
        JArray rows = await Read();
        Counts(rows, model, completed: 20, skipCompleted: 20, skipped: 7);
        Recent(rows, model, completed: 20, skipped: 7);
        BsonDocument[] usage = UsageRows(model);
        Check(
            usage.Length == 20 && usage.Count(record => record["skipped"].AsBoolean) == 7,
            "Concurrent usage records must retain each response and its individual Skip If outcome."
        );
    }

    private static async Task CheckStoreFailures(HttpListener listener, string baseUrl)
    {
        string original = Program.DataDir;
        Program.DataDir = Path.Combine(original, "broken-store");
        try
        {
            Directory.CreateDirectory(Program.DataDir);
            const string model = "test/uncommitted";
            string statsDir = Path.Combine(Program.DataDir, "MagicPrompt");
            Task<ChatResult> pending = Send(baseUrl, model, decisionSource: true);
            HttpListenerContext call = await Receive(listener);
            Directory.Move(statsDir, statsDir + "-unavailable");
            File.WriteAllText(statsDir, "blocks directory creation");
            ChatResult fetched = await ReplyTo(call, pending);
            Check(
                fetched.Success,
                "A stats write failure must not break usable provider generation."
            );
            Check(
                (bool?)(await MagicPromptAPI.GetMagicPromptStats())["success"] == false
                    && (bool?)(await MagicPromptAPI.ResetMagicPromptStats(Local, model))["success"]
                        == false,
                "Stats read and reset must report persistence failures."
            );
            File.Delete(statsDir);
            Directory.Move(statsDir + "-unavailable", statsDir);
            fetched = WithRemoteEvidence(fetched, model);
            Check(
                await Evaluate(
                    fetched,
                    new("test/private-evaluator", [Question("one", "yes")]),
                    (_, _) => Answer(true)
                ) != null,
                "Decision matches must still work after an originating stats write failure."
            );
            Check(
                (await Read()).Count == 0,
                "A matched decision must not create stats when its originating write failed."
            );
        }
        finally
        {
            Program.DataDir = original;
        }
    }

    private static void CheckPersistence(string oldHistory)
    {
        Check(
            File.ReadAllText(oldHistory) == "existing daily history\n"
                && Directory.GetFiles(Path.GetDirectoryName(oldHistory)).Length == 1,
            "The old decision log must stay untouched."
        );
        using LiteDatabase reopened = new(Path.Combine(Program.DataDir, "MagicPrompt", "Stats.db"));
        BsonDocument[] rows = reopened.GetCollection("models").FindAll().ToArray();
        BsonDocument concurrent = rows.Single(row => row["model"].AsString == "test/concurrent");
        BsonArray window = concurrent["recent_skip_outcomes"].AsArray;
        Check(
            concurrent["completed"].AsInt64 == 20
                && window.Count == 20
                && window.Count(outcome => outcome.AsBoolean) == 7,
            "Counters and the bounded window must be durable when the database "
                + "is independently reopened."
        );
        Check(
            rows.All(row =>
                row.Keys.ToHashSet()
                    .SetEquals(
                        new[]
                        {
                            "_id",
                            "provider",
                            "model",
                            "revision",
                            "completed",
                            "errors",
                            "latency_total_ms",
                            "skip_completed",
                            "skipped",
                            "recent_skip_outcomes",
                            "response_cost_count",
                            "response_cost_total",
                            "skipped_cost_count",
                            "skipped_cost_total",
                        }
                    ) && row["recent_skip_outcomes"].AsArray.All(outcome => outcome.IsBoolean)
            ),
            "Only aggregate counters, costs, recent Boolean outcomes "
                + "and reset revisions belong in model rows."
        );
    }

    private static void CheckPermissions()
    {
        MagicPromptAPI.Register();
        PermInfo read = API.APIHandlers["getmagicpromptstats"].Permission;
        PermInfo reset = API.APIHandlers["resetmagicpromptstats"].Permission;
        Check(
            read.ID != reset.ID && reset.Default == PermissionDefault.ADMINS,
            "Resetting shared counters must use its own permission, defaulting to administrators."
        );
    }

    private static async Task CheckClearCacheRoute()
    {
        APICall route = API.APIHandlers["clearmagicpromptcache"];
        Check(
            route.Permission.ID == "magicprompt_clear_cache"
                && route.Permission.Default == PermissionDefault.ADMINS,
            "Clearing the shared cache must use its own permission, defaulting to administrators."
        );
        PromptCache cache = (PromptCache)
            typeof(MagicPromptExtension)
                .GetField("_promptCache", BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
        string Fetch(string result) =>
            cache.GetOrCreate(
                "route-test",
                "instructions",
                "test/model",
                "",
                () => result,
                1000,
                out _
            );
        Check(
            Fetch("cached") == "cached" && Fetch("fresh") == "cached",
            "The test response must be cached before calling the route."
        );
        Check(
            (bool)(await route.Call(null, null, null, []))["success"] && Fetch("fresh") == "fresh",
            "The registered route must evict cached responses from the cache used by generation."
        );
    }

    private static async Task CheckPromptModelPreferences()
    {
        const string Favorite = "favoritedModels";
        const string Blocked = "blockedModels";
        JObject initial = PreferenceSettings(
            await SessionSettings.SaveMagicPromptSettings(
                JObject.Parse(
                    """
                    {"settings":{"model":"persisted-model","instructions":{"prompt":"persisted instruction"},"favoritedModels":{"openrouter":["other-provider"]}}}
                    """
                )
            )
        );
        APICall route = API.APIHandlers["changemagicpromptmodelpreference"];
        Check(
            route.Permission == MagicPromptPermissions.PermSaveConfig,
            "Changing shared preferences must require the save-settings permission."
        );
        JObject Edit(string model, string preference, bool enabled, string provider = Local) =>
            new()
            {
                ["provider"] = provider,
                ["model"] = model,
                ["preference"] = preference,
                ["enabled"] = enabled,
            };
        Task<JObject> Call(JObject request) => route.Call(null, null, null, request);
        Task<JObject> Change(
            string model,
            string preference,
            bool enabled,
            string provider = Local
        ) => Call(Edit(model, preference, enabled, provider));

        JObject firstTab = Edit("model/X", Favorite, true);
        JObject secondTab = Edit("model/Y", Blocked, true);
        PreferenceSettings(await Call(firstTab));
        JObject afterSecondTab = PreferenceSettings(await Call(secondTab));
        Check(
            afterSecondTab[Favorite][Local].Values<string>().SequenceEqual(new[] { "model/X" })
                && afterSecondTab[Blocked]
                    [Local]
                    .Values<string>()
                    .SequenceEqual(new[] { "model/Y" }),
            "A stale tab blocking one model must preserve another tab's newly saved favorite."
        );
        Check(
            JToken.DeepEquals(initial["decisions"], afterSecondTab["decisions"])
                && JToken.DeepEquals(
                    initial[Favorite]["openrouter"],
                    afterSecondTab[Favorite]["openrouter"]
                )
                && (string)afterSecondTab["model"] == "persisted-model"
                && (string)afterSecondTab["instructions"]["prompt"] == "persisted instruction",
            "A prompt model preference may not change other providers, decision settings, or defaults."
        );

        TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<JObject>[] edits = Enumerable
            .Range(0, 12)
            .Select(index =>
                Task.Run(async () =>
                {
                    await start.Task;
                    return await Change(
                        $"concurrent/{index}",
                        index % 2 == 0 ? Favorite : Blocked,
                        true
                    );
                })
            )
            .Append(
                Task.Run(async () =>
                {
                    await start.Task;
                    return await SessionSettings.SaveMagicPromptSettings(
                        JObject.Parse(
                            """{"settings":{"instructions":{"prompt":"concurrent instruction"}}}"""
                        )
                    );
                })
            )
            .ToArray();
        start.SetResult();
        foreach (JObject result in await Task.WhenAll(edits).WaitAsync(Deadline))
        {
            PreferenceSettings(result);
        }

        JObject concurrent = PreferenceSettings(await SessionSettings.GetMagicPromptSettings());
        string[] expectedFavs = new[] { "model/X" }
            .Concat(Enumerable.Range(0, 6).Select(index => $"concurrent/{index * 2}"))
            .ToArray();
        string[] expectedBlocks = new[] { "model/Y" }
            .Concat(Enumerable.Range(0, 6).Select(index => $"concurrent/{index * 2 + 1}"))
            .ToArray();
        Check(
            concurrent[Favorite][Local].Values<string>().ToHashSet().SetEquals(expectedFavs)
                && concurrent[Blocked][Local].Values<string>().ToHashSet().SetEquals(expectedBlocks)
                && (string)concurrent["instructions"]["prompt"] == "concurrent instruction",
            "Overlapping model actions and a general settings save must keep all changes."
        );

        JObject starred = PreferenceSettings(await Change("MODEL/y", Favorite, true));
        Check(
            starred[Favorite][Local].Values<string>().Contains("MODEL/y")
                && !starred[Blocked][Local].Values<string>().Contains("model/Y"),
            "Starring a blocked model must remove the block case-insensitively."
        );
        JObject duplicate = PreferenceSettings(await Change("model/Y", Favorite, true));
        Check(
            JToken.DeepEquals(starred[Favorite][Local], duplicate[Favorite][Local]),
            "Repeated preference actions must preserve the saved ID and order."
        );
        JObject blocked = PreferenceSettings(await Change("model/Y", Blocked, true));
        Check(
            blocked[Blocked][Local].Values<string>().Contains("model/Y")
                && !blocked[Favorite][Local].Values<string>().Contains("MODEL/y"),
            "Blocking a favorite must remove the star case-insensitively."
        );
        JObject removed = PreferenceSettings(await Change("Model/Y", Blocked, false));
        Check(
            !removed[Blocked][Local].Values<string>().Contains("model/Y")
                && removed[Favorite][Local].Count() == 7,
            "Removing one preference must leave unrelated preferences intact."
        );

        Check(
            (bool?)(await Change(" ", Favorite, true))["success"] == false
                && (bool?)(await Change("model/invalid", Favorite, true, "decisions"))["success"]
                    == false
                && (bool?)(await Change("model/invalid", "instructions", true))["success"] == false,
            "Preference mutations must reject a blank model, unsupported "
                + "provider or unsupported preference."
        );
        bool noPersist = Program.NoPersist;
        try
        {
            Program.NoPersist = true;
            Check(
                (bool?)(await Change("model/unsaved", Favorite, true))["success"] == false,
                "A refused persistence write must not claim the new preference was saved."
            );
        }
        finally
        {
            Program.NoPersist = noPersist;
        }
        JObject persisted = PreferenceSettings(await SessionSettings.GetMagicPromptSettings());
        Check(
            JToken.DeepEquals(removed, persisted),
            "Validation and failed writes must preserve the persisted settings."
        );
    }

    private static JObject PreferenceSettings(JObject result)
    {
        Check(
            (bool?)result["success"] == true && result["settings"] is JObject,
            $"Expected saved settings, got {result}."
        );
        return (JObject)result["settings"];
    }

    private static HttpListener StartProvider(out string baseUrl)
    {
        baseUrl = UnusedLoopbackUrl();
        HttpListener listener = new();
        listener.Prefixes.Add(baseUrl + "/");
        listener.Start();
        return listener;
    }

    private static string UnusedLoopbackUrl()
    {
        TcpListener port = new(IPAddress.Loopback, 0);
        port.Start();
        string baseUrl = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}";
        port.Stop();
        return baseUrl;
    }

    private static Task<HttpListenerContext> Receive(HttpListener provider) =>
        provider.GetContextAsync().WaitAsync(Deadline);

    private static async Task<string> RequestedModel(HttpListenerContext call)
    {
        Check(
            call.Request.HttpMethod == "POST"
                && call.Request.Url.AbsolutePath == "/v1/chat/completions",
            "Expected a provider chat POST."
        );
        using StreamReader reader = new(call.Request.InputStream, call.Request.ContentEncoding);
        return (string)JObject.Parse(await reader.ReadToEndAsync())["model"];
    }

    private static async Task<T> ReplyTo<T>(
        HttpListener listener,
        Task<T> pending,
        string json = Reply,
        int status = 200
    ) => await ReplyTo(await Receive(listener), pending, json, status);

    private static async Task<T> ReplyTo<T>(
        HttpListenerContext call,
        Task<T> pending,
        string json = Reply,
        int status = 200
    )
    {
        await Respond(call, json, status);
        return await pending.WaitAsync(Deadline);
    }

    private static async Task Respond(
        HttpListenerContext call,
        string json = Reply,
        int status = 200
    )
    {
        call.Response.StatusCode = status;
        call.Response.ContentType = "application/json";
        byte[] payload = System.Text.Encoding.UTF8.GetBytes(json);
        call.Response.ContentLength64 = payload.Length;
        await call.Response.OutputStream.WriteAsync(payload);
        call.Response.Close();
    }

    private static async Task ExpectCancelled(Task<ChatResult> pending)
    {
        try
        {
            await pending.WaitAsync(Deadline);
            throw new Exception("Expected the provider request to respect Swarm interruption.");
        }
        catch (OperationCanceledException) { }
    }

    private static Task<ChatResult> Send(
        string baseUrl,
        string model,
        CancellationToken token = default,
        int timeout = 5,
        bool decisionSource = false,
        string provider = Local
    ) =>
        LLMAPICalls.MagicPromptPhoneHomeForGeneration(
            new ChatPrompt(
                new BackendSchema.MessageContent { Text = "Test request secret" },
                model
            ),
            null,
            token,
            decisionSource,
            Settings(baseUrl, provider, timeout)
        );

    private static JObject Request(string model, string text = "Test request secret") =>
        new()
        {
            ["modelId"] = model,
            ["messageContent"] = new JObject { ["text"] = text },
        };

    private static SettingsResult Settings(
        string baseUrl,
        string provider = Local,
        int timeout = 5
    ) =>
        new(
            true,
            new JObject
            {
                ["backend"] = provider,
                ["backends"] = new JObject
                {
                    [provider] = new JObject
                    {
                        ["baseurl"] = baseUrl,
                        ["timeout"] = timeout,
                        ["endpoints"] = new JObject
                        {
                            ["chat"] = "/v1/chat/completions",
                            ["models"] = "/v1/models",
                        },
                    },
                },
            }
        );

    private static async Task<JArray> Read() => Rows(await MagicPromptAPI.GetMagicPromptStats());

    private static async Task<JArray> Reset(string provider, string model) =>
        Rows(await MagicPromptAPI.ResetMagicPromptStats(provider, model));

    private static JArray Rows(JObject data)
    {
        Check(
            (bool?)data["success"] == true && data["models"] is JArray,
            $"Expected a successful stats response. Got {data}."
        );
        return (JArray)data["models"];
    }

    private static JToken Counts(
        JArray rows,
        string model,
        long completed = 0,
        long errors = 0,
        long skipCompleted = 0,
        long skipped = 0,
        string provider = Local
    )
    {
        JToken row = rows.SingleOrDefault(row =>
            (string)row["provider"] == provider && (string)row["model"] == model
        );
        Check(
            row != null
                && (long)row["completed"] == completed
                && (long)row["errors"] == errors
                && (long)row["skip_completed"] == skipCompleted
                && (long)row["skipped"] == skipped,
            $"Expected {provider}/{model} to have {completed} completed, {errors} errors, "
                + $"{skipCompleted} completed Skip If checks and {skipped} skips. Got {row}."
        );
        return row;
    }

    private static void Recent(JArray rows, string model, int completed, int skipped)
    {
        JToken row = rows.Single(entry =>
            (string)entry["provider"] == Local && (string)entry["model"] == model
        );
        Check(
            (int?)row["recent_skip_completed"] == completed
                && (int?)row["recent_skipped"] == skipped,
            $"Expected {model} to have {completed} recent eligible outcomes "
                + $"and {skipped} recent skips. Got {row}."
        );
    }

    private static void Check(bool condition, string failure)
    {
        if (!condition)
        {
            throw new Exception(failure);
        }
    }
}
