namespace AuraMusic.Kernel.State;

/// <summary>What keeps the app from sharing or listening, already in words for the user.</summary>
public sealed class AuraProblem(string message) : Exception(message)
{
    /// <summary>
    /// What the screen says of <paramref name="exception"/>: its message when it is the app's own (what is off or
    /// refused, a phone running another version), else <paramref name="unexpected"/>, never the words of Android.
    /// </summary>
    public static string ReasonOf(Exception exception, string unexpected) =>
        exception is AuraProblem or InvalidDataException ? exception.Message : unexpected;
}
