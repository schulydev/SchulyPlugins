using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Moodle.Data;
using Schuly.Plugin.Moodle.Infrastructure;
using Schuly.Plugin.Shared;
using Schuly.Plugin.Shared.Provisioning;

namespace Schuly.Plugin.Moodle.Services
{
    /// <summary>Every 30 minutes: the student profile for each linked Moodle site, and the calendar events of the user's courses (deadlines, quizzes, course and personal events) into the agenda.</summary>
    public class MoodleSyncTask : IPluginBackgroundTask
    {
        public const string Success = "Success";
        public const string Failed = "Failed";
        public const string NeedsReconnect = "NeedsReconnect";
        private static readonly TimeSpan Past = TimeSpan.FromDays(30);
        private static readonly TimeSpan Ahead = TimeSpan.FromDays(365);

        public string Name => "Moodle Sync";
        public PluginSchedule Schedule => PluginSchedule.Every(TimeSpan.FromMinutes(30));

        public async Task ExecuteAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken)
        {
            using var scope = serviceProvider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MoodleDbContext>();
            var ids = await db.Accounts.Select(a => a.Id).ToListAsync(cancellationToken);
            foreach (var id in ids)
                await SyncAccountAsync(id, serviceProvider, cancellationToken);
        }

        public async Task SyncAccountAsync(Guid accountId, IServiceProvider serviceProvider, CancellationToken ct)
        {
            using var scope = serviceProvider.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<MoodleDbContext>();
            var logger = sp.GetRequiredService<ILogger<MoodleSyncTask>>();
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, ct);
            if (account is null) return;

            try
            {
                await SyncAsync(sp, account, ct);
                account.LastSyncStatus = Success;
                account.LastSyncError = null;
            }
            catch (MoodleSignInExpiredException ex)
            {
                account.LastSyncStatus = NeedsReconnect;
                account.LastSyncError = ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                account.LastSyncStatus = Failed;
                account.LastSyncError = ex is MoodleApiException ? ex.Message : MoodleLinkProvider.UnreachableMessage;
                logger.LogWarning("Moodle sync failed for account {Account} ({Error})", account.Id, ex is MoodleApiException api ? api.Code : ex.GetType().Name);
            }
            account.LastSyncAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }

        private static async Task SyncAsync(IServiceProvider sp, MoodleAccount account, CancellationToken ct)
        {
            var session = sp.GetRequiredService<MoodleSession>();
            var schoolData = sp.GetRequiredService<ISchoolData>();
            var instances = sp.GetRequiredService<MoodleInstances>();
            var logger = sp.GetRequiredService<ILogger<MoodleSyncTask>>();

            var info = await session.CallAsync(account, "core_webservice_get_site_info", null, ct);
            var schoolId = await schoolData.EnsureSchoolAsync(InstanceUrl.School(account.Site, instances.Find(account.Site)?.Name ?? MoodleText.Str(info, "sitename")), ct);
            var schoolUserId = await schoolData.EnsureStudentAsync(schoolId, account.ApplicationUserId, new StudentRecord { FirstName = MoodleText.Str(info, "firstname"), LastName = MoodleText.Str(info, "lastname") }, ct);
            account.SchoolUserId ??= schoolUserId;
            account.FullName = MoodleText.Str(info, "fullname") is { } name ? name[..Math.Min(name.Length, 200)] : account.FullName;

            var courses = MoodleText.Items(await session.CallAsync(account, "core_enrol_get_users_courses", [new("userid", account.MoodleUserId.ToString())], ct)).ToList();
            var courseNames = courses.Where(c => MoodleText.Long(c, "id") is not null).ToDictionary(c => MoodleText.Long(c, "id")!.Value, c => MoodleText.Str(c, "fullname") ?? MoodleText.Str(c, "shortname"));

            var now = DateTimeOffset.UtcNow;
            var parameters = new List<KeyValuePair<string, string>>
            {
                new("options[userevents]", "1"),
                new("options[siteevents]", "0"),
                new("options[timestart]", (now - Past).ToUnixTimeSeconds().ToString()),
                new("options[timeend]", (now + Ahead).ToUnixTimeSeconds().ToString()),
            };
            parameters.AddRange(courseNames.Keys.Select((id, i) => new KeyValuePair<string, string>($"events[courseids][{i}]", id.ToString())));
            var events = MoodleText.Items(await session.CallAsync(account, "core_calendar_get_calendar_events", parameters, ct), "events");

            var records = new List<AgendaRecord>();
            foreach (var e in events)
            {
                if (MoodleText.Long(e, "id") is not { } id || MoodleText.Time(e, "timestart") is not { } start || MoodleText.Str(e, "name") is not { Length: > 0 } title)
                    continue;
                var duration = MoodleText.Long(e, "timeduration") ?? 0;
                var course = MoodleText.Long(e, "courseid") is { } courseId && courseNames.TryGetValue(courseId, out var n) ? n : null;
                records.Add(new AgendaRecord(ExternalIds.Of("moodle-event", account.Site, id.ToString()), AgendaKind.Event, title, start, duration > 0 ? start.AddSeconds(duration) : null, course, MoodleText.Plain(MoodleText.Str(e, "description"), 2000)));
            }

            if (account.SchoolUserId is { } target && records.Count > 0)
            {
                var synced = await schoolData.SyncAgendaAsync(target, records, ct);
                if (synced.Added + synced.Updated > 0)
                    logger.LogInformation("Synced Moodle events for account {Account}: {Added} added, {Updated} updated", account.Id, synced.Added, synced.Updated);
            }
        }
    }
}
