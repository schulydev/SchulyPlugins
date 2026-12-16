using System.Text.Json;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Moodle.Data;
using Schuly.Plugin.Moodle.Infrastructure;

namespace Schuly.Plugin.Moodle.Services
{
    /// <summary>Calls Moodle for an account with its stored token. A token Moodle no longer accepts is renewed through the linked Microsoft account once; a password account has to sign in again.</summary>
    public class MoodleSession(MoodleTokenStore tokens, MoodleApiClient api, MicrosoftMoodleClient microsoft, ILinkedAccounts linkedAccounts)
    {
        public const string PasswordExpiredMessage = "The Moodle sign-in has expired. Sign in again.";

        public async Task<JsonElement> CallAsync(MoodleAccount account, string function, IEnumerable<KeyValuePair<string, string>>? parameters, CancellationToken ct)
        {
            var token = tokens.Get(account.Id);
            if (token is not null)
            {
                try { return await api.CallAsync(account.Site, token, function, parameters, ct); }
                catch (MoodleTokenInvalidException) { }
            }

            if (account.MicrosoftAccountId is not { } microsoftAccountId)
                throw new MoodleSignInExpiredException(PasswordExpiredMessage);
            token = await TokenFromMicrosoftAsync(account.ApplicationUserId, microsoftAccountId, account.Site, ct);
            tokens.Set(account.Id, token);
            try { return await api.CallAsync(account.Site, token, function, parameters, ct); }
            catch (MoodleTokenInvalidException) { throw new MoodleSignInExpiredException(PasswordExpiredMessage); }
        }

        /// <summary>A Moodle token from the linked Microsoft account's session; the rotated session replaces the stored one.</summary>
        public async Task<string> TokenFromMicrosoftAsync(Guid userId, Guid microsoftAccountId, string site, CancellationToken ct)
        {
            var account = await linkedAccounts.GetAsync(userId, microsoftAccountId, ct);
            var cookies = account?.Provider == LinkedProviders.Microsoft ? await linkedAccounts.GetSecretAsync(userId, microsoftAccountId, LinkedSecrets.SessionCookies, ct) : null;
            if (string.IsNullOrEmpty(cookies))
                throw new MoodleSignInExpiredException(MicrosoftMoodleClient.ExpiredMessage);

            var result = await microsoft.TokenAsync(userId, site, cookies, ct);
            if (result.SessionCookiesJson is not null)
                await linkedAccounts.SetSecretAsync(userId, microsoftAccountId, LinkedSecrets.SessionCookies, result.SessionCookiesJson, ct);
            return result.Token;
        }
    }
}
