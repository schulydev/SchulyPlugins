using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Abstractions.Linking;
using Schuly.Plugin.Moodle.Data;
using Schuly.Plugin.Moodle.Infrastructure;
using Schuly.Plugin.Moodle.Services;
using Xunit;

namespace Schuly.Plugins.Linking.Tests
{
    public class MoodleLinkProviderTests
    {
        private const string Password = "Moodle-Pa55word";
        private const string SsoSite = "https://lms.example.ch";
        private const string PasswordSite = "https://moodle.example.ch";
        private static readonly Guid User = Guid.NewGuid();

        private sealed class FakeApi : MoodleApiClient
        {
            public string? ValidToken = "pw-token";
            public readonly List<(string Site, string Token, string Function)> Calls = new();
            public string? LastPassword;

            public override Task<string?> LoginAsync(string site, string username, string password, CancellationToken ct)
            {
                LastPassword = password;
                return Task.FromResult(password == Password ? "pw-token" : null);
            }

            public override Task<JsonElement> CallAsync(string site, string token, string function, IEnumerable<KeyValuePair<string, string>>? parameters, CancellationToken ct)
            {
                Calls.Add((site, token, function));
                if (token != ValidToken && token != "ms-token")
                    throw new MoodleApiException("invalidtoken", "Invalid token");
                return Task.FromResult(JsonDocument.Parse("""{"userid": 210, "fullname": "Alex Muster", "sitename": "LMS"}""").RootElement.Clone());
            }
        }

        private sealed class FakeMicrosoft() : MicrosoftMoodleClient(null!, new ConfigurationBuilder().Build())
        {
            public bool Expired;
            public string? LastCookies;
            public override Task<MicrosoftMoodleToken> TokenAsync(Guid userId, string site, string sessionCookiesJson, CancellationToken ct)
            {
                LastCookies = sessionCookiesJson;
                if (Expired) throw new MoodleSignInExpiredException(ExpiredMessage);
                return Task.FromResult(new MicrosoftMoodleToken("ms-token", """[{"domain":"login.microsoftonline.com","name":"ESTSAUTH","path":"/","value":"rotated"}]"""));
            }
        }

        private sealed record Setup(MoodleLinkProvider Provider, MoodleDbContext Db, FakeVault Vault, FakeApi Api, FakeMicrosoft Microsoft, FakeLinkedAccounts Linked);

        private static Setup Create(params (string Url, string SignIn)[] sites)
        {
            var settings = new Dictionary<string, string?>();
            for (var i = 0; i < sites.Length; i++)
            {
                settings[$"Moodle:Instances:{i}:Url"] = sites[i].Url;
                settings[$"Moodle:Instances:{i}:Name"] = "Site " + i;
                settings[$"Moodle:Instances:{i}:SignIn"] = sites[i].SignIn;
            }
            var instances = new MoodleInstances(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            var db = new MoodleDbContext(new DbContextOptionsBuilder<MoodleDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var vault = new FakeVault();
            var api = new FakeApi();
            var microsoft = new FakeMicrosoft();
            var linked = new FakeLinkedAccounts();
            var tokens = new MoodleTokenStore(vault);
            var session = new MoodleSession(tokens, api, microsoft, linked);
            var launcher = new MoodleSyncLauncher(new ServiceCollection().BuildServiceProvider(), new MoodleSyncTask(), NullLogger<MoodleSyncLauncher>.Instance);
            return new Setup(new MoodleLinkProvider(db, instances, api, session, tokens, linked, launcher, NullLogger<MoodleLinkProvider>.Instance), db, vault, api, microsoft, linked);
        }

        private static Task<LinkStepResult> Start(MoodleLinkProvider p, string? reauth = null) => p.StartAsync(new LinkStartContext(User, MoodleLinkProvider.FlowId, LinkPlatform.Web, reauth, "x"));

        private static async Task<Guid> LinkMicrosoft(FakeLinkedAccounts linked, bool withCookies = true)
        {
            var account = await linked.SaveAsync(User, new LinkedAccountRecord(LinkedProviders.Microsoft, "ms-1", "alex@school.ch", "Alex"));
            if (withCookies)
                await linked.SetSecretAsync(User, account.Id, LinkedSecrets.SessionCookies, """[{"domain":"login.microsoftonline.com","name":"ESTSAUTH","path":"/","value":"seed"}]""");
            return account.Id;
        }

        [Fact]
        public async Task Without_configured_sites_linking_is_refused()
        {
            var s = Create();
            var result = await Start(s.Provider);
            Assert.Equal(LinkStepKind.Error, result.Step.Kind);
        }

        [Fact]
        public async Task Several_sites_start_with_the_site_choice_and_unlisted_sites_are_refused()
        {
            var s = Create((SsoSite, "Microsoft"), (PasswordSite, "Password"));
            var form = await Start(s.Provider);
            Assert.Equal(MoodleLinkProvider.SiteStep, form.Step.Id);
            Assert.Equal([SsoSite, PasswordSite], form.Step.Fields.Single().Options!.Select(o => o.Value));

            var refused = await s.Provider.SubmitAsync(StepAssert.Submit(User, MoodleLinkProvider.FlowId, form, new() { ["site"] = "https://evil.example.net" }));
            Assert.Equal(MoodleLinkProvider.SiteStep, refused.Step.Id);
            Assert.NotNull(refused.Step.Error);
            Assert.Empty(s.Api.Calls);
        }

        [Fact]
        public async Task A_password_site_links_with_the_credentials_and_keeps_only_the_token()
        {
            var s = Create((PasswordSite, "Password"));
            var form = await Start(s.Provider);
            Assert.Equal(MoodleLinkProvider.CredentialsStep, form.Step.Id);
            Assert.True(form.Step.Fields.Single(f => f.Key == "password").Secret);

            var wrong = await s.Provider.SubmitAsync(StepAssert.Submit(User, MoodleLinkProvider.FlowId, form, new() { ["username"] = "alex", ["password"] = "nope" }));
            Assert.Equal(MoodleLinkProvider.WrongLoginMessage, wrong.Step.Error);

            var done = await s.Provider.SubmitAsync(StepAssert.Submit(User, MoodleLinkProvider.FlowId, wrong, new() { ["username"] = "alex", ["password"] = Password }));
            Assert.Equal(LinkStepKind.Done, done.Step.Kind);
            var account = await s.Db.Accounts.SingleAsync();
            Assert.Equal(PasswordSite, account.Site);
            Assert.Equal(210, account.MoodleUserId);
            Assert.Equal("Alex Muster", account.FullName);
            Assert.Null(account.MicrosoftAccountId);
            Assert.Equal("pw-token", s.Vault.Get($"token:{account.Id}"));
            Assert.DoesNotContain(Password, StepAssert.Dump(wrong) + StepAssert.Dump(done));
        }

        [Fact]
        public async Task A_microsoft_site_links_with_the_linked_account_and_stores_the_rotated_session()
        {
            var s = Create((SsoSite, "Microsoft"));
            var microsoftId = await LinkMicrosoft(s.Linked);
            var select = await Start(s.Provider);
            Assert.Equal(MoodleLinkProvider.MicrosoftStep, select.Step.Id);
            Assert.Contains(select.Step.Options!, o => o.Value == microsoftId.ToString());

            var done = await s.Provider.SubmitAsync(StepAssert.Submit(User, MoodleLinkProvider.FlowId, select, new() { [LinkStepValidator.SelectValueKey] = microsoftId.ToString() }));
            Assert.Equal(LinkStepKind.Done, done.Step.Kind);
            var account = await s.Db.Accounts.SingleAsync();
            Assert.Equal(microsoftId, account.MicrosoftAccountId);
            Assert.Equal("ms-token", s.Vault.Get($"token:{account.Id}"));
            Assert.Contains("seed", s.Microsoft.LastCookies);
            Assert.Contains("rotated", s.Linked.Secrets[(microsoftId, LinkedSecrets.SessionCookies)]);
        }

        [Fact]
        public async Task An_expired_microsoft_session_shows_the_picker_again_with_the_account_marked()
        {
            var s = Create((SsoSite, "Microsoft"));
            var microsoftId = await LinkMicrosoft(s.Linked);
            s.Microsoft.Expired = true;
            var select = await Start(s.Provider);

            var again = await s.Provider.SubmitAsync(StepAssert.Submit(User, MoodleLinkProvider.FlowId, select, new() { [LinkStepValidator.SelectValueKey] = microsoftId.ToString() }));
            Assert.Equal(MoodleLinkProvider.MicrosoftStep, again.Step.Id);
            Assert.Equal(MicrosoftMoodleClient.ExpiredMessage, again.Step.Error);
            var option = again.Step.Options!.Single(o => o.Value == microsoftId.ToString());
            Assert.Equal(MoodleLinkProvider.ExpiredDetail, option.Detail);
            Assert.Equal(LinkedProviders.Microsoft, option.LinkProviderId);
            Assert.Empty(s.Db.Accounts);
        }

        [Fact]
        public async Task Someone_elses_microsoft_account_cannot_be_used()
        {
            var s = Create((SsoSite, "Microsoft"));
            var other = await s.Linked.SaveAsync(Guid.NewGuid(), new LinkedAccountRecord(LinkedProviders.Microsoft, "ms-x", "x@school.ch", "X"));
            await s.Linked.SetSecretAsync(Guid.Empty, other.Id, LinkedSecrets.SessionCookies, "[]");
            var select = await Start(s.Provider);

            var result = await s.Provider.SubmitAsync(StepAssert.Submit(User, MoodleLinkProvider.FlowId, select, new() { [LinkStepValidator.SelectValueKey] = other.Id.ToString() }));
            Assert.Equal(MicrosoftMoodleClient.ExpiredMessage, result.Step.Error);
            Assert.Null(s.Microsoft.LastCookies);
        }

        [Fact]
        public async Task A_rejected_token_is_renewed_through_microsoft_and_a_password_account_expires()
        {
            var s = Create((SsoSite, "Microsoft"), (PasswordSite, "Password"));
            var microsoftId = await LinkMicrosoft(s.Linked);
            var tokens = new MoodleTokenStore(s.Vault);
            var session = new MoodleSession(tokens, new RejectingApi(), s.Microsoft, s.Linked);

            var sso = new MoodleAccount { Id = Guid.NewGuid(), ApplicationUserId = User, Site = SsoSite, MicrosoftAccountId = microsoftId };
            tokens.Set(sso.Id, "old");
            await session.CallAsync(sso, "core_webservice_get_site_info", null, default);
            Assert.Equal("ms-token", tokens.Get(sso.Id));

            var pw = new MoodleAccount { Id = Guid.NewGuid(), ApplicationUserId = User, Site = PasswordSite };
            tokens.Set(pw.Id, "old");
            var ex = await Assert.ThrowsAsync<MoodleSignInExpiredException>(() => session.CallAsync(pw, "core_webservice_get_site_info", null, default));
            Assert.Equal(MoodleSession.PasswordExpiredMessage, ex.Message);
        }

        [Fact]
        public async Task The_api_client_maps_moodle_errors()
        {
            var client = new MoodleApiClient(new HttpClient(new StubHandler("""{"exception":"moodle_exception","errorcode":"invalidtoken","message":"Invalid token"}""")));
            await Assert.ThrowsAsync<MoodleTokenInvalidException>(() => client.CallAsync(SsoSite, "t", "core_webservice_get_site_info", null, default));

            client = new MoodleApiClient(new HttpClient(new StubHandler("""{"exception":"webservice_access_exception","errorcode":"accessexception","message":"Access control exception"}""")));
            var refused = await Assert.ThrowsAsync<MoodleApiException>(() => client.CallAsync(SsoSite, "t", "core_webservice_get_site_info", null, default));
            Assert.Equal("accessexception", refused.Code);

            client = new MoodleApiClient(new HttpClient(new StubHandler("""{"error":"Invalid login, please try again","errorcode":"invalidlogin"}""")));
            Assert.Null(await client.LoginAsync(PasswordSite, "alex", "wrong", default));
        }

        [Fact]
        public void Html_becomes_plain_text()
        {
            Assert.Equal("Abgabe bis Freitag\nSeite 3 & 4", MoodleText.Plain("<p>Abgabe bis <b>Freitag</b></p><p>Seite 3 &amp; 4</p>"));
            Assert.Null(MoodleText.Plain("<p> </p>"));
        }

        private sealed class RejectingApi : MoodleApiClient
        {
            public override Task<JsonElement> CallAsync(string site, string token, string function, IEnumerable<KeyValuePair<string, string>>? parameters, CancellationToken ct) =>
                token == "ms-token" ? Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()) : throw new MoodleTokenInvalidException();
        }

        private sealed class StubHandler(string json) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
