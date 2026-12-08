using Hartsy.Extensions.MagicPromptExtension;
using Newtonsoft.Json.Linq;

internal static class PromptInspectorChecks
{
    public static void Run()
    {
        string prompt =
            "<Subject 1>\n<setvar[cast,false]:<Subject 1> in <Picture 1>>\n<mpprompt[MiniMax REF2VA]:<comment:aa> CAST: <var:cast> KEEP <Subject 1> in frame\nIDEA: <var:prompt>\n>";
        void Check(bool success, string message)
        {
            if (!success)
            {
                throw new Exception("Inspector: " + message);
            }
        }
        JObject result = PromptInspector.Inspect(prompt);
        Check(result["issues"].Count() == 1, "early close and stray final delimiter");
        var boundary = result["issues"][0];
        Check(
            prompt[(int)boundary["start"]..(int)boundary["end"]] == ">"
                && (int)boundary["opener"] == prompt.IndexOf("<mpprompt")
                && (int)boundary["related"]["start"] == prompt.Length - 1,
            "group the verified fix with the exact delimiter"
        );
        foreach (
            string ambiguous in new[]
            {
                "<mpprompt:keep <Subject 1> then stop",
                "<mpprompt:keep <Subject 1> then <mpprompt:another>\n>",
            }
        )
        {
            Check(
                PromptInspector.Inspect(ambiguous)["issues"][0]["related"] == null,
                "do not guess a closing line"
            );
        }

        string indented = prompt[..^1] + "  >  \n";
        var indentedClose = PromptInspector.Inspect(indented)["issues"][0]["related"];
        Check(
            (int)indentedClose["start"] == indented.LastIndexOf('>'),
            "preserve whitespace around the proposed fix"
        );
        JObject repaired = PromptInspector.Inspect(prompt + "</mpprompt>");
        Check(!repaired["issues"].Any(), "explicit close keeps literal references");
        var variable = repaired["pieces"]
            .Single(p =>
                (string)p["name"] == "var"
                && prompt[(int)p["start"]..(int)p["end"]] == "<var:prompt>"
            );
        Check((int)variable["depth"] == 1, "variable in repaired prompt");
        var header = PromptInspector.Inspect("<repeat[<var:count>]:<wc:folder/name>>");
        Check(
            !header["issues"].Any()
                && header["pieces"].Any(p => (string)p["name"] == "var" && (int)p["depth"] == 1),
            "nested header source range"
        );
        var filters = PromptInspector.Inspect("""<mpprompt[Describe]|"\","<var:literal>":ok>""");
        Check(
            !filters["issues"].Any() && !filters["pieces"].Any(p => (string)p["name"] == "var"),
            "filter text stays literal"
        );
        var unfinished = PromptInspector.Inspect(
            "<mpprompt:" + string.Concat(Enumerable.Repeat("<var:", 300))
        );
        Check(unfinished["issues"].Count() == 301, "deeply nested incomplete paste");
        foreach (
            string valid in new[]
            {
                "<mpprompt[Explicit;mplength=100]|model=upstage/solar-mini-4-5;print=false:ok>",
                "<mpprompt|print=true;model=\"local:8b\":ok>",
                "<mpprompt:>:( <8)>",
                @"<mpprompt:literal \> here>",
                "<mpprompt[; tone=\"a > b\"]:ok>",
                "<setvar[x,false]:<wc:folder/name>>",
                "a > b",
                "<mporiginal>",
            }
        )
        {
            Check(!PromptInspector.Inspect(valid)["issues"].Any(), valid);
        }

        foreach (
            string broken in new[]
            {
                "<mpprompt|print=maybe:x>",
                "<mpprompt|mode=x:y>",
                "<mpprompt:x",
                "<setvar[x]:<wc:foo>",
                "<var:x>>",
                "<repeat[<var:count]:hello>",
                "<mpprompt[bad:xx>",
                "<mpprompt[; x=]:ok>",
                "</mpprompt>",
            }
        )
        {
            Check(PromptInspector.Inspect(broken)["issues"].Any(), broken);
        }
    }
}
