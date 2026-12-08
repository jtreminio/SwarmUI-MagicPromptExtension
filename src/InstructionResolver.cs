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
        );
    }

    internal static string Resolve(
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

    internal static string ResolveContent(
        InstructionSettingsView instructions,
        string instructionKey,
        T2IParamInput userInput,
        IReadOnlyDictionary<string, string> variables = null
    )
    {
        if (instructions == null)
        {
            return SubstituteVariables(instructionKey, userInput, variables);
        }

        if (string.IsNullOrWhiteSpace(instructionKey))
        {
            return SubstituteVariables(
                GetDefaultInstruction(instructions),
                userInput,
                variables
            );
        }

        var content =
            TryGetCustomInstructionByKey(instructions, instructionKey)
            ?? TryGetCustomInstructionByTitle(instructions, instructionKey)
            ?? TryGetBaseInstruction(instructions, instructionKey)
            ?? GetDefaultInstruction(instructions);
        return SubstituteVariables(content, userInput, variables);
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

    private static string GetDefaultInstruction(InstructionSettingsView instructions)
    {
        Logs.Debug(
            "MagicPromptExtension.InstructionResolver: using default \"prompt\" instruction"
        );
        return instructions.Prompt;
    }

    private static string TryGetCustomInstructionByKey(
        InstructionSettingsView instructions,
        string key
    )
    {
        CustomInstruction instruction = instructions.FindCustom(key);
        if (string.IsNullOrWhiteSpace(instruction?.Content))
        {
            return null;
        }

        Logs.Debug(
            "MagicPromptExtension.InstructionResolver: using custom instruction "
                + $"\"{instruction.Title}\" (matched by key)"
        );
        return instruction.Content;
    }

    private static string TryGetCustomInstructionByTitle(
        InstructionSettingsView instructions,
        string titleToMatch
    )
    {
        foreach (CustomInstruction instruction in instructions.CustomInstructions)
        {
            if (!string.Equals(instruction.Title, titleToMatch, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(instruction.Content))
            {
                continue;
            }

            Logs.Debug(
                "MagicPromptExtension.InstructionResolver: using custom instruction "
                    + $"\"{instruction.Title}\" (matched by title)"
            );
            return instruction.Content;
        }

        return null;
    }

    private static string TryGetBaseInstruction(InstructionSettingsView instructions, string key)
    {
        string baseContent = instructions.GetText(key);
        if (string.IsNullOrWhiteSpace(baseContent))
        {
            return null;
        }

        Logs.Debug($"MagicPromptExtension.InstructionResolver: using base instruction \"{key}\"");
        return baseContent;
    }
}
