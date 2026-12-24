namespace AchieveAi.LmDotnetTools.LmCore.Http;

/// <summary>
///     An exception for an error a provider reported. Its message names only the provider's code and type: the
///     provider's own text can quote the user's prompt, and an exception message reaches logs and screens.
/// </summary>
public interface IProviderError
{
    /// <summary>The provider's error code, such as <c>context_length_exceeded</c>, or null.</summary>
    string? ErrorCode { get; }

    /// <summary>The provider's error type, such as <c>invalid_request_error</c>, or null.</summary>
    string? ErrorType { get; }

    /// <summary>
    ///     What the provider wrote, for code that must read it (to classify the failure). It may quote the user's
    ///     prompt: never log it. A method, not a property, so a logger that writes an exception's properties
    ///     does not pick it up.
    /// </summary>
    string? GetProviderText();
}
