using System.Text;
using System.Text.Json;

namespace MagicPromptExtension;

internal static class JsonResponseRepair
{
    internal static string Repair(string response)
    {
        if (string.IsNullOrWhiteSpace(response)) return response;

        string candidate = response.Trim();
        int newline = candidate.IndexOf('\n');
        bool fenced = candidate.StartsWith("```", StringComparison.Ordinal)
            && candidate.EndsWith("```", StringComparison.Ordinal)
            && newline >= 3 && newline < candidate.Length - 3
            && candidate[3..newline].Trim().All(c => char.IsLetterOrDigit(c) || c is '-' or '_');
        if (fenced)
        {
            candidate = candidate[(newline + 1)..^3].Trim();
        }
        if (candidate.Length == 0 || candidate[0] is not ('{' or '[')) return response;

        // A non-final block lets the reader report open containers without treating EOF
        // as an error. Whitespace terminates a final number without completing a partial token.
        byte[] bytes = Encoding.UTF8.GetBytes(candidate + " ");
        var state = new JsonReaderState(new JsonReaderOptions { AllowTrailingCommas = true });
        var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state);
        Stack<char> closers = new();
        bool changed = false;
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                        closers.Push('}');
                        break;
                    case JsonTokenType.StartArray:
                        closers.Push(']');
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        closers.Pop();
                        int previous = (int)reader.TokenStartIndex - 1;
                        while ((char)bytes[previous] is ' ' or '\t' or '\n' or '\r') previous--;
                        if (bytes[previous] == ',')
                        {
                            bytes[previous] = (byte)' ';
                            changed = true;
                        }
                        break;
                }
            }

            if (reader.BytesConsumed != bytes.Length
                || reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject
                    or JsonTokenType.PropertyName)
                return response;

            if (!changed && closers.Count == 0 && !fenced) return response;
            if (changed) candidate = Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1);
            if (closers.Count > 0) candidate += new string(closers.ToArray());
            using var validated = JsonDocument.Parse(candidate);
            return candidate;
        }
        catch (JsonException)
        {
            return response;
        }
    }
}
