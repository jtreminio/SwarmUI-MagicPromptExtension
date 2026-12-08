using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using SwarmUI.Utils;

namespace Hartsy.Extensions.MagicPromptExtension;

/// <summary>Reports UTF-16 source ranges without running prompt processors or expanding user content.</summary>
internal static class PromptInspector
{
    private static readonly Regex Name = new(@"\G<([a-zA-Z][\w-]*)", RegexOptions.Compiled);
    private static readonly Regex Literal = new(@"\G</?[a-zA-Z][^<>\r\n]*>", RegexOptions.Compiled);
    private static readonly Regex FilteredResponse = new(
        @"\G<mpresponse\|\s*(?:""[^""]+""\s*)(?:,\s*""[^""]+""\s*)*:",
        RegexOptions.IgnoreCase
    );

    private sealed record Frame(string Name, JObject Piece, int Close, int CloseLength);

    internal static JObject Inspect(string source)
    {
        JArray pieces = [],
            issues = [];
        Stack<Frame> stack = new();
        Dictionary<int, int> nestedEnds = null;
        int textStart = 0;
        int magicDepth = 0;
        int finalChar = source.AsSpan().TrimEnd().Length - 1;
        ReadOnlySpan<char> beforeFinal = source.AsSpan(0, Math.Max(0, finalChar));
        bool finalDelimiterLine =
            finalChar >= 0
            && source[finalChar] == '>'
            && beforeFinal[(beforeFinal.LastIndexOf('\n') + 1)..].IsWhiteSpace();
        JObject lastBoundary = null,
            trailingClose = null;
        void Flush(int end)
        {
            if (end > textStart && !source.AsSpan(textStart, end - textStart).IsWhiteSpace())
            {
                pieces.Add(
                    new JObject
                    {
                        ["name"] = "Text",
                        ["start"] = textStart,
                        ["end"] = end,
                        ["depth"] = stack.Count,
                    }
                );
            }
        }
        JObject Issue(int start, int end, string message)
        {
            JObject issue = new()
            {
                ["start"] = start,
                ["end"] = end,
                ["message"] = message,
            };
            issues.Add(issue);
            return issue;
        }

        for (int i = 0; i < source.Length; i++)
        {
            if (
                magicDepth > 0
                && source[i] == '\\'
                && i + 1 < source.Length
                && source[i + 1] is '<' or '>'
            )
            {
                i++;
                continue;
            }
            if (source[i] == '>')
            {
                if (magicDepth > 0 && PromptTagSyntax.IsGreaterThanEmote(source, i))
                {
                    continue;
                }

                if (!stack.TryPeek(out Frame current))
                {
                    // Comparisons in ordinary prose are literal. A loose delimiter on its own line is suspicious.
                    if (
                        i == textStart
                        || i == finalChar && finalDelimiterLine
                        || (i == 0 || source[i - 1] == '\n')
                            && (i + 1 == source.Length || source[i + 1] is '\r' or '\n')
                    )
                    {
                        trailingClose = Issue(
                            i,
                            i + 1,
                            "Unexpected > outside a tag. Check whether an earlier > closed it."
                        );
                    }

                    continue;
                }
                if (current.Name == "mpprompt" && current.Close != i)
                {
                    continue;
                }

                Flush(i);
                stack.Pop();
                i += current.CloseLength - 1;
                current.Piece["end"] = i + 1;
                textStart = i + 1;
                if (current.Name == "mpprompt")
                {
                    magicDepth--;
                }

                continue;
            }
            if (source[i] != '<')
            {
                continue;
            }

            Match nameMatch = Name.Match(source, i);
            string name = nameMatch.Groups[1].Value.ToLowerInvariant();
            if (
                magicDepth == 0
                && source.AsSpan(i).StartsWith("</mpprompt>", StringComparison.OrdinalIgnoreCase)
            )
            {
                Issue(i, i + "</mpprompt>".Length, "Closing </mpprompt> has no matching mpprompt.");
                i += "</mpprompt>".Length - 1;
                continue;
            }
            bool registered = nameMatch.Success && PromptTagSyntax.IsRegisteredPrefix(name);
            int afterName = i + nameMatch.Length;
            bool unknownTag =
                !registered
                && magicDepth == 0
                && nameMatch.Success
                && afterName < source.Length
                && source[afterName] is ':' or '[';
            if (unknownTag)
            {
                Issue(i, afterName, $"SwarmUI has no registered <{name}> tag.");
            }

            if (!registered && !unknownTag)
            {
                Match literal = Literal.Match(source, i);
                if (literal.Success)
                {
                    int last = i + literal.Length - 1;
                    if (
                        stack.TryPeek(out Frame enclosing)
                        && enclosing.Name == "mpprompt"
                        && enclosing.Close == last
                        && enclosing.CloseLength == 1
                    )
                    {
                        lastBoundary = Issue(last, last + 1, "mpprompt ends here");
                        lastBoundary["opener"] = enclosing.Piece["start"].DeepClone();
                        lastBoundary["body"] = enclosing.Piece["body"].DeepClone();
                        i = last - 1;
                    }
                    else if (magicDepth == 0)
                    {
                        i = last;
                    }
                }
                continue;
            }
            bool magic = name == "mpprompt";
            Match header = magic
                ? PromptTagSyntax.MppromptHeaderRegex.Match(source, i)
                : PromptTagSyntax.TagHeaderRegex.Match(source, i);
            if (name == "mpresponse" && !header.Success)
            {
                header = FilteredResponse.Match(source, i);
            }

            if (!header.Success || header.Index != i)
            {
                Issue(
                    i,
                    i + nameMatch.Length,
                    $"Malformed <{name}> header. Check the brackets, quotes and separator."
                );
                i += nameMatch.Length - 1;
                continue;
            }
            if (magic)
            {
                lastBoundary = null;
                try
                {
                    PromptTagOptions.FromHeader(header, indexNestedTags: true);
                }
                catch (SwarmReadableErrorException error)
                {
                    Issue(i, i + header.Length, error.Message);
                }
            }
            Flush(i);
            int body = i + header.Length;
            int closeLength = 1;
            int close = magic
                ? PromptTagSyntax.FindMppromptEnd(
                    source,
                    body,
                    out closeLength,
                    nestedEnds ??= PromptTagSyntax.IndexNestedTagEnds(source)
                )
                : -1;
            JObject piece = new()
            {
                ["name"] = name,
                ["start"] = i,
                ["body"] = body,
                ["end"] = source.Length,
                ["depth"] = stack.Count,
            };
            pieces.Add(piece);
            stack.Push(new(name, piece, close, closeLength));
            if (afterName < body && source[afterName] == '[')
            {
                // Headers may themselves contain expressions such as <repeat[<var:count>]:...>.
                // Quoted option values and post-filters can contain literal delimiters.
                Stack<int> headerParents = new();
                bool quoted = false;
                int bracketEnd = magic ? header.Groups[1].Index + header.Groups[1].Length : body;
                for (int pos = afterName + 1; pos < bracketEnd; pos++)
                {
                    if (source[pos] == '\\' && pos + 1 < bracketEnd)
                    {
                        pos++;
                        continue;
                    }
                    if (source[pos] == '"')
                    {
                        quoted = !quoted;
                        continue;
                    }
                    if (quoted || source[pos] != '<')
                    {
                        continue;
                    }

                    nestedEnds ??= PromptTagSyntax.IndexNestedTagEnds(source);
                    if (!nestedEnds.TryGetValue(pos, out int end))
                    {
                        continue;
                    }

                    Match child = PromptTagSyntax.TagHeaderRegex.Match(source, pos);
                    string childName = child.Groups[1].Value.ToLowerInvariant();
                    while (headerParents.TryPeek(out int parentEnd) && parentEnd <= pos)
                    {
                        headerParents.Pop();
                    }

                    if (end < 0 || end >= bracketEnd)
                    {
                        Issue(
                            pos,
                            pos + child.Length,
                            $"Missing closing > for <{childName}> in the {name} header."
                        );
                        end = bracketEnd - 1;
                    }
                    pieces.Add(
                        new JObject
                        {
                            ["name"] = childName,
                            ["start"] = pos,
                            ["body"] = pos + child.Length,
                            ["end"] = end + 1,
                            ["depth"] = stack.Count + headerParents.Count,
                        }
                    );
                    headerParents.Push(end);
                }
            }
            if (magic)
            {
                magicDepth++;
            }

            textStart = body;
            i = body - 1;
        }
        Flush(source.Length);
        foreach (Frame open in stack.Reverse())
        {
            Issue(
                (int)open.Piece["start"],
                (int)open.Piece["body"],
                $"Missing closing > for <{open.Name}>."
            );
        }

        if (lastBoundary != null && trailingClose != null)
        {
            int close = (int)trailingClose["start"];
            if (close > (int)lastBoundary["start"] && close == finalChar && finalDelimiterLine)
            {
                // Verify the proposed delimiter with the generation grammar before offering the edit.
                string candidate = source.Insert(close + 1, "</mpprompt>");
                int parsed = PromptTagSyntax.FindMppromptEnd(
                    candidate,
                    (int)lastBoundary["body"],
                    out int length,
                    PromptTagSyntax.IndexNestedTagEnds(candidate)
                );
                if (parsed == close && length > 1)
                {
                    trailingClose.Remove();
                    lastBoundary["related"] = trailingClose;
                }
            }
        }
        return new JObject
        {
            ["success"] = true,
            ["pieces"] = pieces,
            ["issues"] = issues,
        };
    }
}
