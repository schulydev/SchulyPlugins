using Schuly.Plugin.Abstractions;

namespace Schuly.Plugin.Moodle.Services
{
    /// <summary>The Moodle web service token of each account, in this plugin's encrypted vault.</summary>
    public sealed class MoodleTokenStore(IPluginVault vault)
    {
        private static string Key(Guid accountId) => $"token:{accountId}";

        public string? Get(Guid accountId) => vault.TryGet(Key(accountId), out var token) && !string.IsNullOrEmpty(token) ? token : null;

        public void Set(Guid accountId, string token) => vault.Set(Key(accountId), token);

        public bool Has(Guid accountId) => vault.Contains(Key(accountId));

        public void Remove(Guid accountId) => vault.Remove(Key(accountId));
    }
}
