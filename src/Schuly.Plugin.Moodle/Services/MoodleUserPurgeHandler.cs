using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Moodle.Data;

namespace Schuly.Plugin.Moodle.Services
{
    /// <summary>Wipes this plugin's data for a deleted Schuly user: their Moodle accounts and vaulted tokens.</summary>
    public class MoodleUserPurgeHandler(MoodleDbContext db, MoodleTokenStore tokens, ILogger<MoodleUserPurgeHandler> logger) : IPluginEventHandler<PluginUserPurgeEvent>
    {
        public async Task HandleAsync(PluginUserPurgeEvent command, CancellationToken cancellationToken = default)
        {
            var accounts = await db.Accounts.Where(a => a.ApplicationUserId == command.ApplicationUserId).ToListAsync(cancellationToken);
            if (accounts.Count == 0)
                return;

            // Tokens go first: the vault can't be searched, so a retry only finds them through the account row.
            foreach (var account in accounts)
                tokens.Remove(account.Id);
            db.Accounts.RemoveRange(accounts);
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Purged {Count} Moodle account(s) for a deleted user", accounts.Count);
        }
    }
}
