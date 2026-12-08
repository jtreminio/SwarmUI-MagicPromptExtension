using MagicPromptExtension.WebAPI;
using Newtonsoft.Json.Linq;

namespace MagicPromptExtension.Tests;

internal static class PromptInspectorChecks
{
    public static void Run()
    {
        string prompt =
            "<Subject 1>\n<setvar[cast,false]:<Subject 1> in <Picture 1>>\n"
            + "<mpprompt[MiniMax REF2VA]:<comment:aa> CAST: <var:cast> KEEP <Subject 1> in frame\n"
            + "IDEA: <var:prompt>\n>";
        void Check(bool success, string message)
        {
            if (!success)
            {
                throw new Exception("Inspector: " + message);
            }
        }
        PromptInspector.Result result = PromptInspector.Inspect(prompt);
        Check(result.Issues.Count == 1, "early close and stray final delimiter");
        PromptInspector.InspectionIssue boundary = result.Issues[0];
        Check(
            prompt[boundary.Start..boundary.End] == ">"
                && boundary.Opener == prompt.IndexOf("<mpprompt")
                && boundary.Related.Start == prompt.Length - 1,
            "group the verified fix with the exact delimiter"
        );
        JObject wireResult = MagicPromptAPI.InspectMagicPrompt(prompt).GetAwaiter().GetResult();
        JToken wireText = wireResult["pieces"][0];
        JToken wireBoundary = wireResult["issues"][0];
        Check(
            (bool)wireResult["success"]
                && (string)wireText["name"] == "Text"
                && wireText["body"] == null
                && (int)wireBoundary["body"] == boundary.Body
                && (int)wireBoundary["related"]["start"] == boundary.Related.Start
                && wireBoundary["related"]["opener"] == null,
            "keep omitted fields and nested ranges in the API response"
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
                PromptInspector.Inspect(ambiguous).Issues[0].Related == null,
                "do not guess a closing line"
            );
        }

        string indented = prompt[..^1] + "  >  \n";
        PromptInspector.InspectionIssue indentedClose = PromptInspector
            .Inspect(indented)
            .Issues[0]
            .Related;
        Check(
            indentedClose.Start == indented.LastIndexOf('>'),
            "preserve whitespace around the proposed fix"
        );
        PromptInspector.Result repaired = PromptInspector.Inspect(prompt + "</mpprompt>");
        Check(!repaired.Issues.Any(), "explicit close keeps literal references");
        PromptInspector.Piece variable = repaired.Pieces.Single(p =>
            p.Name == "var" && prompt[p.Start..p.End] == "<var:prompt>"
        );
        Check(variable.Depth == 1, "variable in repaired prompt");
        PromptInspector.Result header = PromptInspector.Inspect(
            "<repeat[<var:count>]:<wc:folder/name>>"
        );
        Check(
            !header.Issues.Any() && header.Pieces.Any(p => p.Name == "var" && p.Depth == 1),
            "nested header source range"
        );
        PromptInspector.Result filters = PromptInspector.Inspect(
            """<mpprompt[Describe]|"\","<var:literal>":ok>"""
        );
        Check(
            !filters.Issues.Any() && !filters.Pieces.Any(p => p.Name == "var"),
            "filter text stays literal"
        );
        PromptInspector.Result unfinished = PromptInspector.Inspect(
            "<mpprompt:" + string.Concat(Enumerable.Repeat("<var:", 300))
        );
        Check(unfinished.Issues.Count == 301, "deeply nested incomplete paste");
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
            Check(!PromptInspector.Inspect(valid).Issues.Any(), valid);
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
            Check(PromptInspector.Inspect(broken).Issues.Any(), broken);
        }
    }
}
