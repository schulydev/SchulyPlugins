using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Moodle.Data;
using Schuly.Plugin.Moodle.Infrastructure;
using Schuly.Plugin.Moodle.Services;
using static Schuly.Plugin.Moodle.Services.MoodleText;

namespace Schuly.Plugin.Moodle.Controllers
{
    /// <summary>The current user's Moodle accounts and what they hold: courses, course contents, assignments and open deadlines. Answers carry plain text and no tokens.</summary>
    [ApiController]
    [Authorize]
    [Route("api/plugins/moodle/accounts")]
    public class MoodleAccountsController(IPluginUserContext userContext, MoodleDbContext db, MoodleSession session, MoodleLinkProvider links, ILogger<MoodleAccountsController> logger) : ControllerBase
    {
        [HttpGet]
        public async Task<IActionResult> List(CancellationToken ct)
        {
            var userId = await userContext.GetCurrentUserIdAsync(ct);
            var accounts = await db.Accounts.AsNoTracking().Where(a => a.ApplicationUserId == userId).OrderBy(a => a.CreatedAt).ToListAsync(ct);
            var summaries = await links.ListAccountsAsync(userId, ct);
            return Ok(accounts.Select(a => new { a.Id, a.Site, Title = links.TitleOf(a), a.FullName, a.SchoolUserId, Status = summaries.FirstOrDefault(s => s.Id == a.Id.ToString())?.Status.ToString(), a.LastSyncAt }));
        }

        [HttpGet("{accountId:guid}/courses")]
        public Task<IActionResult> Courses(Guid accountId, CancellationToken ct) => RunAsync(accountId, async account =>
        {
            var courses = await session.CallAsync(account, "core_enrol_get_users_courses", [new("userid", account.MoodleUserId.ToString())], ct);
            return Ok(Items(courses).Select(c => new
            {
                Id = Long(c, "id"),
                ShortName = Str(c, "shortname"),
                FullName = Str(c, "fullname"),
                Summary = Plain(Str(c, "summary"), 1000),
                StartDate = Time(c, "startdate"),
                EndDate = Time(c, "enddate"),
                Progress = c.TryGetProperty("progress", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : (double?)null,
                LastAccess = Time(c, "lastaccess"),
                Favourite = Bool(c, "isfavourite"),
                Hidden = Bool(c, "hidden"),
            }));
        });

        [HttpGet("{accountId:guid}/courses/{courseId:long}/contents")]
        public Task<IActionResult> Contents(Guid accountId, long courseId, CancellationToken ct) => RunAsync(accountId, async account =>
        {
            var sections = await session.CallAsync(account, "core_course_get_contents", [new("courseid", courseId.ToString())], ct);
            return Ok(Items(sections).Select(s => new
            {
                Id = Long(s, "id"),
                Name = Str(s, "name"),
                Summary = Plain(Str(s, "summary"), 2000),
                Modules = Items(s, "modules").Where(m => Bool(m, "uservisible") != false).Select(m => new
                {
                    Id = Long(m, "id"),
                    Name = Str(m, "name"),
                    Type = Str(m, "modname"),
                    Url = Str(m, "url"),
                    Description = Plain(Str(m, "description"), 2000),
                    Files = Items(m, "contents").Where(f => Str(f, "type") == "file").Select(f => new { Name = Str(f, "filename"), Path = Str(f, "filepath"), MimeType = Str(f, "mimetype"), Size = Long(f, "filesize"), Modified = Time(f, "timemodified") }),
                }),
            }));
        });

        [HttpGet("{accountId:guid}/assignments")]
        public Task<IActionResult> Assignments(Guid accountId, [FromQuery] long? courseId, CancellationToken ct) => RunAsync(accountId, async account =>
        {
            var parameters = new List<KeyValuePair<string, string>>();
            if (courseId is { } id) parameters.Add(new("courseids[0]", id.ToString()));
            var result = await session.CallAsync(account, "mod_assign_get_assignments", parameters, ct);
            return Ok(Items(result, "courses").SelectMany(c => Items(c, "assignments").Select(a => new
            {
                Id = Long(a, "id"),
                CourseId = Long(c, "id"),
                Course = Str(c, "fullname"),
                Name = Str(a, "name"),
                Opens = Time(a, "allowsubmissionsfromdate"),
                Due = Time(a, "duedate"),
                CutOff = Time(a, "cutoffdate"),
                Description = Plain(Str(a, "intro"), 3000),
            })).OrderBy(a => a.Due ?? DateTimeOffset.MaxValue));
        });

        [HttpGet("{accountId:guid}/deadlines")]
        public Task<IActionResult> Deadlines(Guid accountId, CancellationToken ct) => RunAsync(accountId, async account =>
        {
            var from = DateTimeOffset.UtcNow.AddDays(-14).ToUnixTimeSeconds().ToString();
            var result = await session.CallAsync(account, "core_calendar_get_action_events_by_timesort", [new("timesortfrom", from), new("limitnum", "50")], ct);
            return Ok(Items(result, "events").Select(e => new
            {
                Id = Long(e, "id"),
                Name = Str(e, "activityname") ?? Str(e, "name"),
                Kind = Str(e, "activitystr"),
                Type = Str(e, "modulename"),
                Course = e.TryGetProperty("course", out var c) ? Str(c, "fullname") : null,
                Due = Time(e, "timesort"),
                Overdue = Bool(e, "overdue"),
                Url = Str(e, "url"),
            }));
        });

        /// <summary>Checks the account is the current user's and maps failures: 404 for someone else's account, 409 (not 401, which clients read as their own session ending) for an expired sign-in, 502 for Moodle's own errors.</summary>
        private async Task<IActionResult> RunAsync(Guid accountId, Func<MoodleAccount, Task<IActionResult>> action)
        {
            var userId = await userContext.GetCurrentUserIdAsync(HttpContext.RequestAborted);
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId && a.ApplicationUserId == userId, HttpContext.RequestAborted);
            if (account is null)
                return NotFound();
            try
            {
                return await action(account);
            }
            catch (MoodleSignInExpiredException ex)
            {
                return Conflict(new { code = "moodle_signin_expired", message = ex.Message });
            }
            catch (MoodleApiException ex)
            {
                return StatusCode(502, new { code = "moodle_error", message = ex.Message });
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning("Moodle call failed for account {Account} ({Error})", accountId, ex.GetType().Name);
                return StatusCode(502, new { code = "moodle_unreachable", message = MoodleLinkProvider.UnreachableMessage });
            }
        }
    }
}
