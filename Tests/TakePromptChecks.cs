using Hartsy.Extensions.MagicPromptExtension;
using Newtonsoft.Json.Linq;
using SwarmUI.Text2Image;
using SwarmUI.Utils;
using SwarmUI.WebAPI;

internal static class TakePromptChecks
{
    internal static void Run()
    {
        int visualExecutions = 0;
        int sharedExecutions = 0;
        T2IPromptHandling.PromptTagProcessors["testvisualtake"] = (data, _) => $"{data} {++visualExecutions}";
        T2IPromptHandling.PromptTagProcessors["testsharedtake"] = (data, _) => $"{data} {++sharedExecutions}";
        T2IPromptHandling.PromptTagBasicProcessors["videoclip"] = (_, _) => throw new Exception("Section marker was parsed instead of retained.");
        JObject parameters = new() { ["disablellmrequest"] = true, ["seed"] = 5 };
        var handler = MagicPromptExtension.CreatePromptHandler();
        JObject Resolve(bool audio, string raw, JObject pending = null)
            => handler.ResolveTake(T2IAPI.RequestToParams(null, parameters), audio, raw, pending);

        const string prompt = """
            <setvar[voice,false]:<testsharedtake:warm>><mpprompt|print=false:shared <var:voice>>
            <mpprompt|print=false:visual <testvisualtake:shot>>
            <mpprompt|print=false:delivery <mpresponse:0>>
            <videoaudio><mpprompt| "delivery=softly":<mpresponse:2>>
            <audio>music
            <videoclip[0]:2-3><mpresponse:0> / <mpresponse:1> / <var:voice>
            """;
        JObject recording = Resolve(true, prompt);
        Equal("softly shared warm 1", recording["prompt"], "resolved audio");
        Equal(0, visualExecutions, "deferred visual call");
        Equal(1, sharedExecutions, "audio dependency executed once");
        JObject pending = (JObject)recording["pending"]!.DeepClone();
        JObject result = Resolve(false, prompt, pending);
        Equal("music", result["prompt"]!.ToString().Split("<audio>")[1].Split('<')[0].Trim(), "foreign section");
        Equal(true, result["prompt"]!.ToString().EndsWith("<videoclip[0]:2-3>shared warm 1 / visual shot 1 / warm 1"), "video replay");
        Equal(1, sharedExecutions, "video did not re-evaluate shared variable");
        result = Resolve(false, prompt, pending);
        Equal(true, result["prompt"]!.ToString().EndsWith("<videoclip[0]:2-3>shared warm 1 / visual shot 2 / warm 1"), "fresh video evaluation");
        Equal(true, JToken.DeepEquals(recording["pending"], pending), "pending remained immutable");

        Equal("nested", Resolve(true, "<videoaudio><repeat[1]:<mpprompt|print=true:nested>>")["prompt"], "pipe options inside a nested take");

        const string noAudio = "<mpprompt:<testvisualtake:unused>>\n<videoclip[0]>A";
        Equal("", Resolve(true, noAudio)["prompt"], "no recording directions");
        Equal(2, visualExecutions, "no section did no prompt work");
        try
        {
            Resolve(false, noAudio, pending);
            throw new Exception("Pending from an unrelated prompt was accepted.");
        }
        catch (SwarmReadableErrorException)
        {
        }

        const string nativeTags = """
            <setvar[voice,false]:shared><mpprompt|print=false:<var:voice>>
            <videoaudio><mpresponse:0>
            <videoclip[0]><lora:Speaking:0.8><preset:Shot><param[cfgscale]:3>
            <setvar[voice,false]:<testvisualtake:late>><mporiginal>
            """;
        JObject nativeAudio = Resolve(true, nativeTags);
        Equal("shared", nativeAudio["prompt"], "nearest preceding shared setter");
        Equal(2, visualExecutions, "later same-name setter deferred");
        string nativeVideo = (string)Resolve(false, nativeTags, (JObject)nativeAudio["pending"])["prompt"];
        Equal(true, nativeVideo.Contains("<lora:Speaking:0.8><preset:Shot><param[cfgscale]:3>"), "native conditioning retained");
        Equal(true, nativeVideo.EndsWith("shared"), "first source text retained for mporiginal");
        Equal(3, visualExecutions, "later visual assignment executed on video");

        const string scopedShared = """
            <setvar[voice,false]:first><mpprompt|print=false:<var:voice>>
            <videoaudio><setvar[voice,false]:second><mpresponse:0> / <var:voice>
            """;
        Equal("first / second", Resolve(true, scopedShared)["prompt"], "shared call kept variables from its own source position");

        const string shadowed = """
            <setvar[voice,false]:<testvisualtake:shadowed>>
            <videoaudio><mpprompt[; voice="local"]:<var:voice>>
            """;
        Equal("local", Resolve(true, shadowed)["prompt"], "local assignment shadows the outer declaration");
        Equal(3, visualExecutions, "shadowed declaration did not execute");

        const string conditional = "<random:<mpprompt:possible>|unused><videoaudio><mpprompt:ignore <mpresponse:2>><mpprompt:later>";
        Equal("ignore [ERROR: mpresponse:2 not yet available]later", Resolve(true, conditional)["prompt"], "forward reference did not hoist a source tag");
        ExpectError(() => Resolve(true, "<repeat[2]:<mpprompt:ambiguous>><videoaudio><mpresponse:0>"), "nested in another prompt tag");
        ExpectError(() => Resolve(true, "<videoaudio><repeat[2]:<mpprompt:ambiguous>>"), "expanded tag #0 more than once");

        const string dynamicNative = """
            <setvar[cfg,false]:4.5><setvar[style,false]:Conversational>
            <videoaudio><var:style>
            <videoclip[0]><param[cfgscale]:<var:cfg>><lora:<var:style>:<random:0.7>>
            """;
        JObject nativePending = (JObject)Resolve(true, dynamicNative)["pending"];
        string generationPrompt = (string)Resolve(false, dynamicNative, nativePending)["prompt"];
        Equal("<videoclip[0]><param[cfgscale]:4.5><lora:Conversational:0.7>", generationPrompt, "native effects retained with resolved arguments");
        T2IPromptHandling.PromptTagBasicProcessors["videoclip"] = (_, context) => { context.SectionID = 12; return "<videoclip//cid=12>"; };
        var coreLora = T2IPromptHandling.PromptTagPostProcessors["lora"];
        var appliedLora = new List<(int, string)>();
        T2IPromptHandling.PromptTagPostProcessors["lora"] = (data, context) => { appliedLora.Add((context.SectionID, data)); return ""; };
        var nativeInput = new T2IParamInput(null);
        nativeInput.Set(T2IParamTypes.Prompt, generationPrompt);
        nativeInput.PreparsePromptLikes();
        T2IPromptHandling.PromptTagPostProcessors["lora"] = coreLora;
        Equal(4.5, nativeInput.Get(T2IParamTypes.CFGScale, -1, sectionId: 12, includeBase: false), "native phase applied the core sectional parameter");
        Equal((12, "Conversational:0.7"), appliedLora.Single(), "native phase applied lora in the correct section");

        ExpectError(() => Resolve(true, "<setmacro[shared,false]:external><videoaudio><macro:shared>"), "could not resolve a macro");
        Equal("local", Resolve(true, "<videoaudio><setmacro[voice,false]:local><macro:voice>")["prompt"], "same-phase macro");
        JObject macroAudio = Resolve(true, "<videoaudio><setmacro[voice,false]:local><videoclip[0]><macro:voice>");
        ExpectError(() => Resolve(false, "<videoaudio><setmacro[voice,false]:local><videoclip[0]><macro:voice>", (JObject)macroAudio["pending"]),
            "could not resolve a macro");

        JObject forged = (JObject)pending.DeepClone();
        ((JObject)forged["responses"])["999"] = "nonexistent";
        ExpectError(() => Resolve(false, prompt, forged), "audio prompt state is invalid");

        T2IPromptHandling.PromptTagProcessors.Remove("testvisualtake");
        T2IPromptHandling.PromptTagProcessors.Remove("testsharedtake");
        T2IPromptHandling.PromptTagBasicProcessors.Remove("videoclip");
        Console.WriteLine("Phased take prompt checks passed.");
    }

    private static void ExpectError(Action operation, string expected)
    {
        try
        {
            operation();
        }
        catch (SwarmReadableErrorException error) when (error.Message.Contains(expected, StringComparison.Ordinal))
        {
            return;
        }
        throw new Exception($"Expected a take resolution error containing '{expected}'.");
    }

    private static void Equal(object expected, object actual, string name)
    {
        object value = actual is JValue token ? token.Value : actual;
        if (!Equals(expected, value))
        {
            throw new Exception($"{name}: expected '{expected}', got '{value}'");
        }
    }
}
