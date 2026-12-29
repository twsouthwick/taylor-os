namespace TayOs.Components.Panes.Agents;

/// <summary>A field of the agent editor that failed validation, keyed by <see cref="AgentEditorValidation"/>'s field keys.</summary>
public sealed record AgentEditorError(string Field, string Message);

/// <summary>Checks an agent draft before it's saved, so the editor can point at each invalid field. Saving validates again.</summary>
internal static class AgentEditorValidation
{
    public const int MaxTitle = 160;
    public const int MaxInstructions = 16_000;
    public const int MaxSource = 512;
    public const int MaxTools = 16;
    public const string Title = "title";
    public const string Instructions = "instructions";

    public static string Tool(string id) => $"tool:{id}";

    public static IReadOnlyList<AgentEditorError> Validate(PrivateAgentsPage page, PrivateAgentDraft draft)
    {
        List<AgentEditorError> errors = [];
        var title = draft.Title.Trim();
        if (title.Length == 0)
        {
            errors.Add(new(Title, "Enter an agent name."));
        }
        else if (title.Length > MaxTitle)
        {
            errors.Add(new(Title, $"Use at most {MaxTitle} characters for the agent name."));
        }
        if (string.IsNullOrWhiteSpace(draft.Instructions))
        {
            errors.Add(new(Instructions, "Describe what this agent should do."));
        }
        else if (draft.Instructions.Length > MaxInstructions)
        {
            errors.Add(new(Instructions, $"Use at most {MaxInstructions:N0} characters for the instructions."));
        }
        foreach (var tool in draft.Tools)
        {
            var choice = page.Tools.FirstOrDefault(item => item.Id == tool.Id);
            if (choice is null)
            {
                errors.Add(new(Tool(tool.Id), $"{tool.Id} is no longer installed. Remove it before saving."));
            }
            else if (tool.Required && string.IsNullOrWhiteSpace(tool.Source))
            {
                errors.Add(new(Tool(tool.Id), $"Choose a source for {choice.Label}, or turn off Require a source to run."));
            }
            // Picker values can be longer serialized targets; only typed plugin source keys have this limit.
            else if (choice.IsNamed && tool.Source is { Length: > MaxSource })
            {
                errors.Add(new(Tool(tool.Id), $"Use at most {MaxSource} characters for the {choice.Label} source key."));
            }
        }
        return errors;
    }
}
