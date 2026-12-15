namespace Errandesk.Server.Data;

/// <summary>
/// Instructions and tone the user adds to the assistant's system prompt. Turned-off instructions keep their text.
/// </summary>
public sealed class AssistantInstructionSettingsDocument
{
    public bool IsAdditionalInstructionsEnabled { get; set; }

    public string AdditionalInstructions { get; set; } = "";

    public bool IsToneEnabled { get; set; }

    public string ToneInstructions { get; set; } = "";
}
