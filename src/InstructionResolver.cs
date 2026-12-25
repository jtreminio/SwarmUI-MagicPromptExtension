using FreneticUtilities.FreneticExtensions;
using MagicPromptExtension.WebAPI;
using MagicPromptExtension.WebAPI.Models;
using SwarmUI.Text2Image;
using SwarmUI.Utils;

namespace MagicPromptExtension;

public static class InstructionResolver
{
    public static string Resolve(
        T2IParamInput userInput,
        string instructionId,
        T2IRegisteredParam<string> paramInstructions,
        IReadOnlyDictionary<string, string> variables = null
    )
    {
        return Resolve(
            GetInstructionsObject(),
            userInput,
            instructionId,
            paramInstructions,
            variables
        ).Content;
    }

    internal static (string Content, bool Json) Resolve(
        InstructionSettingsView instructions,
        T2IParamInput userInput,
        string instructionId,
        T2IRegisteredParam<string> paramInstructions,
        IReadOnlyDictionary<string, string> variables
    )
    {
        var instructionKey = GetInstructionKey(userInput, instructionId, paramInstructions);

        Logs.Debug(
            $"MagicPromptExtension.InstructionResolver: instructionId='{instructionId ?? "(null)"}', "
                + $"using='{instructionKey}'"
        );

        return ResolveContent(instructions, instructionKey, userInput, variables);
    }

    internal static (string Content, bool Json) ResolveContent(
        InstructionSettingsView instructions,
        string instructionKey,
        T2IParamInput userInput,
        IReadOnlyDictionary<string, string> variables = null
    )
    {
        if (instructions == null)
        {
            return (SubstituteVariables(instructionKey, userInput, variables), false);
        }

        if (!string.IsNullOrWhiteSpace(instructionKey))
        {
            var custom = instructions.FindCustom(instructionKey);
            if (string.IsNullOrWhiteSpace(custom?.Content))
            {
                custom = instructions.CustomInstructions.FirstOrDefault(item =>
                    string.Equals(item.Title, instructionKey, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(item.Content));
            }
            if (custom != null)
            {
                return (SubstituteVariables(custom.Content, userInput, variables), custom.Json);
            }
        }

        string key = string.IsNullOrWhiteSpace(instructionKey)
            || string.IsNullOrWhiteSpace(instructions.GetText(instructionKey))
            ? "prompt" : instructionKey;
        return (SubstituteVariables(instructions.GetText(key), userInput, variables),
            instructions.ExpectsJson(key));
    }

    /// <summary>
    /// Substitutes &lt;var:name&gt; tags in instructions with variable values from the prompt.
    /// Variables are set in the prompt using &lt;setvar[name]:value&gt; syntax.
    /// </summary>
    public static string SubstituteVariables(
        string instructions,
        T2IParamInput userInput,
        IReadOnlyDictionary<string, string> variables = null
    )
    {
        if (string.IsNullOrWhiteSpace(instructions) || !instructions.Contains("<var:"))
        {
            return instructions;
        }

        if (
            variables == null
            && userInput.ExtraMeta.TryGetValue("mp_variables", out object variablesObj)
        )
        {
            variables = variablesObj as IReadOnlyDictionary<string, string>;
        }
        if (variables == null || variables.Count == 0)
        {
            return instructions;
        }

        return FreneticUtilities.FreneticToolkit.StringConversionHelper.QuickSimpleTagFiller(
            instructions,
            "<",
            ">",
            tag =>
            {
                string prefix = tag.BeforeAndAfter(':', out string varName);
                if (prefix.ToLowerInvariant() != "var")
                {
                    return $"<{tag}>";
                }

                if (variables.TryGetValue(varName, out string value))
                {
                    Logs.Debug(
                        $"MagicPromptExtension.InstructionResolver: substituted <var:{varName}> "
                            + $"({value?.Length ?? 0} chars)"
                    );
                    return value;
                }

                Logs.Warning(
                    $"MagicPromptExtension.InstructionResolver: variable '{varName}' not found for substitution"
                );
                return $"<var:{varName}>";
            },
            false,
            0
        );
    }

    private static string GetInstructionKey(
        T2IParamInput userInput,
        string instructionId,
        T2IRegisteredParam<string> paramInstructions
    )
    {
        return !string.IsNullOrWhiteSpace(instructionId)
            ? instructionId
            : userInput.Get(paramInstructions);
    }

    private static InstructionSettingsView GetInstructionsObject() =>
        SessionSettings.ReadMagicPromptSettings().View?.Instructions;
}
