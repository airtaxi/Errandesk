namespace Errandesk.Contracts;

/// <summary>
/// Instructions the user adds to the assistant's system prompt. Turned-off instructions keep their text but are not sent to the model.
/// </summary>
/// <param name="IsAdditionalInstructionsEnabled">Whether <paramref name="AdditionalInstructions"/> are added to the system prompt.</param>
/// <param name="AdditionalInstructions">Additional instructions for how the assistant works and answers.</param>
/// <param name="IsToneEnabled">Whether <paramref name="ToneInstructions"/> are added to the system prompt.</param>
/// <param name="ToneInstructions">The tone and style in which the assistant writes.</param>
public sealed record AssistantInstructionSettings(bool IsAdditionalInstructionsEnabled, string AdditionalInstructions, bool IsToneEnabled, string ToneInstructions)
{
    /// <summary>The maximum length of each instruction text after <see cref="Normalize"/>.</summary>
    public const int MaximumLength = 20_000;

    /// <summary>The length up to which each instruction text is recommended; longer texts cost more with every request.</summary>
    public const int RecommendedMaximumLength = 4_000;

    /// <summary>The settings of a user who never changed them.</summary>
    public static AssistantInstructionSettings Default { get; } = new(false, "", false, "");

    /// <summary>The instruction text as the server stores it: <c>\n</c> line breaks, no surrounding white space, and an empty string for <see langword="null"/>.</summary>
    public static string Normalize(string? text) => (text ?? "").ReplaceLineEndings("\n").Trim();
}
