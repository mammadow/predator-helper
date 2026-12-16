namespace PredatorHelper.App.Infrastructure;

/// <summary>Describes a yes/no confirmation a view model wants before a risky action.</summary>
public sealed record ConfirmationRequest(
    string Title,
    string Message,
    string ConfirmLabel,
    bool IsDestructive = false,
    string CancelLabel = "Cancel",
    bool CancelIsDefault = false);

/// <summary>
/// View models expose <c>Func&lt;ConfirmationRequest, bool&gt;? Confirm</c>; windows wire it to the themed
/// <see cref="Views.ConfirmDialog"/>. When unset (unit tests, headless use) actions proceed directly.
/// </summary>
public static class UserPrompt
{
    public static bool Ask(Func<ConfirmationRequest, bool>? confirm, ConfirmationRequest request) =>
        confirm is null || confirm(request);
}
