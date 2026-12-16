namespace Schuly.Plugin.Moodle.Infrastructure
{
    /// <summary>The sign-in behind an account no longer works and the user has to sign in again.</summary>
    public sealed class MoodleSignInExpiredException(string message) : Exception(message);

    /// <summary>Moodle (or SchulyMicrosoft) refused a call. <see cref="Code"/> is Moodle's error code; the message is safe to show.</summary>
    public sealed class MoodleApiException(string code, string message) : Exception(message)
    {
        public string Code => code;
    }

    internal sealed class MoodleTokenInvalidException() : Exception("The Moodle token is no longer valid.");
}
