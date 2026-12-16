using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Moodle;
using Schuly.Plugin.Moodle.Data;
using Schuly.Plugin.Moodle.Infrastructure;
using Schuly.Plugin.Moodle.Services;

namespace Schuly.Plugin.Purge.Tests
{
    public class MoodlePurgeTests
    {
        private const string Site = "https://moodle.example.ch";

        private sealed class FakeMoodle : MoodleApiClient
        {
            public readonly List<string> Calls = [];
            public override Task<JsonElement> CallAsync(string site, string token, string function, IEnumerable<KeyValuePair<string, string>>? parameters, CancellationToken ct)
            {
                Calls.Add(function);
                var json = function switch
                {
                    "core_webservice_get_site_info" => """{"userid": 7, "fullname": "Alex Muster", "firstname": "Alex", "lastname": "Muster", "sitename": "Moodle"}""",
                    "core_enrol_get_users_courses" => """[{"id": 3, "fullname": "Mathematik", "shortname": "MA"}]""",
                    "core_calendar_get_calendar_events" => """{"events": [{"id": 11, "name": "Serie 4 ist fällig", "courseid": 3, "timestart": 1798000000, "timeduration": 0, "description": "<p>Aufgaben <b>1-5</b></p>"}, {"id": 12, "name": "", "timestart": 1798000000}]}""",
                    _ => "{}",
                };
                return Task.FromResult(JsonDocument.Parse(json).RootElement.Clone());
            }
        }

        private sealed class CapturingSchoolData : ISchoolData
        {
            public readonly List<AgendaRecord> Agenda = [];
            public Task<Guid> EnsureSchoolAsync(SchoolRecord school, CancellationToken cancellationToken = default) => Task.FromResult(Guid.NewGuid());
            public Task<Guid> EnsureStudentAsync(Guid schoolId, Guid applicationUserId, StudentRecord student, CancellationToken cancellationToken = default) => Task.FromResult(Guid.NewGuid());
            public Task<SyncResult> SyncAgendaAsync(Guid schoolUserId, IReadOnlyCollection<AgendaRecord> entries, CancellationToken cancellationToken = default) { Agenda.AddRange(entries); return Task.FromResult(new SyncResult(entries.Count, 0)); }
            public Task<SyncResult> SyncGradesAsync(Guid schoolUserId, IReadOnlyCollection<GradeRecord> grades, CancellationToken cancellationToken = default) => Task.FromResult(new SyncResult(0, 0));
            public Task<SyncResult> SyncAbsencesAsync(Guid schoolUserId, IReadOnlyCollection<AbsenceRecord> absences, CancellationToken cancellationToken = default) => Task.FromResult(new SyncResult(0, 0));
            public Task<SyncResult> SyncDocumentsAsync(Guid schoolUserId, IReadOnlyCollection<DocumentRecord> documents, CancellationToken cancellationToken = default) => Task.FromResult(new SyncResult(0, 0));
            public Task<SyncResult> SyncSemesterReportsAsync(Guid schoolUserId, IReadOnlyCollection<SemesterReportRecord> reports, CancellationToken cancellationToken = default) => Task.FromResult(new SyncResult(0, 0));
            public Task<IReadOnlySet<string>> GetDocumentIdsAsync(Guid schoolUserId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());
        }

        private static (ServiceProvider Provider, FakeVault Vault, FakeMoodle Moodle, CapturingSchoolData School) Start()
        {
            var services = new ServiceCollection();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Moodle:Instances:0:Url"] = Site, ["Moodle:Instances:0:Name"] = "School Moodle" }).Build();
            services.AddSingleton<IConfiguration>(configuration);
            new MoodlePlugin().ConfigureServices(services, new PluginServiceContext("Host=unused", configuration));
            var vault = new FakeVault();
            services.AddHostServices<MoodleDbContext>(vault, new FakeSchoolData());
            var school = new CapturingSchoolData();
            services.AddSingleton<ISchoolData>(school);
            var moodle = new FakeMoodle();
            services.AddSingleton<MoodleApiClient>(moodle);
            return (services.BuildServiceProvider(), vault, moodle, school);
        }

        private static async Task<Guid> LinkAsync(IServiceProvider provider, Guid owner)
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MoodleDbContext>();
            var account = new MoodleAccount { ApplicationUserId = owner, Site = Site, MoodleUserId = 7 };
            db.Accounts.Add(account);
            await db.SaveChangesAsync();
            scope.ServiceProvider.GetRequiredService<MoodleTokenStore>().Set(account.Id, $"token-{owner}");
            return account.Id;
        }

        private static async Task PurgeAsync(IServiceProvider provider, Guid owner)
        {
            using var scope = provider.CreateScope();
            foreach (var handler in scope.ServiceProvider.GetServices<IPluginEventHandler<PluginUserPurgeEvent>>())
                await handler.HandleAsync(new PluginUserPurgeEvent(owner));
        }

        [Test]
        public async Task Purge_removes_the_users_accounts_and_tokens()
        {
            var (provider, vault, _, _) = Start();
            var owner = Guid.NewGuid();
            await LinkAsync(provider, owner);
            var kept = await LinkAsync(provider, Guid.NewGuid());

            await PurgeAsync(provider, owner);

            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MoodleDbContext>();
            await Assert.That(await db.Accounts.Select(a => a.Id).ToListAsync()).IsEquivalentTo(new[] { kept });
            await Assert.That(vault.Keys).IsEquivalentTo(new[] { $"token:{kept}" });
        }

        [Test]
        public async Task Sync_writes_calendar_events_to_the_agenda_and_skips_nothing_after_a_purge()
        {
            var (provider, _, moodle, school) = Start();
            var owner = Guid.NewGuid();
            var id = await LinkAsync(provider, owner);

            await provider.GetRequiredService<MoodleSyncTask>().ExecuteAsync(provider, CancellationToken.None);

            var entry = school.Agenda.Single();
            await Assert.That(entry.Title).IsEqualTo("Serie 4 ist fällig");
            await Assert.That(entry.Place).IsEqualTo("Mathematik");
            await Assert.That(entry.Description).IsEqualTo("Aufgaben 1-5");
            await Assert.That(entry.Kind).IsEqualTo(AgendaKind.Event);
            await Assert.That(entry.ExternalId).IsEqualTo($"moodle-event|{Site}|11");
            using (var scope = provider.CreateScope())
            {
                var account = await scope.ServiceProvider.GetRequiredService<MoodleDbContext>().Accounts.SingleAsync(a => a.Id == id);
                await Assert.That(account.LastSyncStatus).IsEqualTo(MoodleSyncTask.Success);
                await Assert.That(account.SchoolUserId).IsNotNull();
            }

            await PurgeAsync(provider, owner);
            moodle.Calls.Clear();
            await provider.GetRequiredService<MoodleSyncTask>().ExecuteAsync(provider, CancellationToken.None);
            await Assert.That(moodle.Calls).IsEmpty();
        }

        [Test]
        public async Task An_account_without_a_token_needs_a_new_sign_in()
        {
            var (provider, vault, moodle, _) = Start();
            var id = await LinkAsync(provider, Guid.NewGuid());
            vault.Remove($"token:{id}");

            await provider.GetRequiredService<MoodleSyncTask>().ExecuteAsync(provider, CancellationToken.None);

            using var scope = provider.CreateScope();
            var account = await scope.ServiceProvider.GetRequiredService<MoodleDbContext>().Accounts.SingleAsync();
            await Assert.That(account.LastSyncStatus).IsEqualTo(MoodleSyncTask.NeedsReconnect);
            await Assert.That(moodle.Calls).IsEmpty();
        }
    }
}
