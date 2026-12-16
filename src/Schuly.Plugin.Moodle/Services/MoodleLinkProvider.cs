using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Abstractions.Linking;
using Schuly.Plugin.Moodle.Data;
using Schuly.Plugin.Moodle.Infrastructure;

namespace Schuly.Plugin.Moodle.Services
{
    /// <summary>Runs the first sync after a link in the background, in a fresh scope from the plugin's root provider.</summary>
    public sealed class MoodleSyncLauncher(IServiceProvider root, MoodleSyncTask syncTask, ILogger<MoodleSyncLauncher> logger)
    {
        private readonly ConcurrentDictionary<Guid, Task> running = new();

        public bool IsRunning(Guid accountId) => running.ContainsKey(accountId);

        public void Launch(Guid accountId)
        {
            running.GetOrAdd(accountId, id => Task.Run(async () =>
            {
                try { await syncTask.SyncAccountAsync(id, root, CancellationToken.None); }
                catch (Exception ex) { logger.LogWarning("Initial Moodle sync failed for {AccountId} ({Error})", id, ex.GetType().Name); }
                finally { running.TryRemove(id, out _); }
            }));
        }
    }

    /// <summary>Links Moodle accounts: the site, then the linked Microsoft account or Moodle's own username and password, depending on how the site signs in.</summary>
    public class MoodleLinkProvider(MoodleDbContext db, MoodleInstances instances, MoodleApiClient api, MoodleSession session, MoodleTokenStore tokens, ILinkedAccounts linkedAccounts, MoodleSyncLauncher launcher, ILogger<MoodleLinkProvider> logger) : ILinkProvider
    {
        public const string ProviderId = "moodle";
        public const string FlowId = "moodle";
        public const string SiteStep = "site";
        public const string MicrosoftStep = "microsoft-account";
        public const string CredentialsStep = "credentials";
        public const string LinkedAction = "linked";
        public const string LinkNewOption = "link-new";
        public const string ExpiredDetail = "Sign-in expired, sign in again";
        public const string UnreachableMessage = "Moodle could not be reached. Try again later.";
        public const string WrongLoginMessage = "The username or password is wrong.";
        private static readonly TimeSpan NewAccountSyncWindow = TimeSpan.FromMinutes(10);

        private sealed record State(string Site);

        public LinkProviderDescriptor Descriptor { get; } = new()
        {
            Id = ProviderId,
            DisplayName = "Moodle",
            Description = "Courses, assignments and deadlines from your school's Moodle.",
            Icon = new LinkIcon { Lucide = "book-marked" },
            SortOrder = 2,
            Flows = [new LinkFlowDescriptor { Id = FlowId, Label = "Moodle", Platforms = LinkPlatforms.All }],
            Capabilities = [new ProviderCapability("school_data", "School data", "graduation-cap", null)],
        };

        public async Task<LinkStepResult> StartAsync(LinkStartContext context, CancellationToken cancellationToken = default)
        {
            if (context.FlowId != FlowId)
                return LinkStepResult.Fail("Unknown sign-in flow.");
            if (instances.All.Count == 0)
                return LinkStepResult.Fail("No Moodle sites are set up on this server.");

            if (context.ReauthAccountId is not null)
            {
                var account = Guid.TryParse(context.ReauthAccountId, out var id)
                    ? await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id && a.ApplicationUserId == context.ApplicationUserId, cancellationToken)
                    : null;
                var site = instances.Find(account?.Site);
                return site is null ? LinkStepResult.Fail("That account could not be found.") : await MethodStepAsync(context.ApplicationUserId, site, null, cancellationToken);
            }

            return instances.All.Count == 1 ? await MethodStepAsync(context.ApplicationUserId, instances.All[0], null, cancellationToken) : new LinkStepResult(SiteForm(null), null);
        }

        public async Task<LinkStepResult> SubmitAsync(LinkSubmitContext context, CancellationToken cancellationToken = default)
        {
            if (context.Action == LinkStepValidator.CancelAction)
                return LinkStepResult.Fail("The sign-in was cancelled.");

            if (context.StepId == SiteStep)
            {
                var chosen = instances.Find(Value(context.Values, "site"));
                return chosen is null ? new LinkStepResult(SiteForm("Pick one of the listed Moodle sites."), null) : await MethodStepAsync(context.ApplicationUserId, chosen, null, cancellationToken);
            }

            var state = ReadState(context.State);
            var site = instances.Find(state?.Site);
            if (site is null)
                return LinkStepResult.Fail("The sign-in expired. Start again.");

            switch (context.StepId)
            {
                case MicrosoftStep when site.SignIn == MoodleSignIn.Microsoft:
                    {
                        var selected = Value(context.Values, LinkStepValidator.SelectValueKey);
                        if (context.Action is LinkStepValidator.RefreshAction or LinkedAction || selected == LinkNewOption || !Guid.TryParse(selected, out var microsoftId))
                            return await MicrosoftSelectAsync(context.ApplicationUserId, site, null, cancellationToken);
                        try
                        {
                            var token = await session.TokenFromMicrosoftAsync(context.ApplicationUserId, microsoftId, site.Url, cancellationToken);
                            return await SaveAsync(context.ApplicationUserId, site, token, microsoftId, cancellationToken);
                        }
                        catch (MoodleSignInExpiredException ex) { return await MicrosoftSelectAsync(context.ApplicationUserId, site, ex.Message, cancellationToken, microsoftId); }
                        catch (MoodleApiException ex) { return await MicrosoftSelectAsync(context.ApplicationUserId, site, ex.Message, cancellationToken); }
                        catch (HttpRequestException ex) { logger.LogWarning("Moodle link via Microsoft failed ({Error})", ex.GetType().Name); return await MicrosoftSelectAsync(context.ApplicationUserId, site, UnreachableMessage, cancellationToken); }
                    }
                case CredentialsStep when site.SignIn == MoodleSignIn.Password:
                    {
                        var username = Value(context.Values, "username")?.Trim();
                        var password = Value(context.Values, "password");
                        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
                            return new LinkStepResult(CredentialsForm(site, "Enter your username and password."), WriteState(site));
                        try
                        {
                            var token = await api.LoginAsync(site.Url, username, password, cancellationToken);
                            return token is null ? new LinkStepResult(CredentialsForm(site, WrongLoginMessage), WriteState(site)) : await SaveAsync(context.ApplicationUserId, site, token, null, cancellationToken);
                        }
                        catch (MoodleApiException ex) { return new LinkStepResult(CredentialsForm(site, ex.Message), WriteState(site)); }
                        catch (HttpRequestException ex) { logger.LogWarning("Moodle password link failed ({Error})", ex.GetType().Name); return new LinkStepResult(CredentialsForm(site, UnreachableMessage), WriteState(site)); }
                    }
                default:
                    return LinkStepResult.Fail("Unexpected step.");
            }
        }

        public Task<LinkStepResult> PollAsync(LinkPollContext context, CancellationToken cancellationToken = default) => Task.FromResult(LinkStepResult.Fail("This step does not poll."));

        public async Task<IReadOnlyList<LinkedAccountSummary>> ListAccountsAsync(Guid applicationUserId, CancellationToken cancellationToken = default)
        {
            var accounts = await db.Accounts.AsNoTracking().Where(a => a.ApplicationUserId == applicationUserId).OrderBy(a => a.CreatedAt).ToListAsync(cancellationToken);
            return accounts.Select(a =>
            {
                var (status, message) = StatusOf(a);
                return new LinkedAccountSummary(a.Id.ToString(), TitleOf(a), a.FullName, status, Utc(a.CreatedAt), message, a.LastSyncAt is { } at ? Utc(at) : null) { SchoolUserId = a.SchoolUserId };
            }).ToList();
        }

        public async Task<bool> UnlinkAsync(Guid applicationUserId, string accountId, CancellationToken cancellationToken = default)
        {
            if (!Guid.TryParse(accountId, out var id))
                return false;
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id && a.ApplicationUserId == applicationUserId, cancellationToken);
            if (account is null)
                return false;
            tokens.Remove(id);
            db.Accounts.Remove(account);
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }

        public string TitleOf(MoodleAccount account) => instances.Find(account.Site)?.Name ?? new Uri(account.Site).Host;

        private async Task<LinkStepResult> SaveAsync(Guid userId, MoodleInstance site, string token, Guid? microsoftAccountId, CancellationToken ct)
        {
            JsonElement info;
            try { info = await api.CallAsync(site.Url, token, "core_webservice_get_site_info", null, ct); }
            catch (MoodleTokenInvalidException) { return LinkStepResult.Fail("Moodle did not accept the sign-in. Try again."); }

            var moodleUserId = MoodleText.Long(info, "userid");
            if (moodleUserId is null or <= 0)
                return LinkStepResult.Fail("Moodle did not say who signed in. Try again.");

            var account = await db.Accounts.FirstOrDefaultAsync(a => a.ApplicationUserId == userId && a.Site == site.Url, ct);
            if (account is null)
            {
                account = new MoodleAccount { ApplicationUserId = userId, Site = site.Url };
                db.Accounts.Add(account);
            }
            account.MoodleUserId = (int)moodleUserId.Value;
            account.FullName = Cap(MoodleText.Str(info, "fullname"), 200);
            account.MicrosoftAccountId = microsoftAccountId;
            account.LastSyncStatus = null;
            account.LastSyncError = null;
            account.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            tokens.Set(account.Id, token);
            launcher.Launch(account.Id);
            return LinkStepResult.Done(account.Id.ToString(), site.Name);
        }

        private async Task<LinkStepResult> MethodStepAsync(Guid userId, MoodleInstance site, string? error, CancellationToken ct) =>
            site.SignIn == MoodleSignIn.Microsoft ? await MicrosoftSelectAsync(userId, site, error, ct) : new LinkStepResult(CredentialsForm(site, error), WriteState(site));

        private async Task<LinkStepResult> MicrosoftSelectAsync(Guid userId, MoodleInstance site, string? error, CancellationToken ct, Guid? expiredId = null)
        {
            var linked = await linkedAccounts.ListAsync(userId, LinkedProviders.Microsoft, ct);
            var options = new List<LinkOption>();
            foreach (var a in linked)
            {
                var expired = a.Id == expiredId || string.IsNullOrEmpty(await linkedAccounts.GetSecretAsync(userId, a.Id, LinkedSecrets.SessionCookies, ct));
                options.Add(expired
                    ? new LinkOption(a.Id.ToString(), a.DisplayName ?? a.Email, ExpiredDetail) { LinkProviderId = LinkedProviders.Microsoft }
                    : new LinkOption(a.Id.ToString(), a.DisplayName ?? a.Email, a.Email));
            }
            options.Add(new LinkOption(LinkNewOption, "Link a new Microsoft account") { LinkProviderId = LinkedProviders.Microsoft });
            var step = new LinkStep
            {
                Id = MicrosoftStep,
                Kind = LinkStepKind.Select,
                Title = $"Sign in to {site.Name}",
                Description = "This Moodle signs in with Microsoft. Pick a linked account or link a new one.",
                Error = error,
                Options = options,
                Actions = [new LinkAction(LinkedAction, "I linked an account")],
                SubmitLabel = "Continue",
            };
            return new LinkStepResult(step, WriteState(site));
        }

        private LinkStep SiteForm(string? error) => new()
        {
            Id = SiteStep,
            Kind = LinkStepKind.Form,
            Title = "Choose your Moodle",
            Error = error,
            SubmitLabel = "Continue",
            Fields =
            [
                new LinkField { Key = "site", Label = "Moodle", Type = LinkFieldType.Select, Options = instances.All.Select(i => new LinkOption(i.Url, i.Name, new Uri(i.Url).Host)).ToList() },
            ],
        };

        private static LinkStep CredentialsForm(MoodleInstance site, string? error) => new()
        {
            Id = CredentialsStep,
            Kind = LinkStepKind.Form,
            Title = $"Sign in to {site.Name}",
            Description = "Your Moodle username and password. They go to Moodle once; Schuly keeps only the sign-in Moodle gives back.",
            Error = error,
            SubmitLabel = "Sign in",
            Fields =
            [
                new LinkField { Key = "username", Label = "Username", Type = LinkFieldType.Text },
                new LinkField { Key = "password", Label = "Password", Type = LinkFieldType.Password, Secret = true },
            ],
        };

        private (LinkedAccountStatus Status, string? Message) StatusOf(MoodleAccount account)
        {
            if (!tokens.Has(account.Id) || account.LastSyncStatus == MoodleSyncTask.NeedsReconnect)
                return (LinkedAccountStatus.Expired, account.LastSyncError ?? "The sign-in expired. Sign in again.");
            if (launcher.IsRunning(account.Id) || (account.LastSyncAt is null && DateTime.UtcNow - account.UpdatedAt < NewAccountSyncWindow))
                return (LinkedAccountStatus.Syncing, null);
            if (account.LastSyncStatus == MoodleSyncTask.Failed)
                return (LinkedAccountStatus.Error, account.LastSyncError ?? "The last sync failed.");
            return (LinkedAccountStatus.Ok, null);
        }

        private static string WriteState(MoodleInstance site) => JsonSerializer.Serialize(new State(site.Url));

        private static State? ReadState(string? json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonSerializer.Deserialize<State>(json); }
            catch (JsonException) { return null; }
        }

        private static string? Cap(string? value, int max) => value is null || value.Length <= max ? value : value[..max];

        private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

        private static string? Value(IReadOnlyDictionary<string, string> values, string key) => values.TryGetValue(key, out var v) ? v : null;
    }
}
