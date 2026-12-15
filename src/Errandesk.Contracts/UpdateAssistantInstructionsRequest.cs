using System.Text.Json.Serialization;

namespace Errandesk.Contracts;

/// <summary>
/// Changes the signed-in user's assistant instructions. Only specified properties change.
/// </summary>
public sealed record UpdateAssistantInstructionsRequest
{
    /// <summary>Whether the additional instructions are added to the assistant's system prompt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Optional<bool> IsAdditionalInstructionsEnabled { get; init; }

    /// <summary>Additional instructions for the assistant, at most <see cref="AssistantInstructionSettings.MaximumLength"/> characters after <see cref="AssistantInstructionSettings.Normalize"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Optional<string> AdditionalInstructions { get; init; }

    /// <summary>Whether the tone instructions are added to the assistant's system prompt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Optional<bool> IsToneEnabled { get; init; }

    /// <summary>The tone in which the assistant writes, at most <see cref="AssistantInstructionSettings.MaximumLength"/> characters after <see cref="AssistantInstructionSettings.Normalize"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Optional<string> ToneInstructions { get; init; }
}
